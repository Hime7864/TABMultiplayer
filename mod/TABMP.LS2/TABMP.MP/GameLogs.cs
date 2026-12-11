using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TABMP.Net;

namespace TABMP.MP;

/// <summary>
/// 0.20.0: every game's logs in a folder of their own, with every player's logs in it, so either player can send a
/// complete bug report, and a broken game's logs survive the next game.
/// <para>
/// logs\&lt;map&gt;_&lt;date&gt;\host, \client1, ... : the host names the folder when a game starts (a new map or a
/// loaded save; a resync stays in the same game) and tells the other players. Each PC writes its own role's folder:
/// its log from then on (<see cref="Log.SetCopy"/>, with the run's log so far at the top), the game's own log
/// (ZXLog.txt) and the text files of each recording (runs\&lt;run&gt;\*.txt). Every 20 s, and when a session ends, each
/// PC sends what is new in them to the other players (the host relays in a 3+ player game), who write them into that
/// player's folder. The newest <see cref="Keep"/> game folders are kept.
/// </para>
/// <para>
/// Sent text is anonymized first (<see cref="Privacy.Scrub"/>: this PC's user and machine names, the user folder and
/// public addresses). A file is sent from where its last send ended (logs) or whole when it changed (the rest); a player
/// who joins or rejoins gets everything again.
/// </para>
/// </summary>
public static class GameLogs
{
	/// <summary>How many game log folders are kept.</summary>
	public const int Keep = 10;

	private const double FlushMs = 20000.0;

	private const int ChunkBytes = 1048576;

	private const long MaxFileBytes = 209715200L;

	private const byte KindGame = 1;

	private const byte KindPart = 2;

	private const byte KindResend = 3;

	private sealed class Part
	{
		public byte[] Payload;

		public string Rel;

		/// <summary>A log: the offset sent up to. Otherwise -1 and <see cref="Stamp"/>.</summary>
		public long Upto = -1L;

		public string Stamp;
	}

	private static readonly object _lock = new object();

	private static readonly object _writeLock = new object();

	/// <summary>The current game's folder name (logs\&lt;GameId&gt;), or null outside a game.</summary>
	public static string GameId { get; private set; }

	private static string _gameDir;

	private static string _myRole;

	private static string _myDir;

	/// <summary>This PC's log in its folder (TABMP.log, or TABMP-2.log if an earlier run of this PC wrote one).</summary>
	private static string _logName;

	private static string _zxName;

	/// <summary>Own files: a log's bytes sent so far, or the stamp (length and time) of the last whole send.</summary>
	private static readonly Dictionary<string, long> _sentUpto = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

	private static readonly Dictionary<string, string> _sentStamp = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

	private static double _nextFlush;

	/// <summary>When this game's folder was set up, and the one before (other log files written since go into the folder).</summary>
	private static DateTime _startedUtc;

	private static DateTime _prevStartedUtc;

	private static Task<List<Part>> _prep;

	private static string _prepGame;

	/// <summary>Received parts are written in order on one background task.</summary>
	private static Task _writes = Task.CompletedTask;

	private static int _received;

	private static readonly Regex SafeName = new Regex("^[A-Za-z0-9 _.()+-]{1,80}$");

	private static readonly Regex RoleName = new Regex("^(host|client[1-7])$");

	private static readonly Stopwatch _clock = Stopwatch.StartNew();

	private static double Now => _clock.Elapsed.TotalMilliseconds;

	private static string LogsDir => LogDir.Of(Config.Current?.ModDir ?? AppDomain.CurrentDomain.BaseDirectory);

	/// <summary>The role folder of a player: host, client1, ...</summary>
	public static string RoleOf(int player)
	{
		if (player > 0)
		{
			return "client" + player;
		}
		return "host";
	}

