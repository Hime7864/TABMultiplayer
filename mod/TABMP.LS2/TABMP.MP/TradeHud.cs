using System;
using System.Drawing;
using DXVision;

namespace TABMP.MP;

/// <summary>
/// The Trade page of the co-op panel (<see cref="CoopHud"/>): sending supplies to a teammate with the mouse. A row of
/// teammates (names in their colour; click one), the five resources with the game's own icons and what this colony
/// has (click one), a slider for the amount - from nothing to all this colony has, the part beyond what the
/// teammate's storage can take (after the tax) in red - with a Send button, what is sent and what arrives after the
/// tax. A slider in the red sends only what fills their storage exactly. The choices and the transfer itself are
/// <see cref="Supplies"/>' (a lockstep command, the same on every PC). Main thread only.
/// </summary>
internal static class TradeHud
{
	/// <summary>Sizes in art pixels of the bottom bar (times the HUD's scale on screen).</summary>
	private const float RowH = 56f;
	private const float LabelW = 86f;
	private const float TileH = 110f;
	private const float Gap = 8f;
	private const float TileIcon = 46f;
	private const float CtrlH = 76f;
	private const float TrackH = 14f;
	private const float ThumbW = 18f;
	private const float ThumbH = 44f;
	private const float PageW = 768f;
	private const float SendW = 162f;
	private const float SendH = 60f;
	private const float NoteH = 46f;
	private const int MaxTeam = 8;
	private const int PerLine = 4;

	private static readonly string[] Icons = { "IconFGold", "IconFWood", "IconFStone", "IconFIron", "IconFOil" };
	private static readonly string Tax = Supplies.TaxPercent + "% tax";
	private static readonly Color Face = Color.FromArgb(53, 36, 24);
	private static readonly Color Selected = Color.FromArgb(50, 72, 45);

	private static bool _made;
	private static int _namesGen = -1;
	private static int _namesTime;
	private static int _namesColony;
	private static int _sent;
	private static int _arrive;
	private static int _chosen;
	private static int _cap;
	private static readonly int[] _stock = new int[Supplies.ResourceCount];
	private static readonly HudKit.Cell[] _labels = new HudKit.Cell[Supplies.ResourceCount];
	private static HudKit.Cell _status;
	private static HudKit.Cell _tax;
	private static DXObject _rule;
	private static DXObject _sendEdge;
	private static DXObject[] _parts;

	private static HudKit.Cell _toLabel;

	/// <summary>"sent → arrives".</summary>
	private static HudKit.Cell _amount;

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

	// the slider: its groove, the chosen part, the part beyond the teammate's storage (red), the chosen part of that,
	// the mark where their storage is full, the thumb (with its dark edge), and the area that takes the mouse
	private static DXObject _track;

	private static DXObject _fill;

	private static DXObject _over;

	private static DXObject _overFill;

	private static DXObject _capMark;

	private static DXObject _thumbEdge;

	private static DXObject _thumb;

	private static DXObject _trackHit;

	private static DXObject _send;

	private static int _teamCount;

	/// <summary>The slider is being dragged (the left button went down on it and is still held).</summary>
	private static bool _drag;

	/// <summary>The slider's groove on screen (pixels), for the mouse.</summary>
	private static float _trackX;

	private static float _trackW;

	private static void Make()
	{
		if (_made)
		{
			return;
		}
		for (int i = 0; i < Supplies.ResourceCount; i++)
		{
			int res = i;
			_icon[i] = HudKit.NewImage("_TABMPTradeRes" + i, HudKit.GameImage(0uL, Icons[i], null), additive: true);
			_tileHit[i] = CoopHud.Button("_TABMPTradeTile" + i, Face, "Choose " + Supplies.ResourceName(i) + " to send", delegate
			{
				Supplies.Resource = res;
			});
		}
		for (int j = 0; j < MaxTeam; j++)
		{
			int slot = j;
			_teamHit[j] = CoopHud.Button("_TABMPTradeTeam" + j, Face, "Choose this colony as the recipient", delegate
			{
				Session s = Session.Instance;
				if (s != null)
				{
					Supplies.SetRecipient(s, _teamPlayer[slot]);
				}
			});
		}
		_tileLight = CoopHud.Strip("_TABMPTradeTileLight", CoopHud.Lime);
		_teamLight = CoopHud.Strip("_TABMPTradeTeamLight", CoopHud.Gold);
		_rule = CoopHud.Strip("_TABMPTradeRule", CoopHud.Brass);
		_sendEdge = CoopHud.Strip("_TABMPTradeSendEdge", CoopHud.Gold);
		_track = CoopHud.Strip("_TABMPTradeTrack", Color.FromArgb(75, 71, 54));
		_fill = CoopHud.Strip("_TABMPTradeFill", CoopHud.Lime);
		_over = CoopHud.Strip("_TABMPTradeOver", CoopHud.Coral, 0.4f);
		_overFill = CoopHud.Strip("_TABMPTradeOverFill", CoopHud.Coral);
		_capMark = CoopHud.Strip("_TABMPTradeCap", CoopHud.Ivory);
		_thumbEdge = CoopHud.Strip("_TABMPTradeThumbEdge", Face);
		_thumb = CoopHud.Strip("_TABMPTradeThumb", CoopHud.Gold);
		_trackHit = CoopHud.Button("_TABMPTradeSlider", Color.Black, "Drag to set the amount. Red exceeds storage.", delegate
		{
			_drag = true;
			Drag();
		});
		_trackHit.Opacity = 1f / 255f;
		_send = CoopHud.Button("_TABMPTradeSend", Selected, "Send supplies after " + Tax, delegate
		{
			Session s = Session.Instance;
			if (s != null)
			{
				Supplies.Send(s);
			}
		});
		_parts = new[] { _track, _fill, _over, _overFill, _capMark, _thumbEdge, _thumb, _trackHit, _send, _sendEdge, _rule, _teamLight, _tileLight };
		_made = true;
	}

