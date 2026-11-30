using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// Puts the engine's entity collections in one canonical order at the start of a session. The game iterates them in
/// places (the entity list, the per-type sets, each grid cell's list), and their order depends on how the level came to
/// be (loaded, played, repaired). Rebuilding them in a fixed order - shared units by id first, then local entities by
/// type and position - makes every PC iterate them the same way. (A HashSet keeps insertion order as long as nothing is
/// removed, so clearing and refilling it in order works.)
/// </summary>
public static class Canonical
{
	/// <summary>Shared units first, by id; then local entities by type and position.</summary>
	private sealed class Cmp : IComparer<DXEntity>
	{
		public static readonly Cmp I = new Cmp();

		public int Compare(DXEntity a, DXEntity b)
		{
			if (a == b)
			{
				return 0;
			}
			if (a == null)
			{
				return 1;
			}
			if (b == null)
			{
				return -1;
			}
			bool flag = Shared(a);
			bool flag2 = Shared(b);
			if (flag != flag2)
			{
				if (!flag)
				{
					return 1;
				}
				return -1;
			}
			if (flag)
			{
				return a.ID.CompareTo(b.ID);
			}
			return string.CompareOrdinal(LocalKey(a), LocalKey(b));
		}
	}

	private static string LocalKey(DXEntity e)
	{
		return G.NeutralTypeName(e.GetType()) + "|" + BitConverter.ToInt32(BitConverter.GetBytes(e.Position.X), 0) + "|" + BitConverter.ToInt32(BitConverter.GetBytes(e.Position.Y), 0);
	}

	private static bool Shared(DXEntity e)
	{
		if (!SimContext.IsPrivate(e.ID))
		{
			return Hud.ZXEntityType.IsInstanceOfType(e);
		}
		return false;
	}

	/// <summary>Reorders the entity list (and each entity's _Index), the per-type entity and component sets, and every grid cell's entity list.</summary>
	public static void Apply(DXGame g)
	{
		try
		{
			int num = 0;
			List<DXEntity> list = Engine.Entities(g);
			FieldInfo fieldInfo = AccessTools_Field(typeof(DXEntity), "_Index");
			List<DXEntity> collection = (from e in list
				where e != null && Shared(e)
				orderby e.ID
				select e).ToList();
			List<DXEntity> collection2 = list.Where((DXEntity e) => e == null || !Shared(e)).ToList();
			list.Clear();
			list.AddRange(collection);
			list.AddRange(collection2);
			for (int i = 0; i < list.Count; i++)
			{
				if (list[i] != null)
				{
					fieldInfo.SetValue(list[i], i);
				}
			}
			if (AccessTools_Field(typeof(DXGame), "_EntitiesPerType").GetValue(g) is Dictionary<Type, HashSet<DXEntity>> dictionary)
			{
				foreach (HashSet<DXEntity> value in dictionary.Values)
				{
					List<DXEntity> list2 = value.ToList();
					list2.Sort(Cmp.I);
					value.Clear();
					foreach (DXEntity item in list2)
					{
						value.Add(item);
					}
					num++;
				}
			}
			if (AccessTools_Field(typeof(DXGame), "_DicBaseTypesPerEntity").GetValue(null) is Dictionary<Type, List<HashSet<DXEntity>>> dictionary2)
			{
				foreach (List<HashSet<DXEntity>> value2 in dictionary2.Values)
				{
					foreach (HashSet<DXEntity> item2 in value2)
					{
						if (item2 == null || item2.Count == 0)
						{
							continue;
						}
						List<DXEntity> list3 = item2.ToList();
						list3.Sort(Cmp.I);
						item2.Clear();
						foreach (DXEntity item3 in list3)
						{
							item2.Add(item3);
						}
					}
				}
			}
			if (AccessTools_Field(typeof(DXGame), "_ComponentsPerType").GetValue(g) is Dictionary<Type, HashSet<DXComponent>> dictionary3)
			{
				foreach (HashSet<DXComponent> value3 in dictionary3.Values)
				{
					List<DXComponent> list4 = value3.ToList();
					list4.Sort(delegate(DXComponent a, DXComponent b)
					{
						int num3 = Cmp.I.Compare(a?.Entity, b?.Entity);
						return (num3 == 0) ? string.CompareOrdinal(G.NeutralTypeName(a?.GetType()), G.NeutralTypeName(b?.GetType())) : num3;
					});
					value3.Clear();
					foreach (DXComponent item4 in list4)
					{
						value3.Add(item4);
					}
					num++;
				}
			}
			int num2 = 0;
			if (AccessTools_Field(typeof(DXWorldGrid), "_EntitiesAtCell").GetValue(null) is List<DXEntity>[,] array)
			{
				List<DXEntity>[,] array2 = array;
				foreach (List<DXEntity> list5 in array2)
				{
					if (list5 != null && list5.Count > 1)
					{
						list5.Sort(Cmp.I);
						num2++;
					}
				}
			}
			Log.Info($"Canonical order: {list.Count} entities, {num} type sets, {num2} grid cells with several entities");
		}
		catch (Exception e2)
		{
			Log.Error("Canonical ordering failed", e2);
		}
	}

	private static FieldInfo AccessTools_Field(Type t, string name)
	{
		return AccessTools.Field(t, name);
	}
}
