using System;
using System.Drawing;
using System.Drawing.Text;
using System.Reflection;
using System.Text;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// 0.22.0: sending supplies to a teammate's colony (multi-colony games only), with a flat 10% tax: the sender pays N,
/// the receiver gets floor(N x 0.9).
///
/// Only the stockpiled resources move: gold, wood, stone, iron and oil (ZXLevelState int_6, int_2..int_5; each
/// player's own colony state, see <see cref="Colonies"/>). Food, energy and workers are capacities of the buildings,
/// not stock, and can't be sent.
///
/// A transfer is a lockstep command (<see cref="CmdKind.SendSupplies"/>): every PC runs it at the same tick and checks
/// it there, against the colonies as they are then - the sender's and the receiver's colonies standing, the amount
/// cut to what the sender has, and to what fits the receiver's storage (wood/stone/iron/oil up to the storage
/// capacity int_8, gold up to 40 x it): only what fits is sent (and taxed), nothing is lost to a full storage.
///
/// The choices (teammate, resource, amount: 50, 100, 250, 500, 1000, all) are made on the Trade page of the co-op
/// panel (<see cref="TradeHud"/>) with the mouse, or with the keys (the real keyboard, never part of the game state):
/// Ctrl+Shift+T opens/closes the page; while it is open that way, 1-5 pick the resource, + / - the amount, Tab the
/// teammate, Enter sends and Esc closes, and the game's own hotkeys (control groups, pause...) don't get the keys.
/// </summary>
public static class Supplies
{
	/// <summary>The resources by their number in the command (the protocol: never reorder).</summary>
	private static readonly string[] Names = new string[5] { "gold", "wood", "stone", "iron", "oil" };

	private static readonly string[] Fields = new string[5] { "int_6", "int_2", "int_3", "int_4", "int_5" };

	private const int GoldIndex = 0;

	/// <summary>Gold storage is this many times the resource storage (ZXLevelState.TotalGoldStorage).</summary>
	private const int GoldPerStorage = 40;

	/// <summary>The amount steps; <see cref="All"/> sends everything the sender has when the command runs.</summary>
	private static readonly int[] Steps = new int[6] { 50, 100, 250, 500, 1000, All };

	private const int All = int.MaxValue;

	private const byte Version = 1;

	private static FieldInfo[] _fields;

	private static FieldInfo _storage;

	private static bool _broken;

	// ---- the trade page's state (local only) ----

	private static int _lastFrame;

	private static int _res = 1;

	private static int _step = 1;

	private static int _to = -1;

	private static bool _toggleDown;

	private static readonly bool[] _prev = new bool[256];

	private static readonly DXKeys[] Tracked = new DXKeys[17]
	{
		DXKeys.D1, DXKeys.D2, DXKeys.D3, DXKeys.D4, DXKeys.D5,
		DXKeys.NumPad1, DXKeys.NumPad2, DXKeys.NumPad3, DXKeys.NumPad4, DXKeys.NumPad5,
		DXKeys.Oemplus, DXKeys.Add, DXKeys.OemMinus, DXKeys.Subtract,
		DXKeys.Tab, DXKeys.Enter, DXKeys.Escape
	};

	/// <summary>The trade page is open with the keys (the HUD's key handler leaves the keys to it). False once the
	/// frames stop coming (the game ended).</summary>
	public static bool Open => CoopHud.Current == CoopHud.Page.Trade && CoopHud.TradeKeys && unchecked(Environment.TickCount - _lastFrame) < 1000;

	private static bool Resolve()
	{
		if (_fields != null)
		{
			return true;
		}
		if (_broken)
		{
			return false;
		}
		try
		{
			FieldInfo[] array = new FieldInfo[Fields.Length];
			for (int i = 0; i < Fields.Length; i++)
			{
				array[i] = G.F("ZX.ZXLevelState::" + Fields[i]);
			}
			_storage = G.F("ZX.ZXLevelState::int_8");
			if (_storage == null || Array.IndexOf(array, null) >= 0)
			{
				throw new InvalidOperationException("a resource field of the colony state wasn't found");
			}
			_fields = array;
			return true;
		}
		catch (Exception ex)
		{
			_broken = true;
			Log.Error("Supplies: unavailable", ex);
			return false;
		}
	}

