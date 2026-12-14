using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using TABMP.Game;
using TABMP.MP;
using TABMP.Net;

namespace TABMP.Sim;

/// <summary>
/// 0.26.0: the free tick of the hint sync. The game's own update, as the engine's logic task runs it - systems, every
/// entity's update in parallel in whatever order the threads take them, the global update event - paced at 30 ticks a
/// second by the driver, with the physics step taken out of the tick (<see cref="PhysicsStep"/>, the same as the
/// lockstep's: the engine's own physics thread starves on big maps and slows the whole game down). None of the
/// lockstep's determinism work runs: no classification, sorting or tile colours, no per-handler reseeds, no checksum,
/// no queued path finding. What keeps the players' games together is <see cref="HintSync"/>.
/// </summary>
public static partial class Driver
{
	/// <summary>Entities per job of the free tick's parallel update (the workers take jobs until none are left).</summary>
	private const int FreeChunk = 384;

	/// <summary>The entity list of the free tick in progress (read by the worker jobs).</summary>
	private static List<DXEntity> _freeList;

	private static int _freeCount;

	/// <summary>Entities the free ticks updated (not counting plain scenery), summed.</summary>
	public static long FreeUpdated;

	/// <summary>Deferred actions the free ticks ran, summed.</summary>
	public static long FreeDeferred;

	/// <summary>The free tick's worker threads: the physical cores (hyper-threads add CPU time, not speed, to this work),
	/// unless --threads says otherwise.</summary>
	private static int FreeThreads
	{
		get
		{
			if (Config.Current.Parallel > 0)
			{
				return Config.Current.Parallel;
			}
			return Math.Max(1, Hardware.Cores);
		}
	}

	private static readonly Action<int> _freeJob = delegate(int ci)
	{
		List<DXEntity> list = _freeList;
		int from = ci * FreeChunk;
		int to = Math.Min(_freeCount, from + FreeChunk);
		bool own = Ownership.On;
		long updated = 0L;
		for (int j = from; j < to; j++)
		{
			DXEntity e;
			try
			{
				e = list[j];
			}
			catch (ArgumentOutOfRangeException)
			{
				break;
			}
			if (e == null || e.Disposed || Engine.FreeingToPool(e))
			{
				continue;
			}
			int kind = Engine.FreeKind(e);
			if (kind == 0)
			{
				continue;
			}
			bool unit = kind == 2;
			// only a game unit acts for a colony (what an effect makes is never a colony's)
			bool enter = own && unit;
			int saved = (enter ? Ownership.EnterEntity(e) : 0);
			// its draws and the ids of what it makes come from its own stream (the same on every PC)
			SimContext.FreeEnterEntity(e);
			try
			{
				Engine.EntityUpdateFreeBody(e, unit);
				updated++;
				if (unit)
				{
					// the per-tick parts the lockstep moved out of the frame: the sprite pull and the drawn position
					SpritePull.OneAction(e);
					InterpolateOne(e);
				}
			}
			catch (Exception ex)
			{
				if (TicksRun % 300 == 0L)
				{
					Log.Error("Entity update " + e.GetType().Name, ex);
				}
			}
			finally
			{
				if (enter)
				{
					Ownership.Restore(saved);
				}
			}
		}
		SimContext.FreeLeave();
		Interlocked.Add(ref FreeUpdated, updated);
	};

	/// <summary>The stream keys of the work that isn't an entity's (see <see cref="SimContext.Free"/>).</summary>
	private const ulong KeySystemStart = 0x5A50000000000000uL;

	private const ulong KeySystemFinish = 0x5A51000000000000uL;

	private const ulong KeyUpdateEvent = 0xE7E7000000000000uL;

	private const ulong KeyCommand = 0xC0DE000000000000uL;

	/// <summary>A command's stream key: its player and sequence (every PC runs the same command with the same ones).</summary>
	public static ulong CommandKey(NetCommand c)
	{
		return KeyCommand ^ ((ulong)c.Player << 40) ^ c.Seq;
	}

