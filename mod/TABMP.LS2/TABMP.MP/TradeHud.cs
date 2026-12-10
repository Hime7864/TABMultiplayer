using System;
using System.Drawing;
using DXVision;

namespace TABMP.MP;

/// <summary>
/// The Trade page of the co-op panel (<see cref="CoopHud"/>): sending supplies to a teammate with the mouse. A row of
/// teammates (names in their colour; click one), the five resources with the game's own icons and what this colony
/// has (click one), the amount with − / + buttons, what arrives after the 10% tax, and a Send button. The choices and
/// the transfer itself are <see cref="Supplies"/>' (a lockstep command, the same on every PC). Main thread only.
/// </summary>
internal static class TradeHud
{
	/// <summary>Sizes in art pixels of the bottom bar (times the HUD's scale on screen).</summary>
	private const float RowH = 52f;

	private const float TileW = 96f;

	private const float TileH = 112f;

	private const float TileGap = 10f;

	private const float TileIcon = 52f;

	private const float CtrlH = 76f;

	private const float SmallBtn = 62f;

	private const float SendW = 160f;

	private const float SendH = 80f;

	private const float NoteH = 42f;

	private const int MaxTeam = 8;

	/// <summary>The game's resource icons (as the resource panel shows them), by resource number.</summary>
	private static readonly string[] Icons = new string[5] { "IconFGold", "IconFWood", "IconFStone", "IconFIron", "IconFOil" };

	private static readonly Color Light = Color.FromArgb(255, 170, 220, 110);

	private static readonly Color ArriveColor = Color.FromArgb(205, 230, 120);

	private static readonly Color WarnColor = Color.FromArgb(225, 140, 100);

	private static bool _made;

	private static HudKit.Cell _toLabel;

	private static HudKit.Cell _amount;

	private static HudKit.Cell _arrive;

	private static HudKit.Cell _note;

	private static HudKit.Cell _sendText;

	private static HudKit.Cell _reason;

	private static readonly HudKit.Cell[] _teamNames = new HudKit.Cell[MaxTeam];

	private static readonly int[] _teamPlayer = new int[MaxTeam];

	private static readonly DXObject[] _teamHit = new DXObject[MaxTeam];

	private static readonly HudKit.Cell[] _have = new HudKit.Cell[Supplies.ResourceCount];

	private static readonly DXObject[] _icon = new DXObject[Supplies.ResourceCount];

	private static readonly DXObject[] _tileHit = new DXObject[Supplies.ResourceCount];

	private static DXObject _tileLight;

	private static DXObject _teamLight;

	private static DXObject _minus;

	private static DXObject _plus;

	private static DXObject _minusIcon;

	private static DXObject _plusIcon;

	private static DXObject _send;

	private static int _teamCount;

	private static float _wTeam;

	private static int _iconGen = -1;

	private static void Make()
	{
		if (_made)
		{
			return;
		}
		_made = true;
		DXImage clear = DXImage.FromColor(Color.FromArgb(1, 0, 0, 0));
		DXImage light = DXImage.FromColor(Light);
		HudKit.Art button = HudKit.GameImage(0uL, "ButtonSquareSmall", "@ButtonOptions");
		DXImage fallback = DXImage.FromColor(Color.FromArgb(230, 120, 70, 35));
		for (int i = 0; i < Supplies.ResourceCount; i++)
		{
			int res = i;
			_icon[i] = HudKit.NewImage("_TABMPTradeRes" + i, HudKit.GameImage(0uL, Icons[i], null), additive: true);
			_tileHit[i] = HudKit.NewButton("_TABMPTradeTile" + i, null, clear, delegate
			{
				Supplies.Resource = res;
			});
		}
		for (int j = 0; j < MaxTeam; j++)
		{
			int slot = j;
			_teamHit[j] = HudKit.NewButton("_TABMPTradeTeam" + j, null, clear, delegate
			{
				Session s = Session.Instance;
				if (s != null)
				{
					Supplies.SetRecipient(s, _teamPlayer[slot]);
				}
			});
		}
		_tileLight = HudKit.NewImage("_TABMPTradeTileLight", light, additive: false);
		_tileLight.Opacity = 0.16f;
		_teamLight = HudKit.NewImage("_TABMPTradeTeamLight", light, additive: false);
		_teamLight.Opacity = 0.16f;
		_minus = HudKit.NewButton("_TABMPTradeMinus", button, fallback, delegate
		{
			Supplies.StepBy(-1);
		});
		_plus = HudKit.NewButton("_TABMPTradePlus", button, fallback, delegate
		{
			Supplies.StepBy(1);
		});
		_send = HudKit.NewButton("_TABMPTradeSend", HudKit.GameImage(0uL, "ButtonRectangularSmall", null) ?? button, fallback, delegate
		{
			Session s = Session.Instance;
			if (s != null)
			{
				Supplies.Send(s);
			}
		});
	}

