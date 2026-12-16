using System.Drawing;
using DXVision;
using ZX;
using ZX.GameSystems;

internal static class ZXColonyPreview
{
	// The lobby serializes generation with match startup. No renderer calls on this worker.
	internal static Bitmap Generate(CoopSetup setup, PointF[] starts)
	{
		DXSimulationRandom.Reset(setup.Seed);
		DXSimulationRandom.Enter();
		try
		{
			var level = ZXRandomLevelGenerator.DoAction186(ZXCoop.MapParameters(setup, starts.Length));
			var map = ((ZXLevelExtension)level.Extension).MapDrawer;
			var area = level.PlayableArea;
			foreach (var entity in map.ExtraEntities)
			{
				if (!(entity is ZX.Entities.CommandCenter center)) continue;
				var p = DXWorldGrid.ScenePointFromWorldCell(center.Cell);
				starts[center.Colony] = new PointF((p.X - area.X) / area.Width, (p.Y - area.Y) / area.Height);
			}
			return ZXTerrainPreview.Draw(map, area);
		}
		finally
		{
			DXWorldGrid.Clear();
			DXSimulationRandom.Exit();
		}
	}
}
