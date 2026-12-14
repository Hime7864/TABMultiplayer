using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// The multi-core simulation's worker side: runs the tiles of one colour in parallel (see <see cref="Driver"/>) and
/// keeps the result independent of which thread runs which tile and when:
/// <list type="bullet">
/// <item>Ids: tile r (of t tiles in the colour) gives its k-th new unit the id base + k x t + r + 1, so ids interleave
/// by rank, whatever the timing; afterwards the counter jumps past the largest.</item>
/// <item>Shared writes (physics actions, path requests, deferred work) made from a tile are captured as operations and
/// run after the colour, tile by tile in rank order, on the tick thread.</item>
/// </list>
/// The workers are long-lived threads that spin briefly, then sleep, between jobs.
/// </summary>
public static class TilePhase
{
	/// <summary>A tile: its key (x | y &lt;&lt; 6), its rank in the colour, its units' range in the shared array, the ids it gave and its captured operations.</summary>
	public sealed class Tile
	{
		public int Key;

		public int Rank;

		public int Start;

		public int Count;

		public int Ids;

		public long LastId;

		public readonly List<Action> Ops = new List<Action>();
	}

	[ThreadStatic]
	/// <summary>The tile this worker thread is running (null outside a tile).</summary>
	private static Tile _cur;

	/// <summary>The sim id counter at the colour's start, and the colour's tile count (the id stride).</summary>
	private static long _base;

	private static int _t;

	public static long OpsCaptured;

	public static long ColoursRun;

	public static long TilesRun;

	public static long ParallelColours;

	/// <summary>The work the workers do, for the performance panel's split.</summary>
	public enum Pass
	{
		/// <summary>Sorting the entity list into shared units, local entities and plain scenery (the tick's start).</summary>
		Classify,
		/// <summary>Putting each tile's units in id order.</summary>
		Sort,
		/// <summary>The shared units' updates, colour by colour.</summary>
		Units,
		/// <summary>The sprite steps (SpritePull).</summary>
		Sprites,
		/// <summary>The units' positions from their physics bodies.</summary>
		Positions,
		/// <summary>The checksum's rows.</summary>
		Checksum,
		Count
	}

	/// <summary>For the performance panel, per pass: batches run, the time the calling thread spent in them, and the time
	/// the workers spent running their jobs (Stopwatch ticks).</summary>
	public static readonly long[] PassBatches = new long[(int)Pass.Count];

	public static readonly long[] PassTicks = new long[(int)Pass.Count];

	public static readonly long[] PassJobTicks = new long[(int)Pass.Count];

	private static Thread[] _workers = new Thread[0];

	private static readonly object _gate = new object();

	/// <summary>The calling thread sleeps on this until its batch's last job is done.</summary>
	private static readonly object _doneGate = new object();

	/// <summary>
	/// One <see cref="ParallelFor"/> call's jobs: the workers take indices until none are left, and the one that finishes
	/// the last job wakes the caller. A new one per call, so a worker still holding the previous batch finds it used up.
	/// </summary>
	private sealed class Batch
	{
		public Action<int> Job;

		public int Count;

		public int Next;

		public int Left;

		/// <summary>The <see cref="Pass"/> the jobs' time is counted under.</summary>
		public int Pass;

		public volatile Exception Failure;
	}

	/// <summary>The latest batch (published before <see cref="_gen"/> moves on).</summary>
	private static volatile Batch _batch;

	private static Tile[] _run;

	private static int[] _runOrder;

	private static DXEntity[] _ents;

	private static Action<DXEntity> _update;

	private static int _gen;

	private static int _sleepers;

	/// <summary>
	/// How long an idle worker (and a caller waiting for its batch) spins before it sleeps: 50 µs. 0.25.12: was 0.5 ms,
	/// longer than most gaps between a tick's 19 batches, so every worker spun through the whole tick.
	/// </summary>
	private static long _spinTicks = Stopwatch.Frequency / 20000;

	private static readonly Action<int> _tileJob = delegate(int i)
	{
		RunTile(_run[_runOrder[i]]);
	};

	public static bool InTile => _cur != null;

	private static bool _countNoted;

	public static int Threads { get; private set; }