	/// <summary>Starts the free simulation for a hint-sync session at tick 0 (game time anchored here).</summary>
	public static void BeginFree(DXGame g, bool follower)
	{
		Engine.WaitForGameLogic.Invoke(g, null);
		PhysicsStep.Reset();
		PhysicsRebuild.Faulted = false;
		_physicsDoneFor = -1L;
		_pendingPhysicsTick = -1L;
		InitBehaviourType();
		_baseGameTime = g.GameTime;
		DXGame.LastGameTimeIAUpdate = g.GameTime;
		DXPhysicWorld.LastGameTimeUpdatePhysics = g.GameTime;
		SimContext.Tick = 0L;
		SimContext.Follower = follower;
		SimContext.Free = true;
		SimContext.Active = true;
		// the shared randoms draw from the streams (see SimContext.Free); every stream starts again with the session
		RegisterSharedRandoms();
		SimContext.FreeReset();
		_accumulatorStart = -1.0;
		_ticksSinceAnchor = 0L;
		TicksRun = 0L;
		FreeUpdated = 0L;
		FreeDeferred = 0L;
		Trace.Enabled = false;
		RenderCheck.Every = 0;
		Trace.Clear();
		FieldTrace.Clear();
		(long, ulong) result;
		while (_traceOut.TryDequeue(out result))
		{
		}
		Log.Info($"Driver begin (free simulation{(follower ? ", following the host's ids" : "")}) at GameTime {g.GameTime:0.###}, {FreeThreads} update threads ({Hardware.Text})");
		LevelStats.Begin();
	}

	/// <summary>
	/// Shifts the free simulation's clock by <paramref name="ticks"/> (a joining PC following the host's time): positive
	/// lets that many more ticks run now (it fell behind), negative holds the next ones back.
	/// </summary>
	public static void NudgeClock(double ticks)
	{
		if (_accumulatorStart >= 0.0)
		{
			_accumulatorStart -= ticks * TickMs;
		}
	}

	/// <summary>The free tick due next by the clock and how many ticks the clock is ahead of the ticks run (pacing).</summary>
	public static double FreeBacklog
	{
		get
		{
			if (_accumulatorStart < 0.0)
			{
				return 0.0;
			}
			return (_wall.Elapsed.TotalMilliseconds - _accumulatorStart) / TickMs - _ticksSinceAnchor;
		}
	}

	/// <summary>
	/// The free tick's version of <see cref="Step"/>: deferred work, pause and pacing, the physics step, then the tick's
	/// commands (as the hint sync hands them over) and the tick itself as the engine's logic task. No lockstep wait: the
	/// game never holds for another player.
	/// </summary>
	private static bool StepFree(DXGame g, Session s, ILockstep ls)
	{
		long i = ls.NextTick;
		if (EndGame.Stops(i))
		{
			_accumulatorStart = -1.0;
			Stalled = false;
			return false;
		}
		if (g.Paused)
		{
			_accumulatorStart = -1.0;
			Stalled = false;
			return false;
		}
		// the hint sync's host: a joining PC that trails far behind holds the game (pacing restarts when it caught up)
		if (!HintSync.HostMayRun(i))
		{
			_accumulatorStart = -1.0;
			Stalled = true;
			return false;
		}
		double now = _wall.Elapsed.TotalMilliseconds;
		if (_accumulatorStart < 0.0)
		{
			_accumulatorStart = now;
			_ticksSinceAnchor = 0L;
		}
		double due = (now - _accumulatorStart) / TickMs;
		if ((double)_ticksSinceAnchor >= due)
		{
			return false;
		}
		// More than 6 ticks behind (a hitch): don't run them all at once, restart pacing from now.
		if (due - (double)_ticksSinceAnchor > 6.0)
		{
			_accumulatorStart = now - TickMs;
			_ticksSinceAnchor = 0L;
			due = 1.0;
		}
		_catchingUp = due - (double)_ticksSinceAnchor >= 2.0;
		Stalled = false;
		// A tick is due: the world is touched from here on (deferred work, hints, commands), so a native step still in
		// flight is joined first (OnFrame left it running while no tick was due).
		PhysicsStep.Join();
		long tb = Perf.T;
		FreeDeferred += Deferred.RunDueFree(i);
		Perf.Add(Perf.F.TickBetween, tb);
		DeferredRanFor = i;
		if (_physicsDoneFor != i)
		{
			long tp = Perf.T;
			bool later = PhysicsBefore(g, s, ls, i);
			Perf.Add(Perf.F.TickPhysics, tp);
			if (later)
			{
				return false;
			}
		}
		long tc = Perf.T;
		LevelStats.Tick();
		Perf.Add(Perf.F.ColonyStats, tc);
		SimContext.Tick = i;
		double gameTime = _baseGameTime + (double)i * TickMs;
		g.GameTime = gameTime;
		DXGame.LastGameTimeIAUpdate = gameTime;
		long tcmd = Perf.T;
		// The hint sync's inbound work first (a joining PC: the host's hints and the commands it relayed, in the order
		// they came), then this tick's commands: all with the world at rest, before the tick starts.
		HintSync.BeforeTick(i);
		List<NetCommand> list = ls.Take(i);
		s.OnTickCommands(i, list);
		foreach (NetCommand item in list)
		{
			using (SimContext.Enter())
			{
				SimContext.FreeEnterContext(CommandKey(item));
				if (Patches._freeIdTrace)
				{
					SimContext.FreeNote = $"command {item.Player}/{item.Seq}";
				}
				try
				{
					Replay.Execute(item, s.Me);
				}
				catch (Exception e)
				{
					Log.Error("Command execution failed", e);
				}
				finally
				{
					SimContext.FreeLeave();
				}
			}
		}
		if (list.Count > 0)
		{
			// the host: on to the joining players, the ones its game carried out
			HintSync.AfterCommands(list, i);
			FreeDeferred += Deferred.RunDueFree(i);
		}
		Perf.Add(Perf.F.TickCommands, tcmd);
		_ticksSinceAnchor++;
		Task task = Task.Factory.StartNew(delegate
		{
			RunFreeTick(g, i);
		});
		Engine.TaskLogic(g) = task;
		return true;
	}

	/// <summary>The free tick task's entry point.</summary>
	private static void RunFreeTick(DXGame g, long n)
	{
		long cpu = Perf.ThreadCpu();
		InTick = true;
		try
		{
			RunFreeTickBody(g, n);
		}
		finally
		{
			InTick = false;
			Perf.TickCpu += Perf.ThreadCpu() - cpu;
		}
	}

	/// <summary>One free tick, under the engine's logic lock and in (free) simulation scope.</summary>
	private static void RunFreeTickBody(DXGame g, long n)
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		bool perSystem = Perf.Detail;
		long t0;
		lock (DXGame.SyncLogic)
		{
			LockWaitMs += stopwatch.Elapsed.TotalMilliseconds;
			using (SimContext.Enter())
			{
				Engine.SetUpdatingGameLogic(v: true);
				try
				{
					if (PhysicsStep.Pending)
					{
						long tp = Stopwatch.GetTimestamp();
						try
						{
							PhysicsStep.Finish(g);
						}
						catch (Exception e0)
						{
							Log.Error("Physics step end in tick " + n, e0);
						}
						PhasePhysicsEndMs += Since(tp);
					}
					t0 = Stopwatch.GetTimestamp();
					List<DXSystem> systems = Engine.Systems(g);
					for (int i = 0; i < systems.Count; i++)
					{
						DXSystem sys = systems[i];
						if (sys != null && sys.Enabled)
						{
							SimContext.FreeEnterContext(KeySystemStart + (ulong)i);
							if (Patches._freeIdTrace)
							{
								SimContext.FreeNote = "system " + i + " " + sys.GetType().Name;
							}
							long since = (perSystem ? Profiler.T : 0);
							try
							{
								sys.OnStartUpdate();
							}
							catch (Exception e)
							{
								Log.Error("System.OnStartUpdate " + sys.GetType().Name, e);
							}
							if (perSystem)
							{
								Perf.System(SysName(sys), since);
							}
						}
					}
					PhaseSystemsMs += Since(t0);
					// Every entity, in parallel: the engine's own logic task does the same (DXHelper_Task.For over the list).
					t0 = Stopwatch.GetTimestamp();
					List<DXEntity> list = Engine.Entities(g);
					int count = (LastEntityCount = list.Count);
					Engine.FastTick(n, count);
					_freeList = list;
					_freeCount = count;
					long before = FreeUpdated;
					TilePhase.ParallelFor((count + FreeChunk - 1) / FreeChunk, _freeJob, FreeThreads, TilePhase.Pass.Units);
					_freeList = null;
					PhaseSharedUnits += FreeUpdated - before;
					PhaseSharedMs += Since(t0);
					t0 = Stopwatch.GetTimestamp();
					SimContext.FreeEnterContext(KeyUpdateEvent);
					try
					{
						Engine.RaiseOnUpdate(g);
					}
					catch (Exception e2)
					{
						Log.Error("EventOnUpdate", e2);
					}
					PhaseEventMs += Since(t0);
					t0 = Stopwatch.GetTimestamp();
					for (int l = 0; l < systems.Count; l++)
					{
						DXSystem sys2 = systems[l];
						if (sys2 != null && sys2.Enabled)
						{
							SimContext.FreeEnterContext(KeySystemFinish + (ulong)l);
							if (Patches._freeIdTrace)
							{
								SimContext.FreeNote = "system finish " + l + " " + sys2.GetType().Name;
							}
							long since3 = (perSystem ? Profiler.T : 0);
							try
							{
								sys2.OnFinishUpdate();
							}
							catch (Exception e3)
							{
								Log.Error("System.OnFinishUpdate " + sys2.GetType().Name, e3);
							}
							if (perSystem)
							{
								Perf.System(SysName(sys2), since3);
							}
						}
					}
					PhaseFinishMs += Since(t0);
					g.IAIteration++;
					g.IAIterationInt++;
					// the tick's path requests, solved now in their makers' order: the same paths at the same tick on every PC
					if (Paths.FreeInTick)
					{
						t0 = Stopwatch.GetTimestamp();
						Paths.Process();
						PhasePathsMs += Since(t0);
					}
				}
				finally
				{
					SimContext.FreeLeave();
					Engine.SetUpdatingGameLogic(v: false);
					Engine.SetLastTimeIAUpdate(DXHelper_Environment.Ticks);
				}
			}
			t0 = Stopwatch.GetTimestamp();
			TicksRun++;
			long ta = t0;
			Ownership.AfterTick(n);
			ta = Lap(ref PhaseOwnersMs, ta);
			Telescope.AfterTick();
			ta = Lap(ref PhaseTelescopeMs, ta);
			Colonies.AfterTick();
			ta = Lap(ref PhaseColoniesMs, ta);
			WaveSplit.AfterTick(n);
			ta = Lap(ref PhaseWavesMs, ta);
			Mayors.ColonyTick(n);
			ta = Lap(ref PhaseMayorsMs, ta);
			TeamHud.AfterTick(n);
			Lap(ref PhaseTeamMs, ta);
			PhaseAfterMs += Since(t0);
		}
		// Test (--tick-cost): a PC whose ticks are this much slower.
		if (Config.Current.TickCost > 0)
		{
			double until = stopwatch.Elapsed.TotalMilliseconds + Config.Current.TickCost;
			while (stopwatch.Elapsed.TotalMilliseconds < until)
			{
			}
		}
		LastTickMs = stopwatch.Elapsed.TotalMilliseconds;
		AvgTickMs = AvgTickMs * 0.95 + LastTickMs * 0.05;
		if (LastTickMs > MaxTickMs)
		{
			MaxTickMs = LastTickMs;
		}
		TickMsSum += LastTickMs;
		TicksTimed++;
		Engine.TotalTimeInLogic(g) += LastTickMs;
	}
}
