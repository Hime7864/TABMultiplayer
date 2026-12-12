using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using DXVision;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// The co-op host's auto-save (Config.AutoSaveMinutes) and the session's state for the RPC log's dumps
/// (<see cref="NetLog"/>).
/// <para>Only the host saves: its save holds every colony (ColonySaves writes the .tabmp beside it). The interval counts
/// the time the game runs unpaused, so a paused game, a load, a resync or the menus never use it up. When it is due the
/// save waits for a safe moment: a running, unpaused game in step (no desync, repair or resync pending, not the start
/// or the end of the game), at the start of a frame, before the frame's tick, after the last tick has finished
/// (WaitForGameLogic) and with no physics step half done - the same point between ticks where the resync's save of a
/// running game is made. The game's own save (Class39.method_25, as the pause menu's Save does) only reads the game,
/// apart from its save bookkeeping in the level state (the game time and clock fields, which the checksum leaves out);
/// so the other players' games are not touched, they only wait for the host's inputs while it saves. Two save slots,
/// "&lt;game&gt; (autosave 1)" and "(autosave 2)", are written in turn (the older one first), so a crash during a save
/// still leaves the previous one.</para>
/// </summary>
public sealed partial class Session
{
	/// <summary>Milliseconds of unpaused play since the last auto-save, and the session time of the previous frame (-1 = none).</summary>
	private double _autoSaveRunMs;

	private double _autoSaveLastFrame = -1.0;

	/// <summary>The next auto-save slot (1 or 2; 0 = choose the older file).</summary>
	private int _autoSaveSlot;

	/// <summary>The last auto-save (for the dumps), or null.</summary>
	private string _autoSaveLast;

	/// <summary>A new game (not a resync) starts the interval again.</summary>
	private void AutoSaveReset()
	{
		_autoSaveRunMs = 0.0;
	}

	/// <summary>Every frame of a running game (Pump): counts the unpaused play and saves when it is due and safe.</summary>
	private void AutoSavePump()
	{
		double now = Now;
		double dt = (_autoSaveLastFrame < 0.0) ? 0.0 : (now - _autoSaveLastFrame);
		_autoSaveLastFrame = now;
		if (!HostMode || Cfg.AutoSaveMinutes <= 0 || State != SessionState.Running || Lock == null || DXGame.Current == null || DXGame.Current.Paused)
		{
			return;
		}
		// a long frame (a hitch, a save) counts as one second at most
		_autoSaveRunMs += Math.Min(dt, 1000.0);
		if (_autoSaveRunMs < Cfg.AutoSaveMinutes * 60000.0)
		{
			return;
		}
		// Due: wait for a moment when the game is in step and nothing else is going on (checked again next frame).
		if (EndGame.Active || CoopFirstDesync >= 0 || _repairR >= 0 || _resyncAt > 0.0 || _coopWait != 0 || _autoResumeAt > 0.0 || Lock.NextTick < 150 || !InLevel())
		{
			return;
		}
		Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
		if (Driver.InTick || PhysicsStep.Pending)
		{
			return;
		}
		AutoSave();
	}

	/// <summary>Saves the game into the next auto-save slot and logs how long it took.</summary>
	private void AutoSave()
	{
		_autoSaveRunMs = 0.0;
		string game = GameNameForSave();
		string dir = SaveDir();
		int slot = _autoSaveSlot;
		if (slot == 0)
		{
			// the first auto-save of this run: the slot whose save is older (or missing)
			DateTime t1 = SaveTime(dir, game + " (autosave 1)");
			DateTime t2 = SaveTime(dir, game + " (autosave 2)");
			slot = (t2 < t1) ? 2 : 1;
		}
		string name = game + " (autosave " + slot + ")";
		long tick = Lock.NextTick;
		bool paused = DXGame.Current.Paused;
		Stopwatch sw = Stopwatch.StartNew();
		bool ok = false;
		// The game's save pauses and unpauses around itself: done as the session's own pause, so it isn't sent to the
		// other players (and the pause gate doesn't skip it).
		ApplyingRemotePause = true;
		try
		{
			G.M("Class39::method_25").Invoke(DXGame.Current, new object[4] { name, null, false, true });
			ok = SaveTime(dir, name) >= DateTime.UtcNow.AddSeconds(-5.0 - sw.Elapsed.TotalSeconds);
		}
		catch (Exception ex)
		{
			Log.Error("Auto-save \"" + name + "\" failed", ex.InnerException ?? ex);
		}
		finally
		{
			ApplyingRemotePause = false;
		}
		// a failed save leaves the game paused until its message is closed: the game goes on here
		if (DXGame.Current != null && DXGame.Current.Paused != paused)
		{
			SetLocalPaused(paused);
		}
		sw.Stop();
		// the other players waited for this PC's inputs meanwhile: that isn't the network
		QuietAutoDelay();
		_autoSaveSlot = 3 - slot;
		if (ok)
		{
			_autoSaveLast = $"\"{name}\" at tick {tick} ({DateTime.Now:HH:mm:ss})";
			Log.Info($"Auto-save: \"{name}\" saved at tick {tick} in {sw.Elapsed.TotalMilliseconds:0} ms ({new FileInfo(Path.Combine(dir, name + ".zxsav")).Length / 1024} KB); the next in {Cfg.AutoSaveMinutes} min of play");
			NetLog.Note($"auto-save \"{name}\" ({sw.Elapsed.TotalMilliseconds:0} ms)");
		}
		else
		{
			Log.Warn($"Auto-save: \"{name}\" wasn't written (after {sw.Elapsed.TotalMilliseconds:0} ms); trying again in {Cfg.AutoSaveMinutes} min of play");
		}
	}

