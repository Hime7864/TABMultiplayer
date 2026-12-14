using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using DXVision;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// The co-op network panel: a small plate in the screen's top-left corner (the top centre is the sync hint's, the
/// bottom right the co-op panel's, and the game's own HUD is along the bottom), shown by default while a co-op game
/// runs and toggled with Ctrl+Shift+N. It shows the round trip, the input delay, the game speed, this PC's tick cost
/// and the traffic in short lines, and turns the ping and tick lines green/yellow/red. It reads only (no game state)
/// and updates its text twice a second so numbers don't flicker. Main thread only.
/// </summary>
internal static class NetPanel
{
	private const int Z = int.MaxValue - 400;

	/// <summary>How often the text is remade (twice a second).</summary>
	private const double UpdateMs = 500.0;

	/// <summary>Margin from the screen's edge at 1080p (scaled with the screen).</summary>
	private const float Margin = 24f;

	private static readonly Stopwatch Clock = Stopwatch.StartNew();

	private static readonly List<HudKit.Cell> _lines = new List<HudKit.Cell>();

	private static DXObject _plate;

	private static double _lastBuild = -1.0;

	private static bool _visible = true;

	private static bool _key;

	private static bool _noticed;

	private static int _lineCount;

	private static float _panelW;

	private static float _panelH;

	private static float _pad;

	private static float _lineH;

	private static double _rate;

	private static double _fps;

	private static double _up;

	private static double _down;

	private static bool _ratesReady;

	/// <summary>The counters at one update, for the per-second rates.</summary>
	private struct Sample
	{
		public double At;

		public long Ticks;

		public long Frames;

		public long Up;

		public long Down;
	}

	private static Sample _last;

	private static Sample _prev;

	private static bool _hasSample;

	private static readonly Color Green = Color.FromArgb(150, 210, 100);

	private static readonly Color Yellow = Color.FromArgb(240, 215, 140);

	private static readonly Color Red = Color.FromArgb(240, 140, 105);

	/// <summary>The screen y just below the panel while it shows (0 when hidden): the performance panel goes under it.</summary>
	internal static float Bottom { get; private set; }

