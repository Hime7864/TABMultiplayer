using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DXVision;

namespace TABMP.Sim;

/// <summary>
/// Timings for the performance panel (<see cref="TABMP.MP.PerfPanel"/>, Ctrl+Shift+L): the parts of every frame on the
/// main thread (always on: a few timestamps a frame) and, while the panel shows, each system of every tick and each
/// entity type's updates on every 10th tick (CPU time on whichever thread ran them). Sums of Stopwatch ticks that the
/// panel reads as differences. Timing only: nothing here reads or writes game state.
/// </summary>
public static class Perf
{
	/// <summary>The parts of a frame (main thread). <see cref="F.Hook"/> holds the ones after it.</summary>
	public enum F
	{
		/// <summary>From one frame's game-logic hook to the next: the whole frame.</summary>
		Frame,
		/// <summary>The mod's per-frame hook (the engine's own frame is the rest).</summary>
		Hook,
		PhysicsJoin,
		/// <summary>Session.Pump, including the parts below up to <see cref="F.AutoSave"/>.</summary>
		Pump,
		Network,
		Colonies,
		Supplies,
		Pings,
		Markers,
		Ghosts,
		Cursors,
		CoopHud,
		AutoSave,
		/// <summary>Starting the frame's due ticks, including the parts below up to <see cref="F.TickCommands"/>.</summary>
		Ticks,
		TickWait,
		TickBetween,
		TickPhysics,
		ColonyStats,
		TickCommands,
		Flush,
		Info,
		LoadScreen,
		Invite,
		SyncHint,
		NetPanel,
		Panel,
		/// <summary>0.25.16: the players' units put in their drawing state before the engine's scene update, and back after
		/// it (<see cref="ClientSim"/>; both outside the mod's hook).</summary>
		ClientSimDraw,
		ClientSimRestore,
		Count
	}

	/// <summary>Thread roles for the panel's CPU split (the tick runs on a pool thread among other work: it is measured
	/// itself, <see cref="TickCpu"/>).</summary>
	public const int RoleMain = 1;

	public const int RoleWorker = 2;

	/// <summary>The ticks' own CPU time on their thread, summed (100 ns units, <see cref="ThreadCpu"/>).</summary>
	public static long TickCpu;

	/// <summary>Each frame part's Stopwatch ticks, summed since the start.</summary>
	public static readonly long[] Frame = new long[(int)F.Count];

	public static long Frames;

	private static long _frameStart;

	/// <summary>The panel shows: the systems and the entity types are timed too.</summary>
	public static volatile bool Detail;

	/// <summary>This tick's entity updates are timed per type (every 10th tick while <see cref="Detail"/>).</summary>
	public static volatile bool SampleTick;

	public static long SampledTicks;

	private static readonly object _lock = new object();

	private static readonly Dictionary<string, long> _systems = new Dictionary<string, long>();

	/// <summary>Each thread's entity-type times since the last merge (written only by that thread, in a tick).</summary>
	[ThreadStatic]
	private static Dictionary<Type, long[]> _local;

	private static readonly List<Dictionary<Type, long[]>> _locals = new List<Dictionary<Type, long[]>>();

	/// <summary>Entity type: updates and Stopwatch ticks, merged after each sampled tick.</summary>
	private static readonly Dictionary<Type, long[]> _types = new Dictionary<Type, long[]>();

	private static readonly Dictionary<uint, int> _roles = new Dictionary<uint, int>();

	[ThreadStatic]
	private static int _noted;

	[DllImport("kernel32.dll")]
	private static extern uint GetCurrentThreadId();

	[DllImport("kernel32.dll")]
	private static extern IntPtr GetCurrentThread();

	[DllImport("kernel32.dll")]
	private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);

	/// <summary>The calling thread's CPU time so far (kernel + user, 100 ns units; Windows updates it at its clock tick,
	/// so one short stretch reads coarse, a second of them averages out).</summary>
	public static long ThreadCpu()
	{
		GetThreadTimes(GetCurrentThread(), out _, out _, out long kernel, out long user);
		return kernel + user;
	}

	public static long T => Stopwatch.GetTimestamp();

	public static double Ms(long ticks)
	{
		return ticks * 1000.0 / Stopwatch.Frequency;
	}

	public static void Add(F part, long since)
	{
		Frame[(int)part] += Stopwatch.GetTimestamp() - since;
	}

	/// <summary>A frame's hook starts: the time since the last one is one whole frame.</summary>
	public static void FrameStart(long now)
	{
		if (_frameStart > 0)
		{
			Frame[(int)F.Frame] += now - _frameStart;
			Frames++;
		}
		_frameStart = now;
	}

	/// <summary>A system's OnStartUpdate or OnFinishUpdate took the time since <paramref name="since"/> (tick thread).</summary>
	public static void System(string name, long since)
	{
		long d = Stopwatch.GetTimestamp() - since;
		lock (_lock)
		{
			_systems.TryGetValue(name, out long v);
			_systems[name] = v + d;
		}
	}

	/// <summary>One entity update took <paramref name="ticks"/> (on the thread that ran it).</summary>
	public static void Entity(DXEntity e, long ticks)
	{
		Dictionary<Type, long[]> d = _local;
		if (d == null)
		{
			d = (_local = new Dictionary<Type, long[]>());
			lock (_lock)
			{
				_locals.Add(d);
			}
		}
		Type t = e.GetType();
		if (!d.TryGetValue(t, out long[] a))
		{
			a = (d[t] = new long[2]);
		}
		a[0]++;
		a[1] += ticks;
	}

	/// <summary>After a sampled tick (tick thread; no batch running, so no thread is writing its table): every thread's
	/// entity-type times into the total.</summary>
	public static void MergeTypes()
	{
		lock (_lock)
		{
			foreach (Dictionary<Type, long[]> d in _locals)
			{
				foreach (KeyValuePair<Type, long[]> kv in d)
				{
					if (kv.Value[0] == 0)
					{
						continue;
					}
					if (!_types.TryGetValue(kv.Key, out long[] a))
					{
						a = (_types[kv.Key] = new long[2]);
					}
					a[0] += kv.Value[0];
					a[1] += kv.Value[1];
					kv.Value[0] = 0L;
					kv.Value[1] = 0L;
				}
			}
		}
	}

	/// <summary>The systems' times since the last call (Stopwatch ticks), emptied.</summary>
	public static List<KeyValuePair<string, long>> TakeSystems()
	{
		lock (_lock)
		{
			List<KeyValuePair<string, long>> list = new List<KeyValuePair<string, long>>(_systems);
			_systems.Clear();
			return list;
		}
	}

	/// <summary>The entity types' updates and times since the last call, emptied.</summary>
	public static List<KeyValuePair<Type, long[]>> TakeTypes()
	{
		lock (_lock)
		{
			List<KeyValuePair<Type, long[]>> list = new List<KeyValuePair<Type, long[]>>(_types);
			_types.Clear();
			return list;
		}
	}

	/// <summary>Notes this thread's role for the CPU split (once per thread and role).</summary>
	public static void NoteThread(int role)
	{
		if (_noted == role)
		{
			return;
		}
		_noted = role;
		uint id = GetCurrentThreadId();
		lock (_lock)
		{
			_roles[id] = role;
		}
	}

	/// <summary>The role of each noted Windows thread id.</summary>
	public static Dictionary<uint, int> Roles()
	{
		lock (_lock)
		{
			return new Dictionary<uint, int>(_roles);
		}
	}
}