	private static int Get(object state, int res)
	{
		return (int)_fields[res].GetValue(state);
	}

	/// <summary>How much of a resource the colony can still take (0 when full, or above its capacity).</summary>
	private static int Room(object state, int res)
	{
		long cap = (long)(int)_storage.GetValue(state) * (res == GoldIndex ? GoldPerStorage : 1);
		return (int)Math.Max(0L, Math.Min(int.MaxValue, cap - Get(state, res)));
	}

	/// <summary>What arrives of <paramref name="sent"/>: 90%, rounded down.</summary>
	private static int AfterTax(int sent)
	{
		return (int)((long)sent * 9L / 10L);
	}

	/// <summary>The least that must be sent for <paramref name="arrive"/> to arrive: ceil(arrive / 0.9).</summary>
	private static int SentFor(int arrive)
	{
		return (int)(((long)arrive * 10L + 8L) / 9L);
	}

	private static string AmountText(int n)
	{
		if (n != All)
		{
			return n.ToString();
		}
		return "all";
	}

	// ---- the command (every PC, same tick) ----

	/// <summary>Runs a transfer on every PC at its tick (see the class summary). Feedback is shown only to the two players.</summary>
	public static void Execute(byte[] data, int sender, int me)
	{
		try
		{
			if (data == null || data.Length < 7 || data[0] != Version)
			{
				Log.Warn("Supplies: malformed command from player " + sender);
				return;
			}
			int to = data[1];
			int res = data[2];
			int requested = BitConverter.ToInt32(data, 3);
			bool own = sender == me;
			if (!Colonies.On || Colonies.Players < 2 || !Resolve())
			{
				Log.Info("Supplies: not a multi-colony game - dropped");
				return;
			}
			if (res < 0 || res >= Names.Length || requested <= 0 || to == sender || to >= Colonies.Players || sender < 0 || sender >= Colonies.Players)
			{
				Log.Warn($"Supplies: invalid transfer from player {sender} (to {to}, resource {res}, amount {requested}) - dropped");
				return;
			}
			string name = Names[res];
			if (Colonies.IsOut(sender))
			{
				Log.Info($"Supplies: player {sender}'s colony has fallen - their transfer is dropped");
				return;
			}
			if (Colonies.IsOut(to))
			{
				Log.Info($"Supplies: player {to}'s colony has fallen - transfer from player {sender} dropped");
				if (own)
				{
					Session.Instance?.ShowNotice("Supplies not sent: " + Pings.NameOf(to) + "'s colony has fallen", 5000);
				}
				return;
			}
			object from = Colonies.StateOf(sender);
			object dest = Colonies.StateOf(to);
			if (from == null || dest == null || from == dest)
			{
				Log.Warn($"Supplies: no colony state for player {sender} or {to} - dropped");
				return;
			}
			int have = Get(from, res);
			int sent = Math.Min(requested, Math.Max(0, have));
			int arrive = AfterTax(sent);
			int room = Room(dest, res);
			bool full = arrive > room;
			if (full)
			{
				// only what fits is sent (and taxed): nothing is lost to a full storage
				arrive = room;
				sent = Math.Min(sent, SentFor(arrive));
			}
			if (arrive <= 0)
			{
				Log.Info($"Supplies: player {sender} -> {to}: nothing to send ({name}: has {have}, asked {AmountText(requested)}, room {room}) at tick {SimContext.Tick}");
				if (own)
				{
					Session.Instance?.ShowNotice((room <= 0) ? ("Supplies not sent: " + Pings.NameOf(to) + "'s " + name + " storage is full") : ((have <= 0) ? ("Supplies not sent: you have no " + name) : ("Supplies not sent: too little " + name + " (nothing would arrive after the 10% tax)")), 5000);
				}
				return;
			}
			int saved = Ownership.Enter(sender);
			try
			{
				_fields[res].SetValue(from, have - sent);
			}
			finally
			{
				Ownership.Restore(saved);
			}
			saved = Ownership.Enter(to);
			try
			{
				_fields[res].SetValue(dest, Get(dest, res) + arrive);
			}
			finally
			{
				Ownership.Restore(saved);
			}
			Log.Info($"Supplies: player {sender} -> {to}: {sent} {name} sent, {arrive} arrived (asked {AmountText(requested)}{(full ? ", receiver's storage full" : "")}) at tick {SimContext.Tick}");
			if (own)
			{
				string text = $"You sent {sent} {name} to {Pings.NameOf(to)} ({arrive} arrived, 10% tax)";
				if (full)
				{
					text += " - their storage is full, the rest stayed with you";
				}
				Session.Instance?.ShowNotice(text, 6000);
			}
			else if (to == me)
			{
				Session.Instance?.ShowNotice($"{Pings.NameOf(sender)} sent you {arrive} {name}", 6000);
			}
		}
		catch (Exception ex)
		{
			Log.Error("Supplies: transfer failed", ex.InnerException ?? ex);
		}
	}

	// ---- the trade page's choices (local only; TradeHud shows them, the keys below change them too) ----

	/// <summary>The number of resources that can be sent.</summary>
	internal const int ResourceCount = 5;

	/// <summary>A resource's name ("gold", "wood"...).</summary>
	internal static string ResourceName(int res)
	{
		return Names[res];
	}

	/// <summary>The chosen resource (0 gold, 1 wood, 2 stone, 3 iron, 4 oil).</summary>
	internal static int Resource
	{
		get
		{
			return _res;
		}
		set
		{
			_res = Math.Max(0, Math.Min(ResourceCount - 1, value));
		}
	}

	/// <summary>The chosen amount; <see cref="All"/> sends everything.</summary>
	internal static int Amount => Steps[_step];

	internal static bool AmountIsAll => Steps[_step] == All;

	internal static bool CanStepUp => _step < Steps.Length - 1;

	internal static bool CanStepDown => _step > 0;

	/// <summary>The next larger (+1) or smaller (-1) amount.</summary>
	internal static void StepBy(int d)
	{
		_step = Math.Max(0, Math.Min(Steps.Length - 1, _step + d));
	}

	/// <summary>Why this player can't send supplies now (null: they can).</summary>
	internal static string Unavailable(Session s)
	{
		if (!Colonies.On || Colonies.Players < 2)
		{
			return "Sending supplies needs a multi-colony game - each player with their own colony";
		}
		if (!Resolve())
		{
			return "Sending supplies is unavailable (see the log)";
		}
		if (Colonies.IsOut(s.Me))
		{
			return "Your colony has fallen - you can't send supplies";
		}
		if (NextRecipient(s.Me, -1) < 0)
		{
			return "No teammate's colony is standing to send supplies to";
		}
		return null;
	}

	/// <summary>The chosen teammate, or the next one whose colony stands if the choice isn't valid any more (-1: none).</summary>
	internal static int Recipient(Session s)
	{
		if (_to < 0 || _to == s.Me || _to >= Colonies.Players || Colonies.IsOut(_to))
		{
			_to = NextRecipient(s.Me, -1);
		}
		return _to;
	}

	/// <summary>Chooses a teammate (one whose colony stands).</summary>
	internal static void SetRecipient(Session s, int p)
	{
		if (p >= 0 && p != s.Me && p < Colonies.Players && !Colonies.IsOut(p))
		{
			_to = p;
		}
	}

	/// <summary>The next teammate after <paramref name="after"/> whose colony stands (-1: none).</summary>
	internal static int NextRecipient(int me, int after)
	{
		int players = Colonies.Players;
		for (int i = 1; i <= players; i++)
		{
			int p = ((after < 0 ? me : after) + i) % players;
			if (p != me && !Colonies.IsOut(p))
			{
				return p;
			}
		}
		return -1;
	}

	/// <summary>How much of a resource a player's colony has now (0 if unknown).</summary>
	internal static int Have(int player, int res)
	{
		object state = Resolve() ? Colonies.StateOf(player) : null;
		return (state == null) ? 0 : Math.Max(0, Get(state, res));
	}

	/// <summary>How much of a resource a player's colony can still take (0 if unknown).</summary>
	internal static int RoomOf(int player, int res)
	{
		object state = Resolve() ? Colonies.StateOf(player) : null;
		return (state == null) ? 0 : Room(state, res);
	}

	/// <summary>What would arrive now of the chosen amount of the chosen resource (after the tax, limited by their storage).</summary>
	internal static int Arriving(Session s, out bool storageFull)
	{
		int to = Recipient(s);
		int sent = Math.Min(Amount, Have(s.Me, _res));
		int arrive = AfterTax(sent);
		int room = (to >= 0) ? RoomOf(to, _res) : 0;
		storageFull = arrive > room;
		return Math.Min(arrive, room);
	}

	// ---- the keys ----

	private static bool Pressed(DXKeys k)
	{
		bool down = Replay.IsRealKeyDown(k);
		int i = (int)k & 0xFF;
		bool was = _prev[i];
		_prev[i] = down;
		return down && !was;
	}

	private static bool Pressed(DXKeys a, DXKeys b)
	{
		bool num = Pressed(a);
		return Pressed(b) || num;
	}

	/// <summary>Takes the keys' current state, so a key already held doesn't count as a press.</summary>
	internal static void Prime()
	{
		foreach (DXKeys k in Tracked)
		{
			_prev[(int)k & 0xFF] = Replay.IsRealKeyDown(k);
		}
	}

	/// <summary>
	/// Every frame while a game runs (from the session's pump): Ctrl+Shift+T opens or closes the trade page of the
	/// co-op panel with the keys; while it is open that way, 1-5, +/-, Tab, Enter and Esc work it.
	/// </summary>
	public static void Frame()
	{
		_lastFrame = Environment.TickCount;
		Session s = Session.Instance;
		try
		{
			if (s == null || !Session.LockstepRunning || s.Replaying)
			{
				_toggleDown = false;
				return;
			}
			bool toggle = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.T);
			bool toggled = toggle && !_toggleDown;
			_toggleDown = toggle;
			if (toggled)
			{
				if (CoopHud.Current == CoopHud.Page.Trade && CoopHud.TradeKeys)
				{
					CoopHud.Show(CoopHud.Page.None);
					return;
				}
				string why = Unavailable(s);
				if (why != null)
				{
					s.ShowNotice(why, 5000);
					return;
				}
				CoopHud.Show(CoopHud.Page.Trade, keys: true);
				Log.Info("Supplies: trade page opened with the keys (Ctrl+Shift+T)");
			}
			if (!Open)
			{
				return;
			}
			for (int i = 0; i < ResourceCount; i++)
			{
				if (Pressed(DXKeys.D1 + i, DXKeys.NumPad1 + i))
				{
					_res = i;
				}
			}
			if (Pressed(DXKeys.Oemplus, DXKeys.Add))
			{
				StepBy(1);
			}
			if (Pressed(DXKeys.OemMinus, DXKeys.Subtract))
			{
				StepBy(-1);
			}
			if (Pressed(DXKeys.Tab))
			{
				_to = NextRecipient(s.Me, Recipient(s));
			}
			bool send = Pressed(DXKeys.Enter);
			if (Pressed(DXKeys.Escape))
			{
				CoopHud.Show(CoopHud.Page.None);
				return;
			}
			if (send)
			{
				Send(s);
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Supplies keys: " + ex.Message);
			CoopHud.Show(CoopHud.Page.None);
		}
	}

	/// <summary>Queues the chosen transfer (checked again, and cut to what's there, when it runs on every PC).</summary>
	internal static void Send(Session s)
	{
		string why = Unavailable(s);
		if (why != null)
		{
			s.ShowNotice(why, 4000);
			return;
		}
		int to = Recipient(s);
		int have = Have(s.Me, _res);
		int amount = Steps[_step];
		int sent = Math.Min(amount, have);
		if (AfterTax(sent) <= 0)
		{
			s.ShowNotice((have <= 0) ? ("You have no " + Names[_res] + " to send") : ("Too little " + Names[_res] + " to send (nothing would arrive after the 10% tax)"), 4000);
			return;
		}
		byte[] data = new byte[7];
		data[0] = Version;
		data[1] = (byte)to;
		data[2] = (byte)_res;
		BitConverter.GetBytes(amount).CopyTo(data, 3);
		s.QueueCommand(CmdKind.SendSupplies, data);
		Log.Info($"Supplies: queued {AmountText(amount)} {Names[_res]} to player {to}");
	}

	/// <summary>The session ended (game over, player left, resync): the keys go back to the game.</summary>
	public static void Reset()
	{
		_toggleDown = false;
		_to = -1;
	}
}
