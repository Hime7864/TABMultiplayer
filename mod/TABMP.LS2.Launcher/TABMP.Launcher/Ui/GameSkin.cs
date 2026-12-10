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
/// A piece of game art drawn in nine slices at a fixed scale: the corners as they are, the edges and the middle
/// stretched (or tiled, mirrored at each repeat so the seams don't show) to the size asked for.
/// </summary>
internal sealed class SliceArt
{
	private readonly BitmapSource[] _parts = new BitmapSource[9];

	/// <summary>The corners' size in source pixels.</summary>
	private readonly Thickness _slices;

	/// <summary>Device-independent pixels per source pixel.</summary>
	private readonly double _scale;

	private readonly bool _tile;

	public SliceArt(BitmapSource src, Thickness slices, double scale, bool tile)
	{
		_slices = slices;
		_scale = scale;
		_tile = tile;
		int[] xs = { 0, (int)slices.Left, src.PixelWidth - (int)slices.Right, src.PixelWidth };
		int[] ys = { 0, (int)slices.Top, src.PixelHeight - (int)slices.Bottom, src.PixelHeight };
		for (int i = 0; i < 3; i++)
		{
			for (int j = 0; j < 3; j++)
			{
				int w = xs[j + 1] - xs[j];
				int h = ys[i + 1] - ys[i];
				if (w > 0 && h > 0)
				{
					CroppedBitmap part = new CroppedBitmap(src, new Int32Rect(xs[j], ys[i], w, h));
					part.Freeze();
					_parts[i * 3 + j] = part;
				}
			}
		}
	}

	/// <summary>Draws the art into <paramref name="r"/> (the corners shrink if it's smaller than two of them).</summary>
	public void Draw(DrawingContext dc, Rect r)
	{
		double l = Math.Round(Math.Min(_slices.Left * _scale, r.Width / 2));
		double rt = Math.Round(Math.Min(_slices.Right * _scale, r.Width / 2));
		double t = Math.Round(Math.Min(_slices.Top * _scale, r.Height / 2));
		double b = Math.Round(Math.Min(_slices.Bottom * _scale, r.Height / 2));
		double[] dx = { r.Left, r.Left + l, r.Right - rt, r.Right };
		double[] dy = { r.Top, r.Top + t, r.Bottom - b, r.Bottom };
		for (int i = 0; i < 3; i++)
		{
			for (int j = 0; j < 3; j++)
			{
				BitmapSource part = _parts[i * 3 + j];
				Rect dest = new Rect(dx[j], dy[i], Math.Max(0, dx[j + 1] - dx[j]), Math.Max(0, dy[i + 1] - dy[i]));
				if (part == null || dest.Width <= 0 || dest.Height <= 0)
				{
					continue;
				}
				if (!_tile || (i != 1 && j != 1))
				{
					dc.DrawImage(part, dest);
					continue;
				}
				// edges tile along their length only; the middle both ways
				double tw = j == 1 ? part.PixelWidth * _scale : dest.Width;
				double th = i == 1 ? part.PixelHeight * _scale : dest.Height;
				ImageBrush tiles = new ImageBrush(part)
				{
					TileMode = TileMode.FlipXY,
					ViewportUnits = BrushMappingMode.Absolute,
					Viewport = new Rect(dest.X, dest.Y, tw, th),
					Stretch = Stretch.Fill
				};
				tiles.Freeze();
				dc.DrawRectangle(tiles, null, dest);
			}
		}
	}

	/// <summary>A brush that paints the art over an element of <paramref name="size"/> exactly.</summary>
	public DrawingBrush Brush(Size size)
	{
		DrawingGroup g = new DrawingGroup();
		RenderOptions.SetBitmapScalingMode(g, BitmapScalingMode.HighQuality);
		using (DrawingContext dc = g.Open())
		{
			Draw(dc, new Rect(size));
		}
		DrawingBrush brush = new DrawingBrush(g)
		{
			Stretch = Stretch.Fill,
			ViewboxUnits = BrushMappingMode.Absolute,
			Viewbox = new Rect(size)
		};
		brush.Freeze();
		return brush;
	}
}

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

	private static readonly Dictionary<string, SliceArt> _art = new Dictionary<string, SliceArt>(StringComparer.Ordinal);

	private static string _dir;

	private static ResourceDictionary _res;

	/// <summary>How much smaller than the game's 4K art the window's frame is drawn (it fits a window of about 1100 x 700).</summary>
	public const double FrameScale = 0.33;

	/// <summary>The nine-slice art called <paramref name="key"/>, or null (no such art, or the game's art couldn't be read).</summary>
	public static SliceArt Get(string key)
	{
		return key != null && _art.TryGetValue(key, out SliceArt a) ? a : null;
	}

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

		// The window: the HUD's screen (dark olive with green screen lines) tiled behind everything, the pipe frame
		// around it (the frame's lever tip and the empty space at its right cropped off).
		BitmapSource screen = Source(bar, new SD.Rectangle(1400, 260, 600, 280), 0.62f);
		r["WindowBrush"] = Tiles(screen, 0.5);
		_art["Frame"] = new SliceArt(Source(frame, new SD.Rectangle(20, 10, 2870, 1804)), new Thickness(580, 570, 350, 280), FrameScale, tile: false);

		// The navigation rail: a dark copper plate; its edge a brass pipe from the frame (its brass section).
		r["RailBrush"] = Stretched(Source(copper, new SD.Rectangle(48, 48, 504, 214), 0.42f));
		r["RailPipeBrush"] = Stretched(Source(frame, new SD.Rectangle(2779, 300, 46, 200)));

		// Cards: the bottom bar's resource panel (brass frame, screen lines inside), its top band the bottom one flipped.
		_art["Card"] = new SliceArt(PanelFrame(bar), new Thickness(60, 45, 60, 45), 0.5, tile: true);
		r["CardRadius"] = new CornerRadius(0);
		r["CardBorderBrush"] = Brushes.Transparent;

		// Copper buttons, green glass bars and tracks.
		BitmapSource copperSrc = Source(copper);
		_art["Copper"] = new SliceArt(copperSrc, new Thickness(62, 62, 62, 62), 0.2, tile: false);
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

	/// <summary>The resource panel's frame (see TABMP.MP.HudArt.PanelFrame) as nine-slice art: 660 x 240, corners 60 x 45.</summary>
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
		}
		return Source(b);
	}

	/// <summary>
	/// A frozen WPF copy (premultiplied BGRA, 96 dpi: one pixel per unit) of <paramref name="crop"/> of a System.Drawing
	/// bitmap (all of it if null), its colours times <paramref name="light"/> and <paramref name="tint"/>.
	/// </summary>
	internal static BitmapSource Source(SD.Bitmap bmp, SD.Rectangle? crop = null, float light = 1f, SD.Color? tint = null)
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
		SliceArt art = GameSkin.Get(GetArt(b));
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
		b.Background = art.Brush(size);
	}
}
