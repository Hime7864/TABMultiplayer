using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

public static class Builds
{
	[ThreadStatic]
	private static int _inPlace;

	[ThreadStatic]
	private static bool _failed;

	[ThreadStatic]
	private static bool _replay;

	private static MethodInfo _costOf;

	private static MethodInfo _refund;

	private static MethodInfo _targetArea;

	private static MethodInfo _params;

	private static long _placedTick = -1L;

	private static readonly List<Rectangle> _placedThisTick = new List<Rectangle>();

	private static PropertyInfo _team;

	public static bool InPlace => _inPlace > 0;

	public static void Patch(Harmony h)
	{
		MethodInfo original = G.M("ZX.Commands.Build::smethod_6");
		h.Patch(original, new HarmonyMethod(typeof(Builds), "PlacePrefix"), new HarmonyMethod(typeof(Builds), "PlacePostfix"));
		h.Patch(G.M("Class51::method_37"), new HarmonyMethod(typeof(Builds), "ErrorSoundPrefix"));
		_costOf = G.M("ZX.ZXResourcesCost::smethod_2", typeof(Type));
		_refund = G.M("ZX.ZXLevelState::method_75");
		h.Patch(G.M("ZX.Commands.ZXCommand::method_19"), null, null, null, new HarmonyMethod(typeof(Builds), "Method19_Finalizer"));
		h.Patch(original, null, null, null, new HarmonyMethod(typeof(Builds), "Method19_Finalizer"));
		_targetArea = G.M("ZX.Commands.ZXCommandTarget::method_6");
		_params = G.M("ZX.Entities.ZXEntity::method_22");
	}

	private static Exception Method19_Finalizer(Exception __exception)
	{
		if (__exception != null && Replay.Active)
		{
			Log.Error("Exception during replayed command", __exception);
		}
		return __exception;
	}

	public static void BeginReplay()
	{
		_replay = true;
	}

	public static void EndReplay()
	{
		_replay = false;
	}

	private static void PlacePrefix()
	{
		_inPlace++;
		if (_inPlace == 1)
		{
			_failed = false;
		}
	}

	public static bool SiteHasPlayerStructure(object boxedTarget, DXEntity builder, out string what)
	{
		what = null;
		Rectangle rectangle = (Rectangle)_targetArea.Invoke(boxedTarget, null);
		if (_placedTick != SimContext.Tick)
		{
			_placedTick = SimContext.Tick;
			_placedThisTick.Clear();
		}
		foreach (Rectangle item in _placedThisTick)
		{
			if (item.IntersectsWith(rectangle))
			{
				what = $"a building placed earlier this tick {item} (target {rectangle})";
				return true;
			}
		}
		if (_team == null)
		{
			_team = Hud.ZXEntityType.GetProperty("Team");
		}
		object obj = ((builder != null) ? _team.GetValue(builder) : null);
		foreach (DXEntity item2 in DXWorldGrid.EntitiesAtCellArea(rectangle, 2048u))
		{
			if (Hud.ZXEntityType.IsInstanceOfType(item2) && !item2.Disposed && obj != null && object.Equals(_team.GetValue(item2), obj))
			{
				what = $"{G.ReadableTypeName(item2.GetType())}#{item2.ID:X} {item2.CellArea} (target {rectangle})";
				return true;
			}
		}
		return false;
	}

	private static (DXEntity blocker, bool retries) SiteBlocker(object boxedTarget)
	{
		foreach (DXEntity item2 in DXWorldGrid.EntitiesAtCellArea((Rectangle)_targetArea.Invoke(boxedTarget, null), 2048u))
		{
			if (Hud.ZXEntityType.IsInstanceOfType(item2))
			{
				object obj = _params.Invoke(item2, null);
				bool item = (bool)obj.GetType().GetProperty("CanBeDestroyed").GetValue(obj);
				return (blocker: item2, retries: item);
			}
		}
		return (blocker: null, retries: false);
	}

	private static void ErrorSoundPrefix()
	{
		if (_inPlace > 0)
		{
			_failed = true;
		}
	}

	private static void PlacePostfix(object __result, object __1, Type __2, bool __3)
	{
		_inPlace--;
		if (_inPlace != 0)
		{
			return;
		}
		bool flag = false;
		if (_replay && __result == null && !_failed)
		{
			try
			{
				(DXEntity blocker, bool retries) tuple = SiteBlocker(__1);
				DXEntity item = tuple.blocker;
				bool item2 = tuple.retries;
				flag = item != null && !item2;
				Log.Info("Build placement " + __2?.Name + ": " + ((item == null) ? "not placed" : (item2 ? "site being cleared, retried later" : $"site occupied by {G.ReadableTypeName(item.GetType())}#{item.ID:X} {item.CellArea} (target {_targetArea.Invoke(__1, null)})")));
			}
			catch (Exception ex)
			{
				Log.Warn("Placement check: " + (ex.InnerException ?? ex).Message);
			}
		}
		else if (_replay)
		{
			Log.Info("Build placement " + __2?.Name + ": " + ((__result != null) ? "placed" : "invalid site"));
		}
		if (_replay && __result is DXEntity dXEntity)
		{
			if (_placedTick != SimContext.Tick)
			{
				_placedTick = SimContext.Tick;
				_placedThisTick.Clear();
			}
			_placedThisTick.Add(dXEntity.CellArea);
		}
		if (_replay && (_failed || flag) && __result == null && !__3)
		{
			try
			{
				object obj = _costOf.Invoke(null, new object[1] { __2 });
				_refund.Invoke(Hud.LevelState(), new object[1] { obj });
				Log.Info("Build of " + __2.Name + " not placed; refunded");
			}
			catch (Exception ex2)
			{
				Log.Error("Build refund failed", ex2.InnerException ?? ex2);
			}
		}
		_failed = false;
	}
}
