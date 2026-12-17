#if COLONY_CHECK
using System;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using ZX.Components;
using ZX.Entities;
using ZX.GameSystems;

internal sealed partial class ZXPartyMenu
{
	private int viewStep;

	internal bool ExercisePreview(CoopSetup original, Action<string> capture)
	{
		Update();
		if (CheckMapError != null) throw new InvalidDataException(CheckMapError);
		if (!StagePreviewReady)
		{
			if (shownMap != null && previewAt == 0 && generation == null && previewImage == null)
				throw new InvalidDataException("No preview for " + shownMap.Revision);
			return false;
		}
		if (shownMap.Revision == 1)
		{
			if (ZXParty.FullPreview) throw new InvalidDataException("New party revealed the map by default");
			if (ZXParty.IsHost) ZXParty.Configure(original);
			return false;
		}
		if (!original.SameMap(shownMap) || shownMap.Revision != original.Revision ||
			partyPreview.Enabled != ZXParty.IsHost || setupPreview.Enabled != ZXParty.IsHost)
			throw new InvalidDataException("Preview changed the world or gave a guest the reveal switch");

		void Check(DXObject map, bool full, string name)
		{
			if (full != ZXParty.FullPreview || map.Image != previewImage || !map.Visible)
				throw new InvalidDataException("Incorrect map on " + name);
			var shown = pins.Where(p => p.Map == map && p.Pin.Visible).ToArray();
			if (shown.Length != (full ? ZXParty.PlayerCount : 1)) throw new InvalidDataException("Wrong marker count in " + name);
			foreach (var point in shown)
			{
				var pos = starts[point.Seat];
				var expected = full ? new PointF(pos.X * map.Width, pos.Y * map.Height) : map.InnerCenter;
				if ((!full && point.Seat != ZXParty.LocalSeat) || point.Pin.Center.Distance2To(expected) > 1f)
					throw new InvalidDataException("Wrong or off-center colony on " + name);
			}
			if (page == Page.Preview && (rows.Count(r => r.Key.Visible) != shown.Length || fogCaption.Visible == full))
				throw new InvalidDataException("Legend exposed the wrong colonies");
			capture(name);
		}

		bool Switch(ZXCoopSkin.Control control)
		{
			if (ZXParty.IsHost)
			{
				if (!ZXParty.CanStart) return false;
				control.Activate();
				if (StagePreviewReady || previewImage != null || pins.Any(p => p.Pin.Visible) ||
					ZXParty.PlayerCount > 1 && ZXParty.CanStart) throw new InvalidDataException("Stale preview or ready state after switch");
			}
			else ZXParty.Ready();
			return true;
		}

		switch (viewStep)
		{
			case 0: Check(thumbnail, false, "SpawnParty"); break;
			case 1: setupTab.Activate(); Check(terrain, false, "SpawnSetup"); break;
			case 2: terrain.Activate(); Check(largeMap, false, "SpawnLarge"); break;
			case 3: previewBack.Activate(); break;
			case 4: if (!Switch(setupPreview)) return false; break;
			case 5:
				if (!ZXParty.FullPreview) return false;
				Check(terrain, true, "FullSetup");
				break;
			case 6: Back(); Check(thumbnail, true, "FullParty"); break;
			case 7: viewMap.Activate(); Check(largeMap, true, "FullMap"); break;
			case 8: if (ZXParty.IsHost) previewBack.Activate(); break;
			case 9: if (!Switch(partyPreview)) return false; break;
			default:
				if (ZXParty.FullPreview) return false;
				if (!ZXParty.IsHost)
				{
					Check(largeMap, false, "Rehidden");
					previewBack.Activate();
				}
				return true;
		}
		++viewStep;
		return false;
	}
}

internal static partial class ZXCoop
{
	private static ZXOpeningSight opening;
	internal static void CheckPreviewImage(ZXOpeningSight sight, Bitmap image)
	{
		if (scenario != "preview") return;
		opening = sight;
		if (sight == null) return;
		int fog = image.GetPixel(0, 0).ToArgb();
		if (image.GetPixel(image.Width / 2, image.Height / 2).ToArgb() == fog)
			throw new InvalidDataException("Center invisible in local preview");
		// Project every non-fog pixel back from a fixed camera at the local base.
		for (int y = 0; y < image.Height; ++y)
			for (int x = 0; x < image.Width; ++x)
			{
				if (image.GetPixel(x, y).ToArgb() == fog) continue;
				double dy = ((y + .5) / image.Height - .5) * sight.Area.Height;
				double dx = ((x + .5) / image.Width - .5) * sight.Area.Width / Math.Sqrt(2);
				if (!sight.Visible(sight.Center.X + (int)Math.Floor(.5 + dy + dx), sight.Center.Y + (int)Math.Floor(.5 + dy - dx)))
					throw new InvalidDataException($"Unscouted pixel {x},{y}");
			}
	}

	private static void CheckOpeningSight(CommandCenter center)
	{
		if (opening == null || opening.Colony != ZXColonies.Local || opening.Center != center.Cell)
			throw new InvalidDataException("Preview was centered on a different colony");
		var level = ZXLevelExtension.GetInstance();
		var watchers = DXGame.Current.ComponentsOfType<CMapWatcher>().Where(w =>
			w.Entity is ZXEntity { Team: ZXTeamType.Player, Enabled: true } e && e.Colony == ZXColonies.Local).ToArray();
		int seen = 0, leaked = 0, missed = 0;
		for (int x = center.CellX - 35; x <= center.CellX + 35; ++x)
			for (int y = center.CellY - 35; y <= center.CellY + 35; ++y)
			{
				var p = new Point(x, y);
				if (!DXWorldGrid.ExistCell(p)) continue;
				bool visible = false;
				foreach (var watcher in watchers)
				{
					var actor = (ZXEntity)watcher.Entity;
					int radius = watcher.Params.WatchRange + actor.RangeBonus + level.ExtraBonusWatchRadius + 1;
					if (p.Distance2To(actor.Cell) >= radius * radius || !watcher.Params.WatchThroughOpaque &&
						!DXWorldGrid.IsCellVisibleThoughOpaqueFrom(actor.Cell, p, 2u, level.MaxOpaqueCellsVisible)) continue;
					visible = true;
					break;
				}
				if (visible) seen++;
				if (visible && !opening.Visible(x, y)) missed++;
				if (!visible && opening.Visible(x, y)) leaked++;
			}
		Record($"Preview: own seat {opening.Colony} centered; {watchers.Length} watchers, {seen} live cells; {leaked} leaked, {missed} missed. Full map on/off; seed intact.");
		if (leaked != 0 || missed != 0 || seen == 0)
			throw new InvalidDataException("Different opening sight: " + string.Join(", ", watchers.Select(w => $"{w.Entity.TemplateName} {w.Entity.Cell} {w.Params.WatchRange}/{w.Params.WatchThroughOpaque}")));
	}
}
#endif
