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
/// mc37 (step 6): a fallen command center puts only that player out.
///
/// The game ends a colony game when its command center is overrun or destroyed:
/// - overrun: a zombie's hit that gets past the building's defences adds CInfected to it (ZXCommand.method_24), and
///   CInfected.method_1 sees the CC's EndGameIfInfected and calls the HUD's end (Class54.method_75(false)) at the next
///   frame;
/// - destroyed: its life reaches 0 (CLife.method_2's death step) and EndGameIfDestroyed calls the same end.
/// With several colonies:
/// - while another command center still stands, those run with EndGameIfInfected / EndGameIfDestroyed off for that
///   call, so the fallen CC becomes an ordinary infected building (or is simply gone) and the game goes on;
/// - when the last one falls the game ends as usual (lost for everyone); should the game's own end not come (a map
///   whose command center doesn't end the game), <see cref="AfterRefresh"/> ends it a second later on every PC;
/// - a loss from a CC's infection that runs while another CC stands (a CC infected in a loaded game is set up again as
///   the level loads, maybe before the other CC is listed) is dropped in <see cref="SuppressLoss"/>.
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

	/// <summary>CLife's damage waiting to be applied in its next update (int_1).</summary>
	private static FieldInfo _pending;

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
			_pending = G.F("ZX.Components.CLife::int_1");
			if (_life == null || _deathDone == null || _pending == null)
			{
				throw new MissingMemberException("CLife: Life, DeathProccessed or int_1 not found");
			}
			h.Patch(G.M("ZX.Components.CLife::method_2"), new HarmonyMethod(typeof(Fallen), "Die_Prefix"), null, null, new HarmonyMethod(typeof(Fallen), "Die_Finalizer"));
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
				Log.Info($"Fallen colonies: player {num}'s command center #{entity.ID:X} at ({entity.CellX}, {entity.CellY}) is overrun at tick {SimContext.Tick} - only that player is out, the game goes on");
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

	/// <summary>EndGame's prefix on the HUD's end: true drops a loss that came from a CC's infection while another CC stands.</summary>
	public static bool SuppressLoss(bool won)
	{
		if (won || !_lossPending)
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
		_allFellTick = -1L;
		_allFellEnded = false;
	}

	/// <summary>
	/// CLife.method_2 (every life's update; its death step ends the game for an EndGameIfDestroyed entity): a command
	/// center about to die while another stands doesn't end the game. Cheap for everything but command centers.
	/// </summary>
	private static void Die_Prefix(object __instance, out object __state)
	{
		__state = null;
		// only multi-colony has per-colony losses: any other game with two command centers ends as the game decides
		if (!Colonies.On || !(__instance is DXComponent dXComponent) || _cc == null)
		{
			return;
		}
		DXEntity entity = dXComponent.Entity;
		if (entity == null || !_cc.IsInstanceOfType(entity))
		{
			return;
		}
		try
		{
			// dies in this call: not yet processed, and its life with the damage waiting is gone
			if ((bool)_deathDone.GetValue(__instance) || (int)_life.GetValue(__instance) + (int)_pending.GetValue(__instance) > 0)
			{
				return;
			}
			object obj = _params.Invoke(entity, null);
			_endIfDestroyed = _endIfDestroyed ?? obj?.GetType().GetProperty("EndGameIfDestroyed");
			if (obj == null || _endIfDestroyed == null || !(bool)_endIfDestroyed.GetValue(obj))
			{
				return;
			}
			if (AnotherStanding(entity))
			{
				_endIfDestroyed.SetValue(obj, false);
				__state = obj;
				Log.Info($"Fallen colonies: player {Ownership.Of(entity)}'s command center #{entity.ID:X} at ({entity.CellX}, {entity.CellY}) is destroyed at tick {SimContext.Tick} - only that player is out, the game goes on");
			}
			else
			{
				_lossPending = true;
				Log.Info($"Fallen colonies: the last command center #{entity.ID:X} is destroyed - the game is lost");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Fallen colonies: " + (ex.InnerException ?? ex).Message);
		}
	}

	private static Exception Die_Finalizer(Exception __exception, object __state)
	{
		if (__state != null)
		{
			try
			{
				_endIfDestroyed.SetValue(__state, true);
			}
			catch
			{
			}
		}
		return __exception;
	}

	/// <summary>
	/// Colonies, after every tick on every PC (sim state only): <paramref name="fell"/> lists the players whose colony
	/// fell in this tick, <paramref name="standing"/> how many still stand. Tells everyone once (presentation), and when
	/// none stands and the game's own end hasn't come 30 ticks later, ends the game as lost.
	/// </summary>
	public static void AfterRefresh(List<int> fell, int standing)
	{
		if (fell != null)
		{
			int num = Session.Instance?.Me ?? (-1);
			foreach (int item in fell)
			{
				Log.Info($"Colonies: {Pings.NameOf(item)} (player {item}): colony fallen at tick {SimContext.Tick} - out (their orders are dropped; zombies go for the other colonies)");
				if (standing > 0)
				{
					Session.Instance?.ShowNotice((item == num) ? "Your command center has fallen - your colony is out. You can keep watching." : (Pings.NameOf(item) + "'s command center has fallen - their colony is out."), 10000);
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

	/// <summary>The fallen colonies for the info line, e.g. "Johnny (orange): colony fallen" (null: none).</summary>
	public static string StatusText()
	{
		if (!Colonies.On)
		{
			return null;
		}
		List<string> list = null;
		for (int i = 0; i < Colonies.Players; i++)
		{
			if (Colonies.IsOut(i))
			{
				(list ?? (list = new List<string>())).Add(Pings.NameOf(i) + ": colony fallen");
			}
		}
		if (list != null)
		{
			return string.Join(", ", list);
		}
		return null;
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
