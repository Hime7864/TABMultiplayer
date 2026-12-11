using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TABMP.Launcher.Ui;

/// <summary>
/// A piece of the launcher's game art that paints a border at any size. The seed (in <see cref="Draw"/>) is the
/// border's own number, so pieces that look alike don't match exactly: each card shows another stretch of the screen
/// and its own pipe joints, each copper button its own shade.
/// </summary>
internal abstract class SkinArt
{
	public abstract void Draw(DrawingContext dc, Rect r, int seed);

	/// <summary>A brush that paints the art over an element of <paramref name="size"/> exactly.</summary>
	public DrawingBrush Brush(Size size, int seed)
	{
		DrawingGroup g = new DrawingGroup();
		RenderOptions.SetBitmapScalingMode(g, BitmapScalingMode.HighQuality);
		using (DrawingContext dc = g.Open())
		{
			Draw(dc, new Rect(size), seed);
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

	/// <summary>A number from 0 to 1 for <paramref name="seed"/> and <paramref name="salt"/> (the same each time).</summary>
	public static double Rand(int seed, int salt)
	{
		uint h = unchecked((uint)seed * 2654435761u ^ (uint)salt * 40503u);
		h ^= h >> 15;
		h = unchecked(h * 2246822519u);
		h ^= h >> 13;
		h = unchecked(h * 3266489917u);
		h ^= h >> 16;
		return (h & 0xFFFFFF) / 16777216.0;
	}
}

/// <summary>
/// A piece of game art drawn in nine slices at a fixed scale: the corners as they are, the edges and the middle
/// stretched (or tiled, mirrored at each repeat so the seams don't show) to the size asked for. With variants (the
/// same art in other shades) each border picks one by its seed.
/// </summary>
internal sealed class SliceArt : SkinArt
{
	private readonly BitmapSource[][] _parts;

	/// <summary>The corners' size in source pixels.</summary>
	private readonly Thickness _slices;

	/// <summary>Device-independent pixels per source pixel.</summary>
	private readonly double _scale;

	private readonly bool _tile;

	public SliceArt(BitmapSource src, Thickness slices, double scale, bool tile, params BitmapSource[] variants)
	{
		_slices = slices;
		_scale = scale;
		_tile = tile;
		_parts = new BitmapSource[1 + variants.Length][];
		for (int v = 0; v < _parts.Length; v++)
		{
			_parts[v] = Cut(v == 0 ? src : variants[v - 1], slices);
		}
	}

	private static BitmapSource[] Cut(BitmapSource src, Thickness slices)
	{
		BitmapSource[] parts = new BitmapSource[9];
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
					parts[i * 3 + j] = part;
				}
			}
		}
		return parts;
	}

	/// <summary>Draws the art into <paramref name="r"/> (the corners shrink if it's smaller than two of them).</summary>
	public override void Draw(DrawingContext dc, Rect r, int seed)
	{
		BitmapSource[] parts = _parts[(int)(Rand(seed, 1) * _parts.Length)];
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
				BitmapSource part = parts[i * 3 + j];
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
}

/// <summary>
/// The cards: the HUD's resource panel - a brass pipe frame around a screen - without the repeats a tiled panel shows.
/// The screen is a stretch of the launcher's big screen texture (<see cref="ScreenTexture"/>) that each card picks by
/// its seed, with its own shade and a darker rim like the game's; the pipes are clean pieces of the frame stretched
/// along each side (a pipe looks the same all along), and the pipe joints are placed per card: one near the bottom
/// and top left corners as in the game's panel, a second on wide cards, one or two on the right pipe.
/// </summary>
internal sealed class PanelArt : SkinArt
{
	private const double S = 0.5;

	// the frame's layout in its source pixels (see GameSkin.PanelFrame): the top band, the middle, the bottom band
	private const int W = 661, H = 240, Band = 45, Side = 40, JointW = 26, PipeH = 28;

	/// <summary>The screen's inset from the frame's outside (source pixels): the screen is painted there, under the pipes.</summary>
	private const int ScreenL = 21, ScreenR = 18, ScreenT = 25, ScreenB = 25;

	private readonly BitmapSource _tl, _tr, _bl, _br, _top, _bottom, _left, _right, _jointTop, _jointBottom, _jointRight;

	private readonly BitmapSource _screen;

