using System;
using System.Drawing;
using DXVision;

namespace TABMP.MP;

/// <summary>
/// A Steam party invite that comes while the game runs: the launcher's Steam callbacks (run by the game's own Steam
/// pump) put it in this AppDomain's data (<see cref="DataKey"/>: "lobby|name"), and this card shows it at the top
/// right of the screen in the HUD's art - who invited, a Join button (the launcher opens and joins their party; this
/// game closes) and a Dismiss button - so the Steam overlay isn't needed. It goes after 45 s. Main thread only.
/// </summary>
public static class InviteCard
{
	/// <summary>The AppDomain data slot the launcher writes an invite to.</summary>
	public const string DataKey = "TABMP.SteamInvite";

	private const int TopZ = int.MaxValue - 50;

	private const double ShowMs = 45000.0;

	private static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

	private static double _nextPoll;

	private static ulong _lobby;

	private static string _name;

	private static double _since;

	private static DXObject _card;

	private static DXImage _cardImg;

	private static Size _cardSize;

	private static DXObject _join;

	private static DXObject _dismiss;

	private static HudKit.Cell _title;

	private static HudKit.Cell _line;

	private static HudKit.Cell _joinText;

	private static HudKit.Cell _dismissText;

	private static double Now => _clock.Elapsed.TotalMilliseconds;

	/// <summary>Every frame (menu, loading, level): picks up a new invite and shows the card while one is open.</summary>
	public static void Frame(DXGame g)
	{
		double now = Now;
		if (now >= _nextPoll)
		{
			_nextPoll = now + 500.0;
			Poll(now);
		}
		DXScene scene = g?.Scene;
		if (_lobby == 0 || scene == null || now - _since > ShowMs)
		{
			if (_lobby != 0 && now - _since > ShowMs)
			{
				Log.Info("Steam invite card: timed out");
				_lobby = 0;
			}
			Hide();
			return;
		}
		try
		{
			Draw(scene);
		}
		catch (Exception e)
		{
			Log.Warn("Steam invite card: " + (e.InnerException ?? e).Message);
			_lobby = 0;
			Hide();
		}
	}

	private static void Poll(double now)
	{
		if (!(AppDomain.CurrentDomain.GetData(DataKey) is string data) || data.Length == 0)
		{
			return;
		}
		AppDomain.CurrentDomain.SetData(DataKey, null);
		int bar = data.IndexOf('|');
		if (bar <= 0 || !ulong.TryParse(data.Substring(0, bar), out var lobby) || lobby == 0)
		{
			return;
		}
		_lobby = lobby;
		_name = data.Substring(bar + 1).Trim();
		if (_name.Length == 0)
		{
			_name = "A friend";
		}
		if (_name.Length > 24)
		{
			_name = _name.Substring(0, 23) + "..";
		}
		_since = now;
		Log.Info("Steam invite card: " + _name + " invited this player to party " + lobby);
	}

	private static void Draw(DXScene scene)
	{
		Rectangle screen = DXScene.ScreenArea;
		if (HudKit.K <= 0f)
		{
			HudKit.SetScale(Math.Max(0.25f, screen.Width / 3840f));
		}
		float k = HudKit.K;
		float u = Math.Max(0.5f, screen.Height / 1080f);
		if (_join == null)
		{
			HudKit.Art button = HudKit.GameImage(0uL, "ButtonRectangularSmall", null) ?? HudKit.GameImage(0uL, "ButtonSquareSmall", null);
			DXImage fallback = DXImage.FromColor(Color.FromArgb(230, 120, 70, 35));
			_join = HudKit.NewButton("_TABMPInviteJoin", button, fallback, Join);
			_dismiss = HudKit.NewButton("_TABMPInviteDismiss", button, fallback, delegate
			{
				Log.Info("Steam invite card: dismissed");
				_lobby = 0;
			});
		}
		HudKit.Put(ref _title, HudKit.KName, _name + " invited you", Color.FromArgb(245, 240, 220));
		HudKit.Put(ref _line, HudKit.KLabel, "to their TABMP party. Joining closes this game.", Color.Empty);
		HudKit.Put(ref _joinText, HudKit.KName, "JOIN", Color.FromArgb(245, 240, 220));
		HudKit.Put(ref _dismissText, HudKit.KName, "LATER", Color.FromArgb(245, 240, 220));
		float pad = 46f * k;
		float bw = 150f * k;
		float bh = 74f * k;
		float textW = Math.Max(_title.W, _line.W);
		int w = (int)Math.Ceiling(pad * 2f + Math.Max(textW, bw * 2f + 16f * k));
		int h = (int)Math.Ceiling(36f * k + _title.H + _line.H + 14f * k + bh + 34f * k);
		Size size = new Size(w, h);
		if (_card == null || size != _cardSize)
		{
			DXImage old = _cardImg;
			_cardImg = DXImageBitmap.From(HudArt.PanelFrame(w, h, k), "TABMPInviteCard");
			_cardSize = size;
			if (_card == null)
			{
				_card = HudKit.NewImage("_TABMPInviteCard", _cardImg, additive: false);
				// the card takes the mouse where it is drawn: a click on it never reaches the map or the menu
				_card.PixelVisibilityMode = DXObject.TPixelVisibilityMode.PixelImage;
			}
			else
			{
				_card.Image = _cardImg;
			}
			HudKit.Dispose(old);
		}
		float rise = (float)Math.Ceiling(HudArt.OrnamentRise * k);
		float x = screen.Width - w - 24f * u;
		float y = 24f * u + rise;
		HudKit.Place(scene, _card, x, y - rise, w, h + rise, TopZ);
		float tx = x + pad;
		float ty = y + 36f * k;
		HudKit.PlaceText(scene, _title, tx, ty, _title.H, TopZ + 3);
		ty += _title.H;
		HudKit.PlaceText(scene, _line, tx, ty, _line.H, TopZ + 3);
		ty += _line.H + 14f * k;
		HudKit.Place(scene, _join, tx, ty, bw, bh, TopZ + 2);
		HudKit.PlaceText(scene, _joinText, tx + (bw - _joinText.W) / 2f, ty, bh, TopZ + 3);
		HudKit.Place(scene, _dismiss, tx + bw + 16f * k, ty, bw, bh, TopZ + 2);
		HudKit.PlaceText(scene, _dismissText, tx + bw + 16f * k + (bw - _dismissText.W) / 2f, ty, bh, TopZ + 3);
	}

	/// <summary>Join: the launcher opens and joins the party (as Steam's "+connect_lobby" would); this game closes.</summary>
	private static void Join()
	{
		ulong lobby = _lobby;
		_lobby = 0;
		if (lobby == 0)
		{
			return;
		}
		Log.Info("Steam invite card: joining party " + lobby + " - the launcher opens");
		MainMenu.Restart("launcher", "+connect_lobby", lobby.ToString());
	}

	private static void Hide()
	{
		HudKit.Hide(_card);
		HudKit.Hide(_join);
		HudKit.Hide(_dismiss);
		HudKit.Hide(_title);
		HudKit.Hide(_line);
		HudKit.Hide(_joinText);
		HudKit.Hide(_dismissText);
	}
}
