using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using DXVision.GUI;
using ZX;
using ZX.Editor;
using ZX.GUI;
using ZX.GameSystems;

internal static partial class ZXCoop
{
	private static WorkshopEvents workshop;
	internal static bool RunningWorkshopAction => workshop?.Running == true && DXSimulationRandom.Active;
	internal static byte? WorkshopActor => RunningWorkshopAction ? workshop.Actor : null;

	// A shared scenario runs once. Personal scripts follow the triggering unit or
	// building, not the camera, connection index or currently selected entity.
	internal static void WorkshopScript(ZXScript script, byte? actor = null)
	{
		if (DXSimulationRandom.Active) workshop?.Enqueue(script, actor);
	}

	internal static void ScheduleWorkshopAction(ZXAction action, Action done) => workshop.Schedule(action, done);
	internal static bool ApplyWorkshopAction(ZXAction action, Action done) => workshop.Apply(action, done);

	private static void FinishTurn()
	{
		ZXColonySurvival.Tick();
		if (!ZXColonySurvival.Defeated) workshop?.Tick();
		DXGame.Current.Paused = session.Paused || pendingMayors != 0 || workshop?.Waiting == true;
	}

	private sealed partial class WorkshopEvents
	{
		private readonly Queue<(ZXAction Root, byte? Actor)> events = new();
		private (ZXAction Action, Action Done) next;
		private byte owner;
		internal byte? Actor { get; private set; }
		internal bool Running { get; private set; }
		internal bool Waiting => respond != null;
		private int serial, answer = -1;
		private Action<int> respond;
		private ZXWindowMessage message;
		private List<ZXAction> options;
		private ZXWindow window;
		private bool submitted;
		private byte? waitingFor;

		internal void Enqueue(ZXScript script, byte? actor = null)
		{
			if (script != null && (!script.IsEmpty || !string.IsNullOrWhiteSpace(script.RootAction.Source_ZXCode)))
				events.Enqueue((script.RootAction, actor));
		}

		// The editor's blocks, weighted branches and loops call the next action
		// through DoAction568. Trampoline these calls instead of recursing through
		// an unbounded loop or continuing a script from a render-frame callback.
		internal void Schedule(ZXAction action, Action done)
		{
			if (!Running || next.Action != null) throw new InvalidDataException("Invalid Workshop action sequence.");
			next = (action, done);
		}

		internal void Tick()
		{
			if (Waiting ? answer < 0 : events.Count == 0) return;
			Running = true;
			try
			{
				int budget = 4096;
				while (Waiting || events.Count != 0)
				{
					if (!Waiting)
					{
						var job = events.Dequeue();
						Actor = job.Actor;
						owner = Actor ?? 0;
						if (Actor == null) while (owner < PlayerCount && !ZXColonies.Alive(owner)) owner++;
						if (owner >= PlayerCount || !ZXColonies.Alive(owner)) continue;
						Schedule(job.Root, null);
					}
					using var scope = ZXColonies.Use(owner);
					if (Waiting)
					{
						var resume = respond;
						int selection = answer;
						respond = null;
						answer = -1;
						options = null;
						message = null;
						resume(selection);
					}
					while (next.Action != null)
					{
						if (--budget < 0) throw new InvalidDataException("Workshop script exceeded its action limit without waiting for input.");
						var step = next;
						next = default;
						step.Action.Execute(step.Done);
					}
					if (Waiting) return;
				}
			}
			finally { Running = false; }
		}

		internal bool Apply(ZXAction action, Action done)
		{
			switch (action)
			{
				case ZXAction_ShowWindow show:
					Ask(show.WindowMessage, null, _ => done());
					return true;
				case ZXAction_ChooseOption choice:
					var available = choice.ExecutableActions.ToList();
					if (available.Count == 0) done();
					else Ask(choice.WindowMessage, available, index => available[index].DoAction568(done));
					return true;
				case ZXAction_GiveResources or ZXAction_GiveEnitiesAsBonus or ZXAction_GrantTechnology:
					// A scenario's initial stock and team rewards must not all land
					// in the first player's economy. ApplyRules, waves and variables
					// still execute exactly once, regardless of the party size.
					for (byte seat = 0; seat < PlayerCount; seat++)
					{
						if (Actor.HasValue && seat != Actor.Value || !ZXColonies.Alive(seat)) continue;
						using var scope = ZXColonies.Use(seat);
						if (action is ZXAction_GiveResources pack)
							pack.ResourcesPack.DoAction657(pack.ShowWindow && pack.AddExcedingAsPickableResources);
						else if (action is ZXAction_GiveEnitiesAsBonus bonus) bonus.EntityBonusPack.DoAction657();
						else ((ZXAction_GrantTechnology)action).Grant();
					}
					done();
					return true;
				case ZXAction_SendTrain or ZXAction_TrainUnloadColonists:
					throw new InvalidDataException("Campaign trains require single-player mode.");
				default: return false;
			}
		}

		private void Ask(ZXWindowMessage text, List<ZXAction> choices, Action<int> resume)
		{
			if (choices?.Count > 256) throw new InvalidDataException("Workshop event has too many options.");
			serial++;
			message = text;
			options = choices;
			respond = resume;
			submitted = false;
		}

		// Never send labels, script text, IDs of actions, or a claimed owner.
		// Every peer resolves the sealed index against the same pending branch.
		internal void Choose(byte sender, int number, byte slot)
		{
			if (Waiting && sender == owner && serial == number && answer < 0 && slot < (options?.Count ?? 1)) answer = slot;
		}

		internal void Present()
		{
			if (!Waiting && waitingFor == null) return;
			using var view = DXSimulationRandom.Presentation();
			byte? other = Waiting && ZXColonies.Local != owner ? owner : null;
			if (waitingFor != other)
			{
				if (other == null) ZXSystem_GameLevel.GetInstance().DoAction528();
				else ZXSystem_GameLevel.GetInstance().DoAction590($"Waiting for {ZXColonyPortraits.Name(owner)} to respond to the map…", Color.Gold, 0);
				waitingFor = other;
			}
			if (!Waiting || other != null) return;
			if (submitted || window != null || DXModalScreen.IsInModal) return;
			int number = serial;
			void Submit(int index)
			{
				if (workshop != this || number != serial || !Waiting || window == null) return;
				window = null;
				submitted = (uint)index < (options?.Count ?? 1) && Queue(new CoopLockstep.Order
					{ Action = CoopLockstep.Kind.WorkshopChoice, Value = number, Slot = (byte)index });
			}
			window = options == null ? ZXWindowManager.DoAction590(message, () => Submit(0)) :
				ZXWindowManager.GetWindow(false, message, Submit, null, options.Select(ZXAction_ChooseOption.OptionText).ToArray());
		}

		internal void CloseWindow()
		{
			if (window?.Scene != null) DXModalScreen.RemoveModal(window);
			window = null;
			submitted = false;
			waitingFor = null;
		}

		internal void Checkpoint(Action<int> mix)
		{
			mix(serial);
			mix(Waiting ? owner + 1 : 0);
			mix(options?.Count ?? 0);
			mix(events.Count);
			var state = ZXLevelState.GetInstance();
			foreach (var item in state.ScriptVariables)
			{
				mix(DXHelper_HashCode.From(item.Key));
				mix(item.Value is int number ? number : DXHelper_HashCode.From(item.Value?.ToString() ?? ""));
			}
			foreach (var wave in state.LevelEvents)
			{
				mix(wave.NTimesTriggered);
				mix(wave.NTimesNotified);
			}
		}
	}
}
