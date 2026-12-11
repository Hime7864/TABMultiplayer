using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TABMP.Game;
using SD = System.Drawing;
using SDI = System.Drawing.Imaging;

namespace TABMP.Launcher.Ui;

/// <summary>
/// The launcher's look made from the game's own art, read from the player's install with <see cref="GameArt"/> (nothing
/// of the game ships with the mod): the window's pipe frame, the HUD's screen-line panels, the copper buttons, the
/// green glass bars, the check mark. It is a resource dictionary laid over Styles.xaml (whose flat look stays when the
/// art can't be read: no game folder, a build whose atlases differ) and the nine-slice art the
/// <see cref="Skin.ArtProperty"/> borders paint themselves with.
/// </summary>
internal static class GameSkin
{
	/// <summary>The art changed (another game folder): the skinned borders repaint.</summary>
	public static event Action Changed;

	private static readonly Dictionary<string, SkinArt> _art = new Dictionary<string, SkinArt>(StringComparer.Ordinal);

	private static string _dir;

	private static ResourceDictionary _res;

	/// <summary>How much smaller than the game's 4K art the window's frame is drawn (it fits a window of about 1100 x 700).</summary>
	public const double FrameScale = 0.33;

	/// <summary>The art called <paramref name="key"/>, or null (no such art, or the game's art couldn't be read).</summary>
	public static SkinArt Get(string key)
	{
		return key != null && _art.TryGetValue(key, out SkinArt a) ? a : null;
	}

	/// <summary>The screen texture's size in pixels (drawn at half size: about a maximised 1280 x 840 window).</summary>
	private const int TexW = 2560, TexH = 1680;

	/// <summary>Skins the launcher with the art of the game in <paramref name="gameDir"/> (again only if the folder changed).</summary>
	public static void Apply(string gameDir)
	{
		if (string.Equals(gameDir, _dir, StringComparison.OrdinalIgnoreCase))
		{
			return;
		}
		_dir = gameDir;
		_art.Clear();
		ResourceDictionary res = null;
		if (!string.IsNullOrEmpty(gameDir) && Directory.Exists(gameDir))
		{
			GameArt.GameDir = gameDir;
			GameArt.Reset();
			try
			{
				res = Build();
			}
			catch (Exception ex)
			{
				LauncherLog.Warn("The game's art couldn't be used for the launcher's look: " + ex.Message);
				_art.Clear();
				res = null;
			}
			if (res == null)
			{
				LauncherLog.Info("The launcher uses its plain look: the game's interface art wasn't found in " + gameDir);
			}
		}
		Collection<ResourceDictionary> merged = Application.Current.Resources.MergedDictionaries;
		if (_res != null)
		{
			merged.Remove(_res);
		}
		_res = res;
		if (res != null)
		{
			merged.Add(res);
		}
		Changed?.Invoke();
	}

