using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using DXVision;

namespace TABMP;

/// <summary>
/// The hang watchdog, on a thread of its own that shares no lock with the game, the log or the network log. Four times
/// a second it notes itself in the <see cref="Blackbox"/>. When the main thread has run no frame for
/// <see cref="HangSeconds"/> s in a game (<see cref="LoadSeconds"/> s outside one: loads), it first marks the hang in
/// the black box (a memory write: no allocation, no lock, no file), then writes
/// logs\rpc-dump_&lt;role&gt;_&lt;time&gt;_freeze.txt part by part (each part is on disk before the next starts), every
/// step that could block bounded by a timeout on a helper thread: the player's last actions, the main thread's stack,
/// the CPU time of each thread of the process (a thread in an endless loop uses a whole core, a deadlocked one none),
/// the stacks of the other threads the mod and the engine keep, the session's state, the last network messages and
/// commands, and the last log lines. While the hang lasts it adds the main thread's stack again at 15 s and 60 s
/// (moving or stuck at one place); when the main thread comes back it notes how long it was stuck, in the report and
/// the log. The log line goes through a throwaway thread: the log's lock may be what the main thread is stuck on.
/// </summary>
public static class Watchdog
{
	public const double HangSeconds = 5.0;

	public const double LoadSeconds = 30.0;

	private static Thread _thread;

	private static volatile bool _stop;

	private static string _dir;

	private static string _tag;

	/// <summary>The main thread's last beat before the hang being reported (0: no hang).</summary>
	private static long _hangBeat;

	private static DateTime _hangFrom;

	private static StreamWriter _report;

	private static string _reportPath;

	/// <summary>The stacks added during this hang (at 15 s, at 60 s).</summary>
	private static int _again;

	private static double _mainCpuAtReport = -1.0;

	private static long _reportAt;

	private sealed class Probe
	{
		public volatile int Phase;
	}

	public static void Start(string logDir, string tag)
	{
		_dir = logDir;
		_tag = tag;
		_thread = new Thread(Loop)
		{
			IsBackground = true,
			Name = "TABMP watchdog",
			Priority = ThreadPriority.AboveNormal
		};
		_thread.Start();
	}

	public static void Stop()
	{
		_stop = true;
		CloseReport(null);
	}

	private static void Loop()
	{
		while (!_stop)
		{
			Thread.Sleep(250);
			try
			{
				Check();
			}
			catch
			{
			}
		}
	}

	private static void Check()
	{
		Blackbox.Watch();
		Thread main = Diag.MainThread;
		long beat = Diag.LastBeat;
		if (main == null || beat == 0L)
		{
			return;
		}
		long now = Stopwatch.GetTimestamp();
		double seconds = (double)(now - beat) / Stopwatch.Frequency;
		if (_hangBeat != 0L)
		{
			if (beat != _hangBeat)
			{
				Back((double)(beat - _hangBeat) / Stopwatch.Frequency);
			}
			else if ((_again == 0 && seconds >= 15.0) || (_again == 1 && seconds >= 60.0))
			{
				_again++;
				Again(main, seconds);
			}
			return;
		}
		if (seconds < (InGame() ? HangSeconds : LoadSeconds))
		{
			return;
		}
		DateTime noticed = DateTime.Now;
		DateTime last = noticed.AddSeconds(0.0 - seconds);
		_hangBeat = beat;
		_hangFrom = last;
		_again = 0;
		Blackbox.Hang(last, noticed);
		Report(main, last, noticed, seconds);
	}

