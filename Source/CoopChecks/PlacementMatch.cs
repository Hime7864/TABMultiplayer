#if COLONY_CHECK
using System;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;

// What the real build cursor shows before a building is placed.
internal static partial class ZXCoop
{
	private static ulong[] cottages;
	private static string[] expectedYield;

	private static void Hover(Build build, Rectangle area)
	{
		ZXSystem_GameLevel.GetInstance().Command2 = build;
		FocusPower(area.Location.Add((area.Width - 1) / 2, (area.Height - 1) / 2));
	}

	private static bool Marked(ulong id) => DXGame.Current.GetEntityByID(id).GetComponent<CBuildingEnhanced>().CheckVisible;

	private static void CheckPlacement(int turn)
	{
		if (turn == 5)
		{
			// One finished cottage per colony, next to the center that powers it.
			cottages = new ulong[PlayerCount];
			for (byte seat = 0; seat < PlayerCount; seat++)
			{
				using var scope = ZXColonies.Use(seat);
				var center = ZXColonySurvival.Center(seat);
				var cottage = Build.GetEntity4(center, Plot(Build.GetBuild(typeof(HunterCottage)), center), typeof(HunterCottage), false, true, null);
				if (!cottage.GetParams().AffectedByEnhancerBuildings) throw new InvalidDataException("Cottage cannot be enhanced");
				cottages[seat] = cottage.ID;
			}
			ZXLevelState.GetInstance().ShowFullMap = true;
		}
		using var presentation = DXSimulationRandom.Presentation();
		var level = ZXSystem_GameLevel.GetInstance();
		byte local = ZXColonies.Local;
		switch (turn)
		{
			case 12:
			{
				// Prefer a site that reaches an ally's cottage too: it must stay unmarked.
				var center = ZXColonySurvival.Center(local);
				var build = Build.GetBuild(typeof(WareHouse));
				var size = build.Entity.CellSize;
				int margin = build.Entity.GetParams().SameBuildingMargin;
				var plots = cottages.Select(id => DXGame.Current.GetEntityByID(id).CellArea).ToArray();
				var best = Rectangle.Empty;
				int covered = 0;
				for (int x = -14; x <= 14; x++)
				for (int y = -14; y <= 14; y++)
				{
					var area = new Rectangle(center.Cell.Add(x, y), size);
					var reach = Rectangle.Inflate(area, margin, margin);
					int count = plots.Count(plot => reach.Contains(plot));
					if (!reach.Contains(plots[local]) || count <= covered) continue;
					var target = new ZXCommandTarget();
					target.DoAction505(area);
					if (!ValidPlacement(build, target)) continue;
					best = area;
					covered = count;
				}
				if (covered == 0) throw new InvalidDataException("No warehouse site near the cottage");
				Record($"Warehouse at {best} reaches {covered} of {PlayerCount} cottages");
				if (Marked(cottages[local])) throw new InvalidDataException("Cottage marked without a warehouse");
				Hover(build, best);
				DXGame.Current.InvokeOnSafeLogicAndDrawing(HoldPowerMouse);
				break;
			}
			case 40:
				for (byte seat = 0; seat < PlayerCount; seat++)
					if (Marked(cottages[seat]) != (seat == local))
						throw new InvalidDataException($"Warehouse preview marked seat {seat}'s cottage: {Marked(cottages[seat])}");
				SaveScreen("Warehouse");
				break;
			case 46:
				level.Command2 = null;
				break;
			case 54:
			{
				// Still on screen: buildings outside the camera don't refresh their marks.
				if (Marked(cottages[local])) throw new InvalidDataException("Cottage still marked after the warehouse was canceled");
				var build = Build.GetBuild(typeof(Quarry));
				var probe = build.Entity;
				var terrain = DXSystem.Get<ZXSystem_TerrainResources>();
				int cells = DXLevel.Current.NCells;
				var best = Rectangle.Empty;
				for (int x = 8; x < cells - 8; x++)
				for (int y = 8; y < cells - 8; y++)
				{
					if (!DXWorldGrid.IsCellAvailableAndPlayable(new Point(x, y))) continue;
					var area = new Rectangle(new Point(x, y), probe.CellSize);
					var yield = terrain.GetResourcesCost6(area, probe);
					// The label shows what the ground gives, before the quarry's own upkeep.
					int gold = yield.Gold > 0 ? yield.Gold - probe.GetParams().GoldGen : 0;
					var amounts = new[] { yield.Stone, yield.Iron, gold }.Where(n => n > 0).Select(n => n.ToString()).ToArray();
					if (amounts.Length <= (expectedYield?.Length ?? 1)) continue;
					expectedYield = amounts;
					best = area;
				}
				if (expectedYield == null) throw new InvalidDataException("No mixed mineral site on this map");
				Hover(build, best);
				break;
			}
			case 70:
				var shown = level.CheckPreviewYield;
				Record($"Quarry shows [{string.Join(" | ", shown)}], expected [{string.Join(" | ", expectedYield)}]");
				if (!shown.SequenceEqual(expectedYield)) throw new InvalidDataException("Mixed minerals ran together");
				SaveScreen("Quarry");
				break;
			case 76:
				level.Command2 = null;
				powerMouse = null;
				break;
		}
	}
}
#endif
