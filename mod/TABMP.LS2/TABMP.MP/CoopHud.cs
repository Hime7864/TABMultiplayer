using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// The co-op console hangs from the top right, opposite the network panel. The tabs toggle the team
/// ledger (Ctrl+Shift+S) and supply dispatch (Ctrl+Shift+T, separate colonies only). Presentation only.
/// </summary>
public static class CoopHud
{
	public enum Page
	{
		None,
		Team,
		Trade
	}

	/// <summary>The frame's insets and the button column, in art pixels of the bottom bar.</summary>
	private const float Pad = 24f;

	private const float Btn = 76f;

	private const float BtnGap = 8f;

	private const float ColGap = 30f;

	internal static readonly Color Ivory = Color.FromArgb(239, 230, 201);
	internal static readonly Color Gold = Color.FromArgb(218, 186, 115);
	internal static readonly Color Brass = Color.FromArgb(151, 112, 64);
	internal static readonly Color Lime = Color.FromArgb(201, 239, 138);
	internal static readonly Color Coral = Color.FromArgb(250, 147, 109);

	private static DXImage _white;
	private static DXObject _divider;
	private static DXObject _indicator;
	private static DXObject _tipBack;

	/// <summary>The bottom bar art's width: the HUD's scale is the bar's width on screen over it.</summary>
	private const float ArtW = 3840f;

	private static Page? _page;

	private static bool _tradeKeys;

	private static bool _key;

	/// <summary>Class54.dxobject_ProjectClip_0: the HUD's clip.</summary>
	private static System.Reflection.FieldInfo _fRoot;

	private static DXObject_ProjectClip _root;

	private static DXObject _hudBar;

	private static DXObject _frame;

	private static DXImage _frameImg;

	private static Size _frameSize;

	private static DXObject _teamBtn;

	private static DXObject _tradeBtn;

	private static DXObject _teamIcon;

	private static DXObject _tradeIcon;

	private static int _iconGen = -1;

	private static HudKit.Cell _tip;

	private sealed class Hint
	{
		internal readonly string Text;
		internal Hint(string text) => Text = text;
	}

	private static int _errors;

	/// <summary>The page shown (the Team page at first, unless the launcher's "Show the team panel" is off).</summary>
	public static Page Current => _page ?? ((Session.Instance?.Cfg?.ShowTeamHud ?? true) ? Page.Team : Page.None);

	/// <summary>The Trade page was opened with Ctrl+Shift+T: its keys work (<see cref="Supplies.Frame"/>).</summary>
	public static bool TradeKeys => Current == Page.Trade && _tradeKeys && !DXVision.GUI.DXModalScreen.IsInModal;

	/// <summary>Trading makes sense: each player has a colony.</summary>
	private static bool CanTrade => Colonies.On && Colonies.Players >= 2;

	/// <summary>Shows a page (None folds the panel); <paramref name="keys"/>: opened with the keys, which then work it.</summary>
	public static void Show(Page page, bool keys = false)
	{
		_page = page;
		_tradeKeys = page == Page.Trade && keys;
		if (_tradeKeys)
		{
			Supplies.Prime();
		}
	}

	/// <summary>A page's button: opens the page, or folds the panel if it is already open.</summary>
	private static void Toggle(Page page)
	{
		Show((Current == page) ? Page.None : page);
		Log.Info("Co-op panel: " + ((Current == Page.None) ? "folded" : (Current + " page")));
	}

	/// <summary>Every frame of a running co-op game (not in replays): the Team key and the panel.</summary>
	public static void Frame(Session s)
	{
		DXScene scene = DXGame.Current?.Scene;
		if (scene == null || DXVision.GUI.DXModalScreen.IsInModal || !FindHud(scene))
		{
			HideAll();
			return;
		}
		try
		{
			KeyFrame(s);
			Draw(s, scene);
		}
		catch (Exception e)
		{
			if (++_errors <= 3)
			{
				Log.Warn("Co-op panel: drawing failed: " + (e.InnerException ?? e).Message);
			}
			HideAll();
		}
	}

