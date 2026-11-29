using System;
using System.Collections;
using System.IO;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

public static class Queue
{
	private static MethodInfo _cancelCurrent;

	private static MethodInfo _cancelQueued;

	private static MethodInfo _current;

	private static MethodInfo _orderCommand;

	private static MethodInfo _commandable;

	private static PropertyInfo _orders;

	private static bool Capture
	{
		get
		{
			if (Session.LockstepRunning && !Replay.Active && !SimContext.InSim)
			{
				return !(Session.Instance?.Replaying ?? true);
			}
			return false;
		}
	}

	public static void Patch(Harmony h)
	{
		_cancelCurrent = G.M("ZX.Components.CCommandable::method_7");
		_cancelQueued = G.M("ZX.Components.CCommandable::method_4");
		_current = G.M("ZX.Components.CCommandable::method_0");
		_orders = G.T("ZX.Components.CCommandable").GetProperty("OrdersQueued", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		_orderCommand = G.M("ZX.Commands.ZXOrder::method_0");
		_commandable = G.M("ZX.Entities.ZXEntity::method_2");
		h.Patch(_cancelCurrent, new HarmonyMethod(typeof(Queue), "CancelCurrentPrefix"));
		h.Patch(_cancelQueued, new HarmonyMethod(typeof(Queue), "CancelQueuedPrefix"));
	}

	private static bool CancelCurrentPrefix(object __instance)
	{
		if (!Capture)
		{
			return true;
		}
		return Queue_(__instance, -1, Identity(SafeCurrent(__instance)));
	}

	private static bool CancelQueuedPrefix(object __instance, int __0)
	{
		if (!Capture)
		{
			return true;
		}
		return Queue_(__instance, __0, Identity(OrderCommand(__instance, __0)));
	}

	private static bool Queue_(object commandable, int index, string what)
	{
		try
		{
			DXEntity dXEntity = (commandable as DXComponent)?.Entity;
			if (dXEntity == null)
			{
				return true;
			}
			using (MemoryStream memoryStream = new MemoryStream())
			{
				using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
				binaryWriter.Write(dXEntity.ID);
				binaryWriter.Write(index);
				binaryWriter.Write(what ?? "");
				binaryWriter.Flush();
				Session.Instance.QueueCommand(CmdKind.CancelOrder, memoryStream.ToArray());
			}
			Log.Info(string.Format("Captured CancelOrder {0} ({1}) on {2}#{3:X}", (index < 0) ? "in progress" : ("queued #" + index), what, dXEntity.GetType().Name, dXEntity.ID));
		}
		catch (Exception e)
		{
			Log.Error("CancelOrder capture failed", e);
			return true;
		}
		return false;
	}

	private static object SafeCurrent(object commandable)
	{
		try
		{
			return _current.Invoke(commandable, null);
		}
		catch
		{
			return null;
		}
	}

	private static IList Orders(object commandable)
	{
		try
		{
			return _orders.GetValue(commandable) as IList;
		}
		catch
		{
			return null;
		}
	}

	private static object OrderCommand(object commandable, int i)
	{
		IList list = Orders(commandable);
		if (list == null)
		{
			return null;
		}
		lock (list)
		{
			return (i >= 0 && i < list.Count) ? _orderCommand.Invoke(list[i], null) : null;
		}
	}

	private static string Identity(object cmd)
	{
		if (cmd == null)
		{
			return "";
		}
		string text = cmd.GetType().Name;
		try
		{
			object obj = cmd.GetType().GetProperty("Entity", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(cmd);
			if (obj != null)
			{
				text = text + ":" + obj.GetType().Name;
			}
		}
		catch
		{
		}
		return text;
	}

	public static void Execute(byte[] data)
	{
		BinaryReader binaryReader = new BinaryReader(new MemoryStream(data));
		ulong num = binaryReader.ReadUInt64();
		int num2 = binaryReader.ReadInt32();
		string text = binaryReader.ReadString();
		DXEntity dXEntity = DXGame.Current?.GetEntityByID(num);
		if (dXEntity == null || dXEntity.Disposed)
		{
			Log.Info($"CancelOrder: entity #{num:X} is gone");
			return;
		}
		object obj;
		try
		{
			obj = _commandable.Invoke(dXEntity, null);
		}
		catch
		{
			obj = null;
		}
		if (obj == null)
		{
			Log.Warn($"CancelOrder: {dXEntity.GetType().Name}#{num:X} has no command queue");
			return;
		}
		bool active = Replay.Active;
		Replay.Active = true;
		try
		{
			if (num2 < 0)
			{
				string text2 = Identity(SafeCurrent(obj));
				if (text2 != text)
				{
					Log.Info("CancelOrder: the order in progress is now '" + text2 + "', not '" + text + "' - nothing cancelled");
				}
				else
				{
					_cancelCurrent.Invoke(obj, null);
					Log.Info($"CancelOrder tick {SimContext.Tick}: in progress ({text}) on {dXEntity.GetType().Name}#{num:X}");
				}
				return;
			}
			IList list = Orders(obj);
			if (list == null)
			{
				return;
			}
			int num3 = -1;
			lock (list)
			{
				if (num2 < list.Count && Identity(_orderCommand.Invoke(list[num2], null)) == text)
				{
					num3 = num2;
				}
				else
				{
					for (int i = 0; i < list.Count; i++)
					{
						if (Identity(_orderCommand.Invoke(list[i], null)) == text)
						{
							num3 = i;
							break;
						}
					}
				}
			}
			if (num3 < 0)
			{
				if (Identity(SafeCurrent(obj)) == text && num2 == 0)
				{
					_cancelCurrent.Invoke(obj, null);
					Log.Info($"CancelOrder tick {SimContext.Tick}: queued #0 ({text}) had started - cancelled in progress");
				}
				else
				{
					Log.Info("CancelOrder: no '" + text + "' order left in the queue - nothing cancelled");
				}
				return;
			}
			_cancelQueued.Invoke(obj, new object[1] { num3 });
			Log.Info($"CancelOrder tick {SimContext.Tick}: queued #{num3} ({text}) on {dXEntity.GetType().Name}#{num:X}");
		}
		catch (Exception ex)
		{
			Log.Error("CancelOrder failed", ex.InnerException ?? ex);
		}
		finally
		{
			Replay.Active = active;
		}
	}
}
