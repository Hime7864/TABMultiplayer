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
	private const float RowH = 52f;

	private const float TileW = 96f;

	private const float TileH = 112f;

	private const float TileGap = 10f;

	private const float TileIcon = 52f;

	private const float CtrlH = 76f;

	private const float TrackH = 14f;

	private const float ThumbW = 18f;

	private const float ThumbH = 44f;

	/// <summary>The page's width: the same whatever it shows, so the panel never changes size.</summary>
	private const float PageW = 600f;

	private const float SendW = 160f;

	private const float SendH = 80f;

	private const float NoteH = 42f;

	private const int MaxTeam = 8;

	/// <summary>The game's resource icons (as the resource panel shows them), by resource number.</summary>
	private static readonly string[] Icons = new string[5] { "IconFGold", "IconFWood", "IconFStone", "IconFIron", "IconFOil" };

	private static readonly Color Light = Color.FromArgb(255, 170, 220, 110);

	private static readonly Color ArriveColor = Color.FromArgb(205, 230, 120);

	private static readonly Color WarnColor = Color.FromArgb(225, 140, 100);

	private static readonly Color OverColor = Color.FromArgb(255, 220, 62, 40);

	private static bool _made;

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
		_track = HudKit.NewImage("_TABMPTradeTrack", DXImage.FromColor(Color.FromArgb(225, 18, 20, 12)), additive: false);
		_fill = HudKit.NewImage("_TABMPTradeFill", DXImage.FromColor(Color.FromArgb(255, 150, 200, 92)), additive: false);
		_over = HudKit.NewImage("_TABMPTradeOver", DXImage.FromColor(OverColor), additive: false);
		_over.Opacity = 0.4f;
		_overFill = HudKit.NewImage("_TABMPTradeOverFill", DXImage.FromColor(OverColor), additive: false);
		_capMark = HudKit.NewImage("_TABMPTradeCap", DXImage.FromColor(Color.FromArgb(255, 250, 236, 200)), additive: false);
		_thumbEdge = HudKit.NewImage("_TABMPTradeThumbEdge", DXImage.FromColor(Color.FromArgb(255, 52, 38, 18)), additive: false);
		_thumb = HudKit.NewImage("_TABMPTradeThumb", DXImage.FromColor(Color.FromArgb(255, 232, 200, 118)), additive: false);
		_trackHit = HudKit.NewButton("_TABMPTradeSlider", null, clear, delegate
		{
			_drag = true;
			Drag();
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
		SizeF size = new SizeF(PageW * k, (RowH + TileH + CtrlH + NoteH) * k);
		if (why != null)
		{
			AllOff();
			_drag = false;
			HudKit.Put(ref _reason, HudKit.KNote, why, WarnColor);
			return size;
		}
		HudKit.Off(_reason);
		// the other colonies that stand (teams: named by their players, in the team's colour)
		HudKit.Put(ref _toLabel, HudKit.KLabel, "Send to", Color.Empty);
		_teamCount = 0;
		for (int p = 0; p < Colonies.Players && _teamCount < MaxTeam; p++)
		{
			if (p == s.MyColony || Colonies.IsOut(p))
			{
				continue;
			}
			_teamPlayer[_teamCount] = p;
			HudKit.Put(ref _teamNames[_teamCount], HudKit.KName, Name(p), Pings.Colors[ColonyMap.ColonyColor(p)]);
			_teamCount++;
		}
		for (int i = _teamCount; i < MaxTeam; i++)
		{
			HudKit.Off(_teamNames[i]);
		}
		for (int r = 0; r < Supplies.ResourceCount; r++)
		{
			HudKit.Put(ref _have[r], HudKit.KNum, Supplies.Have(s.MyColony, r).ToString(), Color.Empty);
		}
		bool capped;
		int arrive = Supplies.Arriving(s, out capped);
		HudKit.Put(ref _amount, HudKit.KNum, $"{Supplies.ToSend(s)} \u2192 {arrive}", (arrive > 0) ? ArriveColor : WarnColor);
		HudKit.Put(ref _sendText, HudKit.KName, "SEND", Color.FromArgb(245, 240, 220));
		return size;
	}

	/// <summary>A colony's name on the page: its team's names, or "Colony n" when nobody plays it (at most 24 characters).</summary>
	private static string Name(int colony)
	{
		string text = ColonyMap.NamesOf(colony);
		if (string.IsNullOrEmpty(text))
		{
			text = "Colony " + (colony + 1);
		}
		text = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
		return (text.Length <= 24) ? text : (text.Substring(0, 23) + "..");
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
		// the slider and Send
		float cy = ty + TileH * k;
		float ctrlH = CtrlH * k;
		float sw = SendW * k;
		float sh = SendH * k;
		float sx = x + w - sw;
		float thumbW = ThumbW * k;
		_trackX = x + thumbW / 2f;
		_trackW = Math.Max(1f, sx - 30f * k - thumbW - x);
		PlaceSlider(s, scene, cy, ctrlH, z);
		bool capped;
		bool canSend = Supplies.Arriving(s, out capped) > 0;
		HudKit.Place(scene, _send, sx, cy + (ctrlH - sh) / 2f, sw, sh, zButton);
		_send.Opacity = canSend ? 1f : 0.55f;
		HudKit.PlaceText(scene, _sendText, sx + (sw - HudKit.W(_sendText)) / 2f, cy + (ctrlH - sh) / 2f, sh, zText);
		_sendText.T.Opacity = canSend ? 1f : 0.6f;
		// sent → arrives
		HudKit.PlaceText(scene, _amount, x, cy + ctrlH, NoteH * k, zText);
	}

	/// <summary>The slider: 0 at the left, all this colony has at the right; red beyond what the teammate's storage takes.</summary>
	private static void PlaceSlider(Session s, DXScene scene, float cy, float ctrlH, int z)
	{
		float k = HudKit.K;
		int have = Supplies.Have(s.MyColony, Supplies.Resource);
		int chosen = Supplies.Chosen(s);
		int cap = Supplies.Cap(s);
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

	private static void AllOff()
	{
		HudKit.Off(_toLabel);
		HudKit.Off(_amount);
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
		HudKit.Hide(_sendText);
		HudKit.Hide(_tileLight);
		HudKit.Hide(_teamLight);
		foreach (DXObject o in SliderParts())
		{
			HudKit.Hide(o);
		}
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

	private static DXObject[] SliderParts()
	{
		return new DXObject[8] { _track, _fill, _over, _overFill, _capMark, _thumbEdge, _thumb, _trackHit };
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
			HudKit.Remove(_icon[r]);
			HudKit.Remove(_tileHit[r]);
			_icon[r] = null;
			_tileHit[r] = null;
		}
		foreach (DXObject o in SliderParts())
		{
			HudKit.Remove(o);
		}
		foreach (DXObject o in new DXObject[3] { _tileLight, _teamLight, _send })
		{
			HudKit.Remove(o);
		}
		_track = (_fill = (_over = (_overFill = (_capMark = (_thumbEdge = (_thumb = (_trackHit = null)))))));
		_tileLight = (_teamLight = (_send = null));
		_made = false;
		_drag = false;
		_teamCount = 0;
	}
}