	/// <summary>Every frame of a running co-op game (the patch calls it next to the sync hint).</summary>
	public static void Frame(DXGame g)
	{
		Session s = Session.Instance;
		DXScene scene = g?.Scene;
		try
		{
			if (s == null || scene == null || LoadScreen.Active || !s.Coop || s.Replaying || !Session.LockstepRunning)
			{
				_key = false;
				_lastBuild = -1.0;
				_hasSample = false;
				Hide();
				return;
			}
			double now = Clock.Elapsed.TotalMilliseconds;
			bool down = false;
			try
			{
				down = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.N);
			}
			catch
			{
			}
			if (down && !_key)
			{
				_visible = !_visible;
				_lastBuild = -1.0;
				_hasSample = false;
				if (!_visible && !_noticed)
				{
					_noticed = true;
					s.ShowNotice("Network panel hidden - Ctrl+Shift+N shows it", 4000);
				}
			}
			_key = down;
			if (!_visible)
			{
				Hide();
				return;
			}
			if (_lastBuild < 0.0 || now - _lastBuild >= UpdateMs)
			{
				Build(s, scene, now);
				_lastBuild = now;
			}
			if (_lineCount <= 0)
			{
				Hide();
				return;
			}
			Draw(scene);
		}
		catch (Exception e)
		{
			Log.Warn("Network panel: " + e.Message);
			Hide();
		}
	}

	/// <summary>Remakes the panel's lines and size (twice a second).</summary>
	private static void Build(Session s, DXScene scene, double now)
	{
		Rectangle screen = DXScene.ScreenArea;
		if (HudKit.K <= 0f)
		{
			HudKit.SetScale(Math.Max(0.25f, screen.Width / 3840f));
		}
		Sample cur = new Sample
		{
			At = now,
			Ticks = Driver.TicksRun,
			Frames = ((scene != null) ? scene.Render_Iteration : 0),
			Up = Peer.TotalBytesSent,
			Down = Peer.TotalBytesReceived
		};
		if (!_hasSample)
		{
			_prev = (_last = cur);
			_hasSample = true;
			_ratesReady = false;
		}
		else
		{
			Sample from = ((_prev.At > 0.0 && now - _prev.At >= 700.0) ? _prev : _last);
			double secs = (now - from.At) / 1000.0;
			if (secs > 0.1)
			{
				_rate = Math.Max(0.0, (double)(cur.Ticks - from.Ticks) / secs);
				_fps = Math.Max(0.0, (double)(cur.Frames - from.Frames) / secs);
				_up = Math.Max(0.0, (double)(cur.Up - from.Up) / 1024.0 / secs);
				_down = Math.Max(0.0, (double)(cur.Down - from.Down) / 1024.0 / secs);
				_ratesReady = true;
			}
			_prev = _last;
			_last = cur;
		}
		int used = 0;
		void Add(string text, Color color)
		{
			HudKit.Cell c = ((used < _lines.Count) ? _lines[used] : null);
			HudKit.Put(ref c, HudKit.KNote, text, color);
			if (used < _lines.Count)
			{
				_lines[used] = c;
			}
			else
			{
				_lines.Add(c);
			}
			used++;
		}
		if (s.Party && s.HostMode)
		{
			List<(string name, double ms)> pings = s.PartyRoundTrips();
			if (pings.Count == 0)
			{
				Add("ping: measuring...", HudArt.LDim);
			}
			else
			{
				foreach ((string name, double ms) in pings)
				{
					Add($"ping {name}: {ms:0} ms", PingColor(ms));
				}
			}
		}
		else
		{
			int other = (s.Party ? 0 : (1 - s.Me));
			string name = s.PlayerNameOf(other) ?? (s.Party ? "the host" : "the other player");
			double ms = s.RoundTripMs;
			if (ms < 0.0)
			{
				Add($"ping {name}: measuring...", HudArt.LDim);
			}
			else
			{
				Add($"ping {name}: {ms:0} ms", PingColor(ms));
			}
		}
		int ticks = s.InputDelayTicks;
		Add($"delay {ticks} ticks ({(double)ticks * 33.333333333333336:0} ms)" + (s.InputDelayAuto ? " (auto)" : ""), HudArt.LText);
		string speed = (_ratesReady ? $"{_rate:0.0}" : "--");
		string fps = (_ratesReady ? $"{_fps:0}" : "--");
		Add($"speed {speed} ticks/s, {fps} fps", HudArt.LText);
		double tickMs = Driver.AvgTickMs;
		Add("this PC: " + ((tickMs > 0.0) ? $"{tickMs:0.0}" : "--") + " ms per tick", (tickMs > 0.0) ? TickColor(tickMs) : HudArt.LDim);
		string up = (_ratesReady ? $"{_up:0.0}" : "--");
		string down = (_ratesReady ? $"{_down:0.0}" : "--");
		Add($"traffic {up} KB/s up, {down} KB/s down", HudArt.LText);
		string who;
		if (s.SyncHint(out who) == SyncHintKind.Waiting)
		{
			Add(string.IsNullOrEmpty(who) ? "waiting for the others" : ("waiting for " + who), Yellow);
		}
		for (int i = used; i < _lines.Count; i++)
		{
			HudKit.Hide(_lines[i]);
		}
		_lineCount = used;
		float k = HudKit.K;
		float pad = (float)Math.Round(14f * k);
		float lineH = (float)Math.Round(30f * k);
		float maxW = 0f;
		for (int i = 0; i < used; i++)
		{
			maxW = Math.Max(maxW, HudKit.W(_lines[i]));
		}
		_pad = pad;
		_lineH = lineH;
		_panelW = Math.Max(8f, (float)Math.Ceiling((maxW + 2f * pad) / 8f) * 8f);
		_panelH = Math.Max(8f, (float)Math.Ceiling(pad * 2f + lineH * used));
	}

	/// <summary>Places the plate and its lines at the top-left corner.</summary>
	private static void Draw(DXScene scene)
	{
		Rectangle screen = DXScene.ScreenArea;
		float u = Math.Max(0.5f, screen.Height / 1080f);
		float x = (float)Math.Round(Margin * u);
		float y = (float)Math.Round(Margin * u);
		int pw = Math.Max(8, (int)Math.Ceiling(_panelW));
		int ph = Math.Max(8, (int)Math.Ceiling(_panelH));
		DXImage plate = HudKit.Image($"netpanel-plate-{pw}x{ph}", () => Plate(pw, ph));
		if (_plate == null)
		{
			_plate = HudKit.NewImage("_TABMPNetPanelPlate", plate, additive: false);
		}
		_plate.Image = plate;
		HudKit.Place(scene, _plate, x, y, pw, ph, Z);
		for (int i = 0; i < _lineCount; i++)
		{
			HudKit.PlaceText(scene, _lines[i], x + _pad, y + _pad + i * _lineH, _lineH, Z + 1);
		}
		Bottom = y + ph;
	}

	private static void Hide()
	{
		Bottom = 0f;
		HudKit.Hide(_plate);
		for (int i = 0; i < _lines.Count; i++)
		{
			HudKit.Hide(_lines[i]);
		}
	}

	private static Color PingColor(double ms)
	{
		if (ms < 120.0)
		{
			return Green;
		}
		return (ms < 250.0) ? Yellow : Red;
	}

	private static Color TickColor(double ms)
	{
		if (ms < 25.0)
		{
			return Green;
		}
		return (ms < 33.0) ? Yellow : Red;
	}

	/// <summary>A dark plate with a thin brass rim and slightly rounded corners, like the sync hint's (also the performance panel's).</summary>
	internal static Bitmap Plate(int w, int h)
	{
		Bitmap bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
		using Graphics g = Graphics.FromImage(bitmap);
		g.SmoothingMode = SmoothingMode.AntiAlias;
		float r = Math.Max(1f, Math.Min(Math.Min(w, h) / 2f - 1f, 12f * HudKit.K));
		using GraphicsPath path = new GraphicsPath();
		path.AddArc(1f, 1f, 2f * r, 2f * r, 180f, 90f);
		path.AddArc(w - 1f - 2f * r, 1f, 2f * r, 2f * r, 270f, 90f);
		path.AddArc(w - 1f - 2f * r, h - 1f - 2f * r, 2f * r, 2f * r, 0f, 90f);
		path.AddArc(1f, h - 1f - 2f * r, 2f * r, 2f * r, 90f, 90f);
		path.CloseFigure();
		using (LinearGradientBrush fill = new LinearGradientBrush(new PointF(0f, 0f), new PointF(0f, h), Color.FromArgb(225, 34, 38, 24), Color.FromArgb(225, 16, 18, 11)))
		{
			g.FillPath(fill, path);
		}
		using (Pen rim = new Pen(Color.FromArgb(230, 150, 115, 60), Math.Max(1.5f, HudKit.K * 2f)))
		{
			g.DrawPath(rim, path);
		}
		return bitmap;
	}
}
