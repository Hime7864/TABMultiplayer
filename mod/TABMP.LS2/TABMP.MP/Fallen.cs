using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// 0.24.2: a fallen command center ends the game for every player (0.22's "only that colony is out, the others play
/// on" is gone).
///
/// The game ends a colony game when its command center is overrun or destroyed:
/// - overrun: a zombie's hit that gets past the building's defences adds CInfected to it (ZXCommand.method_24), and
///   CInfected.method_1 sees the CC's EndGameIfInfected and calls the HUD's end (Class54.method_75(false)) at the next
///   frame;
/// - destroyed: its life reaches 0 and CLife.method_2's death step queues the same end for an EndGameIfDestroyed
///   entity, right after its "an entity died" call (ZXLevelState.method_41).
/// Both run in the simulation, at the same tick on every PC, but the end itself comes at the start of a frame, and each
/// PC has run its own number of ticks by then. So the fall is caught where it happens - CInfected.method_1 and
/// ZXLevelState.method_41 (CLife.method_2 itself has a "catch when" filter, which Harmony can't patch: "Incorrect code
/// generation for exception block") - and <see cref="EndGame.Fell"/> ends the game at that tick on every PC. With
/// several colonies, <see cref="Colonies"/> also checks after every tick that each colony's command center still
/// stands (<see cref="AfterRefresh"/>), for a fall those two calls didn't see.
/// At the first tick of every session (after every load) each colony's command center and buildings are logged, with
/// anything the simulation can't reach any more (<see cref="LogHealth"/>).
///
/// Test keys (multi-colony, quick start or --end-test): Ctrl+Shift+K infects the selected command center as a zombie's
/// hit would, Ctrl+Shift+Alt+K destroys it (lockstep commands, so on every PC at the same tick).
/// </summary>
public static class Fallen
{
	private static PropertyInfo _endIfInfected;

	private static PropertyInfo _infected;

	private static Type _cc;

	private static Type _cinfected;

	private static MethodInfo _params;

	private static PropertyInfo _endIfDestroyed;

	private static PropertyInfo _life;

	private static PropertyInfo _deathDone;

	private static PropertyInfo _beingBuilt;

	private static MethodInfo _alive;

	/// <summary>The colonies' health has been logged for this session (at its first tick).</summary>
	private static bool _healthLogged;

	private static bool _key;

	/// <summary>The command center type (ZX.Entities.CommandCenter).</summary>
	public static Type CommandCenterType => _cc ?? (_cc = G.T("ZX.Entities.CommandCenter"));

