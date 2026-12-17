#if COLONY_CHECK
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using ZX.Entities;
using ZX.GameSystems;

internal static partial class ZXCoop
{
	private sealed class PopulationSample
	{
		internal int Total, Near, Middle, Far, Bosses, Wrecks, Items, Oil, Obstructions;
		internal readonly int[] Quadrants = new int[4];
		internal ulong Terrain, Packs;
	}

	private static PopulationSample unthinned, generatedPopulation;

	// Take the control sample from this very seed, after all placement RNG and
	// before cleanup. Compare before the scene normalizes mountains to 2x2 tiles.
	internal static void CapturePopulation(ZXMapDrawer map, Point[] starts, bool before)
	{
		if (scenario is not ("population" or "clearance") || !Active) return;
		if (before && scenario == "clearance")
		{
			// Exercise obstructed footprints even on seeds that roll clean sites.
			// Insert only into empty cells so the final map must match the preview.
			void Obstruct(DXEntity piece, bool adjacent)
			{
				var area = piece.CellArea;
				var bounds = Rectangle.Inflate(area, 1, 1);
				for (int x = bounds.Left; x < bounds.Right; x++)
				for (int y = bounds.Top; y < bounds.Bottom; y++)
				{
					var p = new Point(x, y);
					if (area.Contains(p) == adjacent || starts.Any(start => start.DistanceMaxAxis(p) <= 11) ||
						map.LayerObjects[x, y] != ZXMapLayerObjectType.None) continue;
					map.LayerObjects[x, y] = ZXMapLayerObjectType.Tree;
					return;
				}
				throw new InvalidDataException("No empty tile for obstructed supply check");
			}
			Obstruct(map.ExtraEntities.First(e => e.Template == map.GetMapTheme().TemplateRuinTreasure), true);
			Obstruct(map.ExtraEntities.OfType<PickableItem>().First(), false);
		}
		var sample = new PopulationSample();
		if (before) unthinned = sample;
		else generatedPopulation = sample;
		var obstructed = InspectSupplies(map, starts, sample);
		int half = map.NCells / 2;
		for (int x = 0; x < map.NCells; x++)
		for (int y = 0; y < map.NCells; y++)
		{
			var tile = map.LayerObjects[x, y];
			if (tile == ZXMapLayerObjectType.Tree && obstructed.Contains(new Point(x, y))) tile = ZXMapLayerObjectType.None;
			sample.Terrain = unchecked(sample.Terrain * 1099511628211UL + (uint)tile);
			var pack = map.LayerZombies[x, y];
			sample.Packs = unchecked(sample.Packs * 1099511628211UL + (uint)pack);
			if (pack == ZXMapLayerZombies.None) continue;
			string name = DXHelper_Enum.ToString(pack);
			int units = name[name.Length - 1] - '0';
			int distance = int.MaxValue;
			foreach (Point p in starts) distance = Math.Min(distance, p.Distance2To(new Point(x, y)));
			if (distance < 16 * 16) throw new InvalidDataException("Infected in a starting quiet zone");
			if (distance < 49 * 49) sample.Near += units;
			else if (distance < 96 * 96) sample.Middle += units;
			else sample.Far += units;
			sample.Quadrants[(x < half ? 0 : 1) + (y < half ? 0 : 2)] += units;
			sample.Total += units;
		}
	}

