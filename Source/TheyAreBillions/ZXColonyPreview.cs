using System.Collections.Generic;
using System.Drawing;
using DXVision;
using ZX;
using ZX.GameSystems;

internal static class ZXColonyPreview
{
	// The lobby serializes generation with match startup. No renderer calls on this worker.
	internal static (Bitmap Image, int Cells, string Blocked) Generate(CoopSetup setup, PointF[] starts, byte? viewer)
	{
		DXSimulationRandom.Reset(setup.Seed);
		DXSimulationRandom.Enter();
		try
		{
			string blocked = null;
			var level = setup.IsWorkshop
				? ZXCoopWorkshop.Load(setup, starts.Length, out _, out _, out blocked)
				: ZXRandomLevelGenerator.DoAction186(ZXCoop.MapParameters(setup, starts.Length));
			var map = ((ZXLevelExtension)level.Extension).MapDrawer;
			var area = level.PlayableArea;
			Point? home = null;
			void Mark(List<DXEntity> entities)
			{
				foreach (var entity in entities)
				{
					if (entity is not ZX.Entities.CommandCenter center) continue;
					if (center.Colony == viewer) home = center.Cell;
					var p = DXWorldGrid.ScenePointFromWorldCell(center.CellX, center.CellY, level.NCells);
					starts[center.Colony] = new PointF((p.X - area.X) / area.Width, (p.Y - area.Y) / area.Height);
				}
			}
			if (blocked == null)
			{
				Mark(level.Entities);
				Mark(map.ExtraEntities);
			}
			ZXOpeningSight sight = null;
			if (viewer.HasValue)
			{
				// No usable start means no preview, never a fallback to unrestricted terrain.
				if (home == null)
					return (null, level.NCells, blocked ?? "No Command Center for this colony.");
				sight = new ZXOpeningSight(level, viewer.Value, home.Value);
				area = sight.Area;
			}
			var image = ZXTerrainPreview.Draw(map, area, level.Entities, sight);
#if COLONY_CHECK
			ZXCoop.CheckPreviewImage(sight, image);
#endif
			return (image, level.NCells, blocked);
		}
		finally
		{
			DXWorldGrid.Clear();
			DXSimulationRandom.Exit();
		}
	}
}
