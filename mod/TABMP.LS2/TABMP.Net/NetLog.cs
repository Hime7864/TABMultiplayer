using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TABMP.MP;

namespace TABMP.Net;

/// <summary>
/// The RPC log: every co-op message sent and received (<see cref="Peer"/>) and every lockstep command run
/// (<see cref="Replay"/>), with the time, the lockstep tick and a short summary of the message's main fields.
/// The last <see cref="Capacity"/> entries are always kept in memory; a dump of them (with the session's state) is
/// written to logs\rpc-dump_*.txt on a desync, a session lost or ended by an error, a freeze, a crash and a failed
/// command. With the detailed network log on (Config.NetLogVerbose, --net-log) every entry also goes to
/// logs\rpc_&lt;role&gt;.log, written by a background thread; the frequent presentation messages (cursors, ghosts,
/// pings) go there as a count every 10 s instead of one line each. Logging only: nothing here changes the game.
/// </summary>
public static class NetLog
{
	private const int Capacity = 8192;

	private const int Mask = Capacity - 1;

	private const byte KSent = 1, KReceived = 2, KSendFailed = 3, KCommand = 4, KCommandFailed = 5, KNote = 6;

	/// <summary>One logged event. Who and Text are the only references (Who is shared, Text is the summary).</summary>
	private struct Entry
	{
		public long Ms;

		public long Tick;

		public int Size;

		public ushort Type;

		public byte Kind;

		public string Who;

		public string Text;
	}

	private static readonly object _lock = new object();

	private static readonly Entry[] _ring = new Entry[Capacity];

	/// <summary>Entries added so far (the next one goes to _ring[_count &amp; Mask]).</summary>
	private static long _count;

	private static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

	private static readonly DateTime _start = DateTime.Now;

	private static readonly string[] Players = { "P0", "P1", "P2", "P3", "P4", "P5", "P6", "P7" };

	/// <summary>The lockstep tick the session is at (set by the session; -1 outside a game).</summary>
	public static long Tick = -1L;

	/// <summary>The session's state for a dump (set by the session).</summary>
	public static Func<string> Snapshot;

	private static string _logDir;

	private static string _role = "game";

	private static Thread _writer;

	private static volatile bool _stop;

	private static StreamWriter _file;

	/// <summary>The last dump time by reason, so one event (e.g. a lost connection that also ends the session) writes one dump.</summary>
	private static readonly Dictionary<string, long> _lastDump = new Dictionary<string, long>();

	/// <summary>The writer's own position in the ring and the frequent messages counted since the last count line.</summary>
	private static long _written;

	private static readonly Dictionary<string, int> _rates = new Dictionary<string, int>();

	private static long _ratesSince;

	/// <summary>True when every entry is also written to the rpc log file.</summary>
	public static bool Verbose { get; private set; }

	/// <summary>
	/// Starts the log: where dumps go, the role in the file names (e.g. "host", "join_C1") and, with
	/// <paramref name="verbose"/>, the rpc log file and its writer thread.
	/// </summary>
	public static void Start(string modDir, string role, bool verbose)
	{
		_logDir = LogDir.Of(modDir);
		_role = string.IsNullOrEmpty(role) ? "game" : role;
		if (!verbose)
		{
			return;
		}
		string path = Path.Combine(_logDir, "rpc_" + _role + ".log");
		try
		{
			_file = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			_file.WriteLine($"TABMP {ModInfo.Version} RPC log ({_role}), started {_start:yyyy-MM-dd HH:mm:ss.fff}");
			_file.WriteLine("time         +ms        tick     dir  who        message        bytes  summary");
			_file.Flush();
		}
		catch (Exception ex)
		{
			Log.Warn("RPC log: can't write " + path + ": " + ex.Message);
			_file = null;
			return;
		}
		Verbose = true;
		_ratesSince = _clock.ElapsedMilliseconds;
		_writer = new Thread(WriterLoop)
		{
			IsBackground = true,
			Name = "TABMP rpc log",
			Priority = ThreadPriority.BelowNormal
		};
		_writer.Start();
		Log.Info("RPC log: every co-op message and command is written to " + path);
	}

