using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMP.Game;
using TABMP.Net;

namespace TABMP.MP;

/// <summary>
/// The game's own main menu in a co-op game. The launcher is the only place to set up a game: the host's game creates
/// or loads its map by itself once the menu is up, and after a game the launcher opens again (<see cref="Session"/>).
/// The menu's single-player entries (New Game's list and "Continue last game") are taken out; New Game holds only
/// "TABMP launcher", which closes the game and opens the launcher (<see cref="Restart"/>).
/// </summary>
public static class MainMenu
{
	/// <summary>This class's own Harmony instance (non-null once installed).</summary>
	private static Harmony _h;

	/// <summary>The game's main menu screen (Class49), captured when it loads.</summary>
	private static object _menu;

	/// <summary>ZX.GUI.ZXButtonLink: the game's menu button type, so the added button looks like the game's.</summary>
	private static Type _buttonType;

	/// <summary>The text renderer of the game's New Game buttons, reused for the added button.</summary>
	private static object _renderer;

	/// <summary>Hooks the main menu's load (to replace the single-player entries).</summary>
	public static void Install()
	{
		if (_h != null)
		{
			return;
		}
		_h = new Harmony("tabmp.mainmenu");
		try
		{
			_buttonType = G.T("ZX.GUI.ZXButtonLink");
			_h.Patch(G.M("Class49::OnLoad"), null, new HarmonyMethod(typeof(MainMenu), "OnLoad_Postfix"));
			Log.Info("Main menu: single-player entries replaced (New Game > TABMP launcher)");
		}
		catch (Exception e)
		{
			Log.Error("Main menu: installing the patch failed", e);
		}
	}

	/// <summary>Replaces the New Game list's single-player entries with "TABMP launcher" (list 1 in the menu's dictionary;
	/// its entries end at a null, the gap before "(Back)") and removes "Continue last game" from the main list.</summary>
	private static void OnLoad_Postfix(object __instance)
	{
		try
		{
			_menu = __instance;
			IDictionary dictionary = (IDictionary)Field("dictionary_0");
			object obj = null;
			foreach (object key in dictionary.Keys)
			{
				if (Convert.ToInt32(key) == 1)
				{
					obj = key;
				}
			}
			if (obj == null)
			{
				Log.Warn("Main menu: no New Game list");
				return;
			}
			IList list = (IList)dictionary[obj];
			foreach (object item in list)
			{
				if (item != null)
				{
					_renderer = TextRendererProp(item)?.GetValue(item);
					break;
				}
			}
			// The mod is for multiplayer only and the launcher sets every game up: the single-player entries (Campaign,
			// Survival Game, Challenge of the Week and, on Steam, Custom Level - everything before the list's gap) are removed.
			int removed = 0;
			while (list.Count > 0 && list[0] != null)
			{
				list.RemoveAt(0);
				removed++;
			}
			list.Insert(0, Button("TABMP launcher", delegate
			{
				Restart("launcher");
			}));
			// The main list's "Continue last game" loads the last single-player game: removed as well.
			object mainKey = null;
			foreach (object key2 in dictionary.Keys)
			{
				if (Convert.ToInt32(key2) == 0)
				{
					mainKey = key2;
				}
			}
			bool mainChanged = false;
			if (mainKey != null)
			{
				IList mainList = (IList)dictionary[mainKey];
				object cont = Field("zxbuttonLink_0");
				if (cont != null && mainList.Contains(cont))
				{
					mainList.Remove(cont);
					mainChanged = true;
				}
			}
			Log.Info($"Main menu: {removed} single-player New Game entries removed" + (mainChanged ? ", and Continue last game" : ""));
			if (mainChanged)
			{
				// The main list is already on screen: show it again without the removed button.
				MethodInfo methodInfo = G.M("Class49::method_2");
				methodInfo.Invoke(_menu, new object[1] { Enum.ToObject(methodInfo.GetParameters()[0].ParameterType, 0) });
			}
		}
		catch (Exception e)
		{
			Log.Error("Main menu: replacing the single-player entries failed", e);
		}
	}

	/// <summary>A field of the main menu screen (Class49) by its obfuscated name.</summary>
	private static object Field(string name)
	{
		return G.F("Class49::" + name).GetValue(_menu);
	}

