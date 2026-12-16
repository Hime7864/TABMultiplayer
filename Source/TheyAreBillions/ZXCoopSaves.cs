using System;
using System.Drawing;
using System.IO;
using DXVision;
using ZX;
using NetworkStepResult = DXVision.DXGame.NetworkStepResult;

internal static partial class ZXCoop
{
	private static CoopJournal journal;
	private static CoopSave.Playback playback;
	private static int replayTurn, replayPercent;
	private static bool recoveryAttempted;
	internal static bool Restoring => playback != null;

	private static void PrepareHistory()
	{
		var resume = ZXParty.Resume;
		journal = ZXParty.IsHost ? new CoopJournal(resume) : null;
		playback = resume == null ? null : new CoopSave.Playback(resume);
		replayTurn = 0;
		replayPercent = -1;
		recoveryAttempted = false;
	}

	private static void ClearHistory()
	{
		DXGame.Current.RestoringNetwork = false;
		playback?.Dispose();
		playback = null;
		journal = null;
	}

	private static bool CanSave => journal != null && ZXParty.IsHost && ZXParty.Playing && !Restoring &&
		session.CanIssueOrders && !ZXColonySurvival.Defeated && ZXLevelState.GetInstance().EndStatus == 0;

	// Called on the drawing thread between fixed ticks. Snapshot before closing
	// transport links: the departed player's identity still belongs to this world.
	private static string Save(bool automatic, out bool success)
	{
		success = false;
		if (!CanSave) return "Wait until the match has started to save.";
		var level = ZXLevelState.GetInstance();
		var info = new CoopSave.Info {
			Setup = ZXParty.Setup, Owners = ZXParty.Resume?.Header.Owners ?? ZXParty.SteamRoster(),
			Colors = ZXParty.Colors, Turns = journal.TotalTurns(session.Turn), Utc = DateTime.UtcNow,
			Automatic = automatic, Day = level.ColonyDays, Hour = level.ColonyHourOfDay
		};
		try
		{
			CoopCheckpoint proof;
			DXSimulationRandom.Enter();
			try { proof = CaptureState(false); }
			finally { DXSimulationRandom.Exit(); }
			CoopSave.Store(ZXParty.SaveDirectory, info, proof, journal);
			success = true;
			DXLog.Write($"Multiplayer {(automatic ? "autosave" : "save")}: {info.Time}, turn {info.Turns}.");
			return (automatic ? "Autosaved: " : "Multiplayer saved: ") + info.Time + ".";
		}
		catch (Exception ex) when (CoopSave.FileError(ex))
		{
			DXLog.Write("Multiplayer save failed: " + ex);
			return "Could not save multiplayer game: " + ex.Message;
		}
	}

	internal static void SaveGame()
	{
		string message = Save(false, out bool saved);
		ZXSystem_GameLevel.GetInstance().DoAction590(message, saved ? Color.YellowGreen : Color.Salmon, 3500);
	}

	private static string SaveOnDeparture()
	{
		if (recoveryAttempted || PlayerCount < 2 || !CanSave) return null;
		recoveryAttempted = true;
		return Save(true, out _);
	}

	private static NetworkStepResult RestoreTurn()
	{
		var save = ZXParty.Resume;
		if (replayTurn == save.Header.Turns)
		{
			// This is the *next* step, after the final AI, physics and finish queues.
			var proof = CaptureState(false);
			if (!proof.Matches(save.Proof))
			{
				DXLog.Write("Multiplayer save mismatch: " + save.Proof.Compare(proof, 0, 1));
				throw new InvalidDataException("The saved world could not be reproduced. No new orders were accepted.");
			}
			playback.Dispose();
			playback = null;
			DXGame.Current.RestoringNetwork = false;
			DXGame.Current.Paused = true;
			waiting.Restart();
			using var presentation = DXSimulationRandom.Presentation();
			DXLog.Write($"Multiplayer save restored and verified at turn {replayTurn}.");
			ZXSystem_GameLevel.GetInstance().DoAction590("Checking restored colonies…", Color.Gold, 0);
			return NetworkStepResult.Hold;
		}
		int percent = (int)(100L * replayTurn / save.Header.Turns);
		if (percent != replayPercent)
		{
			replayPercent = percent;
			using var presentation = DXSimulationRandom.Presentation();
			ZXSystem_GameLevel.GetInstance().DoAction590($"Restoring {save.Header.Time}   ·   {percent}%", Color.Gold, 0);
		}
		playback.Apply(replayTurn++, session);
		ZXColonySurvival.Tick();
		DXGame.Current.Paused = session.Paused || pendingMayors != 0;
		if (ZXColonySurvival.Defeated) throw new InvalidDataException("The saved match ended before its checkpoint.");
		return DXGame.Current.Paused ? NetworkStepResult.Hold : NetworkStepResult.Advance;
	}
}