	/// <summary>A co-op or solo game is running (the lockstep): frames come many times a second.</summary>
	private static bool InGame()
	{
		try
		{
			return TABMP.MP.Session.LockstepRunning;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>The freeze report (see the class summary).</summary>
	private static void Report(Thread main, DateTime last, DateTime noticed, double seconds)
	{
		string path = Path.Combine(_dir, string.Format(CultureInfo.InvariantCulture, "rpc-dump_{0}_{1:yyyyMMdd-HHmmss}_freeze.txt", _tag, noticed));
		StreamWriter w;
		try
		{
			w = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			w.AutoFlush = true;
		}
		catch (Exception ex)
		{
			Blackbox.HangNote($"the main thread has run no frame since {last:HH:mm:ss.fff}; the report couldn't be written: {ex.Message}");
			return;
		}
		_report = w;
		_reportPath = path;
		_mainCpuAtReport = MainCpuMs();
		_reportAt = Stopwatch.GetTimestamp();
		Blackbox.HangNote($"the main thread has run no frame since {last:HH:mm:ss.fff} (noticed {noticed:HH:mm:ss.fff}) - report {Path.GetFileName(path)}");
		Aside($"Freeze: the main thread has run no frame for {seconds:0} s - report: {path}");
		w.Write($"TABMP {ModInfo.Version} freeze report ({_tag})\r\n\r\n");
		w.Write($"The game's main thread has run no frame for {seconds:0.0} s: its last frame was at {last:HH:mm:ss.fff}, noticed at {noticed:HH:mm:ss.fff}.\r\n");
		w.Write($"Process up {Diag.Uptime.TotalMinutes:0.0} min; managed heap {GC.GetTotalMemory(forceFullCollection: false) / 1048576} MB; garbage collections so far gen0 {GC.CollectionCount(0)}, gen1 {GC.CollectionCount(1)}, gen2 {GC.CollectionCount(2)}; lockstep tick {TABMP.Net.NetLog.Tick}; in a tick {TABMP.Sim.Driver.InTick}.\r\n");
		w.Write("Reading it: a main thread that uses a whole core below is in an endless loop (its stack shows where); one that uses none waits - a deadlock: find the lock in its stack and the thread whose stack holds it.\r\n");
		w.Write($"\r\n--- input and commands (the last {Blackbox.CrumbLines}, newest last)\r\n{Blackbox.Recent(crumbs: true)}\r\n");
		w.Write("\r\n--- the main thread's stack\r\n" + Stack(main, 3000) + "\r\n");
		w.Write("\r\n--- CPU time of each thread of the process over 0.5 s (os thread id; \"main\" is the game's main thread)\r\n" + Bounded(() => Cpu(Diag.MainOsThread), 3000, "the CPU times") + "\r\n");
		w.Write("\r\n--- the other threads the mod and the engine keep\r\n" + OtherStacks(main) + "\r\n");
		w.Write("\r\n--- session\r\n" + Bounded(() => TABMP.Net.NetLog.Snapshot?.Invoke() ?? "(no session)", 1500, "the session's state").TrimEnd() + "\r\n");
		w.Write("\r\n--- the last network messages and commands, newest last\r\n" + Bounded(() => TABMP.Net.NetLog.Recent(80), 1500, "the network log").TrimEnd() + "\r\n");
		w.Write($"\r\n--- log (the last {Blackbox.LogLines} lines, newest last)\r\n{Blackbox.Recent(crumbs: false)}\r\n");
	}

	/// <summary>The hang goes on: the main thread's stack again (the same: stuck at one place; another: a long loop).</summary>
	private static void Again(Thread main, double seconds)
	{
		StreamWriter w = _report;
		if (w == null)
		{
			return;
		}
		try
		{
			string cpu = "";
			double ms = MainCpuMs();
			if (ms >= 0.0 && _mainCpuAtReport >= 0.0)
			{
				double wall = (double)(Stopwatch.GetTimestamp() - _reportAt) * 1000.0 / Stopwatch.Frequency;
				cpu = $" It used {ms - _mainCpuAtReport:0} ms of CPU in the last {wall / 1000.0:0} s.";
			}
			w.Write($"\r\n--- {DateTime.Now:HH:mm:ss.fff}: still no frame after {seconds:0} s.{cpu} The main thread's stack now:\r\n{Stack(main, 3000)}\r\n");
		}
		catch
		{
		}
	}

	/// <summary>The main thread ran a frame again.</summary>
	private static void Back(double stuck)
	{
		string text = $"the main thread was stuck for {stuck:0.0} s, from {_hangFrom:HH:mm:ss.fff} to {DateTime.Now:HH:mm:ss.fff}";
		Blackbox.HangNote(text + ((_reportPath != null) ? (" - report " + Path.GetFileName(_reportPath)) : ""));
		Aside("Freeze over: " + text + ((_reportPath != null) ? (" - report: " + _reportPath) : ""));
		CloseReport($"\r\n--- {DateTime.Now:HH:mm:ss.fff}: the main thread ran a frame again: {text}.\r\n");
		_hangBeat = 0L;
	}

	private static void CloseReport(string last)
	{
		StreamWriter w = _report;
		_report = null;
		_reportPath = null;
		if (w == null)
		{
			return;
		}
		try
		{
			if (last != null)
			{
				w.Write(last);
			}
			w.Dispose();
		}
		catch
		{
		}
	}

	/// <summary>Logs from a throwaway thread: the watchdog never waits for the log's lock.</summary>
	private static void Aside(string text)
	{
		try
		{
			new Thread((ThreadStart)delegate
			{
				Log.Warn(text);
			})
			{
				IsBackground = true,
				Name = "TABMP watchdog log"
			}.Start();
		}
		catch
		{
		}
	}

	/// <summary>Runs <paramref name="f"/> on a helper thread; gives up after <paramref name="ms"/> (the helper is left).</summary>
	private static string Bounded(Func<string> f, int ms, string what)
	{
		string result = null;
		Exception error = null;
		Thread t = new Thread((ThreadStart)delegate
		{
			try
			{
				result = f();
			}
			catch (Exception ex)
			{
				error = ex;
			}
		})
		{
			IsBackground = true,
			Name = "TABMP watchdog helper"
		};
		t.Start();
		if (!t.Join(ms))
		{
			return $"({what}: no answer within {ms / 1000.0:0.#} s - given up; what it waits for is held by a stuck thread)";
		}
		if (error != null)
		{
			return $"({what} failed: {error.GetType().Name}: {error.Message})";
		}
		return result ?? "(none)";
	}

	/// <summary>
	/// A thread's stack, taken while it is suspended for a moment (Thread.Suspend is obsolete, but the only way in .NET
	/// Framework to read another thread's stack). The helper resumes it; if the helper doesn't come back in time, the
	/// watchdog resumes it, so a stack never leaves a thread stopped.
	/// </summary>
	private static string Stack(Thread t, int ms)
	{
		if (t == null)
		{
			return "(none)";
		}
		if (!t.IsAlive)
		{
			return "(the thread has ended)";
		}
		Probe probe = new Probe();
		string text = Bounded(delegate
		{
#pragma warning disable CS0618
			t.Suspend();
			probe.Phase = 1;
			try
			{
				return new StackTrace(t, needFileInfo: false).ToString().TrimEnd();
			}
			finally
			{
				try
				{
					t.Resume();
				}
				catch
				{
				}
				probe.Phase = 2;
			}
#pragma warning restore CS0618
		}, ms, "the stack");
		if (probe.Phase == 1)
		{
			try
			{
#pragma warning disable CS0618
				t.Resume();
#pragma warning restore CS0618
			}
			catch
			{
			}
			text += "\r\n(the thread was resumed by the watchdog)";
		}
		return text;
	}

	/// <summary>The stacks of the threads the mod and the engine keep (identical stacks once, with every thread's name).</summary>
	private static string OtherStacks(Thread main)
	{
		List<Thread> threads = new List<Thread>();
		void Add(object o)
		{
			if (o is Thread t)
			{
				threads.Add(t);
			}
			else if (o is IEnumerable<Thread> many)
			{
				threads.AddRange(many);
			}
		}
		const BindingFlags flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		try
		{
			Add(typeof(TABMP.Sim.TilePhase).GetField("_workers", flags)?.GetValue(null));
			Add(typeof(TABMP.Sim.DrawTrace).GetField("_worker", flags)?.GetValue(null));
			Add(typeof(TABMP.Net.NetLog).GetField("_writer", flags)?.GetValue(null));
			Add(Diag.StatsThread);
			Add(typeof(DXSoundSystem).GetField("_TaskSoundSystem", flags)?.GetValue(null));
			DXGame game = DXGame.Current;
			if (game != null)
			{
				Add(typeof(DXGame).GetField("_ThreadPhysic", flags)?.GetValue(game));
			}
		}
		catch (Exception ex)
		{
			return "(the threads couldn't be listed: " + ex.Message + ")";
		}
		StringBuilder sb = new StringBuilder();
		Dictionary<string, List<string>> byStack = new Dictionary<string, List<string>>();
		List<string> order = new List<string>();
		Stopwatch budget = Stopwatch.StartNew();
		int left = 0;
		foreach (Thread t in threads.Distinct())
		{
			if (t == null || t == main || !t.IsAlive)
			{
				continue;
			}
			if (budget.ElapsedMilliseconds > 15000)
			{
				left++;
				continue;
			}
			string stack = Stack(t, 2000);
			if (!byStack.TryGetValue(stack, out List<string> names))
			{
				names = (byStack[stack] = new List<string>());
				order.Add(stack);
			}
			names.Add(string.IsNullOrEmpty(t.Name) ? ("managed thread " + t.ManagedThreadId) : (t.Name + " (managed " + t.ManagedThreadId + ")"));
		}
		foreach (string stack in order)
		{
			sb.Append(string.Join(", ", byStack[stack])).Append(":\r\n").Append(stack).Append("\r\n\r\n");
		}
		if (left > 0)
		{
			sb.Append($"({left} more threads left out: the stacks took too long)\r\n");
		}
		return (sb.Length == 0) ? "(none running)" : sb.ToString().TrimEnd();
	}

	/// <summary>The CPU each thread of the process used over half a second, busiest first.</summary>
	private static string Cpu(int mainOs)
	{
		Dictionary<int, double> before = Times(out _);
		Thread.Sleep(500);
		Dictionary<int, double> after = Times(out Dictionary<int, string> states);
		StringBuilder sb = new StringBuilder();
		int shown = 0;
		foreach (KeyValuePair<int, double> item in after.OrderByDescending((KeyValuePair<int, double> k) => k.Value - (before.TryGetValue(k.Key, out double b) ? b : k.Value)))
		{
			double used = item.Value - (before.TryGetValue(item.Key, out double b0) ? b0 : item.Value);
			bool isMain = item.Key == mainOs;
			if (!isMain && (shown >= 30 || used < 1.0))
			{
				continue;
			}
			shown++;
			sb.Append($"  {item.Key,6}{(isMain ? " main" : "     ")}  {used,4:0} ms of 500, {item.Value / 1000.0,8:0.0} s in all, {(states.TryGetValue(item.Key, out string st) ? st : "?")}\r\n");
		}
		sb.Append($"  ({after.Count} threads in all; the others used under 1 ms)");
		return sb.ToString();
	}

	private static Dictionary<int, double> Times(out Dictionary<int, string> states)
	{
		Dictionary<int, double> times = new Dictionary<int, double>();
		states = new Dictionary<int, string>();
		using Process p = Process.GetCurrentProcess();
		foreach (ProcessThread t in p.Threads)
		{
			try
			{
				times[t.Id] = t.TotalProcessorTime.TotalMilliseconds;
				states[t.Id] = (t.ThreadState == System.Diagnostics.ThreadState.Wait) ? ("waiting (" + t.WaitReason + ")") : t.ThreadState.ToString().ToLowerInvariant();
			}
			catch
			{
			}
		}
		return times;
	}

	/// <summary>The main thread's CPU time so far in ms, or -1.</summary>
	private static double MainCpuMs()
	{
		try
		{
			int id = Diag.MainOsThread;
			using Process p = Process.GetCurrentProcess();
			foreach (ProcessThread t in p.Threads)
			{
				if (t.Id == id)
				{
					return t.TotalProcessorTime.TotalMilliseconds;
				}
			}
		}
		catch
		{
		}
		return -1.0;
	}
}
