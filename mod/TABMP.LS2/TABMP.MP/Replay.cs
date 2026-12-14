using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// Runs lockstep commands - every player's, on every PC, at their tick - and keeps the keyboard separate: game logic
/// sees the command's recorded modifier keys, the mod's own controls read the real keyboard.
/// A HUD command runs by putting the player's HUD state (<see cref="HudSnapshot"/>) into this PC's HUD for the moment
/// of the call, calling the game's own execute / right-click, and putting this PC's HUD state back.
/// </summary>
public static class Replay
{
	[ThreadStatic]
	/// <summary>A command is being run on this thread (patches use it to skip what only the live player's input should do).</summary>
	public static bool Active;

	[ThreadStatic]
	/// <summary>The running command's modifier keys (see the Mod* bits).</summary>
	public static int Modifiers;

	public const int ModShift = 1;

	public const int ModCtrl = 2;

	public const int ModAlt = 4;

	[ThreadStatic]
	/// <summary>Set while the mod reads the real keyboard, so the keyboard patch doesn't hand it the recorded keys.</summary>
	private static bool _realKeyRead;

	[ThreadStatic]
	/// <summary>The running command is this player's own (its sounds and markers play here; another player's don't).</summary>
	public static bool IsOwn;

	private static MethodInfo _canExecute;

	private static MethodInfo _commandable;

	private static FieldInfo _reason;

	/// <summary>
	/// The HUD command being run did nothing here: a placement that placed no building (dropped, or the game refused
	/// it), or a build / train order none of the selected could carry out (the resources). On the hint sync's host such
	/// a command isn't passed on: a joining PC whose colony looked richer placed the building, and it vanished when
	/// the host never confirmed it.
	/// </summary>
	[ThreadStatic]
	private static bool _refused;

	/// <summary>Placements already done this tick (command@position): a second identical one in the same tick is dropped.</summary>
	private static long _buildTick = -1L;

	private static readonly HashSet<string> _buildSpots = new HashSet<string>();

	public static bool ReadingRealKeys => _realKeyRead;

	private static bool RealKey(DXKeys k)
	{
		_realKeyRead = true;
		try
		{
			return DXHelper_Keyboard.IsKeyPressed(k);
		}
		finally
		{
			_realKeyRead = false;
		}
	}

	/// <summary>The real keyboard (for the mod's own keys: pings, panels, test keys) - never part of the game state. It
	/// is read for the whole PC, so a key only counts while this game's window has the focus (typing in another
	/// window must not work the game).</summary>
	public static bool IsRealKeyDown(DXKeys k)
	{
		DXGame g = DXGame.Current;
		return g != null && g.Focused && RealKey(k);
	}

	/// <summary>The real modifier keys now, as bits (stored with a command).</summary>
	public static int ModifierBits()
	{
		int num = 0;
		if (RealKey(DXKeys.Shift) || RealKey(DXKeys.ShiftKey))
		{
			num |= 1;
		}
		if (RealKey(DXKeys.Control) || RealKey(DXKeys.ControlKey))
		{
			num |= 2;
		}
		if (RealKey(DXKeys.Alt) || RealKey(DXKeys.Menu))
		{
			num |= 4;
		}
		return num;
	}

	/// <summary>What game logic sees for a key in a tick: only the running command's modifiers; every other key is up.</summary>
	public static bool SimKey(DXKeys k)
	{
		if (!Active)
		{
			return false;
		}
		switch (k)
		{
		case DXKeys.ShiftKey:
		case DXKeys.LShiftKey:
		case DXKeys.RShiftKey:
		case DXKeys.Shift:
			return (Modifiers & 1) != 0;
		case DXKeys.ControlKey:
		case DXKeys.LControlKey:
		case DXKeys.RControlKey:
		case DXKeys.Control:
			return (Modifiers & 2) != 0;
		case DXKeys.Menu:
		case DXKeys.LMenu:
		case DXKeys.RMenu:
		case DXKeys.Alt:
			return (Modifiers & 4) != 0;
		default:
			return false;
		}
	}

