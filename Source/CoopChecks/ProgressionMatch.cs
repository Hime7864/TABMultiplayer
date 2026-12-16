#if COLONY_CHECK
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;

internal static partial class ZXCoop
{
    // A player script, not a world fixture. Only select local actors and submit
    // ordinary orders; no grants, direct spawns, technology or timer overrides.
    private static readonly HashSet<ulong> starters = new HashSet<ulong>();
    private static readonly Dictionary<ulong, PointF> rally = new Dictionary<ulong, PointF>();
    private static int milestone, moveTurn;
    private static readonly List<string> elected = new List<string>();
    private static bool sawQueue;

    private static void ProgressionInputs(int turn)
    {
        var game = DXGame.Current;
        var state = ZXLevelState.GetInstance();
        byte seat = ZXColonies.Local;
        if (turn == 0)
        {
            foreach (var unit in game.EntitiesOfType<HumanArmyUnit>()) starters.Add(unit.ID);
            if (starters.Count != PlayerCount * 5) throw new InvalidDataException("Unexpected starting army");
            Record($"Starting army {starters.Count}, {CoopSetup.Days[checkMap.DaysIndex]} days, " +
                $"{CoopSetup.Population[checkMap.PopulationIndex]}% infected, map {CaptureCheckpoint().Digest:X16}");
            return;
        }
        if (pendingMayors != 0)
        {
            var pair = elections[seat];
            bool second = (seat & 1) != 0;
            if (ChoosingMayor && pair.First.Level > elected.Count && Mayor((byte)pair.First.Level, second))
            {
                elected.Add((second ? pair.Second : pair.First).ID);
                Record($"Colony {seat} chose mayor {elected.Last()} for tier {elected.Count} at turn {turn}");
            }
            return;
        }
        using (ZXColonies.Use(seat))
        {
            if (state.MayorStates.Count != elected.Count || (elected.Count > 0 && state.MayorStates[elected.Count - 1].ID != elected[elected.Count - 1]))
                throw new InvalidDataException($"Wrong mayor for colony {seat} at turn {turn}");
        }
        if (turn % 15 != 0) return;
        if (turn > 54000) throw new InvalidDataException("Stone progression stalled");
        if (moveTurn != 0)
        {
            int elapsed = turn - moveTurn;
            if (elapsed != 15 && elapsed < 300) return;
            foreach (var pair in rally)
            {
                if (!(game.GetEntityByID(pair.Key) is Ranger unit) || !unit.GetLife().IsAlive)
                    throw new InvalidDataException("Lost newly trained ranger " + pair.Key);
                var command = unit.GetCommandable();
                if (elapsed == 15 && !(command.GetCurrentCommand() is Travel))
                    throw new InvalidDataException($"Ranger {unit.ID} at {unit.Position} did not receive Travel: {command.GetCurrentCommand()}");
                if (elapsed >= 300 && unit.Position.Distance2To(pair.Value) < 4f)
                    throw new InvalidDataException($"Ranger {unit.ID} from {pair.Value} stuck at {unit.Position}, target {command.Target.Point11}");
            }
            if (elapsed == 15) return;
            var proof = CaptureCheckpoint();
            Record($"Reached stone walls, {rally.Count} new rangers moved, {state.NZombiesDead} kills, tick {game.IAIterationInt}, " +
                $"physics {DXPhysicWorld.Iteration}, turn {turn}, hash {proof.Digest:X16}");
            FinishCheck(null, proof);
            return;
        }
        if (turn % 90 == 0)
        {
            int reached = 5;
            for (byte i = 0; i < PlayerCount; ++i)
            {
                using var scope = ZXColonies.Use(i);
                if (!ZXColonies.Alive(i)) throw new InvalidDataException("Lost colony " + i + " at turn " + turn);
                if (!Operational<WoodWorkshop>()) reached = 0;
                else if (!state.GetFlag63(ZXCommand.GetCustomCategory<TechStoneWorkshop>())) reached = Math.Min(reached, 1);
                else if (!Operational<StoneWorkshop>()) reached = Math.Min(reached, 2);
                else if (!state.GetFlag63(ZXCommand.GetCustomCategory<TechStoneWall>())) reached = Math.Min(reached, 3);
                else if (!Operational<WallStone>() || !Operational<SoldiersCenter>() || Recruits(i).Count() < 4) reached = Math.Min(reached, 4);
            }
            if (reached > milestone)
            {
                milestone = reached;
                string name = new[] { "", "wood workshops", "stone research", "stone workshops", "stone wall research", "walls and recruits" }[reached];
                Record($"All colonies: {name} at turn {turn}, hash {CaptureCheckpoint().Digest:X16}");
            }
            if (reached == 5)
            {
                if (!sawQueue) throw new InvalidDataException("Did not exercise the training queue");
                if (elected.Count == 0) throw new InvalidDataException("Did not elect a mayor");
                moveTurn = turn;
                using var display = DXSimulationRandom.Presentation();
                CSelectable.DoAction158();
                for (byte i = 0; i < PlayerCount; ++i)
                    foreach (var recruit in Recruits(i).OrderByDescending(u => u.ID).Take(2))
                    {
                        rally.Add(recruit.ID, recruit.Position);
                        if (i == seat) recruit.GetSelectable().Selected = true;
                    }
                var destination = RallySite(ZXColonySurvival.Center(seat));
                Record($"{turn}: moving recruits to {destination}");
                Submit(ZXCommand.GetCustomCategory<Travel>(), new ZXCommandTarget(destination));
                return;
            }
        }
        using var present = DXSimulationRandom.Presentation();
        using var local = ZXColonies.Use(seat);
        var center = ZXColonySurvival.Center(seat);
        if (center == null) throw new InvalidDataException("Lost command center at " + turn);
        if (turn == 15 || turn % 1800 == 0)
            Record($"Turn {turn}, day {state.ColonyDays}: gold {state.Gold} (+{state.GoldGeneratedByCommandCenter}), " +
                $"wood {state.Wood}, stone {state.Stone}, workers {state.GetValue45()}, energy {state.GetValue1407()}, food {state.GetValue211()}, " +
                $"population {state.GetValue284()}, kills {state.NZombiesDead}, army {BuiltArmy(seat).Count()}");
        if (turn % 90 == 0) Guard(center);
        PlayEconomy(center, state, turn);
    }