	/// <summary>A message was sent (<see cref="Peer.Send(MsgType, byte[])"/>; <paramref name="size"/> includes the frame header).</summary>
	public static void Sent(Peer p, MsgType type, byte[] payload, int size)
	{
		Add(KSent, (ushort)type, size, Who(p), Summarize(type, payload));
	}

	/// <summary>A message was received (the read thread).</summary>
	public static void Received(Peer p, MsgType type, byte[] payload, int size)
	{
		Add(KReceived, (ushort)type, size, Who(p), Summarize(type, payload));
	}

	/// <summary>A send failed (the connection is marked lost).</summary>
	public static void SendFailed(Peer p, MsgType type, int size, string why)
	{
		Add(KSendFailed, (ushort)type, size, Who(p), why);
	}

	/// <summary>A lockstep command is about to run.</summary>
	public static void Command(NetCommand c)
	{
		Add(KCommand, c.Kind, c.Data?.Length ?? 0, PlayerName(c.Player), CommandSummary(c));
	}

	/// <summary>A lockstep command threw: logged, and a dump is written (the caller rethrows).</summary>
	public static void CommandFailed(NetCommand c, Exception e)
	{
		Exception inner = e.InnerException ?? e;
		Add(KCommandFailed, c.Kind, c.Data?.Length ?? 0, PlayerName(c.Player), inner.GetType().Name + ": " + inner.Message);
		Dump("command-failed", $"Command {(CmdKind)c.Kind} of P{c.Player} (seq {c.Seq}, {c.Data?.Length ?? 0} bytes: {CommandSummary(c)}) threw at tick {Volatile.Read(ref Tick)}:\r\n{e}");
	}

	/// <summary>A session event worth seeing among the messages (lockstep begin, end, resync, desync).</summary>
	public static void Note(string text)
	{
		Add(KNote, 0, 0, "-", text);
	}

	private static string Who(Peer p)
	{
		if (p == null)
		{
			return "?";
		}
		return p.Label ?? p.Remote;
	}

	private static string PlayerName(byte player)
	{
		return player < Players.Length ? Players[player] : "P" + player;
	}

	private static void Add(byte kind, ushort type, int size, string who, string text)
	{
		long ms = _clock.ElapsedMilliseconds;
		long tick = Volatile.Read(ref Tick);
		lock (_lock)
		{
			ref Entry e = ref _ring[_count & Mask];
			e.Ms = ms;
			e.Tick = tick;
			e.Size = size;
			e.Type = type;
			e.Kind = kind;
			e.Who = who;
			e.Text = text;
			_count++;
		}
	}

	/// <summary>The frequent presentation messages: counted in the file instead of logged one by one.</summary>
	private static bool Frequent(byte kind, ushort type)
	{
		if (kind != KSent && kind != KReceived)
		{
			return false;
		}
		switch ((MsgType)type)
		{
		case MsgType.Cursor:
		case MsgType.Ghost:
		case MsgType.Ping:
		case MsgType.Pong:
		case MsgType.MapPing:
			return true;
		default:
			return false;
		}
	}

	/// <summary>Copies the entries from <paramref name="from"/> on (at most the ring's size); returns the first copied entry's number.</summary>
	private static long Copy(long from, out Entry[] copy)
	{
		lock (_lock)
		{
			long first = Math.Max(from, _count - Capacity);
			int n = (int)(_count - first);
			copy = new Entry[Math.Max(0, n)];
			for (int i = 0; i < n; i++)
			{
				copy[i] = _ring[(first + i) & Mask];
			}
			return first;
		}
	}

	/// <summary>The last <paramref name="count"/> entries as text, newest last (the watchdog's freeze report).</summary>
	public static string Recent(int count)
	{
		long first = Copy(Math.Max(0L, Volatile.Read(ref _count) - count), out Entry[] copy);
		StringBuilder sb = new StringBuilder(64 + copy.Length * 96);
		sb.Append($"(entries {first} to {first + copy.Length - 1}; lockstep tick now {Volatile.Read(ref Tick)})\r\n");
		sb.Append("time         +ms        tick     dir  who        message        bytes  summary\r\n");
		foreach (Entry e in copy)
		{
			Format(sb, e);
			sb.Append("\r\n");
		}
		return sb.ToString();
	}

	private static void WriterLoop()
	{
		while (!_stop)
		{
			Thread.Sleep(250);
			try
			{
				WriteNew();
			}
			catch
			{
			}
		}
	}

