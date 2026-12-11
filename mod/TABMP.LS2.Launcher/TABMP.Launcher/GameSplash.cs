using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;
using TABMP.MP;

namespace TABMP.Launcher;

/// <summary>
/// The starting window, shown from the moment the launcher closes until the game draws its first frame (the game's
/// own window takes several seconds to appear, and nothing was on the screen meanwhile). It looks like the loading
/// screen that follows (the launcher's art): the main menu's landscape, the mod's logo, the olive card and the game's
/// turning gear. It runs on its own thread (the main thread runs the game) and closes when the game signals its first
/// frame (the named event <see cref="FirstFrameEvent"/>, set by the mod's loading screen), when the plain game's
/// window has been up a few seconds, or after <see cref="MaxMs"/>.
/// </summary>
internal static class GameSplash
{
	/// <summary>The event the game sets at its first frame (per process).</summary>
	public static string FirstFrameEvent => "TABMP_FirstFrame_" + System.Diagnostics.Process.GetCurrentProcess().Id;

	private const int MaxMs = 180000;

	private static EventWaitHandle _shown;

	/// <summary>Shows the window on its own thread; it closes by itself.</summary>
	public static void Show(string detail)
	{
		try
		{
			_shown = new EventWaitHandle(false, EventResetMode.ManualReset, FirstFrameEvent);
			Thread t = new Thread((ThreadStart)delegate
			{
				try
				{
					using SplashForm form = new SplashForm(detail, _shown, MaxMs);
					Application.Run(form);
				}
				catch (Exception ex)
				{
					LauncherLog.Warn("Starting window: " + ex.Message);
				}
			})
			{
				IsBackground = true,
				Name = "TABMP starting window"
			};
			t.SetApartmentState(ApartmentState.STA);
			t.Start();
		}
		catch (Exception ex)
		{
			LauncherLog.Warn("Starting window couldn't be shown: " + ex.Message);
		}
	}

	private sealed class SplashForm : Form
	{
		private const int W = 900;

		private const int H = 520;

		private const int CardW = 720;

		private const int CardH = 180;

		private readonly string _detail;

		private readonly EventWaitHandle _shown;

		private readonly int _until;

		private readonly System.Windows.Forms.Timer _timer;

		private float _angle;

		/// <summary>Everything that doesn't move (backdrop, logo, card), made once.</summary>
		private Bitmap _back;

		/// <summary>The game's own gear (the loading screen's), or null: then one is drawn.</summary>
		private Bitmap _gear;

		private Rectangle _card;

		private int _gameSeenAt;

		public SplashForm(string detail, EventWaitHandle shown, int maxMs)
		{
			_detail = detail ?? "";
			_shown = shown;
			_until = Environment.TickCount + maxMs;
			FormBorderStyle = FormBorderStyle.None;
			StartPosition = FormStartPosition.CenterScreen;
			ShowInTaskbar = true;
			Text = "They Are Billions - starting";
			ClientSize = new Size(W, H);
			BackColor = HudArt.LBg;
			DoubleBuffered = true;
			ComposeBackground();
			_timer = new System.Windows.Forms.Timer { Interval = 33 };
			_timer.Tick += delegate
			{
				_angle = (_angle + 1.5f) % 360f;
				if (_shown.WaitOne(0) || Environment.TickCount - _until > 0 || GameWindowUp())
				{
					_timer.Stop();
					Close();
					return;
				}
				Invalidate();
			};
			_timer.Start();
		}

		/// <summary>
		/// The loading screen's look: the main menu's landscape darkened, the mod's logo, the launcher's olive card with
		/// its brass rim and the game's gear - each from the game's install, with plain fallbacks when it can't be read.
		/// </summary>
		private void ComposeBackground()
		{
			_back = new Bitmap(W, H);
			using Graphics g = Graphics.FromImage(_back);
			g.InterpolationMode = InterpolationMode.HighQualityBicubic;
			g.SmoothingMode = SmoothingMode.AntiAlias;
			try
			{
				using Bitmap backdrop = HudArt.LoadBackdrop(W, H);
				g.DrawImage(backdrop, 0, 0, W, H);
			}
			catch
			{
				g.Clear(HudArt.LBg);
			}
			int top = 34;
			try
			{
				using Bitmap logo = HudArt.Logo();
				if (logo != null)
				{
					int lw = 440;
					int lh = lw * logo.Height / Math.Max(1, logo.Width);
					g.DrawImage(logo, (W - lw) / 2, top, lw, lh);
					top += lh + 18;
				}
			}
			catch
			{
			}
			_card = new Rectangle((W - CardW) / 2, top, CardW, CardH);
			try
			{
				using Bitmap card = HudArt.LauncherCard(CardW, CardH, 0.8f);
				g.DrawImage(card, _card);
			}
			catch
			{
				using Brush fill = new SolidBrush(Theme.Card);
				g.FillRectangle(fill, _card);
			}
			using (Pen rim = new Pen(Theme.Border, 2f))
			{
				g.DrawRectangle(rim, 1, 1, W - 3, H - 3);
			}
			try
			{
				// cached by GameArt: not disposed here
				_gear = TABMP.Game.GameArt.Sprite("Interface", "Gear1");
			}
			catch
			{
				_gear = null;
			}
		}

