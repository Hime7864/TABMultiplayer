using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// 0.17.0: the physics step, taken out of the tick so it can overlap the frame's drawing.
/// <para>The engine steps the physics 12 times a second (every 83.3 ms of game time); the lockstep ticks 30 times a
/// second, so every second or third tick had a physics step in it. On a big map that step is the largest single cost
/// (about 12 ms at x2), and while a tick runs the engine draws no frame (the next frame waits for the tick's task), so
/// those ticks made the frames uneven.</para>
/// <para>Now a tick's physics step runs before the tick, between ticks: <see cref="Pre"/> (the engine's start-of-step
/// work on the main thread, in simulation scope), the native <c>Space_Step</c> on a worker thread while the frame draws,
/// then <see cref="Post"/> (the new positions into the units) at the start of the next frame, before the tick's
/// commands. The work and its order are the engine's own (DXPhysicWorld.UpdateDefaultTime, split in three), so the
/// result doesn't depend on whether the native step ran on its own thread or not (--no-async-physics runs it in place).
/// What changed for every game is where the step sits: before the tick's commands instead of after them (an order only
/// ever reaches the physics one step, 83 ms, later). Collision callbacks during the native step only answer "do these
/// collide?" (Fire, TrapLava) and change nothing.</para>
/// </summary>
public static class PhysicsStep
{
	/// <summary>The native step in flight, if any.</summary>
	private static Task _task;

	/// <summary>Native step time on the worker thread, and the time a frame waited for it (Stopwatch ticks), for the profile and the stats.</summary>
	public static long AsyncStepTicks, AsyncWaitTicks, AsyncSteps;

	private static Action<DXEntity> _startUpdate;

	private static FieldInfo _postMethods;

	private static MethodInfo _executeAll;

	/// <summary>True while a native step runs on its own thread (its Post hasn't run yet).</summary>
	public static bool Pending { get; private set; }

	/// <summary>0.26.0, the free simulation: the per-body loops before and after the native step run on the sim workers,
	/// as the engine's own physics does (DXHelper_Task.For); the lockstep keeps them in body order.</summary>
	private const int BodyChunk = 1024;

	private static List<DXPhysicBody> _jobBodies;

	private static readonly Action<int> _preJob = delegate(int ci)
	{
		List<DXPhysicBody> bodies = _jobBodies;
		int to = Math.Min(bodies.Count, (ci + 1) * BodyChunk);
		for (int i = ci * BodyChunk; i < to; i++)
		{
			DXEntity e = bodies[i].GameEntity;
			if (e != null)
			{
				SimContext.FreeEnterEntity(e);
				_startUpdate(e);
			}
		}
		SimContext.FreeLeave();
	};

	private static readonly Action<int> _postJob = delegate(int ci)
	{
		List<DXPhysicBody> bodies = _jobBodies;
		int to = Math.Min(bodies.Count, (ci + 1) * BodyChunk);
		for (int i = ci * BodyChunk; i < to; i++)
		{
			DXPhysicBody b = bodies[i];
			if (b.Handle != IntPtr.Zero && b.GameEntity != null && b.GameEntity.PhysicalType != DXBodyType.Static)
			{
				b.OnNewPositionComputed();
			}
		}
	};

	/// <summary>Runs a per-body loop on the sim workers (free simulation).</summary>
	private static void ParallelBodies(List<DXPhysicBody> bodies, Action<int> job)
	{
		_jobBodies = bodies;
		try
		{
			TilePhase.ParallelFor((bodies.Count + BodyChunk - 1) / BodyChunk, job, Math.Max(1, TilePhase.Threads), TilePhase.Pass.Positions);
		}
		finally
		{
			_jobBodies = null;
		}
	}