    // An unoccupied cell can still be a pocket behind a row of housing.
    // Keep guard posts and formation orders on open ground, not tent corners.
    private static IEnumerable<Point> OpenGround(Point origin)
    {
        foreach (Point cell in origin.NearPoints(includeSelf: true).Take(1200))
            if (DXWorldGrid.IsCellAvailableAndPlayable(cell) &&
                DXWorldGrid.IsCellAreaAvailable(1, new Rectangle(cell.X - 1, cell.Y - 1, 3, 3)))
                yield return cell;
    }

    private static PointF RallySite(CommandCenter center) => OpenGround(center.Cell)
        .Select(DXWorldGrid.PointFromCell_Center).First(point => rally.Values.All(p => p.Distance2To(point) >= 64f));

    private static IEnumerable<HumanArmyUnit> BuiltArmy(byte seat) => DXGame.Current.EntitiesOfType<HumanArmyUnit>()
        .Where(u => u.Colony == seat && u.Team == ZXTeamType.Player && u.GetLife().IsAlive);

    // Cover housing and mills separately. Pulling the entire army toward a
    // single wanderer leaves the opposite side of the colony exposed.
    private static readonly Point[] posts = { new(-6, 9), new(2, 13), new(-9, -3), new(6, -5), new(8, 6),
        new(-4, 14), new(-2, -9), new(7, 12), new(-7, -10) };
    private static void Guard(CommandCenter center)
    {
        int index = 0;
        foreach (var unit in BuiltArmy(center.Colony).OrderBy(u => u.ID))
        {
            var post = posts[index++ % posts.Length];
            var cell = center.Cell.Add(post.X, post.Y);
            var enemy = DXWorldGrid.GetNearestEntityAtCell(cell, 9, (uint)ZXBodyMask.Zombie, e => e is Zombie z && z.GetLife().IsAlive);
            Point? dest = enemy == null ? OpenGround(cell).First() : DXWorldGrid.GetNearestAvailableAndPlayableCell(enemy.Cell);
            if (!dest.HasValue || unit.Cell.Distance2To(dest.Value) <= (enemy == null ? 4 : 16) ||
                DXWorldGrid.GetNearestEntityAtCell(unit.Cell, 5, (uint)ZXBodyMask.Zombie) != null) continue;
            CSelectable.DoAction158();
            unit.GetSelectable().Selected = true;
            Submit(ZXCommand.GetCustomCategory<Attack>(), new ZXCommandTarget(DXWorldGrid.PointFromCell_Center(dest.Value)));
        }
    }

    private static IEnumerable<Ranger> Recruits(byte seat) => DXGame.Current.EntitiesOfType<Ranger>()
        .Where(u => u.Colony == seat && u.Team == ZXTeamType.Player && u.GetLife().IsAlive && !starters.Contains(u.ID));

