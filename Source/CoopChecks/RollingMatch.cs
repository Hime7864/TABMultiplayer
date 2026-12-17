#if COLONY_CHECK
using System;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using ZX.Commands;
using ZX.Entities;

internal static partial class ZXParty
{
	internal static void ReplayRollingSave()
	{
		RequestSync(false, true);
		// With peers, the normal Held/History/Stored handshake sends the file
		// through the real transfer path. Solo has no peer to acknowledge it.
		if (PlayerCount != 1) return;
		syncWorld = ZXCoop.WorldForRecovery();
		FinishRecovery(1);
	}
}

internal static partial class ZXCoop
{
	private static DateTime rollingStarted;
	private static string rollingResume;
	private static int rollingTurn, rollingPauseTick;

	private static CoopSave.Info[] RollingFiles() => CoopSave.Find(ZXParty.SaveDirectory, ZXParty.SteamRoster())
		.Where(info => info.Utc >= rollingStarted && info.Automatic).OrderBy(info => info.Turns).ToArray();

	private static void CheckRolling(int turn)
	{
		bool extended = endAt >= 560;
		if (ZXParty.CheckEpoch == 0)
		{
			if (turn == 0) rollingStarted = DateTime.UtcNow;
			if (turn == 8)
			{
				var center = ZXColonySurvival.Center(ZXColonies.Local);
				using var presentation = DXSimulationRandom.Presentation();
				SelectCenter(center);
				var tent = Build.GetBuild(typeof(TentHouse));
				Submit(tent, Site(tent, center));
			}
			// Keep appending orders after the sampled prefix, including on the
			// far side of a checkpoint in the same batched frame.
			if (ZXParty.IsHost && turn > 0 && turn % 90 == 0) Repair();
			if (extended)
			{
				if (ZXParty.IsHost && (turn == 108 || turn == 230)) TogglePause();
				if (turn == 135) rollingPauseTick = DXGame.Current.IAIterationInt;
				if (turn == 225 && (!session.Paused || DXGame.Current.IAIterationInt != rollingPauseTick ||
					ZXParty.IsHost && RollingFiles().Any(file => file.Turns >= 135)))
					throw new InvalidDataException("Paused command frames advanced the simulation or published a duplicate recovery save");
			}
			if (ZXParty.IsHost && turn >= endAt - 55 && turn < endAt - 15 && periodicWrite?.IsCompleted != false)
			{
				var files = RollingFiles();
				if (files.Length < 2 || files.Length > CoopSave.RecoverySlots ||
					extended && (files.Length != CoopSave.RecoverySlots || files[0].Turns <= 108))
					throw new InvalidDataException("Missing or unbounded rolling recovery slots");
				var owners = ZXParty.SteamRoster();
				ulong priorTick = 0;
				foreach (var file in files)
				{
					var save = CoopSave.Open(file.Path, owners);
					ulong tick = save.Proof[CoopCheckpoint.Part.Tick];
					if (tick <= priorTick || save.Header.Turns >= turn || save.History.Count == 0 ||
						!save.Header.Owners.SequenceEqual(owners) || !save.Header.Setup.SameMap(checkMap) || save.Header.Colors != ZXParty.Colors)
						throw new InvalidDataException("Rolling save lost its committed commands, roster, map or checkpoint");
					priorTick = tick;
				}
				rollingTurn = files[0].Turns;
				rollingResume = files[0].Path;
				Record($"Rolling saves: {string.Join(", ", files.Select(f => f.Turns))}; replaying the oldest from disk");
				ZXParty.ReplayRollingSave();
			}
		}
		else if (session.Turn == 0)
		{
			if (ZXParty.Resume == null || !ZXParty.Resume.Header.Automatic || turnBase != turn ||
				ZXParty.IsHost && turnBase != rollingTurn || !ZXParty.Resume.Proof.Matches(CaptureState(false)))
				throw new InvalidDataException("The persisted recovery checkpoint did not reproduce");
			Record($"Reproduced rolling save at turn {turn}, tick {DXGame.Current.IAIterationInt}");
		}
		if (turn != endAt) return;
		if (ZXParty.CheckEpoch != 1 || turnBase == 0 || !session.CanIssueOrders ||
			DXGame.Current.EntitiesOfType<TentHouse>().Select(t => t.Colony).Distinct().Count() != PlayerCount)
			throw new InvalidDataException("Rolling replay failed to resume all colonies' committed buildings and order window");
		if (!ZXParty.IsHost && RollingFiles().Length != 0) throw new InvalidDataException("Guest wrote a recovery save");
	}
}
#endif
