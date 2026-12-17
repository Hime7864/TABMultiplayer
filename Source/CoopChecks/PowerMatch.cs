#if COLONY_CHECK
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using DXVision;
using ZX;
using ZX.Commands;
using ZX.Editor;
using ZX.Entities;

internal static partial class ZXCoop
{
	private static Point? powerMouse;
	private static Rectangle powerSite;
	private static (uint Changes, ulong Cells, int Available)[] powerBefore;

	private static void CheckPower(int turn)
	{
		if (turn == 5)
		{
			// Cover the plant's resource and worker costs identically on every peer.
			var supplies = new ZXResourcesPack { Gold = 1500, Wood = 50, Stone = 50, Iron = 50, Workers = 20 };
			for (byte seat = 0; seat < PlayerCount; seat++)
			{
				using var scope = ZXColonies.Use(seat);
				supplies.DoAction657(false);
			}
			ZXLevelState.GetInstance().DoAction149();
		}
		using var presentation = DXSimulationRandom.Presentation();
		var level = ZXSystem_GameLevel.GetInstance();
		var center = ZXColonySurvival.Center(ZXColonies.Local);
		switch (turn)
		{
			case 8:
				SelectCenter(center);
				DXScene.Current.SetCameraCenter(DXWorldGrid.ScenePointFromWorldCell(center.Cell), 32f);
				break;
			case 12:
				powerBefore = new (uint, ulong, int)[PlayerCount];
				for (byte seat = 0; seat < PlayerCount; seat++) powerBefore[seat] = PowerSignature(seat);
				AimPower(Build.GetBuild(ZXProjectEntityTemplates.AssetGroup31.GetEntityTemplate646().ClassType), center, -1);
				DXGame.Current.InvokeOnSafeLogicAndDrawing(HoldPowerMouse);
				break;
			case 26:
				CheckEnergyPicture("Tesla", true);
				SaveScreen("PowerTesla");
				break;
			case 32:
				AimPower((Build)level.Command2, center, 1);
				break;
			case 44:
				CheckEnergyPicture("moved Tesla", true);
				FocusPower(center.Cell);
				break;
			case 56:
				if (level.CurrentEntityInBuildModeValid != null) throw new InvalidDataException("Occupied center accepted");
				CheckEnergyPicture("invalid", false);
				AimPower(Build.GetBuild(typeof(PowerPlant)), center, -1);
				break;
			case 70:
				if (level.CurrentEntityInBuildModeValid is not PowerPlant plant || plant.GetParams().EnergySupply <= 0)
					throw new InvalidDataException("Power plant cursor was not valid");
				CheckEnergyPicture("plant", plant.GetParams().EnergyTransferRadius > 0, plant.GetParams().EnergySupply);
				SaveScreen("PowerPlant");
				break;
			case 78:
				level.Command2 = Build.GetBuild(typeof(TentHouse));
				break;
			case 90:
				CheckEnergyPicture("switched to tent", false);
				AimPower(Build.GetBuild(ZXProjectEntityTemplates.AssetGroup31.GetEntityTemplate646().ClassType), center, 1);
				break;
			case 102:
				CheckEnergyPicture("reopened Tesla", true);
				level.Command2 = null;
				powerMouse = null;
				break;
			case 116:
				CheckEnergyPicture("canceled", false);
				break;
		}
	}

	// Feed the real build cursor before OnStartFrame without moving the OS cursor.
	private static void HoldPowerMouse()
	{
		if (powerMouse is not Point cell) return;
		var grid = DXIsometricGridObject.Current;
		DXMouseState.Current.Position = Point.Round(grid.IsometricBottom.ObjectPointToPixelPoint(DXWorldGrid.PointFromCell_Center(cell)));
		DXScene.Current.CurrentObjectAtMouse = grid;
		DXGame.Current.InvokeOnFinishFrame(() => DXGame.Current.InvokeOnSafeLogicAndDrawing(HoldPowerMouse));
	}

	private static void FocusPower(Point cell)
	{
		// Background clients ignore camera input (including NewCameraCenter).
		// Keep the scripted pointer on terrain rather than behind the HUD.
		DXScene.Current.SetCameraCenter(DXWorldGrid.ScenePointFromWorldCell(cell), 32f);
		powerMouse = cell;
	}

