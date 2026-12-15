using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// The performance panel (Ctrl+Shift+L while a game runs): what every part of the frame and of the tick costs, the
/// worker threads' load, the costliest systems and entity types, and the process's CPU by thread. Averages over the
/// last second; written to the log every 10 s while it shows. It reads timings only (<see cref="Perf"/>,
/// <see cref="Driver"/>, <see cref="TilePhase"/>, the process's threads), never game state. Main thread only.
/// </summary>
internal static class PerfPanel
{
	private const int Z = int.MaxValue - 390;

	/// <summary>How often the numbers are remade (once a second: averages over that second).</summary>
	private const double UpdateMs = 1000.0;

	/// <summary>How often the panel's lines go to the log while it shows.</summary>
	private const double LogMs = 10000.0;

	/// <summary>A part's share of its frame or tick from which it is shown yellow, and red.</summary>
	private const double YellowShare = 0.15;

	private const double RedShare = 0.3;

	private static readonly Stopwatch Clock = Stopwatch.StartNew();

	private static readonly Instrument Board = new Instrument("PerfPanel", "ENGINE ROOM    /    LAST SECOND", "Ctrl+Shift+L", 900, 22);

	private static double _lastBuild = -1.0;

	private static double _lastLog = -1.0;

	private static bool _visible;

	private static bool _key;

	private static readonly Color Yellow = Color.FromArgb(255, 208, 99);

	private static readonly Color Red = Color.FromArgb(250, 147, 109);

	/// <summary>The counters at one update; the panel shows the differences between two.</summary>
	private sealed class Snap
	{
		public double At;

		public readonly long[] Frame = new long[(int)Perf.F.Count];

		public long Frames;

		public readonly double[] Tick = new double[Driver.PhaseNames.Length];

		public long Ticks;

		public double TickMs;

		public double LockWaitMs;

		public long LocalEnts;

		public long LocalPlain;

		public long Units;

		public readonly long[] PassBatches = new long[(int)TilePhase.Pass.Count];

		public readonly long[] PassTicks = new long[(int)TilePhase.Pass.Count];

		public readonly long[] PassJobs = new long[(int)TilePhase.Pass.Count];

		public long TickCpu;

		public long PhysSteps;

		public long PhysTicks;

		public int Gc0;

		public int Gc1;

		public int Gc2;

		public double Cpu;

		public long Sampled;
	}

	private static Snap _prev;

	private static Process _proc;

	/// <summary>Each thread's CPU seconds at the last update, by Windows thread id.</summary>
	private static readonly Dictionary<int, double> _threadCpu = new Dictionary<int, double>();