	/// <summary>Runs one command (called by the driver, in simulation scope, with the command's own random stream). It is
	/// logged in the RPC log; one that throws is logged with a dump and the exception goes on to the caller.</summary>
	public static void Execute(NetCommand c, int me)
	{
		NetLog.Command(c);
		// mc14: the command's player's colony acts (what it makes is the colony's; teams share one, ColonyMap)
		int saved = Ownership.Enter(ColonyMap.ColonyOf(c.Player));
		try
		{
			ExecuteAs(c, me);
		}
		catch (Exception e)
		{
			NetLog.CommandFailed(c, e);
			throw;
		}
		finally
		{
			Ownership.Restore(saved);
		}
	}

	private static void ExecuteAs(NetCommand c, int me)
	{
		CmdKind kind = (CmdKind)c.Kind;
		int colony = ColonyMap.ColonyOf(c.Player);
		switch (kind)
		{
		case CmdKind.HudExecute:
		case CmdKind.HudRightClick:
			_refused = false;
			ReplayHud(kind, HudSnapshot.Deserialize(c.Data), c.Player == me, c.Player, colony);
			c.Refused = _refused;
			break;
		case CmdKind.ChooseMayor:
			Mayors.Apply(c.Data, c.Player == me, c.Player);
			break;
		case CmdKind.RepairAll:
			ReplayRepairAll(c.Player == me);
			break;
		case CmdKind.CancelOrder:
			Queue.Execute(c.Data);
			break;
		case CmdKind.TestEnd:
			EndGame.Execute(c.Data);
			break;
		case CmdKind.TestFallCC:
			Fallen.Execute(c.Data);
			break;
		case CmdKind.SendSupplies:
			Supplies.Execute(c.Data, c.Player, me);
			break;
		case CmdKind.DebugDump:
			Session.Instance?.OnDebugDump();
			break;
		case CmdKind.SyncState:
			Session.Instance?.OnSyncStateCommand();
			break;
		case CmdKind.Correct:
			Session.Instance?.OnCorrection(c.Data);
			break;
		default:
			Log.Warn("Unknown command kind " + c.Kind);
			break;
		}
	}

