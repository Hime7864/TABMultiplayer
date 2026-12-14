using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;
using TABMP.Sim;

namespace TABMP;

/// <summary>
/// --bench SECONDS: measures one save's game logic on this PC, then closes the game. Plain mode (--smoke, with or
/// without --original) times the engine's own logic task, the work DXGame.UpdateGameLogic starts every frame: from
/// <c>_TimeStartLogic</c> (just inside the logic lock) to the end of the task - the systems' OnStartUpdate and
/// OnFinishUpdate, every entity's Update() and the global EventOnUpdate, for each 33.33 ms of game time. Record mode
/// reads the lockstep tick's own counters (<see cref="Driver.TickMsSum"/> over <see cref="Driver.TicksTimed"/>, plus the
/// phase sums). Both load --load-save by themselves; while a bench runs, sets of Paused to true in a level are swallowed
/// (the game pauses itself after a load - the "Choose your Mayor" window - and the window re-pauses), so the game keeps
/// running. Then they wait for the logic to run, ignore the first 10 s, measure for SECONDS, write
/// logs\bench-&lt;mode&gt;-&lt;engine&gt;.txt and close the game.
/// <para>Plain mode has no session at all (<see cref="Mode.Off"/> installs no harness), so the load and the timing are
/// driven from here: a postfix on UpdateGameLogic (the game's own logic still runs untouched) for the frame, a postfix
/// on the logic task for its work, and the same main-menu patch the session uses to know when the game is up. With
/// --original the engine's project scan is kept from the mod's own assemblies (one type needs the woven engine).</para>
/// </summary>
public static class Bench
{
	/// <summary>The seconds after the level is ready that are not measured (loading, the intro, the first ticks).</summary>
	private const double IgnoreSeconds = 10.0;

	/// <summary>The longest a run may take before the game is closed (a missing save, a level that never loads).</summary>
	private const double TimeoutSeconds = 600.0;

	private static Config _cfg;

	private static int _seconds;

	private static bool _record;

	private static bool _active;

	private static readonly Stopwatch _wall = Stopwatch.StartNew();

	private static volatile bool _done;

	/// <summary>0 = waiting (menu / the recording), 1 = loading and settling, 2 = waiting for it to run, 3 = the ignored first seconds, 4 = measuring.</summary>
	private static int _state;

	private static double _phaseAt;

	private static int _settle;

	private static int _lastCount = -1;

	/// <summary>The gate after the load: IAIteration (plain) or TicksTimed (record) since the gate began, or since it last saw the game paused.</summary>
	private static long _gateStart;

	private static long _gate0;

	/// <summary>Windows restarted because the game paused again in them (a window after the load; 0-3 allowed).</summary>
	private static int _restarts;

	/// <summary>The game paused during the window: the next frame (after any tick in progress) starts it over.</summary>
	private static bool _restartPending;

	/// <summary>
	/// From the save's load on: sets of DXGame.Paused to true are swallowed while a bench runs. The game pauses itself
	/// after a load (the "Choose your Mayor" window) and the window keeps pausing it; the bench needs the game running.
	/// Only a set to true is blocked, and only in a level, so the engine's own stop before a scene change still works.
	/// </summary>
	private static volatile bool _swallowPauses;

	// The engine's project scan (DXProject.LoadFromFile) calls Assembly.GetTypes on every loaded assembly and doesn't
	// catch ReflectionTypeLoadException: in --original mode this mod's own assemblies must stay out of it.
	private static readonly List<string> _scanSkipped = new List<string>();

	private static bool _menuShown;

	private static FieldInfo _changingScene;

	private static FieldInfo _entities;

	private static MethodInfo _loadSave;

	private static MethodInfo _waitForGameLogic;

	// Plain mode: the engine's logic task, measured from inside it (prefix and postfix run on the task's thread).
	private static bool _taskPatched;

	private static string _taskName;

	private static AccessTools.FieldRef<DXGame, double> _timeStartLogic;

	private static FieldInfo _totalLogic;

	[ThreadStatic]
	private static long _taskStart;

	[ThreadStatic]
	private static double _taskIteration0;

	[ThreadStatic]
	private static long _taskIA0;

	private static long _workUs;

	private static long _callTicks;

	private static long _calls;

	private static long _iterations;

	private static long _entityUpdates;

	private static long _fallbackUs;

	private static double _lastTotal;

	private static volatile bool _frozen;

	// The window's start: the plain counters and the engine/DXGame counters of both modes.
	private static long _sWorkUs;

	private static long _sCallTicks;

	private static long _sCalls;

	private static long _sIterations;

	private static long _sEntityUpdates;

	private static long _sFallbackUs;

	private static long _sIA;

	private static int _sFrames;

	private static long _sTicksTimed;

	private static double _sTickMsSum;

	private static double _sSystems, _sLocal, _sTiles, _sShared, _sSprites, _sEvent, _sFinish, _sPaths, _sInterp, _sAfter, _sChecksum, _sPhysicsWait, _sLockWait;