	/// <summary>While the slider is dragged: the amount follows the mouse along the groove; letting go ends it.</summary>
	private static void Drag()
	{
		DXMouseState mouse = DXMouseState.Current;
		Session s = Session.Instance;
		if (!_drag || mouse == null || s == null || _trackW <= 0f)
		{
			return;
		}
		Supplies.SetFraction(s, (mouse.Position.X - _trackX) / _trackW);
		if (!mouse.LeftButtonPressed)
		{
			_drag = false;
		}
	}

	/// <summary>The page's size in pixels at the HUD's scale (its texts are set here, re-rendered only when they change).</summary>
	internal static SizeF Measure(Session s)
	{
		Make();
		Drag();
		float k = HudKit.K;
		string why = Supplies.Unavailable(s);
		if (why != null)
		{
			_drag = false;
			HudKit.Put(ref _reason, HudKit.KText, why, CoopHud.Coral);
			return new SizeF(PageW * k, RowH * k);
		}
		HudKit.Off(_reason);
		// NamesOf builds a list. Refresh roster labels at the ledger cadence, not on each drag frame.
		int now = Environment.TickCount;
		int count = Math.Min(MaxTeam, Colonies.Players - 1);
		if (_namesGen != HudKit.Gen || _teamCount != count || _namesColony != s.MyColony || unchecked((uint)(now - _namesTime)) >= 500u)
		{
			_teamCount = count;
			int slot = 0;
			for (int p = 0; p < Colonies.Players && slot < count; p++)
			{
				if (p == s.MyColony)
				{
					continue;
				}
				_teamPlayer[slot] = p;
				string name = ColonyMap.NamesOf(p) ?? ("Colony " + (p + 1));
				HudKit.Put(ref _teamNames[slot], HudKit.KName, CoopHud.Name(name, RecipientWidth() - 20f * k), Pings.Colors[ColonyMap.ColonyColor(p)]);
				slot++;
			}
			_namesTime = now;
			_namesGen = HudKit.Gen;
			_namesColony = s.MyColony;
		}
		HudKit.Put(ref _toLabel, HudKit.KName, CoopHud.TradeKeys ? "TAB" : "TO", CoopHud.Gold);
		for (int r = 0; r < Supplies.ResourceCount; r++)
		{
			int have = Supplies.Have(s.MyColony, r);
			bool selected = r == Supplies.Resource;
			string value = _have[r] != null && _stock[r] == have ? _have[r].Text : have.ToString();
			_stock[r] = have;
			HudKit.Put(ref _have[r], HudKit.KText, value, have == 0 ? CoopHud.Coral : selected ? CoopHud.Lime : CoopHud.Ivory);
			HudKit.Put(ref _labels[r], HudKit.KName, Supplies.ResourceName(r), selected ? CoopHud.Lime : CoopHud.Gold);
		}
		_chosen = Supplies.Chosen(s);
		_cap = Supplies.Cap(s);
		int sent = Math.Min(_chosen, _cap);
		int arrive = Supplies.Arriving(s, out bool capped);
		string amount = _amount != null && _sent == sent && _arrive == arrive ? _amount.Text : $"{sent} → {arrive}";
		_sent = sent;
		_arrive = arrive;
		string status = _cap == 0 ? "Storage full" : _stock[Supplies.Resource] == 0 ? "No stock"
			: _chosen == 0 ? (CoopHud.TradeKeys ? "+ / -  Amount" : "Set amount")
			: arrive == 0 ? "Below tax minimum" : capped ? "Storage limit" : "Ready";
		HudKit.Put(ref _amount, HudKit.KText, amount, arrive > 0 ? CoopHud.Lime : CoopHud.Ivory);
		HudKit.Put(ref _tax, HudKit.KName, Tax, CoopHud.Gold);
		HudKit.Put(ref _status, HudKit.KName, status, capped || _cap == 0 || _stock[Supplies.Resource] == 0 || (_chosen > 0 && arrive == 0) ? CoopHud.Coral : CoopHud.Ivory);
		HudKit.Put(ref _sendText, HudKit.KText, CoopHud.TradeKeys ? "SEND ↵" : "SEND", arrive > 0 ? CoopHud.Lime : CoopHud.Ivory);
		return new SizeF(PageW * k, RecipientHeight() + (TileH + CtrlH + NoteH) * k);
	}

