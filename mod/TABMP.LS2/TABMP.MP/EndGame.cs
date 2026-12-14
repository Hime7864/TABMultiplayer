using System;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>Why a game ended (the <see cref="MsgType.GameOver"/> message's reason byte: never renumber).</summary>
public enum GameOverReason : byte
{
	/// <summary>A command center was overrun (infected).</summary>
	Overrun = 1,
	/// <summary>A command center was destroyed.</summary>
	Destroyed = 2,
	/// <summary>A colony had no standing command center left after a tick.</summary>
	NoCommandCenter = 3,
	/// <summary>The game's own loss (a level event, an end test).</summary>
	Lost = 4,
	/// <summary>The game's own win.</summary>
	Won = 5
}

/// <summary>
/// The end of a game (won or lost), the same on every player's PC (0.24.2).
/// - A command center that falls (<see cref="Fallen"/>) ends the game in the simulation, at its tick on every PC
///   (<see cref="Fell"/>); the game's own end (a win, a level's loss) at the frame it comes; an end test (Ctrl+Shift+F11
///   win, Ctrl+Shift+F12 loss, when enabled in the config) through a lockstep command, at its tick.
/// - From then on no tick runs (<see cref="Stops"/>), checksums aren't compared, nothing is repaired or resynced, and
///   a player leaving writes no dump; delays run on real time and the end pause stays on this machine.
/// - At the next frame every PC shows the game's own end screen (Class54.method_75) and sends a GameOver message (the
///   tick, the reason, the colony): the host to every player, a player to the host. A PC whose game hasn't ended when
///   it arrives runs on to that tick and ends there (at once if it is past it; after <see cref="RemoteWaitMs"/> if it
///   can't get there); one that ended otherwise logs both ends.
/// </summary>
public static class EndGame
{
	/// <summary>True once the game has ended in a running session; reset with <see cref="Reset"/> at a new session.</summary>
	public static volatile bool Active;

	/// <summary>The last tick that ran (-1: not ended).</summary>
	public static long Tick = -1L;

	public static GameOverReason Reason;

	/// <summary>The colony whose command center fell (-1: none, or not multi-colony).</summary>
	public static int Colony = -1;

	/// <summary>The mod itself leaves the level for a load (not the end screen's Continue).</summary>
	[ThreadStatic]
	public static bool LeavingForLoad;

	/// <summary>How long a PC told of another player's end may take to reach that tick before it ends where it is.</summary>
	private const int RemoteWaitMs = 5000;

	private static readonly object _lock = new object();

	/// <summary>Class54::method_75(bool won): the HUD's end-of-game method.</summary>
	private static MethodInfo _end;

	/// <summary>The game's end screen has been called (by the game or by <see cref="Finish"/>).</summary>
	private static bool _screen;

	/// <summary>
	/// The game ended and <see cref="Finish"/> hasn't run yet. <see cref="Frame"/> runs it on the main thread; outside a
	/// tick the game's frame queue does too (whichever comes first). From a tick the frame queue alone isn't enough: it
	/// is deferred to the next tick, which never runs after the end.
	/// </summary>
	private static volatile bool _finishDue;

	/// <summary>Another player's end not reached here yet (-1: none): its tick, reason, colony, sender and arrival.</summary>
	private static long _remoteTick = -1L;

	private static GameOverReason _remoteReason;

	private static int _remoteColony = -1;

	private static string _remoteFrom;

	private static int _remoteAt;

	/// <summary>The keys' state in the previous frame, to react to key presses rather than held keys.</summary>
	private static bool _f11;

	private static bool _f12;

	/// <summary>Hooks the end-of-game method.</summary>
	public static void Patch(Harmony h)
	{
		_end = G.M("Class54::method_75");
		h.Patch(_end, new HarmonyMethod(typeof(EndGame), "EndPrefix"));
		// 0.11.5: the game's end-of-game save deletion (Class39::method_26) and its caller (Class54::method_77) both have
		// "catch when" filters, which Harmony can't patch, so the deletion runs as in the game. It only ever deletes the
		// joining player's copy of the host's start save (TABMP_Rec), which the next resync or game replaces.
		Log.Info("End game: the game's own save deletion is left as it is (it can't be patched)");
	}

	/// <summary>Clears the end state (at the start of a session).</summary>
	public static void Reset()
	{
		lock (_lock)
		{
			Active = false;
			Tick = -1L;
			Reason = 0;
			Colony = -1;
			_screen = false;
			_finishDue = false;
			_remoteTick = -1L;
			_remoteColony = -1;
			_remoteFrom = null;
		}
		_leftToHostLogged = false;
		_noDefeatLogged = false;
		_f11 = (_f12 = false);
	}

	/// <summary>Driver: tick <paramref name="i"/> must not run - the game is over, or another player's game ended before it.</summary>
	public static bool Stops(long i)
	{
		if (!Active)
		{
			long remote = _remoteTick;
			return remote >= 0 && i > remote;
		}
		return true;
	}

	/// <summary>What ended the game, for the logs and the players.</summary>
	public static string Describe(GameOverReason reason, int colony)
	{
		string who = (colony >= 0) ? (ColonyMap.Label(colony) + "'s") : "the";
		switch (reason)
		{
		case GameOverReason.Overrun:
			return who + " command center was overrun";
		case GameOverReason.Destroyed:
			return who + " command center was destroyed";
		case GameOverReason.NoCommandCenter:
			return ((colony >= 0) ? (ColonyMap.Label(colony) + "'s colony") : "a colony") + " has no command center left";
		case GameOverReason.Won:
			return "the game was won";
		default:
			return "the game was lost";
		}
	}

	/// <summary>In the simulation (every PC, the same tick): a command center that ends the game was overrun or destroyed.</summary>
	public static void Fell(DXEntity cc, GameOverReason reason)
	{
		if (LeftToHost($"command center #{cc.ID:X} {reason}"))
		{
			return;
		}
		Declare(SimContext.Tick, reason, Colonies.On ? Ownership.Of(cc) : (-1), $"command center #{cc.ID:X} at ({cc.CellX}, {cc.CellY}), in the simulation");
	}

	/// <summary>After a tick (every PC, the same tick): a colony's command center that stood doesn't any more.</summary>
	public static void ColonyFell(int colony)
	{
		if (LeftToHost($"colony {colony} without a command center") || NoDefeat($"colony {colony} without a command center"))
		{
			return;
		}
		Declare(SimContext.Tick, GameOverReason.NoCommandCenter, colony, "seen after the tick");
	}

	/// <summary>
	/// 0.26.0, the hint sync on a joining PC: the host's game decides the end (this PC's game follows it, a tick or two
	/// apart, and takes no damage of its own); its GameOver message ends the game here (<see cref="OnRemote"/>). True
	/// (logged once per game) when this PC's own end is left to the host.
	/// </summary>
	private static bool LeftToHost(string what)
	{
		if (!SimContext.Free || !SimContext.Follower)
		{
			return false;
		}
		if (!_leftToHostLogged)
		{
			_leftToHostLogged = true;
			Log.Info("Game over here (" + what + ") left to the host: its GameOver message ends the game (hint sync)");
		}
		return true;
	}

	private static bool _leftToHostLogged;

	/// <summary>
	/// Test (--no-defeat): a fallen command center doesn't end the game (long test runs on a save whose colonies are
	/// about to fall). True (logged once per game) when <paramref name="what"/> is let go.
	/// </summary>
	public static bool NoDefeat(string what)
	{
		if (Config.Current == null || !Config.Current.NoDefeat)
		{
			return false;
		}
		if (!_noDefeatLogged)
		{
			_noDefeatLogged = true;
			Log.Info("Test (--no-defeat): " + what + " - the game goes on");
		}
		return true;
	}

	private static bool _noDefeatLogged;

	/// <summary>Ends the game after tick <paramref name="tick"/> (once); the end screen and the message follow at the next frame (<see cref="Frame"/>).</summary>
	private static void Declare(long tick, GameOverReason reason, int colony, string how)
	{
		lock (_lock)
		{
			if (Active)
			{
				return;
			}
			Tick = tick;
			Reason = reason;
			Colony = colony;
			Active = true;
		}
		Log.Info($"GAME OVER after tick {tick}: {Describe(reason, colony)} ({how}) - the game ends for every player; no more ticks run here");
		_finishDue = true;
		if (!SimContext.InSim || !SimContext.Active)
		{
			DXGame.Current?.InvokeOnStartFrame(FinishDue);
		}
	}

	/// <summary>Runs <see cref="Finish"/> if it is due (once per end).</summary>
	private static void FinishDue()
	{
		if (_finishDue)
		{
			_finishDue = false;
			Finish();
		}
	}

	/// <summary>The frame after the end: tells the other players and shows the game's end screen.</summary>
	private static void Finish()
	{
		Session s = Session.Instance;
		string what = Describe(Reason, Colony);
		NetLog.Note($"game over after t{Tick}: {what}");
		if (s != null && s.Coop && !s.Replaying)
		{
			s.CoopNote($"game over after tick {Tick}: {what}");
			s.SendGameOver(Tick, Reason, Colony);
		}
		if (Reason != GameOverReason.Won && Reason != GameOverReason.Lost)
		{
			bool mine = s != null && Colony >= 0 && Colony == s.MyColony;
			s?.ShowNotice((mine ? "Your command center has fallen" : ((Colony >= 0) ? (ColonyMap.Label(Colony) + "'s command center has fallen") : "The command center has fallen")) + " - the game is over.", 15000);
		}
		if (_screen)
		{
			return;
		}
		object hud = Hud.Current();
		if (hud == null || _end == null)
		{
			Log.Warn("Game over: no HUD - the end screen can't be shown");
			return;
		}
		try
		{
			_end.Invoke(hud, new object[1] { Reason == GameOverReason.Won });
		}
		catch (Exception ex)
		{
			Log.Error("Game over: showing the end screen failed", ex.InnerException ?? ex);
		}
	}

	/// <summary>
	/// The game's end (<paramref name="__0"/> = won), at the start of a frame: its screen; a game not ended yet ends
	/// here - on a joining PC of the hint sync only with the host's GameOver message (false: the screen waits for it).
	/// </summary>
	private static bool EndPrefix(bool __0)
	{
		if (!Session.LockstepRunning || _screen)
		{
			return true;
		}
		if (!Active && (LeftToHost("the game's own " + (__0 ? "won" : "lost") + " screen") || (!__0 && NoDefeat("the game's own lost screen"))))
		{
			return false;
		}
		_screen = true;
		if (!Active)
		{
			Declare((Session.Instance?.Lock?.NextTick ?? 0L) - 1, __0 ? GameOverReason.Won : GameOverReason.Lost, -1, "the game's own end");
		}
		Log.Info("End of the game: the game's " + (__0 ? "WON" : "LOST") + " screen (delays run on real time from now on; the end pause stays on this machine)");
		return true;
	}

	/// <summary>
	/// The game goes back to the main menu (Class39.method_41) after a co-op game started from the launcher has ended:
	/// the end screen's Continue. Nothing is unloaded or saved: the launcher starts in the same Steam party (it rejoins
	/// it, with its saved settings) and this process is killed, so the party can start the next run right away. True
	/// never comes back (the process is gone); false: not the case, or the launcher couldn't be started - the game's
	/// own way to the main menu then.
	/// </summary>
	public static bool ContinueToLauncher()
	{
		Session s = Session.Instance;
		if (!Active || LeavingForLoad || s == null || !s.Coop || s.Replaying || !s.Cfg.LauncherAfterGame)
		{
			return false;
		}
		Log.Info("Game over: Continue - the launcher opens (back in the Steam party, if the game was played in one) and this game closes now");
		MainMenu.KillToLauncher("Continue at the end of the game");
		return false;
	}

	/// <summary>
	/// Another player's GameOver message (main thread): <paramref name="tick"/> is the last tick that ran there. A game
	/// that has ended compares; one that hasn't ends now if it is at or past that tick, else runs on to it (<see cref="Frame"/>).
	/// </summary>
	public static void OnRemote(long tick, GameOverReason reason, int colony, string from)
	{
		string what = Describe(reason, colony);
		if (Active)
		{
			if (tick == Tick && reason == Reason && colony == Colony)
			{
				Log.Info($"Game over: {from} ended after the same tick {tick} ({what})");
			}
			else
			{
				Log.Warn($"Game over: {from} ended after tick {tick} ({what}); this game ended after tick {Tick} ({Describe(Reason, Colony)})");
			}
			return;
		}
		long last = (Session.Instance?.Lock?.NextTick ?? 0L) - 1;
		if (last >= tick)
		{
			Log.Warn($"Game over: {from} ended after tick {tick} ({what}); this game is at tick {last} and hadn't ended - it ends now");
			Declare(last, reason, colony, from + "'s GameOver message");
			return;
		}
		if (_remoteTick >= 0)
		{
			return;
		}
		_remoteReason = reason;
		_remoteColony = colony;
		_remoteFrom = from;
		_remoteAt = Environment.TickCount;
		_remoteTick = tick;
		Log.Info($"Game over: {from} ended after tick {tick} ({what}); this game is at tick {last} - it runs on to tick {tick} and ends there");
	}

	/// <summary>Every frame (host or client): the end's screen and message, another player's end reached, then the end-test keys (a new press queues the test command).</summary>
	public static void Frame()
	{
		Session instance = Session.Instance;
		if (instance == null)
		{
			return;
		}
		FinishDue();
		if (_remoteTick >= 0 && !Active)
		{
			long last = (instance.Lock?.NextTick ?? 0L) - 1;
			if (last >= _remoteTick)
			{
				string reached = $"Game over: this game reached tick {_remoteTick} without ending by itself - it ends as {_remoteFrom}'s did";
				// the hint sync: a joining PC's game never ends by itself - this is how it ends
				if (SimContext.Free && SimContext.Follower)
				{
					Log.Info(reached);
				}
				else
				{
					Log.Warn(reached);
				}
				Declare(last, _remoteReason, _remoteColony, _remoteFrom + "'s GameOver message");
			}
			else if (Environment.TickCount - _remoteAt > RemoteWaitMs)
			{
				Log.Warn($"Game over: this game is stuck at tick {last}, before tick {_remoteTick} where {_remoteFrom}'s ended - it ends here");
				Declare(last, _remoteReason, _remoteColony, _remoteFrom + "'s GameOver message");
			}
		}
		if (!instance.Cfg.EndTest || Active || instance.Replaying || !Session.LockstepRunning)
		{
			return;
		}
		bool ctrlShift = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey);
		bool f11 = ctrlShift && Replay.IsRealKeyDown(DXKeys.F11);
		bool f12 = ctrlShift && Replay.IsRealKeyDown(DXKeys.F12);
		if (f11 && !_f11)
		{
			Issue(instance, won: true);
		}
		if (f12 && !_f12)
		{
			Issue(instance, won: false);
		}
		_f11 = f11;
		_f12 = f12;
	}

	/// <summary>Queues an end test as a <see cref="CmdKind.TestEnd"/> command and tells the player.</summary>
	private static void Issue(Session s, bool won)
	{
		Log.Info("End test: Ctrl+Shift+" + (won ? "F11 - win" : "F12 - loss") + " queued as a command");
		s.ShowNotice("End test: the game will be " + (won ? "WON" : "LOST") + " a few ticks from now (on every player's PC)", 5000);
		s.QueueCommand(CmdKind.TestEnd, new byte[1] { won ? ((byte)1) : ((byte)0) });
	}

	/// <summary>Runs an end test on every PC (a command, in the simulation): the game ends at this tick.</summary>
	public static void Execute(byte[] data)
	{
		bool won = data != null && data.Length != 0 && data[0] == 1;
		Declare(SimContext.Tick, won ? GameOverReason.Won : GameOverReason.Lost, -1, "end test");
	}
}
