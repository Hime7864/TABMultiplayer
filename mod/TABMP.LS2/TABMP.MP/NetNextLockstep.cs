using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TABMP.Net;
using TABMP.NetNext.Lockstep;
using NetNextCommand = TABMP.NetNext.Protocol.Command;

namespace TABMP.MP;

/// <summary>
/// Integrates the redesigned TABMP.NetNext lockstep core into the mod's 3+ player path (--netnext).
///
/// It keeps the mod's existing <see cref="Peer"/>, start state, checksums, roster and resync, but replaces the
/// per-tick host frame with NetNext's sparse commit/watermark buffer:
/// <list type="bullet">
/// <item>Every player commits its own commands for tick n + delay, or sends a watermark when it has none.</item>
/// <item>The host forwards the new commits/watermarks in one batch per tick; no per-player relay.</item>
/// <item>A tick runs when every active player has committed through it, so the command order is the same on every PC.</item>
/// </list>
/// The old <see cref="LockstepHub"/> remains the default; this path is opt-in with --netnext.
/// </summary>
public sealed class NetNextLockstep : ILockstep
{
	private sealed class Entry
	{
		public byte Player;
		public long Tick;
		public uint Seq;
		public bool Watermark;
		public NetNextCommand[] Commands;
	}

	private readonly Session _session;
	private readonly LockstepBuffer _buffer;
	private readonly bool _host;
	private readonly int _me;
	private readonly int[] _roster;
	private readonly List<Entry> _batch = new List<Entry>();
	private readonly object _lock = new object();

	/// <summary>The highest tick whose commands the host has already put on the wire for each player.</summary>
	private readonly long[] _forwardedThrough = new long[Config.MaxPlayers];

	/// <summary>Commits that skipped ticks; kept for the stats line.</summary>
	public int Gaps;
	int ILockstep.Gaps => Gaps;

	public NetNextLockstep(Session session, int me, bool host, int delay, long startTick, IEnumerable<int> players)
	{
		_session = session;
		_me = me;
		_host = host;
		_roster = (players ?? Enumerable.Empty<int>()).Concat(new[] { me }).Distinct().OrderBy(p => p).ToArray();
		_buffer = new LockstepBuffer(me, _roster.Where(p => p != me), delay, startTick, true);
		for (int i = 0; i < _forwardedThrough.Length; i++)
		{
			_forwardedThrough[i] = -1L;
		}
	}

	public long NextTick => _buffer.NextTick;

	public int Delay => _buffer.Delay;

	public void SetDelay(int delay)
	{
		_buffer.SetDelay(delay);
	}

	public int[] Players
	{
		get { return _roster.Where(p => _buffer.IsIn(p)).ToArray(); }
	}

	public bool InAt(int player, long tick)
	{
		return _buffer.InAt(player, tick);
	}

	public void Drop(int player, long afterTick)
	{
		lock (_lock)
		{
			_batch.RemoveAll(e => e.Player == player && e.Tick > afterTick);
		}
		_buffer.Drop(player, afterTick);
	}

	/// <summary>Host: the highest tick already forwarded for a player; a leave must not cut before it.</summary>
	public long ForwardedThrough(int player)
	{
		return (player >= 0 && player < _forwardedThrough.Length) ? _forwardedThrough[player] : -1L;
	}

	public void AddPlayer(int player, long committedThrough)
	{
		_buffer.AddPlayer(player, committedThrough);
	}

	public bool Has(long tick, ushort kind)
	{
		return _buffer.Has(tick, kind);
	}

	public void Preload(IDictionary<long, List<NetCommand>> byTick, long lastTick)
	{
		throw new NotSupportedException("NetNextLockstep: replays use Lockstep");
	}

	public void ReceiveRemote(long tick, List<NetCommand> cmds)
	{
		throw new NotSupportedException("NetNextLockstep: the host receives NetCommit, a player receives NetBatch");
	}

	public void Queue(ushort kind, byte[] data, long issueTime)
	{
		_buffer.Queue(kind, data, issueTime);
	}

	public bool CanRun(long tick)
	{
		return _buffer.CanRun(tick);
	}

	public bool WaitingForPartner(long tick)
	{
		return _buffer.WaitingForPartner(tick);
	}

	public int[] WaitingFor(long tick)
	{
		return _buffer.WaitingFor(tick);
	}

	public (long tick, List<NetCommand> cmds) CommitFor(long tick)
	{
		long commitTick = tick + Delay;
		if (commitTick <= _buffer.Committed(_me))
		{
			return (-1L, null);
		}
		bool watermark = _buffer.PendingCount == 0;
		NetNextCommand[] commands;
		uint seq;
		bool ok;
		if (watermark)
		{
			ok = _buffer.CommitWatermark(commitTick, out seq);
			commands = Array.Empty<NetNextCommand>();
		}
		else
		{
			ok = _buffer.CommitLocal(commitTick, out commands, out seq);
		}
		if (!ok)
		{
			return (-1L, null);
		}
		if (_host)
		{
			AddBatch(_me, commitTick, seq, watermark, commands);
			FlushBatch();
		}
		else
		{
			_session.NetNextSendCommit(delegate(BinaryWriter w)
			{
				WriteCommit(w, commitTick, seq, watermark, commands);
			});
		}
		return (-1L, null);
	}

