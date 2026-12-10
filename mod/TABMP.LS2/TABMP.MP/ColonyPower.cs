using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Algorithms;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// mc32 (step 3a): a power grid per colony. The game keeps one energy grid (Class52.uint_0: per cell, how many energy
/// transferers - command center, Tesla towers, power plants... - cover it) and one path finder over it
/// (pathFinderFast_0: "is this cell connected to a command center"). It is both the power network (Building.method_50:
/// a building is powered when its cell is covered and connected) and the building range (Structure.vmethod_7: you can
/// only place where the grid covers). With colonies on, every player above 0 gets an own grid and path finder; player 0
/// keeps the game's.
///
/// Which grid a read or write uses (<see cref="Player"/>):
/// - a transferer adding or removing its area (Class52.method_4): the transferer's owner;
/// - a building checking its power (Building.method_50): the building's owner;
/// - anything else: the acting player (a placement order: its player), player 0 in the simulation with nobody acting,
///   this PC's player outside it (the build-mode preview, the energy overlay, the minimap).
/// Every Class52 method (and the minimap's) that reads uint_0 / pathFinderFast_0 is transpiled to pick the grid after
/// the field read; "connected to a command center" (Class52.method_11) only looks at that player's command centers. The
/// energy system's "cut off from the command center" sweep (CEnergyTransferer.method_4) runs once per player over that
/// player's transferers, from that player's command center.
/// </summary>
public static class ColonyPower
{
	private static uint[][,] _grids = new uint[0][,];

	private static PathFinderFast[] _paths = new PathFinderFast[0];

	private static volatile bool _on;

	[ThreadStatic]
	private static int _gp;

	[ThreadStatic]
	private static bool _gpSet;

	[ThreadStatic]
	private static bool _loop;

	private static FieldInfo _gridField;

	private static FieldInfo _pathField;

	private static FieldInfo _inst;

	private static Type _cc;

	private static Type _transferer;

	private static MethodInfo _sweep;

	private static int _sites;

	private static int _sweeps;