	private static float RecipientWidth() => (PageW - LabelW + Gap) * HudKit.K / Math.Min(_teamCount, PerLine);

	private static float RecipientHeight() => ((_teamCount + PerLine - 1) / PerLine) * RowH * HudKit.K;

	internal static void Place(Session s, DXScene scene, float x, float y, float w, int z)
	{
		float k = HudKit.K;
		int button = z + 1;
		int text = z + 2;
		if (_reason != null && _reason.On)
		{
			HideControls();
			CoopHud.Cell(scene, _reason, x, y, w, RowH * k, text);
			return;
		}
		HudKit.Hide(_reason);
		float gap = Gap * k;
		float rowH = RowH * k;
		CoopHud.Cell(scene, _toLabel, x, y, (LabelW - Gap) * k, rowH - gap, text);
		int to = Supplies.Recipient(s);
		float step = RecipientWidth();
		for (int i = 0; i < MaxTeam; i++)
		{
			if (i >= _teamCount)
			{
				HudKit.Hide(_teamNames[i]);
				HudKit.Hide(_teamHit[i]);
				continue;
			}
			bool selected = _teamPlayer[i] == to;
			float nx = x + LabelW * k + (i % PerLine) * step;
			float ny = y + (i / PerLine) * rowH;
			_teamHit[i].ColorHue = selected ? Selected : Face;
			HudKit.Place(scene, _teamHit[i], nx, ny, step - gap, rowH - gap, button);
			CoopHud.Cell(scene, _teamNames[i], nx + 6f * k, ny, step - 20f * k, rowH - gap, text);
			if (selected)
			{
				HudKit.Place(scene, _teamLight, nx, ny + rowH - gap - 4f * k, step - gap, 4f * k, text);
			}
		}
		float ty = y + RecipientHeight();
		float tileW = (w + gap) / Supplies.ResourceCount - gap;
		float icon = TileIcon * k;
		for (int r = 0; r < Supplies.ResourceCount; r++)
		{
			float tx = x + r * (tileW + gap);
			bool selected = r == Supplies.Resource;
			_tileHit[r].ColorHue = selected ? Selected : Face;
			HudKit.Place(scene, _tileHit[r], tx, ty, tileW, TileH * k, button);
			float inset = _icon[r] == null ? 0f : icon;
			HudKit.Place(scene, _icon[r], tx + 4f * k, ty + 6f * k, icon, icon, text);
			CoopHud.Cell(scene, _labels[r], tx + inset + 4f * k, ty + 6f * k, tileW - inset - 8f * k, icon, text);
			CoopHud.Cell(scene, _have[r], tx + 5f * k, ty + 52f * k, tileW - 10f * k, 46f * k, text);
			if (selected)
			{
				HudKit.Place(scene, _tileLight, tx, ty + (TileH - 5f) * k, tileW, 5f * k, text);
			}
		}
		float cy = ty + TileH * k;
		float ctrlH = CtrlH * k;
		float sw = SendW * k;
		float sh = SendH * k;
		float sx = x + w - sw;
		float sy = cy + (ctrlH - sh) / 2f;
		_trackX = x + ThumbW * k / 2f;
		_trackW = sx - (30f + ThumbW) * k - x;
		PlaceSlider(scene, cy, ctrlH, z);
		float edge = Math.Max(1f, 3f * k);
		_sendEdge.ColorHue = _arrive > 0 ? CoopHud.Gold : CoopHud.Brass;
		HudKit.Place(scene, _sendEdge, sx - edge, sy - edge, sw + 2f * edge, sh + 2f * edge, z);
		_send.ColorHue = _arrive > 0 ? Selected : Face;
		HudKit.Place(scene, _send, sx, sy, sw, sh, button);
		CoopHud.Cell(scene, _sendText, sx + gap, sy, sw - 2f * gap, sh, text);
		_sendText.T.Opacity = _arrive > 0 ? 1f : 0.65f;
		float noteY = cy + ctrlH;
		HudKit.Place(scene, _rule, x, noteY, w, 2f * k, z);
		CoopHud.Cell(scene, _amount, x, noteY, 302f * k, NoteH * k, text, 0f);
		CoopHud.Cell(scene, _tax, x + 312f * k, noteY, 144f * k, NoteH * k, text);
		CoopHud.Cell(scene, _status, x + 466f * k, noteY, 302f * k, NoteH * k, text, 1f);
	}

