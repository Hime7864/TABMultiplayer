using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// mc37 (step 6): a fallen command center puts only that player out.
///
/// The game ends a colony game when its command center is overrun or destroyed:
/// - overrun: a zombie's hit that gets past the building's defences adds CInfected to it (ZXCommand.method_24), and
///   CInfected.method_1 sees the CC's EndGameIfInfected and calls the HUD's end (Class54.method_75(false)) at the next
///   frame;
/// - destroyed: its life reaches 0 and CLife.method_2's death step queues the same end for an EndGameIfDestroyed
///   entity, right after its "an entity died" call (ZXLevelState.method_41).
/// With several colonies:
/// - an overrun CC while another command center still stands runs CInfected.method_1 with EndGameIfInfected off for
///   that call, so the fallen CC becomes an ordinary infected building and the game goes on;
/// - a destroyed CC is noted in ZXLevelState.method_41 (CLife.method_2 itself has a "catch when" filter, which Harmony
///   can't patch: "Incorrect code generation for exception block"), and the end its death step queued is decided in
///   <see cref="SuppressLoss"/> once the tick is over: dropped while another command center stands;
/// - when the last one falls the game ends as usual (lost for everyone); should the game's own end not come (a map
///   whose command center doesn't end the game), <see cref="AfterRefresh"/> ends it a second later on every PC;
/// - a loss from a CC's infection that runs while another CC stands (a CC infected in a loaded game is set up again as
///   the level loads, maybe before the other CC is listed) is dropped in <see cref="SuppressLoss"/>.
/// At the first tick of every session (after every load) each colony's command center and buildings are logged, with
/// anything the simulation can't reach any more (<see cref="LogHealth"/>).
/// Colonies marks a player who owns no standing command center as out (<see cref="Colonies.IsOut"/>): their orders
/// are dropped on every PC, no more mayors, and the zombies' "nearest command center" skips them. They keep watching;
/// every PC shows the fallen colonies on the info line and in the player list (<see cref="StatusText"/>).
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

	/// <summary>Command centers destroyed whose death step queued the game's end, not yet decided (<see cref="SuppressLoss"/>).</summary>
	private static int _ccDestroyed;

	/// <summary>The colonies' health has been logged for this session (at its first tick).</summary>
	private static bool _healthLogged;

	private static bool _lossPending;

	private static bool _key;

	/// <summary>The tick at which every colony had fallen (-1: not yet), and whether the end was called for it.</summary>
	private static long _allFellTick = -1L;

	private static bool _allFellEnded;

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
			h.Patch(G.M("ZX.Components.CInfected::method_1"), new HarmonyMethod(typeof(Fallen), "Infect_Prefix"), null, null, new HarmonyMethod(typeof(Fallen), "Infect_Finalizer"));
			Log.Info("Fallen colonies: a command center overrun while another stands puts only its player out");
		}
		catch (Exception e)
		{
			Log.Error("Fallen colonies: patching failed - a fallen command center ends the game for everyone", e);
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
			Log.Info("Fallen colonies: a command center destroyed while another stands puts only its player out");
		}
		catch (Exception e2)
		{
			Log.Error("Fallen colonies: patching the command center's destruction failed - a destroyed command center ends the game for everyone", e2);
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

	/// <summary>A command center other than <paramref name="except"/> that isn't infected or gone.</summary>
	private static bool AnotherStanding(DXEntity except)
	{
		DXGame current = DXGame.Current;
		if (current == null || _cc == null)
		{
			return false;
		}
		if (current.EntitiesOfType(_cc).Any((DXEntity c) => c != except && c != null && !c.Disposed && !IsInfected(c)))
		{
			return true;
		}
		// a loading level: the other command center may not be in the game's lists yet
		try
		{
			return DXLevel.Current?.Entities?.Any((DXEntity c) => c != except && c != null && _cc.IsInstanceOfType(c) && !c.Disposed && !IsInfected(c) && !c.Components.Any((DXComponent k) => _cinfected.IsInstanceOfType(k))) ?? false;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>CInfected.method_1 (a building becomes infected): a command center while another stands doesn't end the game.</summary>
	private static void Infect_Prefix(object __instance, out object __state)
	{
		__state = null;
		try
		{
			if (!(__instance is DXComponent { Entity: var entity }) || entity == null || _cc == null || !_cc.IsInstanceOfType(entity))
			{
				return;
			}
			object obj = _params.Invoke(entity, null);
			_endIfInfected = _endIfInfected ?? obj?.GetType().GetProperty("EndGameIfInfected");
			if (obj == null || _endIfInfected == null || !(bool)_endIfInfected.GetValue(obj))
			{
				return;
			}
			if (AnotherStanding(entity))
			{
				_endIfInfected.SetValue(obj, false);
				__state = obj;
				int num = Ownership.Of(entity);
				Log.Info($"Fallen colonies: colony {num}'s command center #{entity.ID:X} at ({entity.CellX}, {entity.CellY}) is overrun at tick {SimContext.Tick} - only that colony (its team) is out, the game goes on");
			}
			else
			{
				_lossPending = true;
				Log.Info($"Fallen colonies: the last command center #{entity.ID:X} is overrun - the game is lost");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Fallen colonies: " + (ex.InnerException ?? ex).Message);
		}
	}

	private static Exception Infect_Finalizer(Exception __exception, object __state)
	{
		if (__state != null)
		{
			try
			{
				_endIfInfected.SetValue(__state, true);
			}
			catch
			{
			}
		}
		return __exception;
	}

	/// <summary>
	/// EndGame's prefix on the HUD's end (at the start of a frame, after the tick that queued it): true drops a loss that
	/// came from a command center destroyed or overrun while another command center stands.
	/// </summary>
	public static bool SuppressLoss(bool won)
	{
		if (won)
		{
			return false;
		}
		// a destroyed command center's death step queued this end: decided now that every death of its tick is done
		if (Volatile.Read(ref _ccDestroyed) > 0)
		{
			Interlocked.Decrement(ref _ccDestroyed);
			if (AnotherStanding(null))
			{
				Log.Info("Fallen colonies: a loss from a destroyed command center while another command center stands - dropped");
				return true;
			}
			Log.Info("Fallen colonies: a command center was destroyed and no other stands - the game is lost");
			return false;
		}
		if (!_lossPending)
		{
			return false;
		}
		_lossPending = false;
		if (AnotherStanding(null))
		{
			Log.Info("Fallen colonies: a loss from a command center's infection while another command center stands - dropped");
			return true;
		}
		return false;
	}

	public static void Reset()
	{
		_lossPending = false;
		Volatile.Write(ref _ccDestroyed, 0);
		_healthLogged = false;
		_allFellTick = -1L;
		_allFellEnded = false;
	}

	/// <summary>
	/// ZXLevelState.method_41(entity), the death step's "an entity died" (CLife.method_2, in the simulation; every death
	/// passes here, so it is cheap for everything but command centers): a command center with EndGameIfDestroyed dies,
	/// and the step queues the game's end right after this. <see cref="SuppressLoss"/> decides that end.
	/// </summary>
	private static void Died_Prefix(DXEntity __0)
	{
		// only multi-colony has per-colony losses: any other game with two command centers ends as the game decides
		if (!Colonies.On || __0 == null || _cc == null || !_cc.IsInstanceOfType(__0))
		{
			return;
		}
		try
		{
			object obj = _params.Invoke(__0, null);
			_endIfDestroyed = _endIfDestroyed ?? obj?.GetType().GetProperty("EndGameIfDestroyed");
			if (obj == null || _endIfDestroyed == null || !(bool)_endIfDestroyed.GetValue(obj))
			{
				return;
			}
			Interlocked.Increment(ref _ccDestroyed);
			Log.Info($"Fallen colonies: colony {Ownership.Of(__0)}'s command center #{__0.ID:X} at ({__0.CellX}, {__0.CellY}) is destroyed at tick {SimContext.Tick} - the game is lost only if no other command center stands");
		}
		catch (Exception ex)
		{
			Log.Warn("Fallen colonies: " + (ex.InnerException ?? ex).Message);
		}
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
	/// Colonies, after every tick on every PC (sim state only): <paramref name="fell"/> lists the colonies that fell in
	/// this tick (teams: the whole team is out), <paramref name="standing"/> how many still stand. Tells everyone once
	/// (presentation), and when none stands and the game's own end hasn't come 30 ticks later, ends the game as lost.
	/// </summary>
	public static void AfterRefresh(List<int> fell, int standing)
	{
		if (!_healthLogged)
		{
			_healthLogged = true;
			LogHealth();
		}
		if (fell != null)
		{
			int num = Session.Instance?.MyColony ?? (-1);
			foreach (int item in fell)
			{
				bool team = ColonyMap.PlayersOf(item).Count() > 1;
				Log.Info($"Colonies: {ColonyMap.Label(item)} (colony {item}): colony fallen at tick {SimContext.Tick} - out (their orders are dropped; zombies go for the other colonies)");
				if (standing > 0)
				{
					Session.Instance?.ShowNotice((item == num) ? (team ? "Your command center has fallen - your team's colony is out. You can keep watching." : "Your command center has fallen - your colony is out. You can keep watching.") : (ColonyMap.Label(item) + "'s command center has fallen - " + (team ? "their team is out." : "their colony is out.")), 10000);
				}
			}
		}
		if (standing > 0)
		{
			_allFellTick = -1L;
			return;
		}
		if (_allFellTick < 0)
		{
			_allFellTick = SimContext.Tick;
			Log.Info($"Fallen colonies: every colony has fallen at tick {SimContext.Tick} - the game is lost");
			Session.Instance?.ShowNotice("Every colony has fallen - the game is lost.", 10000);
		}
		else if (!_allFellEnded && SimContext.Tick - _allFellTick >= 30 && !EndGame.Active)
		{
			// the game's own end (EndGameIfInfected / EndGameIfDestroyed) didn't come: end it as it would
			_allFellEnded = true;
			MethodInfo end = G.M("Class54::method_75");
			object hud = Hud.Current();
			if (end == null || hud == null)
			{
				Log.Warn("Fallen colonies: every colony has fallen but the game can't be ended (no HUD)");
				return;
			}
			Log.Info($"Fallen colonies: every colony has fallen and the game hasn't ended - ending it as lost at tick {SimContext.Tick}");
			DXGame.Current?.InvokeOnStartFrame(delegate
			{
				try
				{
					if (!EndGame.Active)
					{
						end.Invoke(hud, new object[1] { false });
					}
				}
				catch (Exception ex)
				{
					Log.Error("Fallen colonies: ending the game failed", ex.InnerException ?? ex);
				}
			});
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
