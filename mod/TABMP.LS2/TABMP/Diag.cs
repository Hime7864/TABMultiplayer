using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using TABMP.Sim;

namespace TABMP;

/// <summary>
/// Diagnostics that run alongside the game: a background thread logs performance every 10 s ("stats" and "stats+"
/// lines), copies the game's own log to logs\ZXLog_*.txt and checks that only one engine was loaded. It also counts
/// every first-chance exception by kind, so the log shows what the game throws (and how often) without failing on it.
/// A main thread that stops running frames is the <see cref="Watchdog"/>'s (its own thread: the stats sampling here
/// can't hold it up).
/// </summary>
public static class Diag
{
	private sealed class ExInfo
	{
		public long Count;
	}

	/// <summary>The counters at one stats sample; the next sample's difference gives the rates.</summary>
	private struct Sample
	{
		public double Wall;

		public double GameTime;

		public long Ticks;

		public int Frames;

		/// <summary>The process's CPU time in seconds, every thread (with <see cref="Wall"/>: logical processors busy).</summary>
		public double Cpu;
	}

	private static readonly Process _self = Process.GetCurrentProcess();

	/// <summary>The process's CPU time in seconds so far, every thread.</summary>
	public static double ProcessCpuSeconds()
	{
		lock (_self)
		{
			_self.Refresh();
			return _self.TotalProcessorTime.TotalSeconds;
		}
	}

	private static Config _cfg;

	private static string _modDir;

	private static string _tag;

	private static Thread _thread;

	private static volatile bool _stop;

	private static readonly Stopwatch _clock = Stopwatch.StartNew();

	private static int _shutdown;

	private static readonly ConcurrentDictionary<string, ExInfo> _ex = new ConcurrentDictionary<string, ExInfo>();

	private static long _exTotal;

	/// <summary>Exceptions that mean the graphics device is lost (see <see cref="Session"/>'s load waits); read with Interlocked.</summary>
	public static long RenderErrors;

	[ThreadStatic]
	/// <summary>Stops the first-chance handler from re-entering itself (its own work can throw).</summary>
	private static bool _inHandler;

	private static Type _tGame;

	private static PropertyInfo _pCurrent;

	private static PropertyInfo _pScene;

	private static PropertyInfo _pGameTime;

	private static PropertyInfo _pPaused;

	private static FieldInfo _fIA;

	private static FieldInfo _fEntities;

	private static FieldInfo _fLogFile;

	private static PropertyInfo _pRenderIt;

	private static bool _tagged;

	private static readonly Dictionary<string, long> _exPrev = new Dictionary<string, long>();

	/// <summary>The exception kind of the last burst: its next occurrence is logged with a stack trace.</summary>
	private static volatile string _sampleKey;

	private static volatile Thread _main;

	/// <summary>The main thread's Windows thread id (for the CPU times in a freeze report).</summary>
	private static int _mainOs;

	/// <summary>The Stopwatch timestamp of the main thread's last frame (<see cref="Heartbeat"/>).</summary>
	private static long _beat;

	/// <summary>The game's main thread (null until its first frame).</summary>
	internal static Thread MainThread => _main;

	internal static int MainOsThread => _mainOs;

	/// <summary>The Stopwatch timestamp of the main thread's last frame; 0: none yet.</summary>
	internal static long LastBeat => Interlocked.Read(ref _beat);

	internal static Thread StatsThread => _thread;

	internal static TimeSpan Uptime => _clock.Elapsed;

	[DllImport("kernel32.dll")]
	private static extern int GetCurrentThreadId();

	public static string Md5(byte[] b)
	{
		using MD5 mD = MD5.Create();
		return string.Concat(from x in mD.ComputeHash(b)
			select x.ToString("x2"));
	}

	/// <summary>Logs the runtime, OS and core count (core count matters: the multi-core simulation and its tiles).</summary>
	public static void LogEnvironment()
	{
		Log.Info($"CLR {Environment.Version}, .NET Framework {NetFrameworkVersion()}, 64-bit process={Environment.Is64BitProcess}, " + $"OS {Environment.OSVersion}, cores={Environment.ProcessorCount}");
	}

