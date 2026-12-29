#if COLONY_CHECK
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading.Tasks;
using DXVision;
using ZX;
using ZX.Behaviours;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GameSystems;
using Survival = ZXColonySurvival;

internal static partial class ZXParty
{
	internal static readonly bool Returning = Environment.GetEnvironmentVariable("TAB_CHECK_RETURN") == "1";
	internal static int CheckEpoch => epoch;
	private static volatile int checkedOut;
	private static Task<PipeStream> returnLink;
	private static string checkPipe;
	private static int gone;
	private static int aligned;
	internal static bool Aligned => System.Threading.Volatile.Read(ref aligned) == PlayerCount - 1;
	internal static void SignalReady() => links[0].Write(-2);

	internal static void DropGuest()
	{
		links[0].Write(-1);
		links[0].Flush();
		Environment.Exit(23);
	}

	private static void ServiceCheck()
	{
		long now = Clock.ElapsedMilliseconds;
		if (checkedOut > 0 && returnLink == null)
		{
			gone = checkedOut;
			if (gone != PlayerCount - 1 || !IsHost) throw new InvalidDataException("Unexpected guest drop");
			var original = Players[gone];
			var outsider = CheckId(25);
			Members[gone] = outsider;
			CheckReturningMembers(CheckCount, now);
			if (Link(outsider) != -1 || Players[gone] != original || !access || !Recovering || absent != 1 << gone)
				throw new InvalidDataException("A different Steam account took a reserved colony");
			var saves = CoopSave.Find(SaveDirectory, SteamRoster());
			if (saves.Count == 0 || !saves[0].Automatic || CoopSave.Open(saves[0].Path, SteamRoster()).Header.Turns != ZXCoop.WorldTurn)
				throw new InvalidDataException("Missing departure autosave at the last committed turn");
			checkedOut = 0;
			var server = new NamedPipeServerStream(checkPipe + gone + "-return", PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
			returnLink = Task.Run(async () => { await server.WaitForConnectionAsync(); return (PipeStream)server; });
		}
		if (returnLink?.IsCompleted == true)
		{
			Members[gone] = CheckId(gone);
			// The returning player's lobby enumeration order changed.
			(Members[0], Members[gone]) = (Members[gone], Members[0]);
			Listen((byte)gone, returnLink.GetAwaiter().GetResult());
			returnLink = null;
			CheckReturningMembers(CheckCount, now);
			if (absent != 0 || Link(CheckId(gone)) != gone) throw new InvalidDataException("Returning player lost their original colony");
		}
		PumpRecovery(now);
		ProbeLinks(now);
	}
}

internal static partial class ZXCoop
{
	private static readonly string scenario = Environment.GetEnvironmentVariable("TAB_CHECK_SCENARIO");
	private static readonly string localLevel = Environment.GetEnvironmentVariable("TAB_CHECK_LEVEL");
	private static int observedEpoch = -1, lastChecked = -1;
	private static bool compared, tampered, sentPing, checkedPing, requestedFrame;
	private static readonly int endAt = int.Parse(Environment.GetEnvironmentVariable("TAB_CHECK_TURNS") ?? "270");
	private static int originalStock, guardInterrupted, pausedAt;
	private static ulong originalId;
	private static CommandCenter ruined;
	private static HumanArmyUnit guard;
	private static double tickSum;
	private static long tickCount;

	private static void CreateLevel()
	{
		var file = new ZXModFileCustomLevel { ProjectName = "Frontier Crossing", ProjectAuthorName = "Co-op checks" };
		var extension = (ZXLevelExtension)file.Level.Extension;
		extension.LevelType = ZXTypeOfLevel.Exterior;
		extension.ForceRandomGeneration = scenario == "random-level";
		extension.MapDrawer.ThemeType = ZXMapThemeType.BR;
		if (scenario == "blocked") file.Level.CreateEntity(ZXProjectEntityTemplates.AssetGroup31.GetClip220(), new Point(156, 126));
		file.Level.CreateEntity(ZXProjectEntityTemplates.AssetGroup13.GetEntityTemplate565(), new Point(122, 126));
		ZXGame.GetInstance().Editor_OnLevelSaving(file.Level);
		file.DoAction826(localLevel);
	}

