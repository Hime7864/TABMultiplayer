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
/// work on the main thread, in simulation scope), the native <c>Space_Step</c> inline or on a worker while the frame
/// draws, then <see cref="Post"/> (the new positions into the units). The final step's Post always runs in the tick
/// task, after commands, so commands read the same positions in live play and replay. Collision callbacks during the
/// native step only answer "do these collide?" (Fire, TrapLava) and change nothing.</para>
/// </summary>
public static class PhysicsStep
{
	/// <summary>The native step in flight, if any.</summary>
	private static volatile Task _task;

	/// <summary>Native step time on the worker thread, and the time a frame waited for it (Stopwatch ticks), for the profile and the stats.</summary>
	public static long AsyncStepTicks, AsyncWaitTicks, AsyncSteps;

	private static Action<DXEntity> _startUpdate;

	private static FieldInfo _postMethods;

	private static MethodInfo _executeAll;

	/// <summary>The final step still needs its Post, whether or not its native work ran on a worker.</summary>
	public static bool Pending { get; private set; }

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
		for (int i = 0; i < bodies.Count; i++)
		{
			DXPhysicBody b = bodies[i];
			if (b.Handle != IntPtr.Zero && b.GameEntity != null && b.GameEntity.PhysicalType != DXBodyType.Static)
			{
				b.OnNewPositionComputed();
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

	/// <summary>Runs the final native step after <see cref="Pre"/>. Only the worker can overlap a frame;
	/// both paths leave publication to <see cref="Finish"/>. Returns true only if a worker was started.</summary>
	public static bool StartNative(bool runAsync)
	{
		if (Pending)
		{
			throw new InvalidOperationException("The previous physics step has not finished");
		}
		if (DXPhysicWorld.Initialized && DXPhysicWorld.Enabled)
		{
			if (runAsync)
			{
				// One short step at a time. Use the pool, not a new thread for every step.
				_task = Task.Run(delegate
				{
					long t = Stopwatch.GetTimestamp();
					Native();
					AsyncStepTicks += Stopwatch.GetTimestamp() - t;
					AsyncSteps++;
				});
			}
			else
			{
				Native();
			}
		}
		Pending = true;
		return _task != null;
	}

	/// <summary>A save callback on another thread must neither block the step nor consume its result.</summary>
	internal static void ObserveCompleted()
	{
		Task task = _task;
		if (task != null)
		{
			if (!task.IsCompleted)
			{
				throw new InvalidOperationException("Physics is still running");
			}
			task.GetAwaiter().GetResult();
		}
	}

	/// <summary>Waits for a native step in flight (the next frame, a session change). Doesn't run <see cref="Post"/>.</summary>
	public static void Join()
	{
		Task task = _task;
		if (task == null)
		{
			return;
		}
		long t = task.IsCompleted ? 0L : Stopwatch.GetTimestamp();
		try
		{
			// IsCompleted includes faults and cancellations. Observe them even when no wait is needed.
			task.GetAwaiter().GetResult();
		}
		catch
		{
			Pending = false;
			throw;
		}
		finally
		{
			_task = null;
			if (t != 0L)
			{
				AsyncWaitTicks += Stopwatch.GetTimestamp() - t;
			}
		}
	}

	/// <summary>Joins the native step and runs its <see cref="Post"/>.</summary>
	public static void Finish(DXGame g)
	{
		Join();
		if (Pending)
		{
			Pending = false;
			Post(g);
		}
	}

	/// <summary>A new session (or the end of one): waits for any step in flight and forgets it (its Post never runs: the state is replaced).</summary>
	public static void Reset()
	{
		Join();
		Pending = false;
	}
}