	/// <summary>Host (or a recording): a new game starts - a new folder, named by the map and the time.</summary>
	public static void NewGame(string mapName)
	{
		string text = Regex.Replace(mapName ?? "", "[^A-Za-z0-9 _()+-]", "").Trim();
		if (text.Length == 0)
		{
			text = "Game";
		}
		if (text.Length > 50)
		{
			text = text.Substring(0, 50).Trim();
		}
		string text2 = text + "_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm", System.Globalization.CultureInfo.InvariantCulture);
		string text3 = text2;
		int num = 2;
		while (Directory.Exists(Path.Combine(LogsDir, text3)) && !string.Equals(text3, GameId, StringComparison.OrdinalIgnoreCase))
		{
			text3 = text2 + "-" + num++;
		}
		Start(text3, "host", mapName);
	}

	/// <summary>Sets this PC up for a game's folder: its role folder, the copy of its log, and the old folders cleaned up.</summary>
	private static void Start(string gameId, string role, string mapName)
	{
		lock (_lock)
		{
			if (string.Equals(gameId, GameId, StringComparison.OrdinalIgnoreCase) && role == _myRole)
			{
				return;
			}
			try
			{
				string text = Path.Combine(LogsDir, gameId);
				string text2 = Path.Combine(text, role);
				Directory.CreateDirectory(text2);
				GameId = gameId;
				_prevStartedUtc = _startedUtc;
				_startedUtc = DateTime.UtcNow;
				_gameDir = text;
				_myRole = role;
				_myDir = text2;
				_sentUpto.Clear();
				_sentStamp.Clear();
				_prep = null;
				// A rejoining player (a new run of the game) writes a log of its own next to the earlier one.
				int num = 1;
				while (File.Exists(Path.Combine(text2, LogFile(num))) && !string.Equals(Log.CopyPath, Path.Combine(text2, LogFile(num)), StringComparison.OrdinalIgnoreCase))
				{
					num++;
				}
				_logName = LogFile(num);
				_zxName = ((num == 1) ? "ZXLog.txt" : $"ZXLog-{num}.txt");
				Log.SetCopy(Path.Combine(text2, _logName));
				File.WriteAllText(Path.Combine(text2, "owner.txt"), $"machine={Environment.MachineName}\r\npid={Process.GetCurrentProcess().Id}\r\nrole={role}\r\nlog={_logName}\r\nversion={ModInfo.Version}\r\n");
				string path = Path.Combine(text, "game.txt");
				if (!File.Exists(path) || role == "host")
				{
					File.WriteAllText(path, $"game={gameId}\r\nmap={mapName ?? MapOf(gameId)}\r\nstarted={DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\nversion={ModInfo.Version}\r\n");
				}
				WriteSettings(text2);
				Log.Info($"Game logs: this game's logs go to logs\\{gameId}\\ ({role}: this PC; the other players' logs arrive in their folders)");
				_nextFlush = 0.0;
			}
			catch (Exception ex)
			{
				Log.Warn("Game logs: the game's log folder couldn't be made: " + ex.Message);
				return;
			}
		}
		Cleanup();
	}

	/// <summary>This PC's settings (TABMP.ini, TABMP_launcher.ini) as settings.txt in its folder, passwords hidden.</summary>
	private static void WriteSettings(string roleDir)
	{
		try
		{
			string text = Config.Current?.ModDir;
			if (string.IsNullOrEmpty(text))
			{
				return;
			}
			StringBuilder stringBuilder = new StringBuilder();
			string[] array = new string[2] { "TABMP.ini", "TABMP_launcher.ini" };
			foreach (string text2 in array)
			{
				string path = Path.Combine(text, text2);
				if (File.Exists(path))
				{
					stringBuilder.Append("[" + text2 + "]\r\n").Append(Privacy.HidePasswords(File.ReadAllText(path))).Append("\r\n");
				}
			}
			if (stringBuilder.Length > 0)
			{
				File.WriteAllText(Path.Combine(roleDir, "settings.txt"), stringBuilder.ToString());
			}
		}
		catch
		{
		}
	}

	private static string LogFile(int n)
	{
		if (n != 1)
		{
			return $"TABMP-{n}.log";
		}
		return "TABMP.log";
	}

	private static string MapOf(string gameId)
	{
		int num = gameId.LastIndexOf('_');
		num = ((num > 0) ? gameId.LastIndexOf('_', num - 1) : (-1));
		if (num <= 0)
		{
			return gameId;
		}
		return gameId.Substring(0, num);
	}

	/// <summary>Keeps the newest <see cref="Keep"/> game folders (those with a game.txt), never the current one.</summary>
	private static void Cleanup()
	{
		try
		{
			List<DirectoryInfo> list = (from d in new DirectoryInfo(LogsDir).GetDirectories()
				where File.Exists(Path.Combine(d.FullName, "game.txt"))
				orderby d.CreationTimeUtc descending
				select d).ToList();
			int num = 0;
			foreach (DirectoryInfo item in list.Skip(Keep))
			{
				if (string.Equals(item.Name, GameId, StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				try
				{
					item.Delete(recursive: true);
					num++;
				}
				catch
				{
				}
			}
			if (num > 0)
			{
				Log.Info($"Game logs: {num} older game log folder(s) removed (the newest {Keep} are kept)");
			}
		}
		catch
		{
		}
	}

	/// <summary>A session ended (a resync, leaving the level, a lost connection): its run's text files and the game's own log are copied in, and sent soon.</summary>
	public static void OnSessionEnd(string runDir)
	{
		string myDir;
		lock (_lock)
		{
			myDir = _myDir;
		}
		if (myDir == null)
		{
			return;
		}
		try
		{
			if (!string.IsNullOrEmpty(runDir) && Directory.Exists(runDir))
			{
				string fileName = Path.GetFileName(runDir.TrimEnd('\\', '/'));
				foreach (string item in Directory.GetFiles(runDir, "*.txt", SearchOption.AllDirectories))
				{
					string text = item.Substring(runDir.TrimEnd('\\', '/').Length + 1);
					string text2 = Path.Combine(myDir, "runs", fileName, text);
					Directory.CreateDirectory(Path.GetDirectoryName(text2));
					File.Copy(item, text2, overwrite: true);
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Game logs: copying the run's text files failed: " + ex.Message);
		}
		Diag.CopyGameLogTo(Path.Combine(myDir, _zxName ?? "ZXLog.txt"));
		CopyOtherLogs(myDir);
		_nextFlush = 0.0;
	}

	/// <summary>
	/// The other files in the logs folder written during this game (the map report, the behaviour-node table, ...): copied
	/// into this PC's folder (a map report is moved). Not the run logs (TABMP_*.log: this game's part is already there), the game's own log
	/// (ZXLog.txt) or the launcher's. "During this game" reaches back 10 minutes before the folder was made (the map
	/// report is written while the map is made), but not into the game before.
	/// </summary>
	private static void CopyOtherLogs(string myDir)
	{
		try
		{
			DateTime dateTime = _startedUtc.AddMinutes(-10.0);
			if (_prevStartedUtc > dateTime)
			{
				dateTime = _prevStartedUtc;
			}
			foreach (FileInfo item in new DirectoryInfo(LogsDir).GetFiles())
			{
				string name = item.Name;
				string text = item.Extension.ToLowerInvariant();
				if ((text != ".txt" && text != ".log") || name.StartsWith("TABMP_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("ZXLog_", StringComparison.OrdinalIgnoreCase) || !SafeName.IsMatch(name))
				{
					continue;
				}
				// A map report is written once per map: it moves into the game's folder (and goes with it after 10
				// games), so they don't pile up in logs\; one a game didn't take (it crashed first) goes after a day.
				bool flag = name.StartsWith("map-report-", StringComparison.OrdinalIgnoreCase);
				if (flag && _myRole != "host")
				{
					continue;   // the host makes the map (and two games on one PC share logs\)
				}
				if (item.LastWriteTimeUtc >= dateTime && item.Length <= 8388608)
				{
					string text2 = Path.Combine(myDir, name);
					if (flag)
					{
						File.Copy(item.FullName, text2, overwrite: true);
						item.Delete();
					}
					else
					{
						item.CopyTo(text2, overwrite: true);
					}
				}
				else if (flag && item.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1.0))
				{
					item.Delete();
				}
			}
		}
		catch
		{
		}
	}

	/// <summary>The game is closing: the game's own log is copied in (there is no time left to send it).</summary>
	public static void OnShutdown()
	{
		string myDir = _myDir;
		if (myDir != null)
		{
			Diag.CopyGameLogTo(Path.Combine(myDir, _zxName ?? "ZXLog.txt"));
		}
	}

	/// <summary>
	/// Every frame in co-op: the host tells the others which game this is, and each PC sends what is new in its files
	/// every 20 s (read and packed on a background task; sent here). <paramref name="send"/> sends one message to the
	/// other players and returns false if no one got it.
	/// </summary>
	public static void Frame(bool host, Func<byte[], bool> send)
	{
		string gameId = GameId;
		if (gameId == null)
		{
			return;
		}
		Task<List<Part>> prep = _prep;
		if (prep == null)
		{
			if (Now < _nextFlush)
			{
				return;
			}
			_prepGame = gameId;
			_prep = Task.Run(() => Prepare(gameId));
			return;
		}
		if (!prep.IsCompleted)
		{
			return;
		}
		_prep = null;
		_nextFlush = Now + FlushMs;
		if (prep.IsFaulted || prep.Result == null || _prepGame != GameId)
		{
			return;
		}
		if (host && !send(Message(KindGame, delegate(BinaryWriter w)
		{
			w.Write(gameId);
		})))
		{
			return;
		}
		SendParts(prep.Result, send);
	}

	private static int SendParts(List<Part> parts, Func<byte[], bool> send)
	{
		int num = 0;
		foreach (Part part in parts)
		{
			if (!send(part.Payload))
			{
				break;
			}
			num++;
			lock (_lock)
			{
				if (part.Upto >= 0)
				{
					_sentUpto[part.Rel] = part.Upto;
				}
				else
				{
					_sentStamp[part.Rel] = part.Stamp;
				}
			}
		}
		return num;
	}

	/// <summary>
	/// The game is closing (any way: the X, Alt+F4, the game's menu): the game's own log is copied in and everything not
	/// sent yet goes to the other players now, before the goodbye message. (A crash leaves this PC's own copy, written line
	/// by line; the others keep what they got up to 20 s before.)
	/// </summary>
	public static void FinalFlush(bool host, Func<byte[], bool> send)
	{
		string gameId = GameId;
		string myDir = _myDir;
		if (gameId == null || myDir == null)
		{
			return;
		}
		Diag.CopyGameLogTo(Path.Combine(myDir, _zxName ?? "ZXLog.txt"));
		CopyOtherLogs(myDir);
		try
		{
			List<Part> parts = Prepare(gameId);
			if (host && !send(Message(KindGame, delegate(BinaryWriter w)
			{
				w.Write(gameId);
			})))
			{
				Log.Info("Game logs: the other players aren't connected - this PC's logs stay in its own folder");
				return;
			}
			int num = SendParts(parts, send);
			Log.Info($"Game logs: the last of this PC's logs sent to the other players ({num} of {parts.Count} parts)");
		}
		catch (Exception ex)
		{
			Log.Warn("Game logs: sending the last logs failed: " + ex.Message);
		}
	}

	/// <summary>A player joined or rejoined: everyone sends all their files again (host: also tells the others).</summary>
	public static void ResendAll()
	{
		lock (_lock)
		{
			_sentUpto.Clear();
			_sentStamp.Clear();
			_nextFlush = 0.0;
		}
	}

	/// <summary>The message the host sends to make every player send all their files again.</summary>
	public static byte[] ResendMessage()
	{
		return Message(KindResend, delegate
		{
		});
	}

	private static byte[] Message(byte kind, Action<BinaryWriter> write)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
		binaryWriter.Write(kind);
		write(binaryWriter);
		binaryWriter.Flush();
		return memoryStream.ToArray();
	}

	/// <summary>Background: the parts to send - each log's new lines (in chunks) and each other file that changed.</summary>
	private static List<Part> Prepare(string gameId)
	{
		List<Part> list = new List<Part>();
		string myDir;
		string myRole;
		Dictionary<string, long> dictionary;
		Dictionary<string, string> dictionary2;
		lock (_lock)
		{
			myDir = _myDir;
			myRole = _myRole;
			dictionary = new Dictionary<string, long>(_sentUpto, StringComparer.OrdinalIgnoreCase);
			dictionary2 = new Dictionary<string, string>(_sentStamp, StringComparer.OrdinalIgnoreCase);
		}
		if (myDir == null || !Directory.Exists(myDir))
		{
			return list;
		}
		foreach (string item in Directory.GetFiles(myDir, "*", SearchOption.AllDirectories))
		{
			string text = item.Substring(myDir.Length + 1).Replace('\\', '/');
			string extension = Path.GetExtension(item).ToLowerInvariant();
			if ((extension != ".log" && extension != ".txt") || text == "owner.txt")
			{
				continue;
			}
			try
			{
				if (extension == ".log")
				{
					dictionary.TryGetValue(text, out var value);
					using FileStream fileStream = new FileStream(item, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
					long length = fileStream.Length;
					if (length < value)
					{
						value = 0L;
					}
					while (value < length)
					{
						int num = (int)Math.Min(ChunkBytes, length - value);
						byte[] array = new byte[num];
						fileStream.Position = value;
						int num2 = 0;
						while (num2 < num)
						{
							int num3 = fileStream.Read(array, num2, num - num2);
							if (num3 <= 0)
							{
								break;
							}
							num2 += num3;
						}
						// whole lines only (the last line may still be being written)
						int num4 = Array.LastIndexOf(array, (byte)10, num2 - 1);
						if (num4 < 0)
						{
							break;
						}
						int num5 = num4 + 1;
						list.Add(new Part
						{
							Rel = text,
							Upto = value + num5,
							Payload = PartMessage(gameId, myRole, text, value == 0, array, num5)
						});
						value += num5;
					}
				}
				else
				{
					FileInfo fileInfo = new FileInfo(item);
					if (fileInfo.Length > 8388608)
					{
						continue;
					}
					string text2 = $"{fileInfo.Length}/{fileInfo.LastWriteTimeUtc.Ticks}";
					if (!dictionary2.TryGetValue(text, out var value2) || !(value2 == text2))
					{
						byte[] array2;
						using (FileStream fileStream2 = new FileStream(item, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
						{
							array2 = new byte[Math.Min(fileStream2.Length, 8388608L)];
							int num6 = 0;
							while (num6 < array2.Length)
							{
								int num7 = fileStream2.Read(array2, num6, array2.Length - num6);
								if (num7 <= 0)
								{
									break;
								}
								num6 += num7;
							}
						}
						list.Add(new Part
						{
							Rel = text,
							Stamp = text2,
							Payload = PartMessage(gameId, myRole, text, start: true, array2, array2.Length)
						});
					}
				}
			}
			catch
			{
			}
		}
		return list;
	}

	/// <summary>A part: game, sender's role, file, whether it starts the file, and the anonymized text, compressed.</summary>
	private static byte[] PartMessage(string gameId, string role, string rel, bool start, byte[] data, int count)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(Privacy.Scrub(Encoding.UTF8.GetString(data, 0, count)));
		byte[] gz;
		using (MemoryStream memoryStream = new MemoryStream())
		{
			using (GZipStream gZipStream = new GZipStream(memoryStream, CompressionLevel.Optimal, leaveOpen: true))
			{
				gZipStream.Write(bytes, 0, bytes.Length);
			}
			gz = memoryStream.ToArray();
		}
		return Message(KindPart, delegate(BinaryWriter w)
		{
			w.Write(gameId);
			w.Write(role);
			w.Write(rel);
			w.Write(start);
			w.Write(gz.Length);
			w.Write(gz);
		});
	}

	/// <summary>A GameLog message from another player (main thread); <paramref name="myPlayer"/> is this PC's player number.</summary>
	public static void OnMessage(byte[] data, int myPlayer)
	{
		try
		{
			using BinaryReader binaryReader = new BinaryReader(new MemoryStream(data));
			switch (binaryReader.ReadByte())
			{
			case KindGame:
			{
				string text = binaryReader.ReadStringBounded(1024);
				if (SafeName.IsMatch(text) && !text.Contains(".."))
				{
					Start(text, RoleOf(myPlayer), null);
				}
				break;
			}
			case KindResend:
				ResendAll();
				break;
			case KindPart:
			{
				string gameId = binaryReader.ReadStringBounded(1024);
				string role = binaryReader.ReadStringBounded(1024);
				string rel = binaryReader.ReadStringBounded(1024);
				bool start = binaryReader.ReadBoolean();
				byte[] gz = binaryReader.ReadBlock();
				string gameDir;
				string myRole;
				lock (_lock)
				{
					gameDir = _gameDir;
					myRole = _myRole;
				}
				if (gameDir == null || !string.Equals(gameId, GameId, StringComparison.OrdinalIgnoreCase) || !RoleName.IsMatch(role) || role == myRole)
				{
					break;
				}
				string[] array = rel.Split('/');
				if (array.Length > 5 || array.Any((string p) => !SafeName.IsMatch(p) || p == "." || p == "..") || !(rel.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) || rel == "owner.txt")
				{
					break;
				}
				string roleDir = Path.Combine(gameDir, role);
				string path = Path.Combine(roleDir, Path.Combine(array));
				_writes = _writes.ContinueWith(delegate
				{
					Write(roleDir, path, start, gz);
				});
				break;
			}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Game logs: a log message from another player couldn't be read: " + ex.Message);
		}
	}

	/// <summary>Background: writes a received part (a new file, or added to the end of one).</summary>
	private static void Write(string roleDir, string path, bool start, byte[] gz)
	{
		try
		{
			// Two games on one PC (testing) share the logs folder: a role's folder written by another game running on
			// this PC is left to that game.
			if (OwnedByOtherGameHere(roleDir))
			{
				return;
			}
			byte[] array;
			using (MemoryStream memoryStream = new MemoryStream())
			{
				using (GZipStream gZipStream = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress))
				{
					// Bounded: a part that unpacks past the file limit is dropped like an over-size file.
					byte[] buffer = new byte[81920];
					int read;
					while ((read = gZipStream.Read(buffer, 0, buffer.Length)) > 0)
					{
						memoryStream.Write(buffer, 0, read);
						if (memoryStream.Length > MaxFileBytes)
						{
							return;
						}
					}
				}
				array = memoryStream.ToArray();
			}
			lock (_writeLock)
			{
				Directory.CreateDirectory(Path.GetDirectoryName(path));
				using FileStream fileStream = new FileStream(path, start ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
				if (fileStream.Length + array.Length <= MaxFileBytes)
				{
					fileStream.Write(array, 0, array.Length);
				}
			}
			if (Interlocked.Increment(ref _received) == 1)
			{
				Log.Info("Game logs: the other players' logs are arriving (" + Path.GetFileName(roleDir) + ")");
			}
		}
		catch
		{
		}
	}

	/// <summary>True if the role folder's owner.txt names another running game on this PC.</summary>
	private static bool OwnedByOtherGameHere(string roleDir)
	{
		try
		{
			string path = Path.Combine(roleDir, "owner.txt");
			if (!File.Exists(path))
			{
				return false;
			}
			string text = File.ReadAllText(path);
			Match match = Regex.Match(text, "machine=(.*)\\r?\\n");
			Match match2 = Regex.Match(text, "pid=(\\d+)");
			if (!match.Success || !match2.Success || !string.Equals(match.Groups[1].Value.Trim(), Environment.MachineName, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			int num = int.Parse(match2.Groups[1].Value);
			if (num == Process.GetCurrentProcess().Id)
			{
				return false;
			}
			try
			{
				return !Process.GetProcessById(num).HasExited;
			}
			catch
			{
				return false;
			}
		}
		catch
		{
			return false;
		}
	}
}