	/// <summary>The − / + icons, made for the HUD's scale.</summary>
	private static void MakeIcons()
	{
		if (_iconGen == HudKit.Gen)
		{
			return;
		}
		_iconGen = HudKit.Gen;
		int size = Math.Max(8, (int)Math.Round(SmallBtn * HudKit.K * 0.78f));
		DXImage minus = HudKit.Image("glyph-minus-" + size, () => HudArt.Icon(HudArt.Glyph.Minus, size));
		DXImage plus = HudKit.Image("glyph-plus-" + size, () => HudArt.Icon(HudArt.Glyph.Plus, size));
		if (_minusIcon == null)
		{
			_minusIcon = HudKit.NewImage("_TABMPTradeMinusIcon", minus, additive: false);
			_plusIcon = HudKit.NewImage("_TABMPTradePlusIcon", plus, additive: false);
		}
		else
		{
			_minusIcon.Image = minus;
			_plusIcon.Image = plus;
		}
	}

	/// <summary>The page's size in pixels at the HUD's scale (its texts are set here, re-rendered only when they change).</summary>
	internal static SizeF Measure(Session s)
	{
		Make();
		MakeIcons();
		float k = HudKit.K;
		string why = Supplies.Unavailable(s);
		if (why != null)
		{
			AllOff();
			HudKit.Put(ref _reason, HudKit.KNote, why, WarnColor);
			return new SizeF(Math.Min(_reason.W, 900f * k), RowH * k);
		}
		HudKit.Off(_reason);
		// the teammates whose colonies stand
		int to = Supplies.Recipient(s);
		HudKit.Put(ref _toLabel, HudKit.KLabel, "Send to", Color.Empty);
		_teamCount = 0;
		_wTeam = _toLabel.W;
		for (int p = 0; p < Colonies.Players && _teamCount < MaxTeam; p++)
		{
			if (p == s.Me || Colonies.IsOut(p))
			{
				continue;
			}
			_teamPlayer[_teamCount] = p;
			_wTeam += 18f * k + HudKit.Put(ref _teamNames[_teamCount], HudKit.KName, Name(p), Pings.ColorOf(p)).W;
			_teamCount++;
		}
		for (int i = _teamCount; i < MaxTeam; i++)
		{
			HudKit.Off(_teamNames[i]);
		}
		for (int r = 0; r < Supplies.ResourceCount; r++)
		{
			HudKit.Put(ref _have[r], HudKit.KNum, Supplies.Have(s.Me, r).ToString(), Color.Empty);
		}
		int have = Supplies.Have(s.Me, Supplies.Resource);
		HudKit.Put(ref _amount, HudKit.KNum, Supplies.AmountIsAll ? ("All " + have) : Supplies.Amount.ToString(), Color.Empty);
		bool full;
		int arrive = Supplies.Arriving(s, out full);
		HudKit.Put(ref _arrive, HudKit.KNote, (arrive > 0) ? ("arrives " + arrive) : "nothing arrives", (arrive > 0) ? ArriveColor : WarnColor);
		string note = CoopHud.TradeKeys
			? "1-5 resource   +/- amount   Tab teammate   Enter send   Esc close"
			: (full ? ((to >= 0) ? (Name(to) + "'s storage has room for " + Supplies.RoomOf(to, Supplies.Resource)) : "") : "10% is lost on the way");
		HudKit.Put(ref _note, HudKit.KLabel, note, Color.Empty);
		HudKit.Put(ref _sendText, HudKit.KName, "SEND", Color.FromArgb(245, 240, 220));
		float tiles = Supplies.ResourceCount * TileW * k + (Supplies.ResourceCount - 1) * TileGap * k;
		float ctrl = 2f * SmallBtn * k + Math.Max(_amount.W, 120f * k) + 30f * k + _arrive.W + 30f * k + SendW * k;
		float w = Math.Max(Math.Max(tiles, ctrl), Math.Max(_wTeam, _note.W));
		return new SizeF(w, (RowH + TileH + CtrlH + NoteH) * k);
	}

