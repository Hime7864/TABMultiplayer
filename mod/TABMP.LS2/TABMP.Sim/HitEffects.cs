using System;
using System.Drawing;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// ZXCommand.method_26 (a unit's attack hitting) runs the hit's game logic and also spawns effects - but only on cells
/// this player can see, so the camera changed what happened (effects take ids and random numbers). In the tick it now
/// runs with no cells visible (pure game logic); afterwards the effects are spawned again, in visual scope, for this
/// player's view.
/// </summary>
public static class HitEffects
{
	private static FieldInfo _targetRef;

	private static PropertyInfo _refEntity;

	private static MethodInfo _cmdParams;

	private static MethodInfo _entParams;

	private static MethodInfo _tplA;

	private static MethodInfo _tplB;

	private static MethodInfo _spawn;

	private static MethodInfo _hero;

	private static PropertyInfo _damage;

	private static PropertyInfo _effectRadius;

	private static PropertyInfo _heightDiv2;

	private static PropertyInfo _attackCmd;

	private static Type _titan;

	private static Type _executor;

	private static Type _soldier;

	private static Type _mwp;

	private static Type _hb;

	private static Type _ha;

	private static bool[,] _empty;

	public static long Shots;

	public static long Spawned;

	private static bool _broken;

	public static void Patch(Harmony h)
	{
		MethodInfo original = G.M("ZX.Commands.ZXCommand::method_26");
		_targetRef = G.F("ZX.Commands.ZXCommandTarget::dxentityRef_0");
		_refEntity = _targetRef.FieldType.GetProperty("Entity");
		_cmdParams = G.M("ZX.Commands.ZXCommand::method_15");
		_entParams = G.M("ZX.Entities.ZXEntity::method_22");
		_tplA = G.M("GClass119+GClass127::smethod_10");
		_tplB = G.M("GClass119+GClass127::smethod_11");
		_spawn = G.M("Class47::smethod_1");
		_hero = G.M("ZX.Entities.Hero::smethod_4");
		_damage = _cmdParams.ReturnType.GetProperty("Damage");
		_effectRadius = _cmdParams.ReturnType.GetProperty("EffectRadius");
		_heightDiv2 = _entParams.ReturnType.GetProperty("HeightDiv2");
		_attackCmd = Hud.ZXEntityType.GetProperty("CurrentAttackCommand");
		_titan = G.T("ZX.Entities.Titan");
		_executor = G.T("ZX.Entities.Executor");
		_soldier = G.T("ZX.Entities.SoldierRegular");
		_mwp = G.T("ZX.Entities.MachineWeaponPortable");
		_hb = G.T("ZX.Entities.HB");
		_ha = G.T("ZX.Entities.HA");
		h.Patch(original, new HarmonyMethod(typeof(HitEffects), "Prefix"), null, null, new HarmonyMethod(typeof(HitEffects), "Finalizer"));
		Log.Info("Hit effects: ZXCommand.method_26 runs vmethod_16 without the camera's visible cells; effects re-spawned in visual scope");
	}

	/// <summary>In a tick: swaps the visible cells for an all-hidden grid (the real one is kept in __state).</summary>
	private static void Prefix(out bool[,] __state)
	{
		__state = null;
		if (!Patches.MP || !SimContext.InSim || SimContext.InVisual)
		{
			return;
		}
		bool[,] visibleCells = DXWorldGrid.VisibleCells;
		if (visibleCells != null)
		{
			if (_empty == null || _empty.GetLength(0) != visibleCells.GetLength(0) || _empty.GetLength(1) != visibleCells.GetLength(1))
			{
				_empty = new bool[visibleCells.GetLength(0), visibleCells.GetLength(1)];
			}
			__state = visibleCells;
			DXWorldGrid.VisibleCells = _empty;
		}
	}

	/// <summary>Puts the visible cells back and spawns the hit effect locally (visual scope) if the target is visible here.</summary>
	private static Exception Finalizer(Exception __exception, bool[,] __state, object __instance, object __0, object __1)
	{
		if (__state == null)
		{
			return __exception;
		}
		if (DXWorldGrid.VisibleCells == _empty)
		{
			DXWorldGrid.VisibleCells = __state;
		}
		if (__exception != null || _broken)
		{
			return __exception;
		}
		Shots++;
		SimContext.EnterVisual();
		try
		{
			if (!(__0 is DXEntity dXEntity) || __1 == null)
			{
				return null;
			}
			if (!(_refEntity.GetValue(_targetRef.GetValue(__1)) is DXEntity dXEntity2))
			{
				return null;
			}
			object obj = _cmdParams.Invoke(__instance, null);
			if (obj == null || Convert.ToInt32(_damage.GetValue(obj)) <= 0)
			{
				return null;
			}
			Point cell = dXEntity2.Cell;
			if (!DXWorldGrid.ExistCell(cell) || !__state[cell.X, cell.Y])
			{
				return null;
			}
			Type type = dXEntity.GetType();
			SizeF sizeF;
			if (_titan.IsAssignableFrom(type))
			{
				sizeF = new SizeF(1f, 1f);
			}
			else if (_executor.IsAssignableFrom(type))
			{
				sizeF = new SizeF(2f, 2f);
			}
			else if (_soldier.IsAssignableFrom(type) || _mwp.IsAssignableFrom(type) || _hb.IsAssignableFrom(type))
			{
				sizeF = new SizeF(0.5f, 0.5f);
			}
			else
			{
				if (!_ha.IsAssignableFrom(type))
				{
					return null;
				}
				float num = 0f;
				try
				{
					object obj2 = _hero.Invoke(null, null);
					object obj3 = ((obj2 == null) ? null : _attackCmd.GetValue(obj2));
					if (obj3 != null)
					{
						num = Convert.ToSingle(_effectRadius.GetValue(_cmdParams.Invoke(obj3, null)));
					}
				}
				catch
				{
				}
				sizeF = new SizeF(0.67f + num * 2.4f, 0.6f + num * 2.4f);
			}
			DXRandom global = DXRandom.Global;
			object obj5 = ((global.Next(2) == 0) ? _tplA.Invoke(null, null) : _tplB.Invoke(null, null));
			PointF randomPoint = dXEntity2.Area.GetRandomPoint();
			float num2 = 0f;
			try
			{
				num2 = Convert.ToSingle(_heightDiv2.GetValue(_entParams.Invoke(dXEntity2, null)));
			}
			catch
			{
			}
			_spawn.Invoke(null, new object[6]
			{
				obj5,
				randomPoint,
				sizeF,
				global.NextFloat() * num2,
				true,
				180
			});
			Spawned++;
		}
		catch (Exception ex)
		{
			_broken = true;
			Log.Warn("Hit effect re-spawn disabled: " + (ex.InnerException ?? ex).Message);
		}
		finally
		{
			SimContext.ExitVisual();
		}
		return null;
	}
}
