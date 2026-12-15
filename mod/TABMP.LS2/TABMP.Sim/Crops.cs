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

	/// <summary>
	/// 0.20.1 (second test): after a load each PC has made its farms' crops from its own terrain resource map, which
	/// differs from the host's in about a thousand cells (the terrain objects that write it load in no fixed order); the
	/// start state then copies the host's map in (GridSync), but the crops stay as made. So the farmers' fields differed
	/// from the first tick. Called right after the map is copied: every farm's crops are made again from the shared map
	/// and the buildings now in the world grid - the same cells on every PC.
	/// </summary>
	public static void Rebuild(string why, bool required = false)
	{
		if (Config.Current != null && !Config.Current.CropFix)
		{
			return;
		}
		try
		{
			if (_farmer == null || _dict == null)
			{
				_farmer = G.T("ZX.Components.CFarmer");
				_dict = G.F("ZX.Components.CFarmer::dictionary_0");
			}
			Array array = G.T("Class53").GetProperty("TerrainResourceCells").GetValue(G.M("Class53::smethod_1").Invoke(null, null)) as Array;
			if (array == null || DXGame.Current == null)
			{
				if (required) throw new InvalidOperationException("No world or terrain map for the farm fields");
				return;
			}
			DXEntityTemplate crop = null;
			int num = 0;
			int num2 = 0;
			int num3 = 0;
			List<long> fieldCells = new List<long>();
			IEnumerable enumerable = (IEnumerable)typeof(DXGame).GetMethod("ComponentsOfType", Type.EmptyTypes).MakeGenericMethod(_farmer).Invoke(DXGame.Current, null);
			List<object> list = new List<object>();
			foreach (object item in enumerable)
			{
				list.Add(item);
			}
			foreach (object item2 in list)
			{
				DXEntity dXEntity = (item2 as DXComponent)?.Entity;
				if (dXEntity == null || !dXEntity.InScene || !(_dict.GetValue(item2) is IDictionary dictionary))
				{
					continue;
				}
				num++;
				object obj = item2.GetType().GetProperty("Params")?.GetValue(item2);
				object radius = obj?.GetType().GetProperty("ResourceCollectionRadius")?.GetValue(obj);
				if (required && radius == null) throw new InvalidOperationException($"Missing field radius for farm #{dXEntity.ID:X}");
				int num4 = Convert.ToInt32(radius);
				System.Drawing.Rectangle cellArea = dXEntity.CellArea;
				HashSet<System.Drawing.Point> hashSet = new HashSet<System.Drawing.Point>();
				for (int i = cellArea.X - num4; i < cellArea.Right + num4; i++)
				{
					for (int j = cellArea.Y - num4; j < cellArea.Bottom + num4; j++)
					{
						if (DXWorldGrid.ExistCell(i, j) && !cellArea.Contains(i, j) && Convert.ToInt32(array.GetValue(i, j)) == 30 && DXWorldGrid.EntitiesAtCell(i, j, 2048u).Count == 0)
						{
							hashSet.Add(new System.Drawing.Point(i, j));
						}
					}
				}
				// crops on cells that aren't field any more go (off the grid now; gone from the screen next frame)
				List<object> list2 = new List<object>();
				foreach (object key in dictionary.Keys)
				{
					if (!(key is System.Drawing.Point item3) || !hashSet.Contains(item3))
					{
						list2.Add(key);
					}
				}
				foreach (object item4 in list2)
				{
					if (dictionary[item4] is DXEntity dXEntity2)
					{
						DXWorldGrid.ClearCellFor(dXEntity2);
						dXEntity2.Dispose();
					}
					dictionary.Remove(item4);
					num2++;
				}
				// field cells without a crop get one
				foreach (System.Drawing.Point item5 in hashSet)
				{
					fieldCells.Add(((long)dXEntity.ID & 0xFFFFFFFFL) * 1000003L ^ ((long)item5.X << 16) ^ item5.Y);
					if (!dictionary.Contains(item5))
					{
						// A map with no missing crops doesn't need the template.
						crop ??= G.M("ZX.Components.CFarmer::smethod_1").Invoke(null, null) as DXEntityTemplate
							?? throw new InvalidOperationException("Missing crop template");
						DXEntity dXEntity3 = crop.CreateInstance();
						dXEntity3.Cell = item5;
						dXEntity3.AddToScene();
						dictionary.Add(item5, dXEntity3);
						num3++;
					}
				}
			}
			// the fields' fingerprint (farm and cell, in order): the same on every PC when the fields are
			fieldCells.Sort();
			ulong num7 = 14695981039346656037uL;
			foreach (long item6 in fieldCells)
			{
				num7 = (num7 ^ (ulong)item6) * 1099511628211uL;
			}
			Log.Info($"Crops: farm fields made from the shared terrain map ({why}): {num} farms, {num2} crops removed, {num3} added; fields {fieldCells.Count} cells, hash {num7:X16} (the same on every PC)");
		}
		catch (Exception ex) when (!required)
		{
			Log.Warn("Crops: rebuilding the farm fields failed: " + (ex.InnerException ?? ex).Message);
		}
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
