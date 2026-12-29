#if COLONY_CHECK
// Opt-in integration check: compile game with -p:ColonyCheck=true. Launch 1–4
// isolated profiles with the same TAB_CHECK_PIPE, TAB_CHECK_PLAYERS=1..4 and
// TAB_CHECK_SEAT=0..players-1. TAB_CHECK_COMBAT=1 runs a 10k-tick battle;
// TAB_CHECK_PROGRESSION=1 plays through stone and training from normal starts.
// TAB_CHECK_TRADE=1 checks early paused transfers, stale orders and scoring.
// TAB_CHECK_FAST=1 batches fixed ticks between draws without skipping steps.
// TAB_CHECK_REFERENCE=1 on just one peer compares full serial component and
// physics dispatch against optimized peers at every shared checkpoint.
// TAB_CHECK_LEGACY=1 replays with the routing of saves made before 1.1.7.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using DXVision;
using DXVision.GUI;
using ZX;
using ZX.Behaviours;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GameSystems;
using ZX.GUI;
using Kind = CoopLockstep.Kind;
using Order = CoopLockstep.Order;
using Ledger = ZXColonyLedger;
using Resource = ZXColonyLedger.Resource;

internal static partial class ZXCoop
{
    private static readonly string pipe = Environment.GetEnvironmentVariable("TAB_CHECK_PIPE");
    internal static bool CheckRequested => !string.IsNullOrEmpty(pipe);
    private static CoopSetup checkMap;
    private static bool loggedStage;
    private static int inputTurn = -1;
    private static int initialGold;
    private static int tentCost;
    private static readonly byte firstLoss = byte.Parse(Environment.GetEnvironmentVariable("TAB_CHECK_FIRST") ?? "0");
    private static readonly bool combat = Environment.GetEnvironmentVariable("TAB_CHECK_COMBAT") == "1";
    private static readonly bool progression = Environment.GetEnvironmentVariable("TAB_CHECK_PROGRESSION") == "1";
    private static readonly bool trade = Environment.GetEnvironmentVariable("TAB_CHECK_TRADE") == "1";
    private static int openingAttempts, closeContactSamples, injuredSamples;
    private static int lastTurn;
    private static void Record(string text) => File.AppendAllText(Path.Combine(ZXGame.GetText542(), "match.txt"), text + "\n");
    private static void FinishCheck(string error, CoopCheckpoint final = null)
    {
        if (error == null) error = ZXParty.CompleteCheck(final);
        Record(error == null ? $"PASS: {ZXParty.CheckCount}-player match" : "FAIL: " + error);
        Environment.Exit(error == null ? 0 : 1);
    }