	/// <param name="frame">The panel's frame with its screen cut out (transparent).</param>
	/// <param name="screen">The screen texture (<see cref="ScreenTexture.Make"/>).</param>
	public PanelArt(BitmapSource frame, BitmapSource screen)
	{
		_screen = screen;
		_tl = Crop(frame, 0, 0, Side, Band);
		_tr = Crop(frame, W - Side, 0, Side, Band);
		_bl = Crop(frame, 0, H - Band, Side, Band);
		_br = Crop(frame, W - Side, H - Band, Side, Band);
		// clean stretches of pipe, between the joints
		_top = Crop(frame, 100, 0, 350, Band);
		_bottom = Crop(frame, 100, H - Band, 350, Band);
		_left = Crop(frame, 0, 140, Side, PipeH);
		_right = Crop(frame, W - Side, 140, Side, PipeH);
		// the joints: a coupling on the bottom pipe (and on the top one, the bottom flipped), one on the right pipe
		_jointTop = Crop(frame, 40, 0, JointW, Band);
		_jointBottom = Crop(frame, 40, H - Band, JointW, Band);
		_jointRight = Crop(frame, W - Side, 166, Side, PipeH);
	}

	private static BitmapSource Crop(BitmapSource src, int x, int y, int w, int h)
	{
		CroppedBitmap c = new CroppedBitmap(src, new Int32Rect(x, y, w, h));
		c.Freeze();
		return c;
	}

	public override void Draw(DrawingContext dc, Rect r, int seed)
	{
		double side = Math.Min(Side * S, r.Width / 2);
		double band = Math.Min(Band * S, r.Height / 2);
		Rect screen = new Rect(r.Left + ScreenL * S, r.Top + ScreenT * S, Math.Max(0, r.Width - (ScreenL + ScreenR) * S), Math.Max(0, r.Height - (ScreenT + ScreenB) * S));
		DrawScreen(dc, screen, seed);
		double midW = Math.Max(0, r.Width - 2 * side);
		double midH = Math.Max(0, r.Height - 2 * band);
		dc.DrawImage(_top, new Rect(r.Left + side, r.Top, midW, band));
		dc.DrawImage(_bottom, new Rect(r.Left + side, r.Bottom - band, midW, band));
		dc.DrawImage(_left, new Rect(r.Left, r.Top + band, side, midH));
		dc.DrawImage(_right, new Rect(r.Right - side, r.Top + band, side, midH));
		// the joints: where the game's panel has them, a little apart per card, more on bigger cards
		double jw = JointW * S;
		double span = midW - jw;
		if (span > 40)
		{
			Joint(dc, _jointBottom, r.Left + side + Rand(seed, 2) * Math.Min(span, 10), r.Bottom - band, jw, band);
			Joint(dc, _jointTop, r.Left + side + span * (0.03 + Rand(seed, 3) * 0.22), r.Top, jw, band);
			if (span > 260)
			{
				Joint(dc, _jointBottom, r.Left + side + span * (0.5 + Rand(seed, 4) * 0.45), r.Bottom - band, jw, band);
				Joint(dc, _jointTop, r.Left + side + span * (0.55 + Rand(seed, 5) * 0.42), r.Top, jw, band);
			}
		}
		double ph = PipeH * S;
		double vspan = midH - ph;
		if (vspan > 20)
		{
			Joint(dc, _jointRight, r.Right - side, r.Top + band + vspan * (0.7 + Rand(seed, 6) * 0.3), side, ph);
			if (vspan > 160)
			{
				Joint(dc, _jointRight, r.Right - side, r.Top + band + vspan * (0.08 + Rand(seed, 7) * 0.35), side, ph);
			}
		}
		dc.DrawImage(_tl, new Rect(r.Left, r.Top, side, band));
		dc.DrawImage(_tr, new Rect(r.Right - side, r.Top, side, band));
		dc.DrawImage(_bl, new Rect(r.Left, r.Bottom - band, side, band));
		dc.DrawImage(_br, new Rect(r.Right - side, r.Bottom - band, side, band));
	}

	private static void Joint(DrawingContext dc, BitmapSource joint, double x, double y, double w, double h)
	{
		dc.DrawImage(joint, new Rect(Math.Round(x), Math.Round(y), w, h));
	}