	/// <summary>The red section exceeds the destination's storage. The thumb still tracks the full requested amount.</summary>
	private static void PlaceSlider(DXScene scene, float cy, float ctrlH, int z)
	{
		float k = HudKit.K;
		int have = _stock[Supplies.Resource];
		int chosen = _chosen;
		int cap = _cap;
		float trackH = TrackH * k;
		float ty = cy + (ctrlH - trackH) / 2f;
		float x0 = _trackX;
		float tw = _trackW;
		float Pos(int n) => x0 + ((have > 0) ? (tw * Math.Min(1f, (float)n / have)) : 0f);
		float thumb = Pos(chosen);
		bool over = have > 0 && cap < have;
		float capX = over ? Pos(cap) : (x0 + tw);
		HudKit.Place(scene, _track, x0, ty, tw, trackH, z + 1);
		float fillEnd = Math.Min(thumb, capX);
		if (fillEnd - x0 >= 1f)
		{
			HudKit.Place(scene, _fill, x0, ty, fillEnd - x0, trackH, z + 2);
		}
		else
		{
			HudKit.Hide(_fill);
		}
		if (over)
		{
			HudKit.Place(scene, _over, capX, ty, x0 + tw - capX, trackH, z + 2);
			if (thumb - capX >= 1f)
			{
				HudKit.Place(scene, _overFill, capX, ty, thumb - capX, trackH, z + 3);
			}
			else
			{
				HudKit.Hide(_overFill);
			}
			float markW = Math.Max(2f, 3f * k);
			HudKit.Place(scene, _capMark, capX - markW / 2f, ty - 6f * k, markW, trackH + 12f * k, z + 4);
		}
		else
		{
			HudKit.Hide(_over);
			HudKit.Hide(_overFill);
			HudKit.Hide(_capMark);
		}
		float thumbW = ThumbW * k;
		float thumbH = ThumbH * k;
		float edge = Math.Max(1f, 2f * k);
		float tyThumb = cy + (ctrlH - thumbH) / 2f;
		HudKit.Place(scene, _thumbEdge, thumb - thumbW / 2f - edge, tyThumb - edge, thumbW + 2f * edge, thumbH + 2f * edge, z + 5);
		HudKit.Place(scene, _thumb, thumb - thumbW / 2f, tyThumb, thumbW, thumbH, z + 6);
		_thumb.Opacity = (have > 0) ? 1f : 0.45f;
		// the whole slider takes the mouse: press anywhere on it and drag
		HudKit.Place(scene, _trackHit, x0 - thumbW / 2f, cy, tw + thumbW, ctrlH, z + 7);
	}

	private static void HideControls()
	{
		if (!_made)
		{
			return;
		}
		HudKit.Hide(_toLabel);
		HudKit.Hide(_amount);
		HudKit.Hide(_sendText);
		HudKit.Hide(_status);
		HudKit.Hide(_tax);
		foreach (DXObject o in _parts)
		{
			HudKit.Hide(o);
		}
		for (int i = 0; i < MaxTeam; i++)
		{
			HudKit.Hide(_teamNames[i]);
			HudKit.Hide(_teamHit[i]);
		}
		for (int r = 0; r < Supplies.ResourceCount; r++)
		{
			HudKit.Hide(_have[r]);
			HudKit.Hide(_labels[r]);
			HudKit.Hide(_icon[r]);
			HudKit.Hide(_tileHit[r]);
		}
	}

	/// <summary>Hides the page (another page is shown, the panel is folded, or the HUD is hidden).</summary>
	internal static void Hide()
	{
		HideControls();
		HudKit.Hide(_reason);
		_drag = false;
	}

	/// <summary>Removes the page's screen objects (session end or resync).</summary>
	internal static void Reset()
	{
		HudKit.Remove(ref _toLabel);
		HudKit.Remove(ref _status);
		HudKit.Remove(ref _tax);
		HudKit.Remove(ref _amount);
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
			HudKit.Remove(ref _labels[r]);
			HudKit.Remove(_icon[r]);
			HudKit.Remove(_tileHit[r]);
			_icon[r] = null;
			_tileHit[r] = null;
		}
		if (_parts != null)
		{
			foreach (DXObject o in _parts)
			{
				HudKit.Remove(o);
			}
		}
		_parts = null;
		_track = _fill = _over = _overFill = _capMark = _thumbEdge = _thumb = _trackHit = null;
		_tileLight = _teamLight = _send = _sendEdge = _rule = null;
		_namesGen = -1;
		_made = false;
		_drag = false;
		_teamCount = 0;
	}
}
