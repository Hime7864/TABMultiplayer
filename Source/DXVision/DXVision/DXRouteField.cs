using System.Collections.Generic;
using System.Drawing;

namespace DXVision;

// Optimal routes from every cell to one destination. A wave shares a single
// search instead of repeating a map-wide one per infected. Costs and corner
// rules match PathFinderFast. The result depends only on the current grid, so
// peers agree no matter when, or how often, each of them rebuilds it.
internal sealed class DXRouteField
{
	private const int Straight = 100, Diagonal = 141;
	private const int Blocked = -1, Unreached = int.MaxValue;

	// Opposite directions differ only in the lowest bit.
	private static readonly int[] StepX = { 0, 0, 1, -1, 1, -1, 1, -1 };
	private static readonly int[] StepY = { -1, 1, 0, 0, -1, 1, 1, -1 };

	private readonly uint[,] grid;
	private readonly uint mask;
	private readonly Point destination;
	private readonly int size, stride;
	// A blocked border spares every neighbor a bounds check.
	private readonly int[] cost;
	private readonly byte[] toward;
	private readonly int[] offset = new int[8], sideX = new int[8], sideY = new int[8];
	// No edge exceeds Diagonal, so pending costs always fit this ring.
	private readonly List<int>[] ring = new List<int>[Diagonal + 1];
	private bool stale = true;

	internal DXRouteField(uint[,] grid, uint mask, Point destination)
	{
		this.grid = grid;
		this.mask = mask;
		this.destination = destination;
		size = grid.GetLength(0);
		stride = size + 2;
		cost = new int[stride * stride];
		toward = new byte[cost.Length];
		for (int i = 0; i < 8; i++)
		{
			sideX[i] = StepX[i] * stride;
			sideY[i] = StepY[i];
			offset[i] = sideX[i] + sideY[i];
		}
		for (int i = 0; i < ring.Length; i++) ring[i] = new List<int>();
	}

	internal bool Serves(uint blockMask, Point target) => blockMask == mask && target == destination;

	internal void CellChanged(uint bits)
	{
		if ((bits & mask) != 0) stale = true;
	}

	private int Index(Point cell) => (cell.X + 1) * stride + cell.Y + 1;

	private static int Weight(int direction) => direction < 4 ? Straight : Diagonal;

	// Never cut a blocked corner.
	private bool Open(int cell, int direction) => direction < 4 ||
		cost[cell + sideX[direction]] != Blocked && cost[cell + sideY[direction]] != Blocked;

	private void Build()
	{
		stale = false;
		for (int i = 0; i < cost.Length; i++) cost[i] = Blocked;
		for (int x = 0; x < size; x++)
		{
			int cell = (x + 1) * stride + 1;
			for (int y = 0; y < size; y++, cell++)
				if ((grid[x, y] & mask) == 0) cost[cell] = Unreached;
		}
		int origin = Index(destination);
		if (cost[origin] == Blocked) return;
		cost[origin] = 0;
		ring[0].Add(origin);
		int pending = 1;
		for (int reached = 0; pending > 0; reached++)
		{
			var bucket = ring[reached % ring.Length];
			for (int i = 0; i < bucket.Count; i++)
			{
				int cell = bucket[i];
				if (cost[cell] != reached) continue; // superseded by a shorter route
				for (int direction = 0; direction < 8; direction++)
				{
					int next = cell + offset[direction];
					int total = reached + Weight(direction);
					if (total >= cost[next] || !Open(cell, direction)) continue;
					cost[next] = total;
					toward[next] = (byte)(direction ^ 1);
					ring[total % ring.Length].Add(next);
					pending++;
				}
			}
			pending -= bucket.Count;
			bucket.Clear();
		}
	}

	private bool Descends(int cell, int direction)
	{
		int next = cost[cell + offset[direction]];
		return next != Blocked && next != Unreached && next + Weight(direction) == cost[cell] && Open(cell, direction);
	}

	// The turning points after start, then the destination. Null if unconnected.
	internal List<Point> Route(Point start)
	{
		if ((uint)start.X >= size || (uint)start.Y >= size) return null;
		if (stale) Build();
		int cell = Index(start), direction = -1;
		if (cost[cell] == Blocked)
		{
			// An actor shoved into an obstacle may still leave it.
			int best = Unreached;
			for (int i = 0; i < 8; i++)
			{
				int next = cost[cell + offset[i]];
				if (next == Blocked || next == Unreached || next + Weight(i) >= best || !Open(cell, i)) continue;
				best = next + Weight(i);
				direction = i;
			}
			if (direction < 0) return null;
		}
		else if (cost[cell] == Unreached) return null;
		else if (cost[cell] != 0) direction = toward[cell];

		var route = new List<Point>();
		Point at = start;
		while (at != destination)
		{
			at.X += StepX[direction];
			at.Y += StepY[direction];
			cell += offset[direction];
			// Of equally short routes take the one with the fewest turns.
			if (cost[cell] == 0 || Descends(cell, direction)) continue;
			route.Add(at);
			direction = toward[cell];
		}
		route.Add(destination);
		return route;
	}
}