	/// <summary>The card's screen: its own stretch of the texture, its own shade, darker towards the pipes.</summary>
	private void DrawScreen(DrawingContext dc, Rect s, int seed)
	{
		if (s.Width < 1 || s.Height < 1)
		{
			return;
		}
		const double radius = 7;
		double tw = _screen.PixelWidth * S;
		double th = _screen.PixelHeight * S;
		double ox = Math.Round(Rand(seed, 8) * Math.Max(0, tw - s.Width));
		double oy = Math.Round(Rand(seed, 9) * Math.Max(0, th - s.Height));
		ImageBrush tex = new ImageBrush(_screen)
		{
			TileMode = TileMode.FlipXY,
			Stretch = Stretch.Fill,
			ViewportUnits = BrushMappingMode.Absolute,
			Viewport = new Rect(s.X - ox, s.Y - oy, tw, th)
		};
		tex.Freeze();
		dc.DrawRoundedRectangle(tex, null, s, radius, radius);
		// a shade of its own: a little darker, or a little greener
		double shade = Rand(seed, 10) * 2 - 1;
		SolidColorBrush tint = new SolidColorBrush(shade < 0 ? Color.FromArgb((byte)(-shade * 45), 0, 0, 0) : Color.FromArgb((byte)(shade * 24), 120, 140, 60));
		tint.Freeze();
		dc.DrawRoundedRectangle(tint, null, s, radius, radius);
		// darker towards the pipes, the light's centre a little off the middle
		Point c = new Point(0.35 + Rand(seed, 11) * 0.3, 0.38 + Rand(seed, 12) * 0.24);
		RadialGradientBrush rim = new RadialGradientBrush
		{
			Center = c,
			GradientOrigin = c,
			RadiusX = 0.8,
			RadiusY = 0.9
		};
		rim.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.5));
		rim.GradientStops.Add(new GradientStop(Color.FromArgb(130, 0, 0, 0), 1.0));
		rim.Freeze();
		dc.DrawRoundedRectangle(rim, null, s, radius, radius);
	}
}

/// <summary>
/// The HUD's screen (dark olive, green screen lines) made big enough that it never repeats in the launcher - tiling
/// the game's small piece of it showed the same smudges over and over. The piece is split in two: its lines (the
/// brightness of each of the 6 rows of a line, measured over the whole piece) and its grime (the piece blurred over
/// one line, which leaves no lines). The grime is laid out again in overlapping patches - each from a random place in
/// the piece, randomly flipped, a little lighter or darker - blended smoothly into each other (two patches overlap
/// half each way with weights that add up to one), then shaded with slow noise (large clouds and faint vertical
/// streaks, like the game's) and the lines put back at every 6th row, so they run on unbroken.
/// </summary>
internal static class ScreenTexture
{
	/// <summary>The rows of one screen line in the game's art (measured: the piece repeats every 6 rows).</summary>
	private const int Period = 6;

	private const int StepX = 150, StepY = 100;