	/// <summary>In a tile: the tile's next id (see the class summary). False outside a tile.</summary>
	public static bool TryNextSimId(out long n)
	{
		Tile cur = _cur;
		if (cur == null)
		{
			n = 0L;
			return false;
		}
		n = _base + (long)cur.Ids * (long)_t + cur.Rank + 1;
		cur.Ids++;
		cur.LastId = n;
		return true;
	}

	/// <summary>Gives a tile's last id back (an effect that took it was moved to the local band).</summary>
	public static bool TryGiveBack(long low, out bool handled)
	{
		Tile cur = _cur;
		handled = cur != null;
		if (cur == null || low != cur.LastId || cur.Ids == 0)
		{
			return false;
		}
		cur.Ids--;
		cur.LastId = ((cur.Ids > 0) ? (_base + (long)(cur.Ids - 1) * (long)_t + cur.Rank + 1) : 0);
		return true;
	}

	/// <summary>In a tile: keeps <paramref name="op"/> to run after the colour. False outside a tile (the caller runs it now).</summary>
	public static bool Capture(Action op)
	{
		Tile cur = _cur;
		if (cur == null)
		{
			return false;
		}
		cur.Ops.Add(op);
		Interlocked.Increment(ref OpsCaptured);
		return true;
	}

	public static void Patch(Harmony h)
	{
		h.Patch(AccessTools.Method(typeof(DXPhysicWorld), "Invoke", new Type[1] { typeof(Action) }), new HarmonyMethod(typeof(TilePhase), "PhysicsInvoke_Prefix"));
	}

	/// <summary>Physics actions from a tile are captured (the physics world isn't thread-safe and their order matters).</summary>
	public static bool PhysicsInvoke_Prefix(Action action)
	{
		return !Capture(delegate
		{
			DXPhysicWorld.Invoke(action);
		});
	}

	/// <summary>Starts worker threads up to <paramref name="n"/>.</summary>
	private static void EnsureWorkers(int n)
	{
		if (_workers.Length == n)
		{
			return;
		}
		if (_workers.Length != 0)
		{
			// The workers are made once per process; the work-stealing batches run on any number of them (and no result
			// depends on how many), so a later caller asking for another count shares the ones there are.
			if (!_countNoted)
			{
				_countNoted = true;
				Log.Info($"Tile updates: keeping the {_workers.Length} worker threads (asked for {n})");
			}
			return;
		}
		_workers = new Thread[n];
		for (int i = 0; i < n; i++)
		{
			int me = i;
			Thread thread = new Thread((ThreadStart)delegate
			{
				WorkerLoop(me);
			}, 4194304)
			{
				IsBackground = true,
				Name = "TABMP sim worker " + i
			};
			_workers[i] = thread;
			thread.Start();
		}
		Threads = n;
		Log.Info(string.Format("Tile updates: {0} worker thread{1} ({2})", n, (n == 1) ? "" : "s", Hardware.Text));
	}

	/// <summary>A worker: waits for a new batch (spins briefly, then sleeps), then takes its jobs until none are left.</summary>
	private static void WorkerLoop(int me)
	{
		SimContext.Enter();
		Perf.NoteThread(Perf.RoleWorker);
		int num = 0;
		while (true)
		{
			if (Volatile.Read(ref _gen) == num)
			{
				long num2 = Stopwatch.GetTimestamp() + _spinTicks;
				int num3 = 0;
				while (Volatile.Read(ref _gen) == num && Stopwatch.GetTimestamp() < num2)
				{
					Thread.SpinWait(30);
					if ((++num3 & 0x3F) == 0)
					{
						Thread.Yield();
					}
				}
				if (Volatile.Read(ref _gen) == num)
				{
					lock (_gate)
					{
						Interlocked.Increment(ref _sleepers);
						while (Volatile.Read(ref _gen) == num)
						{
							Monitor.Wait(_gate);
						}
						Interlocked.Decrement(ref _sleepers);
					}
				}
			}
			num = Volatile.Read(ref _gen);
			RunJobs(_batch);
		}
	}