	private static HashSet<Point> InspectSupplies(ZXMapDrawer map, Point[] starts, PopulationSample sample)
	{
		var obstructed = new HashSet<Point>();
		var treasure = map.GetMapTheme().TemplateRuinTreasure;
		foreach (var entity in map.ExtraEntities)
		{
			if (entity is Zombie)
			{
				sample.Bosses++;
				int quiet = entity is ZombieGiant ? 70 : 64;
				foreach (Point p in starts)
					if (p.Distance2To(entity.Cell) < quiet * quiet) throw new InvalidDataException("Boss in a starting quiet zone");
				continue;
			}
			if (entity is PickableItem) sample.Items++;
			else if (entity is OilSource) sample.Oil++;
			else if (entity.Template == treasure || entity.Template == ZXProjectEntityTemplates.AssetGroup.GetEntityTemplate225() ||
				entity.Template == ZXProjectEntityTemplates.AssetGroup.GetEntityTemplate360() ||
				entity.Template == ZXProjectEntityTemplates.AssetGroup.GetEntityTemplate73() ||
				entity.Template == ZXProjectEntityTemplates.AssetGroup12.GetEntityTemplate678() ||
				entity.Template == ZXProjectEntityTemplates.AssetGroup12.GetEntityTemplate425()) sample.Wrecks++;
			else continue;

			var area = entity.CellArea;
			for (int x = area.Left - 1; x <= area.Right; x++)
			for (int y = area.Top - 1; y <= area.Bottom; y++)
			{
				if (map.LayerObjects[x, y] != ZXMapLayerObjectType.Tree) continue;
				var cell = new Point(x, y);
				foreach (Point p in starts)
					if (p.DistanceMaxAxis(cell) <= 11) throw new InvalidDataException("Supply would remove a reserved tree");
				obstructed.Add(cell);
			}
		}
		sample.Obstructions = obstructed.Count;
		return obstructed;
	}

	private static void CheckPopulation(int turn)
	{
		if (turn != 0) return;
		var starts = new Point[PlayerCount];
		for (byte seat = 0; seat < PlayerCount; seat++) starts[seat] = ZXColonySurvival.Center(seat).Cell;
		var before = unthinned ?? throw new InvalidDataException("Missing generation control sample");
		var after = generatedPopulation ?? throw new InvalidDataException("Missing final population sample");
		var opening = new PopulationSample();
		InspectSupplies(ZXLevelExtension.GetInstance().MapDrawer, starts, opening);
		int side = CoopSetup.Sizes[checkMap.SizeIndex];
		var mode = checkMap.Distribution;
		int live = DXGame.Current.EntitiesOfType<Zombie>().Count();
		Record($"Population {mode} {side}: {before.Total} -> {after.Total}, near {before.Near}->{after.Near}, " +
			$"middle {before.Middle}->{after.Middle}, far {before.Far}->{after.Far}, {after.Bosses} bosses, {live} live; " +
			$"{after.Wrecks} wreck pieces, {after.Items} crates, {after.Oil} oil, {before.Obstructions} trees to clear");
		if (scenario == "clearance" && before.Obstructions < 2)
			throw new InvalidDataException("Missing obstruction at a crate or next to a wreck");
		if (after.Obstructions != 0 || opening.Obstructions != 0 || before.Terrain != after.Terrain ||
			before.Wrecks != opening.Wrecks || before.Items != opening.Items || before.Oil != opening.Oil ||
			after.Wrecks + after.Items + after.Oil == 0)
			throw new InvalidDataException("Supplies obstructed, lost, or unrelated terrain changed");
		if (before.Bosses != after.Bosses || after.Total + after.Bosses != live)
			throw new InvalidDataException("Generated population did not reach the live map");
		if (side <= 256 || mode == CoopDistribution.Normal)
		{
			if (before.Packs != after.Packs) throw new InvalidDataException("Normal population changed");
			return;
		}

		// Rounding is per pack. Allow sampling noise, not an untreated quadrant
		// or a fixed global reduction masquerading as a distance gradient.
		double ratio = 256.0 / side;
		if (mode == CoopDistribution.Fixed)
		{
			ratio *= ratio;
			for (int i = 0; i < 4; i++)
				if (Math.Abs(after.Quadrants[i] - before.Quadrants[i] * ratio) > 3 * Math.Sqrt(before.Quadrants[i]))
					throw new InvalidDataException("Uneven fixed population across quadrants");
		}
		else if (after.Near != before.Near || (before.Middle > 300 && before.Far > 300 &&
			(long)after.Middle * before.Far <= (long)after.Far * before.Middle))
			throw new InvalidDataException("Balanced population lost opening packs or the distance gradient");
		if (Math.Abs(after.Total - before.Total * ratio) > 3 * Math.Sqrt(before.Total) || before.Total == 0)
			throw new InvalidDataException("Population differs from the lobby cost estimate");
	}
}
#endif
