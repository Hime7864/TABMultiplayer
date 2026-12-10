using System;
using System.Diagnostics;
using System.IO;
using DXVision;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// The host leaving a running co-op game: the game's "Save and exit" or "Exit" back to the main menu (Class39.method_41),
/// or the host's game closing. Its goodbye then starts with <see cref="HostLeftBye"/> (2-player and 3+ player games
/// alike). A client in the running game (not at the game's end) shows it on the sync hint plate for a moment with its
/// game paused, saves the game under the game's own save name the same way as the auto-save, ends the session, goes back
/// to the main menu and from there to the launcher (<see cref="BackToLauncherPump"/>), whose Load save lists the save.
/// <para>Not this: a resync, a host that loads another save in the game (it starts the next co-op game: its goodbye is
/// the plain "left the level"), a connection lost without a goodbye (the client waits to reconnect, as before), and a
/// client's own game closing ("process exit", which the 2-player host keeps the game for).</para>
/// </summary>
public sealed partial class Session
{
	/// <summary>The start of the host's goodbye when it leaves a running game (what the clients check; the rest is the detail).</summary>
	private const string HostLeftBye = "the host left the game";

	/// <summary>How long a client shows that the host left, its game frozen, before it saves (ms).</summary>
	private const double HostLeftShowMs = 3000.0;

	/// <summary>Host: the running co-op game is going back to the main menu (<see cref="OnReturnToMenu"/>).</summary>
	private bool _hostToMenu;

	/// <summary>Client: when the host's goodbye came (Now; -1 = the host hasn't left), and the goodbye.</summary>
	private double _hostLeftAt = -1.0;

	private string _hostLeftWhy;

	/// <summary>
	/// The game returns to the main menu (Class39.method_41: Save and exit, Exit, after the game's end, or the mod's own
	/// return before a load, which comes after the session has ended). The host of a running game notes it, so the
	/// goodbye sent when the level is gone says the host left.
	/// </summary>
	public void OnReturnToMenu()
	{
		if (Coop && HostMode && !Replaying && State == SessionState.Running && !_hostToMenu)
		{
			_hostToMenu = true;
			Log.Info("Co-op: the host is leaving the game for the main menu - the other players are told the host left");
		}
	}

	/// <summary>Host: the goodbye at the end of a running game: "the host left the game (...)" when it went back to the
	/// main menu or its game is closing, otherwise the reason itself (e.g. another save loaded in the game).</summary>
	private string HostByeText(string why)
	{
		if (!HostMode)
		{
			return why;
		}
		if (_closing)
		{
			return HostLeftBye + " (its game closed: " + why + ")";
		}
		return _hostToMenu ? (HostLeftBye + " (back to the main menu)") : why;
	}

	/// <summary>Client: the host's goodbye says it left the running game: the game freezes and the sync hint says so;
	/// <see cref="HostLeftPump"/> saves and leaves once it has been shown.</summary>
	private void OnHostLeft(string why)
	{
		if (_hostLeftAt >= 0.0)
		{
			return;
		}
		_hostLeftAt = Now;
		_hostLeftWhy = why;
		SetLocalPaused(paused: true);
		Log.Info("Co-op: " + why + " - this game is saved here, then the launcher opens again");
		NetLog.Note("host left: " + why);
	}

	/// <summary>
	/// Client, every frame of the running game in a level: while the host has left, keeps the game paused; after
	/// <see cref="HostLeftShowMs"/> saves it (between ticks, as the auto-save), ends the session and returns to the main
	/// menu (the session's end has set the launcher to open). True while this is going on (the frame's game helpers wait).
	/// </summary>
	private bool HostLeftPump()
	{
		if (_hostLeftAt < 0.0)
		{
			return false;
		}
		if (!DXGame.Current.Paused)
		{
			SetLocalPaused(paused: true);
		}
		if (Now - _hostLeftAt < HostLeftShowMs)
		{
			return true;
		}
		Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
		if (Driver.InTick)
		{
			return true;
		}
		Driver.SettlePhysics();
		string why = _hostLeftWhy;
		HostLeftSave();
		End(why);
		Log.Info("Co-op: the host left - going back to the main menu" + (_launcherDue ? ", then to the launcher" : ""));
		MenuShown = false;
		try
		{
			G.M("Class39::method_41").Invoke(DXGame.Current, new object[2] { null, true });
		}
		catch (Exception ex)
		{
			Log.Error("Co-op: returning to the main menu after the host left failed", ex.InnerException ?? ex);
		}
		return true;
	}

	/// <summary>Client: saves the game the host left under the game's own save name (the host's save of it), or
	/// "TABMP co-op (host left)" if the game has none - the auto-save's way: the game's own save as the session's pause.</summary>
	private void HostLeftSave()
	{
		string name = GameNameForSave(null) ?? "TABMP co-op (host left)";
		string dir = SaveDir();
		long tick = Lock?.NextTick ?? -1L;
		Stopwatch sw = Stopwatch.StartNew();
		bool ok = false;
		ApplyingRemotePause = true;
		try
		{
			G.M("Class39::method_25").Invoke(DXGame.Current, new object[4] { name, null, false, true });
			ok = SaveTime(dir, name) >= DateTime.UtcNow.AddSeconds(-5.0 - sw.Elapsed.TotalSeconds);
		}
		catch (Exception ex)
		{
			Log.Error("Co-op: saving \"" + name + "\" after the host left failed", ex.InnerException ?? ex);
		}
		finally
		{
			ApplyingRemotePause = false;
		}
		sw.Stop();
		if (ok)
		{
			Log.Info($"Co-op: the host left - this game saved as \"{name}\" at tick {tick} in {sw.Elapsed.TotalMilliseconds:0} ms ({new FileInfo(Path.Combine(dir, name + ".zxsav")).Length / 1024} KB); the launcher's Load save lists it");
			NetLog.Note($"host left: saved \"{name}\"");
		}
		else
		{
			Log.Warn($"Co-op: the host left - \"{name}\" wasn't written (after {sw.Elapsed.TotalMilliseconds:0} ms)");
		}
	}
}
