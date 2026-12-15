using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using DXVision;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// The co-op telegraph. Samples read-only counters twice a second on the main thread. Ctrl+Shift+N toggles it.
/// </summary>
internal static class NetPanel
{
	private const int Z = int.MaxValue - 400;

	/// <summary>How often the text is remade (twice a second).</summary>
	private const double UpdateMs = 500.0;

	private static readonly Stopwatch Clock = Stopwatch.StartNew();

	private static readonly Instrument Board = new Instrument("NetPanel", "TELEGRAPH", "Ctrl+Shift+N", 360, 24);

	private static double _lastBuild = -1.0;

	private static bool _visible = true;

	private static bool _key;

	private static bool _noticed;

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

	private static readonly Color Green = Color.FromArgb(201, 239, 138);

	private static readonly Color Yellow = Color.FromArgb(255, 208, 99);

	private static readonly Color Red = Color.FromArgb(250, 147, 109);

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
			Bottom = Board.Draw(scene, Z, 0f);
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
		Board.Begin();
		int row = 0;
		void Ping(string name, double ms)
		{
			Board.Add(row++, 0, 1, "Ping   " + name, ms < 0 ? "measuring..." : $"{ms:0} ms",
				ms < 0 ? Instrument.Gold : PingColor(ms), signal: ms < 0 ? 0 : ms < 120 ? 3 : ms < 250 ? 2 : 1);
		}
		if (s.Party && s.HostMode)
		{
			List<(string name, double ms)> pings = s.PartyRoundTrips();
			if (pings.Count == 0) Ping("peers", -1);
			foreach ((string name, double ms) in pings) Ping(name, ms);
		}
		else
		{
			int other = s.Party ? 0 : 1 - s.Me;
			Ping(s.PlayerNameOf(other) ?? (s.Party ? "host" : "peer"), s.RoundTripMs);
		}
		int ticks = s.InputDelayTicks;
		Board.Add(row++, 0, 1, s.InputDelayAuto ? "Input delay  /  AUTO" : "Input delay",
			$"{ticks} ticks   {ticks * Driver.TickMs:0} ms", Instrument.Gold);
		double tickMs = Driver.AvgTickMs;
		Board.Add(row, 0, 3, "Ticks/s", _ratesReady ? $"{_rate:0.0}" : "--", Green);
		Board.Add(row, 1, 3, "FPS", _ratesReady ? $"{_fps:0}" : "--", Green);
		Board.Add(row++, 2, 3, "Tick", tickMs > 0 ? $"{tickMs:0.0} ms" : "--", tickMs > 0 ? TickColor(tickMs) : Instrument.Gold);
		Board.Add(row, 0, 2, "Up", _ratesReady ? $"{_up:0.0} KB/s" : "--", Instrument.Ivory);
		Board.Add(row++, 1, 2, "Down", _ratesReady ? $"{_down:0.0} KB/s" : "--", Instrument.Ivory);
		if (s.SyncHint(out string who) == SyncHintKind.Waiting)
		{
			Board.Add(row, 0, 1, string.IsNullOrEmpty(who) ? "Waiting for the others" : "Waiting for " + who, "", Yellow, heading: true);
		}
	}

	private static void Hide()
	{
		Bottom = 0f;
		Board.Hide();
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
}

/// <summary>Read-only instruments share a ruled dial and a single non-interactive sprite each. Typeset only
/// on a sample or resize, never per render frame. The image owns its bitmap until replaced or hidden.</summary>
internal sealed class Instrument
{
	internal static readonly Color Gold = Color.FromArgb(218, 186, 115);
	internal static readonly Color Ivory = Color.FromArgb(239, 230, 201);

	private readonly string _id, _title, _key;
	private readonly int _width, _pitch;
	private readonly List<(int row, int column, int columns, string label, string value, Color color, bool heading, int signal)> _cells = new();
	private DXObject _face;
	private int _rows;
	private Size _size;
	private bool _dirty;

	internal Instrument(string id, string title, string key, int width, int pitch)
	{
		_id = id;
		_title = title;
		_key = key;
		_width = width;
		_pitch = pitch;
	}

	internal void Begin()
	{
		_cells.Clear();
		_rows = 0;
		_dirty = true;
	}

	internal void Add(int row, int column, int columns, string label, string value, Color color, bool heading = false, int signal = -1)
	{
		_cells.Add((row, column, columns, label, value, color, heading, signal));
		_rows = Math.Max(_rows, row + 1);
	}

