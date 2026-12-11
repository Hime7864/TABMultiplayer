using System;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// The player's input in the <see cref="Blackbox"/>: mouse buttons on the HUD (with the entity under the mouse), keys,
/// selections, GUI buttons (the HUD's command buttons, the windows' buttons) and the game's modal windows opening and
/// closing. One line each, kept in memory; they reach a file only in a freeze report or, when the process dies, the
/// black box's own file. The HUD commands captured and the commands replayed are added where that happens (Patches,
/// <see cref="Replay"/>).
/// </summary>
public static class Breadcrumbs
{
	public static void Patch(Harmony h)
	{
		h.Patch(G.M("Class54::OnMouseDown"), new HarmonyMethod(typeof(Breadcrumbs), nameof(Mouse_Prefix)) { priority = Priority.First });
		h.Patch(G.M("Class54::OnKeyDown"), new HarmonyMethod(typeof(Breadcrumbs), nameof(Key_Prefix)) { priority = Priority.First });
		// last: after the selection filter (Ownership), so a refused selection isn't noted as one
		h.Patch(G.M("ZX.Components.CSelectable::set_Selected"), new HarmonyMethod(typeof(Breadcrumbs), nameof(Selected_Prefix)) { priority = Priority.Last });
		h.Patch(AccessTools.Method(typeof(DXButton), "Activate"), new HarmonyMethod(typeof(Breadcrumbs), nameof(Button_Prefix)) { priority = Priority.First });
		h.Patch(AccessTools.Method(typeof(DXModalScreen), "AddModal"), new HarmonyMethod(typeof(Breadcrumbs), nameof(Modal_Prefix)));
		h.Patch(AccessTools.Method(typeof(DXModalScreen), "RemoveModal"), new HarmonyMethod(typeof(Breadcrumbs), nameof(Unmodal_Prefix)));
		Log.Info("Breadcrumbs: clicks, keys, selections, buttons and windows go into the black box (" + Blackbox.FilePath + ")");
	}

	/// <summary>An entity for a breadcrumb: its type, id and (with colonies) its owner.</summary>
	public static string Describe(object o)
	{
		if (!(o is DXEntity e))
		{
			return (o == null) ? "nothing" : o.GetType().Name;
		}
		return $"{e.GetType().Name} #{e.ID:X}" + (Ownership.On ? (" of player " + Ownership.Of(e)) : "") + (e.Disposed ? " (disposed)" : "");
	}

	private static void Mouse_Prefix(object __instance, DXMouseState.TButton __0)
	{
		try
		{
			Blackbox.Crumb($"mouse {__0} down over {Describe(Hud.F_MouseEntity.GetValue(__instance))} at cell {Hud.F_MouseCell.GetValue(__instance)}");
		}
		catch
		{
		}
	}

	private static void Key_Prefix(DXKeys __0)
	{
		try
		{
			Blackbox.Crumb("key " + __0);
		}
		catch
		{
		}
	}

	private static void Selected_Prefix(object __instance, bool __0)
	{
		if (!__0 || Replay.Active || SimContext.InSim)
		{
			return;
		}
		try
		{
			DXEntity e = (__instance as DXComponent)?.Entity;
			Blackbox.Crumb("select " + e?.GetType().Name, "select " + Describe(e));
		}
		catch
		{
		}
	}

	private static void Button_Prefix(DXButton __instance)
	{
		try
		{
			string id = __instance.ID;
			object tag = __instance.Tag;
			Blackbox.Crumb("button " + (string.IsNullOrEmpty(id) ? "" : ("\"" + id + "\" ")) + __instance.GetType().Name + ((tag != null) ? (" (" + tag.GetType().Name + ")") : ""));
		}
		catch
		{
		}
	}

	private static void Modal_Prefix(DXObject __0)
	{
		try
		{
			Blackbox.Crumb("window opens: " + Window(__0));
		}
		catch
		{
		}
	}

	private static void Unmodal_Prefix(DXObject __0)
	{
		try
		{
			Blackbox.Crumb("window closes: " + Window(__0));
		}
		catch
		{
		}
	}

	private static string Window(DXObject o)
	{
		if (o == null)
		{
			return "?";
		}
		return o.GetType().Name + (string.IsNullOrEmpty(o.ID) ? "" : (" \"" + o.ID + "\""));
	}
}
