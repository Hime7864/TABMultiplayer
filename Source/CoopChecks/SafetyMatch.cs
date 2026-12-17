#if COLONY_CHECK
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using DXVision.GUI;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;

internal static partial class ZXCoop
{
	private static Farm safetyFarm;
	private static WallWood safetyWall;
	private static Point safetyCell;
	private static int safetyCoverTurn;
	private static bool clearedBeforeDraw, revealedBeforeDraw;
	private static ZXWindow safetyDialog;

	private static void CheckSafety(int turn)
	{
		if (PlayerCount < 2 || endAt < 64) throw new InvalidDataException("Safety requires two colonies and at least 64 turns");
		if (turn < 4) return;
		var center = ZXColonySurvival.Center(1);
		var game = DXGame.Current;
		using var scope = ZXColonies.Use(center.Colony);
		if (turn == 4 || turn == 34)
		{
			using var view = DXSimulationRandom.Presentation();
			var local = ZXColonySurvival.Center(ZXColonies.Local);
			DXScene.Current.SetCameraCenter(DXWorldGrid.ScenePointFromWorldPoint(local.Position), 18f);
		}
		if (turn == 4)
		{
			var plot = Site(Build.GetBuild(typeof(Farm)), center);
			safetyFarm = PlaceSafetyFarm(center, plot);
		}
		if (turn >= 6 && safetyCoverTurn == 0 && safetyFarm.IsIAFrameModule(30)) CoverSafetyCrop(center, turn);
		if (turn == safetyCoverTurn + 1)
		{
			if (!clearedBeforeDraw) throw new InvalidDataException("Covered crop remained a farm destination after the farmer tick");
			var plot = new ZXCommandTarget();
			plot.DoAction505(safetyFarm.CellArea);
			safetyWall.RemoveFromScene();
			safetyWall.Dispose();
			safetyFarm.RemoveFromScene();
			safetyFarm.Dispose();
			safetyFarm = PlaceSafetyFarm(center, plot);
			Record($"Covered crop at {safetyCell} left the grid before draw on tick {game.IAIterationInt}; rebuilt farm on the same plot");
		}

		var state = ZXLevelState.GetInstance();
		var path = ZXSystem_PathFinder.Instance;
		if (turn == 32)
		{
			if (!clearedBeforeDraw || state.ShowFullMap || !path.FogEnabled || path.GetFlag137(Point.Empty))
				throw new InvalidDataException("Missing crop coverage or unexplored terrain before telescope upgrade");
			Build.GetEntity4(center, default, typeof(TheGreatTelescope), true, false, null);
			var upgrade = center.GetComponent<CBuildable>();
			if (!center.TelescopeEnabled || !center.IsBeingBuilt || upgrade == null)
				throw new InvalidDataException("Telescope upgrade did not start on colony 2");
			// Skip the expense and wait, not the final progress update or the completion callback.
			upgrade.BuildingFactor = 0.99999994f;
		}
		if (turn >= 32 && turn <= 34 && (!center.IsBeingBuilt || state.ShowFullMap || !path.FogEnabled))
			throw new InvalidDataException("Telescope revealed terrain before construction completed");
		if (turn == 34)
		{
			// Inside the network pump, finish posts run after logic and before rendering.
			game.InvokeOnFinishFrame(() =>
			{
				bool visible = DXScene.Current.CameraArea.Contains(DXWorldGrid.ScenePointFromWorldPoint(center.Position));
				revealedBeforeDraw = !game.Paused && visible == (ZXColonies.Local == 1) && !center.IsBeingBuilt && !center.HasComponent<CBuildable>() &&
					state.ShowFullMap && !path.FogEnabled && !path.ShadowEnabled && path.GetFlag137(Point.Empty) && path.GetFlag11(Point.Empty);
				Record($"Telescope tick {game.IAIterationInt}: center in view={visible}, full map={state.ShowFullMap}, fog={path.FogEnabled}, shadow={path.ShadowEnabled}");
			});
		}
		if (turn == 35)
		{
			if (!revealedBeforeDraw) throw new InvalidDataException("Telescope reveal was not committed on its completion tick");
			using var ui = DXSimulationRandom.Presentation();
			if (ZXColonies.Local == 1)
			{
				if (!DXModalScreen.IsInModal || DXModalScreen.CurrentModalObject is not ZXWindow wonder)
					throw new InvalidDataException("Local telescope completion notification missing");
				wonder.DoAction546(null);
			}
			if (ZXColonies.Local == 0)
			{
				// Exercise the same close handler without waiting for the fade on a batched run.
				safetyDialog = new ZXWindow("Safety", ZXWindow.TWindowType.MessageBox);
				safetyDialog.DoAction838(null, ZXWindowAnimationType.None);
				if (game.Paused) throw new InvalidDataException("Local dialog paused the simulation");
				TogglePause();
			}
		}
		if (turn == 50)
		{
			if (!session.Paused || !game.Paused) throw new InvalidDataException("Party pause missing with local dialog open");
			if (ZXColonies.Local == 0)
			{
				using var ui = DXSimulationRandom.Presentation();
				safetyDialog.DoAction546(null);
				if (!game.Paused) throw new InvalidDataException("Closing a local dialog undid the party pause");
				Record("Local close preserved the party pause");
				TogglePause();
			}
		}
		if (turn == endAt)
		{
			if (session.Paused || game.Paused || !revealedBeforeDraw || !state.ShowFullMap || path.FogEnabled || path.ShadowEnabled ||
				DXWorldGrid.EntitiesAtCell(safetyCell).Count(e => e.Template == CFarmer.GetEntityTemplate406()) != 1)
				throw new InvalidDataException("A delayed callback changed the rebuilt crop or telescope state");
			Record("Safety: one replacement crop, shared visibility retained");
		}
	}

	private static Farm PlaceSafetyFarm(CommandCenter center, ZXCommandTarget plot)
	{
		return Build.GetEntity4(center, plot, typeof(Farm), true, true, null) as Farm
			?? throw new InvalidDataException("Failed to place farm at " + plot.GetRect());
	}

	private static void CoverSafetyCrop(CommandCenter center, int turn)
	{
		var build = Build.GetBuild(typeof(WallWood));
		var field = safetyFarm.CellArea.Enlarge(safetyFarm.GetParams().ResourceCollectionRadius);
		var template = CFarmer.GetEntityTemplate406();
		for (int x = field.Left; x < field.Right; x++)
		for (int y = field.Top; y < field.Bottom; y++)
		{
			var crop = DXWorldGrid.EntitiesAtCell(x, y).FirstOrDefault(e => e.Template == template);
			if (crop == null) continue;
			var target = new ZXCommandTarget();
			target.DoAction505(new Rectangle(crop.Cell, build.Entity.CellSize));
			if (!ValidPlacement(build, target)) continue;
			safetyCell = crop.Cell;
			safetyCoverTurn = turn;
			safetyWall = Build.GetEntity4(center, target, typeof(WallWood), true, true, null) as WallWood
				?? throw new InvalidDataException("Failed to cover crop at " + safetyCell);
			var sprite = crop.SceneObject;
			DXGame.Current.InvokeOnFinishFrame(() =>
			{
				clearedBeforeDraw = !DXWorldGrid.IsAnyEntityOfTemplateAtCell(safetyCell, template) &&
					DXWorldGrid.EntitiesAtCell(safetyCell).Contains(safetyWall) && DXGame.Current.GetEntityByID(crop.ID) == null &&
					sprite.Scene == DXScene.Current && sprite.Animation.Animating;
			});
			return;
		}
		throw new InvalidDataException("Farm had no buildable crop in " + field);
	}
}
#endif