	/// <summary>The process's CPU seconds at the window's start (every thread: the logic, drawing, physics, the rest).</summary>
	private static double _sCpu;

	/// <summary>True while a --bench run is measuring (the session pumps <see cref="Frame"/> in record mode).</summary>
	public static bool Enabled => _active;

	/// <summary>
	/// Sets the bench up: the frame hook and the logic-task hook in plain mode, the save loader, and the timeout. In
	/// record mode the session's own pump calls <see cref="Frame"/> (and the session starts the recording).
	/// </summary>
	public static void Install(Assembly game, Config cfg)
	{
		if (cfg == null || cfg.BenchSeconds <= 0)
		{
			return;
		}
		_cfg = cfg;
		_seconds = cfg.BenchSeconds;
		_record = cfg.Mode == Mode.Record;
		if (cfg.Mode != Mode.Off && cfg.Mode != Mode.Record)
		{
			Reject("--bench measures plain (--smoke) or record games only - not this mode");
			return;
		}
		if (string.IsNullOrEmpty(cfg.HostSave))
		{
			Reject("--bench needs --load-save <name>");
			return;
		}
		try
		{
			if (G.Asm == null)
			{
				G.Init(game);
			}
			_entities = typeof(DXGame).GetField("_Entities", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			Harmony harmony = new Harmony("tabmp.bench");
			// A bench game must keep running: the game pauses itself after a load (the mayor window) and the window
			// re-pauses. Installed for --bench only; _swallowPauses makes it inert until the bench's save is loading.
			harmony.Patch(AccessTools.PropertySetter(typeof(DXGame), "Paused"), new HarmonyMethod(typeof(Bench).GetMethod("Paused_Prefix", BindingFlags.Static | BindingFlags.NonPublic)));
			// --original: the engine's own DXVision has no DXSim/DXSimHooks, and this mod's SimHooks type (which inherits
			// DXSimHooks) then can't load - the engine's project scan must not see the mod's assemblies.
			if (cfg.Engine == "original")
			{
				FixOriginalEngineScan(harmony);
			}
			if (_record)
			{
				// Driven from Session.Pump: the recording is started by the session (HostSetupPump), then Frame measures.
			}
			else
			{
				_changingScene = G.F("Class39::bool_7");
				_loadSave = G.M("Class39::method_30");
				_waitForGameLogic = typeof(DXGame).GetMethod("WaitForGameLogic", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				harmony.Patch(AccessTools.Method(typeof(DXGame), "UpdateGameLogic"), null, new HarmonyMethod(typeof(Bench).GetMethod("UpdateGameLogic_Postfix", BindingFlags.Static | BindingFlags.NonPublic)));
				harmony.Patch(G.M("Class49::vmethod_0"), null, new HarmonyMethod(typeof(Bench).GetMethod("MenuShown_Postfix", BindingFlags.Static | BindingFlags.NonPublic)));
				PatchLogicTask(harmony);
			}
			_active = true;
			new Thread(Watchdog)
			{
				IsBackground = true,
				Name = "TABMP bench timeout"
			}.Start();
			Log.Info($"Bench: {_seconds} s of {(_record ? "the lockstep tick (record)" : "the engine's own game logic (plain)")}, save \"{cfg.HostSave}\", ignoring the first {IgnoreSeconds:0} s");
		}
		catch (Exception e)
		{
			Log.Error("Bench: setting up the measurement failed", e);
			Environment.Exit(2);
		}
	}

	/// <summary>
	/// Finds the engine's logic-task body (the lambda UpdateGameLogic hands to Task.Factory.StartNew: a compiler-named
	/// instance method on DXGame, "&lt;UpdateGameLogic&gt;b__N_M", no parameters) and times it. The engine's own
	/// <c>_TotalTimeInLogic</c> is the same span; if the method can't be found that counter is sampled per frame instead.
	/// </summary>
	private static void PatchLogicTask(Harmony harmony)
	{
		MethodInfo task = null;
		foreach (MethodInfo m in typeof(DXGame).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
		{
			if (m.Name.StartsWith("<UpdateGameLogic>b__", StringComparison.Ordinal) && m.ReturnType == typeof(void) && m.GetParameters().Length == 0)
			{
				task = m;
				break;
			}
		}
		if (task == null)
		{
			Log.Warn("Bench: the engine's logic task method wasn't found - measuring the engine's _TotalTimeInLogic counter per frame instead");
			_totalLogic = typeof(DXGame).GetField("_TotalTimeInLogic", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			return;
		}
		try
		{
			_timeStartLogic = AccessTools.FieldRefAccess<DXGame, double>("_TimeStartLogic");
		}
		catch (Exception e)
		{
			Log.Warn("Bench: DXGame._TimeStartLogic not available (" + e.Message + ") - the task's wall time is used");
		}
		harmony.Patch(task, new HarmonyMethod(typeof(Bench).GetMethod("LogicTask_Prefix", BindingFlags.Static | BindingFlags.NonPublic)), new HarmonyMethod(typeof(Bench).GetMethod("LogicTask_Postfix", BindingFlags.Static | BindingFlags.NonPublic)));
		_taskPatched = true;
		_taskName = task.Name;
		Log.Info("Bench: timing the engine's logic task (" + task.Name + ")" + ((_timeStartLogic == null) ? ", wall time" : ", from _TimeStartLogic"));
	}

	/// <summary>
	/// --original: the engine's project scan (DXVision.DXProject.LoadFromFile) calls Assembly.GetTypes() on every loaded
	/// assembly and doesn't catch ReflectionTypeLoadException. This mod's SimHooks inherits DXVision.DXSimHooks, which only
	/// the woven engine has, so the scan would abort on the mod's own assembly (the crash seen in --original). The mod's
	/// assemblies hold no game content types, so the scan's own GetTypes lambda returns none for them; the loader
	/// exceptions are logged first, so a different failing type shows up in the log.
	/// </summary>
	private static void FixOriginalEngineScan(Harmony harmony)
	{
		foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
		{
			if (!IsModAssembly(assembly))
			{
				continue;
			}
			_scanSkipped.Add(assembly.GetName().Name);
			try
			{
				assembly.GetTypes();
			}
			catch (ReflectionTypeLoadException e)
			{
				Type[] types = e.Types ?? new Type[0];
				int failed = 0;
				foreach (Type type in types)
				{
					if (type == null)
					{
						failed++;
					}
				}
				Log.Warn($"Bench: original engine: {assembly.GetName().Name}: {failed} type(s) can't load (the engine's project scan would abort on them)");
				foreach (Exception loader in e.LoaderExceptions ?? new Exception[0])
				{
					if (loader != null)
					{
						Log.Warn($"Bench: original engine:   {loader.GetType().Name}: {loader.Message}");
					}
				}
			}
			catch (Exception e)
			{
				Log.Warn($"Bench: original engine: {assembly.GetName().Name} has a type the engine's scan can't load: {e.Message}");
			}
		}
		try
		{
			Type project = typeof(DXGame).Assembly.GetType("DXVision.DXProject", throwOnError: true);
			MethodInfo loadTypes = FindLoadTypes(project);
			if (loadTypes == null)
			{
				Log.Warn("Bench: the engine's project scan lambda wasn't found - --original will crash in DXProject.LoadFromFile");
				return;
			}
			harmony.Patch(loadTypes, new HarmonyMethod(typeof(Bench).GetMethod("LoadTypes_Prefix", BindingFlags.Static | BindingFlags.NonPublic)));
			Log.Info("Bench: original engine - the engine's project scan leaves out the mod's assemblies (" + string.Join(", ", _scanSkipped) + "); they hold no game types");
		}
		catch (Exception e)
		{
			Log.Warn("Bench: couldn't keep the mod's assemblies out of the engine's project scan: " + e.Message);
		}
	}

	/// <summary>The engine's project scan lambda: DXProject's "&lt;LoadFromFile&gt;b__N_M(Assembly)" returning that assembly's types.</summary>
	private static MethodInfo FindLoadTypes(Type project)
	{
		MethodInfo found = FindLoadTypesIn(project);
		if (found != null)
		{
			return found;
		}
		foreach (Type nested in project.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
		{
			found = FindLoadTypesIn(nested);
			if (found != null)
			{
				return found;
			}
		}
		return null;
	}

	private static MethodInfo FindLoadTypesIn(Type type)
	{
		foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
		{
			if (method.Name.StartsWith("<LoadFromFile>b__", StringComparison.Ordinal) && method.ReturnType == typeof(IEnumerable<Type>))
			{
				ParameterInfo[] parameters = method.GetParameters();
				if (parameters.Length == 1 && parameters[0].ParameterType == typeof(Assembly))
				{
					return method;
				}
			}
		}
		return null;
	}

	/// <summary>The mod's own assemblies hold no game content types, and one type only the woven engine can load: the scan gets none of them.</summary>
	private static bool LoadTypes_Prefix(Assembly __0, ref IEnumerable<Type> __result)
	{
		if (!IsModAssembly(__0))
		{
			return true;
		}
		__result = Type.EmptyTypes;
		return false;
	}

	/// <summary>True for this mod's own assemblies (TABMP.Multiplayer, TABMP.NetNext): no game content, and one type only the woven engine can load.</summary>
	private static bool IsModAssembly(Assembly assembly)
	{
		string name = assembly.GetName().Name;
		return name != null && name.StartsWith("TABMP", StringComparison.Ordinal);
	}

	/// <summary>Runs on the task's thread as the task begins (before the logic lock).</summary>
	private static void LogicTask_Prefix(DXGame __instance)
	{
		_taskStart = Stopwatch.GetTimestamp();
		_taskIteration0 = DXGame.LastGameTimeIAUpdate;
		_taskIA0 = __instance.IAIteration;
	}

	/// <summary>
	/// Runs after the task's work. The engine's own span (<c>DXHelper_Environment.Ticks - _TimeStartLogic</c>, the value
	/// it adds to _TotalTimeInLogic) excludes the wait for the logic lock, so the comparison uses that; the wall time of
	/// the whole task is kept too. The 33.33 ms steps the loop advanced, and of them the ones that ran the entity loop
	/// (IAIteration), give per-update numbers even when one task catches up several updates.
	/// </summary>
	private static void LogicTask_Postfix(DXGame __instance)
	{
		if (_frozen)
		{
			return;
		}
		long ticks = Stopwatch.GetTimestamp() - _taskStart;
		double callMs = ticks * 1000.0 / Stopwatch.Frequency;
		double workMs = callMs;
		if (_timeStartLogic != null)
		{
			try
			{
				double work = DXHelper_Environment.Ticks - _timeStartLogic(__instance);
				// A stale start (the task threw before setting it) can't exceed the task itself.
				if (work >= 0.0 && work <= callMs + 50.0)
				{
					workMs = work;
				}
			}
			catch
			{
			}
		}
		double steps = (DXGame.LastGameTimeIAUpdate - _taskIteration0) / 33.333333333333336;
		long entityUpdates = __instance.IAIteration - _taskIA0;
		Interlocked.Increment(ref _calls);
		Interlocked.Add(ref _callTicks, ticks);
		Interlocked.Add(ref _workUs, (long)Math.Round(workMs * 1000.0));
		Interlocked.Add(ref _iterations, (long)Math.Round(steps));
		Interlocked.Add(ref _entityUpdates, entityUpdates);
	}

	/// <summary>The main menu is up (the same game method the session patches).</summary>
	private static void MenuShown_Postfix()
	{
		if (!_menuShown)
		{
			Log.Info("Bench: main menu shown");
		}
		_menuShown = true;
	}

	/// <summary>Every frame of the plain game (the engine's UpdateGameLogic still runs as it always did).</summary>
	private static void UpdateGameLogic_Postfix()
	{
		Frame();
	}

	/// <summary>Every frame of the bench: plain mode from the UpdateGameLogic postfix, record mode from the session's pump.</summary>
	public static void Frame()
	{
		if (!_active || _done)
		{
			return;
		}
		try
		{
			DXGame game = DXGame.Current;
			if (game == null)
			{
				return;
			}
			if (_record)
			{
				FrameRecord(game);
			}
			else
			{
				FramePlain(game);
			}
		}
		catch (Exception e)
		{
			Fail("the measurement failed", e);
		}
	}

	/// <summary>Plain mode: the main menu settles, the save loads, the level settles and runs, then the window.</summary>
	private static void FramePlain(DXGame game)
	{
		double now = _wall.Elapsed.TotalSeconds;
		switch (_state)
		{
		case 0:
			if (!_menuShown)
			{
				if (now > 180.0)
				{
					Fail("the main menu didn't show up in 180 s", null);
				}
				return;
			}
			if (DXScene.Current == null || InLevel() || ChangingScene(game))
			{
				_settle = 0;
				return;
			}
			if (++_settle < 60)
			{
				return;
			}
			StartLoad();
			_state = 1;
			_phaseAt = now;
			_settle = 0;
			_lastCount = -1;
			return;
		case 1:
			if (now - _phaseAt > 240.0)
			{
				Fail("the save didn't reach a level in 240 s", null);
				return;
			}
			if (!InLevel() || ChangingScene(game))
			{
				_settle = 0;
				return;
			}
			int count = Count(game);
			if (count <= 0 || count != _lastCount)
			{
				_settle = 0;
				_lastCount = count;
				return;
			}
			if (++_settle < 15)
			{
				return;
			}
			// The level is up. Paused_Prefix has kept the game from pausing itself since the load (the mayor window);
			// unpause once and wait for the logic to run before the ignored seconds begin.
			_gateStart = (_gate0 = game.IAIteration);
			Unpause();
			Log.Info($"Bench: level ready ({count} entities); waiting for it to run");
			_state = 2;
			_phaseAt = now;
			return;
		case 2:
			if (now - _phaseAt > 10.0)
			{
				Fail($"the game is still not running 10 s after the level was ready (paused={game.Paused}, {game.IAIteration - _gate0} logic updates since it last paused, {game.IAIteration - _gateStart} since the level was ready) - a window after the load may hold it", null);
				return;
			}
			// Updates, not frames: at 200+ fps most frames don't advance the counter. A pause is the only thing that
			// restarts the count (from the update count at the moment it was seen paused).
			bool wasPaused = game.Paused;
			long ia = game.IAIteration;
			Unpause();
			if (wasPaused)
			{
				_gate0 = ia;
				return;
			}
			if (ia - _gate0 >= 30)
			{
				Log.Info($"Bench: the game is running ({ia - _gateStart} logic updates), ignoring {IgnoreSeconds:0} s");
				_state = 3;
				_phaseAt = now;
			}
			return;
		case 3:
			if (game.Paused && Unpause())
			{
				// A window after the load paused it again: the ignored seconds start over, so they are seconds of play.
				_phaseAt = now;
			}
			if (now - _phaseAt < IgnoreSeconds)
			{
				return;
			}
			SnapshotPlain(game);
			Log.Info("Bench: measuring the game logic");
			_state = 4;
			_phaseAt = now;
			return;
		case 4:
			if (_restartPending)
			{
				_restartPending = false;
				if (++_restarts > 3)
				{
					Fail("the game kept pausing during the measurement window", null);
					return;
				}
				SnapshotPlain(game);
				_phaseAt = now;
				Log.Warn("Bench: the game paused during the window - the window starts over");
				return;
			}
			if (game.Paused)
			{
				Unpause();
				_restartPending = true;
				return;
			}
			if (!_taskPatched && !_frozen)
			{
				SampleTotal(game);
			}
			if (now - _phaseAt < _seconds)
			{
				return;
			}
			FinishPlain(game, now - _phaseAt);
			return;
		}
	}

	/// <summary>
	/// --save-as: saves the loaded game under the given name with the game's own save (Class39.method_25, as a player's
	/// Save), waits until the file is written (its size steady for 3 s, 60 s at most) and closes.
	/// </summary>
	private static void SaveAsAndClose(DXGame game)
	{
		string name = _cfg.BenchSaveAs;
		_state = 9;
		try
		{
			G.M("Class39::method_25").Invoke(game, new object[4] { name, null, false, true });
			Log.Info("Bench: saved the game as \"" + name + "\" (--save-as)");
		}
		catch (Exception e)
		{
			Fail("saving as \"" + name + "\" failed", e);
			return;
		}
		string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "They Are Billions", "Saves", name + ".zxsav");
		new Thread((ThreadStart)delegate
		{
			Stopwatch sw = Stopwatch.StartNew();
			long last = -1L;
			double steadySince = 0.0;
			while (sw.Elapsed.TotalSeconds < 60.0)
			{
				Thread.Sleep(500);
				long size = (File.Exists(path) ? new FileInfo(path).Length : (-1));
				if (size != last)
				{
					last = size;
					steadySince = sw.Elapsed.TotalSeconds;
				}
				else if (size > 0 && sw.Elapsed.TotalSeconds - steadySince >= 3.0)
				{
					Log.Info($"Bench: \"{name}\" written ({size} bytes) - closing");
					Environment.Exit(0);
				}
			}
			Log.Error("Bench: \"" + name + "\" wasn't written in 60 s - closing");
			Environment.Exit(2);
		})
		{
			IsBackground = true,
			Name = "TABMP save-as"
		}.Start();
	}

	/// <summary>Record mode: the session starts the recording by itself; the window opens once its lockstep runs.</summary>
	private static void FrameRecord(DXGame game)
	{
		double now = _wall.Elapsed.TotalSeconds;
		switch (_state)
		{
		case 0:
			if (now > 480.0)
			{
				Fail("the recording didn't start in 480 s", null);
				return;
			}
			if (!Session.LockstepRunning || !InLevel())
			{
				return;
			}
			if (!string.IsNullOrEmpty(_cfg.BenchSaveAs))
			{
				SaveAsAndClose(game);
				return;
			}
			// The session's own save/reload before this point paused the game on purpose (the start state must be
			// written with the game stopped), so the swallow only starts here; from now on a mayor window can't pause it.
			_swallowPauses = true;
			Unpause();
			_gateStart = (_gate0 = Driver.TicksTimed);
			Log.Info("Bench: recording running; waiting for ticks");
			_state = 2;
			_phaseAt = now;
			return;
		case 2:
			if (now - _phaseAt > 10.0)
			{
				Fail($"no tick ran in the 10 s after the recording began (paused={game.Paused}, {Driver.TicksTimed - _gate0} ticks since it last paused, {Driver.TicksTimed - _gateStart} since the recording began)", null);
				return;
			}
			// Ticks, not frames: a slow tick and a 60 fps frame rate don't advance it every frame.
			bool wasPaused = game.Paused;
			long tick = Driver.TicksTimed;
			Unpause();
			if (wasPaused)
			{
				_gate0 = tick;
				return;
			}
			if (tick - _gate0 >= 30)
			{
				Log.Info($"Bench: the lockstep is running ({tick - _gateStart} ticks), ignoring {IgnoreSeconds:0} s");
				_state = 3;
				_phaseAt = now;
			}
			return;
		case 3:
			if (game.Paused && Unpause())
			{
				_phaseAt = now;
			}
			if (now - _phaseAt < IgnoreSeconds)
			{
				return;
			}
			// The session's pump runs before this frame's ticks; a tick of the last frame may still be running.
			if (Driver.InTick)
			{
				return;
			}
			SnapshotRecord();
			Log.Info("Bench: measuring the lockstep tick");
			_state = 4;
			_phaseAt = now;
			return;
		case 4:
			if (_restartPending)
			{
				// The session's pump runs before this frame's ticks; a tick of the last frame may still be running.
				if (Driver.InTick)
				{
					return;
				}
				_restartPending = false;
				if (++_restarts > 3)
				{
					Fail("the game kept pausing during the measurement window", null);
					return;
				}
				SnapshotRecord();
				_phaseAt = now;
				Log.Warn("Bench: the game paused during the window - the window starts over");
				return;
			}
			if (game.Paused)
			{
				Unpause();
				_restartPending = true;
				return;
			}
			if (now - _phaseAt < _seconds)
			{
				return;
			}
			if (Driver.InTick)
			{
				return;
			}
			FinishRecord(now - _phaseAt);
			return;
		}
	}

	/// <summary>Starts the save from the main menu, the same call the session's host setup makes.</summary>
	private static void StartLoad()
	{
		string save = _cfg.HostSave;
		Log.Info("Bench: loading the save " + save);
		try
		{
			// From here on the game must not pause itself (the mayor window after the load). The load's own scene-change
			// pause happens outside a level, so Paused_Prefix lets that one through.
			_swallowPauses = true;
			// This frame's logic task (started just before this postfix) is let finish first, as the engine does before
			// the next frame's task: the load never runs beside a task updating the old level.
			try
			{
				_waitForGameLogic?.Invoke(DXGame.Current, null);
			}
			catch (Exception e)
			{
				Log.Warn("Bench: waiting for the logic task before the load failed: " + (e.InnerException ?? e).Message);
			}
			_loadSave.Invoke(DXGame.Current, new object[1] { save });
		}
		catch (Exception e)
		{
			Fail("loading \"" + save + "\" failed", e.InnerException ?? e);
		}
	}

	/// <summary>
	/// --bench only: while the bench runs, the game must not pause itself (the "Choose your Mayor" window after a load
	/// pauses it, and the window re-pauses). Only a set to true in a level is blocked; a set to false, and any pause
	/// outside a level (the engine's own stop before a scene change, so the logic task is not left running through a
	/// load) goes through. Other prefixes on the setter are only skipped when the pause is blocked.
	/// </summary>
	private static bool Paused_Prefix(bool value)
	{
		if (!value || !_swallowPauses || !InLevel())
		{
			return true;
		}
		return false;
	}

	/// <summary>
	/// Unpauses the level the way a player does (the engine's Paused property; in record mode the session's own setter,
	/// which doesn't broadcast). True if it was paused.
	/// </summary>
	private static bool Unpause()
	{
		DXGame game = DXGame.Current;
		if (game == null || !game.Paused)
		{
			return false;
		}
		Session session = _record ? Session.Instance : null;
		if (session != null)
		{
			session.SetLocalPaused(paused: false);
		}
		else
		{
			game.Paused = false;
		}
		Log.Info("Bench: game unpaused");
		return true;
	}

	private static bool InLevel()
	{
		DXScene scene = DXScene.Current;
		return scene != null && scene.RootObject is DXIsometricGridObject;
	}

	private static bool ChangingScene(DXGame game)
	{
		if (_changingScene == null)
		{
			return false;
		}
		try
		{
			return (bool)_changingScene.GetValue(game);
		}
		catch
		{
			return false;
		}
	}

	private static int Count(DXGame game)
	{
		try
		{
			return (_entities?.GetValue(game) as ICollection)?.Count ?? (-1);
		}
		catch
		{
			return -1;
		}
	}

	private static int Frames()
	{
		DXScene scene = DXScene.Current;
		return (scene != null) ? scene.Render_Iteration : 0;
	}

	/// <summary>The fallback (no logic-task method found): the engine's _TotalTimeInLogic, sampled every frame. It is reset every 5 s, so a drop adds the new value.</summary>
	private static void SampleTotal(DXGame game)
	{
		if (_totalLogic == null)
		{
			return;
		}
		double total;
		try
		{
			total = (double)_totalLogic.GetValue(game);
		}
		catch
		{
			return;
		}
		double delta = total - _lastTotal;
		long add = (long)Math.Round(((delta >= 0.0) ? delta : total) * 1000.0);
		if (add > 0)
		{
			Interlocked.Add(ref _fallbackUs, add);
		}
		_lastTotal = total;
	}

	private static void SnapshotPlain(DXGame game)
	{
		_sWorkUs = Interlocked.Read(ref _workUs);
		_sCallTicks = Interlocked.Read(ref _callTicks);
		_sCalls = Interlocked.Read(ref _calls);
		_sIterations = Interlocked.Read(ref _iterations);
		_sEntityUpdates = Interlocked.Read(ref _entityUpdates);
		_sFallbackUs = Interlocked.Read(ref _fallbackUs);
		_sIA = game.IAIteration;
		_sFrames = Frames();
		_sCpu = Diag.ProcessCpuSeconds();
		if (!_taskPatched && _totalLogic != null)
		{
			try
			{
				_lastTotal = (double)_totalLogic.GetValue(game);
			}
			catch
			{
			}
		}
	}

	private static void SnapshotRecord()
	{
		_sTickMsSum = Driver.TickMsSum;
		_sTicksTimed = Driver.TicksTimed;
		_sFrames = Frames();
		_sCpu = Diag.ProcessCpuSeconds();
		_sSystems = Driver.PhaseSystemsMs;
		_sLocal = Driver.PhaseLocalMs;
		_sTiles = Driver.PhaseTilesMs;
		_sShared = Driver.PhaseSharedMs;
		_sSprites = Driver.PhaseSpritesMs;
		_sEvent = Driver.PhaseEventMs;
		_sFinish = Driver.PhaseFinishMs;
		_sPaths = Driver.PhasePathsMs;
		_sInterp = Driver.PhaseInterpMs;
		_sAfter = Driver.PhaseAfterMs;
		_sChecksum = Driver.PhaseChecksumMs;
		_sPhysicsWait = Driver.PhasePhysicsWaitMs;
		_sLockWait = Driver.LockWaitMs;
	}

	/// <summary>Ends the plain window: the engine's logic work over the updates that ran the entity loop.</summary>
	private static void FinishPlain(DXGame game, double elapsed)
	{
		_frozen = true;
		long workUs;
		long callTicks;
		long calls;
		long iterations;
		long entityUpdates;
		if (_taskPatched)
		{
			workUs = Interlocked.Read(ref _workUs) - _sWorkUs;
			callTicks = Interlocked.Read(ref _callTicks) - _sCallTicks;
			calls = Interlocked.Read(ref _calls) - _sCalls;
			iterations = Interlocked.Read(ref _iterations) - _sIterations;
			entityUpdates = Interlocked.Read(ref _entityUpdates) - _sEntityUpdates;
		}
		else
		{
			workUs = Interlocked.Read(ref _fallbackUs) - _sFallbackUs;
			entityUpdates = game.IAIteration - _sIA;
			iterations = entityUpdates;
			calls = entityUpdates;
			callTicks = 0L;
		}
		int frames = Frames() - _sFrames;
		int entities = Count(game);
		if (elapsed < 0.1 || entityUpdates <= 0 || workUs <= 0)
		{
			Fail($"no logic update ran during the {elapsed:0.0} s window (entity work {entityUpdates}, logic {workUs / 1000.0:0.0} ms)", null);
			return;
		}
		double logicMs = workUs / 1000.0;
		double perUpdate = logicMs / entityUpdates;
		double callMs = callTicks * 1000.0 / Stopwatch.Frequency;
		StringBuilder text = new StringBuilder();
		WriteCommon(text, elapsed, entities, frames, perUpdate, entityUpdates, iterations, entityUpdates);
		text.AppendLine("core ms per update=" + perUpdate.ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("logic task calls=" + calls);
		text.AppendLine("logic task ms per call=" + ((calls > 0) ? (callMs / calls).ToString("F3", CultureInfo.InvariantCulture) : "0"));
		text.AppendLine("logic task wait ms per call=" + ((calls > 0) ? Math.Max(0.0, callMs - logicMs) / calls : 0.0).ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("logic source=" + (_taskPatched ? ("engine logic task " + _taskName + ((_timeStartLogic != null) ? " (_TimeStartLogic to the task's end)" : " (the task's wall time, its lock wait included)")) : "DXGame._TotalTimeInLogic sampled per frame (approximate)"));
		Finish(text, $"plain: {perUpdate:F2} ms per logic update, {entityUpdates / elapsed:F1} updates/s, {frames / elapsed:F1} fps, {entities} entities");
	}

	/// <summary>Ends the record window: the tick's counters over the ticks that ran in it.</summary>
	private static void FinishRecord(double elapsed)
	{
		long ticks = Driver.TicksTimed - _sTicksTimed;
		double totalMs = Driver.TickMsSum - _sTickMsSum;
		int frames = Frames() - _sFrames;
		int entities = Driver.LastEntityCount;
		if (elapsed < 0.1 || ticks <= 0)
		{
			Fail($"no tick ran during the {elapsed:0.0} s window", null);
			return;
		}
		double perTick = totalMs / ticks;
		double Part(double end, double start)
		{
			return (end - start) / ticks;
		}
		double systems = Part(Driver.PhaseSystemsMs, _sSystems);
		double local = Part(Driver.PhaseLocalMs, _sLocal);
		double tiles = Part(Driver.PhaseTilesMs, _sTiles);
		double shared = Part(Driver.PhaseSharedMs, _sShared);
		double sprites = Part(Driver.PhaseSpritesMs, _sSprites);
		double ev = Part(Driver.PhaseEventMs, _sEvent);
		double finish = Part(Driver.PhaseFinishMs, _sFinish);
		double core = systems + local + tiles + shared + ev + finish;
		StringBuilder text = new StringBuilder();
		WriteCommon(text, elapsed, entities, frames, perTick, ticks, ticks, ticks);
		text.AppendLine("core ms per update=" + core.ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.systems=" + systems.ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.local=" + local.ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.tiles=" + tiles.ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.shared=" + shared.ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.sprites=" + sprites.ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.event=" + ev.ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.finish=" + finish.ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.paths=" + Part(Driver.PhasePathsMs, _sPaths).ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.interp=" + Part(Driver.PhaseInterpMs, _sInterp).ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.after=" + Part(Driver.PhaseAfterMs, _sAfter).ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.checksum=" + Part(Driver.PhaseChecksumMs, _sChecksum).ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.physics wait (before the tick)=" + Part(Driver.PhasePhysicsWaitMs, _sPhysicsWait).ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("part.lock wait=" + Part(Driver.LockWaitMs, _sLockWait).ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("update order=" + ((Config.Current.UpdateOrder == "") ? "the game's (one by one)" : Config.Current.UpdateOrder));
		text.AppendLine("checksum interval=" + Config.Current.ChecksumInterval + " tick(s)");
		text.AppendLine("logic source=the lockstep tick: RunTickBody from its start (the logic lock's wait included) to its end (TickMsSum/TicksTimed)");
		Finish(text, $"record: {perTick:F2} ms per tick ({core:F2} ms of it the logic work), {ticks / elapsed:F1} ticks/s, {frames / elapsed:F1} fps, {entities} entities");
	}

	/// <summary>The keys every bench file has, in the same order (the comparison script reads them by name).</summary>
	private static void WriteCommon(StringBuilder text, double elapsed, int entities, int frames, double msPerUpdate, long updates, long iterations, long entityUpdates)
	{
		text.AppendLine("mode=" + ModeName());
		text.AppendLine("engine=" + EngineName());
		text.AppendLine("save=" + _cfg.HostSave);
		text.AppendLine("seconds=" + elapsed.ToString("F1", CultureInfo.InvariantCulture));
		text.AppendLine("entities=" + entities);
		text.AppendLine("logic ms per update=" + msPerUpdate.ToString("F3", CultureInfo.InvariantCulture));
		text.AppendLine("updates/s=" + (updates / elapsed).ToString("F2", CultureInfo.InvariantCulture));
		text.AppendLine("updates=" + iterations);
		text.AppendLine("updates with entity work=" + entityUpdates);
		text.AppendLine("fps=" + (frames / elapsed).ToString("F1", CultureInfo.InvariantCulture));
		text.AppendLine("cores=" + Environment.ProcessorCount);
		// The whole process (logic, drawing, physics, sound, the GC): what Task Manager shows, in logical processors.
		text.AppendLine("cpu=" + ((Diag.ProcessCpuSeconds() - _sCpu) / elapsed).ToString("F2", CultureInfo.InvariantCulture));
	}

	/// <summary>Writes the file, logs the summary and closes the game.</summary>
	private static void Finish(StringBuilder text, string summary)
	{
		_done = true;
		string path = LogDir.File(_cfg.ModDir, "bench-" + ModeName() + "-" + EngineName() + ".txt");
		try
		{
			File.WriteAllText(path, text.ToString());
			Log.Info("Bench: written to " + path);
		}
		catch (Exception e)
		{
			Log.Error("Bench: writing " + path + " failed", e);
		}
		Log.Info("Bench: " + summary);
		Environment.Exit(0);
	}

	/// <summary>plain (the game's own logic), record (the lockstep tick) or free (0.26.0: the hint sync's free tick).</summary>
	private static string ModeName()
	{
		if (!_record)
		{
			return "plain";
		}
		return SimContext.Free ? "free" : "record";
	}

	private static string EngineName()
	{
		string source = Embedded.DXVisionSource;
		if (string.IsNullOrEmpty(source))
		{
			source = _cfg?.Engine;
		}
		if (source == "embedded")
		{
			return "original";
		}
		return string.IsNullOrEmpty(source) ? "?" : source;
	}

	/// <summary>A bench that can't run at all: logged and the game closed, so a waiting script doesn't hang on it.</summary>
	private static void Reject(string why)
	{
		Log.Error("Bench: " + why + " - closing the game");
		Environment.Exit(2);
	}

	private static void Fail(string why, Exception e)
	{
		if (_done)
		{
			return;
		}
		_done = true;
		if (e != null)
		{
			Log.Error("Bench: " + why, e);
		}
		else
		{
			Log.Error("Bench: " + why);
		}
		Environment.Exit(2);
	}

	/// <summary>Closes a bench that never got to its window (a save that doesn't load, a level that never settles).</summary>
	private static void Watchdog()
	{
		while (!_done && _wall.Elapsed.TotalSeconds < TimeoutSeconds)
		{
			Thread.Sleep(1000);
		}
		if (!_done)
		{
			Fail($"not finished after {TimeoutSeconds:0} s (state {_state}) - closing the game", null);
		}
	}
}