    private static T Owned<T>() where T : ZXEntity => DXGame.Current.EntitiesOfType<T>().FirstOrDefault(e =>
        e.Team == ZXTeamType.Player && ZXColonies.Owns(e));
    private static int Built<T>() where T : Building => DXGame.Current.EntitiesOfType<T>().Count(e =>
        e.Team == ZXTeamType.Player && ZXColonies.Owns(e));
    private static bool Operational<T>() where T : Structure => Owned<T>() is T building && building.Enabled && !building.IsBeingBuilt;

    private static void PlayEconomy(CommandCenter center, ZXLevelState state, int turn)
    {
        void Place<T>(int x, int y) where T : Structure
        {
            var order = Build.GetBuild(typeof(T));
            if (!order.GetFlag91(center) || !order.CanExecute(center)) return;
            var site = ProductionSite(order, center, new Point(x, y));
            if (!site.HasValue) return;
            SelectCenter(center);
            Submit(order, site.Value);
            Record($"{turn}: build {typeof(T).Name} at {site.Value.GetRect().Location}");
        }
        void Research(Structure workshop, Technology tech)
        {
            if (!workshop.Enabled || workshop.GetCommandable().GetCurrentCommand() == tech || !tech.GetFlag91(workshop) || !tech.CanExecute(workshop)) return;
            CSelectable.DoAction158();
            workshop.GetSelectable().Selected = true;
            Submit(tech, default);
            Record($"{turn}: research {tech.GetType().Name}");
        }
        int homes = Built<TentHouse>(), hunters = Built<HunterCottage>();
        void AddFood(int x, int y)
        {
            // Consumption is debited on placement, supply arrives on completion.
            if (!DXGame.Current.EntitiesOfType<HunterCottage>().Any(h => ZXColonies.Owns(h) && h.IsBeingBuilt))
                Place<HunterCottage>(x, y);
        }
        if (homes < 4) { Place<TentHouse>(-6, 5); return; }
        if (hunters == 0) { Place<HunterCottage>(-10, 0); return; }
        if (Owned<Sawmill>() == null) { Place<Sawmill>(-8, -4); return; }
        if (Owned<EnergyWoodTower>() == null) { Place<EnergyWoodTower>(2, 9); return; }
        if (!Operational<EnergyWoodTower>()) return;
        if (hunters < 2) { Place<HunterCottage>(9, 3); return; }
        if (homes < 9)
        {
            if (state.GetValue211() < 4 && hunters < 3) AddFood(-2, 9);
            else Place<TentHouse>(0, 10);
            return;
        }
        var barracks = Owned<SoldiersCenter>();
        if (barracks == null && state.Stone >= 20) { Place<SoldiersCenter>(4, 4); return; }
        if (Owned<Quarry>() == null) { Place<Quarry>(6, -2); return; }
        if (barracks == null) return;
        if (barracks.Enabled && TrainRangers(barracks, 2, turn)) return;
        if (Owned<MillWood>() == null) { Place<MillWood>(-7, -7); return; }
        if (!Operational<MillWood>()) return;
        if (homes < 14)
        {
            if (state.GetValue211() < 4) AddFood(-3, -9);
            else Place<TentHouse>(1, 11);
            return;
        }
        var wood = Owned<WoodWorkshop>();
        if (wood == null) { Place<WoodWorkshop>(-3, 4); return; }
        var farms = ZXCommand.GetCustomCategory<TechFarms>();
        var stoneTech = ZXCommand.GetCustomCategory<TechStoneWorkshop>();
        if (!state.GetFlag63(farms)) Research(wood, farms);
        else if (!state.GetFlag63(stoneTech)) Research(wood, stoneTech);
        if (Owned<Farm>() == null) { Place<Farm>(0, -6); return; }
        if (!Operational<Farm>()) return;
        // The first new workers extend power before housing fills the last
        // contiguous plots. A second mill may need the expanded build area.
        if (homes < 15) { Place<TentHouse>(0, 11); return; }
        if (Built<EnergyWoodTower>() < 2) { Place<EnergyWoodTower>(0, -10); return; }
        if (DXGame.Current.EntitiesOfType<EnergyWoodTower>().Any(t => ZXColonies.Owns(t) && t.IsBeingBuilt)) return;
        if (homes < 18) { Place<TentHouse>(0, 11); return; }
        if (Built<MillWood>() < 2) { Place<MillWood>(7, 3); return; }
        if (homes < 28)
        {
            if (state.GetValue211() < 4) AddFood(3, -12);
            else Place<TentHouse>(-3, -12);
            return;
        }
        var stone = Owned<StoneWorkshop>();
        if (stone == null) { Place<StoneWorkshop>(4, -7); return; }
        var wallTech = ZXCommand.GetCustomCategory<TechStoneWall>();
        if (!state.GetFlag63(wallTech)) Research(stone, wallTech);
        else if (Owned<WallStone>() == null) { Place<WallStone>(8, 0); return; }
        // Save enough to enqueue both orders even on colonies that could
        // afford only one ranger at a time before the first mill.
        if (stone.Enabled && barracks.Enabled &&
            (barracks.GetCommandable().GetCurrentCommand() is Train || state.Wood >= 10 && state.Gold >= 240))
            TrainRangers(barracks, 4, turn);
    }

