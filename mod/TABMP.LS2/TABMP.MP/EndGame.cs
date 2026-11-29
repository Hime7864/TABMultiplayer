using System.Reflection.Emit;
using System.Collections.Generic;
using System;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

public static class EndGame
{
	public static bool Active;

	private static MethodInfo _end;

	private static bool _f11;

	private static bool _f12;

	private static bool _test;

	public static void Patch(Harmony h)
	{
		_end = G.M("Class54::method_75");
		h.Patch(_end, new HarmonyMethod(typeof(EndGame), "EndPrefix"));
		// 0.11.4: the save deletion (Class39::method_26) has a "catch when" filter, which Harmony can't patch (this failed
		// in every version). Its caller at the end of a game (Class54::method_77) is patched instead: the call goes
		// through DeleteSaveGate.
		try
		{
			_deleteSave = G.M("Class39::method_26");
			h.Patch(G.M("Class54::method_77"), transpiler: new HarmonyMethod(typeof(EndGame), "DeleteSaveTranspiler"));
			Log.Info($"End game: save deletion gated at {_deleteSaveSites} call(s) in the end-of-game step");
		}
		catch (Exception e)
		{
			Log.Error("End game: save deletion patch failed", e);
		}
	}

	private static MethodInfo _deleteSave;

	private static int _deleteSaveSites;

	private static IEnumerable<CodeInstruction> DeleteSaveTranspiler(IEnumerable<CodeInstruction> code)
	{
		MethodInfo gate = typeof(EndGame).GetMethod("DeleteSaveGate", BindingFlags.Static | BindingFlags.NonPublic);
		foreach (CodeInstruction ci in code)
		{
			if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo mi && mi == _deleteSave)
			{
				_deleteSaveSites++;
				yield return new CodeInstruction(OpCodes.Call, gate) { labels = ci.labels, blocks = ci.blocks };
				continue;
			}
			yield return ci;
		}
	}

	private static void DeleteSaveGate(object game, string name)
	{
		if (DeleteSavePrefix(name))
		{
			_deleteSave.Invoke(game, new object[1] { name });
		}
	}

	public static void Reset()
	{
		Active = false;
		_f11 = (_f12 = (_test = false));
	}

	private static void EndPrefix(bool __0)
	{
		if (Session.LockstepRunning && !Active)
		{
			Active = true;
			Session instance = Session.Instance;
			string arg = (__0 ? "WON" : "LOST");
			Log.Info($"End of the game: {arg}, before tick {instance.Lock?.NextTick} (delays run on real time from now on; the end pause stays on this machine)");
			if (instance.Coop)
			{
				instance.CoopNote($"game {arg} before tick {instance.Lock?.NextTick}");
			}
		}
	}

	private static bool DeleteSavePrefix(string __0)
	{
		Session instance = Session.Instance;
		if (instance == null || (!instance.IsClient && (!_test || !Session.LockstepRunning)))
		{
			return true;
		}
		Log.Info("End of the game: " + (instance.IsClient ? "the co-op client" : "an end test") + " keeps the saves (the game would delete '" + __0 + "' from this PC's save folder)");
		return false;
	}

	public static void Frame()
	{
		Session instance = Session.Instance;
		if (instance == null || !instance.Cfg.EndTest || Active || instance.Replaying || !Session.LockstepRunning)
		{
			return;
		}
		int num;
		int num2;
		if (Replay.IsRealKeyDown(DXKeys.ControlKey))
		{
			num = (Replay.IsRealKeyDown(DXKeys.ShiftKey) ? 1 : 0);
			if (num != 0)
			{
				num2 = (Replay.IsRealKeyDown(DXKeys.F11) ? 1 : 0);
				goto IL_004d;
			}
		}
		else
		{
			num = 0;
		}
		num2 = 0;
		goto IL_004d;
		IL_004d:
		bool flag = (byte)num2 != 0;
		bool num3 = num != 0 && Replay.IsRealKeyDown(DXKeys.F12);
		if (flag && !_f11)
		{
			Issue(instance, won: true);
		}
		if (num3 && !_f12)
		{
			Issue(instance, won: false);
		}
		_f11 = flag;
		_f12 = num3;
	}

	private static void Issue(Session s, bool won)
	{
		Log.Info("End test: Ctrl+Shift+" + (won ? "F11 - win" : "F12 - loss") + " queued as a command");
		s.ShowNotice("End test: the game will be " + (won ? "WON" : "LOST") + " a few ticks from now (on every player's PC)", 5000);
		s.QueueCommand(CmdKind.TestEnd, new byte[1] { won ? ((byte)1) : ((byte)0) });
	}

	public static void Execute(byte[] data)
	{
		bool won = data != null && data.Length != 0 && data[0] == 1;
		object hud = Hud.Current();
		if (hud == null)
		{
			Log.Warn("End test: no HUD");
			return;
		}
		Log.Info(string.Format("End test: game {0} at tick {1}", won ? "won" : "lost", SimContext.Tick));
		_test = true;
		DXGame.Current.InvokeOnStartFrame(delegate
		{
			try
			{
				_end.Invoke(hud, new object[1] { won });
			}
			catch (Exception ex)
			{
				Log.Error("End test failed", ex.InnerException ?? ex);
			}
		});
	}
}