		/// <summary>
		/// The game's own window has been up for 4 s (the plain game, without the mod's loading screen, never sets
		/// the event): a visible window of this process titled "They Are Billions" other than this one.
		/// </summary>
		private bool GameWindowUp()
		{
			bool found = false;
			uint me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
			IntPtr self = Handle;
			EnumWindows(delegate(IntPtr h, IntPtr _)
			{
				if (h != self && IsWindowVisible(h) && GetWindowThreadProcessId(h, out uint pid) != 0 && pid == me)
				{
					System.Text.StringBuilder title = new System.Text.StringBuilder(256);
					GetWindowText(h, title, title.Capacity);
					string t = title.ToString();
					if (t.StartsWith("They Are Billions", StringComparison.Ordinal) && !t.Contains("starting"))
					{
						found = true;
						return false;
					}
				}
				return true;
			}, IntPtr.Zero);
			if (!found)
			{
				_gameSeenAt = 0;
				return false;
			}
			if (_gameSeenAt == 0)
			{
				_gameSeenAt = Environment.TickCount | 1;
			}
			return Environment.TickCount - _gameSeenAt > 4000;
		}

		private delegate bool EnumProc(IntPtr h, IntPtr l);

		[System.Runtime.InteropServices.DllImport("user32.dll")]
		private static extern bool EnumWindows(EnumProc proc, IntPtr l);

		[System.Runtime.InteropServices.DllImport("user32.dll")]
		private static extern bool IsWindowVisible(IntPtr h);

		[System.Runtime.InteropServices.DllImport("user32.dll")]
		private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

		[System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
		private static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int max);

		protected override void OnPaint(PaintEventArgs e)
		{
			Graphics g = e.Graphics;
			g.SmoothingMode = SmoothingMode.AntiAlias;
			g.InterpolationMode = InterpolationMode.HighQualityBicubic;
			g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
			g.DrawImageUnscaled(_back, 0, 0);
			// the gear at the card's left, turning (as on the loading screen that follows)
			float size = 110f;
			PointF c = new PointF(_card.X + 30 + size / 2f, _card.Y + _card.Height / 2f);
			if (_gear != null)
			{
				GraphicsState state = g.Save();
				g.TranslateTransform(c.X, c.Y);
				g.RotateTransform(_angle);
				g.DrawImage(_gear, -size / 2f, -size / 2f, size, size);
				g.Restore(state);
			}
			else
			{
				DrawGear(g, c, size / 2f, _angle);
			}
			float x = _card.X + 30 + size + 28;
			float y = _card.Y + 34;
			using Font title = new Font("Segoe UI Semibold", 20f);
			using Font body = new Font("Segoe UI", 12f);
			using Brush accent = new SolidBrush(HudArt.LAccent);
			using Brush text = new SolidBrush(HudArt.LText);
			using Brush sub = new SolidBrush(HudArt.LSub);
			g.DrawString("Starting the game" + new string('.', Environment.TickCount / 400 % 4), title, accent, x, y);
			if (_detail.Length > 0)
			{
				g.DrawString(_detail, body, text, new RectangleF(x + 2f, y + 46f, _card.Right - x - 24f, 26f));
			}
			g.DrawString("TABMP " + TABMP.ModInfo.Version + " - the game window opens in a moment", Theme.Small, sub, x + 2f, y + 82f);
		}

		/// <summary>A rusty gear of 10 teeth (when the game's own can't be read), turned by <paramref name="angle"/> degrees.</summary>
		private static void DrawGear(Graphics g, PointF c, float radius, float angle)
		{
			const int teeth = 10;
			PointF[] pts = new PointF[teeth * 4];
			for (int i = 0; i < teeth; i++)
			{
				double a0 = (angle + i * 360.0 / teeth) * Math.PI / 180.0;
				double step = 360.0 / teeth / 4.0 * Math.PI / 180.0;
				float inner = radius * 0.78f;
				pts[i * 4] = Point(c, inner, a0);
				pts[i * 4 + 1] = Point(c, radius, a0 + step * 0.6);
				pts[i * 4 + 2] = Point(c, radius, a0 + step * 2.0);
				pts[i * 4 + 3] = Point(c, inner, a0 + step * 2.6);
			}
			using GraphicsPath path = new GraphicsPath();
			path.AddPolygon(pts);
			path.AddEllipse(c.X - radius * 0.3f, c.Y - radius * 0.3f, radius * 0.6f, radius * 0.6f);
			path.FillMode = FillMode.Alternate;
			using Brush fill = new LinearGradientBrush(new RectangleF(c.X - radius, c.Y - radius, radius * 2f, radius * 2f), Color.FromArgb(150, 92, 52), Color.FromArgb(88, 52, 30), 60f);
			g.FillPath(fill, path);
			using Pen edge = new Pen(Color.FromArgb(48, 30, 18), 2f);
			g.DrawPath(edge, path);
		}

		private static PointF Point(PointF c, float r, double a)
		{
			return new PointF(c.X + r * (float)Math.Cos(a), c.Y + r * (float)Math.Sin(a));
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				_timer.Dispose();
				_back?.Dispose();
			}
			base.Dispose(disposing);
		}
	}
}
