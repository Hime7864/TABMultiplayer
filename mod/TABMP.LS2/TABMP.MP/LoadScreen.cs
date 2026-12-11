using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using HarmonyLib;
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

	private const int MaxSteps = 12;

	/// <summary>The card's and the logo's sizes in pixels at 1080p.</summary>
	private const float CardW = 900f;

	private const float CardH = 340f;

	private const float LogoW = 540f;

	private const float LogoGap = 20f;

	/// <summary>The most stages shown as segments of the bar.</summary>
	private const int MaxSegs = 8;

	/// <summary>About how long a co-op start takes from the launcher to the game (seconds, the median of 10 starts): the bar's glide pace.</summary>
	private const float LoadSeconds = 60f;

	private static readonly Color WarnColor = Color.FromArgb(240, 160, 64);

	private static readonly Color FailColor = Color.FromArgb(236, 100, 80);

	/// <summary>The first game started: the screen fades and is never shown again in this run.</summary>
	private static bool _done;

	private static double _doneAt = -1.0;

	private static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

	private static readonly LinkedList<(string text, bool warn)> _steps = new LinkedList<(string, bool)>();

	private static bool _listening;

	/// <summary>The cover (takes the mouse) and the backdrop over it (the menu's landscape, darkened, drifting).</summary>
	private static DXObject _back;

	private static DXObject _backdrop;

	private static DXImage _backdropImg;

	private static Size _backdropSize;

	private static DXObject _logo;

	private static float _logoAspect = 278f / 600f;

	private static DXObject _card;

	private static DXImage _cardImg;

	private static Size _cardSize;

	/// <summary>
	/// The gear, in a box placed on the screen: screen objects (AreaInPixels) are drawn without their angle, so the
	/// gear itself sits in its box's coordinates (AreaInParentCoordinates, which turns it).
	/// </summary>
	private static DXObject _gearBox;

	private static DXObject _gear;

	/// <summary>The HUD's glass bar (made for its size, its glass see-through), and the light under its glass.</summary>
	private static DXObject _track;

	private static DXImage _trackImg;

	private static Size _trackSize;

	/// <summary>The bar's glass in its picture's pixels.</summary>
	private static RectangleF _glass;

	/// <summary>
	/// The bar's fill, one liquid from the start to the progress (under the glass): two tiled layers of the prerendered
	/// liquid loop (<see cref="HudArt.LiquidFrames"/>) scrolling along and fading from one frame to the next, a sheen
	/// scrolling the other way inside it, a warm glow at its leading edge, and the rest of the current stage faintly
	/// filled and breathing. The stages stay readable as fine grooves across the bar at their ends.
	/// </summary>
	private static DXObject _liquidA, _liquidB, _ahead, _shine, _head;

	private static readonly DXObject[] _ticks = new DXObject[MaxSegs];

	private static DXImage[] _liquidImgs;

	private static DXImage _shineImg, _headImg, _tickImg;

	/// <summary>The liquid's frames, and how many of them a second.</summary>
	private const int LiquidFrames = 32;

	private const float LiquidFps = 10f;

	/// <summary>Seconds the liquid has flowed (its frame and scroll).</summary>
	private static float _flow;

	/// <summary>The gear's angle: it always turns (the screen is alive while waiting) and faster as the bar fills.</summary>
	private static float _gearAngle;

	private static HudKit.Cell _title;

	/// <summary>The status lines (the stage, or why the start failed), word-wrapped to the card.</summary>
	private static readonly List<HudKit.Cell> _statusCells = new List<HudKit.Cell>();

	/// <summary>The steps from the log, word-wrapped: the newest lines that fit at the bottom of the card, older ones
	/// scrolled up out of it.</summary>
	private static readonly List<HudKit.Cell> _logCells = new List<HudKit.Cell>();

	/// <summary>Word-wrapped texts by kind and text, for the width in <see cref="_wrapWidth"/> at the font scale <see cref="_wrapGen"/>.</summary>
	private static readonly Dictionary<string, List<string>> _wraps = new Dictionary<string, List<string>>();

	private static float _wrapWidth;

	private static int _wrapGen = -1;

	/// <summary>At most this many status lines (a failure reason), so the bar and the steps keep their room.</summary>
	private const int MaxStatusLines = 3;

	private static HudKit.Cell _hint;

	private static HudKit.Cell _version;

	private static float _shown;

	/// <summary>The furthest progress reached: the bar only moves forward.</summary>
	private static float _target;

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

	private static bool _firstFrameSignalled;

	private static int _framesSeen;

	/// <summary>
	/// The game's first frames are on the screen: the launcher's starting window (TABMP.Launcher.GameSplash) closes.
	/// Sent at the start of the third frame, so the first two have been drawn and presented by then (what an ETW
	/// present-end trace would show, without needing an ETW session's admin rights: the game runs in this process).
	/// </summary>
	private static void SignalFirstFrame()
	{
		if (_firstFrameSignalled || ++_framesSeen < 3)
		{
			return;
		}
		_firstFrameSignalled = true;
		try
		{
			if (System.Threading.EventWaitHandle.TryOpenExisting("TABMP_FirstFrame_" + System.Diagnostics.Process.GetCurrentProcess().Id, out System.Threading.EventWaitHandle shown))
			{
				using (shown)
				{
					shown.Set();
				}
			}
		}
		catch
		{
		}
	}

	/// <summary>Every frame (the main menu, the loading, the level): the screen while starting or joining, and over the
	/// main menu after the game.</summary>
	public static void Frame(DXGame g)
	{
		SignalFirstFrame();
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
			// the scene's fades are held off while the cover is up (not while it fades out itself)
			_holding = Active;
			_fadeObject = Active ? (_fadeField?.GetValue(g) as DXObject) : null;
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

	/// <summary>While true, the game's scene fades are kept off the screen (see <see cref="Animate_Postfix"/>).</summary>
	private static bool _holding;

	/// <summary>The game's fade: a black object over the scene (Class39.dxobject_0) whose opacity it animates.</summary>
	private static FieldInfo _fadeField;

	/// <summary>The fade object, read each frame while the cover is up.</summary>
	private static DXObject _fadeObject;

	/// <summary>
	/// The game fades every scene change (several while loading): a black object over the scene goes from clear to
	/// black and back (Class39.method_39), and each new scene's root fades in. The cover is part of the scene, so the
	/// whole screen dimmed and came back each time. While the cover is up, right after each object's animation advances
	/// (before anything is drawn) the black object is kept clear and the root fully opaque: the cover stays steady. The
	/// fades still run their course (the game's scene changes wait for them), they just aren't seen.
	/// </summary>
	public static void Patch(Harmony h)
	{
		_fadeField = G.F("Class39::dxobject_0");
		h.Patch(AccessTools.Method(typeof(DXObject), "Animate"), null, new HarmonyMethod(typeof(LoadScreen), "Animate_Postfix"));
	}

	private static void Animate_Postfix(DXObject __instance)
	{
		if (!_holding)
		{
			return;
		}
		if (__instance.Opacity > 0f && ReferenceEquals(__instance, _fadeObject))
		{
			__instance.Opacity = 0f;
		}
		else if (__instance.Opacity < 1f && ReferenceEquals(__instance, __instance.Scene?.RootObject))
		{
			__instance.Opacity = 1f;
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
		// the card wraps it; only a runaway line is cut
		if (text.Length > 400)
		{
			text = text.Substring(0, 397) + "...";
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

	/// <summary>The logo's image (made once).</summary>
	private static DXImage _logoImg;

	private static void Draw(Session s, DXScene scene, float opacity)
	{
		Rectangle screen = DXScene.ScreenArea;
		// 1080p pixels to screen pixels; narrower than 16:9 the width decides, so the card always fits
		float u = Math.Max(0.5f, Math.Min(screen.Height / 1080f, screen.Width / 1500f));
		// the HUD's own scale (the bottom bar spans the screen), so the HUD's fonts look the same here
		if (HudKit.K <= 0f)
		{
			HudKit.SetScale(Math.Max(0.25f, screen.Width / 3840f));
		}
		double now = Now;
		float dt = (float)Math.Min(0.1, Math.Max(0.0, (now - _last) / 1000.0));
		_last = now;
		if (_back == null)
		{
			_back = HudKit.NewImage("_TABMPJoinBack", DXImage.FromColor(Color.FromArgb(255, HudArt.LBg)), additive: false);
			// the cover takes the mouse: the menu under it gets no clicks
			_back.PixelVisibilityMode = DXObject.TPixelVisibilityMode.ObjectArea;
			_back.MouseClickInteractionEnabled = true;
			_gearBox = new DXObject("_TABMPJoinGearBox")
			{
				InheritImageAttributes = false,
				PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
				MouseClickInteractionEnabled = false
			};
			_gearBox.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
			_gear = HudKit.NewImage("_TABMPJoinGear", HudKit.GameImage(0uL, "Gear1", null), additive: false);
			if (_gear != null)
			{
				_gear.State.AreaStyle = DXObjectState.TAreaStyle.AreaInParentCoordinates;
				_gearBox.AddObject(_gear);
			}
			Bitmap logo = HudArt.Logo();
			if (logo != null)
			{
				_logoAspect = (float)logo.Height / logo.Width;
				_logoImg = DXImageBitmap.From(logo, "TABMPJoinLogo");
				_logo = HudKit.NewImage("_TABMPJoinLogo", _logoImg, additive: false);
			}
			// the progress: the liquid's frames, its sheen, its leading glow and the stage marks (made once)
			Bitmap[] frames = HudArt.LiquidFrames(LiquidFrames);
			_liquidImgs = new DXImage[frames.Length];
			for (int i = 0; i < frames.Length; i++)
			{
				_liquidImgs[i] = DXImageBitmap.From(frames[i], "TABMPJoinLiquid" + i);
			}
			_shineImg = DXImageBitmap.From(HudArt.LiquidShine(), "TABMPJoinShine");
			_headImg = DXImageBitmap.From(HudArt.LiquidHead(), "TABMPJoinHead");
			_tickImg = DXImageBitmap.From(HudArt.BarTick(), "TABMPJoinTick");
			_liquidA = Tiled("_TABMPJoinLiquidA", _liquidImgs[0], additive: false);
			_liquidB = Tiled("_TABMPJoinLiquidB", _liquidImgs[1], additive: false);
			_ahead = Tiled("_TABMPJoinAhead", _liquidImgs[0], additive: false);
			_shine = Tiled("_TABMPJoinShine", _shineImg, additive: true);
			_head = HudKit.NewImage("_TABMPJoinHead", _headImg, additive: true);
			for (int i = 0; i < MaxSegs; i++)
			{
				_ticks[i] = HudKit.NewImage("_TABMPJoinTick" + i, _tickImg, additive: false);
			}
		}
		HudKit.Place(scene, _back, 0f, 0f, screen.Width, screen.Height, TopZ);
		_back.Opacity = opacity;
		// the backdrop: the main menu's landscape, a little wider than the screen, drifting slowly from side to side
		Size bdSize = new Size(screen.Width, screen.Height);
		if (_backdrop == null || bdSize != _backdropSize)
		{
			DXImage old = _backdropImg;
			// at most 1080 pixels high (it is dark and soft anyway); stretched to the screen
			int bh = Math.Min(1080, screen.Height);
			int bw = (int)Math.Ceiling(bh * screen.Width * 1.08f / Math.Max(1, screen.Height));
			_backdropImg = DXImageBitmap.From(HudArt.LoadBackdrop(bw, bh), "TABMPJoinBackdrop");
			_backdropSize = bdSize;
			if (_backdrop == null)
			{
				_backdrop = HudKit.NewImage("_TABMPJoinBackdrop", _backdropImg, additive: false);
			}
			else
			{
				_backdrop.Image = _backdropImg;
			}
			HudKit.Dispose(old);
		}
		float drift = screen.Width * 0.04f * (1f + (float)Math.Sin(now * 2.0 * Math.PI / 60000.0));
		HudKit.Place(scene, _backdrop, -drift, 0f, screen.Width * 1.08f, screen.Height, TopZ + 1);
		_backdrop.Opacity = opacity;
		// the logo, centred above the card; the pair a little above the middle
		int cw = (int)Math.Round(CardW * u);
		int ch = (int)Math.Round(CardH * u);
		float lw = (float)Math.Round(LogoW * u);
		float lh = (float)Math.Round(lw * _logoAspect);
		float top = (float)Math.Round((screen.Height - (lh + LogoGap * u + ch)) / 2f - 24f * u);
		if (_logo != null)
		{
			HudKit.Place(scene, _logo, (float)Math.Round((screen.Width - lw) / 2f), top, lw, lh, TopZ + 2);
			_logo.Opacity = opacity;
		}
		// the card: the launcher's olive card with its brass rim
		Size size = new Size(cw, ch);
		if (_card == null || size != _cardSize)
		{
			DXImage old = _cardImg;
			_cardImg = DXImageBitmap.From(HudArt.LauncherCard(cw, ch, u), "TABMPJoinCard");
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
		float cx = (float)Math.Round((screen.Width - cw) / 2f);
		float cy = (float)Math.Round(top + lh + LogoGap * u);
		HudKit.Place(scene, _card, cx, cy, cw, ch, TopZ + 2);
		_card.Opacity = opacity;
		float progress;
		bool failed;
		int stage;
		int stages;
		string stageName = s.LoadStage(out progress, out failed, out stage, out stages);
		if (_ended && s.State != SessionState.Saving && s.State != SessionState.Loading)
		{
			stageName = "Back to the launcher";
			progress = 1f;
			stage = stages;
		}
		// only forward: a stage that goes back (a reconnect, a retried load) holds the bar where it was
		_target = failed ? 0f : Math.Max(_target, progress);
		// A start takes about 70 s, so the bar glides at a seventieth of its length a second. While a stage reports no
		// progress (a long load blocks the game), the bar keeps creeping at that pace up to just short of the stage's
		// end; when the real progress is ahead it catches up, at most four times the glide's pace.
		float stageEnd = 0f;
		for (int i = 0; i <= stage && i < stages; i++)
		{
			stageEnd += s.StageWeight(i);
		}
		float goal = (stage >= stages) ? _target : Math.Max(_target, Math.Min(stageEnd - 0.01f, _shown + dt / LoadSeconds));
		float behind = goal - _shown;
		float rate = Math.Min(4f / LoadSeconds, Math.Max(1f / LoadSeconds, behind * 0.5f));
		float before = _shown;
		_shown += Math.Max(0f, Math.Min(behind, dt * rate));
		if (_ended || stage >= stages)
		{
			// the end (in the game, back to the launcher): fill the rest quickly
			_shown = Math.Min(1f, _shown + dt * 0.5f);
		}
		if (failed)
		{
			_shown = 0f;
		}
		// the gear turns all the time (45 degrees a second) and two more turns as the bar fills: it speeds up when the
		// loading moves
		_gearAngle = (_gearAngle + dt * 45f + Math.Max(0f, _shown - before) * 720f) % 360f;
		float pad = 36f * u;
		float gearSize = (float)Math.Round(120f * u);
		float gx = cx + pad;
		float gy = (float)Math.Round(cy + (ch - gearSize) / 2f);
		if (_gearBox != null)
		{
			HudKit.Place(scene, _gearBox, gx, gy, gearSize, gearSize, TopZ + 4);
			if (_gear != null)
			{
				// in the box's coordinates, turned about its centre
				_gear.X = 0f;
				_gear.Y = 0f;
				_gear.Size = new SizeF(gearSize, gearSize);
				_gear.Angle = _gearAngle;
				_gear.Opacity = opacity;
				_gear.Visible = true;
			}
		}
		float tx = gx + gearSize + 32f * u;
		float tw = cx + cw - pad - tx;
		float y = cy + 24f * u;
		string host = s.PlayerNameOf(0);
		string title = _ended ? "Game over" : (s.HostMode ? "Starting your game" : (string.IsNullOrEmpty(host) ? "Joining a game" : ("Joining " + host + "'s game")));
		Text(scene, ref _title, HudKit.KTitle, title, HudArt.LAccent, tx, ref y, 46f * u, opacity);
		// the stage (or why the start failed), word-wrapped to the card
		List<string> status = Wrap(HudKit.KText, stageName, tw);
		int shownStatus = Math.Min(MaxStatusLines, status.Count);
		for (int i = 0; i < shownStatus; i++)
		{
			string line = (i == MaxStatusLines - 1 && status.Count > MaxStatusLines) ? (status[i] + " ...") : status[i];
			Line(scene, _statusCells, i, line, failed ? FailColor : HudArt.LText, tx, ref y, 36f * u, opacity);
		}
		HideFrom(_statusCells, shownStatus);
		// the progress bar: the HUD's glass bar with one liquid under its glass up to the progress, grooves at the stages
		float barH = (float)Math.Round(52f * u);
		float barY = (float)Math.Round(y + 6f * u);
		int segs = Math.Min(MaxSegs, stages);
		if (!failed)
		{
			Size barSize = new Size((int)Math.Round(tw), (int)barH);
			if (_trackSize != barSize)
			{
				DXImage old = _trackImg;
				Bitmap bar = HudArt.ProgressBar(barSize.Width, barSize.Height, out _glass);
				_trackImg = (bar != null) ? DXImageBitmap.From(bar, "TABMPJoinBar") : DXImage.FromColor(Color.FromArgb(255, 30, 40, 25));
				if (bar == null)
				{
					_glass = new RectangleF(0f, 0f, barSize.Width, barSize.Height);
				}
				_trackSize = barSize;
				if (_track == null)
				{
					_track = HudKit.NewImage("_TABMPJoinTrack", _trackImg, additive: false);
				}
				else
				{
					_track.Image = _trackImg;
				}
				HudKit.Dispose(old);
			}
			HudKit.Place(scene, _track, tx, barY, barSize.Width, barSize.Height, TopZ + 7);
			_track.Opacity = opacity;
			float breathe = 0.6f + 0.4f * (float)Math.Sin(now * 2.0 * Math.PI / 1400.0);
			DrawLiquid(s, scene, tx + _glass.X, barY + _glass.Y, _glass.Width, _glass.Height, stage, stages, segs, stageEnd, breathe, opacity, dt);
		}
		else
		{
			foreach (DXObject o in new DXObject[5] { _liquidA, _liquidB, _ahead, _shine, _head })
			{
				HudKit.Hide(o);
			}
			foreach (DXObject tick in _ticks)
			{
				HudKit.Hide(tick);
			}
		}
		y = failed ? (y + 8f * u) : (barY + barH + 12f * u);
		// the steps from the log, word-wrapped: the newest lines that fit in the card at the bottom, the older ones
		// scrolled up out of it; the newest step brightest
		(string text, bool warn)[] steps;
		lock (_steps)
		{
			steps = new (string, bool)[_steps.Count];
			_steps.CopyTo(steps, 0);
		}
		float rowH = 24f * u;
		int fit = Math.Max(0, (int)((cy + ch - 18f * u - y) / rowH));
		List<(string line, int step)> lines = new List<(string, int)>();
		for (int n = steps.Length - 1; n >= 0 && lines.Count < fit; n--)
		{
			List<string> wrapped = Wrap(HudKit.KText, steps[n].text, tw);
			for (int k = wrapped.Count - 1; k >= 0 && lines.Count < fit; k--)
			{
				lines.Add((wrapped[k], n));
			}
		}
		lines.Reverse();
		for (int i = 0; i < lines.Count; i++)
		{
			int n = lines[i].step;
			float age = Math.Min(1f, (float)(steps.Length - 1 - n) / 4f);
			Line(scene, _logCells, i, lines[i].line, steps[n].warn ? WarnColor : HudArt.LSub, tx, ref y, rowH, opacity * (1f - age * 0.6f));
		}
		HideFrom(_logCells, lines.Count);
		// the footer: the mod's version bottom left, the way out bottom right
		float fy = screen.Height - 44f * u;
		float fh = 28f * u;
		Text(scene, ref _version, HudKit.KText, "TABMP " + ModInfo.Version, HudArt.LDim, 32f * u, ref fy, fh, opacity);
		fy = screen.Height - 44f * u;
		string hint = (Now - _escAt < 3000.0) ? "Esc again to leave" : "Esc twice to leave";
		HudKit.Put(ref _hint, HudKit.KText, hint, HudArt.LDim);
		Text(scene, ref _hint, HudKit.KText, hint, HudArt.LDim, screen.Width - 32f * u - HudKit.W(_hint), ref fy, fh, opacity);
	}

	private static DXObject Tiled(string id, DXImage img, bool additive)
	{
		DXObject o = HudKit.NewImage(id, img, additive);
		o.ImageStyle = DXObjectState.TImageStyle.TileXY;
		o.TileAligned = false;
		return o;
	}

	/// <summary>
	/// The bar's liquid in the glass at (x, y), <paramref name="w"/> x <paramref name="h"/>: filled to the bar as shown,
	/// the current stage's rest faintly, a groove at each stage's end.
	/// </summary>
	private static void DrawLiquid(Session s, DXScene scene, float x, float y, float w, float h, int stage, int stages, int segs, float stageEnd, float breathe, float opacity, float dt)
	{
		_flow += dt;
		float fill = (float)Math.Round(w * Math.Max(0f, Math.Min(1f, _shown)));
		bool loading = stage < stages && _shown < 0.999f;
		// the frame: two neighbouring frames of the loop, the later one faded in over the earlier
		float pos = _flow * LiquidFps % LiquidFrames;
		int k = (int)pos;
		float blend = pos - k;
		DXImage a = _liquidImgs[k % LiquidFrames];
		DXImage b = _liquidImgs[(k + 1) % LiquidFrames];
		// the tiles: the liquid's aspect at the glass's height, flowing slowly towards the bar's end
		float tileW = h * HudArt.LiquidW / HudArt.LiquidH;
		float shineW = h * HudArt.ShineW / HudArt.LiquidH;
		float scroll = -(_flow * h * 0.55f % tileW);
		float sheen = _flow * h * 0.22f % shineW;
		if (fill >= 1f)
		{
			Liquid(scene, _liquidA, a, x, y, fill, h, tileW, scroll, TopZ + 3, opacity);
			Liquid(scene, _liquidB, b, x, y, fill, h, tileW, scroll, TopZ + 4, opacity * blend);
			Liquid(scene, _shine, _shineImg, x, y, fill, h, shineW, sheen, TopZ + 5, opacity * 0.6f);
		}
		else
		{
			HudKit.Hide(_liquidA);
			HudKit.Hide(_liquidB);
			HudKit.Hide(_shine);
		}
		// the rest of the current stage, faintly filled and breathing: where the loading is heading
		float end = (float)Math.Round(w * Math.Min(1f, stageEnd));
		if (loading && end - fill >= 1f)
		{
			Liquid(scene, _ahead, a, x + fill, y, end - fill, h, tileW, scroll - fill, TopZ + 4, opacity * (0.08f + 0.1f * breathe));
		}
		else
		{
			HudKit.Hide(_ahead);
		}
		// the leading edge's glow
		if (loading && fill >= 2f)
		{
			float hw = (float)Math.Round(h * 0.75f);
			HudKit.Place(scene, _head, x + fill - hw * 0.72f, y, hw, h, TopZ + 6);
			_head.Opacity = opacity * (0.5f + 0.5f * breathe);
		}
		else
		{
			HudKit.Hide(_head);
		}
		// a groove at each stage's end (not the bar's)
		float tw = Math.Max(2f, (float)Math.Round(h * 0.07f));
		float edge = 0f;
		for (int i = 0; i < MaxSegs; i++)
		{
			edge += (i < segs) ? s.StageWeight(i) : 0f;
			if (i >= segs - 1 || edge >= 0.999f)
			{
				HudKit.Hide(_ticks[i]);
				continue;
			}
			HudKit.Place(scene, _ticks[i], x + (float)Math.Round(w * edge) - tw / 2f, y, tw, h, TopZ + 6);
			_ticks[i].Opacity = opacity;
		}
	}

	/// <summary>A tiled liquid layer over (x, y, w, h), its tiles <paramref name="tileW"/> wide, shifted by <paramref name="offset"/>.</summary>
	private static void Liquid(DXScene scene, DXObject o, DXImage img, float x, float y, float w, float h, float tileW, float offset, int z, float opacity)
	{
		if (o.Image != img)
		{
			o.Image = img;
		}
		HudKit.Place(scene, o, x, y, w, h, z);
		o.TileSize = new SizeF(tileW, h);
		o.TileOffsetX = offset;
		o.Opacity = opacity;
	}

	/// <summary>One line of text at (x, y) in a row <paramref name="rowH"/> high; y moves down past it.</summary>
	private static void Text(DXScene scene, ref HudKit.Cell c, int kind, string text, Color color, float x, ref float y, float rowH, float opacity)
	{
		HudKit.Put(ref c, kind, text, color);
		HudKit.PlaceText(scene, c, x, y, rowH, TopZ + 5);
		c.T.Opacity = opacity;
		y += rowH;
	}

	/// <summary>Line <paramref name="i"/> of a list of text rows (made when first needed).</summary>
	private static void Line(DXScene scene, List<HudKit.Cell> pool, int i, string text, Color color, float x, ref float y, float rowH, float opacity)
	{
		while (pool.Count <= i)
		{
			pool.Add(null);
		}
		HudKit.Cell c = pool[i];
		Text(scene, ref c, HudKit.KText, text, color, x, ref y, rowH, opacity);
		pool[i] = c;
	}

	private static void HideFrom(List<HudKit.Cell> pool, int from)
	{
		for (int i = from; i < pool.Count; i++)
		{
			HudKit.Hide(pool[i]);
		}
	}

	/// <summary>A text in lines no wider than <paramref name="width"/> (at spaces; a word longer than a line is cut), cached.</summary>
	private static List<string> Wrap(int kind, string text, float width)
	{
		if (width != _wrapWidth || HudKit.Gen != _wrapGen || _wraps.Count > 200)
		{
			_wraps.Clear();
			_wrapWidth = width;
			_wrapGen = HudKit.Gen;
		}
		string key = kind + "|" + text;
		if (_wraps.TryGetValue(key, out var lines))
		{
			return lines;
		}
		lines = new List<string>();
		string line = "";
		foreach (string word in (text ?? "").Split(' '))
		{
			if (word.Length == 0)
			{
				continue;
			}
			string next = (line.Length == 0) ? word : (line + " " + word);
			if (HudKit.Measure(kind, next) <= width)
			{
				line = next;
				continue;
			}
			if (line.Length > 0)
			{
				lines.Add(line);
			}
			string rest = word;
			while (rest.Length > 1 && HudKit.Measure(kind, rest) > width)
			{
				int n = rest.Length - 1;
				while (n > 1 && HudKit.Measure(kind, rest.Substring(0, n)) > width)
				{
					n--;
				}
				lines.Add(rest.Substring(0, n));
				rest = rest.Substring(n);
			}
			line = rest;
		}
		if (line.Length > 0 || lines.Count == 0)
		{
			lines.Add(line);
		}
		_wraps[key] = lines;
		return lines;
	}

	private static void Remove()
	{
		_holding = false;
		if (_listening)
		{
			_listening = false;
			if (Log.Listener == (Action<string, string>)OnLog)
			{
				Log.Listener = null;
			}
		}
		foreach (DXObject o in new DXObject[6] { _back, _backdrop, _logo, _card, _gearBox, _track })
		{
			HudKit.Remove(o);
		}
		foreach (DXObject o in new DXObject[5] { _liquidA, _liquidB, _ahead, _shine, _head })
		{
			HudKit.Remove(o);
		}
		for (int i = 0; i < MaxSegs; i++)
		{
			HudKit.Remove(_ticks[i]);
			_ticks[i] = null;
		}
		_liquidA = (_liquidB = (_ahead = (_shine = (_head = null))));
		foreach (DXImage img in new DXImage[7] { _backdropImg, _logoImg, _cardImg, _trackImg, _shineImg, _headImg, _tickImg })
		{
			HudKit.Dispose(img);
		}
		if (_liquidImgs != null)
		{
			foreach (DXImage img in _liquidImgs)
			{
				HudKit.Dispose(img);
			}
			_liquidImgs = null;
		}
		_back = (_backdrop = (_logo = (_card = (_gearBox = (_gear = (_track = null))))));
		_backdropImg = (_logoImg = (_cardImg = (_trackImg = (_shineImg = (_headImg = (_tickImg = null))))));
		_backdropSize = Size.Empty;
		_cardSize = Size.Empty;
		_trackSize = Size.Empty;
		HudKit.Remove(ref _title);
		HudKit.Remove(ref _hint);
		HudKit.Remove(ref _version);
		foreach (List<HudKit.Cell> pool in new List<HudKit.Cell>[2] { _statusCells, _logCells })
		{
			for (int i = 0; i < pool.Count; i++)
			{
				HudKit.Cell c = pool[i];
				HudKit.Remove(ref c);
			}
			pool.Clear();
		}
		_wraps.Clear();
	}
}