    [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint _controlfp(uint value, uint mask);
    internal static void CheckRounding() => _controlfp(0x100, 0x300);

    internal static void CheckLobby(ZXPartyMenu menu)
    {
        try
        {
            if (checkMap == null) StartCheck();
            if (scenario == "preview" && previewStarts == null)
            {
                ZXParty.PumpCheck();
                if (menu != null && ZXParty.PlayerCount == ZXParty.CheckCount && menu.ExercisePreview(checkMap, SaveScreen))
                    previewStarts = menu.CheckStarts;
                return;
            }
            if (scenario == "benchmark" && previewStarts == null)
            {
                ZXParty.PumpCheck();
                if (menu != null && ZXParty.PlayerCount == ZXParty.CheckCount && menu.ExerciseBenchmark(checkMap, SaveScreen, Record))
                {
                    checkMap = ZXParty.Setup;
                    previewStarts = menu.CheckStarts;
                }
                return;
            }
            if (localLevel != null && previewStarts == null && menu != null && ZXParty.Setup?.Revision == 2)
            {
                ZXParty.PumpCheck();
                if (!menu.ExerciseWorkshopPreview(scenario == "blocked", SaveScreen)) return;
                previewStarts = menu.CheckStarts;
                Record($"Workshop: {checkMap.WorkshopTitle}, verified {(scenario == "blocked" ? "hidden invalid start" : "lobby and enlarged terrain")}, {previewStarts.Length} seats");
                if (scenario == "blocked") { FinishCheck(null); return; }
            }
            ZXParty.StageCheck(checkMap, menu);
            if (localLevel == null && menu?.StagePreviewReady == true && ZXParty.Setup.Revision == 2 && previewStarts == null)
            {
                previewStarts = menu.CheckStarts;
                if (scenario == "hud") SaveScreen("Party");
            }
            if (!loggedStage && (ZXParty.CanStart || ZXParty.State == ZXParty.Phase.Ready) && ZXParty.Setup?.Revision == 2)
            {
                Record($"Staged {ZXParty.PlayerCount} players");
                loggedStage = true;
            }
            if (ZXParty.Playing)
            {
                Record($"Ready: seat {ZXParty.LocalSeat}/{ZXParty.PlayerCount}, seed {checkMap.Seed}, palette {ZXParty.Colors:X8}");
                if (combat && ZXParty.LocalSeat == ZXParty.PlayerCount - 1)
                    System.Threading.Thread.Sleep(3500); // Deliberately delay the last loader.
            }
        }
        catch (Exception ex) { FinishCheck(ex.ToString()); }
    }

    private static void StartCheck()
    {
        bool host = Environment.GetEnvironmentVariable("TAB_CHECK_SEAT") == "0";
        if (firstLoss == 1)
        {
            // Taking the empty guest's initial color must give it a different one.
            var guestColor = ZXParty.ColorFor(1);
            ZXParty.CycleColor(1);
            if (ZXParty.ColorFor(0) != guestColor || ZXParty.ColorFor(1) == guestColor)
                throw new InvalidDataException("Party assigned the same color twice");
        }
        // A partner can have a previous match in this process while the host
        // launches fresh. Reproduce non-empty solver history and a different
        // local graphics profile without touching either player's actual saves.
        if (!host)
        {
            DXBehaviour<BData>.Seed = 13;
            _ = Cliff.GetEntityTemplate522().Entity;
            for (int i = 0; i < 1700; ++i)
                DXPhysicBody.CreateCircle(1f, new PointF(8 + (i % 30) * .74f, 25 + (i / 30) * .75f), .46f, DXBodyType.Dynamic, null);
            for (int i = 0; i < 31; ++i) DXPhysicWorld.Step(DXPhysicWorld.PhysicsIntervalSeconds);
            DXPhysicWorld.Clear();
            ZXGameConfiguration.GetInstance().GrassQuality = DXQuality4Type.VeryLow;
            if (trade) RetainPreviousColony();
        }
        int seed = int.Parse(Environment.GetEnvironmentVariable("TAB_CHECK_SEED") ?? (combat || progression ? "1283213470" : "1045089656"));
        var theme = (ZXMapThemeType)Enum.Parse(typeof(ZXMapThemeType), Environment.GetEnvironmentVariable("TAB_CHECK_THEME") ?? "BR");
        DXGame.Current.ScriptedNetworkInput = true;
        DXGame.Current.BatchNetworkChecks = Environment.GetEnvironmentVariable("TAB_CHECK_FAST") == "1";
        // Leave time to exercise research and training before the first swarm.
        // Combat coverage runs on the normal 100% population preset.
        var spawn = (CoopSpawn)Enum.Parse(typeof(CoopSpawn), Environment.GetEnvironmentVariable("TAB_CHECK_SPAWN") ?? "Even");
        var distribution = (CoopDistribution)Enum.Parse(typeof(CoopDistribution), Environment.GetEnvironmentVariable("TAB_CHECK_DISTRIBUTION") ?? "Normal");
        int size = int.Parse(Environment.GetEnvironmentVariable("TAB_CHECK_SIZE") ?? "0");
        int population = int.Parse(Environment.GetEnvironmentVariable("TAB_CHECK_POPULATION") ?? "3");
        checkMap = progression
            ? new CoopSetup(2, seed, theme, size, daysIndex: 0, populationIndex: 0, spawn: spawn, distribution: distribution)
            : new CoopSetup(2, seed, theme, size, populationIndex: population, spawn: spawn, distribution: distribution,
                legacyRoutes: Environment.GetEnvironmentVariable("TAB_CHECK_LEGACY") == "1");
        if (host && localLevel != null && !File.Exists(localLevel)) CreateLevel();
        ZXParty.ConnectCheck(pipe, new CoopSetup(1, 123, theme));
        if (localLevel != null)
        {
            checkMap = ZXCoopWorkshop.StageLocal(localLevel, 7654321987UL, seed).WithRevision(2);
            var other = checkMap.Encode();
            other[CoopSetup.LegacyWireSize + sizeof(ulong)] ^= 1;
            if (ZXCoopWorkshop.Verify(CoopSetup.Decode(other, 0, other.Length), out _))
                throw new InvalidDataException("Accepted a modified Workshop level");
        }
    }

    private static int Gold(byte seat)
    {
        using var scope = ZXColonies.Use(seat);
        return ZXLevelState.GetInstance().Gold;
    }

    private static ZXCommandTarget Site(Build build, CommandCenter center, bool rotate = false)
    {
        using var scope = ZXColonies.Use(center.Colony);
        var size = build.Entity.CellSize;
        if (rotate) size = new Size(size.Height, size.Width);
        for (int r = 3; r <= 10; r++)
        for (int x = -r; x <= r; x++)
        for (int y = -r; y <= r; y++)
        {
            if (Math.Max(Math.Abs(x), Math.Abs(y)) != r) continue;
            var target = new ZXCommandTarget();
            target.DoAction505(new Rectangle(center.Cell.Add(x,y), size));
            if (ValidPlacement(build, target)) return target;
        }
        throw new InvalidDataException("No site for " + build.EntityType.Name + " at " + center.Cell + ": " + ZXEntity.Text3);
    }

    private static void SelectCenter(CommandCenter center)
    {
        CSelectable.DoAction158();
        center.GetSelectable().Selected = true;
        if (CSelectable.GetEntity6() != center) throw new InvalidDataException("Cannot select own command center");
    }
 
    private static void CombatInputs(int turn)
    {
        var game = DXGame.Current;
        var state = ZXLevelState.GetInstance();
        byte seat = ZXColonies.Local;
        if (turn == 10000)
        {
            var proof = CaptureCheckpoint();
            Record($"Combat: tick {game.IAIterationInt}, physics {DXPhysicWorld.Iteration}, kills {state.NZombiesDead}, " +
                $"close contact samples {closeContactSamples}, injured samples {injuredSamples}, " +
                $"troops left {game.EntitiesOfType<HumanArmyUnit>().Count()}, hash {proof.Digest:X16}");
            if (game.IAIterationInt != turn || DXPhysicWorld.Iteration != 4000 || state.NZombiesDead == 0 ||
                closeContactSamples == 0 || injuredSamples == 0)
                throw new InvalidDataException("Missing simulation steps or combat");
            FinishCheck(null, proof);
            return;
        }
        if (turn == 2178 || turn == 2340 || turn == 5000)
            Record($"Tick {turn}: {state.NZombiesDead} kills, hash {CaptureCheckpoint().Digest:X16}");
        if (turn == 245 && !game.EntitiesOfType<HumanArmyUnit>().Any(u => u.Colony == 1 && u.GetCommandable().GetCurrentCommand() is Chase))
            throw new InvalidDataException("Chase order did not run");
        using var present = DXSimulationRandom.Presentation();
        if (turn % 15 == 0)
        {
            HumanArmyUnit follow = null;
            foreach (var unit in game.EntitiesOfType<HumanArmyUnit>())
            {
                if (unit.Colony == 0 && follow == null) follow = unit;
                if (unit.GetLife().Damage > 0) injuredSamples++;
                if (DXWorldGrid.GetNearestEntityAtCell(unit.Cell, 2, (uint)ZXBodyMask.Zombie) is Zombie z &&
                    z.GetLife().IsAlive && z.Position.Distance2To(unit.Position) <= 4f) closeContactSamples++;
            }
            if (seat == 0 && follow != null)
                DXScene.Current.SetCameraCenter(DXWorldGrid.ScenePointFromWorldPoint(follow.Position), 28f);
        }
        var center = ZXColonySurvival.Center(seat);
        if (turn == 4 || turn == 18 || turn == 33 || turn == 50 || turn == 77 || turn == 1800)
        {
            var build = Build.GetBuild(turn == 50 || turn == 77 ? typeof(WallWood) : typeof(TentHouse));
            SelectCenter(center);
            Submit(build, Site(build, center));
        }
        bool spread = turn == 6 || turn == 98;
        bool chase = turn == 227 && seat == 1;
        bool engage = turn >= 260 && (turn - 260) % 320 == 0;
        if (!spread && !chase && !engage) return;
        var army = game.EntitiesOfType<HumanArmyUnit>().Where(u => u.Colony == seat && u.GetLife().IsAlive).OrderBy(u => u.ID).ToList();
        if (army.Count == 0) return;
        if (spread)
        {
            for (int i = 0; i < army.Count; i++)
            {
                CSelectable.DoAction158();
                army[i].GetSelectable().Selected = true;
                int dx = (i % 2 == 0 ? 1 : -1) * (turn == 6 ? 6 : 9);
                Submit(null, new ZXCommandTarget(center.Position.Add(dx, (i / 2 - 1) * 6)));
            }
            return;
        }
        CSelectable.DoAction158();
        foreach (var unit in army) unit.GetSelectable().Selected = true;
        if (chase)
        {
            // Only the guest has this local hotkey group. It must not change AI destinations.
            state.GetArray2()[0].AddRange(army);
            Submit(ZXCommand.GetCustomCategory<Chase>(), default);
            Record($"Guest ordered {army.Count} spread units to chase from a local control group");
            return;
        }
        // Run the guest through the front line, then keep attack-moving into live groups.
        var origin = army[0].Position;
        var enemy = game.EntitiesOfType<Zombie>().Where(z => z.GetLife().IsAlive && DXWorldGrid.IsCellAvailableAndPlayable(z.Cell))
            .OrderBy(z => z.Position.Distance2To(origin)).ThenBy(z => z.ID).Take(4).LastOrDefault();
        if (enemy == null) return;
        bool charge = turn == 260 && seat == 1;
        Submit(charge ? null : ZXCommand.GetCustomCategory<Attack>(), new ZXCommandTarget(enemy.Position));
        if (turn == 260) Record($"{army.Count} troops: {(charge ? "run" : "attack move")} from {army[0].Cell} to {enemy.Cell}");
    }

    // Only the guest has a previous colony. Keep it alive until the next
    // match is running, then collect it before checking the opening scores.
    private static ZXEntity[] previousColony;
    private static WeakReference previousCenter;

    private static void RetainPreviousColony()
    {
        var menu = ZXGameState.GetInstance();
        try
        {
            ZXGameState.SetInstance(new ZXGameState());
            ZXLevelState.SetInstance(new ZXLevelState());
            previousColony = new[] { typeof(CommandCenter), typeof(Ranger) }.Select(type =>
            {
                var actor = (ZXEntity)DXGame.Current.GetTemplateFromEntityType(type).CreateInstance();
                actor.Team = ZXTeamType.Player;
                actor.CreateSceneObject();
                Ledger.Refresh(actor);
                return actor;
            }).ToArray();
            var score = ZXLevelState.GetInstance().Ledger(0);
            if (score.Army != 1 || score.StructureValue == 0)
                throw new InvalidDataException("Previous colony was not scored");
            previousCenter = new WeakReference(previousColony[0]);
        }
        finally { ZXGameState.SetInstance(menu); }
    }

    private static readonly Queue<(byte From, byte To, Resource Type, int Sent, int Delivered)> receipts = new();
    private static int startingWood, openingScore, soldierPoints, fallenScore;

    private static void ExpectReceipt(byte from, byte to, Resource type, int sent, int delivered)
    {
        if (from != ZXColonies.Local && (sent == 0 || to != ZXColonies.Local)) return;
        if (receipts.Count == 0 || receipts.Dequeue() != (from, to, type, sent, delivered))
            throw new InvalidDataException($"Missing or incorrect trade receipt: {from}->{to} {type} {sent}/{delivered}");
    }

    private static int AssetPoints(ZXEntity entity)
    {
        var cost = ZXResourcesCost.GetResourcesCost4(entity);
        return (cost.Gold + cost.Wood + cost.Stone + cost.Iron + cost.Oil) / 10;
    }

    private static void TradeInputs(int turn)
    {
        var game = DXGame.Current;
        var state = ZXLevelState.GetInstance();
        byte local = ZXColonies.Local;
        byte next = (byte)((local + 1) % PlayerCount);
        if (turn == 0)
        {
            Ledger.Transferred += (from, to, type, sent, delivered) =>
            {
                if (!game.IsDrawingThread) throw new InvalidDataException("Trade receipt arrived off the game thread");
                receipts.Enqueue((from, to, type, sent, delivered));
            };
            if (Ledger.Send(next, Resource.Gold, 8) || Ledger.Pending)
                throw new InvalidDataException("Trade before opening acknowledgment");
        }
        if (turn == 1)
        {
            previousColony = null;
            if (local == 0) TogglePause();
        }
        if (turn >= 5 && turn <= 16 && (!session.Paused || game.IAIterationInt != 4))
            throw new InvalidDataException("Shared pause advanced gameplay");
        if (turn == 5)
        {
            if (previousCenter != null)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (previousCenter.IsAlive) throw new InvalidDataException("Previous colony never released");
            }
            initialGold = Gold(0);
            startingWood = Ledger.Stock(0, Resource.Wood);
            var center = ZXColonySurvival.Center(0);
            var army = game.EntitiesOfType<HumanArmyUnit>().Where(u => u.Colony == 0).ToList();
            openingScore = AssetPoints(center) + center.GetParams().Colonists + army.Sum(u => Math.Max(2, AssetPoints(u)));
            for (byte seat = 0; seat < PlayerCount; seat++)
            {
                var stats = Ledger.Stats(seat);
                if (initialGold < 11 || Gold(seat) != initialGold || Ledger.Stock(seat, Resource.Wood) != startingWood ||
                    stats.Army != 5 || stats.Score != openingScore || stats.Kills != 0 || stats.UnitsLost != 0 || stats.BuildingsLost != 0)
                    throw new InvalidDataException($"Bad opening economy or score: {seat} gold {Gold(seat)} stats {stats}");
            }
            if (Ledger.Send(local, Resource.Gold, 8) || Ledger.Send(next, Resource.Gold, 1) ||
                Ledger.Send(next, Resource.Gold, initialGold + 1) || Ledger.Send(next, (Resource)255, 8) ||
                Ledger.Send(byte.MaxValue, Resource.Gold, 8) || Ledger.Pending)
                throw new InvalidDataException("Invalid trade entered the queue");
            if (!Ledger.Send(next, Resource.Gold, 11) || !Ledger.Pending || Ledger.Send(next, Resource.Gold, 2) ||
                Gold(local) != initialGold || receipts.Count != 0)
                throw new InvalidDataException("Trade was speculative, missing or duplicated");
        }
        if (turn == 9)
        {
            for (byte seat = 0; seat < PlayerCount; seat++)
            {
                ExpectReceipt(seat, (byte)((seat + 1) % PlayerCount), Resource.Gold, 11, 8);
                if (Gold(seat) != initialGold - 3) throw new InvalidDataException("Gold tax or transfer drift");
            }
            if (Ledger.Pending || receipts.Count != 0) throw new InvalidDataException("Unresolved gold receipt");
            // Only the receiver's wood store is pre-filled. The opening gold
            // and all donations come from the actual match's starting balances.
            int free = PlayerCount == 2 ? 2 : 8;
            using (ZXColonies.Use(0)) state.DoAction710(state.GetValue1616() - state.Wood - free);
            var wood = Ledger.Quote(1, 0, Resource.Wood, int.MaxValue);
            int limit = PlayerCount == 2 ? 3 : 11;
            if (wood != (limit, free, limit) || local != 0 && !Ledger.Send(0, Resource.Wood, 8))
                throw new InvalidDataException($"Bad wood capacity quote {wood}");
        }
        if (turn == 13)
        {
            if (Ledger.Stock(0, Resource.Wood) != Ledger.Capacity(0, Resource.Wood) || Ledger.Pending)
                throw new InvalidDataException("Simultaneous senders did not fill receiver exactly");
            for (byte seat = 1; seat < PlayerCount; seat++)
            {
                int sent = seat == 1 && PlayerCount > 2 ? 8 : seat <= 2 ? 3 : 0;
                ExpectReceipt(seat, 0, Resource.Wood, sent, sent * 3 / 4);
                if (Ledger.Stock(seat, Resource.Wood) != startingWood - sent)
                    throw new InvalidDataException($"Incorrect overflow return to seat {seat}");
            }
            if (receipts.Count != 0 || Ledger.Send(0, Resource.Wood, 8))
                throw new InvalidDataException("Unexpected receipt or trade into full storage");
            // Spending earlier in the same sealed frame must invalidate a
            // subsequent all-in trade, not overdraw or shrink it silently.
            if (local == 0)
            {
                var center = ZXColonySurvival.Center(0);
                var tent = Build.GetBuild(typeof(TentHouse));
                tentCost = tent.GetResourcesCost(center).Value.Gold;
                SelectCenter(center);
                Submit(tent, Site(tent, center));
                if (!Ledger.Send(1, Resource.Gold, Gold(0))) throw new InvalidDataException("All-in trade not queued");
                TogglePause(); // allow the infection's next-tick scene callback to run before playback
            }
        }
        if (turn == 17)
        {
            ExpectReceipt(0, 1, Resource.Gold, 0, 0);
            if (Ledger.Pending || receipts.Count != 0 || !game.EntitiesOfType<TentHouse>().Any(t => t.Colony == 0 && t.IsBeingBuilt) ||
                Gold(1) != initialGold - 3 || local == 0 && Gold(0) != initialGold - 3 - tentCost || Ledger.Stats(0).Score != openingScore)
                throw new InvalidDataException("Stale sender balance or unfinished building was scored");
            if (local == 0)
            {
                if (!Ledger.Send(1, Resource.Gold, 8)) throw new InvalidDataException("Second trade failed after rejection");
            }
        }
        if (turn == 18)
        {
            var center = ZXColonySurvival.Center(1);
            var p = center.GetParams();
            fallenScore = openingScore - 2 * AssetPoints(center) - p.Colonists - Math.Max(0, p.Colonists + p.WorkersNeeded - p.WorkersSupply);
            center.AddComponent<CInfected>();
        }
        if (turn == 21)
        {
            ExpectReceipt(0, 1, Resource.Gold, 0, 0);
            if (session.Paused || Ledger.Pending || receipts.Count != 0 || ZXColonies.Alive(1) ||
                Ledger.Send(local == 1 ? (byte)0 : (byte)1, Resource.Gold, 8) || Gold(1) != initialGold - 3 ||
                local == 0 && Gold(0) != initialGold - 3 - tentCost)
                throw new InvalidDataException("Trade with a fallen colony or failed pause release");
            var soldier = game.EntitiesOfType<HumanArmyUnit>().Where(u => u.Colony == 0).OrderBy(u => u.ID).First();
            soldierPoints = Math.Max(2, AssetPoints(soldier));
            soldier.GetLife().GetFlag94(100000, false, ZXDamageType.ZombieClaw);
            var zombie = game.EntitiesOfType<Zombie>().Where(z => z.GetLife().IsAlive && z.GetLife().Life > 1)
                .OrderBy(z => z.ID).First().GetLife();
            zombie.GetFlag94(1, false, ZXDamageType.Shot, 1);
            zombie.GetFlag94(100000, false, ZXDamageType.Shot, CLife.AttackerColony(ZXColonySurvival.Center(0)));
            zombie.GetFlag94(100000, false, ZXDamageType.Shot, 1); // overkill cannot steal the point
            game.EntitiesOfType<CommandCenter>().First(c => c.Colony == 1).GetLife().Life = 0;
        }
        if (turn == 30)
        {
            var host = Ledger.Stats(0);
            var fallen = Ledger.Stats(1);
            if (host.Army != 4 || host.Kills != 1 || host.UnitsLost != 1 || host.BuildingsLost != 0 ||
                host.Score != openingScore + 1 - 2 * soldierPoints || fallen.Kills != 0 || fallen.BuildingsLost != 1 ||
                fallen.UnitsLost != 0 || fallen.Score != fallenScore)
                throw new InvalidDataException($"Incorrect kill, loss or infection score: {host} / {fallen}");
            for (byte seat = 2; seat < PlayerCount; seat++)
                if (Ledger.Stats(seat).Score != openingScore) throw new InvalidDataException("Ally inherited another seat's losses");
            var proof = CaptureCheckpoint();
            Record($"Trade: starting gold {initialGold}, paused ring and capped wood, stale orders rejected; scores {host} / {fallen}, hash {proof.Digest:X16}");
            FinishCheck(null, proof);
        }
    }

