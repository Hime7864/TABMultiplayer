using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using ZX;
using ZX.GameSystems;

internal static class ZXNaturalStarts
{
	internal static bool TryChoose(ZXMapDrawer map, DXNoyseLayer free, DXNoyseLayer stone,
		int seed, int size, Size centerSize, Point[] starts, bool balanced)
	{
		// Leave one ring open around the center, plus room for the five units at its southeast corner.
		int rx = centerSize.Width / 2 + 1, ry = centerSize.Height / 2 + 1;
		var center = new Rectangle(-rx, -ry, rx * 2 + 1, ry * 2 + 1);
		var army = Rectangle.FromLTRB((centerSize.Width - 1) / 2, (centerSize.Height - 1) / 2, rx + 2, ry + 2);
		var sites = Clearings(free, stone, size, Rectangle.Union(center, army));
		if (sites.Count < starts.Length) return false;

		// Sample without replacement. Overlapping 23x23 reserves have centers at most 22 * sqrt(2) apart.
		var random = new DXRandom(seed);
		int separation = Math.Max(32, size / 8);
		var plots = balanced ? Plots(center, army) : null;
		var quarries = balanced ? new List<Point>(8) : null;
		int chosen = 0;
		for (int left = sites.Count; left > 0;)
		{
			int index = random.Next(left);
			Point p = sites[index];
			sites[index] = sites[--left];
			int i = 0;
			while (i < chosen && p.Distance2To(starts[i]) >= separation * separation) i++;
			if (i < chosen) continue;
			if (balanced && !HasResources(p, plots, quarries, map.LayerObjects, free, stone)) continue;
			starts[chosen++] = p;
			if (chosen == starts.Length) return true;
		}
		return false;
	}

	private static List<Point> Clearings(DXNoyseLayer free, DXNoyseLayer stone, int size, Rectangle space)
	{
		int n = free.NCells;
		var area = DXWorldGrid.GetSceneSquareArea(n, (float)size / n);
		// A 23x23 reserve extends 15.6 horizontally and 11 vertically in scene coordinates.
		area.Inflate(-20, -15);
		var sites = new List<Point>(size * size / 16);
		var run = new int[n];
		// Count consecutive clear columns per row. A full-height run of sufficiently wide
		// rows gives a legal footprint without rechecking any of the overlapping cells.
		for (int x = 0; x < n; x++)
		{
			int rows = 0;
			for (int y = 0; y < n; y++)
			{
				run[y] = free[x, y] != 0 && stone[x, y] == 0 ? run[y] + 1 : 0;
				if (run[y] < space.Width) { rows = 0; continue; }
				if (++rows < space.Height) continue;
				var p = new Point(x - space.Right + 1, y - space.Bottom + 1);
				if (area.Contains(DXWorldGrid.ScenePointFromWorldCell(p.X, p.Y, n))) sites.Add(p);
			}
		}
		return sites;
	}

	private static List<Point> Plots(Rectangle center, Rectangle army)
	{
		var result = new List<Point>(96);
		for (int x = -8; x < 8; x++)
		for (int y = -8; y < 8; y++)
		{
			var plot = new Rectangle(x, y, 2, 2);
			if (center.IntersectsWith(plot) || army.IntersectsWith(plot)) continue;
			// All four tiles powered, including the far corner. Radius 8 + 3 stays inside the reserve.
			int dx = x < 0 ? -x : x + 1, dy = y < 0 ? -y : y + 1;
			if (dx * dx + dy * dy <= 64) result.Add(plot.Location);
		}
		return result;
	}

	// Structure.GetFlag43 requires edge contact, not just a deposit inside the collection radius.
	private static readonly Point[] Edges = {
		new Point(-1, 0), new Point(-1, 1), new Point(2, 0), new Point(2, 1),
		new Point(0, -1), new Point(1, -1), new Point(0, 2), new Point(1, 2)
	};

	private static bool HasResources(Point p, List<Point> plots, List<Point> quarries,
		DXGridLayerEnum<ZXMapLayerObjectType> objects, DXNoyseLayer free, DXNoyseLayer stone)
	{
		// ZXRules and GetResourcesCost6: both harvest ceil(0.5 * cells) in an expanded
		// rectangle. Require 3 stone (radius 2) and 8 wood (radius 3) simultaneously.
		quarries.Clear();
		foreach (Point offset in plots)
		{
			int x = p.X + offset.X, y = p.Y + offset.Y;
			if (BesideStone(x, y, stone) && ClearPlot(p, x, y, free, stone) &&
				stone.GetTotalValueOnArea(x - 2, y - 2, 6, 6) >= 5) quarries.Add(offset);
		}
		if (quarries.Count == 0) return false;
		foreach (Point offset in plots)
		{
			int x = p.X + offset.X, y = p.Y + offset.Y;
			if (!BesideTrees(x, y, objects) || !ClearPlot(p, x, y, free, stone)) continue;
			int trees = 0;
			for (int i = x - 3; i < x + 5; i++)
				for (int j = y - 3; j < y + 5; j++)
					if (objects[i, j] == ZXMapLayerObjectType.Tree) trees++;
			if (trees < 15) continue;
			// The two 2x2 buildings must also leave a one-cell gap between them.
			foreach (Point q in quarries)
				if (Math.Abs(offset.X - q.X) >= 3 || Math.Abs(offset.Y - q.Y) >= 3) return true;
		}
		return false;
	}

	private static bool BesideStone(int x, int y, DXNoyseLayer stone)
	{
		foreach (Point edge in Edges)
			if (stone[x + edge.X, y + edge.Y] != 0) return true;
		return false;
	}

	private static bool BesideTrees(int x, int y, DXGridLayerEnum<ZXMapLayerObjectType> objects)
	{
		foreach (Point edge in Edges)
			if (objects[x + edge.X, y + edge.Y] == ZXMapLayerObjectType.Tree) return true;
		return false;
	}

	private static bool ClearPlot(Point p, int x, int y, DXNoyseLayer free, DXNoyseLayer stone)
	{
		// Keep a continuous powered approach; a globally reachable tile could be across water.
		return stone.IsAreaWithValue(new Rectangle(x, y, 2, 2), 0) &&
			free.IsAreaWithValue(Rectangle.FromLTRB(Math.Min(p.X, x), Math.Min(p.Y, y),
				Math.Max(p.X + 1, x + 2), Math.Max(p.Y + 1, y + 2)), 1);
	}
}