	/// <summary>The skin's resources (null if the art the look is built on is missing).</summary>
	private static ResourceDictionary Build()
	{
		SD.Bitmap bar = GameArt.Sprite("Interface", "GUIBackgroundControls");
		SD.Bitmap frame = GameArt.Sprite("Interface", "WindowBigFrame");
		SD.Bitmap copper = GameArt.Sprite("Interface", "ButtonRectangularSmall");
		SD.Bitmap glass = GameArt.Sprite("Interface", "ButtonBarBackground");
		if (bar == null || frame == null || copper == null || glass == null)
		{
			return null;
		}
		ResourceDictionary r = new ResourceDictionary();

		// The screen (dark olive with green screen lines) made big from a piece of the HUD's (ScreenTexture): behind
		// everything at 62% light, and in the cards. The pipe frame goes around the window (the frame's lever tip and the
		// empty space at its right cropped off).
		const int pw = 600, ph = 280;
		byte[] tex = ScreenTexture.Make(Pixels(bar, new SD.Rectangle(1400, 260, pw, ph)), pw, ph, TexW, TexH, 7);
		r["WindowBrush"] = Tiles(Bitmap(tex, TexW, TexH, 0.62f), 0.5);
		BitmapSource cardScreen = Bitmap(tex, TexW, TexH, 1f);
		_art["Frame"] = new SliceArt(Source(frame, new SD.Rectangle(20, 10, 2870, 1804)), new Thickness(580, 570, 350, 280), FrameScale, tile: false);

		// The navigation rail: a dark copper plate; its edge a brass pipe from the frame (its brass section).
		r["RailBrush"] = Stretched(Source(copper, new SD.Rectangle(48, 48, 504, 214), 0.42f));
		r["RailPipeBrush"] = Stretched(Source(frame, new SD.Rectangle(2779, 300, 46, 200)));

		// Cards: the bottom bar's resource panel (brass pipes around a screen), each with its own screen and joints.
		_art["Card"] = new PanelArt(PanelFrame(bar), cardScreen);
		r["CardRadius"] = new CornerRadius(0);
		r["CardBorderBrush"] = Brushes.Transparent;

		// Copper buttons (in three shades, so a row of them isn't all alike), green glass bars and tracks.
		BitmapSource copperSrc = Source(copper);
		_art["Copper"] = new SliceArt(copperSrc, new Thickness(62, 62, 62, 62), 0.2, tile: false,
			Source(copper, null, 0.9f, SD.Color.FromArgb(255, 255, 232, 210)),
			Source(copper, null, 1.06f, SD.Color.FromArgb(255, 255, 246, 236)));
		BitmapSource glassSrc = Source(glass);
		_art["Glass"] = new SliceArt(glassSrc, new Thickness(70, 45, 70, 45), 0.2, tile: false);
		_art["Track"] = new SliceArt(glassSrc, new Thickness(70, 45, 70, 45), 0.06, tile: false);
		r["PrimaryFill"] = Brushes.Transparent;
		r["PrimaryEdge"] = Brushes.Transparent;
		r["PrimaryText"] = Fx.Brush(0xFFF8EED2);
		r["SegmentFill"] = Brushes.Transparent;
		r["TrackFill"] = Brushes.Transparent;
		r["NavSelFill"] = Brushes.Transparent;

		SD.Bitmap square = GameArt.Sprite("Interface", "ButtonSquareSmall");
		if (square != null)
		{
			r["IconButtonFill"] = Stretched(Source(square));
			r["IconButtonEdge"] = Brushes.Transparent;
			r["NavIconFill"] = Stretched(Source(square, null, 0.8f));
		}
		SD.Bitmap round = GameArt.Sprite("Interface", "ButtonRoundBig");
		if (round != null)
		{
			r["RoundButtonFill"] = Stretched(Source(round));
		}
		SD.Bitmap check = GameArt.Sprite("Interface", "CheckMark");
		if (check != null)
		{
			ImageBrush mask = new ImageBrush(Source(check)) { Stretch = Stretch.Uniform };
			mask.Freeze();
			r["CheckMarkMask"] = mask;
		}
		SD.Bitmap combo = GameArt.Sprite("Interface", "ComboBox");
		if (combo != null)
		{
			r["ComboArrow"] = Source(combo);
			r["ComboChevronBrush"] = Brushes.Transparent;
		}
		SD.Bitmap ornament = GameArt.Sprite("Interface", "OrnamentVictorianA");
		if (ornament != null)
		{
			r["Ornament"] = Source(ornament, null, 1f, SD.Color.FromArgb(255, 214, 176, 96));
		}
		return r;
	}