	internal float Draw(DXScene scene, int z, float above, bool wide = false)
	{
		Rectangle screen = DXScene.ScreenArea;
		float scale = Math.Min(screen.Width / 1920f, screen.Height / 1080f);
		float margin = (float)Math.Round(16 * scale);
		float top = wide ? Math.Max(72 * scale, above + (float)Math.Round(8 * scale)) : margin;
		int height = 46 + _rows * _pitch;
		// Allow larger type at low resolutions, but keep the central sync area and bottom controls free.
		float maxWidth = screen.Width * (wide ? .52f : .30f);
		float maxHeight = screen.Height * (wide ? .76f : .29f) - top;
		float k = Math.Min(Math.Max(scale, .68f), Math.Min(maxWidth / _width, maxHeight / height));
		Size size = new Size((int)Math.Round(_width * k), (int)Math.Round(height * k));
		if (_dirty || _size != size || _face == null)
		{
			DXImage image = DXImageBitmap.From(Paint(size, k), "TABMP" + _id);
			if (_face == null) _face = HudKit.NewImage("_TABMP" + _id + "Plate", image, false);
			else
			{
				DXImage old = _face.Image;
				_face.Image = image;
				HudKit.Dispose(old);
			}
			_size = size;
			_dirty = false;
		}
		HudKit.Place(scene, _face, margin, top, size.Width, size.Height, z);
		return top + size.Height;
	}

	internal void Hide()
	{
		if (_face == null) return;
		HudKit.Hide(_face);
		HudKit.Remove(_face);
		HudKit.Dispose(_face.Image);
		_face = null;
		_cells.Clear();
	}

	private Bitmap Paint(Size size, float k)
	{
		Bitmap bitmap = HudBrass.Plate(size.Width, size.Height, k);
		using Graphics g = Graphics.FromImage(bitmap);
		g.ScaleTransform(k, k);
		g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
		using Font title = new Font("Georgia", 17f, FontStyle.Bold, GraphicsUnit.Pixel);
		using Font text = new Font("Segoe UI", _pitch * .66f, FontStyle.Regular, GraphicsUnit.Pixel);
		using Font value = new Font("Segoe UI", _pitch * .64f, FontStyle.Bold, GraphicsUnit.Pixel);
		using SolidBrush ink = new SolidBrush(Gold);
		using SolidBrush shade = new SolidBrush(Color.FromArgb(110, 0, 0, 0));
		using SolidBrush walnut = new SolidBrush(Color.FromArgb(80, 107, 71, 35));
		using Pen rule = new Pen(Color.FromArgb(151, 112, 64), Math.Max(1f, .75f / k));
		using StringFormat format = StringFormat.GenericTypographic;
		format.LineAlignment = StringAlignment.Center;
		format.FormatFlags = StringFormatFlags.NoWrap;
		format.Trimming = StringTrimming.EllipsisCharacter;
		g.FillRectangle(walnut, 12, 7, _width - 24, 26);
		g.DrawLine(rule, 12, 34, _width - 12, 34);
		g.DrawString(_title, title, ink, new RectangleF(21, 6, _width - 165, 27), format);
		format.Alignment = StringAlignment.Far;
		g.FillRectangle(shade, _width - 143, 9, 124, 22);
		g.DrawString(_key, value, ink, new RectangleF(_width - 140, 8, 113, 23), format);
		foreach (var cell in _cells)
		{
			float w = (_width - 20f) / cell.columns;
			float x = 10 + cell.column * w;
			float y = 36 + cell.row * _pitch;
			if (cell.heading) g.FillRectangle(walnut, x, y, w, _pitch);
			else if ((cell.row & 1) == 0) g.FillRectangle(shade, x, y, w, _pitch);
			if (cell.column > 0) g.DrawLine(rule, x, y + 2, x, y + _pitch - 2);
			float left = x + 6;
			float right = x + w - 6;
			if (cell.signal >= 0)
			{
				for (int bar = 0; bar < 3; bar++)
				{
					ink.Color = bar < cell.signal ? cell.color : rule.Color;
					float h = 6 + bar * 5;
					g.FillRectangle(ink, left + bar * 6, y + _pitch / 2f + 8 - h, 4, h);
				}
				left += 23;
			}
			if (cell.value.Length != 0)
			{
				ink.Color = cell.color;
				format.Alignment = StringAlignment.Far;
				g.DrawString(cell.value, value, ink, new RectangleF(left, y, right - left, _pitch), format);
				right -= g.MeasureString(cell.value, value, _width * 2, format).Width + 5;
			}
			if (right <= left) continue;
			ink.Color = cell.heading ? cell.color : Ivory;
			format.Alignment = StringAlignment.Near;
			g.DrawString(cell.label, cell.heading ? value : text, ink, new RectangleF(left, y, right - left, _pitch), format);
		}
		return bitmap;
	}
}