	/// <summary>Writes the entries the file doesn't have yet (the writer thread; the crash and exit flushes).</summary>
	private static void WriteNew()
	{
		lock (_rates)
		{
			StreamWriter file = _file;
			if (file == null)
			{
				return;
			}
			long first = Copy(_written, out Entry[] copy);
			if (first > _written)
			{
				file.WriteLine($"... {first - _written} entries left out here (written slower than they came)");
			}
			StringBuilder sb = new StringBuilder(128);
			foreach (Entry e in copy)
			{
				if (Frequent(e.Kind, e.Type))
				{
					string key = (e.Kind == KSent ? "sent " : "received ") + (MsgType)e.Type;
					_rates.TryGetValue(key, out int n);
					_rates[key] = n + 1;
				}
				else
				{
					sb.Clear();
					Format(sb, e);
					file.WriteLine(sb.ToString());
				}
				if (e.Ms - _ratesSince >= 10000)
				{
					WriteRates(file, e.Ms);
				}
			}
			long now = _clock.ElapsedMilliseconds;
			if (now - _ratesSince >= 10000)
			{
				WriteRates(file, now);
			}
			_written = first + copy.Length;
			file.Flush();
		}
	}

	private static void WriteRates(StreamWriter file, long now)
	{
		if (_rates.Count > 0)
		{
			file.WriteLine($"{Wall(now)} {now,9}  frequent messages in the last {(now - _ratesSince) / 1000.0:0} s: " + string.Join(", ", from r in _rates
				orderby r.Key
				select r.Key + " x" + r.Value));
			_rates.Clear();
		}
		_ratesSince = now;
	}

	private static string Wall(long ms)
	{
		return _start.AddMilliseconds(ms).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
	}

	private static void Format(StringBuilder sb, Entry e)
	{
		sb.Append(Wall(e.Ms)).Append(' ').Append(e.Ms.ToString(CultureInfo.InvariantCulture).PadLeft(9)).Append("  ");
		sb.Append((e.Tick >= 0 ? "t" + e.Tick.ToString(CultureInfo.InvariantCulture) : "-").PadRight(8)).Append(' ');
		string dir;
		string what;
		switch (e.Kind)
		{
		case KSent:
			dir = "SEND";
			what = ((MsgType)e.Type).ToString();
			break;
		case KReceived:
			dir = "RECV";
			what = ((MsgType)e.Type).ToString();
			break;
		case KSendFailed:
			dir = "FAIL";
			what = ((MsgType)e.Type).ToString();
			break;
		case KCommand:
			dir = "CMD ";
			what = ((CmdKind)e.Type).ToString();
			break;
		case KCommandFailed:
			dir = "CMD!";
			what = ((CmdKind)e.Type).ToString();
			break;
		default:
			dir = "NOTE";
			what = "";
			break;
		}
		sb.Append(dir).Append(' ').Append((e.Who ?? "?").PadRight(10)).Append(' ').Append(what.PadRight(14)).Append(' ');
		sb.Append((e.Kind == KNote ? "" : e.Size.ToString(CultureInfo.InvariantCulture)).PadLeft(6)).Append("  ").Append(e.Text);
	}

	/// <summary>
	/// Writes a dump: the reason, the session's state and the last entries (newest last) to
	/// logs\rpc-dump_&lt;role&gt;_&lt;time&gt;_&lt;reason&gt;.txt, and logs where it is. The state is taken now; the file is
	/// written on a background thread unless <paramref name="sync"/> (a crash). One dump per reason in 10 s.
	/// </summary>
	public static void Dump(string reason, string detail, bool sync = false)
	{
		try
		{
			long now = _clock.ElapsedMilliseconds;
			lock (_lastDump)
			{
				if (_lastDump.TryGetValue(reason, out long last) && now - last < 10000)
				{
					return;
				}
				_lastDump[reason] = now;
			}
			string snapshot;
			try
			{
				snapshot = Snapshot?.Invoke() ?? "(no session)";
			}
			catch (Exception ex)
			{
				snapshot = "(the session's state couldn't be read: " + ex.Message + ")";
			}
			long first = Copy(0L, out Entry[] copy);
			long tick = Volatile.Read(ref Tick);
			DateTime when = DateTime.Now;
			if (sync)
			{
				WriteDump(reason, detail, snapshot, copy, first, tick, when);
			}
			else
			{
				Task.Run(delegate
				{
					WriteDump(reason, detail, snapshot, copy, first, tick, when);
				});
			}
		}
		catch (Exception ex2)
		{
			Log.Warn("RPC dump (" + reason + ") failed: " + ex2.Message);
		}
	}