	/// <summary>
	/// The resource panel's frame (see TABMP.MP.HudArt.PanelFrame) for <see cref="PanelArt"/>: 661 x 240, its top band
	/// the bottom one flipped, the screen inside cut out (transparent: each card paints its own under the pipes).
	/// </summary>
	private static BitmapSource PanelFrame(SD.Bitmap bar)
	{
		const int x0 = 3179, x1 = 3840, band = 45, mid = 150;
		using SD.Bitmap b = new SD.Bitmap(x1 - x0, band * 2 + mid, SDI.PixelFormat.Format32bppArgb);
		using (SD.Graphics g = SD.Graphics.FromImage(b))
		{
			g.InterpolationMode = SD.Drawing2D.InterpolationMode.NearestNeighbor;
			g.PixelOffsetMode = SD.Drawing2D.PixelOffsetMode.Half;
			SD.Rectangle bottom = new SD.Rectangle(x0, 548, x1 - x0, band);
			g.DrawImage(bar, new SD.Rectangle(0, band + mid, x1 - x0, band), bottom, SD.GraphicsUnit.Pixel);
			g.DrawImage(bar, new SD.Rectangle(0, band, x1 - x0, mid), new SD.Rectangle(x0, 320, x1 - x0, mid), SD.GraphicsUnit.Pixel);
			// the top band is the bottom one upside down
			g.DrawImage(bar, new SD.Point[] { new SD.Point(0, band), new SD.Point(x1 - x0, band), new SD.Point(0, 0) }, bottom, SD.GraphicsUnit.Pixel);
			// the screen (x 21-642, y 25-214, rounded like the art's corners) cut out
			g.CompositingMode = SD.Drawing2D.CompositingMode.SourceCopy;
			g.SmoothingMode = SD.Drawing2D.SmoothingMode.AntiAlias;
			using SD.Drawing2D.GraphicsPath hole = new SD.Drawing2D.GraphicsPath();
			const int hx = 21, hy = 25, hw = 622, hh = 190, d = 28;
			hole.AddArc(hx, hy, d, d, 180, 90);
			hole.AddArc(hx + hw - d, hy, d, d, 270, 90);
			hole.AddArc(hx + hw - d, hy + hh - d, d, d, 0, 90);
			hole.AddArc(hx, hy + hh - d, d, d, 90, 90);
			hole.CloseFigure();
			using SD.SolidBrush clear = new SD.SolidBrush(SD.Color.Transparent);
			g.FillPath(clear, hole);
		}
		return Source(b);
	}

	/// <summary>The premultiplied BGRA bytes of <paramref name="crop"/> of a System.Drawing bitmap (all of it if null).</summary>
	private static byte[] Pixels(SD.Bitmap bmp, SD.Rectangle? crop = null)
	{
		SD.Rectangle rect = crop ?? new SD.Rectangle(0, 0, bmp.Width, bmp.Height);
		SDI.BitmapData data = bmp.LockBits(rect, SDI.ImageLockMode.ReadOnly, SDI.PixelFormat.Format32bppPArgb);
		byte[] px = new byte[rect.Width * rect.Height * 4];
		try
		{
			for (int y = 0; y < rect.Height; y++)
			{
				Marshal.Copy(data.Scan0 + y * data.Stride, px, y * rect.Width * 4, rect.Width * 4);
			}
		}
		finally
		{
			bmp.UnlockBits(data);
		}
		return px;
	}

	/// <summary>A frozen WPF bitmap of premultiplied BGRA bytes, its colours times <paramref name="light"/> (a copy then).</summary>
	private static BitmapSource Bitmap(byte[] px, int w, int h, float light)
	{
		if (light != 1f)
		{
			byte[] dim = new byte[px.Length];
			for (int i = 0; i < px.Length; i += 4)
			{
				dim[i] = (byte)(px[i] * light);
				dim[i + 1] = (byte)(px[i + 1] * light);
				dim[i + 2] = (byte)(px[i + 2] * light);
				dim[i + 3] = px[i + 3];
			}
			px = dim;
		}
		BitmapSource s = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, px, w * 4);
		s.Freeze();
		return s;
	}

	/// <summary>
	/// A frozen WPF copy (premultiplied BGRA, 96 dpi: one pixel per unit) of <paramref name="crop"/> of a System.Drawing
	/// bitmap (all of it if null), its colours times <paramref name="light"/> and <paramref name="tint"/>.
	/// </summary>
	internal static BitmapSource Source(SD.Bitmap bmp, SD.Rectangle? crop = null, float light = 1f, SD.Color? tint = null)
	{
		SD.Rectangle rect = crop ?? new SD.Rectangle(0, 0, bmp.Width, bmp.Height);
		byte[] px = Pixels(bmp, crop);
		if (light != 1f || tint.HasValue)
		{
			SD.Color c = tint ?? SD.Color.White;
			float fb = light * c.B / 255f;
			float fg = light * c.G / 255f;
			float fr = light * c.R / 255f;
			for (int i = 0; i < px.Length; i += 4)
			{
				px[i] = (byte)(px[i] * fb);
				px[i + 1] = (byte)(px[i + 1] * fg);
				px[i + 2] = (byte)(px[i + 2] * fr);
			}
		}
		BitmapSource s = BitmapSource.Create(rect.Width, rect.Height, 96, 96, PixelFormats.Pbgra32, null, px, rect.Width * 4);
		s.Freeze();
		return s;
	}

	private static ImageBrush Stretched(BitmapSource s)
	{
		ImageBrush b = new ImageBrush(s) { Stretch = Stretch.Fill };
		RenderOptions.SetBitmapScalingMode(b, BitmapScalingMode.HighQuality);
		b.Freeze();
		return b;
	}

	/// <summary>The image repeated at <paramref name="scale"/>, mirrored at each repeat so the seams don't show.</summary>
	private static ImageBrush Tiles(BitmapSource s, double scale)
	{
		ImageBrush b = new ImageBrush(s)
		{
			TileMode = TileMode.FlipXY,
			Stretch = Stretch.Fill,
			ViewportUnits = BrushMappingMode.Absolute,
			Viewport = new Rect(0, 0, s.PixelWidth * scale, s.PixelHeight * scale)
		};
		b.Freeze();
		return b;
	}
}