	/// <summary>Ctrl+Shift+S: the Team page, or folds the panel (the real keyboard: local, never part of the game).</summary>
	private static void KeyFrame(Session s)
	{
		bool down = false;
		try
		{
			down = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.S);
		}
		catch
		{
		}
		if (down && !_key)
		{
			Toggle(Page.Team);
			s.ShowNotice("Team panel " + ((Current == Page.Team) ? "shown" : "hidden") + " (Ctrl+Shift+S)", 2500);
		}
		_key = down;
	}

	/// <summary>The HUD's clip (Class54.dxobject_ProjectClip_0) in this scene and shown; false without a HUD or while the
	/// game hides it (its own hide key, the screens that take the whole window), so the panel goes with it.</summary>
	private static bool FindHud(DXScene scene)
	{
		object hud = Hud.Current();
		if (hud == null)
		{
			return false;
		}
		_fRoot = _fRoot ?? G.F("Class54::dxobject_ProjectClip_0");
		DXObject_ProjectClip clip = _fRoot?.GetValue(hud) as DXObject_ProjectClip;
		if (clip == null || clip.Scene != scene || !clip.Visible)
		{
			return false;
		}
		if (clip != _root)
		{
			_root = clip;
			HudKit.Root = clip;
			_hudBar = clip.GetObjectFromID("@GUIBackgroundControls", throwException: false);
		}
		return true;
	}

	// A single owned mask for rules, annunciators and button faces, independent of scale.
	internal static DXObject Strip(string id, Color color, float opacity = 1f)
	{
		DXObject o = HudKit.NewImage(id, _white, additive: false);
		o.ColorHue = color;
		o.Opacity = opacity;
		return o;
	}

	private static readonly AccessTools.FieldRef<DXObject, List<DXObject>> DrawnChildren =
		AccessTools.FieldRefAccess<DXObject, List<DXObject>>("_VisibleChildren");
	private static readonly AccessTools.FieldRef<DXObject, int> DrawOrder =
		AccessTools.FieldRefAccess<DXObject, int>("_DrawPosition");
	private static readonly Comparison<DXObject> FrontFirst = (a, b) => DrawOrder(b).CompareTo(DrawOrder(a));

	internal static void Patch(Harmony harmony)
	{
		harmony.Patch(AccessTools.Method(typeof(DXGame), "ProcessMouseDown"),
			prefix: new HarmonyMethod(typeof(CoopHud), nameof(RefreshPress)));
	}

	// DXVision dispatches presses using the previous draw's hit list. Only refresh it when a
	// moving press enters, leaves or changes targets in the co-op drawer. Leave MapGUI alone.
	private static void RefreshPress(DXGame __instance, Point __1)
	{
		DXScene scene = __instance.Scene;
		if (_frame == null || !_frame.Visible || scene == null || _frame.Scene != scene ||
			DXVision.GUI.DXModalScreen.IsInModal || LoadScreen.Active) return;
		Point last = DXMouseState.Last.Position;
		if (last == __1) return;
		bool previous = DXScene.UsePreviousFrameForComputing;
		DXScene.UsePreviousFrameForComputing = true;
		try
		{
			var bounds = _frame.PixelArea;
			if (!bounds.Contains(last) && !bounds.Contains(__1)) return;
			var hits = scene.LastObjectsAtMousePixel;
			hits.Clear();
			CollectHits(scene.RootObject, __1, hits);
			hits.Sort(FrontFirst);
			scene.CurrentObjectAtMouse = scene.VisibleObjectFromMouse(__1, false);
		}
		finally
		{
			DXScene.UsePreviousFrameForComputing = previous;
		}
	}

	// Follow the last draw tree, not the object pool: folded pages still have live buttons.
	private static void CollectHits(DXObject o, PointF pixel, List<DXObject> hits)
	{
		if (o.IsPixelAreaVisible && o.PreComputedVisible && o.BlendMode != DXObject.TBlendMode.GlobalIlumination &&
			o.PixelVisibilityMode != DXObject.TPixelVisibilityMode.Invisible && o.ContainsPixel(pixel, false, false))
			hits.Add(o);
		var visible = DrawnChildren(o);
		if (visible != null)
			foreach (var child in visible) CollectHits(child, pixel, hits);
	}

	internal static DXObject Button(string id, Color color, string hint, Action click)
	{
		DXObject o = HudKit.NewButton(id, null, _white, click);
		o.ColorHue = color;
		o.Tag = new Hint(hint);
		return o;
	}

	/// <summary>Fit names at compose time; avoid splitting surrogate pairs at the ellipsis.</summary>
	internal static string Name(string text, float width)
	{
		text = text.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim();
		if (HudKit.Measure(HudKit.KName, text) <= width)
		{
			return text;
		}
		int lo = 0, hi = text.Length;
		while (lo + 1 < hi)
		{
			int mid = (lo + hi) / 2;
			if (HudKit.Measure(HudKit.KName, text.Substring(0, mid) + "…") <= width)
			{
				lo = mid;
			}
			else
			{
				hi = mid;
			}
		}
		if (lo > 0 && char.IsHighSurrogate(text[lo - 1]))
		{
			lo--;
		}
		return text.Substring(0, lo) + "…";
	}

	/// <summary>Keep exact readouts in their lanes, condensing only unusually wide values.</summary>
	internal static void Cell(DXScene scene, HudKit.Cell c, float x, float y, float width, float height, int z, float align = 0.5f)
	{
		float w = Math.Min(c.W, width);
		float h = Math.Min(c.H, height);
		if (c.T.Width != w || c.T.Height != h)
		{
			c.T.Size = new SizeF(w, h);
		}
		HudKit.PlaceText(scene, c, x + (width - w) * align, y + (c.H - h) / 2f, height, z);
	}

	/// <summary>The buttons and their icons (the icons made again for a new scale).</summary>
	private static void MakeButtons()
	{
		if (_teamBtn == null)
		{
			Bitmap mask = new Bitmap(1, 1);
			mask.SetPixel(0, 0, Color.White);
			_white = DXImageBitmap.From(mask, "TABMPCoopMask");
			_divider = Strip("_TABMPCoopDivider", Brass);
			_indicator = Strip("_TABMPCoopIndicator", Lime);
			_tipBack = Strip("_TABMPCoopTipBack", Color.FromArgb(18, 26, 23));
			_teamBtn = Button("_TABMPTeamButton", Color.White, "Team (Ctrl+Shift+S)", delegate
			{
				Toggle(Page.Team);
			});
			_tradeBtn = Button("_TABMPTradeButton", Color.White, "Send supplies (Ctrl+Shift+T)", delegate
			{
				Toggle(Page.Trade);
			});
		}
		if (_iconGen != HudKit.Gen)
		{
			_iconGen = HudKit.Gen;
			int tab = (int)Math.Round(Btn * HudKit.K);
			_teamBtn.Image = _tradeBtn.Image = HudKit.Image("coop-tab", () => HudBrass.Keycap(tab));
			int size = (int)Math.Round(Btn * HudKit.K * 0.69f);
			DXImage team = HudKit.Image("glyph-team-" + size, () => HudArt.Icon(HudArt.Glyph.Team, size));
			DXImage trade = HudKit.Image("glyph-trade-" + size, () => HudArt.Icon(HudArt.Glyph.Trade, size));
			if (_teamIcon == null)
			{
				_teamIcon = HudKit.NewImage("_TABMPTeamIcon", team, additive: false);
				_tradeIcon = HudKit.NewImage("_TABMPTradeIcon", trade, additive: false);
			}
			else
			{
				_teamIcon.Image = team;
				_tradeIcon.Image = trade;
			}
			HudKit.DropOldImages();
		}
	}

	/// <summary>
	/// Every frame: the page's size, the frame for it (composed again only when the size or the HUD's scale changed),
	/// hung from the right edge. The rail stays put when the ledger or supply drawer opens to its left.
	/// </summary>
	private static void Draw(Session s, DXScene scene)
	{
		Rectangle screen = DXScene.ScreenArea;
		RectangleF bar = (_hudBar != null && _hudBar.Visible) ? _hudBar.PixelArea : RectangleF.Empty;
		bool hasBar = bar.Width > 100f && bar.Height > 10f;
		float k = Math.Max(0.25f, (hasBar ? bar.Width : screen.Width) / ArtW);
		if (HudKit.SetScale(k))
		{
			_frameSize = Size.Empty;
		}
		k = HudKit.K;
		MakeButtons();
		bool canTrade = CanTrade;
		if (Current == Page.Trade && !canTrade)
		{
			Show(Page.None);
		}
		Page page = Current;
		float barScale = (hasBar ? bar.Width : screen.Width) / ArtW;
		float top = hasBar ? bar.Top : (screen.Height - 593f * barScale);
		// Leave room for the frame and its hover label even on a short ultrawide display.
		float ledgerHeight = top - (2f * Pad + 90f) * k;
		SizeF content = (page == Page.Team) ? TeamHud.Measure(s, ledgerHeight) : ((page == Page.Trade) ? TradeHud.Measure(s) : SizeF.Empty);
		if (page != Page.Team)
		{
			TeamHud.Hide();
		}
		if (page != Page.Trade)
		{
			TradeHud.Hide();
		}
		int buttons = canTrade ? 2 : 1;
		float column = Btn * k;
		float columnH = buttons * Btn * k + (buttons - 1) * BtnGap * k;
		bool hasContent = content.Width > 0f && content.Height > 0f;
		float innerW = column + (hasContent ? (ColGap * k + content.Width) : 0f);
		float innerH = Math.Max(columnH, content.Height);
		int w = (int)Math.Ceiling(2f * Pad * k + innerW);
		int h = (int)Math.Ceiling(2f * Pad * k + innerH);
		float x = (float)Math.Round(screen.Width - w - 21f * k);
		float y = (float)Math.Round(30f * k);
		int z = _root.Z + 1;
		PlaceFrame(scene, x, y, w, h, 2f * k, z);
		float bx = x + w - Pad * k - column;
		float by = y + Pad * k;
		if (hasContent)
		{
			HudKit.Place(scene, _divider, bx - ColGap * k / 2f, y + Pad * k, 2f * k, innerH, z + 1);
		}
		else
		{
			HudKit.Hide(_divider);
		}
		if (page == Page.None)
		{
			HudKit.Hide(_indicator);
		}
		PlaceButton(scene, _teamBtn, _teamIcon, bx, by, column, page == Page.Team, z + 2);
		if (canTrade)
		{
			PlaceButton(scene, _tradeBtn, _tradeIcon, bx, by + (Btn + BtnGap) * k, column, page == Page.Trade, z + 2);
		}
		else
		{
			HudKit.Hide(_tradeBtn);
			HudKit.Hide(_tradeIcon);
		}
		float cx = x + Pad * k;
		float cy = y + Pad * k + (innerH - content.Height) / 2f;
		if (page == Page.Team && hasContent)
		{
			TeamHud.Place(scene, cx, cy, z + 1);
		}
		else if (page == Page.Team)
		{
			TeamHud.Hide();
		}
		if (page == Page.Trade)
		{
			TradeHud.Place(s, scene, cx, cy, content.Width, z + 1);
		}
		PlaceTip(scene, z + 10);
	}

	/// <summary>The frame image for a w x h panel (composed again when the size changed) at (x, y).</summary>
	private static void PlaceFrame(DXScene scene, float x, float y, int w, int h, float k, int z)
	{
		Size size = new Size(w, h);
		if (_frame == null || size != _frameSize)
		{
			DXImage old = _frameImg;
			_frameImg = DXImageBitmap.From(HudBrass.Ledger(w, h, k), "TABMPCoopFrame");
			_frameSize = size;
			if (_frame == null)
			{
				_frame = HudKit.NewImage("_TABMPCoopFrame", _frameImg, additive: false);
				// The chamfered corners leave the map clickable outside the frame.
				_frame.PixelVisibilityMode = DXObject.TPixelVisibilityMode.PixelImage;
				_frame.MouseClickInteractionEnabled = true;
			}
			else
			{
				_frame.Image = _frameImg;
			}
			HudKit.Dispose(old);
		}
		int rise = _frameImg.Size.Height - h;
		HudKit.Place(scene, _frame, x, y - rise, w, h + rise, z);
	}

	private static void PlaceButton(DXScene scene, DXObject button, DXObject icon, float x, float y, float size, bool active, int z)
	{
		HudKit.Place(scene, button, x, y, size, size, z);
		float i = size * 0.69f;
		HudKit.Place(scene, icon, x + (size - i) / 2f, y + (size - i) / 2f, i, i, z + 1);
		bool hovered = button == scene.CurrentObjectAtMouse;
		icon.ColorHue = active ? Lime : (hovered ? Ivory : Gold);
		if (active)
		{
			HudKit.Place(scene, _indicator, x - 6f * HudKit.K, y + size * 0.18f, 5f * HudKit.K, size * 0.64f, z + 1);
		}
		button.Brightness = hovered ? 1.3f : active ? 1.15f : 1f;
	}

	/// <summary>Keep the hint outside the drawer, including when switching pages under the pointer.</summary>
	private static void PlaceTip(DXScene scene, int z)
	{
		DXObject b = scene.CurrentObjectAtMouse;
		if (!(b?.Tag is Hint hint) || !b.Visible || b.Scene != scene)
		{
			HudKit.Hide(_tip);
			HudKit.Hide(_tipBack);
			return;
		}
		HudKit.Put(ref _tip, HudKit.KName, hint.Text, Ivory);
		float pad = 14f * HudKit.K;
		Rectangle screen = DXScene.ScreenArea;
		float w = Math.Min(screen.Width, _tip.W + 2f * pad);
		float h = _tip.H + pad;
		float x = Math.Max(0, Math.Min(b.CenterX - w / 2, _frame.Right - w));
		float y = Math.Min(_frame.Bottom + pad / 2, screen.Height - h);
		HudKit.Place(scene, _tipBack, x, y, w, h, z);
		Cell(scene, _tip, x + pad, y, w - 2f * pad, h, z + 1);
	}

	private static void HideAll()
	{
		HudKit.Hide(_frame);
		HudKit.Hide(_indicator);
		HudKit.Hide(_divider);
		HudKit.Hide(_tipBack);
		HudKit.Hide(_teamBtn);
		HudKit.Hide(_tradeBtn);
		HudKit.Hide(_teamIcon);
		HudKit.Hide(_tradeIcon);
		HudKit.Hide(_tip);
		TeamHud.Hide();
		TradeHud.Hide();
	}

	/// <summary>Removes the panel (session end or resync); the page choice stays for the next game.</summary>
	public static void Reset()
	{
		HideAll();
		foreach (DXObject o in new[] { _frame, _teamBtn, _tradeBtn, _teamIcon, _tradeIcon, _indicator, _divider, _tipBack })
		{
			HudKit.Remove(o);
		}
		HudKit.Remove(ref _tip);
		HudKit.Dispose(_frameImg);
		_frame = (_teamBtn = (_tradeBtn = (_teamIcon = (_tradeIcon = null))));
		_frameImg = null;
		_frameSize = Size.Empty;
		_iconGen = -1;
		_root = null;
		_hudBar = null;
		_tradeKeys = false;
		TradeHud.Reset();
		_indicator = _divider = _tipBack = null;
		HudKit.Dispose(_white);
		_white = null;
		HudKit.Reset();
	}
}