	/// <summary>A game-style menu button that runs <paramref name="click"/> (errors are logged).</summary>
	private static DXButton Button(string text, Action click)
	{
		DXButton dXButton = (DXButton)Activator.CreateInstance(_buttonType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[2]
		{
			text,
			new DXKeys[0]
		}, null);
		if (_renderer != null)
		{
			try
			{
				TextRendererProp(dXButton)?.SetValue(dXButton, _renderer);
			}
			catch
			{
			}
		}
		dXButton.Activated += delegate
		{
			try
			{
				click();
			}
			catch (Exception e)
			{
				Log.Error("Main menu: " + text, e);
			}
		};
		return dXButton;
	}

	/// <summary>A button's TextRenderer property.</summary>
	private static PropertyInfo TextRendererProp(object o)
	{
		return o.GetType().GetProperty("TextRenderer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
	}

	/// <summary>
	/// Starts the launcher exe with <c>--from-menu &lt;action&gt;</c> and the given arguments, then exits this game. The
	/// only action is "launcher" (the launcher window opens; e.g. <c>+connect_lobby &lt;id&gt;</c> joins a Steam party).
	/// </summary>
	internal static void Restart(string action, params string[] extra)
	{
		if (!StartLauncher(action, extra))
		{
			return;
		}
		// 0.24.6: finish the session (final logs, goodbye, listener closed) on this thread, not in the
		// process-exit handler, where waiting for the game's logic loop deadlocked the exit.
		try
		{
			Session.Instance?.Shutdown("closing for the launcher (" + action + ")");
		}
		catch
		{
		}
		try
		{
			Diag.Shutdown("closing for the launcher (" + action + ")");
		}
		catch
		{
		}
		ClosePorts();
		Environment.Exit(0);
	}

	/// <summary>The router's port mappings this game made are removed (the game listener is closed by the session's end).</summary>
	private static void ClosePorts()
	{
		try
		{
			Upnp.Close();
		}
		catch
		{
		}
	}

	/// <summary>
	/// Starts the launcher like <see cref="Restart"/>, then kills this process at once: no session end, no game shutdown
	/// (the port is released and the run is marked as a clean exit first). For the end of a co-op game, where nothing is
	/// left to save or send.
	/// </summary>
	internal static void KillToLauncher(string why)
	{
		if (!StartLauncher("launcher", new string[0]))
		{
			return;
		}
		Log.Info("Closing the game at once (" + why + ")");
		try
		{
			Session.Instance?.ReleaseListener();
		}
		catch
		{
		}
		// a killed process runs no exit handlers: the router's mappings go now
		ClosePorts();
		try
		{
			Blackbox.Close(why);
		}
		catch
		{
		}
		Process.GetCurrentProcess().Kill();
	}

	/// <summary>
	/// Starts the launcher exe with <c>--from-menu &lt;action&gt;</c> and the given arguments; false if it couldn't be
	/// started. Back to the launcher from a game played in a Steam party, it rejoins that party
	/// (<c>--party-return &lt;lobby&gt; &lt;host&gt;</c>), unless it is asked to join another one (<c>+connect_lobby</c>).
	/// </summary>
	private static bool StartLauncher(string action, string[] extra)
	{
		string text = TABMP.ModInfo.LauncherPath(Config.Current.ModDir);
		List<string> list = new List<string> { "--from-menu", action };
		list.AddRange(extra);
		// the launcher's Steam party (lobby|host), passed into this game's AppDomain when it started
		if (action == "launcher" && !extra.Contains("+connect_lobby") && AppDomain.CurrentDomain.GetData("TABMP.SteamParty") is string party)
		{
			string[] p = party.Split('|');
			if (p.Length == 2)
			{
				list.AddRange(new string[3] { "--party-return", p[0], p[1] });
			}
		}
		string text2 = string.Join(" ", list.Select(Quote));
		Log.Info("Main menu: starting the launcher - \"" + text + "\" " + text2);
		try
		{
			// through the shell: the launcher inherits none of this game's handles (it inherited the listening socket,
			// which kept the game port open after the game had closed)
			Process.Start(new ProcessStartInfo(text, text2)
			{
				UseShellExecute = true,
				WorkingDirectory = Config.Current.ModDir
			});
			return true;
		}
		catch (Exception e)
		{
			Log.Error("Main menu: starting the launcher failed", e);
			return false;
		}
	}

	/// <summary>Quotes a command-line argument if it is empty or contains a space, quote or ampersand.</summary>
	private static string Quote(string s)
	{
		if (s.Length <= 0 || s.IndexOfAny(new char[3] { ' ', '"', '&' }) >= 0)
		{
			return "\"" + s.Replace("\"", "\\\"") + "\"";
		}
		return s;
	}
}
