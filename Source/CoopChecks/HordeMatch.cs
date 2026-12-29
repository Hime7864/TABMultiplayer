#if COLONY_CHECK
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;

// Start the authored final wave early against walled colonies. Every infected on
// the map asks for a route to a Command Center within a few ticks of the reveal.
internal static partial class ZXCoop
{
	private static long hordeLast;
	private static double hordeSum, hordeWorst;
	private static int hordeCount, hordeWorstTurn, hordeFrames;

	private static int RouteCost(Point at, System.Collections.Generic.List<Point> route, uint mask)
	{
		int cost = 0;
		foreach (var turn in route)
		{
			int dx = Math.Sign(turn.X - at.X), dy = Math.Sign(turn.Y - at.Y);
			while (at != turn)
			{
				var next = at.Add(dx, dy);
				if (!DXWorldGrid.IsCellAvailable(next, mask) || dx != 0 && dy != 0 &&
					(!DXWorldGrid.IsCellAvailable(at.Add(dx, 0), mask) || !DXWorldGrid.IsCellAvailable(at.Add(0, dy), mask)))
					throw new InvalidDataException($"Shared route is blocked at {next}");
				cost += dx != 0 && dy != 0 ? 141 : 100;
				at = next;
			}
		}
		return cost;
	}

	// The shared field must agree with a fresh, independent search per actor.
	private static void CompareRoutes()
	{
		int compared = 0, detached = 0;
		foreach (var zombie in DXGame.Current.EntitiesOfType<Zombie>().Where((_, i) => i % 40 == 0))
		{
			uint mask = (uint)zombie.PathfindingMask;
			for (byte seat = 0; seat < PlayerCount; seat++)
			{
				var home = ZXColonySurvival.Center(seat).Cell;
				var single = DXWorldGrid.FindPath(1, zombie.Cell, home, mask);
				var shared = DXWorldGrid.FindSharedPath(zombie.Cell, home, mask);
				if (single == null) { detached++; continue; }
				if (shared[shared.Count - 1] != home || RouteCost(zombie.Cell, shared, mask) != RouteCost(zombie.Cell, single, mask))
					throw new InvalidDataException($"Shared route from {zombie.Cell} to {home} is not the shortest");
				compared++;
			}
		}
		if (compared < 100) throw new InvalidDataException("Too few connected infected to compare routes");
		Record($"Shared routes: {compared} equal to single searches, {detached} without a connection");
	}

	private static void CheckHorde(int turn)
	{
		var game = DXGame.Current;
		var state = ZXLevelState.GetInstance();
		long now = Stopwatch.GetTimestamp();
		if (hordeLast != 0)
		{
			double ms = (now - hordeLast) * 1000.0 / Stopwatch.Frequency;
			hordeSum += ms;
			hordeCount++;
			if (ms > hordeWorst) { hordeWorst = ms; hordeWorstTurn = turn; }
		}
		hordeLast = now;
		if (turn == 10)
		{
			int walls = 0;
			for (byte seat = 0; seat < PlayerCount; seat++)
			{
				using var scope = ZXColonies.Use(seat);
				var center = ZXColonySurvival.Center(seat);
				var wall = Build.GetBuild(typeof(WallWood));
				for (int x = -9; x <= 9; x++)
				for (int y = -9; y <= 9; y++)
				{
					if (Math.Max(Math.Abs(x), Math.Abs(y)) < 8) continue;
					var target = new ZXCommandTarget();
					target.DoAction505(new Rectangle(center.Cell.Add(x, y), new Size(1, 1)));
					if (!ValidPlacement(wall, target)) continue;
					if (Build.GetEntity4(center, target, typeof(WallWood), false, true, null) != null) walls++;
				}
			}
			Record($"Horde: {walls} walls, {game.EntitiesOfType<Zombie>().Count()} infected before the final wave");
		}
		if (turn == 30)
		{
			var final = state.LevelEvents.Single(evt => evt.FinalSwarm);
			final.StartNotifyTimeH = final.StartTimeH = state.ColonyHours;
		}
		if (turn is 45 or 900)
		{
			CompareRoutes();
			hordeLast = Stopwatch.GetTimestamp(); // not part of the game's own cost
		}
		// The rest of the wave must turn toward the survivor at once.
		if (turn == 1100 && PlayerCount > 1) ZXColonySurvival.Center(1).AddComponent<CInfected>();
		if (turn == 1160 && PlayerCount > 1)
		{
			PointF fallen = ZXColonySurvival.Cell(1);
			if (ZXColonies.Alive(1) || game.EntitiesOfType<Zombie>().Any(z => z.GetMovable()?.TargetPosition == fallen))
				throw new InvalidDataException("Infected still march on a fallen Command Center");
		}
		// Only the pressure is under test, not whether the outpost holds.
		if (turn > 30)
			for (byte seat = 0; seat < PlayerCount; seat++) ZXColonySurvival.Center(seat)?.GetLife().RestoreLife();
		if (turn > 0 && turn % 150 == 0)
		{
			var proof = CaptureCheckpoint();
			int frames = DXScene.Current.Render_Iteration;
			Record($"Turn {turn}: {game.EntitiesOfType<Zombie>().Count()} infected, {game.EntitiesOfType<WallWood>().Count()} walls, " +
				$"{hordeSum / hordeCount:F1} ms/turn, {(frames - hordeFrames) * 1000 / hordeSum:F0} FPS, worst {hordeWorst:F0} ms at {hordeWorstTurn}, slept through {Zombie.SkippedDecisions} of {Zombie.IdleDecisions} decisions, hash {proof.Digest:X16}");
			hordeSum = hordeWorst = 0;
			hordeCount = 0;
			hordeFrames = frames;
			hordeLast = Stopwatch.GetTimestamp();
		}
		if (turn == endAt - 1 && (!state.ShowFullMap || state.LevelEvents.Single(evt => evt.FinalSwarm).NTimesTriggered != 1))
			throw new InvalidDataException("The final wave did not start");
	}
}
#endif
