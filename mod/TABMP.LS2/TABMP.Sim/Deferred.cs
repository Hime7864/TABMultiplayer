using System;
using System.Collections.Generic;
using System.Reflection;
using DXVision;

namespace TABMP.Sim;

public static class Deferred
{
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

	private static readonly Dictionary<ulong, int> _ranks = new Dictionary<ulong, int>();

	private static long _ranksTick = long.MinValue;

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

	public static void Clear()
	{
		lock (_lock)
		{
			_items.Clear();
			_seq = 0L;
		}
		_ranks.Clear();
	}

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
		return (((((((0x14650FB0739D0383uL ^ (ulong)(uint)a.Method.MetadataToken) * 1099511628211L) ^ (ulong)a.Method.Module.MetadataToken) * 1099511628211L) ^ num) * 1099511628211L) ^ (ulong)tick) * 1099511628211L;
	}
}