	/// <summary>Every frame of a running game (the game-logic patch calls it after the other overlays).</summary>
	public static void Frame(DXGame g)
	{
		Session s = Session.Instance;
		DXScene scene = g?.Scene;
		try
		{
			Perf.NoteThread(Perf.RoleMain);
			if (s == null || scene == null || LoadScreen.Active || !Session.LockstepRunning)
			{
				_key = false;
				Close();
				return;
			}
			bool down = false;
			try
			{
				down = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.L);
			}
			catch
			{
			}
			if (down && !_key)
			{
				_visible = !_visible;
				Log.Info("Performance panel " + (_visible ? "shown" : "hidden") + " (Ctrl+Shift+L)");
			}
			_key = down;
			if (!_visible)
			{
				Close();
				return;
			}
			if (!Perf.Detail)
			{
				// opened: the systems and entity types are timed from now on; what was left from before is dropped
				Perf.Detail = true;
				Perf.TakeSystems();
				Perf.TakeTypes();
				_prev = null;
				_lastBuild = -1.0;
				_lastLog = -1.0;
			}
			double now = Clock.Elapsed.TotalMilliseconds;
			if (_lastBuild < 0.0 || now - _lastBuild >= UpdateMs)
			{
				Build(now);
				_lastBuild = now;
			}
			Board.Draw(scene, Z, NetPanel.Bottom, wide: true);
		}
		catch (Exception e)
		{
			Log.Warn("Performance panel: " + e.Message);
			Close();
		}
	}

	/// <summary>Hidden: nothing extra is timed.</summary>
	private static void Close()
	{
		Perf.Detail = false;
		Board.Hide();
	}

	/// <summary>The counters now.</summary>
	private static Snap Take(double now)
	{
		Snap snap = new Snap
		{
			At = now,
			Frames = Perf.Frames,
			Ticks = Driver.TicksTimed,
			TickMs = Driver.TickMsSum,
			LockWaitMs = Driver.LockWaitMs,
			LocalEnts = Driver.PhaseLocalEntities,
			LocalPlain = Driver.PhaseLocalPlain,
			Units = Driver.PhaseSharedUnits,
			TickCpu = Perf.TickCpu,
			PhysSteps = PhysicsStep.AsyncSteps,
			PhysTicks = PhysicsStep.AsyncStepTicks,
			Gc0 = GC.CollectionCount(0),
			Gc1 = GC.CollectionCount(1),
			Gc2 = GC.CollectionCount(2),
			Sampled = Perf.SampledTicks
		};
		Array.Copy(Perf.Frame, snap.Frame, snap.Frame.Length);
		Array.Copy(TilePhase.PassBatches, snap.PassBatches, snap.PassBatches.Length);
		Array.Copy(TilePhase.PassTicks, snap.PassTicks, snap.PassTicks.Length);
		Array.Copy(TilePhase.PassJobTicks, snap.PassJobs, snap.PassJobs.Length);
		Driver.ReadPhases(snap.Tick);
		if (_proc == null)
		{
			_proc = Process.GetCurrentProcess();
		}
		_proc.Refresh();
		snap.Cpu = _proc.TotalProcessorTime.TotalSeconds;
		return snap;
	}

	/// <summary>CPU seconds since the last call by thread role (index: other 0, main, sim workers).</summary>
	private static double[] ThreadCpu()
	{
		double[] byRole = new double[3];
		Dictionary<uint, int> roles = Perf.Roles();
		HashSet<int> seen = new HashSet<int>();
		foreach (ProcessThread pt in _proc.Threads)
		{
			try
			{
				int id = pt.Id;
				double total = pt.TotalProcessorTime.TotalSeconds;
				seen.Add(id);
				if (_threadCpu.TryGetValue(id, out double last))
				{
					roles.TryGetValue((uint)id, out int role);
					byRole[(role >= 0 && role < byRole.Length) ? role : 0] += Math.Max(0.0, total - last);
				}
				_threadCpu[id] = total;
			}
			catch
			{
				// the thread ended meanwhile
			}
		}
		foreach (int gone in _threadCpu.Keys.Where((int id) => !seen.Contains(id)).ToList())
		{
			_threadCpu.Remove(gone);
		}
		return byRole;
	}

	/// <summary>Remakes the lines from the last second's differences (once a second).</summary>
	private static void Build(double now)
	{
		Snap cur = Take(now);
		double[] cpuBy = ThreadCpu();
		Board.Begin();
		Snap a = _prev;
		_prev = cur;
		if (a == null)
		{
			Board.Add(0, 0, 1, "Measuring frame and tick costs...", "", Instrument.Gold, heading: true);
			return;
		}
		int column = 0;
		int row = 0;
		void Add(string label, string value, Color color, bool heading = false)
		{
			Board.Add(row++, column, 3, label, value, color, heading);
		}
		void Head(string label, string value) => Add(label, value, Instrument.Gold, true);
		bool log = _lastLog < 0.0 || now - _lastLog >= LogMs;
		if (log)
		{
			_lastLog = now;
			Log.Info("perf: Performance, last second (Ctrl+Shift+L hides)");
		}
		double secs = Math.Max(0.001, (cur.At - a.At) / 1000.0);
		long frames = Math.Max(1L, cur.Frames - a.Frames);
		long ticks = Math.Max(1L, cur.Ticks - a.Ticks);
		long sampled = cur.Sampled - a.Sampled;
		double F(Perf.F part)
		{
			return Perf.Ms(cur.Frame[(int)part] - a.Frame[(int)part]) / frames;
		}
		// CPU: the process, and by thread. The tick runs on a pool thread that runs other work too, so it is measured
		// itself; the physics step's own thread is busy for its step's time.
		double busy = (cur.Cpu - a.Cpu) / secs;
		double main = cpuBy[Perf.RoleMain] / secs;
		double workers = cpuBy[Perf.RoleWorker] / secs;
		double tick = (cur.TickCpu - a.TickCpu) / 1E7 / secs;
		double physicsStep = Perf.Ms(cur.PhysTicks - a.PhysTicks) / 1000.0 / secs;
		double rest = Math.Max(0.0, busy - main - workers - tick - physicsStep);
		int cores = Environment.ProcessorCount;
		double small = (cur.Gc0 - a.Gc0) / secs;
		double medium = (cur.Gc1 - a.Gc1) / secs;
		double full = (cur.Gc2 - a.Gc2) / secs;
		long heap = GC.GetTotalMemory(forceFullCollection: false) / 1048576;
		Add("CPU   /   busy cores", $"{busy:0.0} of {cores}", Share(busy, cores), true);
		Add("Workers / tick / main", $"{workers:0.0} / {tick:0.0} / {main:0.0}", Instrument.Ivory);
		Add("Physics / other", $"{physicsStep:0.0} / {rest:0.0}", Share(rest, busy));
		Add("GC/s   0 / 1 / 2", $"{small:0.0} / {medium:0.0} / {full:0.0}", Instrument.Ivory);
		Add("Managed heap", $"{heap} MB", Instrument.Ivory);
		if (log)
		{
			Log.Info($"perf: CPU {busy:0.0} of {cores} logical processors busy");
			Log.Info($"perf:   sim workers {workers:0.0}, the tick {tick:0.0}, main thread {main:0.0}, physics step {physicsStep:0.0}");
			Log.Info($"perf:   the rest {rest:0.0}: the engine's per-frame work on pool threads, sound, network, garbage collection");
			Log.Info($"perf:   garbage collections a second: {small:0.0} small, {medium:0.0} medium, {full:0.0} full; heap {heap} MB");
		}
		// the frame (main thread)
		double frame = F(Perf.F.Frame);
		double hook = F(Perf.F.Hook);
		double pump = F(Perf.F.Pump);
		double ticksStarted = F(Perf.F.Ticks);
		Head("FRAME", $"{frame:0.00} ms   {frames / secs:0} fps");
		if (log) Log.Info($"perf: FRAME {frame:0.00} ms, {frames / secs:0} a second");
		void Part(string label, double ms, string description = null)
		{
			Add(label, $"{ms:0.00}", Share(ms, frame));
			if (log) Log.Info($"perf:   {description ?? label} {ms:0.00}");
		}
		void Pair(string label, double first, double second) =>
			Add(label, $"{first:0.00} / {second:0.00}", Share(Math.Max(first, second), frame));
		double clientSim = F(Perf.F.ClientSimDraw) + F(Perf.F.ClientSimRestore);
		Part("Scene / draw / tick wait", Math.Max(0.0, frame - hook - clientSim), "engine: scene, drawing, waiting for the tick");
		Part("Between-tick units", clientSim, "players' units between ticks");
		Part("physics step wait", F(Perf.F.PhysicsJoin));
		double net = F(Perf.F.Network);
		double colonies = F(Perf.F.Colonies);
		double supplies = F(Perf.F.Supplies);
		double pings = F(Perf.F.Pings);
		double markers = F(Perf.F.Markers);
		double ghosts = F(Perf.F.Ghosts);
		double cursors = F(Perf.F.Cursors);
		double coopHud = F(Perf.F.CoopHud);
		double autoSave = F(Perf.F.AutoSave);
		Part("network in", net);
		Part("colonies", colonies);
		Pair("Supplies / pings", supplies, pings);
		Pair("Markers / ghosts", markers, ghosts);
		Pair("Cursors / co-op HUD", cursors, coopHud);
		Add("Auto-save", $"{autoSave:0.00}", Share(autoSave, frame));
		if (log)
		{
			Log.Info($"perf:   supplies {supplies:0.00}, pings {pings:0.00}, markers {markers:0.00}");
			Log.Info($"perf:   ghosts {ghosts:0.00}, cursors {cursors:0.00}, co-op panel {coopHud:0.00}, auto-save {autoSave:0.00}");
		}
		Part("rest of the session", Math.Max(0.0, pump - net - colonies - supplies - pings - markers - ghosts - cursors - coopHud - autoSave));
		double tickWait = F(Perf.F.TickWait);
		double between = F(Perf.F.TickBetween);
		double physics = F(Perf.F.TickPhysics);
		double colonyStats = F(Perf.F.ColonyStats);
		double commands = F(Perf.F.TickCommands);
		Part("starting ticks", ticksStarted);
		double startRest = Math.Max(0.0, ticksStarted - tickWait - between - physics - colonyStats - commands);
		Pair("Tick wait / events", tickWait, between);
		Pair("Physics / colony stats", physics, colonyStats);
		Pair("Commands / other", commands, startRest);
		if (log)
		{
			Log.Info($"perf:     waiting for the last tick {tickWait:0.00}, events {between:0.00}, physics {physics:0.00}");
			Log.Info($"perf:     colony stats {colonyStats:0.00}, commands {commands:0.00}, rest {startRest:0.00}");
		}
		double flush = F(Perf.F.Flush);
		Part("network out", flush);
		double info = F(Perf.F.Info);
		double loading = F(Perf.F.LoadScreen);
		double invite = F(Perf.F.Invite);
		double syncHint = F(Perf.F.SyncHint);
		double netPanel = F(Perf.F.NetPanel);
		Pair("Info / loading", info, loading);
		Pair("Invite / sync hint", invite, syncHint);
		if (log) Log.Info($"perf:   info {info:0.00}, loading screen {loading:0.00}, invite {invite:0.00}, sync hint {syncHint:0.00}, network panel {netPanel:0.00}");
		double panel = F(Perf.F.Panel);
		double hookRest = Math.Max(0.0, hook - F(Perf.F.PhysicsJoin) - pump - ticksStarted - flush - info - loading - invite - syncHint - netPanel - panel);
		Pair("Net / perf panels", netPanel, panel);
		Add("Other hook work", $"{hookRest:0.00}", Share(hookRest, frame));
		if (log) Log.Info($"perf:   this panel {panel:0.00}, rest of the hook {hookRest:0.00}");
		// the tick (logic task)
		column = 1;
		row = 0;
		double tickMs = (cur.TickMs - a.TickMs) / ticks;
		Head("TICK", $"{tickMs:0.00} ms   {(cur.Ticks - a.Ticks) / secs:0.0} ticks/s");
		if (log) Log.Info($"perf: TICK {tickMs:0.00} ms, {(cur.Ticks - a.Ticks) / secs:0.0} a second");
		double timed = 0.0;
		for (int i = 0; i < cur.Tick.Length; i++)
		{
			double ms = (cur.Tick[i] - a.Tick[i]) / ticks;
			timed += ms;
			string name = Driver.PhaseNames[i];
			string extra = name == "units" ? $" ({(cur.Units - a.Units) / ticks})" : "";
			Add(name + extra, $"{ms:0.00}", Share(ms, tickMs));
			if (name == "local entities")
			{
				long updated = (cur.LocalEnts - a.LocalEnts) / ticks;
				long plain = (cur.LocalPlain - a.LocalPlain) / ticks;
				Add("Updated / plain", $"{updated} / {plain}", Instrument.Ivory);
				if (log) extra = $" ({updated} updated, {plain} plain)";
			}
			if (log) Log.Info($"perf:   {name} {ms:0.00}{extra}");
		}
		double lockWait = (cur.LockWaitMs - a.LockWaitMs) / ticks;
		double untimed = Math.Max(0.0, tickMs - timed - lockWait);
		Add("Frame wait / untimed", $"{lockWait:0.00} / {untimed:0.00}", Share(lockWait, tickMs));
		if (log) Log.Info($"perf:   waiting for the frame {lockWait:0.00}, untimed {untimed:0.00}");
		// the worker threads, by pass: the tick's time in each and the workers' CPU in its jobs
		long batches = 0L;
		double inBatches = 0.0;
		double jobs = 0.0;
		for (int p = 0; p < (int)TilePhase.Pass.Count; p++)
		{
			batches += cur.PassBatches[p] - a.PassBatches[p];
			inBatches += Perf.Ms(cur.PassTicks[p] - a.PassTicks[p]) / ticks;
			jobs += Perf.Ms(cur.PassJobs[p] - a.PassJobs[p]) / ticks;
		}
		int physicsRow = row;
		column = 2;
		row = 0;
		Head($"WORKERS   {TilePhase.Threads}", $"{(double)batches / ticks:0} batches/tick");
		Add("Wall / CPU ms", $"{inBatches:0.00} / {jobs:0.00}", Instrument.Ivory);
		Head("PASS", "Wall / CPU / threads");
		if (log) Log.Info($"perf: WORKERS {TilePhase.Threads}: {(double)batches / ticks:0} batches a tick, {inBatches:0.00} ms of the tick in them, {jobs:0.00} ms of CPU in their jobs");
		for (int p = 0; p < (int)TilePhase.Pass.Count; p++)
		{
			if (cur.PassBatches[p] == a.PassBatches[p])
			{
				continue;
			}
			double wall = Perf.Ms(cur.PassTicks[p] - a.PassTicks[p]) / ticks;
			double cpu = Perf.Ms(cur.PassJobs[p] - a.PassJobs[p]) / ticks;
			string threads = wall > 0 ? $"{cpu / wall:0.0}" : "--";
			Add(((TilePhase.Pass)p).ToString(), $"{wall:0.00} / {cpu:0.00} / {threads}", Share(cpu, jobs));
			if (log)
			{
				string busyThreads = wall > 0 ? $" ({threads} threads busy)" : "";
				Log.Info($"perf:   {PassName((TilePhase.Pass)p)} {wall:0.00} ms of the tick, {cpu:0.00} ms of CPU{busyThreads}");
			}
		}
		long steps = cur.PhysSteps - a.PhysSteps;
		if (steps > 0)
		{
			double stepMs = Perf.Ms(cur.PhysTicks - a.PhysTicks) / steps;
			Board.Add(physicsRow, 1, 3, "PHYSICS STEP", $"{stepMs:0.00} ms   {steps / secs:0.0}/s", Instrument.Gold, heading: true);
			if (log) Log.Info($"perf: PHYSICS STEP on its own thread: {stepMs:0.00} ms, {steps / secs:0.0} a second");
		}
		// the costliest systems and entity types
		List<KeyValuePair<string, long>> systems = Perf.TakeSystems();
		if (systems.Count > 0)
		{
			Head("SYSTEMS", "start + end   ms/tick");
			if (log) Log.Info("perf: SYSTEMS, ms a tick (start + finish):");
			foreach (KeyValuePair<string, long> kv in systems.OrderByDescending((KeyValuePair<string, long> k) => k.Value).Take(6))
			{
				double ms = Perf.Ms(kv.Value) / ticks;
				Add(kv.Key, $"{ms:0.00}", Share(ms, tickMs));
				if (log) Log.Info($"perf:   {kv.Key} {ms:0.00}");
			}
		}
		List<KeyValuePair<Type, long[]>> types = Perf.TakeTypes();
		if (types.Count > 0 && sampled > 0)
		{
			Head("ENTITIES   1:10", "n x us = CPU ms/tick");
			if (log) Log.Info("perf: ENTITY TYPES, CPU ms a tick on all threads (1 tick in 10 timed):");
			foreach (KeyValuePair<Type, long[]> kv in types.OrderByDescending((KeyValuePair<Type, long[]> k) => k.Value[1]).Take(8))
			{
				double ms = Perf.Ms(kv.Value[1]) / sampled;
				double us = Perf.Ms(kv.Value[1]) * 1000.0 / Math.Max(1L, kv.Value[0]);
				string name = G.ReadableTypeName(kv.Key) ?? kv.Key.Name;
				Add(name, $"{kv.Value[0] / sampled} x {us:0.0} = {ms:0.00}", Instrument.Ivory);
				if (log) Log.Info($"perf:   {name}: {kv.Value[0] / sampled} x {us:0.0} us = {ms:0.00}");
			}
		}
	}

	private static string PassName(TilePhase.Pass pass)
	{
		switch (pass)
		{
		case TilePhase.Pass.Classify:
			return "sorting the entity list (units, effects, scenery)";
		case TilePhase.Pass.Sort:
			return "units in id order per tile";
		case TilePhase.Pass.Units:
			return "unit updates";
		case TilePhase.Pass.Sprites:
			return "sprite steps";
		case TilePhase.Pass.Positions:
			return "positions";
		case TilePhase.Pass.Checksum:
			return "checksum";
		default:
			return pass.ToString();
		}
	}

	/// <summary>A part's colour by its share of the whole: normal, yellow from 15%, red from 30%.</summary>
	private static Color Share(double part, double whole)
	{
		if (whole <= 0.0)
		{
			return Instrument.Ivory;
		}
		double share = part / whole;
		if (share >= RedShare)
		{
			return Red;
		}
		return (share >= YellowShare) ? Yellow : Instrument.Ivory;
	}
}