	/// <summary>The game's own "can execute" (ZXCommand.vmethod_17) passes for at least one of the selected.</summary>
	private static bool AnyCanExecute(object cmd, List<DXEntity> sel)
	{
		if (_canExecute == null)
		{
			_canExecute = G.M("ZX.Commands.ZXCommand::vmethod_17");
			_reason = G.F("ZX.Commands.ZXCommand::string_1");
		}
		foreach (DXEntity item in sel)
		{
			if (Hud.ZXEntityType.IsInstanceOfType(item) && (bool)_canExecute.Invoke(cmd, new object[1] { item }))
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>Logs why a command can't run on a selected unit (the game's own "can execute" and its reason).</summary>
	private static void Diagnose(object hud, List<DXEntity> sel, HudSnapshot s)
	{
		try
		{
			object obj = Hud.CommandFromId(s.CommandId, sel);
			if (obj == null)
			{
				Log.Warn("Replay: command id " + s.CommandId + " not found");
				return;
			}
			if (_canExecute == null)
			{
				_canExecute = G.M("ZX.Commands.ZXCommand::vmethod_17");
				_reason = G.F("ZX.Commands.ZXCommand::string_1");
			}
			foreach (DXEntity item in sel)
			{
				if (Hud.ZXEntityType.IsInstanceOfType(item))
				{
					_reason.SetValue(obj, null);
					if (!(bool)_canExecute.Invoke(obj, new object[1] { item }) && Hud.ZXEntityType.IsInstanceOfType(item))
					{
						Log.Info($"Replay: {obj.GetType().Name} not executable on {item.GetType().Name}: {_reason.GetValue(obj)}");
					}
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Replay diagnose: " + (ex.InnerException ?? ex).Message);
		}
	}

	private static void ReplayRepairAll(bool own)
	{
		object obj = Hud.Current();
		if (obj == null)
		{
			Log.Warn("Replay: no HUD");
			return;
		}
		try
		{
			Active = true;
			IsOwn = own;
			Log.Info($"Replay RepairAll tick {SimContext.Tick} own={own}");
			Hud.RepairAll.Invoke(obj, null);
		}
		catch (Exception ex)
		{
			Log.Error("Replay of RepairAll failed", ex.InnerException ?? ex);
		}
		finally
		{
			Active = false;
			IsOwn = false;
		}
	}

	/// <summary>Runs a HUD command or right click with the snapshot's HUD state (see the class summary). Units that no longer exist are left out of the selection.</summary>
	/// <summary>mc26: a Build order whose building goes onto the builder itself (the Silent Beholder on a command center).</summary>
	private static bool BuildsOnto(object cmd)
	{
		try
		{
			return cmd?.GetType().GetProperty("Entity")?.GetValue(cmd)?.GetType().Name == "TheGreatTelescope";
		}
		catch
		{
			return false;
		}
	}

	private static void ReplayHud(CmdKind kind, HudSnapshot s, bool own, int player, int colony)
	{
		object obj = Hud.Current();
		if (obj == null)
		{
			Log.Warn("Replay: no HUD");
			return;
		}
		DXGame game = DXGame.Current;
		List<DXEntity> list = (from id in s.Selection
			select game.GetEntityByID(id) into e
			where e != null && !e.Disposed
			select e).ToList();
		// mc14: a player's command moves only their colony's entities (the same cut on every PC)
		list = Ownership.OwnOnly(list, colony);
		if (list.Count == 0 && s.Selection.Length != 0)
		{
			Log.Debug("Replay: selection gone, skipping " + kind);
			_refused = true;
			return;
		}
		object value = Hud.SelectionSet.GetValue(null);
		object value2 = Hud.F_Command.GetValue(obj);
		object value3 = Hud.F_Target.GetValue(obj);
		object value4 = Hud.F_MouseEntity.GetValue(obj);
		object value5 = Hud.F_MousePoint.GetValue(obj);
		object value6 = Hud.F_MouseCell.GetValue(obj);
		object value7 = Hud.F_Bool4.GetValue(obj);
		object value8 = Hud.F_Reentry.GetValue(obj);
		// mc23: the HUD's own command center is the command's colony's while it runs (the build panel's commands run
		// from it: the Silent Beholder is built on it)
		object hudCC = Colonies.SetHudCC(colony);
		try
		{
			Hud.SelectionSet.SetValue(null, Hud.MakeSelectionSet(list));
			Hud.F_Command.SetValue(obj, Hud.CommandFromId(s.CommandId, list));
			Hud.F_Target.SetValue(obj, Hud.MakeTarget(s.Target));
			Hud.F_MouseEntity.SetValue(obj, (s.MouseEntity == 0L) ? null : game.GetEntityByID(s.MouseEntity));
			Hud.F_MousePoint.SetValue(obj, s.MousePoint);
			Hud.F_MouseCell.SetValue(obj, s.MouseCell);
			Hud.F_Reentry.SetValue(obj, false);
			Active = true;
			IsOwn = own;
			Modifiers = s.Extra;
			Feedback.Quiet = own && ((uint)s.Extra & 0x100u) != 0 && Feedback.On;
			Builds.BeginReplay();
			Log.Debug($"Replay {kind} tick {SimContext.Tick} own={own} {s}");
			string replayed = Hud.F_Command.GetValue(obj)?.GetType().Name ?? "order";
			Blackbox.Crumb($"replay {kind} {replayed} {player}", $"replay {kind} {replayed} of player {player} for {list.Count} ({Breadcrumbs.Describe(list.FirstOrDefault())}) at tick {SimContext.Tick}");
			if (kind == CmdKind.HudExecute)
			{
				bool placement = Hud.IsPlacement(Hud.F_Command.GetValue(obj));
				if (placement)
				{
					if (_buildTick != SimContext.Tick)
					{
						_buildTick = SimContext.Tick;
						_buildSpots.Clear();
					}
					string text = s.CommandId.ToString();
					PointF pos = s.Target.Pos;
					string item = text + "@" + pos.ToString();
					if (!_buildSpots.Add(item))
					{
						pos = s.Target.Pos;
						Log.Debug("Replay: duplicate placement on " + pos.ToString() + " this tick, dropped");
						_refused = true;
						return;
					}
					// Two players can place on the same spot in the same tick; the game would place both (it checks only this PC's preview).
					// mc26: the Silent Beholder is built onto the command center, not on a site: its "site" is wherever the mouse
					// was, so the overlap check dropped it whenever that was over one of the player's buildings
					if (!BuildsOnto(Hud.F_Command.GetValue(obj)) && Builds.SiteHasPlayerStructure(Hud.F_Target.GetValue(obj), list.FirstOrDefault(), out var what))
					{
						Log.Info("Replay: placement overlaps " + what + ", dropped");
						_refused = true;
						return;
					}
				}
				object value9 = Hud.F_Command.GetValue(obj);
				if (value9 == null)
				{
					Log.Warn(string.Format("Replay: command id {0} not found on {1}", s.CommandId, string.Join(",", list.Select((DXEntity e) => e.GetType().Name))));
				}
				else if (Hud.SlotOf(value9) >= 0)
				{
					Log.Info($"Replay {value9.GetType().Name} slot {Hud.SlotOf(value9)} tick {SimContext.Tick} on {list.FirstOrDefault()?.GetType().Name}");
				}
				Diagnose(obj, list, s);
				if (Colonies.On)
				{
					Colonies.LogBuild($"replayed (player {player})", value9, list);
				}
				// what the command did here: a placement places a building (or clears its site first); a build / train
				// order runs only on the selected that can carry it out (the game's own check, the resources)
				int placedBefore = Builds.Placed;
				bool noneCan = !placement && value9 != null && Hud.SlotOf(value9) >= 0 && !AnyCanExecute(value9, list);
				Hud.ExecuteCommand.Invoke(obj, new object[1] { s.Flag });
				// (the Silent Beholder goes onto the command center: no building is placed for it)
				if ((placement && !BuildsOnto(value9)) ? (Builds.Placed == placedBefore) : noneCan)
				{
					_refused = true;
				}
				if (!own && value9 != null)
				{
					// Another player's order: show its marker in their colour.
					OrderMarkers.OnCommand(player, value9, s, game);
				}
			}
			else
			{
				Hud.RightClick.Invoke(obj, new object[1]);
				if (!own)
				{
					OrderMarkers.OnRightClick(player, s, game);
				}
			}
		}
		catch (Exception ex)
		{
			Log.Error("Replay of " + kind.ToString() + " failed (" + s?.ToString() + ")", ex.InnerException ?? ex);
		}
		finally
		{
			Active = false;
			IsOwn = false;
			Modifiers = 0;
			Feedback.Quiet = false;
			Builds.EndReplay();
			Hud.SelectionSet.SetValue(null, value);
			Hud.F_Command.SetValue(obj, value2);
			Hud.F_Target.SetValue(obj, value3);
			Hud.F_MouseEntity.SetValue(obj, value4);
			Hud.F_MousePoint.SetValue(obj, value5);
			Hud.F_MouseCell.SetValue(obj, value6);
			Hud.F_Bool4.SetValue(obj, value7);
			Hud.F_Reentry.SetValue(obj, value8);
			Colonies.RestoreHudCC(hudCC);
		}
	}
}
