using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using ZX;
using ZX.Entities;
using ZX.GameSystems;

// A fixed camera in colony-relative coordinates. It never pans to fit the
// playable area or other colonies, even if the start is against a map edge.
internal sealed class ZXOpeningSight
{
	private const int Radius = 40, Side = 2 * Radius + 1;
	private const uint Seen = 1, Opaque = 2;
	private readonly uint[,] cells = new uint[Side, Side];
	private readonly int left, top;
	internal readonly Point Center;
	internal readonly RectangleF Area;
	internal readonly Rectangle Bounds;
	internal readonly byte Colony;

	internal ZXOpeningSight(DXLevel level, byte colony, Point center)
	{
		Center = center;
		Colony = colony;
		left = center.X - Radius;
		top = center.Y - Radius;
		Bounds = Rectangle.Intersect(new Rectangle(left, top, Side, Side), new Rectangle(0, 0, level.NCells, level.NCells));
		var p = DXWorldGrid.ScenePointFromWorldCell(center.X, center.Y, level.NCells);
		Area = new RectangleF(p.X - 27, p.Y - 17.5f, 54, 35);
		var extension = (ZXLevelExtension)level.Extension;
		var map = extension.MapDrawer;
		var theme = map.GetMapTheme();
		bool mountains = (theme.TemplateMountainPiece1.BlockCellMask & Opaque) != 0;
		bool trees = false;
		foreach (var tree in theme.TemplateDicForTreesOnGround.Keys)
			if ((tree.BlockCellMask & Opaque) != 0) { trees = true; break; }
		if (mountains || trees)
		{
			for (int x = Bounds.Left; x < Bounds.Right; ++x)
				for (int y = Bounds.Top; y < Bounds.Bottom; ++y)
					if (mountains && map.LayerObjects[x & ~1, y & ~1] == ZXMapLayerObjectType.Mountain ||
						trees && map.LayerObjects[x, y] == ZXMapLayerObjectType.Tree)
						cells[x - left, y - top] = Opaque;
		}
		Block(level.Entities);
		Block(map.ExtraEntities);
		Reveal(level.Entities, extension);
		Reveal(map.ExtraEntities, extension);
	}

	private void Block(List<DXEntity> entities)
	{
		foreach (var entity in entities)
		{
			if (entity.PhysicalType != DXBodyType.Static || entity.Template == null || (entity.PathfindingBlockMask & Opaque) == 0) continue;
			var area = entity.CellArea;
			for (int x = Math.Max(left, area.Left); x < Math.Min(left + Side, area.Right); ++x)
				for (int y = Math.Max(top, area.Top); y < Math.Min(top + Side, area.Bottom); ++y)
					cells[x - left, y - top] = Opaque;
		}
	}

	private void Reveal(List<DXEntity> entities, ZXLevelExtension extension)
	{
		foreach (var entity in entities)
		{
			// OnLoad hasn't attached CMapWatcher yet. Use the same player actors
			// and watch stats, without loading a scene or running Workshop scripts.
			if (entity is not ZXEntity { Enabled: true, Team: ZXTeamType.Player } actor || actor.Colony != Colony ||
				actor is Colonist or WorkerRunner or RevealMap or Structure { IsBeingBuilt: true }) continue;
			var source = new Point(actor.CellX - left, actor.CellY - top);
			if ((uint)source.X >= Side || (uint)source.Y >= Side) continue;
			var stats = ZXGame.GetInstance().Dictionary11[actor.Template.Name];
			if (stats.WatchRange <= 0) continue;
			int reach = stats.WatchRange + actor.RangeBonus + extension.ExtraBonusWatchRadius + 1;
			int depth = extension.MaxOpaqueCellsVisible;
			for (int x = Math.Max(Bounds.Left - left, source.X - reach); x < Math.Min(Bounds.Right - left, source.X + reach); ++x)
				for (int y = Math.Max(Bounds.Top - top, source.Y - reach); y < Math.Min(Bounds.Bottom - top, source.Y + reach); ++y)
				{
					int dx = x - source.X, dy = y - source.Y;
					if (dx*dx + dy*dy >= reach*reach || (cells[x, y] & Seen) != 0) continue;
					if (stats.WatchThroughOpaque || DXWorldGrid.IsCellVisibleThoughOpaqueFrom(cells, source, new Point(x, y), Opaque, depth))
						cells[x, y] |= Seen;
				}
		}
	}

	internal bool Visible(int x, int y)
	{
		x -= left;
		y -= top;
		return (uint)x < Side && (uint)y < Side && (cells[x, y] & Seen) != 0;
	}
}
