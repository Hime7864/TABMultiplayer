#if COLONY_CHECK
using System;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Editor;
using ZX.Entities;

// Orders apply while the party is paused, but no tick runs their deferred work.
internal static partial class ZXCoop
{
	private static ulong pausedUpgrade, pausedCancel;
	private static int pausedWood;
	private static ZXCommandTarget pausedPlot;

	private static void Pick(ZXEntity actor)
	{
		CSelectable.DoAction158();
		actor.GetSelectable().Selected = true;
	}

	private static int WoodCost(Type type, CommandCenter center) => Build.GetBuild(type).GetResourcesCost(center).Value.Wood;

	// Site() also accepts plots that would replace one of the colony's own walls or traps.
	private static ZXCommandTarget Plot(Build build, CommandCenter center)
	{
		var size = build.Entity.CellSize;
		for (int r = 3; r <= 10; r++)
		for (int x = -r; x <= r; x++)
		for (int y = -r; y <= r; y++)
		{
			var area = new Rectangle(center.Cell.Add(x, y), size);
			if (Math.Max(Math.Abs(x), Math.Abs(y)) != r || DXWorldGrid.EntitiesAtCellArea(area, 2048u).Any()) continue;
			var target = new ZXCommandTarget();
			target.DoAction505(area);
			if (ValidPlacement(build, target)) return target;
		}
		throw new InvalidDataException("No free plot for " + build.EntityType.Name + ": " + ZXEntity.Text3);
	}

	private static void CheckPaused(int turn)
	{
		if (turn < 5) return;
		var game = DXGame.Current;
		var level = ZXSystem_GameLevel.GetInstance();
		var center = ZXColonySurvival.Center(0);
		using var scope = ZXColonies.Use(0);
		var state = ZXLevelState.GetInstance();
		if (turn == 5)
		{
			foreach (var command in ZXGame.GetInstance().List3)
				if (command.GetParams()?.OnlyOneExecution == true) state.DoAction297(command, true);
			new ZXResourcesPack { Gold = 1500, Wood = 30, Stone = 50, Iron = 50, Workers = 300, Food = 300, Energy = 300 }.DoAction657(false);
			state.DoAction149();
		}
		if (turn == 40)
			foreach (Structure site in game.EntitiesOfType<Structure>())
				if (site.IsBeingBuilt) site.GetComponent<CBuildable>().BuildingFactor = 0.99999f;
		if (turn == 48)
			foreach (Structure built in game.EntitiesOfType<Structure>())
				if (built.Colony == 0 && built.Team == ZXTeamType.Player) built.GetLife()?.RestoreLife();
		if (turn == 50)
		{
			var tents = game.EntitiesOfType<TentHouse>().OrderBy(tent => tent.ID).ToArray();
			if (tents.Length != 2 || tents.Any(tent => tent.IsBeingBuilt)) throw new InvalidDataException("Tents were not finished");
			pausedUpgrade = tents[0].ID;
			pausedCancel = tents[1].ID;
		}
		var mine = turn >= 50 ? game.EntitiesOfType<TrapMine>().Single() : null;
		TentHouse Tent(ulong id) => game.GetEntityByID(id) as TentHouse;
		if (turn == 90) pausedWood = state.Wood;
		if (turn == 106 && (state.Wood != pausedWood - WoodCost(typeof(WallWood), center) || game.EntitiesOfType<WallWood>().Count() != 1))
			throw new InvalidDataException("Wall was not placed while paused");
		if (turn == 114 && (state.Wood != pausedWood || game.EntitiesOfType<WallWood>().Any(wall => wall.InScene)))
			throw new InvalidDataException("An undone wall was not refunded or still blocks its tile");
		if (turn == 122 && (state.Wood != pausedWood - WoodCost(typeof(GateWood), center) || game.EntitiesOfType<GateWood>().Count() != 1))
			throw new InvalidDataException($"Building over an undone wall left {state.Wood} of {pausedWood} wood");
		if (turn == 180)
		{
			if (!session.Paused || Tent(pausedUpgrade)?.HasComponent<CBuildable>() != true || Tent(pausedCancel)?.HasComponent<CBuildable>() != false)
				throw new InvalidDataException("Upgrade orders did not apply while paused");
		}
		if (turn == 200)
		{
			if (session.Paused || Tent(pausedUpgrade) is not { } upgrading || upgrading.GetComponent<CBuildable>() is not { BuildingFactor: > 0f and < .5f })
				throw new InvalidDataException($"Reissued upgrade: paused {session.Paused}, tent {Tent(pausedUpgrade) != null}, " +
					$"progress {Tent(pausedUpgrade)?.GetComponent<CBuildable>()?.BuildingFactor}, order {Tent(pausedUpgrade)?.GetCommandable().GetCurrentCommand()}");
			if (Tent(pausedCancel).SceneObject.ColorHue.ToArgb() == Color.Lime.ToArgb()) throw new InvalidDataException("Canceled upgrade kept its tint");
			if (mine.Delay != 2) throw new InvalidDataException("Mine ignored its delay order: " + mine.Delay);
			Record("Paused placement, undo, upgrade and mine orders agree with live play");
		}

		if (ZXColonies.Local != 0) return;
		using var view = DXSimulationRandom.Presentation();
		void Place(Type type, ZXCommandTarget? plot = null)
		{
			var build = Build.GetBuild(type);
			SelectCenter(center);
			Submit(build, plot ?? Plot(build, center));
		}
		var upgrade = Upgrade.GetBuild(typeof(CottageHouse));
		switch (turn)
		{
			case 8: case 16: Place(typeof(TentHouse)); break;
			case 24: Place(typeof(TrapMine)); break;
			case 52:
				SelectCenter(center);
				AimPower(Build.GetBuild(typeof(GateWood)), center, -1);
				game.InvokeOnSafeLogicAndDrawing(HoldPowerMouse);
				break;
			case 64:
				if (level.CurrentEntityInBuildModeValid is not GateWood) throw new InvalidDataException("No wood gate at the cursor");
				AimPower(Build.GetBuild(typeof(GateStone)), center, 1);
				break;
			case 76:
				if (level.CurrentEntityInBuildModeValid is not GateStone) throw new InvalidDataException("No stone gate at the cursor");
				level.Command2 = null;
				powerMouse = null;
				break;
			case 80: TogglePause(); break;
			case 98:
				// Cover the middle of a plot that also fits the gate ordered below.
				pausedPlot = Plot(Build.GetBuild(typeof(GateWood)), center);
				var post = new ZXCommandTarget();
				post.DoAction505(new Rectangle(pausedPlot.GetRect().Location.Add(1, 0), new Size(1, 1)));
				Place(typeof(WallWood), post);
				break;
			case 106:
				Pick(game.EntitiesOfType<WallWood>().Single());
				Submit(ZXCommand.GetCustomCategory<UndoBuilding>(), default);
				break;
			case 114: Place(typeof(GateWood), pausedPlot); break;
			case 124: case 140: Pick(Tent(pausedUpgrade)); Submit(upgrade, default); break;
			case 132: Cancel(Tent(pausedUpgrade), 0); break;
			case 148: Pick(Tent(pausedCancel)); Submit(upgrade, default); break;
			case 156: Cancel(Tent(pausedCancel), 0); break;
			case 164: Pick(mine); Submit(DelayActivation.GetCustomCategory(2), default); break;
			case 182: TogglePause(); break;
		}
	}
}
#endif
