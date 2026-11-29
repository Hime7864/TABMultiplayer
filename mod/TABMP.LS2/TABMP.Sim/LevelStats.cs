using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;

namespace TABMP.Sim;

public static class LevelStats
{
	private static MethodInfo _m53;

	private static FieldInfo _enabledFlag;

	private static bool _enabled;

	public static long Recomputes;

	public static long Suppressed;

	public static long CallSites;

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
		object obj = Hud.LevelState();
		if (obj == null)
		{
			return;
		}
		try
		{
			_m53.Invoke(obj, null);
			Recomputes++;
			Cheat.AfterRecompute(obj);
		}
		catch (Exception ex)
		{
			Log.Warn("Level stats recompute: " + (ex.InnerException ?? ex).Message);
		}
	}

	public static void End()
	{
		if (_enabledFlag != null && _enabled)
		{
			_enabledFlag.SetValue(null, true);
		}
		_enabled = false;
	}
}
