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
		turnBase = resume?.Header.Turns ?? 0;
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
	private static CoopSave.Info DescribeWorld(bool automatic, out CoopCheckpoint proof)
	{
		DXSimulationRandom.Enter();
		try { proof = CaptureState(false); }
		finally { DXSimulationRandom.Exit(); }
		var level = ZXLevelState.GetInstance();
		return new CoopSave.Info {
			Setup = ZXParty.Setup, Owners = ZXParty.Resume?.Header.Owners ?? ZXParty.SteamRoster(),
			Colors = ZXParty.Colors, Turns = WorldTurn, Utc = DateTime.UtcNow,
			Automatic = automatic, Day = level.ColonyDays, Hour = level.ColonyHourOfDay
		};
	}

	internal static CoopSave WorldForRecovery()
	{
		var info = DescribeWorld(true, out var proof);
		return CoopSave.Decode(CoopSave.Encode(info, proof, journal), ZXParty.SteamRoster());
	}

	private static string Save(bool automatic, out bool success)
	{
		success = false;
		if (!CanSave || !automatic && (ZXParty.Recovering || rebuildPending)) return "Wait until all colonies are ready to save.";
		try
		{
			var info = DescribeWorld(automatic, out var proof);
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
				// For a confirmed desync the host may itself have been the
				// outlier. Trust only unanimous proof of a clean replay; never
				// relax the checkpoint of a user save or a normal reconnection.
				if (!ZXParty.ReplayingDrift)
					throw new InvalidDataException("The saved world could not be reproduced. No new orders were accepted.");
			}
			playback.Dispose();
			playback = null;
			DXGame.Current.RestoringNetwork = false;
			DXGame.Current.Paused = true;
			waiting.Restart();
			using var presentation = DXSimulationRandom.Presentation();
			RestoreView();
			DXLog.Write($"Multiplayer history replayed to turn {replayTurn}. Awaiting peer verification.");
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
		FinishTurn();
		if (ZXColonySurvival.Defeated) throw new InvalidDataException("The saved match ended before its checkpoint.");
		return DXGame.Current.Paused ? NetworkStepResult.Hold : NetworkStepResult.Advance;
	}
}
