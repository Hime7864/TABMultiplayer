using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using DXVision;
using ZX;
using ZX.Entities;
using ZX.GameSystems;

internal static class ZXTerrainPreview
{
	private const int FogColor = unchecked((int)0xff091210);
	// Terrain.png: one 128px band per theme, in enum order. Earth, meadow and
	// water repeat at 256x128. The right side holds 24px trees and cliffs in
	// four sizes, then the shore palette. Shared sprites occupy the bottom band.
	private const int Pitch = 1152, Shared = 768;
	private static readonly int[] Art = LoadAtlas();

	private static int[] LoadAtlas()
	{
		using var stream = typeof(ZXTerrainPreview).Assembly.GetManifestResourceStream("CoopArt.Terrain.png");
		using var image = new Bitmap(stream);
		var data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
		try
		{
			var pixels = new int[image.Width * image.Height];
			Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
			return pixels;
		}
		finally { image.UnlockBits(data); }
	}

	internal static unsafe Bitmap Draw(ZXMapDrawer map, RectangleF area, List<DXEntity> placed, ZXOpeningSight sight)
	{
		// At eight samples per scene unit the native ore, tree and infected art
		// keeps its scale. A local view never needs a world-sized render target.
		int width = sight == null ? 1080 : (int)(area.Width * 8);
		int height = sight == null ? 700 : (int)(area.Height * 8);
		var image = new Bitmap(width, height, PixelFormat.Format32bppArgb);
		var data = image.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, image.PixelFormat);
		try
		{
			var scene = new Scene(map, area, (int*)data.Scan0, data.Stride / 4, height, sight);
			scene.Ground();
			scene.Cells(minerals: false);
			scene.Landmarks(placed);
			scene.Landmarks(map.ExtraEntities);
			// Keep every vein visible, even behind a tall tree or under infected.
			scene.Cells(minerals: true);
			if (sight != null) scene.FogEdges();
		}
		finally { image.UnlockBits(data); }
		return image;
	}

	private struct Cover
	{
		public byte Grass, Depth;
	}

	// Manhattan distance from the bank, saturated at four tiles. One empty
	// border lets both sweeps and the sub-cell sampler use adjacent points.
	private static Cover[] Materials(ZXMapLayerTerrainType[,] terrain, Rectangle bounds, ZXOpeningSight sight)
	{
		int pitch = bounds.Height + 2;
		var field = new Cover[(bounds.Width + 2) * pitch];
		for (int x = bounds.Left; x < bounds.Right; x++)
		{
			int i = (x - bounds.Left + 1) * pitch + 1;
			for (int y = bounds.Top; y < bounds.Bottom; y++, i++)
			{
				// Do not let a hidden shore affect bilinear samples on a visible tile.
				if (sight != null && !sight.Visible(x, y)) continue;
				if (terrain[x, y] == ZXMapLayerTerrainType.Water)
					field[i].Depth = (byte)Math.Min(4, 1 + Math.Min(field[i - pitch].Depth, field[i - 1].Depth));
				else if (terrain[x, y] == ZXMapLayerTerrainType.Grass) field[i].Grass = 1;
			}
		}
		for (int i = pitch * (bounds.Width + 1) - 2; i > pitch; i--)
			if (field[i].Depth > 1)
				field[i].Depth = (byte)Math.Min(field[i].Depth, 1 + Math.Min(field[i + pitch].Depth, field[i + 1].Depth));
		return field;
	}

	// Straight-alpha source, opaque destination. Mix red and blue in parallel.
	private static int Blend(int back, int front, int alpha)
	{
		const int rb = 0xff00ff, g = 0xff00;
		int inverse = 256 - alpha;
		return unchecked((int)0xff000000) |
			((((back & rb) * inverse + (front & rb) * alpha) >> 8) & rb) |
			((((back & g) * inverse + (front & g) * alpha) >> 8) & g);
	}

	// Visual variation only. Never consume a draw from the level's random stream.
	private static uint Variation(int x, int y)
	{
		uint v = (uint)x * 0x9e3779b9u + (uint)y * 0x85ebca6bu;
		v = (v ^ (v >> 16)) * 0x7feb352du;
		return v ^ (v >> 15);
	}

	private readonly unsafe struct Scene
	{
		private readonly ZXMapDrawer map;
		private readonly int* pixels;
		private readonly int Width, Height, band, scale;
		private readonly ZXOpeningSight sight;
		private readonly float originX, originY, halfWidth, halfHeight;

		internal Scene(ZXMapDrawer map, RectangleF area, int* pixels, int stride, int height, ZXOpeningSight sight)
		{
			this.map = map;
			this.pixels = pixels;
			this.sight = sight;
			Width = stride;
			Height = height;
			band = ((int)map.ThemeType - 1) * 128;
			// Same isometric projection as ScenePointFromWorldCell, without using
			// the live grid. Select art by projected cell size, not padded NCells.
			originX = (map.NCells * .5f - area.X) * Width / area.Width;
			originY = -area.Y * Height / area.Height;
			halfWidth = .70710677f * Width / area.Width;
			halfHeight = .5f * Height / area.Height;
			scale = halfWidth switch { > 4.6f => 0, > 3.75f => 1, > 3f => 2, _ => 3 };
		}

		internal void Ground()
		{
			var bounds = sight?.Bounds ?? new Rectangle(0, 0, map.NCells, map.NCells);
			int pitch = bounds.Height + 2, palette = (band + 96) * Pitch + 768;
			var field = Materials(map.LayerTerrain.Cells, bounds, sight);
			float dx = .5f / halfWidth, dy = .5f / halfHeight;
			for (int y = 0; y < Height; y++)
			{
				int* row = pixels + y * Width;
				float sum = (y + .5f - originY) * dy - .5f;
				int pattern = (band + (y & 127)) * Pitch;
				for (int x = 0; x < Width; x++)
				{
					// Bilinear coverage at pixel centers. Only the material boundaries
					// get a little grain; solid interiors and all cell anchors stay put.
					float diff = (x + .5f - originX) * dx;
					float a = sum + diff, b = sum - diff;
					if (sight != null && (a < 0 || b < 0 || a >= map.NCells || b >= map.NCells ||
						!sight.Visible((int)(a + .5f), (int)(b + .5f))))
					{
						row[x] = FogColor;
						continue;
					}
					int i = ((int)a - bounds.Left + 1) * pitch + (int)b - bounds.Top + 1;
					float u = a - (int)a, v = b - (int)b;
					var nw = field[i];
					var ne = field[i + pitch];
					var sw = field[i + 1];
					var se = field[i + pitch + 1];
					float depth = (nw.Depth * (1 - u) + ne.Depth * u) * (1 - v) + (sw.Depth * (1 - u) + se.Depth * u) * v;
					int tile = pattern + (x & 255);
					float noise = ((int)(Variation(x, y) & 255) - 128) * .00074f;
					if (depth > 0 && depth < 1) depth += noise;
					int water = Art[tile + 512];
					if (depth > .36f)
					{
						if (depth < 4) water = Blend(water, Art[palette + 3], (int)((4 - depth) * 49));
						if (depth < .98f) water = Blend(water, Art[palette + 2], (int)((.98f - depth) * 295));
						if (depth >= .64f)
						{
							row[x] = water;
							continue;
						}
					}
					float grass = (nw.Grass * (1 - u) + ne.Grass * u) * (1 - v) + (sw.Grass * (1 - u) + se.Grass * u) * v;
					if (grass > 0 && grass < 1) grass += noise;
					int land = grass <= .08f ? Art[tile] : grass >= .92f ? Art[tile + 256] :
						Blend(Art[tile], Art[tile + 256], (int)((grass - .08f) * 304));
					if (depth > 0) land = Blend(land, Art[palette], (int)(depth * 340));
					if (depth > .21f) land = Blend(land, Art[palette + 1], Math.Min(210, (int)((depth - .21f) * 775)));
					if (depth > .36f) land = Blend(land, water, (int)((depth - .36f) * 914));
					row[x] = land;
				}
			}
		}

		// Clip sprite overhang and shade the last visible cell. Outside of sight
		// every pixel is identical, including anything beyond a world boundary.
		internal void FogEdges()
		{
			for (int y = 0; y < Height; y++)
			{
				int* row = pixels + y * Width;
				float sum = (y + .5f - originY) * (.5f / halfHeight);
				for (int x = 0; x < Width; x++)
				{
					if (row[x] == FogColor) continue;
					float diff = (x + .5f - originX) * (.5f / halfWidth);
					float a = sum + diff, b = sum - diff;
					int u = (int)a, v = (int)b;
					if (!sight.Visible(u, v))
					{
						row[x] = FogColor;
						continue;
					}
					float distance = 1f;
					if (!sight.Visible(u - 1, v)) distance = a - u;
					if (!sight.Visible(u + 1, v)) distance = Math.Min(distance, u + 1 - a);
					if (!sight.Visible(u, v - 1)) distance = Math.Min(distance, b - v);
					if (!sight.Visible(u, v + 1)) distance = Math.Min(distance, v + 1 - b);
					if (distance < 1) row[x] = Blend(FogColor, row[x], (int)(distance * 256));
				}
			}
		}

		internal void Cells(bool minerals)
		{
			var objects = map.LayerObjects.Cells;
			var infected = map.LayerZombies.Cells;
			int n = map.NCells;
			// x + y is scene depth. Walk each diagonal from the back of the map
			// forward, clipping the unused corners of the square storage grid.
			for (int sum = 0; sum <= 2 * (n - 1); sum++)
			{
				float py = originY + (sum + 1) * halfHeight;
				if (py < -8 || py >= Height + 18) continue;
				int left = Math.Max(Math.Max(0, sum - n + 1), (int)((sum - (originX + 12) / halfWidth) * .5f));
				int right = Math.Min(Math.Min(sum, n - 1), (int)((sum + (Width + 12 - originX) / halfWidth) * .5f));
				for (int x = left; x <= right; x++)
				{
					int y = sum - x;
					if (sight != null && !sight.Visible(x, y)) continue;
					var feature = objects[x, y];
					if (minerals != (feature >= ZXMapLayerObjectType.MineralGold)) continue;
					if (feature == ZXMapLayerObjectType.None && infected[x, y] == ZXMapLayerZombies.None) continue;
					float px = originX + (x - y) * halfWidth;
					uint hash = Variation(x, y);
					int variant = (int)(hash & 7);
					float jitter = ((int)((hash >> 8) & 255) - 128) * .0025f;
					if (minerals)
					{
						int ore = feature - ZXMapLayerObjectType.MineralGold;
						Small(px, py, 3 * ore + variant % 3);
					}
					else if (feature == ZXMapLayerObjectType.None)
					{
						// A red fleck per occupied cell, never a diamond-sized fill.
						Small(px + jitter * halfWidth, py + ((int)(hash >> 24) - 128) * .003f * halfHeight, 10 + variant % 3);
					}
					else if (feature == ZXMapLayerObjectType.Tree)
						Small(px + jitter * halfWidth, py, variant, themed: true);
					else
					{
						// Use a single larger crag only over an intact 2x2 footprint.
						int a = x & ~1, b = y & ~1;
						bool block = (sight == null || sight.Visible(a, b) && sight.Visible(a+1, b) && sight.Visible(a, b+1) && sight.Visible(a+1, b+1)) &&
							objects[a, b] == ZXMapLayerObjectType.Mountain && objects[a + 1, b] == ZXMapLayerObjectType.Mountain &&
							objects[a, b + 1] == ZXMapLayerObjectType.Mountain && objects[a + 1, b + 1] == ZXMapLayerObjectType.Mountain;
						if (block && (x != a || y != b)) continue;
						Small(px + jitter * halfWidth, py + (block ? halfHeight : 0), (block ? 12 : 8) + variant % 4, themed: true);
					}
				}
			}
		}

		internal void Landmarks(List<DXEntity> entities)
		{
			foreach (var entity in entities)
			{
				if (sight != null && (!sight.Visible(entity.CellX, entity.CellY) ||
					entity is ZXEntity { Team: ZXTeamType.Player } actor && actor.Colony != sight.Colony)) continue;
				var p = entity.Position;
				float x = originX + (p.X - p.Y) * halfWidth;
				float y = originY + (p.X + p.Y) * halfHeight;
				if (entity is OilSource) Small(x, y, 9);
				else if (entity is Zombie) Small(x, y, entity is ZombieGiant ? 14 : 13);
				else
				{
					int index = entity switch
					{
						DoomBuildingSmall => 0, DoomBuildingMedium => 2, DoomBuildingLarge => 4,
						Building and not CommandCenter => 6,
						_ when map.ThemeType == ZXMapThemeType.VO && entity.TemplateName == "VolcanoSmallA" => 7,
						_ => -1
					};
					if (index < 0) continue;
					if (index < 6) index += (int)(Variation(entity.CellX, entity.CellY) & 1);
					Stamp((int)(x + .5f) - 24, (int)(y + .5f) - 32, 384 + (scale % 2) * 384 + index * 48, Shared + (scale / 2) * 48, 48);
				}
			}
		}

		private void Small(float x, float y, int index, bool themed = false)
		{
			int sourceX = (themed ? 768 : 0) + index * 24;
			int sourceY = (themed ? band : Shared) + scale * 24;
			Stamp((int)(x + .5f) - 12, (int)(y + .5f) - 17, sourceX, sourceY, 24);
		}

		private void Stamp(int x, int y, int sourceX, int sourceY, int size)
		{
			int left = Math.Max(0, -x), right = Math.Min(size, Width - x);
			int bottom = Math.Min(size, Height - y);
			for (int j = Math.Max(0, -y); j < bottom; j++)
			{
				int* row = pixels + (y + j) * Width + x;
				int offset = (sourceY + j) * Pitch + sourceX;
				for (int i = left; i < right; i++)
				{
					int color = Art[offset + i];
					int alpha = (int)((uint)color >> 24);
					if (alpha != 0) row[i] = alpha == 255 ? color : Blend(row[i], color, alpha);
				}
			}
		}
	}
}
