using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// 0.20.1 (issue #2, comment of 2026-12-06): a farm's field cells, and the farmers who walk to them.
/// <para>
/// A farm (CFarmer) keeps a small "crop" object on each grass cell of its field (dictionary_0: cell -> object). When a
/// building covers one (a hunting lodge placed on the field), CFarmer.method_0 takes it out of its list in the tick and
/// fades it out - and the object only leaves the world grid when the fade's animation ends, a second later in drawing
/// time, which differs from PC to PC. A farmer picks a random crop of its field from the world grid
/// (ColonistGetRandomFarmPosition: EntitiesAtCellArea, then RandomElement); during the fade one PC still counted the
/// covered cell and the other didn't, so the farmer walked to different cells and the games desynced. With lodges on
/// a field, every load made crops under them again and faded them out, so each resync desynced again ("resync loop").
/// </para>
/// <para>
/// Fix: a crop the farm drops is taken off the world grid in the same tick (it still fades out on screen). The farms'
/// crop lists aren't copied by the start state or a repair either (<see cref="IsCropList"/>): the crops are this PC's
/// own objects (their ids differ between PCs), made from the farm and the buildings around it.
/// </para>
/// </summary>
public static class Crops
{
	private static FieldInfo _dict;

	private static Type _farmer;

	/// <summary>Crops taken off the grid when their farm dropped them (since the start).</summary>
	public static int Cleared;

	public static void Install(Harmony h)
	{
		_farmer = G.T("ZX.Components.CFarmer");
		_dict = G.F("ZX.Components.CFarmer::dictionary_0");
		if (_farmer == null || _dict == null)
		{
			Log.Warn("Crops: CFarmer or its crop list not found - not patched");
			return;
		}
		h.Patch(G.M("ZX.Components.CFarmer::method_0"), new HarmonyMethod(typeof(Crops), "Update_Prefix"), new HarmonyMethod(typeof(Crops), "Update_Postfix"));
		Log.Info("Crops: a farm's dropped crops leave the world grid in the tick (not when their fade-out ends)");
	}

	/// <summary>True for CFarmer's crop list: never compared, copied or repaired between PCs.</summary>
	public static bool IsCropList(FieldInfo f)
	{
		if (Config.Current != null && !Config.Current.CropFix)
		{
			return false;
		}
		if (_farmer == null)
		{
			_farmer = G.T("ZX.Components.CFarmer");
			_dict = G.F("ZX.Components.CFarmer::dictionary_0");
		}
		if (_dict != null)
		{
			return f == _dict || (f.DeclaringType == _dict.DeclaringType && f.Name == _dict.Name);
		}
		return false;
	}

	/// <summary>The crops before the farm's update (only when it has any).</summary>
	private static void Update_Prefix(object __instance, out List<DXEntity> __state)
	{
		__state = null;
		if (_dict.GetValue(__instance) is IDictionary { Count: > 0 } dictionary)
		{
			__state = new List<DXEntity>(dictionary.Count);
			foreach (object value in dictionary.Values)
			{
				if (value is DXEntity item)
				{
					__state.Add(item);
				}
			}
		}
	}

	/// <summary>Crops the farm dropped in this update leave the world grid now.</summary>
	private static void Update_Postfix(object __instance, List<DXEntity> __state)
	{
		if (__state == null || !(_dict.GetValue(__instance) is IDictionary dictionary))
		{
			return;
		}
		// most updates change nothing (the farm only looks every 30 frames): same crops in the same order
		if (dictionary.Count == __state.Count)
		{
			int num = 0;
			bool flag = true;
			foreach (object value in dictionary.Values)
			{
				if (value != __state[num++])
				{
					flag = false;
					break;
				}
			}
			if (flag)
			{
				return;
			}
		}
		HashSet<DXEntity> hashSet = new HashSet<DXEntity>();
		foreach (object value2 in dictionary.Values)
		{
			if (value2 is DXEntity item)
			{
				hashSet.Add(item);
			}
		}
		foreach (DXEntity item2 in __state)
		{
			if (hashSet.Contains(item2))
			{
				continue;
			}
			try
			{
				DXWorldGrid.ClearCellFor(item2);
				if (System.Threading.Interlocked.Increment(ref Cleared) == 1)
				{
					Log.Info($"Crops: a farm dropped a crop at {item2.Cell.X},{item2.Cell.Y} (a building on its field) - off the world grid now; it fades out on screen");
				}
			}
			catch
			{
			}
		}
	}
}