	private static void SaveScreen(string name)
	{
		DXGame.Current.InvokeOnFinishFrame(() =>
		{
			using var frame = DXGame.Current.CaptureScreen();
			frame.Save(Path.Combine(ZXGame.GetText542(), name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
		});
	}

	private static void Keys(DXKeys key)
	{
		var level = ZXSystem_GameLevel.GetInstance();
		if (!level.OnKeyDown(key) || !level.OnKeyUp(key)) throw new InvalidDataException("Unclaimed HUD key: " + key);
	}

	private static void StartOfScenario(PointF[] expected)
	{
		var level = DXLevel.Current;
		var area = level.PlayableArea;
		var centers = Enumerable.Range(0, PlayerCount).Select(i => Survival.Center((byte)i)).ToArray();
		if (scenario == "preview") CheckOpeningSight(centers[ZXColonies.Local]);
		if (centers.Any(c => c == null) || centers.Select(c => c.ID).Distinct().Count() != PlayerCount)
			throw new InvalidDataException("Missing one of the independent Command Centers");
		foreach (var center in centers)
		{
			var point = DXWorldGrid.ScenePointFromWorldCell(center.Cell);
			var pin = new PointF((point.X - area.X) / area.Width, (point.Y - area.Y) / area.Height);
			if (expected != null && pin.Distance2To(expected[center.Colony]) > .000001f)
				throw new InvalidDataException("Lobby start differs from the world for seat " + center.Colony);
			if (!checkMap.IsWorkshop && checkMap.Spawn == CoopSpawn.Clustered &&
				centers.Any(other => other != center && other.Cell.Distance2To(center.Cell) is < 350 or > 820))
				throw new InvalidDataException("Cluster starts overlap or are too far apart");
			if (!checkMap.IsWorkshop && DXGame.Current.EntitiesOfType<HumanArmyUnit>().Count(u => u.Colony == center.Colony) != 5)
				throw new InvalidDataException("Incomplete starting army");
			if (center.Colony == ZXColonies.Local) continue;
			center.GetSelectable().Selected = true;
			if (center.GetSelectable().Selected) throw new InvalidDataException("Controlled another player's Command Center");
		}
		Record("Opening: " + string.Join(" ", centers.Select(c => $"{c.Colony}:{c.Cell}")) + $", {CaptureCheckpoint().Digest:X16}");
	}

	private static PointF[] previewStarts;
	private static bool ScenarioInputs()
	{
		int epoch = ZXParty.CheckEpoch;
		int turn = WorldTurn;
		if (session.Turn == 0 && (session.CanIssueOrders || DXGame.Current.InputEnabled || Queue(new CoopLockstep.Order { Action = CoopLockstep.Kind.Pause, Value = 1 })))
			throw new InvalidDataException("Input admitted during a new or restoring opening barrier");
		if (epoch != observedEpoch)
		{
			observedEpoch = epoch;
			lastChecked = -1;
			if (epoch == 0) StartOfScenario(previewStarts);
			else Record($"Opening epoch {epoch} at {turn}, replay base {turnBase}, hash {CaptureState(false).Digest:X16}");
		}
		if (scenario == "recovery" && epoch == 0 && turn == 35)
		{
			// Hold all clients at an identical boundary for a reversible repair.
			// Only the last guest has corrupt stock and a damaged center.
			if (!compared)
			{
				compared = true;
				originalStock = Gold(0);
				if (ZXColonies.Local == PlayerCount - 1)
				{
					ZXLevelState.GetInstance().TradeStock(0, ZXColonyLedger.Resource.Gold)--;
					Survival.Center(0).GetLife().Life -= 3;
				}
				if (!ZXParty.IsHost) ZXParty.SignalReady();
			}
			if (ZXParty.IsHost && ZXParty.Aligned) ZXParty.RequestSync(false);
			return false;
		}
		if (lastChecked == turn) return true;
		lastChecked = turn;
		workshop?.CheckTurn(turn);
		if (turn == 12 && scenario == "audio") CheckAudio();
		if (turn == 12 && scenario == "alerts") CheckAlerts();
		if (scenario == "power") CheckPower(turn);
		if (scenario is "population" or "clearance") CheckPopulation(turn);
		if (scenario == "safety") CheckSafety(turn);
		if (scenario == "rolling") CheckRolling(turn);
		if (scenario == "paused") CheckPaused(turn);
		if (scenario == "horde") CheckHorde(turn);
		if (scenario == "placement") CheckPlacement(turn);
		if (scenario == "overlap" && turn % 5 == 2)
		{
			using var view = DXSimulationRandom.Presentation();
			DXScene.Current.SetCameraCenter(DXWorldGrid.ScenePointFromWorldCell(Survival.Center((byte)((turn / 5) % PlayerCount)).Cell), 25f);
		}
		if (turn == 12 && scenario == "crash")
			throw new InvalidOperationException("Check crash during co-op play", new ArgumentException("Check inner exception"));
		if (turn == 1 || session.Turn == 1)
		{
			if (!DXGame.Current.InputEnabled || !session.CanIssueOrders) throw new InvalidDataException("Order barrier stayed closed");
			if (ZXParty.LocalSeat != byte.Parse(Environment.GetEnvironmentVariable("TAB_CHECK_SEAT"))) throw new InvalidDataException("Reassigned colony");
		}
		// Authored prompts hold simulation time while order frames continue.
		int played = workshop == null ? turn : DXGame.Current.IAIterationInt;
		if (played == 8 && scenario is "recovery" or "rejoin" or "manual")
		{
			var center = Survival.Center(ZXColonies.Local);
			using var presentation = DXSimulationRandom.Presentation();
			SelectCenter(center);
			var tent = Build.GetBuild(typeof(TentHouse));
			Submit(tent, Site(tent, center));
			ZXLevelState.GetInstance().GetArray2()[0].Add(center);
		}
		if (scenario == "recovery")
		{
			if (turn == 40 && (epoch != 1 || turnBase != 0 || Gold(0) != originalStock || !Survival.Center(0).GetLife().HasFullLife))
				throw new InvalidDataException("A recoverable resource or health mismatch reloaded or survived the repair");
			if (turn == 65 && ZXColonies.Local == PlayerCount - 1 && !tampered)
			{
				// A genuine, unannounced divergence in a non-patchable column.
				tampered = true;
				DXRandom.Global.Next();
				Survival.Center(0).GetLife().Life -= 25;
				Record("Injected world RNG and Command Center health divergence");
			}
		}
		if (scenario == "rejoin" && turn >= 58 && epoch == 0 && ZXColonies.Local == PlayerCount - 1)
		{
			Record("Departing; fresh process must reclaim this Steam seat");
			ZXParty.DropGuest();
		}
		if (scenario == "manual" && played == 60 && ZXColonies.Local == 1 && epoch == 0)
		{
			using var ui = DXSimulationRandom.Presentation();
			DXInputState.Current.Keys.Add(DXKeys.Control);
			DXInputState.Current.Keys.Add(DXKeys.Shift);
			Keys(DXKeys.R);
			DXInputState.Current.Keys.Clear();
		}
		if (scenario == "rescue") RescueInputs(turn);
		if (scenario == "hud") HudInputs(turn);
		if (scenario == "dense" && turn > 30) { tickSum += TickMs; tickCount++; }
		if (played >= endAt && workshop?.Waiting != true)
		{
			workshop?.CheckResult();
			if (scenario is "rejoin" or "recovery" or "manual")
			{
				if (epoch != (scenario == "recovery" ? 2 : 1) || turnBase == 0 || !ZXParty.Resume.Header.Setup.SameMap(checkMap) ||
					DXGame.Current.EntitiesOfType<TentHouse>().Select(t => t.Colony).Distinct().Count() != PlayerCount)
					throw new InvalidDataException("Failed to reconstruct full history or all players’ buildings");
				if (!ZXParty.Returning && !ZXLevelState.GetInstance().GetArray2()[0].Contains(Survival.Center(ZXColonies.Local)))
					throw new InvalidDataException("Local control group lost during rebuild");
				if (ZXParty.IsHost && !WorldForRecovery().Proof.Matches(CaptureState(false))) throw new InvalidDataException("Post-recovery save changed committed state");
			}
			if (scenario == "recovery" && (ZXParty.IsHost || ZXColonies.Local == PlayerCount - 1))
			{
				var report = File.ReadAllText(Path.Combine(ZXGame.GetText542(), "CoopDesync.txt"));
				var id = $"id={Survival.Center(0).ID:X16}";
				if (!report.Contains("First differing actor") || !report.Contains("]: Health") ||
					!report.Contains(id) || !File.ReadAllText(DXLog.MatchFile).Contains(id))
					throw new InvalidDataException("Did not retain the differing actor and field across the replay");
				Record("Recovered exact health mismatch for " + id + " in both reports");
			}
			if (scenario == "overlap")
			{
				bool reference = Environment.GetEnvironmentVariable("TAB_CHECK_REFERENCE") == "1";
				if ((DXPhysicWorld.OverlappedSteps != 0) != (!reference && Environment.ProcessorCount > 1))
					throw new InvalidDataException("Incorrect renderer/solver overlap path");
				Record($"Overlapped {DXPhysicWorld.OverlappedSteps} native steps with scene culling; serial reference: {reference}");
			}
			if (scenario == "rescue" && (!Survival.Alive(0) || Survival.RescueState(0) == 0)) throw new InvalidDataException("No successful rescue");
			if (scenario == "hud" && (!checkedPing || !requestedFrame)) throw new InvalidDataException("No remote ping or HUD frame");
			if (scenario == "dense")
			{
				double ms = 1000.0 / Stopwatch.Frequency;
				Record($"{DXGame.Current.EntitiesOfType<Zombie>().Count()} infected; {tickSum / tickCount:F3} ms/tick (sampled); " +
					$"idle {Zombie.IdleDecisions}, skipped {Zombie.SkippedDecisions} decisions / {Zombie.SkippedMovement} movement; " +
					$"watch {DXWorldGrid.WatchQueries}, empty {DXWorldGrid.EmptyWatchQueries}; bodies {DXPhysicWorld.BodyVisits}, prepared {DXPhysicWorld.BodiesPrepared}, moved {DXPhysicWorld.BodiesMoved}; " +
					$"prepare {DXPhysicWorld.PrepareTicks * ms:F1}, step {DXPhysicWorld.StepTicks * ms:F1}, publish {DXPhysicWorld.PublishTicks * ms:F1} ms");
			}
			var proof = CaptureCheckpoint();
			Record($"{scenario}: {turn} turns, {DXGame.Current.IAIterationInt} ticks, {DXPhysicWorld.Iteration} physics, hash {proof.Digest:X16}");
			FinishCheck(null, proof);
		}
		return true;
	}

	private static void HudInputs(int turn)
	{
		using var ui = DXSimulationRandom.Presentation();
		if (turn == 15) Keys(DXKeys.F8);
		if (turn == 50 && ZXColonies.Local == 0) TogglePause();
		if (turn == 65 && ZXColonies.Local == PlayerCount - 1)
		{
			if (!session.Paused) throw new InvalidDataException("Ping test not paused");
			var level = ZXSystem_GameLevel.GetInstance();
			var map = level.CheckMinimap;
			DXInputState.Current.Keys.Add(DXKeys.Menu);
			DXMouseState.Current.Position = Point.Round(map.ObjectPointToPixelPoint(map.InnerArea.GetCenter()));
			if (!level.OnMouseDown(DXMouseState.TButton.Left) || !ZXCoopSignals.Captured) throw new InvalidDataException("Alt+click did not capture minimap input");
			DXInputState.Current.Keys.Clear();
			sentPing = true;
		}
		if (turn == 85)
		{
			var level = ZXSystem_GameLevel.GetInstance();
			level.NewCameraCenter = null;
			Keys(DXKeys.F9);
			checkedPing = level.NewCameraCenter.HasValue;
			if (!checkedPing) throw new InvalidDataException(sentPing ? "Lost local callout" : "No teammate ping on F9");
			requestedFrame = true;
			SaveScreen("Telemetry");
		}
		if (turn == 94 && ZXColonies.Local == 0) TogglePause();
		if (turn == 125) SaveScreen("Playing");
	}

	private static void RescueInputs(int turn)
	{
		if (turn == 3)
		{
			ruined = Survival.Center(0);
			originalId = ruined.ID;
			originalStock = Gold(0);
			guard = DXGame.Current.EntitiesOfType<HumanArmyUnit>().First(u => u.Colony == 1);
			ruined.AddComponent<CInfected>().ZombiesRaised = true;
		}
		if (turn == 12)
		{
			if (Survival.Alive(0) || Survival.Status(0) != Survival.Rescue.SendGuard) throw new InvalidDataException("Unattended ruin: " + Survival.Status(0));
			guard.Body.TeleportTo(ruined.Cell.Add(-5, 0));
		}
		if (turn == 30)
		{
			if (Survival.Progress(0) == 0) throw new InvalidDataException("Ally did not start repair: " + Survival.Status(0));
			guard.Body.TeleportTo(ruined.Cell);
		}
		if (turn == 32)
		{
			if (Survival.Status(0) != Survival.Rescue.ClearSite) throw new InvalidDataException("Rescue would entomb the guard");
			guard.Body.TeleportTo(ruined.Cell.Add(-9, 0));
		}
		if (turn == 45)
		{
			if (Survival.Progress(0) != 0 || Survival.Status(0) != Survival.Rescue.SendGuard) throw new InvalidDataException("Leaving the site did not reset progress");
			guard.Body.TeleportTo(ruined.Cell.Add(-5, 0));
			guardInterrupted = DXGame.Current.IAIterationInt;
		}
		if (turn == 65 && ZXColonies.Local == 0) TogglePause();
		if (turn == 82) pausedAt = Survival.Progress(0);
		if (turn == 100)
		{
			if (pausedAt <= 0 || pausedAt != Survival.Progress(0)) throw new InvalidDataException("Paused repair advanced");
			if (ZXColonies.Local == 0) TogglePause();
		}
		if (guardInterrupted != 0 && DXGame.Current.IAIterationInt - guardInterrupted < Survival.RepairTicks && Survival.Alive(0))
			throw new InvalidDataException("Rescue completed early");
		if (turn == 350)
		{
			if (Survival.Center(0)?.ID != originalId || ruined.Colony != 0 || !ruined.GetLife().HasFullLife || !ruined.GetSelectable().Enabled ||
				ruined.Infected || ruined.Body == null || Gold(0) != originalStock) throw new InvalidDataException($"Rescue did not restore the original center: {Survival.Status(0)}, gold {Gold(0)} / {originalStock}");
			if (ZXColonies.Local == 0)
			{
				using var ui = DXSimulationRandom.Presentation();
				SelectCenter(ruined);
				var wall = Build.GetBuild(typeof(WallWood));
				Submit(wall, Site(wall, ruined));
			}
		}
		if (turn == 375 && !DXGame.Current.EntitiesOfType<WallWood>().Any(w => w.Colony == 0)) throw new InvalidDataException("Revived owner could not build");
	}
}
#endif
