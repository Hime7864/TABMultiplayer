using System;
using System.Drawing;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// The co-op panel: the mod's part of the game's HUD, made from the HUD's own art so it reads as one piece with it. It
/// sits on the bottom bar's right end, left of the idle army buttons, and goes with the HUD (hidden when the game hides
/// it). On its left a column of buttons in the HUD's own button art with the mod's icons (<see cref="HudArt"/>):
/// <list type="bullet">
/// <item>Team (Ctrl+Shift+S): the team table (<see cref="TeamHud"/>).</item>
/// <item>Trade (Ctrl+Shift+T; multi-colony games): sending supplies to a teammate (<see cref="TradeHud"/>).</item>
/// </list>
/// Clicking a page's button again folds the panel to its buttons. The frame is one image composed from the bar's
/// resource panel frame and its brass ornaments at the panel's size (<see cref="HudArt.PanelFrame"/>); it and the
/// buttons take the mouse, so a click on the panel never reaches the map. Presentation only, main thread only.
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
	private const float PadL = 46f;

	private const float PadR = 42f;

	private const float PadT = 36f;

	private const float PadB = 34f;

	private const float Btn = 84f;

	private const float BtnGap = 10f;

	private const float ColGap = 26f;

	/// <summary>The bottom bar art's width: the HUD's scale is the bar's width on screen over it.</summary>
	private const float ArtW = 3840f;

	private static Page? _page;

	private static bool _tradeKeys;

	private static bool _key;

	/// <summary>Class54.dxobject_ProjectClip_0: the HUD's clip.</summary>
	private static System.Reflection.FieldInfo _fRoot;

	private static DXObject_ProjectClip _root;

	private static DXObject _hudBar;

	private static DXObject _armyArea;

	private static DXObject _frame;

	private static DXImage _frameImg;

	private static Size _frameSize;

	private static DXObject _teamBtn;

	private static DXObject _tradeBtn;

	private static DXObject _teamIcon;

	private static DXObject _tradeIcon;

	private static int _iconGen = -1;

	private static HudKit.Cell _tip;

	private static DXObject _hovered;

	private static int _errors;

	/// <summary>The page shown (the Team page at first, unless the launcher's "Show the team panel" is off).</summary>
	public static Page Current => _page ?? ((Session.Instance?.Cfg?.ShowTeamHud ?? true) ? Page.Team : Page.None);

	/// <summary>The Trade page was opened with Ctrl+Shift+T: its keys work (<see cref="Supplies.Frame"/>).</summary>
	public static bool TradeKeys => Current == Page.Trade && _tradeKeys;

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
		KeyFrame(s);
		DXScene scene = DXGame.Current?.Scene;
		if (scene == null || !FindHud(scene))
		{
			HideAll();
			return;
		}
		try
		{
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
			_armyArea = clip.GetObjectFromID("@AreaArmy", throwException: false);
		}
		return true;
	}

	/// <summary>The buttons and their icons (the icons made again for a new scale).</summary>
	private static void MakeButtons()
	{
		if (_teamBtn == null)
		{
			HudKit.Art art = HudKit.GameImage(0uL, "ButtonSquareSmall", "@ButtonOptions");
			DXImage fallback = DXImage.FromColor(Color.FromArgb(230, 120, 70, 35));
			_teamBtn = HudKit.NewButton("_TABMPTeamButton", art, fallback, delegate
			{
				Toggle(Page.Team);
			});
			_tradeBtn = HudKit.NewButton("_TABMPTradeButton", art, fallback, delegate
			{
				Toggle(Page.Trade);
			});
			_teamBtn.MouseEnter += delegate(DXObject o)
			{
				_hovered = o;
			};
			_tradeBtn.MouseEnter += delegate(DXObject o)
			{
				_hovered = o;
			};
			_teamBtn.MouseLeave += Unhover;
			_tradeBtn.MouseLeave += Unhover;
		}
		if (_iconGen != HudKit.Gen)
		{
			_iconGen = HudKit.Gen;
			int size = Math.Max(8, (int)Math.Round(Btn * HudKit.K * 0.78f));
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
		}
	}

	private static void Unhover(DXObject o)
	{
		if (_hovered == o)
		{
			_hovered = null;
		}
	}

	/// <summary>
	/// Every frame: the page's size, the frame for it (composed again only when the size or the HUD's scale changed),
	/// docked on the bar's right end left of the idle army buttons, then the buttons and the page.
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
		SizeF content = (page == Page.Team) ? TeamHud.Measure(s) : ((page == Page.Trade) ? TradeHud.Measure(s) : SizeF.Empty);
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
		// whole pixels, the width in steps of 8 so a changing number doesn't compose the frame every time
		int w = (int)Math.Ceiling(((PadL + PadR) * k + innerW) / 8f) * 8;
		int h = (int)Math.Ceiling((PadT + PadB) * k + innerH);
		float top = hasBar ? bar.Top : (screen.Height - 593f * k);
		float right = hasBar ? bar.Right : screen.Width;
		// left of the idle army buttons (the HUD's army area at the right edge); without it, the buttons' usual width
		RectangleF army = (_armyArea != null) ? _armyArea.PixelArea : RectangleF.Empty;
		right = (army.Width > 1f && army.Left > screen.Width * 0.6f && army.Left < right) ? army.Left : (right - 140f * k);
		right -= 6f * k;
		float x = (float)Math.Round(right - w);
		// right of the bar's big gear it comes down onto the resource panel's pipes; else it stands on the whole bar
		float bottom = (hasBar && x >= bar.Left + 3200f * k) ? (top + 100f * k) : (top - 4f * k);
		float y = (float)Math.Round(bottom - h);
		// just above the HUD (its windows and menus come over it)
		int z = _root.Z + 1;
		PlaceFrame(scene, x, y, w, h, k, z);
		float bx = x + PadL * k;
		float by = y + PadT * k + (innerH - columnH) / 2f;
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
		float cx = bx + column + ColGap * k;
		float cy = y + PadT * k + (innerH - content.Height) / 2f;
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
		PlaceTip(scene, z + 4);
		HudKit.DropOldImages();
	}

	/// <summary>The frame image for a w x h panel (composed again when the size changed) at (x, y).</summary>
	private static void PlaceFrame(DXScene scene, float x, float y, int w, int h, float k, int z)
	{
		Size size = new Size(w, h);
		if (_frame == null || size != _frameSize)
		{
			DXImage old = _frameImg;
			_frameImg = DXImageBitmap.From(HudArt.PanelFrame(w, h, k), "TABMPCoopFrame");
			_frameSize = size;
			if (_frame == null)
			{
				_frame = HudKit.NewImage("_TABMPCoopFrame", _frameImg, additive: false);
				// the panel takes the mouse where it is drawn (not the clear space around the ornaments)
				_frame.PixelVisibilityMode = DXObject.TPixelVisibilityMode.PixelImage;
			}
			else
			{
				_frame.Image = _frameImg;
			}
			HudKit.Dispose(old);
		}
		float rise = (float)Math.Ceiling(HudArt.OrnamentRise * k);
		HudKit.Place(scene, _frame, x, y - rise, w, h + rise, z);
	}

	private static void PlaceButton(DXScene scene, DXObject button, DXObject icon, float x, float y, float size, bool active, int z)
	{
		HudKit.Place(scene, button, x, y, size, size, z);
		float i = size * 0.78f;
		HudKit.Place(scene, icon, x + (size - i) / 2f, y + (size - i) / 2f, i, i, z + 1);
		// the open page's button is lit in the HUD's green
		icon.ColorHue = active ? Color.FromArgb(190, 240, 110) : Color.White;
		if (button != _hovered)
		{
			button.Brightness = active ? 1.15f : 1f;
		}
	}

	/// <summary>The hovered button's name and key, above it.</summary>
	private static void PlaceTip(DXScene scene, int z)
	{
		DXObject b = _hovered;
		if (b == null || !b.Visible || b.Scene != scene)
		{
			HudKit.Hide(_tip);
			return;
		}
		string text = (b == _teamBtn) ? "Team (Ctrl+Shift+S)" : "Send supplies (Ctrl+Shift+T)";
		HudKit.Put(ref _tip, HudKit.KNote, text, Color.FromArgb(245, 240, 220));
		HudKit.PlaceText(scene, _tip, b.X + b.Width + 8f * HudKit.K, b.Y, b.Height, z);
	}

	private static void HideAll()
	{
		HudKit.Hide(_frame);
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
		foreach (DXObject o in new DXObject[5] { _frame, _teamBtn, _tradeBtn, _teamIcon, _tradeIcon })
		{
			HudKit.Remove(o);
		}
		HudKit.Remove(ref _tip);
		HudKit.Dispose(_frameImg);
		_frame = (_teamBtn = (_tradeBtn = (_teamIcon = (_tradeIcon = null))));
		_frameImg = null;
		_frameSize = Size.Empty;
		_hovered = null;
		_iconGen = -1;
		_root = null;
		_hudBar = null;
		_armyArea = null;
		_tradeKeys = false;
		TradeHud.Reset();
		HudKit.Reset();
	}
}
