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

public static class Replay
{
	[ThreadStatic]
	public static bool Active;

	[ThreadStatic]
	public static int Modifiers;

	public const int ModShift = 1;

	public const int ModCtrl = 2;

	public const int ModAlt = 4;

	[ThreadStatic]
	private static bool _realKeyRead;

	[ThreadStatic]
	public static bool IsOwn;

	private static MethodInfo _canExecute;

	private static MethodInfo _commandable;

	private static FieldInfo _reason;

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

	public static bool IsRealKeyDown(DXKeys k)
	{
		return RealKey(k);
	}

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

	public static void Execute(NetCommand c, int me)
	{
		CmdKind kind = (CmdKind)c.Kind;
		switch (kind)
		{
		case CmdKind.HudExecute:
		case CmdKind.HudRightClick:
			ReplayHud(kind, HudSnapshot.Deserialize(c.Data), c.Player == me, c.Player);
			break;
		case CmdKind.ChooseMayor:
			Mayors.Apply(c.Data, c.Player == me);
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

	private static void ReplayHud(CmdKind kind, HudSnapshot s, bool own, int player)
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
		if (list.Count == 0 && s.Selection.Length != 0)
		{
			Log.Debug("Replay: selection gone, skipping " + kind);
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
			if (kind == CmdKind.HudExecute)
			{
				if (Hud.IsPlacement(Hud.F_Command.GetValue(obj)))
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
						return;
					}
					if (Builds.SiteHasPlayerStructure(Hud.F_Target.GetValue(obj), list.FirstOrDefault(), out var what))
					{
						Log.Debug("Replay: placement overlaps " + what + ", dropped");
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
				Hud.ExecuteCommand.Invoke(obj, new object[1] { s.Flag });
				if (!own && value9 != null)
				{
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
		}
	}
}
