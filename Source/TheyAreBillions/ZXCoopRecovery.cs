using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using DXVision;
using ZX;
using ZX.Components;
using ZX.Entities;
using Part = CoopCheckpoint.Part;
using Resource = ZXColonyLedger.Resource;

internal static partial class ZXCoop
{
	private static bool rebuildPending, reported;
	private static int turnBase;
	private static RectangleF? priorView;
	private static ulong[][] priorGroups;
	internal static int LeadTicks => PlayerCount == 1 ? 0 : session.Lead;
	internal static double TickMs => DXGame.Current.NetworkStepMs;
	internal static int MissingLink => Started && !Restoring && waiting.ElapsedMilliseconds >= 100 ? session.MissingLink : -1;
	internal static string WaitingFor => ZXParty.WaitingFor(MissingLink);
	internal static string RecoveryStatus => ZXParty.RecoveryStatus;
	internal static int WorldTurn => turnBase + (session?.ElapsedTurns ?? 0);
	internal static bool Rebuilding => rebuildPending;
	// Every PC stops on the same final turn. Nothing is left to synchronize.
	internal static bool MatchOver => Started && (ZXColonySurvival.Defeated || ZXLevelState.GetInstance().EndStatus != 0);
	internal static bool CanRecover => Started && !Restoring && !leaving && failure == null && session.Turn > 0 && !MatchOver;

	internal static void SuspendMatch(bool departure)
	{
		if (!Active) return;
		if (session.Desynced && !reported) RecordDesync();
		if (departure) SaveOnDeparture();
		DXGame.Current.Paused = true;
		DXGame.Current.ResetInput();
		ZXCoopSignals.Reset();
	}

	internal static byte[] RepairOffer()
	{
		DXSimulationRandom.Enter();
		try
		{
			var offer = new CoopRecovery(WorldTurn, session.Paused, CaptureState(false), PlayerCount);
			var state = ZXLevelState.GetInstance();
			for (int i = 0; i < offer.Stock.Length; ++i)
				offer.Stock[i] = state.TradeStock((byte)(i / CoopRecovery.Resources), (Resource)(i % CoopRecovery.Resources));
			foreach (var item in DXGame.Current.Entities)
			{
				if (item is not CommandableEntity { Team: ZXTeamType.Player } actor || actor.Disposed) continue;
				var life = actor.GetLife();
				if (life == null || life.HasFullLife || !life.IsAlive || life.Life <= 0) continue;
				if (offer.Injuries.Count == CoopRecovery.MaxInjuries) return null;
				offer.Injuries.Add(actor.ID, life.Life);
			}
			return offer.Encode();
		}
		finally { DXSimulationRandom.Exit(); }
	}

	internal static bool RepairInPlace(CoopRecovery host)
	{
		if (!CanRecover) return false;
		DXSimulationRandom.Enter();
		try
		{
			var local = CaptureState(false);
			if (!host.SameWorld(WorldTurn, session.Paused, local)) return false;
			if (host.Proof.Matches(local)) return true;
			var state = ZXLevelState.GetInstance();
			var edits = new List<(CLife Life, int Old, int Value)>();
			if (local[Part.Health] != host.Proof[Part.Health])
			{
				int found = 0;
				foreach (var item in DXGame.Current.Entities)
				{
					if (item is not CommandableEntity { Team: ZXTeamType.Player } actor || actor.Disposed) continue;
					var life = actor.GetLife();
					if (life == null || !life.IsAlive || life.Life <= 0 || life.DeathProccessed) continue;
					int max = actor.GetParams().Life;
					if (host.Injuries.TryGetValue(actor.ID, out int hp)) found++;
					else hp = max;
					if (hp <= 0 || hp > max) return false;
					if (life.Life != hp) edits.Add((life, life.Life, hp));
				}
				if (found != host.Injuries.Count) return false;
			}
			// A failed attempt must leave a valid world for the subsequent replay.
			// Swap stock rather than invoking production (which can sell excess).
			void SwapStock()
			{
				for (int i = 0; i < host.Stock.Length; ++i)
				{
					ref int value = ref state.TradeStock((byte)(i / CoopRecovery.Resources), (Resource)(i % CoopRecovery.Resources));
					int old = value;
					value = host.Stock[i];
					host.Stock[i] = old;
				}
			}
			SwapStock();
			foreach (var edit in edits) edit.Life.Life = edit.Value;
			if (host.Proof.Matches(CaptureState(false)))
			{
				DXLog.Write("Multiplayer: repaired live colony state at turn " + WorldTurn);
				return true;
			}
			SwapStock();
			foreach (var edit in edits) edit.Life.Life = edit.Old;
			return false;
		}
		finally { DXSimulationRandom.Exit(); }
	}

	internal static void ResumeVerifiedWorld(bool rebuild)
	{
		if (!Active) return; // A rejoining process starts from the title screen.
		DXGame.Current.InputEnabled = false;
		ZXColonyLedger.Reset();
		if (rebuild)
		{
			rebuildPending = true;
			return;
		}
		DXLog.Write("Multiplayer: opening a verified input window at turn " + WorldTurn);
		// A local choice may have been clicked but not sealed. Recreate its
		// window from the same live election once orders unlock.
		CloseElectionWindow();
		workshop?.CloseWindow();
		session.Reopen();
		recoveryAttempted = reported = false;
		waiting.Restart();
		DXGame.Current.NotifyNetworkInput();
	}

	private static void RebuildWorld()
	{
		rebuildPending = false;
		priorView = DXScene.Current.CameraArea;
		var groups = ZXLevelState.GetInstance().GetArray2();
		priorGroups = new ulong[groups.Length][];
		for (int i = 0; i < groups.Length; i++)
		{
			var group = groups[i];
			if (group == null || group.Count == 0) continue;
			var ids = new List<ulong>(group.Count);
			foreach (var actor in group)
				if (actor != null && !actor.Disposed) ids.Add(actor.ID);
			priorGroups[i] = ids.ToArray();
		}
		ClearHistory(rebuilding: true);
		ResetElections();
		workshop?.CloseWindow();
		ZXColonySurvival.Reset();
		waiting.Reset();
		Start(ZXParty.Setup);
	}

	private static void RestoreView()
	{
		if (priorView is not RectangleF view) return;
		DXScene.Current.SetCameraCenter(view.GetCenter(), view.Width);
		var groups = ZXLevelState.GetInstance().GetArray2();
		for (int i = 0; i < groups.Length; i++)
		{
			if (priorGroups[i] == null) continue;
			groups[i].Clear();
			foreach (ulong id in priorGroups[i])
				if (DXGame.Current.GetEntityByID(id) is ZXEntity entity && !entity.Disposed &&
					entity.Colony == ZXColonies.Local && entity.Team == ZXTeamType.Player && entity.GetSelectable() != null)
					groups[i].Add(entity);
		}
		priorView = null;
		priorGroups = null;
	}
}
