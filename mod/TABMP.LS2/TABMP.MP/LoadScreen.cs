using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// The co-op loading screen. The launcher sets every game up, so a co-op player never needs the game's own screens
/// before the game: from the start the main menu (and, later, the level being made or loaded and set up) is covered
/// by this screen, which takes the mouse and the keys and shows what is happening - the host making or loading the
/// game and waiting for the others; a joining player connecting, waiting for the host, receiving and loading the
/// host's game - with a progress bar and the steps from the log as they happen. It fades out when the lockstep begins
/// (everyone in sync), and covers the main menu again after the game while the launcher opens. Esc twice leaves (back
/// to the launcher). Drawn as the engine's screen objects, in the HUD's art and fonts (<see cref="HudArt"/>,
/// <see cref="HudKit"/>). Main thread only, except the log listener.
/// </summary>
public static class LoadScreen
{
	private const int TopZ = int.MaxValue - 100;

	private const double FadeMs = 700.0;

	private const int MaxSteps = 6;

	/// <summary>The card's size in pixels at 1080p.</summary>
	private const float CardW = 980f;

	private const float CardH = 400f;

	private static readonly Color Cream = Color.FromArgb(245, 240, 220);

	private static readonly Color StepColor = Color.FromArgb(200, 205, 190);

	private static readonly Color WarnColor = Color.FromArgb(225, 140, 100);

	private static readonly Color FailColor = Color.FromArgb(235, 90, 70);

	/// <summary>The first game started: the screen fades and is never shown again in this run.</summary>
	private static bool _done;

	private static double _doneAt = -1.0;

	private static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

	private static readonly LinkedList<(string text, bool warn)> _steps = new LinkedList<(string, bool)>();

	private static bool _listening;

	private static DXObject _back;

	private static DXObject _card;

	private static DXImage _cardImg;

	private static Size _cardSize;

	private static DXObject _gear;

	private static DXObject _track;

	private static DXObject _fill;

	private static HudKit.Cell _title;

	private static HudKit.Cell _status;

	private static HudKit.Cell _hint;

	private static readonly HudKit.Cell[] _stepCells = new HudKit.Cell[MaxSteps];

	private static float _shown;

	private static bool _escDown;

	private static double _escAt = -1e9;

	private static double _last;

	/// <summary>The screen covers the game (the main menu's and the HUD's keys are blocked meanwhile).</summary>
	public static bool Active { get; private set; }

	/// <summary>The game is over and the main menu is back: the screen covers it while the launcher opens.</summary>
	private static bool _ended;

	private static double Now => _clock.Elapsed.TotalMilliseconds;

	private static bool Wanted(Session s)
	{
		return s != null && s.Coop && !s.Replaying;
	}

	/// <summary>The first lockstep began: in sync with the others, the game shows.</summary>
	public static void Done()
	{
		if (!_done)
		{
			_done = true;
			_doneAt = Now;
			Log.Info("Loading screen: in the game - the screen fades out");
		}
	}

	/// <summary>Every frame (the main menu, the loading, the level): the screen while starting or joining, and over the
	/// main menu after the game.</summary>
	public static void Frame(DXGame g)
	{
		Session s = Session.Instance;
		DXScene scene = g?.Scene;
		bool fading = _done && _doneAt >= 0.0 && Now - _doneAt < FadeMs;
		// after the game the main menu is never shown either (the launcher opens again)
		_ended = _done && !fading && Session.MenuShown && !Session.LockstepRunning && Hud.Current() == null;
		if (scene == null || !Wanted(s) || (_done && !fading && !_ended))
		{
			if (_back != null || _listening)
			{
				Remove();
			}
			Active = false;
			return;
		}
		Active = !_done || _ended;
		if (!_listening)
		{
			_listening = true;
			Log.Listener = OnLog;
			Log.Info("Loading screen: covering the game until it is loaded and in sync");
		}
		try
		{
			if (Active)
			{
				Keys();
			}
			Draw(s, scene, (fading && !_ended) ? (float)(1.0 - (Now - _doneAt) / FadeMs) : 1f);
		}
		catch (Exception e)
		{
			Log.Warn("Loading screen: " + (e.InnerException ?? e).Message);
			Remove();
			_done = true;
			Active = false;
		}
	}

