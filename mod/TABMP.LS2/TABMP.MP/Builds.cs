using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Linq.Expressions;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// Building placement during a replayed command. The game's Build command (ZX.Commands.Build::smethod_6) checks the
/// site against this PC's preview, which can differ from the shared state when two players act in the same tick, so
/// this class watches each replayed placement: it logs why a build wasn't placed, refunds its cost when the game took
/// the resources but placed nothing, and remembers what was placed this tick so overlapping placements can be dropped.
/// </summary>
public static class Builds
{
	[ThreadStatic]
	/// <summary>Nesting depth of the Build placement method on this thread (it can call itself); &gt;0 while placing.</summary>
	private static int _inPlace;

	[ThreadStatic]
	/// <summary>Set when the game played its "can't do that" sound during the placement, i.e. the placement failed.</summary>
	private static bool _failed;

	[ThreadStatic]
	/// <summary>True between <see cref="BeginReplay"/> and <see cref="EndReplay"/>: only replayed placements are checked and refunded.</summary>
	private static bool _replay;

	/// <summary>ZXResourcesCost::smethod_2(Type): the resource cost of a building type.</summary>
	private static MethodInfo _costOf;

	/// <summary>ZXLevelState::method_75(cost): gives a cost back to the colony.</summary>
	private static MethodInfo _refund;

	/// <summary>ZXCommandTarget::method_6: the cell rectangle a build target covers.</summary>
	private static MethodInfo _targetArea;

	/// <summary>ZXEntity::method_22: an entity's parameters object (holds CanBeDestroyed).</summary>
	private static MethodInfo _params;

	/// <summary>The tick <see cref="_placedThisTick"/> belongs to; the list is cleared when the tick changes.</summary>
	private static long _placedTick = -1L;

	/// <summary>Cell areas of the buildings placed by replayed commands in the current tick.</summary>
	private static readonly List<Rectangle> _placedThisTick = new List<Rectangle>();

	/// <summary>ZXEntity.Team, looked up on first use.</summary>
	private static PropertyInfo _team;

	/// <summary>True while the game's Build placement method is running on this thread (used by the Build-command patch in Patches).</summary>
	public static bool InPlace => _inPlace > 0;