	public static void Patch(Harmony h)
	{
		try
		{
			_cc = G.T("ZX.Entities.CommandCenter");
			_cinfected = G.T("ZX.Components.CInfected");
			_params = G.M("ZX.Entities.ZXEntity::method_22");
			_infected = G.T("ZX.Entities.Building").GetProperty("Infected", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			h.Patch(G.M("ZX.Components.CInfected::method_1"), new HarmonyMethod(typeof(Fallen), "Infect_Prefix"));
			Log.Info("Fallen command center: an overrun command center ends the game at its tick on every PC");
		}
		catch (Exception e)
		{
			Log.Error("Fallen command center: patching the overrun failed - the game ends at the next frame (its tick may differ per PC)", e);
		}
		try
		{
			Type type = G.T("ZX.Components.CLife");
			_life = type.GetProperty("Life", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			_deathDone = type.GetProperty("DeathProccessed", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			_alive = G.M("ZX.Components.CLife::get_IsAlive");
			_beingBuilt = G.T("ZX.Entities.Structure").GetProperty("IsBeingBuilt", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (_life == null || _deathDone == null)
			{
				throw new MissingMemberException("CLife: Life or DeathProccessed not found");
			}
			// CLife.method_2 (the life's update with the death step) has a "catch when" filter, which Harmony can't patch;
			// its "an entity died" call is made only there, just before the step queues the end of the game
			h.Patch(G.M("ZX.ZXLevelState::method_41"), new HarmonyMethod(typeof(Fallen), "Died_Prefix"));
			Log.Info("Fallen command center: a destroyed command center ends the game at its tick on every PC");
		}
		catch (Exception e2)
		{
			Log.Error("Fallen command center: patching the destruction failed - the game ends at the next frame (its tick may differ per PC)", e2);
		}
	}

	public static bool IsInfected(DXEntity e)
	{
		try
		{
			return e != null && _infected != null && _infected.DeclaringType.IsInstanceOfType(e) && (bool)_infected.GetValue(e);
		}
		catch
		{
			return false;
		}
	}

	/// <summary>The command center's parameter <paramref name="name"/> (EndGameIfInfected / EndGameIfDestroyed) is on.</summary>
	private static bool EndsGame(DXEntity cc, ref PropertyInfo flag, string name)
	{
		object obj = _params.Invoke(cc, null);
		flag = flag ?? obj?.GetType().GetProperty(name);
		return obj != null && flag != null && (bool)flag.GetValue(obj);
	}

	/// <summary>
	/// CInfected.method_1 (a building becomes infected, in the simulation): an EndGameIfInfected command center ends the
	/// game. 0.26.0, the hint sync on a joining PC: a building is infected only on the host's hint (false: skipped) - its
	/// zombies are a tick or two from the host's; the host's GameOver message ends the game.
	/// </summary>
	private static bool Infect_Prefix(object __instance)
	{
		try
		{
			if (Session.LockstepRunning && !HintSync.InfectsHere)
			{
				return false;
			}
			if (Session.LockstepRunning && SimContext.InSim && __instance is DXComponent { Entity: var entity } && entity != null && _cc != null && _cc.IsInstanceOfType(entity) && EndsGame(entity, ref _endIfInfected, "EndGameIfInfected"))
			{
				if (EndGame.NoDefeat($"command center #{entity.ID:X} overrun"))
				{
					return false;
				}
				EndGame.Fell(entity, GameOverReason.Overrun);
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Fallen command center: " + (ex.InnerException ?? ex).Message);
		}
		return true;
	}

	/// <summary>
	/// ZXLevelState.method_41(entity), the death step's "an entity died" (CLife.method_2, in the simulation; every death
	/// passes here, so it is cheap for everything but command centers): an EndGameIfDestroyed command center ends the game.
	/// </summary>
	private static void Died_Prefix(DXEntity __0)
	{
		if (__0 == null || _cc == null || !_cc.IsInstanceOfType(__0) || !Session.LockstepRunning || !SimContext.InSim)
		{
			return;
		}
		try
		{
			if (EndsGame(__0, ref _endIfDestroyed, "EndGameIfDestroyed") && !EndGame.NoDefeat($"command center #{__0.ID:X} destroyed"))
			{
				EndGame.Fell(__0, GameOverReason.Destroyed);
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Fallen command center: " + (ex.InnerException ?? ex).Message);
		}
	}

	public static void Reset()
	{
		_healthLogged = false;
	}

	/// <summary>
	/// After a load (the first tick of every session, every PC; log only): each colony's command center and buildings,
	/// and the buildings and units the simulation can't reach any more - in the game's lists but flagged disposed or
	/// being freed (never updated: damage is never applied, no death, no moves, not selectable), dead yet alive again
	/// (their death step never runs again), or a building with no life left - and the game's own switches that keep
	/// things from dying. A save that brought such things back (a client's save wrote the units the level had been loaded
	/// with, dead and destroyed ones too) left a colony that zombies could never overrun.
	/// </summary>
	private static void LogHealth()
	{
		try
		{
			DXGame game = DXGame.Current;
			Type building = G.T("ZX.Entities.Building");
			Type unit = G.T("ZX.Entities.Unit");
			Type lifeType = _life?.DeclaringType;
			if (game == null || building == null || lifeType == null || _alive == null)
			{
				return;
			}
			int n = Colonies.Players;
			int[] buildings = new int[n];
			int[] infected = new int[n];
			int[] units = new int[n];
			List<(ulong id, string text, string type)> stuck = new List<(ulong, string, string)>();
			List<DXEntity> list = Engine.Entities(game);
			for (int i = 0; i < list.Count; i++)
			{
				DXEntity e = list[i];
				bool isBuilding = e != null && building.IsInstanceOfType(e);
				// buildings and units only (projectiles and effects come and go every tick)
				if (e == null || (!isBuilding && (unit == null || !unit.IsInstanceOfType(e))))
				{
					continue;
				}
				DXComponent life = Component(e, lifeType);
				bool alive = life != null && (bool)_alive.Invoke(life, null);
				string why = null;
				// (a unit that died is freed to the pool in time: only a living one being removed is out of place)
				if ((e.Disposed || (e.Flags & DXEntity.DXEntityFlags.FreeingToPool) != 0) && (isBuilding || alive))
				{
					why = (e.Disposed ? "disposed" : "being freed") + " but still in the game";
				}
				else if (alive && (bool)_deathDone.GetValue(life))
				{
					why = "dead, yet alive again";
				}
				else if (isBuilding && !e.Disposed && life != null && (int)_life.GetValue(life) <= 0 && (_beingBuilt == null || !(bool)_beingBuilt.GetValue(e)))
				{
					why = "no life left";
				}
				int p = Ownership.Of(e);
				string type = G.ReadableTypeName(e.GetType()) ?? e.GetType().Name;
				if (why != null)
				{
					stuck.Add((e.ID, $"{type} #{e.ID:X} (player {p}) at ({e.CellX}, {e.CellY}): {why}", type));
				}
				else if (p >= 0 && p < n)
				{
					if (isBuilding)
					{
						buildings[p]++;
						if (IsInfected(e))
						{
							infected[p]++;
						}
					}
					else if (alive && !e.Disposed)
					{
						units[p]++;
					}
				}
			}
			List<string> parts = new List<string>();
			for (int p = 0; p < n; p++)
			{
				DXEntity cc = Colonies.StandingCC(p);
				string ccText = "no standing command center";
				if (cc != null)
				{
					DXComponent life = Component(cc, lifeType);
					object prm = _params.Invoke(cc, null);
					object max = prm?.GetType().GetProperty("Life")?.GetValue(prm);
					object defences = prm?.GetType().GetProperty("DeffensesLife")?.GetValue(prm);
					ccText = $"command center #{cc.ID:X} at ({cc.CellX}, {cc.CellY}) life {((life != null) ? _life.GetValue(life) : "?")}/{max} (defences {defences})";
				}
				parts.Add($"colony {p} ({ColonyMap.Label(p)}): {ccText}; {buildings[p]} buildings ({infected[p]} infected), {units[p]} units");
			}
			Log.Info($"Colonies at tick {SimContext.Tick} (after the load): " + string.Join("; ", parts));
			if (stuck.Count > 0)
			{
				Log.Warn($"Fallen colonies: {stuck.Count} buildings and units the simulation can't reach (never updated: they can't be selected, take damage, move or die; one removed in this very tick shows here too) - " + string.Join(", ", from s in stuck group s by s.type into g orderby g.Key select $"{g.Key} x{g.Count()}") + "; e.g. " + string.Join("; ", from s in stuck.OrderBy((s) => s.id).Take(12) select s.text));
			}
			if (!(bool)G.F("ZX.Components.CLife::bool_0").GetValue(null))
			{
				Log.Warn("Fallen colonies: the game's damage switch (CLife.bool_0, a debug key) is off - nothing takes damage");
			}
			if ((bool)G.F("Class39::bool_2").GetValue(null))
			{
				Log.Warn("Fallen colonies: the game's debug mode (Class39.bool_2) is on - command centers are kept at full life");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Fallen colonies: logging the colonies after the load failed: " + (ex.InnerException ?? ex).Message);
		}
	}

	/// <summary>The entity's component of type <paramref name="t"/>, or null.</summary>
	private static DXComponent Component(DXEntity e, Type t)
	{
		List<DXComponent> components = e.Components;
		if (components != null)
		{
			foreach (DXComponent c in components)
			{
				if (t.IsInstanceOfType(c))
				{
					return c;
				}
			}
		}
		return null;
	}

	/// <summary>
	/// Colonies, at the load and after every tick on every PC (sim state only): <paramref name="fell"/> lists the colonies
	/// whose command center stood after the previous tick and doesn't any more (in colony order; null: none). Inside a
	/// tick that ends the game at that tick, if the fall itself hasn't already.
	/// </summary>
	public static void AfterRefresh(List<int> fell)
	{
		if (!_healthLogged)
		{
			_healthLogged = true;
			LogHealth();
		}
		if (fell != null && Session.LockstepRunning && Driver.InTick)
		{
			EndGame.ColonyFell(fell[0]);
		}
	}

	/// <summary>The test key, every frame.</summary>
	public static void KeyFrame()
	{
		Session instance = Session.Instance;
		if (instance == null || !Colonies.On || !Session.LockstepRunning || instance.Replaying || (!Cheat.Active && !instance.Cfg.EndTest))
		{
			_key = false;
			return;
		}
		bool flag = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.K);
		if (flag && !_key)
		{
			try
			{
				bool flag2 = Replay.IsRealKeyDown(DXKeys.Menu);
				DXEntity dXEntity = Hud.SelectedEntities().FirstOrDefault((DXEntity e) => _cc != null && _cc.IsInstanceOfType(e));
				if (dXEntity == null)
				{
					instance.ShowNotice("Fallen test (Ctrl+Shift+K overrun, Ctrl+Shift+Alt+K destroy): select a command center first", 4000);
				}
				else
				{
					instance.ShowNotice("Fallen test: the selected command center will be " + (flag2 ? "destroyed" : "overrun") + " a few ticks from now", 5000);
					Log.Info($"Fallen test key: command center #{dXEntity.ID:X} queued to be " + (flag2 ? "destroyed" : "overrun"));
					byte[] array = new byte[9];
					BitConverter.GetBytes(dXEntity.ID).CopyTo(array, 0);
					array[8] = (byte)(flag2 ? 1 : 0);
					instance.QueueCommand(CmdKind.TestFallCC, array);
				}
			}
			catch (Exception ex)
			{
				Log.Warn("Fallen test key: " + ex.Message);
			}
		}
		_key = flag;
	}

	/// <summary>The test command, on every PC: infects the command center as a zombie's hit would, or (9th byte 1) destroys it.</summary>
	public static void Execute(byte[] data)
	{
		try
		{
			if (data == null || data.Length < 8)
			{
				return;
			}
			DXEntity entityByID = DXGame.Current?.GetEntityByID(BitConverter.ToUInt64(data, 0));
			if (entityByID == null || entityByID.Disposed || _cc == null || !_cc.IsInstanceOfType(entityByID) || IsInfected(entityByID))
			{
				Log.Info("Fallen test: no standing command center with that id");
				return;
			}
			if (data.Length >= 9 && data[8] == 1)
			{
				// its life to 0: the life's next update runs the death step (destroyed, as by any damage)
				DXComponent dXComponent = entityByID.Components.FirstOrDefault((DXComponent k) => _life != null && _life.DeclaringType.IsInstanceOfType(k));
				if (dXComponent == null)
				{
					Log.Info("Fallen test: the command center has no life");
					return;
				}
				_life.SetValue(dXComponent, 0);
				Log.Info($"Fallen test: command center #{entityByID.ID:X} destroyed at tick {SimContext.Tick}");
				return;
			}
			MethodInfo methodInfo = typeof(DXEntity).GetMethods().First((MethodInfo m) => m.Name == "AddComponent" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0).MakeGenericMethod(_cinfected);
			methodInfo.Invoke(entityByID, null);
			Log.Info($"Fallen test: command center #{entityByID.ID:X} overrun at tick {SimContext.Tick}");
		}
		catch (Exception ex)
		{
			Log.Error("Fallen test failed", ex.InnerException ?? ex);
		}
	}
}
