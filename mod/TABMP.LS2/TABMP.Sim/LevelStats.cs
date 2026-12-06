using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;

namespace TABMP.Sim;

/// <summary>
/// The colony's statistics (ZXLevelState.method_53: resources, production, population) were recomputed by the HUD every
/// frame - the number of recomputes, and so the results that depend on timing, varied with the frame rate. In the
/// lockstep the driver recomputes them once per tick at a fixed point and the HUD's call is suppressed
/// (--frame-stats restores the per-frame way for A/B tests).
/// </summary>
public static class LevelStats
{
	private static MethodInfo _m53;

	private static FieldInfo _enabledFlag;

	/// <summary>The game's own "recompute" flag (ZXLevelState.bool_0), taken over by the driver while it runs.</summary>
	private static bool _enabled;

	public static long Recomputes;

	public static long Suppressed;

	public static long CallSites;

	/// <summary>The driver does the recomputes (lockstep running, tick stats on).</summary>
	private static bool PerTick
	{
		get
		{
			if (Session.LockstepRunning)
			{
				return Session.Instance?.Cfg.TickStats ?? true;
			}
			return false;
		}
	}

	public static void Patch(Harmony h)
	{
		_m53 = G.M("ZX.ZXLevelState::method_53");
		_enabledFlag = G.F("ZX.ZXLevelState::bool_0");
		h.Patch(G.M("Class54::OnKeyUp"), null, null, new HarmonyMethod(typeof(LevelStats), "Transpiler"));
		Log.Info("Colony stats: OnKeyUp call sites rewritten: " + CallSites);
	}

	/// <summary>The HUD's calls to method_53 go through <see cref="Gate53"/>.</summary>
	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo g53 = AccessTools.Method(typeof(LevelStats), "Gate53");
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.Calls(_m53))
			{
				instruction.opcode = OpCodes.Call;
				instruction.operand = g53;
				CallSites++;
			}
			yield return instruction;
		}
	}

	/// <summary>The HUD's recompute: skipped while the driver does them.</summary>
	public static void Gate53(object ls)
	{
		if (PerTick)
		{
			Suppressed++;
		}
		else
		{
			_m53.Invoke(ls, null);
		}
	}

	/// <summary>A session starts: the driver takes over the game's recompute flag.</summary>
	public static void Begin()
	{
		if (!(_enabledFlag == null))
		{
			Session instance = Session.Instance;
			if (instance == null || instance.Cfg.TickStats)
			{
				_enabled = (bool)_enabledFlag.GetValue(null);
				_enabledFlag.SetValue(null, false);
				Log.Info("Colony stats: recomputed once per tick by the driver (game flag was " + _enabled + ")");
			}
		}
	}

	/// <summary>Called by the driver before each tick: recomputes the colony stats (and re-applies the quick start's values).</summary>
	public static void Tick()
	{
		if (_enabledFlag == null)
		{
			return;
		}
		Session instance = Session.Instance;
		if (instance != null && !instance.Cfg.TickStats)
		{
			return;
		}
		if ((bool)_enabledFlag.GetValue(null))
		{
			_enabled = true;
			_enabledFlag.SetValue(null, false);
		}
		if (!_enabled)
		{
			return;
		}
		// mc15: once per player, each with its own colony state and only its own entities counted
		int players = (Colonies.On ? Colonies.Players : 1);
		for (int p = 0; p < players; p++)
		{
			int saved = Ownership.Enter(Colonies.On ? p : (-1));
			try
			{
				object obj = (Colonies.On ? Colonies.StateOf(p) : Hud.LevelState());
				if (obj == null)
				{
					continue;
				}
				List<DXVision.DXEntity> hidden = (Colonies.On ? Colonies.HideOthers(p) : null);
				try
				{
					_m53.Invoke(obj, null);
				}
				finally
				{
					if (hidden != null)
					{
						Colonies.ShowOthers(hidden);
					}
				}
				Recomputes++;
				Cheat.AfterRecompute(obj);
			}
			catch (Exception ex)
			{
				Log.Warn("Level stats recompute: " + (ex.InnerException ?? ex).Message);
			}
			finally
			{
				Ownership.Restore(saved);
			}
		}
	}

	/// <summary>A session ends: the game's flag is given back.</summary>
	public static void End()
	{
		if (_enabledFlag != null && _enabled)
		{
			_enabledFlag.SetValue(null, true);
		}
		_enabled = false;
	}
}
