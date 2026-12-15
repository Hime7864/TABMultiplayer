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
/// 0.22.0: sending supplies to another colony (multi-colony games only; teams: to another team's colony - teammates share
/// theirs), with a flat 25% tax (10% up to 0.23.0): the sender pays N, the receiver gets floor(N x 0.75).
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
/// The choices (teammate, resource, amount: a slider from nothing to all this colony has) are made on the Trade page
/// of the co-op panel (<see cref="TradeHud"/>) with the mouse, or with the keys (the real keyboard, never part of the
/// game state): Ctrl+Shift+T opens/closes the page; while it is open that way, 1-5 pick the resource, + / - move the
/// amount by a twentieth of what there is, Tab the teammate, Enter sends and Esc closes, and the game's own hotkeys
/// (control groups, pause...) don't get the keys. An amount beyond what the teammate's storage can take (after the
/// tax) is shown in red and isn't sent: only what fills their storage exactly is.
/// </summary>
public static class Supplies
{
	/// <summary>The resources by their number in the command (the protocol: never reorder).</summary>
	private static readonly string[] Names = new string[5] { "gold", "wood", "stone", "iron", "oil" };

	private static readonly string[] Fields = new string[5] { "int_6", "int_2", "int_3", "int_4", "int_5" };

	private const int GoldIndex = 0;

	/// <summary>Gold storage is this many times the resource storage (ZXLevelState.TotalGoldStorage).</summary>
	private const int GoldPerStorage = 40;

	/// <summary>The tax on a transfer, in percent: the receiver gets the rest, rounded down.</summary>
	internal const int TaxPercent = 25;

	private const byte Version = 1;

	private static FieldInfo[] _fields;

	private static FieldInfo _storage;

	private static bool _broken;

	// ---- the trade page's state (local only) ----

	private static int _lastFrame;

	private static int _res = 1;

	/// <summary>The chosen amount (cut to what the colony has when shown or sent); <see cref="_all"/>: everything.</summary>
	private static int _amount;

	private static bool _all;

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

	/// <summary>What arrives of <paramref name="sent"/>: all but the tax, rounded down.</summary>
	private static int AfterTax(int sent)
	{
		return (int)((long)sent * (100 - TaxPercent) / 100L);
	}

	/// <summary>The least that must be sent for exactly <paramref name="arrive"/> to arrive: ceil(arrive / (1 - tax)).</summary>
	private static int SentFor(int arrive)
	{
		return (int)Math.Min(int.MaxValue, ((long)arrive * 100L + (100 - TaxPercent - 1)) / (100 - TaxPercent));
	}

	// ---- the command (every PC, same tick) ----

