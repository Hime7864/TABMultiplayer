using System;
using System.Collections.Generic;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// Work the game defers from game logic - to "the next frame", "after N ms" or a post-method queue - becomes an action
/// due at a tick. <see cref="RunDue"/> runs the due actions (oldest tick first, then in the order they were added) at
/// fixed points of the tick loop, so they run at the same game moment on every PC.
/// </summary>
public static class Deferred
{
	/// <summary>A deferred action, the tick it is due, its add order, and whether it was added from visual scope (then it runs in visual scope too).</summary>
	private struct Item
	{
		public long Tick;

		public long Seq;

		public Action Action;

		public bool Visual;

		/// <summary>The free simulation: who added it (the updating entity's id, or the work's stream key) and the
		/// how-manyth of its adds - the same on every PC whatever thread or order the adds came in.</summary>
		public ulong FreeKey;

		public long FreeSeq;
	}

	private static readonly object _lock = new object();

	private static readonly List<Item> _items = new List<Item>();

	private static long _seq;

	/// <summary>Per tick: how many actions with the same key ran so far (the n-th one gets its own stream).</summary>
	private static readonly Dictionary<ulong, int> _ranks = new Dictionary<ulong, int>();

	private static long _ranksTick = long.MinValue;

	/// <summary>Per closure type: its fields that hold an entity or component (the action's owner, for its key).</summary>
	private static readonly Dictionary<Type, FieldInfo[]> _ownerFields = new Dictionary<Type, FieldInfo[]>();

	public static int Count
	{
		get
		{
			lock (_lock)
			{
				return _items.Count;
			}
		}
	}

	/// <summary>Defers an action to <paramref name="tick"/>. From a tile worker, the add is captured and done in tile order.</summary>
	public static void Add(Action a, long tick)
	{
		if (TilePhase.InTile)
		{
			bool vis = SimContext.InVisual;
			TilePhase.Capture(delegate
			{
				AddNow(a, tick, vis);
			});
		}
		else
		{
			AddNow(a, tick, SimContext.InVisual);
		}
	}

	private static void AddNow(Action a, long tick, bool visual)
	{
		ulong freeKey = 0uL;
		long freeSeq = 0L;
		if (SimContext.Free && !visual && SimContext.InSim)
		{
			freeKey = SimContext.FreeCreatorKey();
			freeSeq = SimContext.FreeNextDeferredSeq();
		}
		lock (_lock)
		{
			_items.Add(new Item
			{
				Tick = tick,
				Seq = _seq++,
				Action = a,
				Visual = visual,
				FreeKey = freeKey,
				FreeSeq = freeSeq
			});
		}
	}

	/// <summary>Runs every action due at or before <paramref name="tick"/>, including ones added while running, in simulation scope with its own random stream.</summary>
	public static void RunDue(long tick)
	{
		while (true)
		{
			Item item = default(Item);
			int num = -1;
			lock (_lock)
			{
				for (int i = 0; i < _items.Count; i++)
				{
					Item item2 = _items[i];
					if (item2.Tick <= tick && (num < 0 || item2.Tick < item.Tick || (item2.Tick == item.Tick && item2.Seq < item.Seq)))
					{
						item = item2;
						num = i;
					}
				}
				if (num < 0)
				{
					break;
				}
				_items.RemoveAt(num);
			}
			if (item.Visual)
			{
				using (SimContext.Enter())
				{
					SimContext.EnterVisual();
					try
					{
						item.Action();
					}
					catch (Exception e)
					{
						Log.Error("Deferred visual action failed", e);
					}
					finally
					{
						SimContext.ExitVisual();
					}
				}
				continue;
			}
			using (SimContext.Enter())
			{
				ulong num2 = KeyOf(item.Action, item.Tick);
				_ranks.TryGetValue(num2, out var value);
				_ranks[num2] = value + 1;
				// The key: 0xDEF (deferred) in the top bits, the action's method, owner and tick hashed below.
				SimContext.Reseed(0xDEF0000000000uL | (num2 & 0xFFFFFFFFFFuL), (ulong)value);
				try
				{
					item.Action();
				}
				catch (Exception e2)
				{
					Log.Error("Deferred action failed", e2);
				}
			}
		}
	}