	/// <summary>The current game's name (the game's own save name), cleaned for a file name; <paramref name="ifUnknown"/>
	/// when the game has none.</summary>
	private static string GameNameForSave(string ifUnknown = "TABMP co-op")
	{
		string text = null;
		try
		{
			text = Prop(G.M("ZX.ZXGameState::smethod_0").Invoke(null, null), "Name") as string;
		}
		catch
		{
		}
		StringBuilder sb = new StringBuilder();
		foreach (char c in text ?? "")
		{
			// no dots: the game makes the file name with Path.ChangeExtension
			if (c != '.' && Array.IndexOf(Path.GetInvalidFileNameChars(), c) < 0)
			{
				sb.Append(c);
			}
		}
		string name = sb.ToString().Trim();
		return name.Length == 0 ? ifUnknown : name;
	}

	/// <summary>When a save was written (UTC), or DateTime.MinValue if it doesn't exist.</summary>
	private static DateTime SaveTime(string dir, string name)
	{
		try
		{
			string path = Path.Combine(dir, name + ".zxsav");
			return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
		}
		catch
		{
			return DateTime.MinValue;
		}
	}

	/// <summary>A session end that the RPC log dumps: a lost connection, an error, or a player who left mid-game.</summary>
	private static bool ErrorEnd(string why)
	{
		if (why == null)
		{
			return false;
		}
		return why.IndexOf("lost", StringComparison.OrdinalIgnoreCase) >= 0 || why.IndexOf("fail", StringComparison.OrdinalIgnoreCase) >= 0 || why.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 || why.IndexOf("unhandled", StringComparison.OrdinalIgnoreCase) >= 0 || why.StartsWith("the other player left", StringComparison.Ordinal);
	}

	/// <summary>The session's state for an RPC dump (may run on another thread, e.g. the freeze check: reads only).</summary>
	private string NetLogSnapshot()
	{
		StringBuilder sb = new StringBuilder();
		ILockstep ls = Lock;
		bool? paused = null;
		try
		{
			paused = DXGame.Current?.Paused;
		}
		catch
		{
		}
		sb.Append($"state {State}, role {(Coop ? CoopRole : Cfg.Mode.ToString())}{(Party ? ", 3+ player game" : "")}, this player P{Me}, {PlayerCount} players, status \"{Status}\"\r\n");
		sb.Append($"tick: next {(ls != null ? ls.NextTick.ToString(CultureInfo.InvariantCulture) : "-")}, paused {(paused.HasValue ? (paused.Value ? "yes" : "no") : "?")}, in a tick {(Driver.InTick ? "yes" : "no")}, waiting for the others {(Driver.Stalled ? "yes" : "no")} ({_coopStalls} frames this game)\r\n");
		string delay = (ls is Lockstep l2) ? l2.Delay.ToString(CultureInfo.InvariantCulture) : ((ls is LockstepHub ln) ? ln.Delay.ToString(CultureInfo.InvariantCulture) : "-");
		sb.Append($"input delay {delay} ticks{(_auto != null ? " (automatic)" : "")}; round trip {(_rttMs < 0.0 ? "?" : _rttMs.ToString("0", CultureInfo.InvariantCulture) + " ms")}\r\n");
		sb.Append($"checksums compared {CoopCompared} (from tick {_compareFrom}), first desync {(CoopFirstDesync < 0 ? "none" : "tick " + CoopFirstDesync)}, repair {(_repairR >= 0 ? "holding at tick " + _repairR : "none")}, resync {(_resyncAt > 0.0 ? "planned" : "none")}, resyncs this session {Resyncs}, start step {_coopWait}\r\n");
		sb.Append($"run folder: {(IsClient ? _recDir : _runDir) ?? "-"}\r\n");
		sb.Append($"auto-save: {(Cfg.AutoSaveMinutes > 0 ? $"every {Cfg.AutoSaveMinutes} min ({_autoSaveRunMs / 60000.0:0.0} min of play since the last)" : "off")}, last {_autoSaveLast ?? "none"}\r\n");
		AppendPeer(sb, "connection", _peer);
		foreach (PartyPeer pp in _pp.ToArray())
		{
			sb.Append($"player {pp.Label} \"{pp.Name}\" (slot {pp.Slot}): welcomed {pp.Welcomed}, start state sent {pp.Sent}, loaded {pp.Loaded}, in the game {pp.InGame}, round trip {(pp.Rtt < 0.0 ? "?" : pp.Rtt.ToString("0", CultureInfo.InvariantCulture) + " ms")}, compared {pp.Compared}, first desync {(pp.FirstDesync < 0 ? "none" : "tick " + pp.FirstDesync)}\r\n");
			AppendPeer(sb, "  connection", pp.P);
		}
		return sb.ToString();
	}

	private static void AppendPeer(StringBuilder sb, string what, Peer p)
	{
		if (p == null)
		{
			sb.Append(what).Append(": none\r\n");
			return;
		}
		sb.Append($"{what} {p.Label ?? "?"} {p.Remote}: connected {p.Connected}, error {p.Error ?? "none"}, sent {p.MessagesSent} messages / {p.BytesSent / 1024} KB, received {p.MessagesReceived} / {p.BytesReceived / 1024} KB, silent {(p.Connected ? p.SilentMs + " ms" : "-")}\r\n");
	}
}
