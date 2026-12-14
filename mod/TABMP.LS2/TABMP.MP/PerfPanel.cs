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

	private const float Margin = 24f;

	/// <summary>A part's share of its frame or tick from which it is shown yellow, and red.</summary>
	private const double YellowShare = 0.15;

	private const double RedShare = 0.3;

	private static readonly Stopwatch Clock = Stopwatch.StartNew();

	private static readonly List<HudKit.Cell> _lines = new List<HudKit.Cell>();

	private static readonly List<string> _text = new List<string>();

	private static DXObject _plate;

	private static double _lastBuild = -1.0;

	private static double _lastLog = -1.0;

	private static bool _visible;

	private static bool _key;

	private static int _lineCount;

	private static float _panelW;

	private static float _panelH;

	private static float _pad;

	private static float _lineH;

	private static readonly Color Yellow = Color.FromArgb(240, 215, 140);

	private static readonly Color Red = Color.FromArgb(240, 140, 105);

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
				Build(scene, now);
				_lastBuild = now;
				if (_prev != null && _text.Count > 1 && (_lastLog < 0.0 || now - _lastLog >= LogMs))
				{
					_lastLog = now;
					foreach (string line in _text)
					{
						Log.Info("perf: " + line);
					}
				}
			}
			if (_lineCount <= 0)
			{
				Hide();
				return;
			}
			Draw(scene);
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
		_panelW = 0f;
		_panelH = 0f;
		Hide();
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
	private static void Build(DXScene scene, double now)
	{
		Rectangle screen = DXScene.ScreenArea;
		if (HudKit.K <= 0f)
		{
			HudKit.SetScale(Math.Max(0.25f, screen.Width / 3840f));
		}
		Snap cur = Take(now);
		double[] cpuBy = ThreadCpu();
		_text.Clear();
		int used = 0;
		void Add(string text, Color color)
		{
			HudKit.Cell c = ((used < _lines.Count) ? _lines[used] : null);
			HudKit.Put(ref c, HudKit.KNote, text, color);
			if (used < _lines.Count)
			{
				_lines[used] = c;
			}
			else
			{
				_lines.Add(c);
			}
			_text.Add(text);
			used++;
		}
		Snap a = _prev;
		_prev = cur;
		if (a == null)
		{
			Add("Performance: measuring... (Ctrl+Shift+L hides)", HudArt.LDim);
			Finish(used);
			return;
		}
		double secs = Math.Max(0.001, (cur.At - a.At) / 1000.0);
		long frames = Math.Max(1L, cur.Frames - a.Frames);
		long ticks = Math.Max(1L, cur.Ticks - a.Ticks);
		long sampled = cur.Sampled - a.Sampled;
		double F(Perf.F part)
		{
			return Perf.Ms(cur.Frame[(int)part] - a.Frame[(int)part]) / frames;
		}
		Add("Performance, last second (Ctrl+Shift+L hides)", HudArt.LAccent);
		// CPU: the process, and by thread. The tick runs on a pool thread that runs other work too, so it is measured
		// itself; the physics step's own thread is busy for its step's time.
		double busy = (cur.Cpu - a.Cpu) / secs;
		double main = cpuBy[Perf.RoleMain] / secs;
		double workers = cpuBy[Perf.RoleWorker] / secs;
		double tick = (cur.TickCpu - a.TickCpu) / 1E7 / secs;
		double physicsStep = Perf.Ms(cur.PhysTicks - a.PhysTicks) / 1000.0 / secs;
		double rest = Math.Max(0.0, busy - main - workers - tick - physicsStep);
		int cores = Environment.ProcessorCount;
		Add($"CPU {busy:0.0} of {cores} logical processors busy", Share(busy, cores));
		Add($"  sim workers {workers:0.0}, the tick {tick:0.0}, main thread {main:0.0}, physics step {physicsStep:0.0}", HudArt.LText);
		Add($"  the rest {rest:0.0}: the engine's per-frame work on pool threads, sound, network, garbage collection", Share(rest, busy));
		Add($"  garbage collections a second: {(cur.Gc0 - a.Gc0) / secs:0.0} small, {(cur.Gc1 - a.Gc1) / secs:0.0} medium, {(cur.Gc2 - a.Gc2) / secs:0.0} full; heap {GC.GetTotalMemory(forceFullCollection: false) / 1048576} MB", HudArt.LText);
		// the frame (main thread)
		double frame = F(Perf.F.Frame);
		double hook = F(Perf.F.Hook);
		double pump = F(Perf.F.Pump);
		double ticksStarted = F(Perf.F.Ticks);
		Add($"FRAME {frame:0.00} ms, {frames / secs:0} a second", HudArt.LAccent);
		void Part(string label, double ms)
		{
			Add($"  {label} {ms:0.00}", Share(ms, frame));
		}
		void Parts(string text, params double[] ms)
		{
			Add("  " + text, Share((ms.Length == 0) ? 0.0 : ms.Max(), frame));
		}
		double clientSim = F(Perf.F.ClientSimDraw) + F(Perf.F.ClientSimRestore);
		Part("engine: scene, drawing, waiting for the tick", Math.Max(0.0, frame - hook - clientSim));
		Part("players' units between ticks", clientSim);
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
		Parts($"supplies {supplies:0.00}, pings {pings:0.00}, markers {markers:0.00}", supplies, pings, markers);
		Parts($"ghosts {ghosts:0.00}, cursors {cursors:0.00}, co-op panel {coopHud:0.00}, auto-save {autoSave:0.00}", ghosts, cursors, coopHud, autoSave);
		Part("rest of the session", Math.Max(0.0, pump - net - colonies - supplies - pings - markers - ghosts - cursors - coopHud - autoSave));
		double tickWait = F(Perf.F.TickWait);
		double between = F(Perf.F.TickBetween);
		double physics = F(Perf.F.TickPhysics);
		double colonyStats = F(Perf.F.ColonyStats);
		double commands = F(Perf.F.TickCommands);
		Part("starting ticks", ticksStarted);
		Parts($"  waiting for the last tick {tickWait:0.00}, events {between:0.00}, physics {physics:0.00}", tickWait, between, physics);
		double startRest = Math.Max(0.0, ticksStarted - tickWait - between - physics - colonyStats - commands);
		Parts($"  colony stats {colonyStats:0.00}, commands {commands:0.00}, rest {startRest:0.00}", colonyStats, commands, startRest);
		double flush = F(Perf.F.Flush);
		Part("network out", flush);
		double info = F(Perf.F.Info);
		double loading = F(Perf.F.LoadScreen);
		double invite = F(Perf.F.Invite);
		double syncHint = F(Perf.F.SyncHint);
		double netPanel = F(Perf.F.NetPanel);
		Parts($"info {info:0.00}, loading screen {loading:0.00}, invite {invite:0.00}, sync hint {syncHint:0.00}, network panel {netPanel:0.00}", info, loading, invite, syncHint, netPanel);
		double panel = F(Perf.F.Panel);
		double hookRest = Math.Max(0.0, hook - F(Perf.F.PhysicsJoin) - pump - ticksStarted - flush - info - loading - invite - syncHint - netPanel - panel);
		Parts($"this panel {panel:0.00}, rest of the hook {hookRest:0.00}", panel, hookRest);
		// the tick (logic task)
		double tickMs = (cur.TickMs - a.TickMs) / ticks;
		Add($"TICK {tickMs:0.00} ms, {(cur.Ticks - a.Ticks) / secs:0.0} a second", HudArt.LAccent);
		double timed = 0.0;
		for (int i = 0; i < cur.Tick.Length; i++)
		{
			double ms = (cur.Tick[i] - a.Tick[i]) / ticks;
			timed += ms;
			string name = Driver.PhaseNames[i];
			string extra = "";
			if (name == "local entities")
			{
				extra = $" ({(cur.LocalEnts - a.LocalEnts) / ticks} updated, {(cur.LocalPlain - a.LocalPlain) / ticks} plain)";
			}
			else if (name == "units")
			{
				extra = $" ({(cur.Units - a.Units) / ticks})";
			}
			Add($"  {name} {ms:0.00}{extra}", Share(ms, tickMs));
		}
		double lockWait = (cur.LockWaitMs - a.LockWaitMs) / ticks;
		Add($"  waiting for the frame {lockWait:0.00}, untimed {Math.Max(0.0, tickMs - timed - lockWait):0.00}", Share(lockWait, tickMs));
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
		Add($"WORKERS {TilePhase.Threads}: {(double)batches / ticks:0} batches a tick, {inBatches:0.00} ms of the tick in them, {jobs:0.00} ms of CPU in their jobs", HudArt.LAccent);
		for (int p = 0; p < (int)TilePhase.Pass.Count; p++)
		{
			if (cur.PassBatches[p] == a.PassBatches[p])
			{
				continue;
			}
			double wall = Perf.Ms(cur.PassTicks[p] - a.PassTicks[p]) / ticks;
			double cpu = Perf.Ms(cur.PassJobs[p] - a.PassJobs[p]) / ticks;
			string busyThreads = (wall > 0.0) ? $" ({cpu / wall:0.0} threads busy)" : "";
			Add($"  {PassName((TilePhase.Pass)p)} {wall:0.00} ms of the tick, {cpu:0.00} ms of CPU{busyThreads}", Share(cpu, jobs));
		}
		long steps = cur.PhysSteps - a.PhysSteps;
		if (steps > 0)
		{
			Add($"PHYSICS STEP on its own thread: {Perf.Ms(cur.PhysTicks - a.PhysTicks) / steps:0.00} ms, {steps / secs:0.0} a second", HudArt.LAccent);
		}
		// the costliest systems and entity types
		List<KeyValuePair<string, long>> systems = Perf.TakeSystems();
		if (systems.Count > 0)
		{
			Add("SYSTEMS, ms a tick (start + finish):", HudArt.LAccent);
			foreach (KeyValuePair<string, long> kv in systems.OrderByDescending((KeyValuePair<string, long> k) => k.Value).Take(6))
			{
				double ms = Perf.Ms(kv.Value) / ticks;
				Add($"  {kv.Key} {ms:0.00}", Share(ms, tickMs));
			}
		}
		List<KeyValuePair<Type, long[]>> types = Perf.TakeTypes();
		if (types.Count > 0 && sampled > 0)
		{
			Add("ENTITY TYPES, CPU ms a tick on all threads (1 tick in 10 timed):", HudArt.LAccent);
			foreach (KeyValuePair<Type, long[]> kv in types.OrderByDescending((KeyValuePair<Type, long[]> k) => k.Value[1]).Take(8))
			{
				double ms = Perf.Ms(kv.Value[1]) / sampled;
				double us = Perf.Ms(kv.Value[1]) * 1000.0 / Math.Max(1L, kv.Value[0]);
				string name = G.ReadableTypeName(kv.Key) ?? kv.Key.Name;
				Add($"  {name}: {kv.Value[0] / sampled} x {us:0.0} us = {ms:0.00}", HudArt.LText);
			}
		}
		Finish(used);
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

	/// <summary>Hides the lines left over and sizes the panel.</summary>
	private static void Finish(int used)
	{
		for (int i = used; i < _lines.Count; i++)
		{
			HudKit.Hide(_lines[i]);
		}
		_lineCount = used;
		float k = HudKit.K;
		float pad = (float)Math.Round(14f * k);
		float lineH = (float)Math.Round(30f * k);
		float maxW = 0f;
		for (int i = 0; i < used; i++)
		{
			maxW = Math.Max(maxW, HudKit.W(_lines[i]));
		}
		_pad = pad;
		_lineH = lineH;
		// the plate only grows while the panel shows: changing numbers don't make a new plate image every second
		_panelW = Math.Max(_panelW, Math.Max(8f, (float)Math.Ceiling((maxW + 2f * pad) / 32f) * 32f));
		_panelH = Math.Max(_panelH, Math.Max(8f, (float)Math.Ceiling(pad * 2f + lineH * used)));
	}

	/// <summary>A part's colour by its share of the whole: normal, yellow from 15%, red from 30%.</summary>
	private static Color Share(double part, double whole)
	{
		if (whole <= 0.0)
		{
			return HudArt.LText;
		}
		double share = part / whole;
		if (share >= RedShare)
		{
			return Red;
		}
		return (share >= YellowShare) ? Yellow : HudArt.LText;
	}

	/// <summary>Places the plate and its lines at the left, under the network panel when that shows.</summary>
	private static void Draw(DXScene scene)
	{
		Rectangle screen = DXScene.ScreenArea;
		float u = Math.Max(0.5f, screen.Height / 1080f);
		float x = (float)Math.Round(Margin * u);
		float y = (float)Math.Round(Math.Max(Margin * u, NetPanel.Bottom + Margin * u / 2f));
		int pw = Math.Max(8, (int)Math.Ceiling(_panelW));
		int ph = Math.Max(8, (int)Math.Ceiling(_panelH));
		DXImage plate = HudKit.Image($"perfpanel-plate-{pw}x{ph}", () => NetPanel.Plate(pw, ph));
		if (_plate == null)
		{
			_plate = HudKit.NewImage("_TABMPPerfPanelPlate", plate, additive: false);
		}
		if (_plate.Image != plate)
		{
			_plate.Image = plate;
		}
		HudKit.Place(scene, _plate, x, y, pw, ph, Z);
		for (int i = 0; i < _lineCount; i++)
		{
			HudKit.PlaceText(scene, _lines[i], x + _pad, y + _pad + i * _lineH, _lineH, Z + 1);
		}
	}

	private static void Hide()
	{
		HudKit.Hide(_plate);
		for (int i = 0; i < _lines.Count; i++)
		{
			HudKit.Hide(_lines[i]);
		}
	}
}