	/// <summary>
	/// 0.26.0, the free simulation: runs every action due at or before <paramref name="tick"/>, in simulation scope, in
	/// the order of who added it and its add count (the entity updates that add them run in parallel, so the order they
	/// came in differs per PC); each runs on its adder's deferred stream, so what it makes gets the same ids on every PC.
	/// Actions added while running that are due wait for the next call. Returns how many ran.
	/// </summary>
	public static int RunDueFree(long tick)
	{
		List<Item> due = null;
		lock (_lock)
		{
			int keep = 0;
			for (int i = 0; i < _items.Count; i++)
			{
				Item item = _items[i];
				if (item.Tick <= tick)
				{
					(due ?? (due = new List<Item>())).Add(item);
				}
				else
				{
					_items[keep++] = item;
				}
			}
			if (due == null)
			{
				return 0;
			}
			_items.RemoveRange(keep, _items.Count - keep);
		}
		if (due.Count > 1)
		{
			due.Sort(delegate(Item x, Item y)
			{
				int c = x.Tick.CompareTo(y.Tick);
				if (c == 0)
				{
					c = x.FreeKey.CompareTo(y.FreeKey);
				}
				if (c == 0)
				{
					c = x.FreeSeq.CompareTo(y.FreeSeq);
				}
				return (c != 0) ? c : x.Seq.CompareTo(y.Seq);
			});
		}
		using (SimContext.Enter())
		{
			foreach (Item item in due)
			{
				if (item.Visual)
				{
					SimContext.EnterVisual();
				}
				SimContext.FreeEnterContext(0xDEF0000000000000uL ^ (item.FreeKey * 11400714819323198485uL));
				if (Patches._freeIdTrace)
				{
					SimContext.FreeNote = $"deferred by {item.FreeKey:X} #{item.FreeSeq} due {item.Tick}: {item.Action.Method.DeclaringType?.Name}.{item.Action.Method.Name}";
				}
				try
				{
					item.Action();
				}
				catch (Exception e)
				{
					Log.Error("Deferred action failed", e);
				}
				finally
				{
					SimContext.FreeLeave();
					if (item.Visual)
					{
						SimContext.ExitVisual();
					}
				}
			}
		}
		return due.Count;
	}

	public static void Clear()
	{
		lock (_lock)
		{
			_items.Clear();
			_seq = 0L;
		}
		_ranks.Clear();
	}

	/// <summary>A key for an action from its method (G.NeutralMethodKey, the same on GOG and Steam; before 0.14.1 its token and module), its owner (the entity it belongs to, if any) and the tick - not from when it was added.</summary>
	private static ulong KeyOf(Action a, long tick)
	{
		if (tick != _ranksTick)
		{
			_ranks.Clear();
			_ranksTick = tick;
		}
		ulong num = 0uL;
		object target = a.Target;
		try
		{
			if (target is DXEntity dXEntity)
			{
				num = dXEntity.ID;
			}
			else if (target is DXComponent dXComponent)
			{
				num = dXComponent.Entity?.ID ?? 0;
			}
			else if (target != null)
			{
				Type type = target.GetType();
				FieldInfo[] fields;
				if (!_ownerFields.TryGetValue(type, out var value))
				{
					List<FieldInfo> list = new List<FieldInfo>();
					fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					foreach (FieldInfo fieldInfo in fields)
					{
						if (typeof(DXEntity).IsAssignableFrom(fieldInfo.FieldType) || typeof(DXComponent).IsAssignableFrom(fieldInfo.FieldType))
						{
							list.Add(fieldInfo);
						}
					}
					value = (_ownerFields[type] = list.ToArray());
				}
				fields = value;
				for (int i = 0; i < fields.Length; i++)
				{
					object value2 = fields[i].GetValue(target);
					if (value2 is DXEntity dXEntity2)
					{
						num = dXEntity2.ID;
						break;
					}
					if (value2 is DXComponent { Entity: not null } dXComponent2)
					{
						num = dXComponent2.Entity.ID;
						break;
					}
				}
			}
		}
		catch
		{
		}
		return (((((((0x14650FB0739D0383uL ^ G.NeutralMethodKey(a.Method)) * 1099511628211L) ^ 0uL) * 1099511628211L) ^ num) * 1099511628211L) ^ (ulong)tick) * 1099511628211L;
	}
}