    private static bool TrainRangers(SoldiersCenter barracks, int count, int turn)
    {
        var queue = barracks.GetCommandable();
        var train = Train.GetBuild(typeof(Ranger));
        int pending = queue.OrdersQueued.Count + (queue.GetCurrentCommand() == train ? 1 : 0);
        if (pending >= 2) sawQueue = true;
        if (Recruits(barracks.Colony).Count() + pending >= count || !train.GetFlag91(barracks) || !train.CanExecute(barracks)) return false;
        CSelectable.DoAction158();
        barracks.GetSelectable().Selected = true;
        Submit(train, default);
        Record($"{turn}: train Ranger, {pending} in production");
        return true;
    }

    private static int blockedAt;
    private static ZXCommandTarget? ProductionSite(Build order, CommandCenter center, Point preferred)
    {
        // Keep the starter grass, mine, large workshops and barracks free while
        // housing grows. Search outward from the desired plot on powered ground.
        var entity = order.Entity;
        int best = 0;
        ZXCommandTarget? bestSite = null;
        string reason = null;
        for (int r = 0; r <= 30; ++r)
        for (int x = -r; x <= r; ++x)
        for (int y = -r; y <= r; ++y)
        {
            if (Math.Max(Math.Abs(x), Math.Abs(y)) != r) continue;
            var plan = new Rectangle(preferred.Add(x, y), entity.CellSize);
            // Dwellings and mills must not encroach on workshop access/spacing.
            var clearance = entity is TentHouse || entity is HunterCottage || entity is MillWood
                ? Rectangle.Inflate(plan, 1, 1) : plan;
            // Leave an exit through the housing district south of the barracks.
            // Otherwise a tent can seal a guard between the houses and a lake.
            if (plan.IntersectsWith(new Rectangle(4, 7, 1, 7)) ||
                !(entity is Farm) && plan.IntersectsWith(new Rectangle(-2, -8, 6, 6)) ||
                !(entity is Sawmill) && plan.IntersectsWith(new Rectangle(-8, -4, 2, 2)) ||
                !(entity is Quarry) && plan.IntersectsWith(new Rectangle(6, -2, 2, 2)) ||
                !(entity is WoodWorkshop) && clearance.IntersectsWith(new Rectangle(-3, 4, 4, 4)) ||
                !(entity is StoneWorkshop) && clearance.IntersectsWith(new Rectangle(4, -7, 4, 4)) ||
                !(entity is SoldiersCenter) && clearance.IntersectsWith(new Rectangle(4, 4, 3, 3))) continue;
            plan.Offset(center.Cell);
            if (!ZXSystem_PathFinder.Instance.GetFlag126(plan.X, plan.Y) ||
                DXWorldGrid.EntitiesAtCellArea(plan, (uint)ZXBodyMask.Structure).Count != 0) continue;
            var target = new ZXCommandTarget();
            target.DoAction505(plan);
            if (!ValidPlacement(order, target))
            {
                reason ??= ZXEntity.Text3;
                continue;
            }
            var supply = ZXSystem_TerrainResources.GetInstance().GetResourcesCost6(plan, entity);
            int amount = entity is Quarry ? supply.Stone : entity is Sawmill ? supply.Wood : supply.Food;
            int goal = entity is Quarry ? 3 : entity is Sawmill ? 8 : entity is Farm ? 52 : entity is HunterCottage ? 8 : 0;
            if (amount >= goal)
            {
                blockedAt = 0;
                return target;
            }
            if (amount > best) { best = amount; bestSite = target; }
        }
        if (bestSite.HasValue)
        {
            blockedAt = 0;
            Record($"{order.EntityType.Name} yield {best}: preferred plot blocked by {reason}");
            return bestSite;
        }
        // An infected within four tiles prevents otherwise legal construction.
        var enemy = DXWorldGrid.GetNearestEntityAtCell(center.Cell, 19, (uint)ZXBodyMask.Zombie);
        if (blockedAt == 0) blockedAt = session.Turn;
        if (enemy == null || session.Turn - blockedAt > 900)
            throw new InvalidDataException($"No legal plot for {order.EntityType.Name} near {center.Cell} at turn {session.Turn}: {reason}, infected {enemy?.Cell}");
        if (session.Turn == blockedAt) Record($"{blockedAt}: defending against {enemy.Cell} before {order.EntityType.Name}: {reason}");
        return null;
    }
}
#endif