	public List<NetCommand> Take(long tick)
	{
		NetNextCommand[] commands = _buffer.Take(tick);
		List<NetCommand> list = new List<NetCommand>(commands.Length);
		for (int i = 0; i < commands.Length; i++)
		{
			NetNextCommand c = commands[i];
			list.Add(new NetCommand
			{
				Player = c.Player,
				Kind = c.Kind,
				IssueTime = c.IssueTime,
				Seq = c.Seq,
				Data = c.Data ?? Array.Empty<byte>()
			});
		}
		return list;
	}

	/// <summary>Host: a player's commit or watermark arrived on its connection.</summary>
	public void ReceiveCommit(int player, BinaryReader r)
	{
		long tick;
		uint seq;
		bool watermark;
		NetNextCommand[] commands;
		ReadCommit(r, out tick, out seq, out watermark, out commands);
		if (!_buffer.InAt(player, tick))
		{
			return;
		}
		if (watermark)
		{
			_buffer.ReceiveWatermark(player, tick, seq);
		}
		else
		{
			_buffer.ReceiveCommit(player, tick, commands, seq);
		}
		AddBatch(player, tick, seq, watermark, commands);
	}

	/// <summary>Player: the host's batch of new commits/watermarks.</summary>
	public void ReceiveBatch(BinaryReader r)
	{
		int hostDelay = r.ReadInt32();
		if (hostDelay > 0)
		{
			_buffer.SetDelay(hostDelay);
		}
		int count = r.ReadUInt16();
		for (int i = 0; i < count; i++)
		{
			byte player;
			long tick;
			uint seq;
			bool watermark;
			NetNextCommand[] commands;
			ReadEntry(r, out player, out tick, out seq, out watermark, out commands);
			if (player == _me)
			{
				continue;
			}
			if (watermark)
			{
				_buffer.ReceiveWatermark(player, tick, seq);
			}
			else
			{
				_buffer.ReceiveCommit(player, tick, commands, seq);
			}
		}
	}

	private void AddBatch(int player, long tick, uint seq, bool watermark, NetNextCommand[] commands)
	{
		lock (_lock)
		{
			_batch.Add(new Entry
			{
				Player = (byte)player,
				Tick = tick,
				Seq = seq,
				Watermark = watermark,
				Commands = commands ?? Array.Empty<NetNextCommand>()
			});
		}
	}

	private void FlushBatch()
	{
		Entry[] entries;
		lock (_lock)
		{
			if (_batch.Count == 0)
			{
				return;
			}
			entries = _batch.Where(e => _buffer.InAt(e.Player, e.Tick)).ToArray();
			_batch.Clear();
		}
		if (entries.Length == 0)
		{
			return;
		}
		_session.NetNextSendBatch(delegate(BinaryWriter w)
		{
			w.Write(_buffer.Delay);
			w.Write((ushort)entries.Length);
			for (int i = 0; i < entries.Length; i++)
			{
				WriteEntry(w, entries[i]);
			}
		});
		for (int i = 0; i < entries.Length; i++)
		{
			Entry e = entries[i];
			if (e.Tick > _forwardedThrough[e.Player])
			{
				_forwardedThrough[e.Player] = e.Tick;
			}
		}
	}

	private static void WriteEntry(BinaryWriter w, Entry e)
	{
		w.Write(e.Player);
		w.Write(e.Tick);
		w.Write(e.Seq);
		w.Write(e.Watermark);
		WriteCommands(w, e.Commands);
	}

	private static void ReadEntry(BinaryReader r, out byte player, out long tick, out uint seq, out bool watermark, out NetNextCommand[] commands)
	{
		player = r.ReadByte();
		tick = r.ReadInt64();
		seq = r.ReadUInt32();
		watermark = r.ReadBoolean();
		commands = ReadCommands(r);
	}

	internal static void WriteCommit(BinaryWriter w, long tick, uint seq, bool watermark, NetNextCommand[] commands)
	{
		w.Write(tick);
		w.Write(seq);
		w.Write(watermark);
		WriteCommands(w, commands);
	}

	internal static void ReadCommit(BinaryReader r, out long tick, out uint seq, out bool watermark, out NetNextCommand[] commands)
	{
		tick = r.ReadInt64();
		seq = r.ReadUInt32();
		watermark = r.ReadBoolean();
		commands = ReadCommands(r);
	}

	private static void WriteCommands(BinaryWriter w, NetNextCommand[] commands)
	{
		int count = commands == null ? 0 : commands.Length;
		if (count > ushort.MaxValue)
		{
			throw new InvalidDataException("too many commands");
		}
		w.Write((ushort)count);
		for (int i = 0; i < count; i++)
		{
			NetNextCommand c = commands[i];
			byte[] data = c.Data ?? Array.Empty<byte>();
			w.Write(c.Kind);
			w.Write(c.IssueTime);
			w.Write(c.Seq);
			w.Write(data.Length);
			w.Write(data);
		}
	}

	private static NetNextCommand[] ReadCommands(BinaryReader r)
	{
		int count = r.ReadUInt16();
		NetNextCommand[] commands = new NetNextCommand[count];
		for (int i = 0; i < count; i++)
		{
			ushort kind = r.ReadUInt16();
			long issueTime = r.ReadInt64();
			uint seq = r.ReadUInt32();
			int length = r.ReadInt32();
			if (length < 0 || length > 1024 * 1024)
			{
				throw new InvalidDataException("command data length " + length);
			}
			byte[] data = r.ReadBytes(length);
			if (data.Length != length)
			{
				throw new EndOfStreamException();
			}
			NetNextCommand c = new NetNextCommand(kind, issueTime, seq, data);
			commands[i] = c;
		}
		return commands;
	}
}