	private static string NetFrameworkVersion()
	{
		try
		{
			using RegistryKey registryKey = Registry.LocalMachine.OpenSubKey("SOFTWARE\\Microsoft\\NET Framework Setup\\NDP\\v4\\Full");
			object arg = registryKey?.GetValue("Release");
			object arg2 = registryKey?.GetValue("Version");
			return $"{arg2} (release {arg})";
		}
		catch (Exception ex)
		{
			return "? (" + ex.Message + ")";
		}
	}

	/// <summary>Logs every assembly load - shows which engine copy was loaded and from where.</summary>
	public static void WatchAssemblyLoads()
	{
		AppDomain.CurrentDomain.AssemblyLoad += delegate(object s, AssemblyLoadEventArgs e)
		{
			string text;
			try
			{
				text = (e.LoadedAssembly.IsDynamic ? "(dynamic)" : (string.IsNullOrEmpty(e.LoadedAssembly.Location) ? "(from bytes)" : e.LoadedAssembly.Location));
			}
			catch
			{
				text = "?";
			}
			Log.Info("Assembly loaded: " + e.LoadedAssembly.FullName + " " + text);
		};
	}

	/// <summary>
	/// Counts every first-chance exception by type and throwing method; the first of each kind is logged with a stack.
	/// The game throws a lot in normal play (and catches it), so only new kinds and bursts are logged.
	/// </summary>
	private static void OnFirstChance(object sender, FirstChanceExceptionEventArgs e)
	{
		if (_inHandler)
		{
			return;
		}
		_inHandler = true;
		try
		{
			Interlocked.Increment(ref _exTotal);
			Exception exception = e.Exception;
			// These are what the game throws when Windows has reset the graphics device (e.g. after Alt+Tab).
			if ((exception is ArgumentException && exception.TargetSite?.Name == "get_Width") || exception.GetType().Name == "Direct3D9Exception")
			{
				Interlocked.Increment(ref RenderErrors);
			}
			MethodBase methodBase = null;
			try
			{
				methodBase = exception.TargetSite;
			}
			catch
			{
			}
			string text = exception.GetType().FullName + " @ " + ((methodBase == null) ? "?" : (methodBase.DeclaringType?.FullName + "::" + methodBase.Name));
			bool fresh = false;
			Interlocked.Increment(ref _ex.GetOrAdd(text, delegate
			{
				fresh = true;
				return new ExInfo();
			}).Count);
			if (fresh && _ex.Count <= 200)
			{
				Log.Warn("First-chance exception (first of its kind): " + text + ": " + exception.Message + "\r\n" + new StackTrace(1, fNeedFileInfo: false).ToString().TrimEnd());
			}
			else if (_sampleKey == text)
			{
				_sampleKey = null;
				Log.Warn("Exception burst sample: " + text + ": " + exception.Message + "\r\n" + new StackTrace(1, fNeedFileInfo: false).ToString().TrimEnd());
			}
		}
		catch
		{
		}
		finally
		{
			_inHandler = false;
		}
	}

