using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;

namespace TABMP.Sim;

/// <summary>
/// Building.UnderEnhancerBuilding (which enhancer buildings - e.g. a market or bank - cover this building) fills a list
/// the building keeps. The HUD calls it at any time for tooltips; outside the simulation the prefix returns a fresh
/// list computed the same way, so drawing never changes the building's state.
/// </summary>
public static class Enhancers
{
	private static MethodInfo _enhancers;

	private static PropertyInfo _enhArea;

	private static PropertyInfo _cellArea;

	/// <summary>How often a fresh list was made outside the simulation (for the log).</summary>
	public static long FreshLists;

	public static void Patch(Harmony h)
	{
		_enhancers = G.M("ZX.ZXLevelState::method_51");
		Type type = G.T("ZX.Entities.Building");
		_enhArea = type.GetProperty("EnhancerCellArea");
		_cellArea = typeof(DXEntity).GetProperty("CellArea");
		h.Patch(AccessTools.PropertyGetter(type, "UnderEnhancerBuilding"), new HarmonyMethod(typeof(Enhancers), "Prefix"));
	}

	/// <summary>Outside a tick: the enhancers whose area contains this building, one per type, as a new list.</summary>
	private static bool Prefix(object __instance, ref object __result)
	{
		if (!Session.LockstepRunning || (SimContext.InSim && SimContext.Active))
		{
			return true;
		}
		try
		{
			object obj = Hud.LevelState();
			List<object> list = new List<object>();
			if (obj != null && _enhancers.Invoke(obj, null) is IList list2)
			{
				Rectangle rect = (Rectangle)_cellArea.GetValue(__instance);
				foreach (object item in list2)
				{
					if (item == null || !((Rectangle)_enhArea.GetValue(item)).Contains(rect))
					{
						continue;
					}
					bool flag = false;
					foreach (object item2 in list)
					{
						if (item2.GetType() == item.GetType())
						{
							flag = true;
							break;
						}
					}
					if (!flag)
					{
						list.Add(item);
					}
				}
			}
			IList list3 = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(G.T("ZX.Entities.Building")));
			foreach (object item3 in list)
			{
				list3.Add(item3);
			}
			__result = list3;
			FreshLists++;
			return false;
		}
		catch
		{
			return true;
		}
	}
}
