using System;
using System.Collections;
using System.IO;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// Cancelling orders (the unit's current order or one in its queue) as lockstep commands. The game cancels on the spot
/// when the player clicks; in a session the click is captured instead and sent as <see cref="CmdKind.CancelOrder"/>,
/// which every PC runs at the same tick through <see cref="Execute"/>.
/// <para>Orders are identified by an index and an "identity" string (command type, plus the target entity's type), so
/// the right order is cancelled even if the queue changed between the click and the tick the command runs.</para>
/// </summary>
public static class Queue
{
	/// <summary>CCommandable::method_7: cancels the order in progress.</summary>
	private static MethodInfo _cancelCurrent;

	/// <summary>CCommandable::method_4(int): cancels a queued order by index.</summary>
	private static MethodInfo _cancelQueued;

	/// <summary>CCommandable::method_0: the command in progress.</summary>
	private static MethodInfo _current;

	/// <summary>ZXOrder::method_0: an order's command.</summary>
	private static MethodInfo _orderCommand;

	/// <summary>ZXEntity::method_2: the entity's CCommandable component.</summary>
	private static MethodInfo _commandable;

	/// <summary>CCommandable.OrdersQueued: the order queue (an IList, locked while read).</summary>
	private static PropertyInfo _orders;

	/// <summary>
	/// True when a click should be captured as a command rather than run: a session is running and the cancel is the
	/// local player's (not a replayed command, not inside the sim, not during a resync replay).
	/// </summary>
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

	/// <summary>Resolves the game's members and hooks the two cancel methods.</summary>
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

	/// <summary>Cancel of the order in progress: captured as index -1.</summary>
	private static bool CancelCurrentPrefix(object __instance)
	{
		if (Session.OrdersOnHold)
		{
			Session.OrderHeld("cancel order");
			return false;
		}
		if (!Capture)
		{
			return true;
		}
		return Queue_(__instance, -1, Identity(SafeCurrent(__instance)));
	}

	/// <summary>Cancel of queued order <paramref name="__0"/>.</summary>
	private static bool CancelQueuedPrefix(object __instance, int __0)
	{
		if (Session.OrdersOnHold)
		{
			Session.OrderHeld("cancel order");
			return false;
		}
		if (!Capture)
		{
			return true;
		}
		return Queue_(__instance, __0, Identity(OrderCommand(__instance, __0)));
	}

	/// <summary>
	/// Queues a CancelOrder (entity id, index, identity). A failed capture must not change just this PC's queue.
	/// </summary>
	private static bool Queue_(object commandable, int index, string what)
	{
		try
		{
			DXEntity dXEntity = (commandable as DXComponent)?.Entity;
			if (dXEntity == null)
			{
				Log.Warn("CancelOrder skipped: no entity for the order");
				return false;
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
			Log.Error("CancelOrder capture failed; order not cancelled", e);
		}
		return false;
	}

	/// <summary>The command in progress, or null.</summary>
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

	/// <summary>The order queue, or null.</summary>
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

	/// <summary>The command of queued order <paramref name="i"/>, or null if out of range.</summary>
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

	/// <summary>"CommandType" or "CommandType:TargetEntityType": identifies an order well enough to find it again.</summary>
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

	/// <summary>
	/// Runs a CancelOrder command on every PC. Cancels the order in progress if it still matches, otherwise looks for the
	/// queued order at its index or, failing that, the first one with the same identity. A queued order that has since
	/// started is cancelled as the order in progress.
	/// </summary>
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
		// Marks the cancel as a replayed command, so the cancel prefixes don't capture it again.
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
