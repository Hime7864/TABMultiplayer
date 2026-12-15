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
		lock (_lock)
		{
			_items.Add(new Item
			{
				Tick = tick,
				Seq = _seq++,
				Action = a,
				Visual = visual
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
				catch (Exception e) when (e is OperationCanceledException || item.Action.Target is DXEntity { Disposed: true })
				{
					Log.Debug("Deferred action no longer applicable: " + e.Message);
				}
			}
		}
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