	/// <summary>Takes the batch's next job until none are left; whoever finishes the last one wakes the caller.</summary>
	private static void RunJobs(Batch b)
	{
		while (true)
		{
			int i = Interlocked.Increment(ref b.Next) - 1;
			if (i >= b.Count)
			{
				return;
			}
			long t = Stopwatch.GetTimestamp();
			try
			{
				b.Job(i);
			}
			catch (Exception failure)
			{
				b.Failure = failure;
			}
			Interlocked.Add(ref PassJobTicks[b.Pass], Stopwatch.GetTimestamp() - t);
			if (Interlocked.Decrement(ref b.Left) == 0)
			{
				lock (_doneGate)
				{
					Monitor.PulseAll(_doneGate);
				}
			}
		}
	}

	/// <summary>Updates a tile's units in order, with the tile set as this thread's current tile.</summary>
	private static void RunTile(Tile t)
	{
		_cur = t;
		try
		{
			for (int i = t.Start; i < t.Start + t.Count; i++)
			{
				DXEntity dXEntity = _ents[i];
				if (!dXEntity.Disposed && !Engine.FreeingToPool(dXEntity))
				{
					_update(dXEntity);
				}
			}
		}
		finally
		{
			_cur = null;
		}
		Interlocked.Increment(ref TilesRun);
	}

	/// <summary>
	/// Runs body(0..count-1) on the workers; returns when all are done (rethrows a failure). Wakes no more sleeping workers
	/// than there are jobs. The calling thread runs no job (its thread-static game state stays its own): after a short
	/// spin it sleeps until the last job is done.
	/// </summary>
	public static void ParallelFor(int count, Action<int> body, int threads, Pass pass)
	{
		if (count <= 0)
		{
			return;
		}
		EnsureWorkers(Math.Max(1, threads));
		long start = Stopwatch.GetTimestamp();
		Batch b = new Batch
		{
			Job = body,
			Count = count,
			Left = count,
			Pass = (int)pass
		};
		_batch = b;
		Interlocked.Increment(ref _gen);
		int wake = Math.Min(Volatile.Read(ref _sleepers), count);
		if (wake > 0)
		{
			lock (_gate)
			{
				for (int i = 0; i < wake; i++)
				{
					Monitor.Pulse(_gate);
				}
			}
		}
		long until = Stopwatch.GetTimestamp() + _spinTicks;
		while (Volatile.Read(ref b.Left) > 0 && Stopwatch.GetTimestamp() < until)
		{
			Thread.SpinWait(20);
		}
		if (Volatile.Read(ref b.Left) > 0)
		{
			lock (_doneGate)
			{
				while (Volatile.Read(ref b.Left) > 0)
				{
					Monitor.Wait(_doneGate);
				}
			}
		}
		PassTicks[(int)pass] += Stopwatch.GetTimestamp() - start;
		PassBatches[(int)pass]++;
		if (b.Failure != null)
		{
			throw new InvalidOperationException("work on a sim worker thread failed", b.Failure);
		}
	}

	/// <summary>Runs one colour's tiles in parallel, then advances the id counter and runs the captured operations in rank order.</summary>
	public static void RunColour(Tile[] tiles, int count, int[] runOrder, DXEntity[] ents, Action<DXEntity> update, int threads, Pass pass)
	{
		if (count == 0)
		{
			return;
		}
		EnsureWorkers(Math.Max(1, threads));
		_base = SimContext.NextId;
		_t = count;
		for (int i = 0; i < count; i++)
		{
			tiles[i].Rank = i;
			tiles[i].Ids = 0;
			tiles[i].LastId = 0L;
			tiles[i].Ops.Clear();
		}
		_run = tiles;
		_runOrder = runOrder;
		_ents = ents;
		_update = update;
		int num = Math.Min(_workers.Length, count);
		ParallelFor(count, _tileJob, threads, pass);
		ColoursRun++;
		if (num > 1)
		{
			ParallelColours++;
		}
		int num2 = 0;
		for (int j = 0; j < count; j++)
		{
			if (tiles[j].Ids > num2)
			{
				num2 = tiles[j].Ids;
			}
		}
		if (num2 > 0)
		{
			SimContext.NextId = _base + (long)num2 * (long)count;
		}
		for (int k = 0; k < count; k++)
		{
			List<Action> ops = tiles[k].Ops;
			for (int l = 0; l < ops.Count; l++)
			{
				try
				{
					ops[l]();
				}
				catch (Exception e)
				{
					Log.Error("Tile update: a deferred write failed", e);
				}
			}
			ops.Clear();
		}
	}
}
