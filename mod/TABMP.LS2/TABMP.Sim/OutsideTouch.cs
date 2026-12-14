using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using DXVision;
using TABMP.Game;
using TABMP.MP;

namespace TABMP.Sim;

/// <summary>
/// A runtime check for code outside the simulation (drawing, UI, background threads) touching simulation state while
/// the lockstep runs: the engine reports each such touch (DXSim.Touch, woven in at scene, physics and world-grid
/// operations). They are counted by kind and call site, and the first few are logged - each one is a possible source
/// of desyncs. The summary is written at the end of a run (touches.txt).
/// </summary>
public static class OutsideTouch
{
	/// <summary>The touch kinds, as numbered by the engine hook.</summary>
	public static readonly string[] Names = new string[10] { "", "entity added to the scene", "entity removed from the scene", "physics action queued", "physics body changed", "pathfinding cell set", "entity moved between world-grid cells", "physics query", "physics body created/disposed", "entity's pathfinding block updated" };

	private const int Kinds = 10;

	private const int LogPerKind = 25;

	private const int LogPerKey = 2;

	private static readonly long[] _n = new long[10];

	private static readonly long[] _inTick = new long[10];

	private static readonly int[] _logged = new int[10];

	private static readonly object _lock = new object();

	private static readonly Dictionary<(int kind, Type type, MethodInfo m, int flags), long> _byKey = new Dictionary<(int, Type, MethodInfo, int), long>();

	[ThreadStatic]
	private static bool _busy;

	/// <summary>True when the current code is outside the simulation while the lockstep runs (what the engine asks before reporting a touch).</summary>
	public static bool Outside
	{
		get
		{
			// the free simulation (hint sync) has nothing to keep apart: the engine's own threads touch the world as usual
			if (!_busy && SimContext.Active && !SimContext.Free && (!SimContext.InSim || SimContext.InVisual))
			{
				return Session.LockstepRunning;
			}
			return false;
		}
	}

	public static long Total
	{
		get
		{
			long num = 0L;
			for (int i = 1; i < 10; i++)
			{
				num += Interlocked.Read(ref _n[i]);
			}
			return num;
		}
	}

	public static void Reset()
	{
		lock (_lock)
		{
			Array.Clear(_n, 0, 10);
			Array.Clear(_inTick, 0, 10);
			Array.Clear(_logged, 0, 10);
			_byKey.Clear();
		}
	}

	/// <summary>Records one touch (counted per kind and per call site; the first few logged with a stack).</summary>
	public static void Note(int kind, object subject, Delegate action)
	{
		if (kind <= 0 || kind >= 10 || _busy)
		{
			return;
		}
		Config current = Config.Current;
		if (current != null && !current.Diagnostics)
		{
			return;
		}
		_busy = true;
		try
		{
			Interlocked.Increment(ref _n[kind]);
			bool inTick = Driver.InTick;
			if (inTick)
			{
				Interlocked.Increment(ref _inTick[kind]);
			}
			DXEntity dXEntity = subject as DXEntity;
			if (subject is DXPhysicBody dXPhysicBody)
			{
				dXEntity = dXPhysicBody.GameEntity;
			}
			Type item = dXEntity?.GetType() ?? subject?.GetType();
			int num = 0;
			if (dXEntity != null)
			{
				if (dXEntity.PhysicalType != 0)
				{
					num |= 1;
				}
				if (dXEntity.PathfindingBlockMask != 0)
				{
					num |= 2;
				}
				if (SimContext.IsLocalId(dXEntity.ID))
				{
					num |= 4;
				}
				if (SimContext.IsPrivate(dXEntity.ID))
				{
					num |= 8;
				}
			}
			if (SimContext.InVisual)
			{
				num |= 0x10;
			}
			(int, Type, MethodInfo, int) tuple = (kind, item, action?.Method, num);
			bool flag;
			lock (_lock)
			{
				_byKey.TryGetValue(tuple, out var value);
				_byKey[tuple] = value + 1;
				flag = value < 2 && _logged[kind] < 25;
				if (flag)
				{
					_logged[kind]++;
				}
			}
			if (flag)
			{
				Log.Info("OUTSIDE THE SIMULATION: " + Names[kind] + ": " + Describe(tuple) + ((dXEntity != null) ? $" #{dXEntity.ID:X} at ({dXEntity.Position.X:0.##}, {dXEntity.Position.Y:0.##})" : "") + " " + string.Format("(tick {0}{1}, thread {2}) at {3}", SimContext.Tick, inTick ? ", while a tick runs" : "", Thread.CurrentThread.ManagedThreadId, Trace.SiteOf(14)));
			}
		}
		catch
		{
		}
		finally
		{
			_busy = false;
		}
	}

	private static string Describe((int kind, Type type, MethodInfo m, int flags) k)
	{
		StringBuilder stringBuilder = new StringBuilder();
		stringBuilder.Append((k.type == null) ? "-" : (G.ReadableTypeName(k.type) ?? k.type.Name));
		List<string> list = new List<string>();
		if (((uint)k.flags & (true ? 1u : 0u)) != 0)
		{
			list.Add("has physics");
		}
		if (((uint)k.flags & 2u) != 0)
		{
			list.Add("blocks paths");
		}
		if (((uint)k.flags & 8u) != 0)
		{
			list.Add("local id");
		}
		else if (((uint)k.flags & 4u) != 0)
		{
			list.Add("local id from loading");
		}
		if (((uint)k.flags & 0x10u) != 0)
		{
			list.Add("visual scope");
		}
		if (list.Count > 0)
		{
			stringBuilder.Append(" [").Append(string.Join(", ", list)).Append(']');
		}
		if (k.m != null)
		{
			stringBuilder.Append(" action ").Append(G.ReadableTypeName(k.m.DeclaringType) ?? k.m.DeclaringType?.Name).Append('.')
				.Append(k.m.Name);
		}
		return stringBuilder.ToString();
	}

	/// <summary>The touches by kind and call site, most frequent first.</summary>
	public static string Summary()
	{
		StringBuilder stringBuilder = new StringBuilder();
		lock (_lock)
		{
			long num = 0L;
			for (int i = 1; i < 10; i++)
			{
				num += _n[i];
			}
			stringBuilder.AppendLine($"  touches from outside the simulation: {num}" + ((num == 0L) ? " (none)" : ""));
			for (int j = 1; j < 10; j++)
			{
				if (_n[j] > 0)
				{
					stringBuilder.AppendLine($"    {Names[j]}: {_n[j]} ({_inTick[j]} while a tick ran)");
				}
			}
			foreach (KeyValuePair<(int, Type, MethodInfo, int), long> item in _byKey.OrderByDescending((KeyValuePair<(int kind, Type type, MethodInfo m, int flags), long> x) => x.Value).Take(20))
			{
				stringBuilder.AppendLine($"      {item.Value,8}  {Names[item.Key.Item1]}: {Describe(item.Key)}");
			}
		}
		return stringBuilder.ToString();
	}
}