	private static void WriteDump(string reason, string detail, string snapshot, Entry[] copy, long first, long tick, DateTime when)
	{
		try
		{
			string dir = _logDir ?? LogDir.Of(Config.Current?.ModDir ?? ".");
			string path = Path.Combine(dir, $"rpc-dump_{_role}_{when:yyyyMMdd-HHmmss}_{reason}.txt");
			StringBuilder sb = new StringBuilder(64 + copy.Length * 96);
			sb.Append("TABMP ").Append(ModInfo.Version).Append(" RPC dump\r\n");
			sb.Append("reason:  ").Append(reason).Append("\r\n");
			sb.Append("time:    ").Append(when.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(" (").Append(_clock.ElapsedMilliseconds).Append(" ms after the start)\r\n");
			sb.Append("tick:    ").Append(tick).Append("\r\n");
			if (!string.IsNullOrEmpty(detail))
			{
				sb.Append("\r\n").Append(detail.TrimEnd()).Append("\r\n");
			}
			sb.Append("\r\n--- session\r\n").Append(snapshot.TrimEnd()).Append("\r\n");
			sb.Append($"\r\n--- the last {copy.Length} entries (of {first + copy.Length}), newest last\r\n");
			sb.Append("time         +ms        tick     dir  who        message        bytes  summary\r\n");
			foreach (Entry e in copy)
			{
				Format(sb, e);
				sb.Append("\r\n");
			}
			File.WriteAllText(path, sb.ToString());
			Log.Warn("RPC dump (" + reason + "): " + path);
			Prune(dir);
		}
		catch (Exception ex)
		{
			Log.Warn("RPC dump (" + reason + ") failed: " + ex.Message);
		}
	}

	/// <summary>Keeps the newest 30 dumps of this role.</summary>
	private static void Prune(string dir)
	{
		try
		{
			foreach (FileInfo item in new DirectoryInfo(dir).GetFiles("rpc-dump_" + _role + "_*.txt").OrderByDescending((FileInfo f) => f.LastWriteTimeUtc).Skip(30))
			{
				item.Delete();
			}
		}
		catch
		{
		}
	}

	/// <summary>Writes what the rpc log file doesn't have yet, now (a crash or the exit).</summary>
	public static void Flush()
	{
		try
		{
			WriteNew();
		}
		catch
		{
		}
	}

	/// <summary>At exit: the last entries go to the file and it is closed.</summary>
	public static void Shutdown()
	{
		_stop = true;
		Flush();
		lock (_rates)
		{
			try
			{
				_file?.Dispose();
			}
			catch
			{
			}
			_file = null;
		}
	}

	// ------------------------------------------------------------------------------------------------ summaries

	/// <summary>A message's main fields, read from its payload (the formats Session writes); never throws.</summary>
	private static string Summarize(MsgType type, byte[] payload)
	{
		Reader r = new Reader(payload);
		try
		{
			switch (type)
			{
			case MsgType.Hello:
				return $"protocol {r.I32()}, TABMP {r.Str()}, engine {Short(r.Str())}, name \"{r.Str()}\"";
			case MsgType.Welcome:
			{
				bool ok = r.Bool();
				string why = r.Str();
				string host = r.Str();
				string s = (ok ? "accepted" : "REFUSED (" + why + ")") + ", host \"" + host + "\"";
				if (r.Left >= 5)
				{
					int slot = r.I32();
					s += $", slot {slot}, party {(r.Bool() ? "yes" : "no")}";
				}
				return s;
			}
			case MsgType.Ping:
			{
				string s = $"sent at {r.F64():0.0} ms";
				return r.Left >= 4 ? s + $", waits {r.I32()}" : s;
			}
			case MsgType.Pong:
				return $"echo {r.F64():0.0} ms";
			case MsgType.SyncStart:
			{
				string name = r.Str();
				bool resync = r.Left >= 1 && r.Bool();
				bool early = r.Left >= 1 && r.Bool();
				return $"run \"{name}\"" + (resync ? ", resync" : "") + (early ? ", save early" : "");
			}
			case MsgType.File:
				return $"{r.Str()} ({r.I32()} bytes)";
			case MsgType.Loaded:
				return $"seed {r.U64():X}, next id {r.I64()}, input delay {r.I32()}, start digest {r.U64():X16}";
			case MsgType.Begin:
				return $"seed {r.U64():X}, next id {r.I64()}, input delay {r.I32()}";
			case MsgType.Input:
			{
				long tick = r.I64();
				return $"for t{tick}: " + Commands(ref r);
			}
			case MsgType.Up:
			{
				long tick = r.I64();
				return $"running t{tick}: " + Commands(ref r);
			}
			case MsgType.Frame:
			{
				long tick = r.I64();
				int n = r.U8();
				string leave = "";
				for (int i = 0; i < n; i++)
				{
					leave += $" P{r.U8()}";
				}
				return $"t{tick}" + ((n > 0) ? $" (leaving:{leave})" : "") + ": " + Commands(ref r);
			}
			case MsgType.PauseState:
				return r.Bool() ? "paused" : "unpaused";
			case MsgType.Checksum:
				return $"t{r.I64()} hash {r.U64():X16}";
			case MsgType.DesyncDump:
			{
				byte kind = r.U8();
				long tick = r.I64();
				int len = r.I32();
				return $"{DumpKind(kind)} (kind {kind}), t{tick}, {len} bytes";
			}
			case MsgType.Resync:
			case MsgType.Bye:
			case MsgType.Chat:
				return "\"" + r.Str() + "\"";
			case MsgType.MapPing:
				return $"P{r.U8()} at ({r.F32():0},{r.F32():0})";
			case MsgType.Drop:
				return $"P{r.U8()} left (host at t{r.I64()})";
			case MsgType.GameOver:
			{
				long tick = r.I64();
				GameOverReason reason = (GameOverReason)r.U8();
				return $"after t{tick}: {reason}, colony {(sbyte)r.U8()}";
			}
			case MsgType.Roster:
			{
				int n = r.I32();
				if (n < 0 || n > 8)
				{
					return $"{n} players?";
				}
				StringBuilder sb = new StringBuilder();
				for (int i = 0; i < n; i++)
				{
					sb.Append(i > 0 ? ", " : "").Append('P').Append(r.I32()).Append(" \"").Append(r.Str()).Append('"')
						.Append(" colour ").Append(r.U8()).Append(" colony ").Append(r.U8());
				}
				return n + " players: " + sb;
			}
			case MsgType.MayorVote:
				return $"round {r.I32()}, P{r.U8()} votes {r.Str()} \"{r.Str()}\"";
			case MsgType.Ghost:
			{
				int player = r.U8();
				bool on = r.Bool();
				string what = r.Str();
				return on ? $"P{player} {what} at ({r.F32():0},{r.F32():0})" : $"P{player} off";
			}
			case MsgType.Cursor:
			{
				int player = r.U8();
				bool on = r.Bool();
				return on ? $"P{player} at ({r.F32():0},{r.F32():0})" : $"P{player} off";
			}
			case MsgType.GameLog:
				return "kind " + r.U8();
			default:
				return "";
			}
		}
		catch
		{
			return "(odd payload: " + (payload?.Length ?? 0) + " bytes)";
		}
	}

	/// <summary>A command list (NetCommand.WriteList): the count and the first few commands.</summary>
	private static string Commands(ref Reader r)
	{
		int n = r.U16();
		if (n == 0)
		{
			return "no commands";
		}
		StringBuilder sb = new StringBuilder();
		sb.Append(n).Append(n == 1 ? " command: " : " commands: ");
		for (int i = 0; i < n && i < 4; i++)
		{
			int player = r.U8();
			ushort kind = r.U16();
			r.I64();
			uint seq = r.U32();
			int len = r.I32();
			r.Skip(len);
			sb.Append(i > 0 ? ", " : "").Append((CmdKind)kind).Append(" P").Append(player).Append(" #").Append(seq).Append(" (").Append(len).Append(" B)");
		}
		if (n > 4)
		{
			sb.Append(", ...");
		}
		return sb.ToString();
	}

	/// <summary>A command's summary: for HUD orders the command, target and selection (HudSnapshot's fields), else its size.</summary>
	private static string CommandSummary(NetCommand c)
	{
		CmdKind kind = (CmdKind)c.Kind;
		string head = $"#{c.Seq}";
		if ((kind != CmdKind.HudExecute && kind != CmdKind.HudRightClick) || c.Data == null)
		{
			return head;
		}
		try
		{
			// HudSnapshot.Serialize: selection count and ids, mouse entity, mouse point, mouse cell, command id, target
			// (entity, position, size, origin), flag, modifiers
			Reader r = new Reader(c.Data);
			int sel = r.I32();
			if (sel < 0 || sel > 100000)
			{
				return head + " (odd snapshot)";
			}
			r.Skip(sel * 8);
			ulong mouse = r.U64();
			r.Skip(8);
			int cellX = r.I32();
			int cellY = r.I32();
			int cmd = r.I32();
			ulong target = r.U64();
			float tx = r.F32();
			float ty = r.F32();
			r.Skip(16);
			bool flag = r.Bool();
			int extra = r.I32();
			return $"{head} cmd {cmd}, sel {sel}, target {target:X}@({tx:0.#},{ty:0.#}), mouse {mouse:X} cell ({cellX},{cellY}), mods {extra & 7}" + (flag ? ", first" : "");
		}
		catch
		{
			return head + " (odd snapshot)";
		}
	}

	private static string DumpKind(byte kind)
	{
		switch (kind)
		{
		case 1:
			return "report positions";
		case 2:
			return "report fields";
		case 3:
			return "repair hold";
		case 4:
			return "repair theirs";
		case 5:
			return "repair data";
		case 6:
			return "repair result";
		case 7:
			return "repair done";
		case 8:
			return "repair abort";
		case 9:
			return "test key";
		default:
			return "?";
		}
	}

	private static string Short(string s)
	{
		if (s == null || s.Length <= 12)
		{
			return s;
		}
		return s.Substring(0, 8) + "..";
	}

	/// <summary>Reads a payload the way BinaryReader does, without a stream; throws at the end of the data.</summary>
	private struct Reader
	{
		private readonly byte[] _b;

		private int _p;

		public Reader(byte[] b)
		{
			_b = b ?? new byte[0];
			_p = 0;
		}

		public int Left => _b.Length - _p;

		private void Need(int n)
		{
			if (n < 0 || _p + n > _b.Length)
			{
				throw new EndOfStreamException();
			}
		}

		public void Skip(int n)
		{
			Need(n);
			_p += n;
		}

		public byte U8()
		{
			Need(1);
			return _b[_p++];
		}

		public bool Bool()
		{
			return U8() != 0;
		}

		public ushort U16()
		{
			Need(2);
			ushort v = BitConverter.ToUInt16(_b, _p);
			_p += 2;
			return v;
		}

		public int I32()
		{
			Need(4);
			int v = BitConverter.ToInt32(_b, _p);
			_p += 4;
			return v;
		}

		public uint U32()
		{
			return (uint)I32();
		}

		public long I64()
		{
			Need(8);
			long v = BitConverter.ToInt64(_b, _p);
			_p += 8;
			return v;
		}

		public ulong U64()
		{
			return (ulong)I64();
		}

		public float F32()
		{
			Need(4);
			float v = BitConverter.ToSingle(_b, _p);
			_p += 4;
			return v;
		}

		public double F64()
		{
			Need(8);
			double v = BitConverter.ToDouble(_b, _p);
			_p += 8;
			return v;
		}

		/// <summary>A BinaryWriter string: 7-bit encoded length, then UTF-8; cut to 80 characters.</summary>
		public string Str()
		{
			int len = 0;
			int shift = 0;
			while (true)
			{
				byte b = U8();
				len |= (b & 0x7F) << shift;
				if ((b & 0x80) == 0)
				{
					break;
				}
				shift += 7;
				if (shift > 28)
				{
					throw new InvalidDataException();
				}
			}
			Need(len);
			string s = Encoding.UTF8.GetString(_b, _p, Math.Min(len, 320));
			_p += len;
			return s.Length > 80 ? s.Substring(0, 80) + ".." : s;
		}
	}
}