    private static bool HoldScenario;
    private static void CheckInputs(int turn)
    {
        if (!CheckRequested) return;
        HoldScenario = false;
        ZXParty.PumpCheck(DXGame.Current.BatchNetworkChecks ? session : null);
        DXSimulationRandom.SetSimulationMath();
        if (ZXParty.Recovering || rebuildPending || session.Desynced || session.Turn != turn)
        {
            HoldScenario = true;
            return;
        }
        if (scenario != null)
        {
            HoldScenario = !ScenarioInputs();
            return;
        }
        if (turn == 0)
        {
            if (DXGame.Current.InputEnabled || session.CanIssueOrders || DXGame.Current.IAIterationInt != 0 || DXPhysicWorld.Iteration != 0)
                throw new InvalidDataException("Gameplay unlocked while waiting for a peer");
            openingAttempts++;
            TogglePause();
        }
        if (inputTurn == turn) return;
        inputTurn = turn;
        if (turn == 1)
        {
            if (!DXGame.Current.InputEnabled || !session.CanIssueOrders || session.Paused || DXGame.Current.IAIterationInt != 1)
                throw new InvalidDataException("Gameplay did not unlock on the first shared tick");
            Record($"All ready: {openingAttempts} opening polls, tick 1");
        }
        if (trade)
        {
            TradeInputs(turn);
            return;
        }
        if (progression)
        {
            ProgressionInputs(turn);
            return;
        }
        if (combat)
        {
            CombatInputs(turn);
            return;
        }
        var host = ZXColonySurvival.Center(0);
        var guest = PlayerCount > 1 ? ZXColonySurvival.Center(1) : null;
        byte local = ZXColonies.Local;
        // Preview-only reachability checks must not affect later zombie paths.
        if (local == 0 && turn % 3 == 0 && host != null)
            DXWorldGrid.FindPath(1, host.Cell.Add(-3, 4), host.Cell, 3u);
        byte survivor = (byte)((firstLoss + PlayerCount - 1) % PlayerCount);
        var survivingCenter = ZXColonySurvival.Center(survivor);
        if (turn == 0)
        {
            var centers = Enumerable.Range(0, PlayerCount).Select(i => ZXColonySurvival.Center((byte)i)).ToArray();
            if (centers.Any(c => c == null) || centers.Select(c => c.Cell).Distinct().Count() != PlayerCount ||
                centers.Select(c => c.MinimapColor).Distinct().Count() != PlayerCount)
                throw new InvalidDataException("Missing separate centers or colors");
            if (local == 1 && ZXGameState.GetInstance().SurvivalModeParams.ThemeType == ZXMapThemeType.FA)
            {
                ulong before = DXRandom.Global.StateFingerprint();
                ZXMapThemeFA.DoAction299(guest.Cell);
                if (before != DXRandom.Global.StateFingerprint()) throw new InvalidDataException("Leaf effect consumed simulation randomness");
            }
            Record("Centers " + string.Join(" ", centers.Select(c => $"{c.Cell} ({ZXParty.ColorName(c.Colony)})")) +
                $", opening hash {CaptureCheckpoint().Digest:X}");
            for (byte i = 0; i < PlayerCount; i++)
            {
                if (DXGame.Current.EntitiesOfType<HumanArmyUnit>().Count(unit => unit.Colony == i) != 5)
                    throw new InvalidDataException("Starting army mismatch: " + i);
                if (i == local) continue;
                centers[i].GetSelectable().Selected = true;
                if (centers[i].GetSelectable().Selected) throw new InvalidDataException("Partner control allowed");
                if (centers[i].GetLife().GetFlag94(1, false, ZXDamageType.Shot, local))
                    throw new InvalidDataException("Partner damage allowed");
            }
        }
        if (turn == 9)
        {
            initialGold = Gold(0);
            for (byte i = 1; i < PlayerCount; i++)
                if (initialGold <= 0 || Gold(i) != initialGold) throw new InvalidDataException("Unbalanced starting resources");
            var tent = Build.GetBuild(typeof(TentHouse));
            tentCost = tent.GetResourcesCost(host).Value.Gold;
            lastTurn = Math.Max(190, tent.Entity.GetParams().BuildingTime * 30 + 150);
            var site = Site(tent, host);
            for (byte i = 1; i < PlayerCount; i++)
                using (ZXColonies.Use(i))
                    if (ValidPlacement(tent, site)) throw new InvalidDataException("Guest borrowed host power");
            if (local == 0)
            {
                SelectCenter(host);
                var level = ZXSystem_GameLevel.GetInstance();
                level.Command2 = tent;
                level.Target3 = site;
                level.DoAction294(false);
                Submit(tent, site); // same-turn overlap: only one successful placement and debit
            }
            else
            {
                var illegal = Site(tent, ZXColonySurvival.Center(local));
                session.Enqueue(new Order { Action = Kind.Command, Actors = new[] { host.ID }, Value = tent.ID,
                    Point = illegal.Point11, Size = illegal.Size3 });
            }
        }
        if (turn == 18)
        {
            var tents = DXGame.Current.EntitiesOfType<TentHouse>().ToList();
            Record($"Host placement: {tents.Count} tent(s), gold {Gold(0)}, cost {tentCost}");
            if (tents.Count != 1 || tents[0].Colony != 0 || Gold(0) != initialGold - tentCost)
                throw new InvalidDataException("Placement, ownership or debit failed");
            for (byte i = 1; i < PlayerCount; i++)
                if (Gold(i) != initialGold) throw new InvalidDataException("Debited another colony");
            if (local != 0)
            {
                var center = ZXColonySurvival.Center(local);
                SelectCenter(center);
                session.Enqueue(new Order { Action = Kind.Command, Actors = new[] { tents[0].ID }, Value = ZXCommand.GetCustomCategory<Destroy>().ID });
                var wall = Build.GetBuild(typeof(WallWood));
                var site = Site(wall, center);
                Record("Guest wall ordered: " + site.GetRect());
                Submit(wall, site);
            }
        }
        if (turn == 30 && PlayerCount > 1)
        {
            for (byte i = 1; i < PlayerCount; i++)
                if (!DXGame.Current.EntitiesOfType<WallWood>().Any(w => w.Colony == i)) throw new InvalidDataException("Guest build failed: " + i);
            if (!DXGame.Current.EntitiesOfType<TentHouse>().Any(t => t.Colony == 0))
                throw new InvalidDataException("Guest demolished host tent");
            var gate = Build.GetBuild(typeof(GateWood));
            var site = Site(gate, guest, true);
            if (local == 1)
            {
                SelectCenter(guest);
                Submit(gate, site);
            }
            Record("Rotated gate ordered: " + site.GetRect());
        }
        if (turn == 42 && PlayerCount > 1 && !DXGame.Current.EntitiesOfType<GateWood>().Any(g => g.Colony == 1 && g.CellSize.Width == Build.GetBuild(typeof(GateWood)).Entity.CellSize.Height))
            throw new InvalidDataException("Rotated gate missing");
        if (turn == 100)
        {
            Record("Post-build hash: " + CaptureCheckpoint().Digest.ToString("X"));
            ZXSystem_GameLevel.GetInstance().DoAction238(true);
            ZXSystem_GameLevel.GetInstance().DoAction238(false);
            if (ZXLevelState.GetInstance().EndStatus != 0) throw new InvalidDataException("Vanilla early finish");
            if (PlayerCount > 1) ZXColonySurvival.Center(firstLoss).AddComponent<CInfected>();
        }
        if (turn >= 110 && turn <= 100 + 10 * (PlayerCount - 1) && turn % 10 == 0)
        {
            int lost = (turn - 100) / 10;
            if (Enumerable.Range(0, PlayerCount).Count(i => ZXColonySurvival.Alive((byte)i)) != PlayerCount - lost ||
                survivingCenter == null || ZXColonySurvival.Defeated || ZXLevelState.GetInstance().EndStatus != 0)
                throw new InvalidDataException("Early defeat or center loss did not register");
            Record($"{lost} down, {PlayerCount - lost} still playing");
            if (lost < PlayerCount - 1)
            {
                ZXColonySurvival.Center((byte)((firstLoss + lost) % PlayerCount)).GetLife().Life = 0;
                return;
            }
            if (local == survivor)
            {
                SelectCenter(survivingCenter);
                var tent = Build.GetBuild(typeof(TentHouse));
                Submit(tent, Site(tent, survivingCenter));
            }
        }
        if (turn == lastTurn && turn > 0)
        {
            if (DXGame.Current.EntitiesOfType<TentHouse>().Count(t => t.Colony == survivor && !t.IsBeingBuilt) != (survivor == 0 && PlayerCount > 1 ? 2 : 1))
                throw new InvalidDataException("Survivor placement did not complete");
            Record("Survivor placement hash: " + CaptureCheckpoint().Digest.ToString("X"));
            survivingCenter.GetLife().Life = 0;
        }
    }