	/// <summary>Runs a transfer on every PC at its tick (see the class summary): from the sender's colony to the colony in
	/// the command. Feedback is shown only to the sender and the receiving team.</summary>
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
			int colony = ColonyMap.ColonyOf(sender);
			int res = data[2];
			int requested = BitConverter.ToInt32(data, 3);
			bool own = sender == me;
			if (!Colonies.On || Colonies.Players < 2 || !Resolve())
			{
				Log.Info("Supplies: not a multi-colony game - dropped");
				return;
			}
			if (res < 0 || res >= Names.Length || requested <= 0 || to == colony || to >= Colonies.Players || colony < 0 || colony >= Colonies.Players)
			{
				Log.Warn($"Supplies: invalid transfer from player {sender} of colony {colony} (to colony {to}, resource {res}, amount {requested}) - dropped");
				return;
			}
			string name = Names[res];
			object from = Colonies.StateOf(colony);
			object dest = Colonies.StateOf(to);
			if (from == null || dest == null || from == dest)
			{
				Log.Warn($"Supplies: no colony state for colony {colony} or {to} - dropped");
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
				Log.Info($"Supplies: player {sender} (colony {colony}) -> colony {to}: nothing to send ({name}: has {have}, asked {requested}, room {room}) at tick {SimContext.Tick}");
				if (own)
				{
					Session.Instance?.ShowNotice((room <= 0) ? ("Supplies not sent: " + ColonyMap.Label(to) + "'s " + name + " storage is full") : ((have <= 0) ? ("Supplies not sent: you have no " + name) : ("Supplies not sent: too little " + name + $" (nothing would arrive after the {TaxPercent}% tax)")), 5000);
				}
				return;
			}
			int saved = Ownership.Enter(colony);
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
			Log.Info($"Supplies: player {sender} (colony {colony}) -> colony {to}: {sent} {name} sent, {arrive} arrived (asked {requested}{(full ? ", receiver's storage full" : "")}) at tick {SimContext.Tick}");
			if (own)
			{
				string text = $"You sent {sent} {name} to {ColonyMap.Label(to)} ({arrive} arrived, {TaxPercent}% tax)";
				if (full)
				{
					text += " - their storage is full, the rest stayed with you";
				}
				Session.Instance?.ShowNotice(text, 6000);
			}
			else if (to == ColonyMap.ColonyOf(me))
			{
				Session.Instance?.ShowNotice($"{Pings.NameOf(sender)} sent your colony {arrive} {name}", 6000);
			}
			else if (colony == ColonyMap.ColonyOf(me))
			{
				Session.Instance?.ShowNotice($"{Pings.NameOf(sender)} sent {sent} {name} to {ColonyMap.Label(to)} ({arrive} arrived)", 6000);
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

	/// <summary>The amount on the slider: what the player chose, cut to what their colony has of the chosen resource.</summary>
	internal static int Chosen(Session s)
	{
		int have = Have(s.MyColony, _res);
		return _all ? have : Math.Min(_amount, have);
	}

	/// <summary>Sets the slider to a fraction (0 to 1) of what the colony has; at the far right it follows the stock (all).</summary>
	internal static void SetFraction(Session s, float f)
	{
		int have = Have(s.MyColony, _res);
		f = Math.Max(0f, Math.Min(1f, f));
		_all = f >= 0.995f;
		_amount = _all ? have : (int)Math.Round(f * have);
	}

	/// <summary>Moves the amount up (+1) or down (-1) by a twentieth of what the colony has.</summary>
	internal static void StepBy(Session s, int d)
	{
		int have = Have(s.MyColony, _res);
		int step = Math.Max(1, (int)Math.Round(have / 20.0));
		_amount = Math.Max(0, Math.Min(have, Chosen(s) + d * step));
		_all = have > 0 && _amount >= have;
	}

	/// <summary>The most worth sending to the chosen teammate: what fills their storage exactly after the tax (int.MaxValue: no teammate).</summary>
	internal static int Cap(Session s)
	{
		int to = Recipient(s);
		return (to >= 0) ? SentFor(RoomOf(to, _res)) : int.MaxValue;
	}

	/// <summary>What would be sent now: the slider's amount, but no more than fills the teammate's storage.</summary>
	internal static int ToSend(Session s)
	{
		return Math.Min(Chosen(s), Cap(s));
	}

	/// <summary>Why this player can't send supplies now (null: they can).</summary>
	internal static string Unavailable(Session s)
	{
		if (!Colonies.On || Colonies.Players < 2)
		{
			return "Needs a multi-colony game";
		}
		if (!Resolve())
		{
			return "Trading is unavailable";
		}
		if (NextRecipient(s.MyColony, -1) < 0)
		{
			return "No other colony left";
		}
		return null;
	}

	/// <summary>The chosen colony, or the next one if the choice isn't valid any more (-1: none).</summary>
	internal static int Recipient(Session s)
	{
		if (_to < 0 || _to == s.MyColony || _to >= Colonies.Players)
		{
			_to = NextRecipient(s.MyColony, -1);
		}
		return _to;
	}

	/// <summary>Chooses another colony.</summary>
	internal static void SetRecipient(Session s, int p)
	{
		if (p >= 0 && p != s.MyColony && p < Colonies.Players)
		{
			_to = p;
		}
	}

	/// <summary>The next colony after <paramref name="after"/>, other than <paramref name="me"/> (-1: none).</summary>
	internal static int NextRecipient(int me, int after)
	{
		int players = Colonies.Players;
		for (int i = 1; i <= players; i++)
		{
			int p = ((after < 0 ? me : after) + i) % players;
			if (p != me)
			{
				return p;
			}
		}
		return -1;
	}

	/// <summary>How much of a resource a colony has now (0 if unknown).</summary>
	internal static int Have(int player, int res)
	{
		object state = Resolve() ? Colonies.StateOf(player) : null;
		return (state == null) ? 0 : Math.Max(0, Get(state, res));
	}

	/// <summary>How much of a resource a colony can still take (0 if unknown).</summary>
	internal static int RoomOf(int player, int res)
	{
		object state = Resolve() ? Colonies.StateOf(player) : null;
		return (state == null) ? 0 : Room(state, res);
	}

	/// <summary>What would arrive now (after the tax); <paramref name="capped"/>: the slider is beyond what their storage takes, so only enough to fill it goes.</summary>
	internal static int Arriving(Session s, out bool capped)
	{
		int chosen = Chosen(s);
		int cap = Cap(s);
		capped = chosen > cap;
		return AfterTax(Math.Min(chosen, cap));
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
			if (DXVision.GUI.DXModalScreen.IsInModal)
			{
				// Keys used to confirm or dismiss a dialog must not send a shipment afterwards.
				if (CoopHud.Current == CoopHud.Page.Trade) Prime();
				return;
			}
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
				StepBy(s, 1);
			}
			if (Pressed(DXKeys.OemMinus, DXKeys.Subtract))
			{
				StepBy(s, -1);
			}
			if (Pressed(DXKeys.Tab))
			{
				_to = NextRecipient(s.MyColony, Recipient(s));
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
		int have = Have(s.MyColony, _res);
		int sent = ToSend(s);
		if (AfterTax(sent) <= 0)
		{
			string name = Names[_res];
			s.ShowNotice((have <= 0) ? ("You have no " + name + " to send") : ((RoomOf(to, _res) <= 0) ? (ColonyMap.Label(to) + "'s " + name + " storage is full") : ("Too little " + name + $" to send (nothing would arrive after the {TaxPercent}% tax)")), 4000);
			return;
		}
		byte[] data = new byte[7];
		data[0] = Version;
		data[1] = (byte)to;
		data[2] = (byte)_res;
		BitConverter.GetBytes(sent).CopyTo(data, 3);
		s.QueueCommand(CmdKind.SendSupplies, data);
		Log.Info($"Supplies: queued {sent} {Names[_res]} to player {to} (slider {Chosen(s)}, their storage takes {Cap(s)} before the tax)");
	}

	/// <summary>The session ended (game over, player left, resync): the keys go back to the game.</summary>
	public static void Reset()
	{
		_toggleDown = false;
		_to = -1;
	}
}