	private static void Init()
	{
		if (_startUpdate != null)
		{
			return;
		}
		MethodInfo m = typeof(DXEntity).GetMethod("StartUpdatePhysics", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		_startUpdate = (Action<DXEntity>)Delegate.CreateDelegate(typeof(Action<DXEntity>), m);
		_postMethods = typeof(DXPhysicWorld).GetField("PostMethods", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
		_executeAll = _postMethods.FieldType.GetMethod("ExecuteAll", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
	}

	/// <summary>The engine's start of a step: the game's OnStartPhysics, the queued physics actions, every body's start-of-step update (in body order).</summary>
	public static void Pre(DXGame g)
	{
		Init();
		if (!DXPhysicWorld.Initialized || !DXPhysicWorld.Enabled)
		{
			return;
		}
		lock (DXPhysicWorld.Sync)
		{
			g.OnStartPhysics();
			_executeAll.Invoke(_postMethods.GetValue(null), null);
			List<DXPhysicBody> bodies = DXPhysicWorld.Bodies;
			if (SimContext.Free && TilePhase.Threads > 0)
			{
				ParallelBodies(bodies, _preJob);
				return;
			}
			for (int i = 0; i < bodies.Count; i++)
			{
				DXEntity e = bodies[i].GameEntity;
				if (e != null)
				{
					_startUpdate(e);
				}
			}
		}
	}

	/// <summary>The native step (1/12 s).</summary>
	private static void Native()
	{
		lock (DXPhysicWorld.Sync)
		{
			DXPhysicWorld.Step(1.0 / 12.0);
		}
	}

	/// <summary>The engine's end of a step: the game's OnFinishPhysics, then each moving body's new position into its unit (in body order).</summary>
	public static void Post(DXGame g)
	{
		if (!DXPhysicWorld.Initialized || !DXPhysicWorld.Enabled)
		{
			return;
		}
		lock (DXPhysicWorld.Sync)
		{
			g.OnFinishPhysics();
		}
		DXPhysicWorld.TimeLastBodyPosition = DXPhysicWorld.TimeBodyPosition;
		DXPhysicWorld.TimeBodyPosition = g.GameTime;
		DXPhysicWorld.FactorTimeForInterpolation = 1.0 / (DXPhysicWorld.TimeBodyPosition - DXPhysicWorld.TimeLastBodyPosition);
		List<DXPhysicBody> bodies = DXPhysicWorld.Bodies;
		if (SimContext.Free && TilePhase.Threads > 0)
		{
			ParallelBodies(bodies, _postJob);
		}
		else
		{
			for (int i = 0; i < bodies.Count; i++)
			{
				DXPhysicBody b = bodies[i];
				if (b.Handle != IntPtr.Zero && b.GameEntity != null && b.GameEntity.PhysicalType != DXBodyType.Static)
				{
					b.OnNewPositionComputed();
				}
			}
		}
		DXPhysicWorld.NUpdates++;
		DXPhysicWorld.Iteration++;
	}

	/// <summary>A whole step in place (the engine's UpdateDefaultTime, with its loops in body order).</summary>
	public static void Whole(DXGame g)
	{
		Pre(g);
		if (DXPhysicWorld.Initialized && DXPhysicWorld.Enabled)
		{
			Native();
		}
		Post(g);
	}

	/// <summary>Starts the native step on a worker thread (after <see cref="Pre"/>); <see cref="Finish"/> completes it.</summary>
	public static void StartNative()
	{
		Pending = true;
		if (!DXPhysicWorld.Initialized || !DXPhysicWorld.Enabled)
		{
			_task = null;
			return;
		}
		_task = Task.Factory.StartNew(delegate
		{
			long t = Stopwatch.GetTimestamp();
			try
			{
				Native();
			}
			catch (Exception e)
			{
				Log.Warn("Physics step: " + e.Message);
			}
			AsyncStepTicks += Stopwatch.GetTimestamp() - t;
			AsyncSteps++;
		}, TaskCreationOptions.LongRunning);
	}

	/// <summary>Waits for a native step in flight (the next frame, a session change). Doesn't run <see cref="Post"/>.</summary>
	public static void Join()
	{
		Task task = _task;
		if (task == null)
		{
			return;
		}
		if (!task.IsCompleted)
		{
			long t = Stopwatch.GetTimestamp();
			try
			{
				task.Wait();
			}
			catch
			{
			}
			AsyncWaitTicks += Stopwatch.GetTimestamp() - t;
		}
		_task = null;
	}

	/// <summary>Joins the native step and runs its <see cref="Post"/>.</summary>
	public static void Finish(DXGame g)
	{
		Join();
		Pending = false;
		Post(g);
	}

	/// <summary>A new session (or the end of one): waits for any step in flight and forgets it (its Post never runs: the state is replaced).</summary>
	public static void Reset()
	{
		Join();
		Pending = false;
	}
}
