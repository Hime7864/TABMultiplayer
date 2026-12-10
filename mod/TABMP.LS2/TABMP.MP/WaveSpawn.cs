using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// Where a colony's share of a wave appears (<see cref="WaveSplit"/>): instead of the map edge's generator, a spot out
/// on the wave's side of that colony - from its command center towards the generator, beyond the colony's outermost
/// structure plus a margin that grows with the map (40-70 cells), inside the playable area, on a free cell that the
/// colony's command center can be walked to from (no water or mountains between; the players' own walls and buildings
/// count as passable, the zombies break them), nearer to that colony's command center than to any other, and away from
/// every player's structures and units. The share then walks to its own colony (its nearest one).
/// <para>Determinism: worked out when the wave fires (in the systems' update, one thread, before the entity updates)
/// from simulation state only - the grid, the playable area, the owners, entity cells - in integer arithmetic, with
/// candidates taken in a fixed order (angle from the wave's side, distance, cell); each zombie's cell comes from a
/// hash of its id. Nothing a player sees (fog, camera) is used. Nothing is kept beyond the wave: after a reload the
/// rest of a wave still being made comes from its generator on every PC.</para>
/// </summary>
internal static class WaveSpawn
{
	/// <summary>One colony's share from one generator.</summary>
	internal sealed class Plan
	{
		public int Player;

		/// <summary>The generator's name (N, S, E, W...).</summary>
		public string Side;

		public Point Gen;

		public Point CC;

		/// <summary>The colony's outermost structure, cells from its command center.</summary>
		public int Reach;

		public Point Centre;

		/// <summary>Cells from the command center to the centre.</summary>
		public int Dist;

		/// <summary>The cells the zombies are spread over (null: they stay at the generator, see <see cref="Why"/>).</summary>
		public Point[] Cells;

		public string Why;

		public int Moved;

		/// <summary>Where the game had put the first zombie moved (packed x | y &lt;&lt; 32; -1: none), for the log.</summary>
		public long From = -1L;

		public override string ToString()
		{
			if (Cells == null)
			{
				return $"{Side}: at the generator {Gen} ({Why})";
			}
			long from = Interlocked.Read(ref From);
			return $"{Side}: centre ({Centre.X}, {Centre.Y}), {Dist} cells from its CC ({CC.X}, {CC.Y}) (colony reach {Reach}), {Cells.Length} cells" + ((from >= 0) ? $", instead of ({(int)(from & 0xFFFFFFFFu)}, {(int)(from >> 32)})" : "");
		}
	}

	/// <summary>A colony's walkable surroundings: the cells its command center can be reached from, in a box around it.</summary>
	private sealed class Region
	{
		public int X0;

		public int Y0;

		public int W;

		public int H;

		public bool[] In;

		public bool Has(int x, int y)
		{
			x -= X0;
			y -= Y0;
			if (x >= 0 && y >= 0 && x < W && y < H)
			{
				return In[y * W + x];
			}
			return false;
		}
	}

	/// <summary>The players' structures and units when a wave fires.</summary>
	internal sealed class Survey
	{
		private int _n;

		private uint[,] _grid;

		private DXLevel _level;

		/// <summary>Cells under a player's structure (passable for the walk check: the zombies break them).</summary>
		private bool[] _foot;

		/// <summary>The players' structures and units by 16-cell bucket.</summary>
		private List<Point>[] _near;

		private int _bn;

		private int[] _standing;

		private Point?[] _cc;

		private Rectangle[] _ccArea;

		private int[] _reach;

		private Region[] _regions;

		/// <summary>The margin beyond the colony's outermost structure.</summary>
		private int _margin;

