using System;
using System.Diagnostics;
using System.Reflection;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// In a co-op game only a player pauses the game: the pause key (Space) and the HUD's play / pause button. The game
/// also pauses (and unpauses) by itself when its windows open and close - the game menu, the options, research, the
/// mayor window, messages, the window losing focus - and since a pause is shared, one player reading a window stopped
/// everyone. While a co-op lockstep runs, those pauses and unpauses are skipped (the game goes on behind the window),
/// so the game is paused exactly while a player has paused it. Pauses applied for the session itself (a remote
/// player's pause, waiting for a player, a resync, <see cref="Session.SetLocalPaused"/>) and anything after the end of
/// the game are left alone.
/// </summary>
public static class PauseGate
{
	/// <summary>A player's own pause is being made (the HUD's pause button, or the mod's own deliberate changes).</summary>
	private static int _manual;

	/// <summary>The HUD's key handler is running: a pause it sets itself (the pause key) is a player's; one set by a
	/// window a key opens (the mayors key...) isn't.</summary>
	private static int _inKeys;

	private static MethodBase _keyHandler;

	private static FieldInfo _fPlayButton;

	public static void Patch(Harmony h)
	{
		_fPlayButton = G.F("Class54::zxbuttonMetal_0") ?? throw new MissingFieldException("Class54.zxbuttonMetal_0 (the HUD's pause button) not found");
		_keyHandler = G.M("Class54::OnKeyDown");
		h.Patch(AccessTools.PropertySetter(typeof(DXGame), "Paused"), new HarmonyMethod(typeof(PauseGate), "Paused_Prefix"));
		h.Patch(_keyHandler, new HarmonyMethod(typeof(PauseGate), "Keys_Prefix"), null, null, new HarmonyMethod(typeof(PauseGate), "Keys_Finalizer"));
		h.Patch(AccessTools.Method(typeof(DXButton), "Activate"), new HarmonyMethod(typeof(PauseGate), "Button_Prefix"), null, null, new HarmonyMethod(typeof(PauseGate), "Manual_Finalizer"));
		Log.Info("Pause gate: in co-op only a player's own pause (Space, the pause button) pauses the game");
	}

	/// <summary>Runs <paramref name="a"/> as a player's own pause change (the mod's own deliberate pause changes).</summary>
	public static void AsPlayer(Action a)
	{
		_manual++;
		try
		{
			a();
		}
		finally
		{
			_manual--;
		}
	}

	private static void Keys_Prefix()
	{
		_inKeys++;
	}

	private static void Keys_Finalizer()
	{
		_inKeys--;
	}

	/// <summary>The pause is set by the HUD's key handler itself (its pause key), not by something it called.</summary>
	private static bool FromPauseKey()
	{
		StackTrace trace = new StackTrace(1, false);
		for (int i = 0; i < Math.Min(trace.FrameCount, 6); i++)
		{
			MethodBase m = Harmony.GetOriginalMethodFromStackframe(trace.GetFrame(i));
			if (m == null)
			{
				// can't tell: a player's pause key must never be lost
				return true;
			}
			// this gate's own prefix (the first frame: it was taken for the setter's caller, so the pause key was
			// always refused) and the patched setter itself
			if (m.DeclaringType == typeof(PauseGate) || m.DeclaringType == typeof(DXGame))
			{
				continue;
			}
			return m.DeclaringType == _keyHandler.DeclaringType && m.Name == _keyHandler.Name;
		}
		return false;
	}

	/// <summary>DXButton.Activate: only the HUD's pause button counts as a player's pause.</summary>
	private static void Button_Prefix(DXButton __instance, out bool __state)
	{
		__state = false;
		object hud = Hud.Current();
		if (hud != null && _fPlayButton.GetValue(hud) == __instance)
		{
			_manual++;
			__state = true;
		}
	}

	private static void Manual_Finalizer(bool __state)
	{
		if (__state)
		{
			_manual--;
		}
	}

	private static bool Paused_Prefix(DXGame __instance, bool value)
	{
		Session s = Session.Instance;
		if (!Session.LockstepRunning || EndGame.Active || !s.Coop || s.Replaying || s.ApplyingRemotePause)
		{
			return true;
		}
		if (__instance.Paused == value)
		{
			return false;
		}
		if (_manual > 0 || (_inKeys > 0 && FromPauseKey()))
		{
			// The host applies its own key immediately. Other players wait for its ordered echo, including
			// the requester: two crossing requests cannot leave one PC playing and the other paused.
			if (s.HostMode)
			{
				return true;
			}
			s.RequestPause(value);
			return false;
		}
		Log.Info("Pause " + (value ? "on" : "off") + " by one of the game's own windows: skipped (in co-op only a player pauses)");
		return false;
	}
}