	/// <summary>Esc twice (within 3 s) leaves: the launcher opens and this game closes.</summary>
	private static void Keys()
	{
		bool down = Replay.IsRealKeyDown(DXKeys.Escape);
		if (down && !_escDown)
		{
			if (Now - _escAt < 3000.0)
			{
				Log.Info("Loading screen: leaving (Esc)");
				MainMenu.Restart("launcher");
			}
			_escAt = Now;
		}
		_escDown = down;
	}

	/// <summary>A log line (any thread): the session's joining steps go to the step list.</summary>
	private static void OnLog(string level, string msg)
	{
		if (!msg.StartsWith("Co-op: ", StringComparison.Ordinal) || msg.Length <= 7)
		{
			return;
		}
		bool warn = level != "INF";
		string text = msg.Substring(7);
		text = text.Replace('\r', ' ').Replace('\n', ' ');
		if (text.Length > 110)
		{
			text = text.Substring(0, 107) + "...";
		}
		lock (_steps)
		{
			_steps.AddLast((char.ToUpperInvariant(text[0]) + text.Substring(1), warn));
			while (_steps.Count > MaxSteps)
			{
				_steps.RemoveFirst();
			}
		}
	}

	private static void Draw(Session s, DXScene scene, float opacity)
	{
		Rectangle screen = DXScene.ScreenArea;
		float u = Math.Max(0.5f, screen.Height / 1080f);
		// the HUD's own scale (the bottom bar spans the screen), so the HUD's fonts look the same here
		if (HudKit.K <= 0f)
		{
			HudKit.SetScale(Math.Max(0.25f, screen.Width / 3840f));
		}
		float k = HudKit.K;
		double now = Now;
		float dt = (float)Math.Min(0.1, Math.Max(0.0, (now - _last) / 1000.0));
		_last = now;
		if (_back == null)
		{
			_back = HudKit.NewImage("_TABMPJoinBack", DXImage.FromColor(Color.FromArgb(255, 9, 10, 7)), additive: false);
			// the cover takes the mouse: the menu under it gets no clicks
			_back.PixelVisibilityMode = DXObject.TPixelVisibilityMode.ObjectArea;
			_back.MouseClickInteractionEnabled = true;
			_gear = HudKit.NewImage("_TABMPJoinGear", HudKit.GameImage(0uL, "Gear1", null), additive: false);
			_track = HudKit.NewImage("_TABMPJoinTrack", HudKit.GameImage(0uL, "ButtonBar", null), additive: false) ?? HudKit.NewImage("_TABMPJoinTrack", DXImage.FromColor(Color.FromArgb(255, 30, 40, 25)), additive: false);
			// light added on the bar's glass
			_fill = HudKit.NewImage("_TABMPJoinFill", DXImage.FromColor(Color.FromArgb(255, 150, 235, 80)), additive: true);
		}
		HudKit.Place(scene, _back, 0f, 0f, screen.Width, screen.Height, TopZ);
		_back.Opacity = opacity;
		// the card: the HUD's panel frame
		int cw = (int)Math.Round(CardW * u);
		int ch = (int)Math.Round(CardH * u);
		Size size = new Size(cw, ch);
		if (_card == null || size != _cardSize)
		{
			DXImage old = _cardImg;
			_cardImg = DXImageBitmap.From(HudArt.PanelFrame(cw, ch, k), "TABMPJoinCard");
			_cardSize = size;
			if (_card == null)
			{
				_card = HudKit.NewImage("_TABMPJoinCard", _cardImg, additive: false);
			}
			else
			{
				_card.Image = _cardImg;
			}
			HudKit.Dispose(old);
		}
		float rise = (float)Math.Ceiling(HudArt.OrnamentRise * k);
		float cx = (float)Math.Round((screen.Width - cw) / 2f);
		float cy = (float)Math.Round((screen.Height - ch) / 2f);
		HudKit.Place(scene, _card, cx, cy - rise, cw, ch + rise, TopZ + 1);
		_card.Opacity = opacity;
		float progress;
		bool failed;
		string stage = s.LoadStage(out progress, out failed);
		if (_ended && s.State != SessionState.Saving && s.State != SessionState.Loading)
		{
			stage = "Back to the launcher...";
			progress = 1f;
		}
		_shown += (progress - _shown) * Math.Min(1f, dt * 3f);
		if (failed)
		{
			_shown = 0f;
		}
		// the turning gear (stopped when joining failed)
		float gearSize = 150f * u;
		float pad = 60f * u;
		float gx = cx + pad;
		float gy = cy + (ch - gearSize) / 2f;
		if (_gear != null)
		{
			HudKit.Place(scene, _gear, gx, gy, gearSize, gearSize, TopZ + 2);
			if (!failed)
			{
				_gear.Angle = (_gear.Angle + dt * 45f) % 360f;
			}
			_gear.Opacity = opacity;
		}
		float tx = gx + gearSize + 40f * u;
		float tw = cx + cw - pad - tx;
		float y = cy + 40f * u;
		string host = s.PlayerNameOf(0);
		string title = _ended ? "Game over" : (s.HostMode ? "Starting your game" : (string.IsNullOrEmpty(host) ? "Joining the host's game" : ("Joining " + host + "'s game")));
		Text(scene, ref _title, HudKit.KTitle, title, Cream, tx, ref y, 54f * u, opacity);
		Text(scene, ref _status, failed ? HudKit.KText : HudKit.KBig, stage, failed ? FailColor : Color.Empty, tx, ref y, 50f * u, opacity);
		// the progress bar: the HUD's green glass bar, its glass lit up to the progress
		float barH = 46f * u;
		float barY = y + 4f * u;
		if (!failed)
		{
			HudKit.Place(scene, _track, tx, barY, tw, barH, TopZ + 2);
			_track.Opacity = opacity;
			float frac = Math.Max(0.02f, Math.Min(1f, _shown));
			// the glass inside the bar's brass ends
			float gx0 = tx + tw * 0.12f;
			float gw = tw * 0.76f;
			HudKit.Place(scene, _fill, gx0, barY + barH * 0.3f, gw * frac, barH * 0.4f, TopZ + 3);
			_fill.Opacity = opacity * 0.6f;
		}
		else
		{
			HudKit.Hide(_track);
			HudKit.Hide(_fill);
		}
		y = barY + barH + 12f * u;
		// the joining steps, newest last
		(string text, bool warn)[] steps;
		lock (_steps)
		{
			steps = new (string, bool)[_steps.Count];
			_steps.CopyTo(steps, 0);
		}
		for (int i = 0; i < MaxSteps; i++)
		{
			if (i < steps.Length)
			{
				float age = (float)(steps.Length - 1 - i) / MaxSteps;
				Text(scene, ref _stepCells[i], HudKit.KText, steps[i].text, steps[i].warn ? WarnColor : StepColor, tx, ref y, 26f * u, opacity * (1f - age * 0.7f));
			}
			else
			{
				HudKit.Hide(_stepCells[i]);
			}
		}
		string hint = (Now - _escAt < 3000.0) ? "Press Esc again to leave" : "Esc twice: leave and go back to the launcher";
		float hy = cy + ch - 46f * u;
		Text(scene, ref _hint, HudKit.KLabel, hint, Color.Empty, tx, ref hy, 30f * u, opacity * 0.8f);
	}

	/// <summary>One line of text at (x, y) in a row <paramref name="rowH"/> high; y moves down past it.</summary>
	private static void Text(DXScene scene, ref HudKit.Cell c, int kind, string text, Color color, float x, ref float y, float rowH, float opacity)
	{
		HudKit.Put(ref c, kind, text, color);
		HudKit.PlaceText(scene, c, x, y, rowH, TopZ + 4);
		c.T.Opacity = opacity;
		y += rowH;
	}

	private static void Remove()
	{
		if (_listening)
		{
			_listening = false;
			if (Log.Listener == (Action<string, string>)OnLog)
			{
				Log.Listener = null;
			}
		}
		foreach (DXObject o in new DXObject[5] { _back, _card, _gear, _track, _fill })
		{
			HudKit.Remove(o);
		}
		HudKit.Dispose(_cardImg);
		_back = (_card = (_gear = (_track = (_fill = null))));
		_cardImg = null;
		_cardSize = Size.Empty;
		HudKit.Remove(ref _title);
		HudKit.Remove(ref _status);
		HudKit.Remove(ref _hint);
		for (int i = 0; i < MaxSteps; i++)
		{
			HudKit.Remove(ref _stepCells[i]);
		}
	}
}