	private static string Name(int p)
	{
		string text = Session.Instance?.PlayerNameOf(p);
		if (string.IsNullOrEmpty(text))
		{
			text = "Player " + (p + 1);
		}
		text = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
		return (text.Length <= 14) ? text : (text.Substring(0, 13) + "..");
	}

	/// <summary>Places the page with its top left at (x, y), <paramref name="w"/> wide (after <see cref="Measure"/>).</summary>
	internal static void Place(Session s, DXScene scene, float x, float y, float w, int z)
	{
		float k = HudKit.K;
		int zLight = z + 1;
		int zButton = z + 2;
		int zText = z + 3;
		if (_reason != null && _reason.On)
		{
			HideControls();
			HudKit.PlaceText(scene, _reason, x, y, RowH * k, zText);
			return;
		}
		HudKit.Hide(_reason);
		// the teammates
		float rowH = RowH * k;
		HudKit.PlaceText(scene, _toLabel, x, y, rowH, zText);
		float nx = x + _toLabel.W + 18f * k;
		int to = Supplies.Recipient(s);
		bool lit = false;
		for (int i = 0; i < MaxTeam; i++)
		{
			HudKit.Cell c = _teamNames[i];
			if (i >= _teamCount || c == null || !c.On)
			{
				HudKit.Hide(c);
				HudKit.Hide(_teamHit[i]);
				continue;
			}
			HudKit.PlaceText(scene, c, nx, y, rowH, zText);
			HudKit.Place(scene, _teamHit[i], nx - 8f * k, y, c.W + 16f * k, rowH, zButton);
			if (_teamPlayer[i] == to)
			{
				HudKit.Place(scene, _teamLight, nx - 8f * k, y + 4f * k, c.W + 16f * k, rowH - 8f * k, zLight);
				lit = true;
			}
			nx += c.W + 18f * k;
		}
		if (!lit)
		{
			HudKit.Hide(_teamLight);
		}
		// the resources
		float ty = y + rowH;
		float tileW = TileW * k;
		float icon = TileIcon * k;
		for (int r = 0; r < Supplies.ResourceCount; r++)
		{
			float tx = x + r * (TileW + TileGap) * k;
			HudKit.Place(scene, _icon[r], tx + (tileW - icon) / 2f, ty + 10f * k, icon, icon, zText);
			HudKit.PlaceText(scene, _have[r], tx + (tileW - HudKit.W(_have[r])) / 2f, ty + 66f * k, 40f * k, zText);
			HudKit.Place(scene, _tileHit[r], tx, ty, tileW, TileH * k, zButton);
			if (r == Supplies.Resource)
			{
				HudKit.Place(scene, _tileLight, tx, ty + 4f * k, tileW, TileH * k - 8f * k, zLight);
			}
		}
		// − amount +, what arrives, Send
		float cy = ty + TileH * k;
		float ctrlH = CtrlH * k;
		float b = SmallBtn * k;
		float bx = x;
		PlaceButton(scene, _minus, _minusIcon, bx, cy + (ctrlH - b) / 2f, b, b, zButton, Supplies.CanStepDown);
		bx += b;
		float amountW = Math.Max(HudKit.W(_amount), 120f * k);
		HudKit.PlaceText(scene, _amount, bx + (amountW - HudKit.W(_amount)) / 2f, cy, ctrlH, zText);
		bx += amountW;
		PlaceButton(scene, _plus, _plusIcon, bx, cy + (ctrlH - b) / 2f, b, b, zButton, Supplies.CanStepUp);
		bx += b + 30f * k;
		HudKit.PlaceText(scene, _arrive, bx, cy, ctrlH, zText);
		float sw = SendW * k;
		float sh = SendH * k;
		float sx = x + w - sw;
		bool full;
		bool canSend = Supplies.Arriving(s, out full) > 0;
		HudKit.Place(scene, _send, sx, cy + (ctrlH - sh) / 2f, sw, sh, zButton);
		_send.Opacity = canSend ? 1f : 0.55f;
		HudKit.PlaceText(scene, _sendText, sx + (sw - HudKit.W(_sendText)) / 2f, cy + (ctrlH - sh) / 2f, sh, zText);
		_sendText.T.Opacity = canSend ? 1f : 0.6f;
		HudKit.PlaceText(scene, _note, x, cy + ctrlH, NoteH * k, zText);
	}

