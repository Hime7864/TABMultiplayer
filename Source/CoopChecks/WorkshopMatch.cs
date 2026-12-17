#if COLONY_CHECK
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using DXVision;
using DXVision.GUI;
using ZX;
using ZX.Commands;
using ZX.Editor;
using ZX.GUI;
using ZX.GameSystems;

internal sealed partial class ZXPartyMenu
{
	private int previewStep;

	internal bool ExerciseWorkshopPreview(bool blocked, Action<string> capture)
	{
		Update();
		if (generation != null || previewAt != 0 || shownMap != ZXParty.Setup) return false;
		if ((previewImage == null) != blocked || StagePreviewReady == blocked || blocked != (previewError != null))
			throw new InvalidDataException(previewError ?? "Workshop preview incorrectly gated play");
		if (blocked && primary.Enabled) throw new InvalidDataException("Invalid map allowed ready or start");
		switch (previewStep++)
		{
			case 0:
				capture("Party");
				return false;
			case 1:
				if (blocked)
				{
					if (viewMap.Enabled || terrain.Enabled || thumbnail.Enabled || largeMap.Image != null ||
						terrain.Image != null || thumbnail.Image != null || pins.Any(p => p.Pin.Visible))
						throw new InvalidDataException("Revealed terrain on a map without a usable start");
					return true;
				}
				viewMap.Activate();
				if (page != Page.Preview || !largeMap.Visible || largeMap.Image != previewImage ||
					pins.Single(pin => pin.Map == largeMap && pin.Pin.Visible).Seat != ZXParty.LocalSeat)
					throw new InvalidDataException("Enlarged Workshop preview or its pins are missing");
				capture("Map");
				return false;
			default:
				previewBack.Activate();
				return true;
		}
	}
}

internal static partial class ZXCoop
{
	private sealed partial class WorkshopEvents
	{
		private int lastPrompt, frozen, activated, frames;
		private long opened;
		private bool ordered;

		internal void CheckTurn(int turn)
		{
			if (Waiting)
			{
				if (lastPrompt != serial)
				{
					lastPrompt = serial;
					frozen = DXGame.Current.IAIterationInt;
					frames = 0;
					opened = Stopwatch.GetTimestamp();
					Record($"Workshop prompt {serial} at tick {frozen}, seat {owner}, {options?.Count ?? 0} choices");
					if (Actor != null && scenario == "shop" && owner != PlayerCount - 1)
						throw new InvalidDataException("Another colony took the custom command");
					if (Queue(new CoopLockstep.Order { Action = CoopLockstep.Kind.RepairAll }))
						throw new InvalidDataException("Colony command accepted while deciding a map option");
					if (ZXColonies.Local != owner) Queue(new CoopLockstep.Order { Action = CoopLockstep.Kind.WorkshopChoice, Value = serial });
					if (serial > 1) Queue(new CoopLockstep.Order { Action = CoopLockstep.Kind.WorkshopChoice, Value = serial - 1 });
				}
				if (frozen != DXGame.Current.IAIterationInt || !DXGame.Current.Paused)
					throw new InvalidDataException("Simulation advanced while choosing a Workshop action");
				if (Stopwatch.GetTimestamp() - opened > 12 * Stopwatch.Frequency) throw new InvalidDataException("Workshop prompt did not close");
				if (owner != ZXColonies.Local || window == null || activated == serial) return;
				using var view = DXSimulationRandom.Presentation();
				if (++frames < 8 || Stopwatch.GetTimestamp() - opened < Stopwatch.Frequency / 3) return;
				var ok = window.DescendantsZAscending.OfType<ZXButtonSteam>().Single(button => button.Visible && button.Keys.Contains(DXKeys.Enter));
				if (options != null)
				{
					var list = window.DescendantsZAscending.OfType<DXListView>().Single();
					list.SelectedIndex = options.Count - 1;
				}
				SaveScreen("Choice" + serial);
				activated = serial;
				ok.Activate();
				return;
			}
			if (turn > 1 && serial != activated && owner == ZXColonies.Local && serial == lastPrompt)
				throw new InvalidDataException("Another player answered the local prompt");
			if (scenario == "shop" && serial == 1 && !ordered && ZXColonies.Local == PlayerCount - 1)
			{
				ordered = true;
				using var view = DXSimulationRandom.Presentation();
				var center = ZXColonySurvival.Center(ZXColonies.Local);
				SelectCenter(center);
				Submit(center.GetCommandable().AvailableCommands.OfType<ZXCustomCommand>().Single(), default);
			}
		}

		internal void CheckResult()
		{
			var state = ZXLevelState.GetInstance();
			if (Waiting || DXGame.Current.IAIterationInt < 1) throw new InvalidDataException("Workshop play never resumed");
			if (scenario == "gifts" && (serial < 2 || !state.LevelEvents.Any(e => e.NTimesTriggered != 0 && !e.Script.IsEmpty)))
				throw new InvalidDataException($"Timed gift did not trigger at hour {state.ColonyHours}, {serial} prompts");
			if (scenario == "shop" && (serial < 2 || state.ModsApplied.Count == 0)) throw new InvalidDataException("Map rules or custom store missing");
			for (byte seat = 0; seat < PlayerCount; seat++)
			{
				using var scope = ZXColonies.Use(seat);
				if (scenario == "stock" && (state.CommandCenterExtraWorkers != 200 || state.CommandCenterExtraEnergy != 100))
					throw new InvalidDataException("Wrong starting resources in colony " + seat);
				if (scenario == "shop" && (state.CommandCenterExtraWorkers != 100 || state.CommandCenterExtraEnergy != 100))
					throw new InvalidDataException("Wrong branch or wrong recipient for shared option");
				Record($"Seat {seat}: {state.Wood} wood, +{state.CommandCenterExtraEnergy} energy, +{state.CommandCenterExtraWorkers} workers, {state.BonusEntityTemplates.Count} bonus types");
			}
		}
	}
}
#endif