/// <summary>
/// <c>Skin.Art</c> on a Border: it paints its background with that piece of the game's art (<see cref="GameSkin.Get"/>),
/// redrawn at each size; without the art its own background stays.
/// </summary>
internal static class Skin
{
	public static readonly DependencyProperty ArtProperty = DependencyProperty.RegisterAttached("Art", typeof(string), typeof(Skin), new PropertyMetadata(null, OnArtChanged));

	public static string GetArt(DependencyObject o) => (string)o.GetValue(ArtProperty);

	public static void SetArt(DependencyObject o, string v) => o.SetValue(ArtProperty, v);

	/// <summary>The border's own background (its local value) while the art paints it.</summary>
	private static readonly DependencyProperty OwnBackgroundProperty = DependencyProperty.RegisterAttached("OwnBackground", typeof(OwnValue), typeof(Skin), new PropertyMetadata(null));

	private sealed class OwnValue
	{
		public object Value;
	}

	private static readonly List<WeakReference<Border>> _borders = new List<WeakReference<Border>>();

	/// <summary>Each border's own number (<see cref="SkinArt.Draw"/>'s seed), the same at every size.</summary>
	private static readonly DependencyProperty SeedProperty = DependencyProperty.RegisterAttached("Seed", typeof(int), typeof(Skin), new PropertyMetadata(0));

	private static readonly Random _seeds = new Random();

	static Skin()
	{
		GameSkin.Changed += delegate
		{
			_borders.RemoveAll(w => !w.TryGetTarget(out _));
			foreach (WeakReference<Border> w in _borders.ToArray())
			{
				if (w.TryGetTarget(out Border b))
				{
					Paint(b);
				}
			}
		};
	}

	private static void OnArtChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
	{
		if (!(d is Border b))
		{
			return;
		}
		if (e.OldValue == null)
		{
			b.SizeChanged += delegate
			{
				Paint(b);
			};
			if (_borders.Count >= 256)
			{
				_borders.RemoveAll(w => !w.TryGetTarget(out _));
			}
			_borders.Add(new WeakReference<Border>(b));
		}
		Paint(b);
	}

	private static void Paint(Border b)
	{
		SkinArt art = GameSkin.Get(GetArt(b));
		OwnValue own = (OwnValue)b.GetValue(OwnBackgroundProperty);
		if (art == null)
		{
			if (own != null)
			{
				b.ClearValue(OwnBackgroundProperty);
				if (own.Value == DependencyProperty.UnsetValue || own.Value is Expression)
				{
					b.ClearValue(Border.BackgroundProperty);
				}
				else
				{
					b.Background = (Brush)own.Value;
				}
			}
			return;
		}
		Size size = b.RenderSize;
		if (size.Width < 1 || size.Height < 1)
		{
			return;
		}
		if (own == null)
		{
			b.SetValue(OwnBackgroundProperty, new OwnValue { Value = b.ReadLocalValue(Border.BackgroundProperty) });
		}
		int seed = (int)b.GetValue(SeedProperty);
		if (seed == 0)
		{
			seed = _seeds.Next(1, int.MaxValue);
			b.SetValue(SeedProperty, seed);
		}
		b.Background = art.Brush(size, seed);
	}
}
