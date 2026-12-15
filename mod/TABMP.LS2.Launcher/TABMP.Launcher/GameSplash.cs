using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;
using TABMP.MP;

namespace TABMP.Launcher;

/// <summary>
/// The starting window, shown from the moment the launcher closes until the game draws its first frame (the game's
/// own window takes several seconds to appear). It shares the railway illustration with the in-game cover.
/// It runs on its own thread (the main thread runs the game) and closes when the game signals its first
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

		private readonly EventWaitHandle _shown;
		private readonly int _until;
		private readonly System.Windows.Forms.Timer _timer;
		private readonly Bitmap _back, _steam, _train;
		private readonly RectangleF _area;
		private readonly System.Drawing.Imaging.ImageAttributes _fade = new System.Drawing.Imaging.ImageAttributes();
		private readonly System.Drawing.Imaging.ColorMatrix _alpha = new System.Drawing.Imaging.ColorMatrix();
		private int _gameSeenAt;

		public SplashForm(string detail, EventWaitHandle shown, int maxMs)
		{
			_shown = shown;
			_until = Environment.TickCount + maxMs;
			FormBorderStyle = FormBorderStyle.None;
			StartPosition = FormStartPosition.CenterScreen;
			ShowInTaskbar = true;
			Text = "They Are Billions - starting";
			ClientSize = new Size(W, H);
			BackColor = Color.FromArgb(10, 20, 28);
			DoubleBuffered = true;
			_back = DepartureArt.Landscape(W, H);
			using (var caption = DepartureArt.Caption(W, H, "TABMP   /   " + ModInfo.Version,
				"Starting the game", detail ?? "", 0, 0, false, false, false, splash: true))
			using (Graphics g = Graphics.FromImage(_back))
			{
				g.DrawImageUnscaled(caption, 0, H - caption.Height);
			}
			_train = DepartureArt.Train();
			_steam = DepartureArt.Steam();
			_area = DepartureArt.TrainArea(W, H, 0);
			_timer = new System.Windows.Forms.Timer { Interval = 33 };
			_timer.Tick += delegate
			{
				if (_shown.WaitOne(0) || Environment.TickCount - _until > 0 || GameWindowUp())
				{
					_timer.Stop();
					Close();
					return;
				}
				Invalidate(new Rectangle(0, H / 3, W / 2, H / 3));
			};
			_timer.Start();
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
			g.InterpolationMode = InterpolationMode.HighQualityBicubic;
			g.DrawImageUnscaled(_back, 0, 0);
			double t = unchecked((uint)Environment.TickCount) / 2900.0;
			for (int i = 0; i < 7; i++)
			{
				float age = (float)((t + i / 7.0) % 1);
				var cloud = DepartureArt.SteamArea(_area, age);
				_alpha.Matrix33 = .88f * (1 - age);
				_fade.SetColorMatrix(_alpha);
				g.DrawImage(_steam, Rectangle.Round(cloud), 0, 0, _steam.Width, _steam.Height, GraphicsUnit.Pixel, _fade);
			}
			g.DrawImage(_train, _area);
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				_timer.Dispose();
				_back.Dispose();
				_train.Dispose();
				_steam.Dispose();
				_fade.Dispose();
			}
			base.Dispose(disposing);
		}
	}
}