		/// <summary>Null when there is nothing to work with (no grid, fewer than two command centers).</summary>
		public static Survey Take(int[] standing)
		{
			int n = DXWorldGrid.NCells;
			uint[,] grid = DXWorldGrid.Grid;
			DXLevel current = DXLevel.Current;
			Type structure = G.T("ZX.Entities.Structure");
			Type unit = G.T("ZX.Entities.Unit");
			if (n <= 0 || grid == null || current == null || structure == null || unit == null || standing.Length < 2)
			{
				return null;
			}
			int players = Colonies.Players;
			Survey survey = new Survey
			{
				_n = n,
				_grid = grid,
				_level = current,
				_foot = new bool[n * n],
				_bn = (n + 15) >> 4,
				_standing = standing,
				_cc = new Point?[players],
				_ccArea = new Rectangle[players],
				_reach = new int[players],
				_regions = new Region[players],
				_margin = Math.Max(40, Math.Min(70, n * 18 / 100))
			};
			survey._near = new List<Point>[survey._bn * survey._bn];
			int num = 0;
			foreach (int p in standing)
			{
				DXEntity dXEntity = Colonies.StandingCC(p);
				if (dXEntity != null && DXWorldGrid.ExistCell(dXEntity.Cell))
				{
					survey._cc[p] = dXEntity.Cell;
					survey._ccArea[p] = DXWorldGrid.CellAreaFromArea(dXEntity.Area);
					num++;
				}
			}
			if (num < 2)
			{
				return null;
			}
			long[] array = new long[players];
			foreach (DXEntity item in Engine.Entities(DXGame.Current))
			{
				if (item == null || item.Disposed)
				{
					continue;
				}
				int num2 = Ownership.Of(item);
				if (num2 < 0)
				{
					continue;
				}
				bool flag = structure.IsInstanceOfType(item);
				if (!flag && !unit.IsInstanceOfType(item))
				{
					continue;
				}
				Point cell = item.Cell;
				if (!DXWorldGrid.ExistCell(cell))
				{
					continue;
				}
				int num3 = (cell.Y >> 4) * survey._bn + (cell.X >> 4);
				(survey._near[num3] ?? (survey._near[num3] = new List<Point>())).Add(cell);
				if (!flag)
				{
					continue;
				}
				Rectangle rectangle = DXWorldGrid.CellAreaFromArea(item.Area);
				rectangle.Inflate(1, 1);
				int num4 = Math.Max(0, rectangle.Left);
				int num5 = Math.Min(n, rectangle.Right);
				int num6 = Math.Max(0, rectangle.Top);
				int num7 = Math.Min(n, rectangle.Bottom);
				for (int i = num6; i < num7; i++)
				{
					for (int j = num4; j < num5; j++)
					{
						survey._foot[i * n + j] = true;
					}
				}
				if (num2 < players && survey._cc[num2].HasValue)
				{
					array[num2] = Math.Max(array[num2], Dist2(cell, survey._cc[num2].Value));
				}
			}
			for (int k = 0; k < players; k++)
			{
				survey._reach[k] = ISqrt(array[k]);
			}
			return survey;
		}

		/// <summary>Where colony <paramref name="p"/>'s share from generator <paramref name="gen"/> appears.</summary>
		public Plan PlanFor(DXEntity gen, string side, int p)
		{
			Plan plan = new Plan
			{
				Player = p,
				Side = side,
				Gen = GenCell(gen)
			};
			if (p < 0 || p >= _cc.Length || !_cc[p].HasValue)
			{
				plan.Why = "no command center";
				return plan;
			}
			Point value = _cc[p].Value;
			plan.CC = value;
			int num = (plan.Reach = _reach[p]);
			int margin = _margin;
			// the wave's side: from the colony towards its generator (from the map's centre if the colony is on top of it)
			int num2 = plan.Gen.X - value.X;
			int num3 = plan.Gen.Y - value.Y;
			if ((long)num2 * (long)num2 + (long)num3 * (long)num3 < 256)
			{
				num2 = plan.Gen.X - _n / 2;
				num3 = plan.Gen.Y - _n / 2;
				if (num2 == 0 && num3 == 0)
				{
					num3 = -1;
				}
			}
			Region region = RegionOf(p, num + margin + margin / 2 + 12);
			if (region == null)
			{
				plan.Why = "no walkable ground at the command center";
				return plan;
			}
			// first beyond the outermost structure + the margin, well away from everyone; then nearer, less far from others
			Point? point = Find(p, value, num2, num3, num + margin, num + margin + margin / 2, margin * 3 / 5, region) ?? Find(p, value, num2, num3, num + margin / 2, num + margin, margin * 2 / 5, region);
			if (!point.HasValue)
			{
				plan.Why = "no free walkable cell on that side";
				return plan;
			}
			plan.Centre = point.Value;
			plan.Dist = ISqrt(Dist2(point.Value, value));
			plan.Cells = Cluster(point.Value, region);
			return plan;
		}

		/// <summary>The generator's cell: the game makes its zombies around its area's centre, in world cells.</summary>
		private static Point GenCell(DXEntity gen)
		{
			PointF pointF = gen.Position;
			if (gen.Template != null && (int)gen.Template.DrawingLayer <= 0)
			{
				pointF = DXWorldGrid.WorldPointFromScenePoint(pointF);
			}
			return new Point((int)pointF.X, (int)pointF.Y);
		}

