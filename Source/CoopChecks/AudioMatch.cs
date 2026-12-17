#if COLONY_CHECK
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DXVision;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using Kind = CoopLockstep.Kind;
using Order = CoopLockstep.Order;

internal static partial class ZXCoop
{
	private static void CheckAlerts()
	{
		var state = ZXGameConfiguration.GetInstance();
		var events = ZXSystem_MapEvents.GetInstance();
		var ui = ZXSystem_GameLevel.GetInstance();
		bool show = state.DisplayAlertsVisibleOnScreen;
		try
		{
			state.DisplayAlertsVisibleOnScreen = true;
			int before = ui.CheckNoticeCount;
			for (byte seat = 0; seat < PlayerCount; seat++)
			{
				if (seat == ZXColonies.Local) continue;
				var peer = ZXColonySurvival.Center(seat);
				if (events.GetFlag107(peer) || events.GetFlag133(peer) || ui.CheckNoticeCount != before)
					throw new InvalidDataException("An allied attack or infection leaked through the alert filter");
			}
			var own = ZXColonySurvival.Center(ZXColonies.Local);
			if (!(ZXColonies.Local % 2 == 0 ? events.GetFlag107(own) : events.GetFlag133(own)) || ui.CheckNoticeCount != before + 1)
				throw new InvalidDataException("Own colony alert was suppressed");
			for (byte seat = 0; seat < PlayerCount; seat++)
			{
				var unit = DXGame.Current.EntitiesOfType<Ranger>().Where(r => r.Colony == seat).OrderBy(r => r.ID).First();
				before = ui.CheckNoticeCount;
				unit.DoAction589(unit.GetParams().ExperienceNeededToVeteran);
				if (!unit.IsVeteran || ui.CheckNoticeCount != before + (seat == ZXColonies.Local ? 1 : 0))
					throw new InvalidDataException("Promotion did not replicate or its notice crossed colonies");
			}
			Record("Attack, infection and veteran notices isolated; every promotion simulated");
		}
		finally { state.DisplayAlertsVisibleOnScreen = show; }
	}

	// Use real game assets and the real channel allocator. Listen before the
	// mixer's duplicate limiter too: a muted ally must not steal a local cue.
	private static void CheckAudio()
	{
		var settings = ZXGameConfiguration.GetInstance();
		float original = settings.VolumeGlobal;
		var sounds = ZXSystem_Sound.Instance;
		var attempts = new List<string>();
		var channels = new List<string>();
		float? Requested(string file) { attempts.Add(file); return null; }
		void Played(int id, string file) { if (id != 0) channels.Add(file); }
		void Check(string cue, bool audible, string category, Action action)
		{
			attempts.Clear();
			channels.Clear();
			action();
			if (audible ? !channels.Any(file => file.Contains("\\" + category + "\\")) : attempts.Count != 0)
				throw new InvalidDataException($"{cue}: expected {(audible ? category : "silence")} on seat {ZXColonies.Local}, " +
					$"requests [{string.Join(", ", attempts)}], channels [{string.Join(", ", channels)}]");
		}
		void LookAt(DXEntity source)
		{
			using var view = DXSimulationRandom.Presentation();
			DXScene.Current.SetCameraCenter(DXWorldGrid.ScenePointFromWorldPoint(source.Position), 20f);
			// These probes run in one tick, without a render between camera moves.
			DXSoundSystem.ActorPosition = DXScene.Current.CameraCenter;
			sounds.OnSetCamera();
		}

		DXSoundSystem.PauseAll(true);
		using (DXSimulationRandom.Presentation())
		{
			CSelectable.DoAction158();
			// Keep a different unit selected on each machine throughout order playback.
			DXGame.Current.EntitiesOfType<SoldierRegular>().First(s => s.Colony == ZXColonies.Local).GetSelectable().Selected = true;
		}
		try
		{
			settings.VolumeGlobal = 0.000001f;
			DXSoundSystem.SoundInitialVolumeAsked += Requested;
			DXSoundSystem.SoundPlayed += Played;
			for (byte seat = 0; seat < PlayerCount; seat++)
			{
				bool mine = seat == ZXColonies.Local;
				var center = ZXColonySurvival.Center(seat);
				var ranger = DXGame.Current.EntitiesOfType<Ranger>().Where(r => r.Colony == seat).OrderBy(r => r.ID).First();
				LookAt(ranger);
				Check($"Ranger {seat}", mine, "UnitVoices", () => Apply(seat, new Order {
					Action = Kind.Context, Actors = new[] { ranger.ID }, Point = ranger.Position.Add(2f, 1f) }));
				Check($"Activity {seat}", mine, "Effects", () =>
					CActivitySound.DoAction688(ranger, ranger.GetSprite().CurrentAnimationType, "Worker_Cut", 500));
				LookAt(center);
				Check($"Center {seat}", mine, "Effects", () =>
					sounds.GetValue815(ZXSoundCategory.Effects, center, ZXSoundPaths.AssetGroup12.GetText498()));
				var build = Build.GetBuild(typeof(TentHouse));
				var target = Site(build, center);
				Check($"Construction {seat}", mine, "Effects", () => Apply(seat, new Order {
					Action = Kind.Command, Value = build.ID, Actors = new[] { center.ID }, Point = target.Point11,
					Origin = target.Point8, Size = target.Size3 }));
				var house = DXGame.Current.EntitiesOfType<TentHouse>().Single(h => h.Colony == seat);
				Check($"Completion {seat}", mine, "Notifications", () => ZXSystem_MapEvents.GetInstance().GetFlag49(house));
			}
			var infected = DXGame.Current.EntitiesOfType<Zombie>().First();
			LookAt(infected);
			Check("Infected", true, "Effects", () => sounds.GetValue815(ZXSoundCategory.Effects, infected,
				ZXSystem_Sound.GetList28(ZXSoundCategory.Effects, "ZombieRoar"), arg435: false));
			Record($"Audio: seat {ZXColonies.Local} heard own move, activity, building, construction, completion and infected; {PlayerCount - 1} silent allies");
		}
		finally
		{
			settings.VolumeGlobal = original;
			DXSoundSystem.SoundInitialVolumeAsked -= Requested;
			DXSoundSystem.SoundPlayed -= Played;
			DXSoundSystem.PauseAll(original == 0);
		}
	}
}
#endif