	/// <summary>Hooks the placement method, the error sound (to detect failures) and adds finalizers that log exceptions from replayed commands.</summary>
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
		try
		{
			// mc34: Structure.vmethod_7 itself can't be patched (exception filters), so its call in the placement is
			_siteCheck = G.M("ZX.Entities.ZXEntity::vmethod_7");
			ParameterExpression o = Expression.Parameter(typeof(object), "o");
			ParameterExpression x = Expression.Parameter(typeof(int), "x");
			ParameterExpression y = Expression.Parameter(typeof(int), "y");
			_siteCall = Expression.Lambda<Func<object, int, int, bool>>(Expression.Call(Expression.Convert(o, _siteCheck.DeclaringType), _siteCheck, x, y), o, x, y).Compile();
			h.Patch(original, null, null, new HarmonyMethod(typeof(Builds), "Place_Transpiler"));
			Log.Info($"Builds: the placement's site check also keeps the same-building margin from recent orders ({_siteSites} call)");
		}
		catch (Exception e)
		{
			Log.Error("Builds: patching the site check failed", e);
		}
	}

	private static MethodInfo _siteCheck;

	private static Func<object, int, int, bool> _siteCall;

	private static int _siteSites;

	private static IEnumerable<CodeInstruction> Place_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo operand = AccessTools.Method(typeof(Builds), "SiteCheck");
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.operand is MethodInfo methodInfo && methodInfo.Name == _siteCheck.Name && methodInfo.GetParameters().Length == 2 && methodInfo.DeclaringType.IsAssignableFrom(_siteCheck.DeclaringType))
			{
				instruction.opcode = OpCodes.Call;
				instruction.operand = operand;
				_siteSites++;
			}
			yield return instruction;
		}
	}

	/// <summary>The placement's site check: the game's own (virtual), then the margin from recent orders.</summary>
	public static bool SiteCheck(object e, int x, int y)
	{
		bool __result = _siteCall(e, x, y);
		Site_Postfix(e, x, y, ref __result);
		return __result;
	}

	/// <summary>Buildings placed by replayed orders in the last few ticks (the game may not list them yet).</summary>
	private static readonly List<(long tick, DXEntity e)> _recent = new List<(long, DXEntity)>();

	private static PropertyInfo _sameType;

	private static PropertyInfo _margin;

	private static int _marginDrops;

	/// <summary>
	/// mc33: Structure.vmethod_7(x, y), the site check, during a replayed placement: also keeps the same-building margin
	/// (hunter cottages etc.) from buildings placed by orders of the last few ticks. A drag places several in one tick,
	/// and the game's check only sees buildings it already lists, so they went up right next to each other.
	/// </summary>
	private static void Site_Postfix(object __instance, int __0, int __1, ref bool __result)
	{
		if (!__result || _inPlace == 0 || !_replay)
		{
			return;
		}
		try
		{
			object obj = _params.Invoke(__instance, null);
			_margin = _margin ?? obj.GetType().GetProperty("SameBuildingMargin");
			int num = (int)_margin.GetValue(obj);
			if (num <= 0)
			{
				return;
			}
			_sameType = _sameType ?? G.T("ZX.Entities.Structure").GetProperty("SameBuildingType");
			Type type = _sameType.GetValue(__instance) as Type;
			if (type == null)
			{
				return;
			}
			lock (_recent)
			{
				_recent.RemoveAll(((long tick, DXEntity e) r) => r.e == null || r.e.Disposed || SimContext.Tick - r.tick > 3);
				foreach (var (_, dXEntity) in _recent)
				{
					if (dXEntity != __instance && type.IsInstanceOfType(dXEntity))
					{
						Rectangle cellArea = dXEntity.CellArea;
						cellArea.Inflate(num, num);
						if (cellArea.Contains(__0, __1))
						{
							__result = false;
							if (_marginDrops++ < 20)
							{
								Log.Info($"Build placement: within {num} cells of {G.ReadableTypeName(dXEntity.GetType())} {dXEntity.CellArea} placed by a recent order - refused (same-building margin)");
							}
							return;
						}
					}
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Site check: " + (ex.InnerException ?? ex).Message);
		}
	}

	/// <summary>Logs an exception thrown by a replayed command and lets it propagate unchanged.</summary>
	private static Exception Method19_Finalizer(Exception __exception)
	{
		if (__exception != null && Replay.Active)
		{
			Log.Error("Exception during replayed command", __exception);
		}
		return __exception;
	}

	/// <summary>Called by <see cref="Replay"/> before it runs a player's command.</summary>
	public static void BeginReplay()
	{
		_replay = true;
	}

	/// <summary>Called by <see cref="Replay"/> after the command has run.</summary>
	public static void EndReplay()
	{
		_replay = false;
	}

	/// <summary>Counts nested placement calls; the outermost one resets the failure flag.</summary>
	private static void PlacePrefix()
	{
		_inPlace++;
		if (_inPlace == 1)
		{
			_failed = false;
		}
	}

	/// <summary>
	/// True if a build target overlaps a building placed earlier this tick or an existing structure of the builder's
	/// team. <see cref="Replay"/> drops such placements: two players can place on the same spot in the same tick, and the
	/// game (which checks only this PC's preview) would place both.
	/// </summary>
	/// <param name="boxedTarget">The command's ZXCommandTarget (boxed).</param>
	/// <param name="builder">The entity giving the order; its team decides which structures count.</param>
	/// <param name="what">A description of the overlapping structure, for the log.</param>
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

	/// <summary>
	/// The first game entity on a build site, and whether it "can be destroyed" (e.g. trees or rubble: the game clears
	/// the site and retries the placement later, so it's not a failure).
	/// </summary>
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

	/// <summary>The game's error sound (Class51::method_37) during a placement means the placement failed.</summary>
	private static void ErrorSoundPrefix()
	{
		if (_inPlace > 0)
		{
			_failed = true;
		}
	}

	/// <summary>
	/// After the outermost placement of a replayed command: logs the outcome, records a placed building's area for this
	/// tick, and refunds the cost of a build that failed or was blocked.
	/// </summary>
	/// <param name="__result">The placed entity, or null.</param>
	/// <param name="__1">The build target (boxed ZXCommandTarget).</param>
	/// <param name="__2">The building type.</param>
	/// <param name="__3">True when the game doesn't charge for this placement, so there's nothing to refund.</param>
	private static void PlacePostfix(object __result, object __1, Type __2, bool __3)
	{
		_inPlace--;
		if (_inPlace != 0)
		{
			return;
		}
		// flag: the site is occupied by something that won't be cleared, so the build won't happen and must be refunded.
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
			lock (_recent)
			{
				_recent.Add((SimContext.Tick, dXEntity));
			}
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