		private bool Passable(int x, int y)
		{
			if (x <= 0 || y <= 0 || x >= _n - 1 || y >= _n - 1)
			{
				return false;
			}
			if ((_grid[x, y] & 1u) != 0)
			{
				return _foot[y * _n + x];
			}
			return true;
		}

		private bool Free(int x, int y)
		{
			if (x > 0 && y > 0 && x < _n - 1 && y < _n - 1 && _grid[x, y] == 0)
			{
				return _level.IsCellInPlayableArea(x, y);
			}
			return false;
		}

		/// <summary>Flood from the command center over passable cells, in a box of half-size <paramref name="half"/>.</summary>
		private Region RegionOf(int p, int half)
		{
			Region region = _regions[p];
			if (region != null)
			{
				return region;
			}
			Point value = _cc[p].Value;
			int num = Math.Max(0, value.X - half);
			int num2 = Math.Max(0, value.Y - half);
			int num3 = Math.Min(_n, value.X + half + 1);
			int num4 = Math.Min(_n, value.Y + half + 1);
			region = new Region
			{
				X0 = num,
				Y0 = num2,
				W = num3 - num,
				H = num4 - num2
			};
			region.In = new bool[region.W * region.H];
			int[] array = new int[region.W * region.H];
			int num5 = 0;
			int num6 = 0;
			Rectangle rectangle = _ccArea[p];
			rectangle.Inflate(3, 3);
			for (int i = Math.Max(num2, rectangle.Top); i < Math.Min(num4, rectangle.Bottom); i++)
			{
				for (int j = Math.Max(num, rectangle.Left); j < Math.Min(num3, rectangle.Right); j++)
				{
					int num7 = (i - num2) * region.W + (j - num);
					if (!region.In[num7] && Passable(j, i))
					{
						region.In[num7] = true;
						array[num6++] = num7;
					}
				}
			}
			if (num6 == 0)
			{
				return null;
			}
			while (num5 < num6)
			{
				int num8 = array[num5++];
				int num9 = num8 % region.W;
				int num10 = num8 / region.W;
				for (int k = 0; k < 4; k++)
				{
					int num11 = num9 + ((k == 0) ? 1 : ((k == 1) ? (-1) : 0));
					int num12 = num10 + ((k == 2) ? 1 : ((k == 3) ? (-1) : 0));
					if (num11 >= 0 && num12 >= 0 && num11 < region.W && num12 < region.H)
					{
						int num13 = num12 * region.W + num11;
						if (!region.In[num13] && Passable(num11 + num, num12 + num2))
						{
							region.In[num13] = true;
							array[num6++] = num13;
						}
					}
				}
			}
			_regions[p] = region;
			return region;
		}

		/// <summary>
		/// The first good cell in the band [<paramref name="rMin"/>, <paramref name="rMax"/>] around the command center,
		/// within 75 degrees of the wave's side, taken by angle (in steps of 1/16 of the tangent), distance and cell.
		/// </summary>
		private Point? Find(int p, Point cc, int dx, int dy, int rMin, int rMax, int away, Region region)
		{
			long num = (long)rMin * (long)rMin;
			long num2 = (long)rMax * (long)rMax;
			List<(long, long, int, int)> list = new List<(long, long, int, int)>();
			for (int i = -rMax; i <= rMax; i += 2)
			{
				int num3 = cc.Y + i;
				if (num3 <= 3 || num3 >= _n - 4)
				{
					continue;
				}
				for (int j = -rMax; j <= rMax; j += 2)
				{
					int num4 = cc.X + j;
					if (num4 <= 3 || num4 >= _n - 4)
					{
						continue;
					}
					long num5 = (long)j * (long)j + (long)i * (long)i;
					if (num5 < num || num5 > num2)
					{
						continue;
					}
					long num6 = (long)j * (long)dx + (long)i * (long)dy;
					if (num6 <= 0)
					{
						continue;
					}
					long num7 = Math.Abs((long)j * (long)dy - (long)i * (long)dx);
					// tan(angle) <= 3.732 (75 degrees)
					if (num7 * 1000 > num6 * 3732 || !region.Has(num4, num3) || !Free(num4, num3) || !Inside(num4, num3) || !Nearest(p, num4, num3, num5))
					{
						continue;
					}
					list.Add((num7 * 16 / num6, num5, num3, num4));
				}
			}
			list.Sort();
			foreach (var item in list)
			{
				if (Away(item.Item4, item.Item3, away))
				{
					return new Point(item.Item4, item.Item3);
				}
			}
			return null;
		}

