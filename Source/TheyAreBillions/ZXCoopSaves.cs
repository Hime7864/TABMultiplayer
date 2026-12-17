using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using DXVision;
using ZX;
using NetworkStepResult = DXVision.DXGame.NetworkStepResult;

internal static partial class ZXCoop
{
	private static CoopJournal journal;
	private static CoopSave.Playback playback;
	private static int replayTurn, replayPercent;
	private static bool recoveryAttempted;
	private static PeriodicSave pendingSave;
	private static Task periodicWrite;
	private static int nextSaveTick, lastSavePoll;
	private static string periodicDirectory;
	internal static bool Restoring => playback != null;

	private static int SaveDelay(bool first)
	{
#if COLONY_CHECK
		if (scenario == "rolling") return 60;
#endif
		return DXGame.IAUpdatesPerSecond * (first ? 25 : 180);
	}

	private static void PrepareHistory()
	{
		var resume = ZXParty.Resume;
		turnBase = resume?.Header.Turns ?? 0;
		journal = ZXParty.IsHost ? new CoopJournal(resume) : null;
		if (!Active)
			nextSaveTick = (resume == null ? 0 : (int)resume.Proof[CoopCheckpoint.Part.Tick]) + SaveDelay(true);
		lastSavePoll = -1;
		playback = resume == null ? null : new CoopSave.Playback(resume);
		replayTurn = 0;
		replayPercent = -1;
		recoveryAttempted = false;
	}

	private static void ClearHistory(bool rebuilding = false)
	{
		if (rebuilding) KeepVerifiedSave();
		else
		{
			pendingSave = null;
			periodicDirectory = null;
		}
		// An already published prefix is independent of the world. Keep the
		// single writer gate across matches instead of waiting on the UI thread.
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
		return DescribeWorld(automatic);
	}

	private static CoopSave.Info DescribeWorld(bool automatic)
	{
		var level = ZXLevelState.GetInstance();
		return new CoopSave.Info {
			Setup = ZXParty.Setup, Owners = ZXParty.Resume?.Header.Owners ?? ZXParty.SteamRoster(),
			Colors = ZXParty.Colors, Turns = WorldTurn, Utc = DateTime.UtcNow,
			Automatic = automatic, Day = level.ColonyDays, Hour = level.ColonyHourOfDay
		};
	}

	// The worker receives only the immutable setup, committed bytes and metadata
	// from one boundary. It never reads a stream, party or live world.
	private sealed class PeriodicSave
	{
		internal readonly CoopCheckpoint Proof;
		private readonly CoopSave.Info info;
		private readonly ArraySegment<byte> history;
		internal bool Confirmed;

		internal PeriodicSave(CoopSave.Info info, CoopCheckpoint proof)
		{
			this.info = info;
			Proof = proof;
			history = journal.History;
		}

		internal Task Store(string directory) =>
			Task.Run(() => CoopSave.StorePeriodic(directory, info, Proof, history));
	}

	// Called before another checkpoint can supersede the last proof, and
	// before a rebuild drops the old journal. A reopened input window must
	// not certify a pending candidate from its predecessor.
	private static void KeepVerifiedSave()
	{
		if (pendingSave == null || pendingSave.Confirmed) return;
		if (journal.Verified == pendingSave.Proof) pendingSave.Confirmed = true;
		else pendingSave = null;
	}

	private static CoopCheckpoint CaptureSaveCheckpoint()
	{
		var proof = CaptureCheckpoint();
		if (journal == null) return proof;
		KeepVerifiedSave();
		// The opening proof additionally hashes the command catalog and cannot
		// verify a normal replay. Sample *before* this frame's orders commit.
		if (session.Turn != 0 && pendingSave == null && DXGame.Current.IAIterationInt >= nextSaveTick &&
			!DXGame.Current.Paused && CanSave)
			pendingSave = new PeriodicSave(DescribeWorld(true), proof);
		return proof;
	}

	private static void PumpPeriodicSave()
	{
		if (periodicWrite != null)
		{
			if (!periodicWrite.IsCompleted) return;
			if (periodicWrite.IsFaulted) DXLog.Write("Multiplayer recovery save failed: " + periodicWrite.Exception.GetBaseException());
			periodicWrite = null;
		}
		if (journal == null) return;
		if (pendingSave == null)
		{
			if (PlayerCount != 1 || DXGame.Current.IAIterationInt < nextSaveTick) return;
		}
		else if (!pendingSave.Confirmed && journal.Verified != pendingSave.Proof) return;
		if (lastSavePoll == WorldTurn) return;
		lastSavePoll = WorldTurn;
		if (!CanSave || rebuildPending || ZXParty.LinkInterrupted || DXGame.Current.Paused || MissingLink >= 0) return;

		if (pendingSave == null)
		{
			// Solo lockstep deliberately has no network proof. Scan once, only
			// when due, after the preceding tick's AI, physics and finish queue.
			var info = DescribeWorld(true, out var proof);
			journal.Verified = proof;
			pendingSave = new PeriodicSave(info, proof);
		}
		nextSaveTick = (int)pendingSave.Proof[CoopCheckpoint.Part.Tick] + SaveDelay(false);
		try { periodicWrite = pendingSave.Store(periodicDirectory ??= ZXParty.SaveDirectory); }
		catch (Exception ex) when (CoopSave.FileError(ex)) { DXLog.Write("Multiplayer recovery save failed: " + ex); }
		pendingSave = null;
	}

	internal static CoopSave WorldForRecovery()
	{
#if COLONY_CHECK
		if (rollingResume != null)
		{
			string path = rollingResume;
			rollingResume = null;
			return CoopSave.Open(path, ZXParty.SteamRoster());
		}
#endif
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