	private static void AimPower(Build build, CommandCenter center, int side)
	{
		ZXSystem_GameLevel.GetInstance().Command2 = build;
		var size = build.Entity.CellSize;
		var stats = build.Entity.GetParams();
		Record($"Placing {build.EntityType.Name}: supply {stats.EnergySupply}, transfer {stats.EnergyTransferRadius}, footprint {size}");
		int reach = center.GetParams().EnergyTransferRadius;
		// Start near the edge of supply so the preview must add new tiles.
		for (int dx = reach; dx > 0; dx--)
		for (int n = 0; n <= 2 * reach; n++)
		{
			int dy = n % 2 == 0 ? n / 2 : -(n + 1) / 2;
			var area = new Rectangle(center.Cell.Add(side * dx - size.Width / 2, dy - size.Height / 2), size);
			var target = new ZXCommandTarget();
			target.DoAction505(area);
			if (!ValidPlacement(build, target)) continue;
			powerSite = area;
			FocusPower(area.Location.Add((size.Width - 1) / 2, (size.Height - 1) / 2));
			return;
		}
		throw new InvalidDataException($"No valid {build.EntityType.Name} site: {ZXEntity.Text3}");
	}

	private static (uint, ulong, int) PowerSignature(byte seat)
	{
		using var scope = ZXColonies.Use(seat);
		var paths = ZXSystem_PathFinder.Instance;
		ulong hash = 14695981039346656037UL;
		foreach (uint cell in paths.Value47) hash = unchecked((hash ^ cell) * 1099511628211UL);
		return (paths.NEnergyMapChanges, hash, ZXLevelState.GetInstance().GetValue1407());
	}

	private static unsafe void CheckEnergyPicture(string label, bool preview, int supply = 0)
	{
		for (byte seat = 0; seat < PlayerCount; seat++)
			if (PowerSignature(seat) != powerBefore[seat])
				throw new InvalidDataException($"{label} changed colony {seat}'s energy grid, counter or supply");
		var level = ZXSystem_GameLevel.GetInstance();
		if (level.CheckPreviewSupply != supply)
			throw new InvalidDataException($"{label}: cursor showed {level.CheckPreviewSupply} energy instead of {supply}");
		var ghost = level.PowerPreview;
		if (preview != (ghost != null) || preview && ghost.CellArea != powerSite)
			throw new InvalidDataException($"{label}: expected preview={preview} at {powerSite}, got {ghost?.CellArea}: " +
				$"command {level.Command2?.GetType().Name}, valid {level.CurrentEntityInBuildModeValid?.GetType().Name}, {ZXEntity.Text3}");

		// Independent four-neighbor flood over the real supply plus the prospective circle.
		var paths = ZXSystem_PathFinder.Instance;
		var live = paths.Value47;
		var terrain = ZXLevelState.GetInstance().Value59();
		int size = live.GetLength(0);
		int radius = preview ? ghost.GetParams().EnergyTransferRadius + 1 : 0;
		bool Inside(int x, int y) => preview && (x - ghost.CellX) * (x - ghost.CellX) + (y - ghost.CellY) * (y - ghost.CellY) < radius * radius;
		var connected = new bool[size, size];
		var pending = new Queue<Point>();
		void Visit(int x, int y)
		{
			if ((uint)x >= size || (uint)y >= size || connected[x, y]) return;
			if (Inside(x, y))
			{
				if (!level.GetFlag21(x, y) || terrain[x, y] is ZXTerrainResourceType.Sea or ZXTerrainResourceType.Mountain or ZXTerrainResourceType.Wood) return;
			}
			else if (live[x, y] == 0) return;
			connected[x, y] = true;
			pending.Enqueue(new Point(x, y));
		}
		var origin = ZXColonySurvival.Center(ZXColonies.Local).Cell;
		Visit(origin.X, origin.Y);
		while (pending.Count > 0)
		{
			var p = pending.Dequeue();
			Visit(p.X - 1, p.Y);
			Visit(p.X + 1, p.Y);
			Visit(p.X, p.Y - 1);
			Visit(p.X, p.Y + 1);
		}

		var bitmap = level.CheckMinimap.ImageLayerEnergy.GetBitmap();
		var data = bitmap.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
		int added = 0;
		try
		{
			for (int y = 0; y < size; y++)
			{
				int* row = (int*)((byte*)data.Scan0 + y * data.Stride);
				for (int x = 0; x < size; x++)
				{
					bool powered = Inside(x, y) ? connected[x, y] : live[x, y] != 0;
					if (row[x] != (powered ? Color.White : Color.Black).ToArgb())
						throw new InvalidDataException($"{label}: wrong energy pixel {x},{y}, live {live[x, y]}, expected {powered}");
					if (powered && live[x, y] == 0)
					{
						if (paths.GetFlag126(x, y)) throw new InvalidDataException($"{label}: preview granted placement power at {x},{y}");
						added++;
					}
				}
			}
		}
		finally { bitmap.UnlockBits(data); }
		if (preview && added == 0) throw new InvalidDataException(label + " did not extend supply");
		Record($"Power {label}: {added} prospective tiles, +{supply} supply, all {PlayerCount} grids and balances unchanged");
	}
}
#endif
