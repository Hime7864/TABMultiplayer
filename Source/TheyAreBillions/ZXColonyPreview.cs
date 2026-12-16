using System.Collections.Generic;
using System.Drawing;
using DXVision;
using ZX;
using ZX.GameSystems;

internal static class ZXColonyPreview
{
	// The lobby serializes generation with match startup. No renderer calls on this worker.
	internal static (Bitmap Image, int Cells, string Blocked) Generate(CoopSetup setup, PointF[] starts)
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
			void Mark(List<DXEntity> entities)
			{
				foreach (var entity in entities)
				{
					if (entity is not ZX.Entities.CommandCenter center) continue;
					var p = DXWorldGrid.ScenePointFromWorldCell(center.CellX, center.CellY, level.NCells);
					starts[center.Colony] = new PointF((p.X - area.X) / area.Width, (p.Y - area.Y) / area.Height);
				}
			}
			if (blocked == null)
			{
				Mark(level.Entities);
				Mark(map.ExtraEntities);
			}
			return (ZXTerrainPreview.Draw(map, area, level.Entities), level.NCells, blocked);
		}
		finally
		{
			DXWorldGrid.Clear();
			DXSimulationRandom.Exit();
		}
	}
}