	public static void InstallEarly(Harmony h)
	{
		try
		{
			Type type = G.T("Class52");
			_gridField = G.F("Class52::uint_0");
			_pathField = G.F("Class52::pathFinderFast_0");
			_inst = G.F("Class52::class52_0");
			_cc = G.T("ZX.Entities.CommandCenter");
			_transferer = G.T("ZX.Components.CEnergyTransferer");
			if (type == null || _gridField == null || _pathField == null || _inst == null || _cc == null || _transferer == null)
			{
				Log.Error("Colony power: the energy grid wasn't found - one shared power grid");
				return;
			}
			List<Type> list = new List<Type> { type };
			list.AddRange(type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));
			Type type2 = G.T("ZX.GUI.OMiniMap");
			if (type2 != null)
			{
				list.Add(type2);
			}
			int num = 0;
			int num2 = 0;
			foreach (Type item in list)
			{
				MethodInfo[] methods = item.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
				foreach (MethodInfo methodInfo in methods)
				{
					if (methodInfo.IsAbstract || methodInfo.ContainsGenericParameters)
					{
						continue;
					}
					try
					{
						if (!PatchProcessor.ReadMethodBody(methodInfo).Any((KeyValuePair<OpCode, object> i) => (i.Value is FieldInfo fieldInfo && (fieldInfo == _gridField || fieldInfo == _pathField) && i.Key == OpCodes.Ldfld) || (i.Value is MethodInfo mi && IsCCList(mi))))
						{
							continue;
						}
						h.Patch(methodInfo, null, null, new HarmonyMethod(typeof(ColonyPower), "Grid_Transpiler"));
						num++;
					}
					catch (Exception ex)
					{
						num2++;
						Log.Warn("Colony power: " + item.Name + "." + methodInfo.Name + " not patched: " + ex.Message);
					}
				}
			}
			h.Patch(G.M("Class52::method_4"), new HarmonyMethod(typeof(ColonyPower), "Area_Prefix"), null, null, new HarmonyMethod(typeof(ColonyPower), "Restore_Finalizer"));
			_sweep = G.M("ZX.Components.CEnergyTransferer::method_4");
			h.Patch(_sweep, new HarmonyMethod(typeof(ColonyPower), "Sweep_Prefix"), null, new HarmonyMethod(typeof(ColonyPower), "Sweep_Transpiler"));
			Log.Info($"Colony power: {num} energy grid methods patched ({_sites} reads){((num2 > 0) ? $", {num2} failed" : "")}; one power grid per colony when colonies are on");
		}
		catch (Exception e)
		{
			Log.Error("Colony power: patching failed - one shared power grid", e);
		}
	}

	private static bool IsCCList(MethodInfo mi)
	{
		return mi.Name == "EntitiesOfType" && mi.IsGenericMethod && mi.DeclaringType == typeof(DXGame) && mi.GetGenericArguments()[0] == _cc;
	}

	private static IEnumerable<CodeInstruction> Grid_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo pick = AccessTools.Method(typeof(ColonyPower), "Pick");
		MethodInfo pickPath = AccessTools.Method(typeof(ColonyPower), "PickPath");
		MethodInfo ccs = AccessTools.Method(typeof(ColonyPower), "PlayerCCs").MakeGenericMethod(_cc);
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.opcode == OpCodes.Ldfld && instruction.operand is FieldInfo fieldInfo && fieldInfo == _gridField)
			{
				yield return instruction;
				yield return new CodeInstruction(OpCodes.Call, pick);
				_sites++;
				continue;
			}
			if (instruction.opcode == OpCodes.Ldfld && instruction.operand is FieldInfo fieldInfo2 && fieldInfo2 == _pathField)
			{
				yield return instruction;
				yield return new CodeInstruction(OpCodes.Call, pickPath);
				_sites++;
				continue;
			}
			if (instruction.operand is MethodInfo mi && IsCCList(mi))
			{
				instruction.opcode = OpCodes.Call;
				instruction.operand = ccs;
				_sites++;
			}
			yield return instruction;
		}
	}

	/// <summary>The player whose grid is used now (see the class summary).</summary>
	public static int Player()
	{
		if (_gpSet)
		{
			return _gp;
		}
		int acting = Ownership.Acting;
		if (acting >= 0)
		{
			return acting;
		}
		if (SimContext.InSim)
		{
			return 0;
		}
		return Session.Instance?.MyColony ?? 0;
	}

	public static uint[,] Pick(uint[,] game)
	{
		if (!_on || !Colonies.On)
		{
			return game;
		}
		int num = Player();
		uint[][,] grids = _grids;
		if (num <= 0 || num >= grids.Length)
		{
			return game;
		}
		return grids[num];
	}

	public static PathFinderFast PickPath(PathFinderFast game)
	{
		if (!_on || !Colonies.On)
		{
			return game;
		}
		int num = Player();
		PathFinderFast[] paths = _paths;
		if (num <= 0 || num >= paths.Length)
		{
			return game;
		}
		return paths[num];
	}

	public static IEnumerable<T> PlayerCCs<T>(DXGame g) where T : DXEntity
	{
		IEnumerable<T> enumerable = g.EntitiesOfType<T>();
		if (!_on)
		{
			return enumerable;
		}
		int p = Player();
		return enumerable.Where((T e) => Math.Max(0, Ownership.Of(e)) == p).ToList();
	}

	private static int OwnerOr(object e)
	{
		int num = ((e is DXEntity e2) ? Ownership.Of(e2) : (-1));
		if (num < 0)
		{
			num = Player();
		}
		return num;
	}

	private struct Saved
	{
		public int Gp;

		public bool Set;
	}

	private static void Enter(int p, out Saved s)
	{
		s = new Saved
		{
			Gp = _gp,
			Set = _gpSet
		};
		_gp = p;
		_gpSet = true;
	}

	/// <summary>
	/// Class52.method_4(entity, cell, +1/-1, radius, preview): the transferer's owner's grid.
	/// mc33: in co-op the build-mode preview (OCellAreaCursor adds the area of the building on the cursor, preview =
	/// true, outside the simulation) is left out: it went into the real grid on the placing PC only, so that PC's
	/// simulation saw power and building range the other PC didn't (desyncs, a placement refused on one PC only).
	/// </summary>
	private static bool Area_Prefix(object __0, bool __4, out Saved __state)
	{
		__state = new Saved
		{
			Gp = _gp,
			Set = _gpSet
		};
		if (__4 && Session.LockstepRunning && !SimContext.InSim)
		{
			if (_previewsSkipped++ == 0)
			{
				Log.Info("Colony power: the build-mode energy preview is left out of the energy grid in co-op (it changed this PC's simulation only)");
			}
			return false;
		}
		if (_on)
		{
			Enter(OwnerOr(__0), out __state);
		}
		return true;
	}

	private static int _previewsSkipped;

	/// <summary>Building.method_50: is it powered - the building's owner's grid.</summary>
	private static void Building_Prefix(object __instance, out Saved __state)
	{
		if (!_on)
		{
			__state = new Saved
			{
				Gp = _gp,
				Set = _gpSet
			};
			return;
		}
		Enter(OwnerOr(__instance), out __state);
	}

	private static Exception Restore_Finalizer(Exception __exception, Saved __state)
	{
		_gp = __state.Gp;
		_gpSet = __state.Set;
		return __exception;
	}

	/// <summary>CEnergyTransferer.method_4 (the energy system's per-tick sweep): once per player.</summary>
	private static bool Sweep_Prefix(object __instance)
	{
		if (!_on || _loop || !Colonies.On)
		{
			return true;
		}
		_loop = true;
		try
		{
			for (int i = 0; i < _grids.Length; i++)
			{
				int saved = Ownership.Enter(i);
				Enter(i, out var s);
				try
				{
					_sweep.Invoke(__instance, null);
				}
				finally
				{
					_gp = s.Gp;
					_gpSet = s.Set;
					Ownership.Restore(saved);
				}
			}
			if (_sweeps++ == 0)
			{
				Log.Info($"Colony power: the energy system's sweep runs once per colony ({_grids.Length})");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Colony power: sweep: " + (ex.InnerException ?? ex).Message);
		}
		finally
		{
			_loop = false;
		}
		return false;
	}

	private static IEnumerable<CodeInstruction> Sweep_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo own = AccessTools.Method(typeof(ColonyPower), "OwnComponents").MakeGenericMethod(_transferer);
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.operand is MethodInfo methodInfo && methodInfo.Name == "ComponentsOfType" && methodInfo.IsGenericMethod && methodInfo.DeclaringType == typeof(DXGame))
			{
				instruction.opcode = OpCodes.Call;
				instruction.operand = own;
			}
			yield return instruction;
		}
	}

	public static IEnumerable<T> OwnComponents<T>(DXGame g) where T : DXComponent
	{
		IEnumerable<T> enumerable = g.ComponentsOfType<T>();
		if (!_on)
		{
			return enumerable;
		}
		int p = Player();
		return enumerable.Where((T c) => Math.Max(0, Ownership.Of(c.Entity)) == p).ToList();
	}

	private static bool _late;

	/// <summary>
	/// mc34: Building.method_50 is patched at the first Begin, not early: its patched copy is compiled when it is
	/// patched, and compiled before the harness's patches it kept the game's own build-mode getters
	/// (Class54.InBuildingModeExtraEnergyEnabled) inlined, so the simulation read this PC's build mode.
	/// </summary>
	private static void InstallLate()
	{
		if (_late || _gridField == null)
		{
			return;
		}
		_late = true;
		try
		{
			new Harmony("tabmp.colonypower").Patch(G.M("ZX.Entities.Building::method_50"), new HarmonyMethod(typeof(ColonyPower), "Building_Prefix"), null, null, new HarmonyMethod(typeof(ColonyPower), "Restore_Finalizer"));
			Log.Info("Colony power: the building power check patched (each building on its owner's grid)");
		}
		catch (Exception e)
		{
			Log.Error("Colony power: patching the building power check failed", e);
		}
	}

	public static void Reset()
	{
		_on = false;
		_grids = new uint[0][,];
		_paths = new PathFinderFast[0];
	}

	/// <summary>Colonies.Begin: a grid per player, filled again from every transferer for its owner.</summary>
	public static void Begin(int players)
	{
		Reset();
		if (_gridField == null || players < 2)
		{
			return;
		}
		InstallLate();
		// the rechecks below read "is the player in build mode" (local UI state): as in a tick, never
		TABMP.Patches.SimSetupScope++;
		try
		{
			object value = _inst.GetValue(null);
			uint[,] array = value != null ? (uint[,])_gridField.GetValue(value) : null;
			PathFinderFast pathFinderFast = value != null ? (PathFinderFast)_pathField.GetValue(value) : null;
			if (array == null || pathFinderFast == null)
			{
				Log.Warn("Colony power: no energy grid yet - one shared power grid");
				return;
			}
			uint[][,] array2 = new uint[players][,];
			PathFinderFast[] array3 = new PathFinderFast[players];
			array2[0] = array;
			array3[0] = pathFinderFast;
			for (int i = 1; i < players; i++)
			{
				array2[i] = new uint[array.GetLength(0), array.GetLength(1)];
				PathFinderFast pathFinderFast2 = new PathFinderFast(array2[i]);
				pathFinderFast2.Formula = pathFinderFast.Formula;
				pathFinderFast2.Diagonals = pathFinderFast.Diagonals;
				pathFinderFast2.TieBreaker = pathFinderFast.TieBreaker;
				pathFinderFast2.HeavyDiagonals = pathFinderFast.HeavyDiagonals;
				pathFinderFast2.PunishChangeDirection = pathFinderFast.PunishChangeDirection;
				pathFinderFast2.SearchLimit = pathFinderFast.SearchLimit;
				pathFinderFast2.ModeAvailableCellsAreZero = pathFinderFast.ModeAvailableCellsAreZero;
				array3[i] = pathFinderFast2;
			}
			Array.Clear(array, 0, array.Length);
			_grids = array2;
			_paths = array3;
			_on = true;
			// mc33: as the game's own full rebuild (Class52.method_3) does, no "connected to a command center" pruning
			// while the areas go back in: it depends on the order (a far Tesla tower added before the one linking it
			// lost its area). Disconnected ones are cut off by the energy system's sweep on the first tick.
			FieldInfo prune = G.F("Class52::bool_6");
			object pruneWas = prune?.GetValue(value);
			prune?.SetValue(value, false);
			// Every transferer's area again, into its owner's grid (bool_0 = "my area is in the grid").
			FieldInfo fieldInfo = G.F("ZX.Components.CEnergyTransferer::bool_0");
			MethodInfo methodInfo = G.M("ZX.Components.CEnergyTransferer::method_1");
			int num = 0;
			int[] array4 = new int[players];
			foreach (DXComponent item in DXGame.Current.ComponentsOfType(_transferer).ToList())
			{
				if (item?.Entity == null || item.Entity.Disposed)
				{
					continue;
				}
				int num2 = Math.Max(0, Ownership.Of(item.Entity));
				fieldInfo.SetValue(item, false);
				int saved = Ownership.Enter(num2);
				try
				{
					methodInfo.Invoke(item, null);
				}
				finally
				{
					Ownership.Restore(saved);
				}
				num++;
				if (num2 < players)
				{
					array4[num2]++;
				}
			}
			if (prune != null && pruneWas != null)
			{
				prune.SetValue(value, pruneWas);
			}
			MethodInfo methodInfo2 = G.M("ZX.Entities.Building::method_50");
			Type type = G.T("ZX.Entities.Building");
			int num3 = 0;
			foreach (DXEntity item2 in DXGame.Current.EntitiesOfType(type).ToList())
			{
				int saved2 = Ownership.Enter(Math.Max(0, Ownership.Of(item2)));
				try
				{
					methodInfo2.Invoke(item2, new object[1] { true });
					num3++;
				}
				finally
				{
					Ownership.Restore(saved2);
				}
			}
			Log.Info($"Colony power: {players} power grids; {num} transferers placed again ({string.Join(", ", array4.Select((int n, int p) => $"player {p}: {n}"))}), {num3} buildings rechecked; covered cells " + string.Join(", ", array2.Select((uint[,] g, int p) => $"player {p}: {Covered(g)}")));
		}
		catch (Exception e)
		{
			Log.Error("Colony power: making the per-colony grids failed", e);
		}
		finally
		{
			TABMP.Patches.SimSetupScope--;
		}
	}

	private static int Covered(uint[,] g)
	{
		int num = 0;
		foreach (uint num2 in g)
		{
			if (num2 != 0)
			{
				num++;
			}
		}
		return num;
	}
}