    private static void CheckResult(int turn)
    {
        if (!CheckRequested) return;
        if (scenario != null)
        {
            if (ZXColonySurvival.Defeated) FinishCheck("Unexpected defeat at turn " + WorldTurn);
            return;
        }
        if (trade)
        {
            if (ZXColonySurvival.Defeated) FinishCheck("Trade check lost every center");
            return;
        }
        if (combat || progression)
        {
            if (ZXColonySurvival.Defeated) FinishCheck("All centers lost at turn " + turn);
            if (session.Paused) FinishCheck("Unexpected shared pause at turn " + turn);
            return;
        }
        if (turn <= lastTurn && ZXColonySurvival.Defeated) FinishCheck("Premature defeat at turn " + turn);
        if (lastTurn == 0 || turn != lastTurn + 1) return;
        if (!ZXColonySurvival.Defeated || ZXLevelState.GetInstance().EndStatus != ZXLevelEndStatusType.Lost)
            FinishCheck("Last center did not end both matches");
        // Lockstep has stopped. The actual game-over screen must still animate
        // and accept input, rather than leaving the player on a frozen map.
        Record("Last center lost, waiting for the game-over window");
        using var presentation = DXSimulationRandom.Presentation();
        DXHelper_Task.ExecuteWithDelay("CheckDefeatScreen", 6000, () =>
            FinishCheck(DXModalScreen.IsInModal && DXModalScreen.CurrentModalObject is ZXWindow window &&
                window.Title == ZXSystem.Localize("GAME LOST") && DXGame.Current.InputEnabled
                ? null : "Last-center defeat screen did not become interactive"));
    }
}
#endif