	/// <summary>Finds the engine's members the stats read, by reflection (Diag is loaded before DXVision).</summary>
	private static bool BindEngine()
	{
		if (_tGame != null)
		{
			return true;
		}
		Assembly dXVision = Embedded.DXVision;
		if (dXVision == null)
		{
			return false;
		}
		try
		{
			Type type = dXVision.GetType("DXVision.DXGame", throwOnError: true);
			_pCurrent = type.GetProperty("Current", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			_pScene = type.GetProperty("Scene", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			_pGameTime = type.GetProperty("GameTime", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			_pPaused = type.GetProperty("Paused", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			_fIA = type.GetField("IAIteration", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			_fEntities = type.GetField("_Entities", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			_pRenderIt = dXVision.GetType("DXVision.DXScene", throwOnError: true).GetProperty("Render_Iteration", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			_fLogFile = dXVision.GetType("DXVision.DXLog", throwOnError: true).GetField("_FileName", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			_tGame = type;
			return true;
		}
		catch (Exception ex)
		{
			Log.Warn("Engine stats unavailable: " + ex.Message);
			_tGame = typeof(object);
			return false;
		}
	}

	/// <summary>Reads the game's tick count, game time, frame count, entity count and pause flag.</summary>
	private static bool TrySample(out Sample s, out int entities, out bool paused)
	{
		s = default(Sample);
		entities = -1;
		paused = false;
		if (!BindEngine() || _pCurrent == null)
		{
			return false;
		}
		object value = _pCurrent.GetValue(null);
		if (value == null)
		{
			return false;
		}
		s.Wall = _clock.Elapsed.TotalSeconds;
		s.Cpu = ProcessCpuSeconds();
		s.Ticks = (long)_fIA.GetValue(value);
		s.GameTime = (double)_pGameTime.GetValue(value);
		object value2 = _pScene.GetValue(value);
		s.Frames = ((value2 != null) ? ((int)_pRenderIt.GetValue(value2)) : 0);
		try
		{
			entities = (_fEntities.GetValue(value) as ICollection)?.Count ?? (-1);
		}
		catch
		{
		}
		try
		{
			paused = (bool)_pPaused.GetValue(value);
		}
		catch
		{
		}
		return true;
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetWindowText(IntPtr h, StringBuilder s, int n);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool SetWindowText(IntPtr h, string s);

	/// <summary>Adds "[TABMP version: engine]" to the game window's title once the window exists, so a screenshot tells which build it was.</summary>
	private static void TagWindow()
	{
		if (_tagged || _beat == 0L || Stopwatch.GetTimestamp() - Interlocked.Read(ref _beat) > Stopwatch.Frequency)
		{
			return;
		}
		try
		{
			IntPtr mainWindowHandle = Process.GetCurrentProcess().MainWindowHandle;
			if (!(mainWindowHandle == IntPtr.Zero))
			{
				StringBuilder stringBuilder = new StringBuilder(512);
				GetWindowText(mainWindowHandle, stringBuilder, stringBuilder.Capacity);
				string text = stringBuilder.ToString();
				string text2 = ("  [TABMP " + TABMP.ModInfo.Version + ": ") + ((Embedded.DXVisionSource == "rebuilt") ? "REBUILT" : ((Embedded.DXVisionSource == "woven") ? "WOVEN" : "ORIGINAL")) + " engine]";
				if (!text.Contains("[TABMP"))
				{
					SetWindowText(mainWindowHandle, text + text2);
				}
				else
				{
					_tagged = true;
				}
			}
		}
		catch
		{
		}
	}

	/// <summary>Starts the exception counting, the diagnostics thread and the watchdog.</summary>
	public static void Start(Config cfg, string modDir, string tag)
	{
		_cfg = cfg;
		_modDir = modDir;
		_tag = tag;
		Blackbox.LogLastRun();
		AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
		_thread = new Thread(Loop)
		{
			IsBackground = true,
			Name = "TABMP diagnostics",
			Priority = ThreadPriority.BelowNormal
		};
		_thread.Start();
		Watchdog.Start(LogDir.Of(modDir), tag);
	}

	/// <summary>The network counters at the last stats line (<see cref="LogNetLoad"/>).</summary>
	private static long _netMsgOut, _netBytesOut, _netWrites, _netMsgIn, _netBytesIn;

	/// <summary>
	/// The network load since the last stats line, all connections together: messages, socket writes (the packets sent)
	/// and KB per second each way, and per tick run. Nothing is logged without a connection or traffic; the first call
	/// only takes the counters (<paramref name="seconds"/> 0).
	/// </summary>
	private static void LogNetLoad(double seconds, long ticks)
	{
		long msgOut = Interlocked.Read(ref TABMP.Net.Peer.TotalMessagesSent);
		long bytesOut = Interlocked.Read(ref TABMP.Net.Peer.TotalBytesSent);
		long writes = Interlocked.Read(ref TABMP.Net.Peer.TotalWrites);
		long msgIn = Interlocked.Read(ref TABMP.Net.Peer.TotalMessagesReceived);
		long bytesIn = Interlocked.Read(ref TABMP.Net.Peer.TotalBytesReceived);
		long dMsgOut = msgOut - _netMsgOut, dBytesOut = bytesOut - _netBytesOut, dWrites = writes - _netWrites;
		long dMsgIn = msgIn - _netMsgIn, dBytesIn = bytesIn - _netBytesIn;
		_netMsgOut = msgOut;
		_netBytesOut = bytesOut;
		_netWrites = writes;
		_netMsgIn = msgIn;
		_netBytesIn = bytesIn;
		int live = Volatile.Read(ref TABMP.Net.Peer.LiveConnections);
		if (seconds <= 0.0 || (live == 0 && dMsgOut == 0 && dMsgIn == 0))
		{
			return;
		}
		string perTick = (ticks > 0) ? $"; per tick: sent {(double)dMsgOut / ticks:F1} msg / {(double)dBytesOut / ticks:F0} B in {(double)dWrites / ticks:F1} writes, received {(double)dMsgIn / ticks:F1} msg / {(double)dBytesIn / ticks:F0} B" : "";
		Log.Info($"net: {live} connection(s); sent {dMsgOut / seconds:F1} msg/s in {dWrites / seconds:F1} writes/s, {dBytesOut / 1024.0 / seconds:F2} KB/s; received {dMsgIn / seconds:F1} msg/s, {dBytesIn / 1024.0 / seconds:F2} KB/s" + perTick);
	}

	/// <summary>The diagnostics thread: title every second, engine check after 20 s, stats every 10 s, game log copy every 30 s.</summary>
	private static void Loop()
	{
		Sample sample = default(Sample);
		bool flag = false;
		long num = 0L;
		int num2 = 0;
		bool flag2 = false;
		long val = 0L;
		long num3 = 0L;
		long num4 = 0L;
		double num5 = 0.0;
		double num6 = 0.0;
		double num7 = 0.0;
		int num8 = 0;
		int num9 = 0;
		int num10 = 0;
		long num17 = 0L;
		double num18 = 0.0;
		double num19 = 0.0;
		double num20 = 0.0;
		double num21 = 0.0;
		double num22 = 0.0;
		double num23 = 0.0;
		double num24 = 0.0;
		double num25 = 0.0;
		double num26 = 0.0;
		double num27 = 0.0;
		double num28 = 0.0;
		double num29 = 0.0;
		long num30 = 0L;
		long num31 = 0L;
		while (!_stop)
		{
			Thread.Sleep(1000);
			num2++;
			TagWindow();
			if (!flag2 && num2 >= 20)
			{
				flag2 = true;
				CheckEngineCopies();
			}
			if (num2 % 10 == 0)
			{
				try
				{
					if (TrySample(out var s, out var entities, out var paused))
					{
						val = Math.Max(val, s.Ticks);
						if (flag)
						{
							double num11 = s.Wall - sample.Wall;
							long num12 = Interlocked.Read(ref _exTotal);
							Log.Info($"stats: logic {(double)(s.Ticks - sample.Ticks) / num11:F1} ticks/s, {(double)(s.Frames - sample.Frames) / num11:F1} fps, " + $"game time x{(s.GameTime - sample.GameTime) / 1000.0 / num11:F2} of wall, tick {s.Ticks}, entities {entities}, " + $"tick {Driver.AvgTickMs:F1} ms avg, paused={paused}, exceptions {num12} (+{num12 - num}), managed heap {GC.GetTotalMemory(forceFullCollection: false) / 1048576} MB, cpu {(s.Cpu - sample.Cpu) / num11:F2} of {Environment.ProcessorCount}");
							long ticksTimed = Driver.TicksTimed;
							long checksumsTaken = Driver.ChecksumsTaken;
							int num13 = GC.CollectionCount(0);
							int num14 = GC.CollectionCount(1);
							int num15 = GC.CollectionCount(2);
							long stallFrames = Driver.StallFrames;
							if (ticksTimed > num3)
							{
								double num16 = ticksTimed - num3;
								long dChecks = checksumsTaken - num17;
								string checksumText = (dChecks > 0) ? $"checksum {(Driver.ChecksumMsSum - num7) / dChecks:F2} ms per check, every {Config.Current.ChecksumInterval} ticks" : "no checksum taken";
								Log.Info($"stats+: tick {(Driver.TickMsSum - num5) / num16:F1} ms avg / {Driver.MaxTickMs:F0} ms max over {num16:F0} ticks " + $"(of it: waiting for the frame's scene update {(Driver.LockWaitMs - num6) / num16:F1} ms, {checksumText}); " + $"frames waiting for the other player +{stallFrames - num4}; GCs gen0 +{num13 - num8}, gen1 +{num14 - num9}, gen2 +{num15 - num10}; cores {TABMP.Game.Hardware.Cores} of {Environment.ProcessorCount}" + ((TABMP.Sim.PhysicsStep.AsyncSteps > 0) ? $"; physics step on its own thread {TABMP.Sim.PhysicsStep.AsyncStepTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / TABMP.Sim.PhysicsStep.AsyncSteps:F1} ms avg ({TABMP.Sim.PhysicsStep.AsyncSteps} steps; frames waited {TABMP.Sim.PhysicsStep.AsyncWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F0} ms in all)" : ""));
								double frames = s.Frames - sample.Frames;
								Log.Info($"tick parts (ms avg): systems {(Driver.PhaseSystemsMs - num18) / num16:F2}, local {(Driver.PhaseLocalMs - num19) / num16:F2} ({(Driver.PhaseLocalEntities - num30) / num16:F0} ents, {(Driver.PhaseLocalPlain - num31) / num16:F0} plain), tiles {(Driver.PhaseTilesMs - num20) / num16:F2}, shared {(Driver.PhaseSharedMs - num21) / num16:F2}, sprites {(Driver.PhaseSpritesMs - num22) / num16:F2}, event {(Driver.PhaseEventMs - num23) / num16:F2}, finish {(Driver.PhaseFinishMs - num24) / num16:F2}, paths {(Driver.PhasePathsMs - num25) / num16:F2}, interp {(Driver.PhaseInterpMs - num26) / num16:F2}, after {(Driver.PhaseAfterMs - num27) / num16:F2}, checksum {(Driver.PhaseChecksumMs - num28) / num16:F2}; physics wait {((frames > 0.0) ? (Driver.PhasePhysicsWaitMs - num29) / frames : 0.0):F1} ms/frame");
								num18 = Driver.PhaseSystemsMs;
								num19 = Driver.PhaseLocalMs;
								num20 = Driver.PhaseTilesMs;
								num21 = Driver.PhaseSharedMs;
								num22 = Driver.PhaseSpritesMs;
								num23 = Driver.PhaseEventMs;
								num24 = Driver.PhaseFinishMs;
								num25 = Driver.PhasePathsMs;
								num26 = Driver.PhaseInterpMs;
								num27 = Driver.PhaseAfterMs;
								num28 = Driver.PhaseChecksumMs;
								num29 = Driver.PhasePhysicsWaitMs;
								num30 = Driver.PhaseLocalEntities;
								num31 = Driver.PhaseLocalPlain;
							}
							num3 = ticksTimed;
							num5 = Driver.TickMsSum;
							num6 = Driver.LockWaitMs;
							num7 = Driver.ChecksumMsSum;
							num17 = checksumsTaken;
							num4 = stallFrames;
							num8 = num13;
							num9 = num14;
							num10 = num15;
							// The max is per stats interval.
							Driver.MaxTickMs = 0.0;
							if (num12 - num > 1000)
							{
								LogBurst(num12 - num);
							}
							num = num12;
							LogNetLoad(num11, s.Ticks - sample.Ticks);
						}
						else
						{
							LogNetLoad(0.0, 0L);
						}
						sample = s;
						flag = true;
					}
				}
				catch (Exception ex)
				{
					Log.Warn("stats failed: " + ex.Message);
				}
			}
			if (num2 % 30 == 0)
			{
				CopyGameLog();
			}
		}
	}

	/// <summary>More than 1000 exceptions in 10 s: logs the kinds that grew most since the last burst.</summary>
	private static void LogBurst(long n)
	{
		List<KeyValuePair<string, long>> list = new List<KeyValuePair<string, long>>();
		foreach (KeyValuePair<string, ExInfo> item in _ex)
		{
			_exPrev.TryGetValue(item.Key, out var value);
			long num = item.Value.Count - value;
			_exPrev[item.Key] = item.Value.Count;
			if (num > 0)
			{
				list.Add(new KeyValuePair<string, long>(item.Key, num));
			}
		}
		list.Sort((KeyValuePair<string, long> a, KeyValuePair<string, long> b) => b.Value.CompareTo(a.Value));
		Log.Warn($"Exception burst: {n} in 10 s - " + string.Join("; ", from r in list.Take(4)
			select $"{r.Value} x {r.Key}"));
		if (list.Count > 0)
		{
			_sampleKey = list[0].Key;
		}
	}

	/// <summary>Called by the main thread every frame (from the session's Pump).</summary>
	public static void Heartbeat()
	{
		if (_main == null)
		{
			_mainOs = GetCurrentThreadId();
			_main = Thread.CurrentThread;
		}
		Interlocked.Exchange(ref _beat, Stopwatch.GetTimestamp());
		Blackbox.Frame();
	}

	/// <summary>Two loaded copies of DXVision would mean the mod's hooks and the game use different engines: the run is invalid.</summary>
	private static void CheckEngineCopies()
	{
		Assembly[] array = (from a in AppDomain.CurrentDomain.GetAssemblies()
			where a.GetName().Name == "DXVision"
			select a).ToArray();
		if (array.Length == 1)
		{
			Log.Info("Engine check: exactly one DXVision loaded (" + Embedded.DXVisionSource + ", md5 " + Embedded.DXVisionMd5 + ")");
		}
		else
		{
			Log.Error($"Engine check: {array.Length} copies of DXVision are loaded - the results of this run are not valid");
		}
	}

	/// <summary>Copies the game's own log (DXLog's file) next to the mod's log, so one folder holds everything.</summary>
	private static void CopyGameLog()
	{
		try
		{
			if (!BindEngine() || _fLogFile == null)
			{
				return;
			}
			string text = _fLogFile.GetValue(null) as string;
			if (string.IsNullOrEmpty(text) || !File.Exists(text))
			{
				return;
			}
			string path = LogDir.File(_modDir, "ZXLog_" + _tag + ".txt");
			using FileStream fileStream = new FileStream(text, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using FileStream destination = new FileStream(path, FileMode.Create, FileAccess.Write);
			fileStream.CopyTo(destination);
		}
		catch
		{
		}
	}

	/// <summary>0.20.0: copies the game's own log (DXLog's file) to <paramref name="path"/> (a game's log folder); false if it couldn't.</summary>
	public static bool CopyGameLogTo(string path)
	{
		try
		{
			if (!BindEngine() || _fLogFile == null)
			{
				return false;
			}
			string text = _fLogFile.GetValue(null) as string;
			if (string.IsNullOrEmpty(text) || !File.Exists(text))
			{
				return false;
			}
			using FileStream fileStream = new FileStream(text, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using FileStream destination = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
			fileStream.CopyTo(destination);
			return true;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>At exit: final engine check, game log copy and the exception summary (most frequent kinds first). Runs once.</summary>
	public static void Shutdown(string why)
	{
		if (Interlocked.Exchange(ref _shutdown, 1) != 0)
		{
			return;
		}
		_stop = true;
		// 0.24.6: the listening socket goes first, so a shutdown that blocks later still leaves the port free.
		try
		{
			TABMP.MP.Session.Instance?.ReleaseListener();
		}
		catch
		{
		}
		Watchdog.Stop();
		TABMP.Net.NetLog.Shutdown();
		try
		{
			CheckEngineCopies();
			CopyGameLog();
			TABMP.MP.GameLogs.OnShutdown();
			Log.Info($"Shutdown ({why}) after {_clock.Elapsed.TotalMinutes:F1} min. First-chance exceptions: {Interlocked.Read(ref _exTotal)} in total, {_ex.Count} kinds:");
			foreach (KeyValuePair<string, ExInfo> item in _ex.OrderByDescending((KeyValuePair<string, ExInfo> k) => k.Value.Count).Take(60))
			{
				Log.Info($"  {item.Value.Count,8}  {item.Key}");
			}
		}
		catch
		{
		}
		// last: a clean exit, so the next start doesn't report this run
		Blackbox.Close(why);
	}
}