		/// <summary>Well inside the playable area (3 cells).</summary>
		private bool Inside(int x, int y)
		{
			if (_level.IsCellInPlayableArea(x - 3, y - 3) && _level.IsCellInPlayableArea(x + 3, y - 3) && _level.IsCellInPlayableArea(x - 3, y + 3))
			{
				return _level.IsCellInPlayableArea(x + 3, y + 3);
			}
			return false;
		}

		/// <summary>Nearer to colony <paramref name="p"/>'s command center than to any other standing one.</summary>
		private bool Nearest(int p, int x, int y, long d2)
		{
			foreach (int item in _standing)
			{
				if (item != p && item < _cc.Length && _cc[item].HasValue && Dist2(new Point(x, y), _cc[item].Value) <= d2)
				{
					return false;
				}
			}
			return true;
		}

		/// <summary>No player's structure or unit within <paramref name="away"/> cells.</summary>
		private bool Away(int x, int y, int away)
		{
			long num = (long)away * (long)away;
			int num2 = Math.Max(0, (x - away) >> 4);
			int num3 = Math.Min(_bn - 1, (x + away) >> 4);
			int num4 = Math.Max(0, (y - away) >> 4);
			int num5 = Math.Min(_bn - 1, (y + away) >> 4);
			for (int i = num4; i <= num5; i++)
			{
				for (int j = num2; j <= num3; j++)
				{
					List<Point> list = _near[i * _bn + j];
					if (list == null)
					{
						continue;
					}
					foreach (Point item in list)
					{
						long num6 = item.X - x;
						long num7 = item.Y - y;
						if (num6 * num6 + num7 * num7 < num)
						{
							return false;
						}
					}
				}
			}
			return true;
		}

		/// <summary>Up to 96 free, walkable cells within 8 cells of the centre (flood order).</summary>
		private Point[] Cluster(Point c, Region region)
		{
			List<Point> list = new List<Point>(96) { c };
			HashSet<long> hashSet = new HashSet<long> { Pack(c.X, c.Y) };
			for (int i = 0; i < list.Count && list.Count < 96; i++)
			{
				Point point = list[i];
				for (int j = 0; j < 4 && list.Count < 96; j++)
				{
					int num = point.X + ((j == 0) ? 1 : ((j == 1) ? (-1) : 0));
					int num2 = point.Y + ((j == 2) ? 1 : ((j == 3) ? (-1) : 0));
					long num3 = (long)(num - c.X) * (long)(num - c.X) + (long)(num2 - c.Y) * (long)(num2 - c.Y);
					if (num3 <= 64 && hashSet.Add(Pack(num, num2)) && region.Has(num, num2) && Free(num, num2))
					{
						list.Add(new Point(num, num2));
					}
				}
			}
			return list.ToArray();
		}
	}

	/// <summary>Moves a zombie just made (not yet in the scene) to its share's cells: the cell and the spot in it from its id.</summary>
	public static void Place(DXEntity e, Plan plan)
	{
		Point[] cells = plan.Cells;
		if (cells == null || cells.Length == 0)
		{
			return;
		}
		ulong num = e.ID * 0x9E3779B97F4A7C15uL;
		num ^= num >> 29;
		num *= 0xBF58476D1CE4E5B9uL;
		num ^= num >> 32;
		Point point = cells[(int)(num % (ulong)cells.Length)];
		PointF position = e.Position;
		Interlocked.CompareExchange(ref plan.From, Pack((int)position.X, (int)position.Y), -1L);
		e.Position = new PointF((float)point.X + 0.2f + (float)((num >> 40) & 0xFF) * 0.0023f, (float)point.Y + 0.2f + (float)((num >> 48) & 0xFF) * 0.0023f);
		Interlocked.Increment(ref plan.Moved);
	}

	private static long Pack(int x, int y)
	{
		return (uint)x | ((long)y << 32);
	}

	private static long Dist2(Point a, Point b)
	{
		long num = a.X - b.X;
		long num2 = a.Y - b.Y;
		return num * num + num2 * num2;
	}

	private static int ISqrt(long v)
	{
		if (v <= 0)
		{
			return 0;
		}
		long num = (long)Math.Sqrt(v);
		while (num * num > v)
		{
			num--;
		}
		while ((num + 1) * (num + 1) <= v)
		{
			num++;
		}
		return (int)num;
	}
}