	/// <summary>
	/// A <paramref name="width"/> x <paramref name="height"/> texture (premultiplied BGRA bytes, opaque) from
	/// <paramref name="piece"/> (the same kind of bytes of a <paramref name="pw"/> x <paramref name="ph"/> image, at least
	/// 300 x 200).
	/// </summary>
	public static byte[] Make(byte[] piece, int pw, int ph, int width, int height, int seed)
	{
		// the grime: each pixel the mean of the 6 rows around it (one whole line)
		float[] grime = new float[pw * ph * 3];
		for (int y = 0; y < ph; y++)
		{
			int y0 = Math.Max(0, Math.Min(ph - Period, y - Period / 2 + 1));
			for (int x = 0; x < pw; x++)
			{
				float b = 0, g = 0, r = 0;
				for (int k = 0; k < Period; k++)
				{
					int i = ((y0 + k) * pw + x) * 4;
					b += piece[i];
					g += piece[i + 1];
					r += piece[i + 2];
				}
				int o = (y * pw + x) * 3;
				grime[o] = b / Period;
				grime[o + 1] = g / Period;
				grime[o + 2] = r / Period;
			}
		}
		// the lines: each row of a line against the grime, per colour - over 4 lines only: the art's lines aren't
		// exactly 6 rows apart, and over the whole piece their rows drift apart and average out to nothing
		double[,] sum = new double[Period, 3];
		double[,] base0 = new double[Period, 3];
		for (int y = Period; y < Period * 5; y++)
		{
			for (int x = 0; x < pw; x++)
			{
				int i = (y * pw + x) * 4;
				int o = (y * pw + x) * 3;
				for (int c = 0; c < 3; c++)
				{
					sum[y % Period, c] += piece[i + c];
					base0[y % Period, c] += grime[o + c];
				}
			}
		}
		float[] line = new float[Period * 3];
		for (int k = 0; k < Period; k++)
		{
			for (int c = 0; c < 3; c++)
			{
				line[k * 3 + c] = (float)(base0[k, c] > 0 ? sum[k, c] / base0[k, c] : 1);
			}
		}
		// the patches' size: twice the step, so each pixel is in two of them each way
		int patchW = Math.Min(2 * StepX, pw), patchH = Math.Min(2 * StepY, ph);
		float[] wx = Window(2 * StepX), wy = Window(2 * StepY);
		byte[] px = new byte[width * height * 4];
		Parallel.For(0, height, y =>
		{
			int j0 = y / StepY;
			for (int x = 0; x < width; x++)
			{
				int i0 = x / StepX;
				float b = 0, g = 0, r = 0;
				for (int dj = -1; dj <= 0; dj++)
				{
					int pj = j0 + dj;
					int ly = y - pj * StepY;
					float wgtY = wy[ly];
					for (int di = -1; di <= 0; di++)
					{
						int pi = i0 + di;
						int lx = x - pi * StepX;
						float wgt = wgtY * wx[lx];
						if (wgt <= 0)
						{
							continue;
						}
						// the patch's place in the piece, its flips and its shade
						double h0 = SkinArt.Rand(seed, pi * 7919 + pj * 104729 + 1);
						double h1 = SkinArt.Rand(seed, pi * 7919 + pj * 104729 + 2);
						double h2 = SkinArt.Rand(seed, pi * 7919 + pj * 104729 + 3);
						int ox = (int)(h0 * (pw - patchW));
						int oy = (int)(h1 * (ph - patchH));
						int sx = lx * patchW / (2 * StepX);
						int sy = ly * patchH / (2 * StepY);
						if ((h2 * 4) % 2 >= 1)
						{
							sx = patchW - 1 - sx;
						}
						if (h2 >= 0.5)
						{
							sy = patchH - 1 - sy;
						}
						float gain = (float)(0.88 + 0.24 * SkinArt.Rand(seed, pi * 7919 + pj * 104729 + 4)) * wgt;
						int o = ((oy + sy) * pw + ox + sx) * 3;
						b += grime[o] * gain;
						g += grime[o + 1] * gain;
						r += grime[o + 2] * gain;
					}
				}
				// slow shading: large clouds, faint vertical streaks, a fine grain
				float clouds = Noise(x / 420f, y / 300f, seed + 11) * 0.65f + Noise(x / 140f, y / 110f, seed + 12) * 0.35f;
				float streaks = Noise(x / 22f, y / 240f, seed + 13);
				float grain = (float)SkinArt.Rand(seed + 14, y * 65537 + x);
				float shade = (0.84f + 0.3f * clouds + 0.1f * (streaks - 0.5f)) * (0.97f + 0.06f * grain);
				int k = (y % Period) * 3;
				int p = (y * width + x) * 4;
				px[p] = Byte(b * line[k] * shade);
				px[p + 1] = Byte(g * line[k + 1] * shade);
				px[p + 2] = Byte(r * line[k + 2] * shade);
				px[p + 3] = 255;
			}
		});
		return px;
	}

	/// <summary>sin² over <paramref name="n"/> pixels: two of them half a window apart add up to one.</summary>
	private static float[] Window(int n)
	{
		float[] w = new float[n];
		for (int i = 0; i < n; i++)
		{
			double s = Math.Sin(Math.PI * (i + 0.5) / n);
			w[i] = (float)(s * s);
		}
		return w;
	}

	private static byte Byte(float v)
	{
		return (byte)(v <= 0 ? 0 : v >= 255 ? 255 : v);
	}

	/// <summary>Smooth value noise from 0 to 1.</summary>
	private static float Noise(float x, float y, int seed)
	{
		int xi = (int)Math.Floor(x), yi = (int)Math.Floor(y);
		float fx = x - xi, fy = y - yi;
		fx = fx * fx * (3 - 2 * fx);
		fy = fy * fy * (3 - 2 * fy);
		float a = (float)SkinArt.Rand(seed, xi * 73856093 ^ yi * 19349663);
		float b = (float)SkinArt.Rand(seed, (xi + 1) * 73856093 ^ yi * 19349663);
		float c = (float)SkinArt.Rand(seed, xi * 73856093 ^ (yi + 1) * 19349663);
		float d = (float)SkinArt.Rand(seed, (xi + 1) * 73856093 ^ (yi + 1) * 19349663);
		return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
	}
}