	private static void PlaceButton(DXScene scene, DXObject button, DXObject icon, float x, float y, float w, float h, int z, bool enabled)
	{
		HudKit.Place(scene, button, x, y, w, h, z);
		button.Opacity = enabled ? 1f : 0.5f;
		float i = w * 0.78f;
		HudKit.Place(scene, icon, x + (w - i) / 2f, y + (h - i) / 2f, i, i, z + 1);
		icon.Opacity = enabled ? 1f : 0.45f;
	}

	private static void AllOff()
	{
		HudKit.Off(_toLabel);
		HudKit.Off(_amount);
		HudKit.Off(_arrive);
		HudKit.Off(_note);
		HudKit.Off(_sendText);
		for (int i = 0; i < MaxTeam; i++)
		{
			HudKit.Off(_teamNames[i]);
		}
		for (int r = 0; r < Supplies.ResourceCount; r++)
		{
			HudKit.Off(_have[r]);
		}
	}

	private static void HideControls()
	{
		HudKit.Hide(_toLabel);
		HudKit.Hide(_amount);
		HudKit.Hide(_arrive);
		HudKit.Hide(_note);
		HudKit.Hide(_sendText);
		HudKit.Hide(_tileLight);
		HudKit.Hide(_teamLight);
		HudKit.Hide(_minus);
		HudKit.Hide(_plus);
		HudKit.Hide(_minusIcon);
		HudKit.Hide(_plusIcon);
		HudKit.Hide(_send);
		for (int i = 0; i < MaxTeam; i++)
		{
			HudKit.Hide(_teamNames[i]);
			HudKit.Hide(_teamHit[i]);
		}
		for (int r = 0; r < Supplies.ResourceCount; r++)
		{
			HudKit.Hide(_have[r]);
			HudKit.Hide(_icon[r]);
			HudKit.Hide(_tileHit[r]);
		}
	}

	/// <summary>Hides the page (another page is shown, the panel is folded, or the HUD is hidden).</summary>
	internal static void Hide()
	{
		HideControls();
		HudKit.Hide(_reason);
	}

	/// <summary>Removes the page's screen objects (session end or resync).</summary>
	internal static void Reset()
	{
		HudKit.Remove(ref _toLabel);
		HudKit.Remove(ref _amount);
		HudKit.Remove(ref _arrive);
		HudKit.Remove(ref _note);
		HudKit.Remove(ref _sendText);
		HudKit.Remove(ref _reason);
		for (int i = 0; i < MaxTeam; i++)
		{
			HudKit.Remove(ref _teamNames[i]);
			HudKit.Remove(_teamHit[i]);
			_teamHit[i] = null;
		}
		for (int r = 0; r < Supplies.ResourceCount; r++)
		{
			HudKit.Remove(ref _have[r]);
			HudKit.Remove(_icon[r]);
			HudKit.Remove(_tileHit[r]);
			_icon[r] = null;
			_tileHit[r] = null;
		}
		foreach (DXObject o in new DXObject[7] { _tileLight, _teamLight, _minus, _plus, _minusIcon, _plusIcon, _send })
		{
			HudKit.Remove(o);
		}
		_tileLight = (_teamLight = (_minus = (_plus = (_minusIcon = (_plusIcon = (_send = null))))));
		_made = false;
		_iconGen = -1;
		_teamCount = 0;
	}
}
