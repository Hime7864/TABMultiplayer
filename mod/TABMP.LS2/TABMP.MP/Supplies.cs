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
/// Keys (the real keyboard, never part of the game state): Ctrl+Shift+T opens/closes the panel; while it is open,
/// 1-5 pick the resource, + / - the amount (50, 100, 250, 500, 1000, all), Tab the teammate (3+ players), Enter sends,
/// Esc closes. While it is open the game's own hotkeys (control groups, pause...) don't get the keys.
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

	// ---- the panel (local only) ----

	private static bool _open;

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

	private static DXTextObject _text;

	private static string _lastText;

	private static float _scale = 1f;

	private static float _width;

	private static int _frame;

	/// <summary>The panel is open (the HUD's key handler leaves the keys to it). False once the frames stop coming (the game ended).</summary>
	public static bool Open => _open && unchecked(Environment.TickCount - _lastFrame) < 1000;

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

	private static string Amount(int n)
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
				Log.Info($"Supplies: player {sender} -> {to}: nothing to send ({name}: has {have}, asked {Amount(requested)}, room {room}) at tick {SimContext.Tick}");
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
			Log.Info($"Supplies: player {sender} -> {to}: {sent} {name} sent, {arrive} arrived (asked {Amount(requested)}{(full ? ", receiver's storage full" : "")}) at tick {SimContext.Tick}");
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

	// ---- the panel ----

	/// <summary>Why this player can't send supplies now (null: they can).</summary>
	private static string Unavailable(Session s)
	{
		if (!Colonies.On || Colonies.Players < 2)
		{
			return "Sending supplies (Ctrl+Shift+T) needs a multi-colony game - each player with their own colony";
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

	/// <summary>The next teammate after <paramref name="after"/> whose colony stands (-1: none).</summary>
	private static int NextRecipient(int me, int after)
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

	private static void Prime()
	{
		foreach (DXKeys k in Tracked)
		{
			_prev[(int)k & 0xFF] = Replay.IsRealKeyDown(k);
		}
	}

	/// <summary>Every frame while a game runs (from the session's pump): the keys and the panel.</summary>
	public static void Frame()
	{
		_lastFrame = Environment.TickCount;
		Session s = Session.Instance;
		try
		{
			if (s == null || !Session.LockstepRunning || s.Replaying)
			{
				Close();
				_toggleDown = false;
				return;
			}
			bool toggle = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.T);
			bool toggled = toggle && !_toggleDown;
			_toggleDown = toggle;
			if (toggled)
			{
				if (_open)
				{
					Close();
					return;
				}
				string why = Unavailable(s);
				if (why != null)
				{
					s.ShowNotice(why, 5000);
					return;
				}
				_open = true;
				_to = NextRecipient(s.Me, -1);
				Prime();
				_frame = 9;
				Log.Info("Supplies: panel opened (Ctrl+Shift+T)");
			}
			if (!_open)
			{
				return;
			}
			string reason = Unavailable(s);
			if (reason != null)
			{
				s.ShowNotice(reason, 5000);
				Close();
				return;
			}
			if (_to < 0 || _to == s.Me || _to >= Colonies.Players || Colonies.IsOut(_to))
			{
				_to = NextRecipient(s.Me, -1);
			}
			bool changed = false;
			for (int i = 0; i < Names.Length; i++)
			{
				if (Pressed(DXKeys.D1 + i, DXKeys.NumPad1 + i))
				{
					_res = i;
					changed = true;
				}
			}
			if (Pressed(DXKeys.Oemplus, DXKeys.Add))
			{
				_step = Math.Min(Steps.Length - 1, _step + 1);
				changed = true;
			}
			if (Pressed(DXKeys.OemMinus, DXKeys.Subtract))
			{
				_step = Math.Max(0, _step - 1);
				changed = true;
			}
			if (Pressed(DXKeys.Tab))
			{
				_to = NextRecipient(s.Me, _to);
				changed = true;
			}
			bool send = Pressed(DXKeys.Enter);
			bool close = Pressed(DXKeys.Escape);
			if (close)
			{
				Close();
				return;
			}
			if (send)
			{
				Send(s);
				changed = true;
			}
			if (changed || ++_frame % 10 == 0)
			{
				Draw(PanelText(s));
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Supplies panel: " + ex.Message);
			Close();
		}
	}

	/// <summary>Enter: queues the transfer (checked again, and cut to what's there, when it runs).</summary>
	private static void Send(Session s)
	{
		object mine = Colonies.StateOf(s.Me);
		int have = Math.Max(0, Get(mine, _res));
		int amount = Steps[_step];
		int sent = Math.Min(amount, have);
		if (AfterTax(sent) <= 0)
		{
			s.ShowNotice((have <= 0) ? ("You have no " + Names[_res] + " to send") : ("Too little " + Names[_res] + " to send (nothing would arrive after the 10% tax)"), 4000);
			return;
		}
		byte[] data = new byte[7];
		data[0] = Version;
		data[1] = (byte)_to;
		data[2] = (byte)_res;
		BitConverter.GetBytes(amount).CopyTo(data, 3);
		s.QueueCommand(CmdKind.SendSupplies, data);
		Log.Info($"Supplies: queued {Amount(amount)} {Names[_res]} to player {_to}");
	}

	private static string PanelText(Session s)
	{
		object mine = Colonies.StateOf(s.Me);
		object theirs = Colonies.StateOf(_to);
		StringBuilder sb = new StringBuilder();
		sb.Append("SEND SUPPLIES to ").Append(Pings.NameOf(_to));
		if (NextRecipient(s.Me, _to) != _to)
		{
			sb.Append("   [Tab] next teammate");
		}
		sb.Append('\n');
		for (int i = 0; i < Names.Length; i++)
		{
			string item = $"[{i + 1}] {Names[i]} {Get(mine, i)}";
			sb.Append(i == _res ? ("> " + item + " <") : item).Append("   ");
		}
		sb.Append('\n');
		int have = Math.Max(0, Get(mine, _res));
		int amount = Steps[_step];
		int sent = Math.Min(amount, have);
		int arrive = AfterTax(sent);
		int room = Room(theirs, _res);
		sb.Append("[+/-] amount: ").Append(amount == All ? $"all ({have})" : amount.ToString());
		sb.Append("   they get ").Append(Math.Min(arrive, room)).Append(" (10% tax, rounded down)");
		if (arrive > room)
		{
			sb.Append(" - their storage has room for ").Append(room);
		}
		sb.Append('\n');
		sb.Append("[Enter] send   [Esc] or Ctrl+Shift+T close");
		return sb.ToString();
	}

	/// <summary>The session ended (game over, player left, resync): the panel closes and stops blocking the game's keys.</summary>
	public static void Reset()
	{
		Close();
	}

	private static void Close()
	{
		if (_open)
		{
			Log.Info("Supplies: panel closed");
		}
		_open = false;
		if (_text != null && _lastText != null)
		{
			try
			{
				_text.RemoveFromParent();
			}
			catch
			{
			}
			_lastText = null;
		}
	}

	private static void Draw(string text)
	{
		DXGame g = DXGame.Current;
		if (g?.Scene == null)
		{
			return;
		}
		if (_text == null)
		{
			_scale = Math.Max(1f, (float)DXScene.ScreenArea.Height / 1080f);
			_width = 760f * _scale;
			_text = new DXTextObject();
			try
			{
				_text.TextRenderer.Font = new Font("Arial", 14f * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
			}
			catch
			{
				_text.TextRenderer.Font = DXTextRenderer.DefaultFont;
			}
			_text.TextRenderer.BorderWidth = 2f * _scale;
			_text.TextRenderer.ColorBorder = Color.Black;
			_text.TextRenderer.ColorText = Color.FromArgb(255, 226, 140);
			_text.TextRenderer.TextAlign = ContentAlignment.TopCenter;
			_text.TextRenderer.Renderer = TextRenderingHint.AntiAliasGridFit;
			_text.ImageFilter = DXObject.TImageFilter.Point;
			_text.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
			_text.PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible;
			_text.Width = _width;
			_text.Opacity = 1f;
			_text.Z = int.MaxValue;
		}
		if (text != _lastText)
		{
			_lastText = text;
			_text.Text = text;
			_text.Image = null;
			_text.Create(_width);
		}
		_text.X = ((float)DXScene.ScreenArea.Width - _width) / 2f;
		_text.Y = (float)DXScene.ScreenArea.Height * 0.2f;
		if (_text.Scene != g.Scene)
		{
			_text.RemoveFromParent();
			g.Scene.AddObjectSafe(_text);
		}
	}
}
