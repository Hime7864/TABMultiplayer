using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace TABMP.MP;

/// <summary>Artwork shared by the starting window and the game. No engine or game assets needed.
/// The landscape is painted once per size. Only the engine, its steam and the indicator move.</summary>
public static class DepartureArt
{
	public const float Rail = 0.582f;
	public const float Gauge = 0.864f;
	public const float CaptionTop = 0.65f;
	private const float Height = 900f;
	private static readonly Color Ink = Rgb(0x0a141c);
	private static readonly Color Gold = Rgb(0xffc676);
	private static readonly Color Ivory = Rgb(0xfff0d6);
	private static readonly Color Mist = Rgb(0xbcc9cc);
	private static Color Rgb(int rgb) => Color.FromArgb(unchecked((int)0xff000000) | rgb);

	private static Graphics Canvas(Bitmap image, float scale = 1f)
	{
		Graphics g = Graphics.FromImage(image);
		g.SmoothingMode = SmoothingMode.AntiAlias;
		g.InterpolationMode = InterpolationMode.HighQualityBicubic;
		g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
		g.ScaleTransform(scale, scale);
		return g;
	}

	private static void Glow(Graphics g, float x, float y, float rx, float ry, Color c)
	{
		using GraphicsPath path = new GraphicsPath();
		path.AddEllipse(x - rx, y - ry, rx * 2, ry * 2);
		using PathGradientBrush b = new PathGradientBrush(path) { CenterColor = c, SurroundColors = new[] { Color.FromArgb(0, c) } };
		g.FillPath(b, path);
	}

	private static void Polygon(Graphics g, Brush b, params float[] xy)
	{
		PointF[] v = new PointF[xy.Length / 2];
		for (int i = 0; i < v.Length; i++) v[i] = new PointF(xy[i * 2], xy[i * 2 + 1]);
		g.FillPolygon(b, v);
	}

	public static Bitmap Landscape(int width, int height)
	{
		Bitmap image = new Bitmap(width, height, PixelFormat.Format32bppArgb);
		float scale = height / Height, w = width / scale;
		using (Graphics g = Canvas(image, scale))
		{
			var rng = new Random(3825);
			g.Clear(Ink);
			using var sky = new LinearGradientBrush(new PointF(0, -1), new PointF(0, 901), Ink, Gold)
			{
				InterpolationColors = new ColorBlend
				{
					Positions = new[] { 0f, .18f, .31f, .41f, .5f, .63f, .74f, 1f },
					Colors = new[] { Rgb(0x0e2131), Rgb(0x354d5a), Rgb(0x976e68), Rgb(0xf79a61), Rgb(0xffd28b), Rgb(0xf29a5f), Ink, Ink }
				}
			};
			g.FillRectangle(sky, -1, -1, w + 2, 902);
			float sun = w * .786f;
			Glow(g, sun, 372, w * .44f, 290, Color.FromArgb(165, 255, 151, 73));
			Glow(g, sun, 372, 180, 175, Color.FromArgb(175, 255, 210, 115));
			using var disk = new SolidBrush(Rgb(0xffecb1));
			g.FillEllipse(disk, sun - 71, 301, 142, 142);
			using var veil = new SolidBrush(Ink);
			for (int i = 0; i < 150; i++)
			{
				float x = (float)rng.NextDouble() * w, y = rng.Next(10, 230);
				veil.Color = Color.FromArgb(rng.Next(20, 135), Ivory);
				float d = (i % 13 == 0) ? 2.1f : 1.1f;
				g.FillEllipse(veil, x, y, d, d);
			}
			// Torn banks of cloud, with a thin sunlit lower edge.
			for (int i = 0; i < 48; i++)
			{
				float x = rng.Next((int)w + 200) - 200, y = rng.Next(98, 411), size = rng.Next(40, 340);
				veil.Color = Color.FromArgb(rng.Next(12, 43), y < 320 ? Ink : Rgb(0xb64e3d));
				using var bank = new GraphicsPath();
				bank.AddBezier(x, y, x + size * .54f, y - 4, x + size * .49f, y - rng.Next(9, 49), x + size * .67f, y - 9);
				bank.AddBezier(x + size * .67f, y - 9, x + size * .78f, y - 14, x + size * .9f, y, x + size, y + 1);
				bank.CloseFigure();
				g.FillPath(veil, bank);
				veil.Color = Color.FromArgb(y < 240 ? 15 : 66, Gold);
				g.FillEllipse(veil, x + size * .22f, y, size * .86f, 1.8f);
			}
			using var wing = new Pen(Color.FromArgb(185, Ink), 1.6f);
			for (int i = 0; i < 9; i++)
			{
				float x = sun + i * 19 - 62, y = 268 + rng.Next(-21, 23) + i * 3, a = rng.Next(4, 12);
				g.DrawBezier(wing, x - a, y - a / 2, x - 1, y - a / 3, x - 2, y, x, y);
				g.DrawBezier(wing, x, y, x + 2, y - 2, x + 2, y - a / 2, x + a, y - a * .6f);
			}
			Ridge(g, rng, w, 410, 66, 0x995953, 0);
			Ridge(g, rng, w, 447, 74, 0x72474a, 12);
			Glow(g, sun, 458, w * .58f, 120, Color.FromArgb(170, 255, 199, 118));
			Ridge(g, rng, w, 480, 100, 0x453641, 23);
			Glow(g, w * .49f, 517, w * .57f, 116, Color.FromArgb(130, 253, 156, 93));
			City(g, rng, w);
			Ridge(g, rng, w, 513, 84, 0x222733, 36);
			Glow(g, w * .53f, 574, w * .4f, 112, Color.FromArgb(155, 217, 118, 75));
			Viaduct(g, w);
			Ridge(g, rng, w, 621, 106, 0x101d26, 66);
			using var dark = new SolidBrush(Ink);
			for (int side = 0; side < 2; side++)
			{
				for (int i = 0; i < 22; i++)
				{
					float x = (float)rng.NextDouble() * w * .19f;
					Pine(g, rng, dark, side == 0 ? x : w - x, 624 + rng.Next(36), (float)Math.Exp(-x * 10 / w) * rng.Next(200, 401));
				}
			}
			using var fade = new LinearGradientBrush(new PointF(0, 536), new PointF(0, 645), Color.FromArgb(0, Ink), Ink);
			g.FillRectangle(fade, -1, 536, w + 2, 108);
			g.FillRectangle(dark, -1, 644, w + 2, 258);
			Glow(g, w / 2, 695, w * .54f, 225, Color.FromArgb(120, 27, 51, 60));
		}
		Grain(image);
		using Bitmap logo = HudArt.Logo();
		if (logo != null)
		{
			using Graphics g = Canvas(image);
			float lw = Math.Min(height * .617f, width * .48f), lh = lw * logo.Height / logo.Width;
			float top = height * .218f - lh * .5f;
			Glow(g, width * .5f, top + lh * .64f, lw * .68f, lh * .78f, Color.FromArgb(174, Ink));
			g.DrawImage(logo, (width - lw) * .5f, top, lw, lh);
		}
		return image;
	}

	// A small amount of paper grain breaks up banding on the long dusk gradient.
	private static void Grain(Bitmap image)
	{
		int w = image.Width, h = image.Height;
		BitmapData data = image.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
		try
		{
			byte[] row = new byte[w * 4];
			uint n = 7123;
			for (int y = 0; y < h; y++)
			{
				IntPtr p = data.Scan0 + y * data.Stride;
				Marshal.Copy(p, row, 0, row.Length);
				for (int x = 0; x < row.Length; x += 4)
				{
					n = unchecked(n * 1664525 + 1013904223);
					int v = (int)(n >> 28) - 7;
					if (y * 3 > h * 2) v /= 3;
					for (int c = x; c < x + 3; c++) row[c] = (byte)Math.Min(255, Math.Max(0, row[c] + v));
				}
				Marshal.Copy(row, 0, p, row.Length);
			}
		}
		finally { image.UnlockBits(data); }
	}

	private static void Ridge(Graphics g, Random rng, float w, float y, float depth, int color, int trees)
	{
		using var b = new SolidBrush(Rgb(color));
		var ridge = new PointF[(int)(w / 6) + 4];
		float n = 0;
		for (int i = 0; i < ridge.Length - 2; i++)
		{
			float x = i * 6, u = x / w;
			n = n * .89f + rng.Next(-5, 6);
			float top = y + n + depth * (float)(.9 - Math.Abs(2 * u - 1) + .18 * Math.Sin(17 * u + y) + .21 * Math.Sin(31 * u + y * .44));
			ridge[i] = new PointF(x, top);
			if (trees != 0) Pine(g, rng, b, x, top + 4, rng.Next(7, trees));
		}
		ridge[ridge.Length - 2] = new PointF(w + 6, 780);
		ridge[ridge.Length - 1] = new PointF(0, 780);
		g.FillPolygon(b, ridge);
	}

	private static void Pine(Graphics g, Random rng, Brush b, float x, float y, float h)
	{
		if (h < 35) { Polygon(g, b, x - h * .18f, y, x, y - h, x + h * .18f, y); return; }
		g.FillRectangle(b, x - h * .012f, y - h * .76f, h * .024f, h * .79f);
		int tiers = h > 90 ? 16 : 5;
		for (int j = 0; j < tiers; j++)
		{
			float t = (float)j / tiers, yy = y - h + t * h * .77f, r = (.04f + .15f * t) * h;
			Polygon(g, b, x, yy, x + r * rng.Next(6, 12) / 10, yy + h * .18f, x, yy + h * .14f, x - r * rng.Next(6, 12) / 10, yy + h * .19f);
		}
	}

	private static void City(Graphics g, Random rng, float w)
	{
		GraphicsState state = g.Save();
		g.TranslateTransform(w * .175f, 502);
		float scale = Math.Min(w / 1450, 1.2f);
		g.ScaleTransform(scale, scale);
		using var brick = new SolidBrush(Rgb(0x302935));
		using var window = new SolidBrush(Gold);
		using var wire = new Pen(brick, 2);
		using var smoke = new SolidBrush(Color.FromArgb(32, Ink));
		foreach (int x in new[] { -132, -102, -45, 84, 151 })
		{
			int y = -rng.Next(120, 207);
			for (int j = 0; j < 40; j++)
			{
				float r = j * .85f + 7;
				g.FillEllipse(smoke, x - r - j * 4, y - j * 1.95f - r + rng.Next(-6, 6), r * 2.9f, r * 1.75f);
			}
			Polygon(g, brick, x - 12, 0, x - 6, y, x + 6, y, x + 11, 0);
			g.FillRectangle(brick, x - 9, y, 18, 6);
			g.FillRectangle(brick, x - 8, y + 17, 16, 4);
		}
		g.FillRectangle(brick, -13, -171, 54, 158);
		g.FillEllipse(brick, -16, -198, 60, 58);
		g.FillRectangle(brick, -20, -172, 68, 6);
		Polygon(g, brick, 6, -190, 14, -240, 22, -190);
		g.DrawLine(wire, 14, -211, 14, -264);
		Polygon(g, brick, 14, -263, -18, -255, 14, -250);
		g.FillEllipse(window, 1, -154, 26, 26);
		g.DrawLine(wire, 14, -152, 14, -141);
		g.DrawLine(wire, 14, -141, 21, -138);
		for (int x = -212; x < 260;)
		{
			int h = rng.Next(40, 122), size = rng.Next(26, 64);
			g.FillRectangle(brick, x, -h, size, h + 30);
			if (rng.Next(3) > 0) Polygon(g, brick, x - 2, -h, x + size * .6f, -h - 15, x + size + 3, -h);
			for (int i = 5; i < size - 3; i += 7)
				for (int j = 8; j < h; j += 15)
					if (rng.Next(4) == 0) g.FillRectangle(window, x + i, j - h, 3, 7);
			x += size - 1;
		}
		g.Restore(state);
	}

	private static void Viaduct(Graphics g, float w)
	{
		float top = Height * Rail;
		using var beam = new Pen(Ink, 4);
		using var iron = new SolidBrush(Ink);
		using var rim = new Pen(Rgb(0x995e42), 1.5f);
		using var light = new SolidBrush(Ivory);
		for (float x = w / 2 - 91 - 182 * (float)Math.Ceiling(w / 364); x < w + 182; x += 182)
		{
			Polygon(g, iron, x - 8, top + 13, x + 8, top + 13, x + 16, top + 160, x - 16, top + 160);
			g.DrawLine(beam, x - 65, top + 7, x + 1, top + 82);
			g.DrawLine(beam, x + 65, top + 7, x - 1, top + 82);
			g.DrawLine(beam, x, top + 33, x + 182, top + 33);
			for (int i = 0; i < 7; i++)
			{
				float bx = x + 26 * i;
				g.DrawLine(beam, bx, top + 33, bx + 13, top + 10);
				g.DrawLine(beam, bx + 13, top + 10, bx + 26, top + 33);
			}
			g.FillRectangle(iron, x - 1, top - 33, 2, 36);
			g.FillRectangle(iron, x - 5, top - 35, 10, 9);
			Glow(g, x, top - 30, 18, 18, Color.FromArgb(210, 255, 125, 31));
			g.FillRectangle(light, x - 2, top - 33, 4, 6);
		}
		g.FillRectangle(iron, 0, top, w, 15);
		g.DrawLine(rim, 0, top + 5, w, top + 5);
		for (int i = 0; i < w; i += 8) g.FillRectangle(iron, i, top + 6, 5, 12);
		// Wires sweep down from the edge of the print, clear of the engine.
		using var line = new Pen(Ink, 1.7f);
		for (int i = 0; i < 3; i++)
		{
			float x = w - w * .135f + i * w * .075f, y = top - 104 - i * 49;
			g.FillRectangle(iron, x - 3, y, 6, top - y);
			for (int j = 0; j < 2; j++)
			{
				float py = y + j * 17;
				g.FillRectangle(iron, x - 15, py, 30, 4);
				g.DrawBezier(line, x + 11, py, x + w * .032f, py + 18, x + w * .065f, py - 26, x + w * .075f + 11, py - 49);
			}
		}
	}

	public static Bitmap Train()
	{
		var image = new Bitmap(960, 160);
		using Graphics g = Canvas(image, 2f);
		using var iron = new SolidBrush(Rgb(0x0b1219));
		using var cabin = new SolidBrush(Rgb(0x25232a));
		using var lamp = new SolidBrush(Gold);
		using var trim = new Pen(Rgb(0xc07946), 1.4f);
		using var axle = new Pen(Rgb(0x60514b), 2);
		for (int x = 0; x < 220; x += 110)
		{
			g.FillRectangle(iron, x + 5, 33, 100, 33);
			g.FillRectangle(iron, x + 2, 31, 105, 6);
			g.FillRectangle(iron, x + 11, 28, 84, 4);
			g.FillRectangle(cabin, x + 8, 38, 94, 20);
			for (int i = 0; i < 11; i++)
			{
				lamp.Color = i % 4 == 0 ? Rgb(0xa65934) : Gold;
				g.FillRectangle(lamp, x + 12 + 8 * i, 41, 5, 10);
			}
			g.DrawLine(trim, x + 6, 56, x + 104, 56);
		}
		lamp.Color = Gold;
		g.FillRectangle(iron, 223, 39, 57, 27);
		Polygon(g, iron, 224, 40, 239, 32, 253, 36, 264, 33, 278, 41);
		g.FillRectangle(iron, 285, 22, 44, 42);
		g.FillRectangle(iron, 280, 18, 53, 6);
		g.FillRectangle(lamp, 291, 29, 11, 17);
		g.FillRectangle(lamp, 306, 29, 13, 17);
		g.FillRectangle(iron, 320, 34, 88, 27);
		g.FillRectangle(cabin, 323, 38, 79, 12);
		g.FillRectangle(iron, 331, 26, 14, 15);
		g.FillEllipse(iron, 352, 21, 18, 23);
		Polygon(g, iron, 383, 36, 382, 22, 375, 9, 401, 9, 395, 22, 394, 36);
		g.FillRectangle(iron, 374, 6, 28, 5);
		g.DrawLine(trim, 378, 13, 399, 13);
		g.DrawLine(trim, 325, 36, 404, 36);
		for (int x = 331; x <= 400; x += 22) g.DrawLine(trim, x, 36, x, 51);
		g.FillRectangle(iron, 0, 61, 414, 6);
		Polygon(g, iron, 399, 55, 409, 55, 426, 77, 403, 77);
		g.DrawLine(trim, 223, 58, 397, 58);
		foreach (int x in new[] { 20, 37, 73, 90, 130, 147, 183, 200, 235, 266, 397 }) g.FillEllipse(iron, x - 8, 64, 16, 16);
		for (int x = 298; x < 390; x += 30)
		{
			g.FillEllipse(iron, x - 15, 50, 30, 30);
			g.DrawEllipse(axle, x - 12, 53, 24, 24);
			g.FillEllipse(lamp, x - 2, 63, 4, 4);
		}
		g.DrawLine(axle, 299, 69, 390, 69);
		using var light = new LinearGradientBrush(new PointF(408, 0), new PointF(479, 0), Color.FromArgb(180, Gold), Color.FromArgb(0, Gold));
		Polygon(g, light, 408, 41, 479, 28, 479, 72, 408, 47);
		Glow(g, 409, 44, 26, 25, Color.FromArgb(225, 255, 156, 42));
		g.FillEllipse(Brushes.LemonChiffon, 404, 39, 10, 10);
		return image;
	}

	public static Bitmap Steam()
	{
		var image = new Bitmap(128, 96);
		using Graphics g = Canvas(image);
		var r = new Random(972);
		for (int i = 0; i < 19; i++) Glow(g, r.Next(29, 96), r.Next(29, 65), r.Next(20, 32), 28, Color.FromArgb(88, 41, 37, 43));
		return image;
	}

	public static Bitmap Spark()
	{
		var image = new Bitmap(96, 96);
		using Graphics g = Canvas(image);
		Glow(g, 48, 48, 48, 48, Color.FromArgb(166, 250, 119, 37));
		Glow(g, 48, 48, 29, 29, Gold);
		Polygon(g, Brushes.LemonChiffon, 48, 35, 61, 48, 48, 61, 35, 48);
		return image;
	}

	public static RectangleF TrainArea(float width, float height, float position)
	{
		float size = Math.Min(height * .52f, width * .34f);
		return new RectangleF((width - size) * (.04f + .94f * position), height * Rail - size / 6f, size, size / 6f);
	}

	public static RectangleF SteamArea(RectangleF train, float age)
	{
		float d = train.Width * (.053f + age * .24f);
		float x = train.X + train.Width * (.808f - age * age * .52f);
		float y = train.Y + train.Height * (.13f - age * 1.2f);
		return new RectangleF(x - d * .5f, y - d * .375f, d, d * .75f);
	}

	public static float GaugeWidth(float w, float h) => Math.Min(w * .6f, h * .84f);

	private static void Label(Graphics g, Font f, RectangleF area, string text, Color color, StringAlignment align = StringAlignment.Center, bool wrap = false)
	{
		using var b = new SolidBrush(color);
		using var format = new StringFormat { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
		if (!wrap) format.FormatFlags = StringFormatFlags.NoWrap;
		g.DrawString(text, f, b, area, format);
	}

	/// <summary>Only the caption strip is recomposed on stage, readiness or keyboard changes.</summary>
	public static Bitmap Caption(int width, int height, string tag, string title, string detail, int stage, int stages, bool failed, bool details, bool leaving, bool splash = false)
	{
		var image = new Bitmap(width, height - (int)(CaptionTop * height));
		float k = Math.Max(1f, height / Height * 1.6f) / 1.6f;
		using var g = Canvas(image);
		using var eyebrow = new Font("Segoe UI", 16 * k, FontStyle.Bold, GraphicsUnit.Pixel);
		using var small = new Font("Segoe UI", 18 * k, FontStyle.Regular, GraphicsUnit.Pixel);
		using var footer = new Font("Segoe UI", 16 * k, FontStyle.Regular, GraphicsUnit.Pixel);
		using var main = new Font("Georgia", Math.Min(45 * k, width * .053f), FontStyle.Bold, GraphicsUnit.Pixel);
		Color accent = failed || leaving ? Rgb(0xff9873) : Gold;
		float cx = width / 2f, top = height - image.Height, meter = Gauge * height - top;
		RectangleF Band(float y, float h) => new RectangleF(width * .05f, height * (y - h * .5f) - top, width * .9f, height * h);
		string heading = string.Join("\u2009", tag.ToCharArray());
		Label(g, eyebrow, Band(.692f, .05f), heading, accent);
		float gap = g.MeasureString(heading, eyebrow).Width * .5f + 12 * k;
		using var line = new Pen(Color.FromArgb(152, accent), Math.Max(1, k));
		using var brass = new SolidBrush(accent);
		foreach (int side in new[] { -1, 1 })
		{
			float x = cx + side * gap, y = height * .692f - top;
			g.DrawLine(line, x, y, x + side * 48 * k, y);
			g.FillEllipse(brass, x - 2 * k, y - 2 * k, 4 * k, 4 * k);
		}
		Label(g, main, Band(.751f, .1f), title, Ivory);
		Label(g, small, Band(failed ? .843f : .811f, failed ? .115f : .060f), detail, failed ? Ivory : Mist, wrap: failed);
		if (!failed && stages > 0)
		{
			float length = GaugeWidth(width, height), left = cx - length / 2;
			g.DrawLine(line, left, meter, left + length, meter);
			using var unlit = new SolidBrush(Ink);
			for (int i = 0; i <= stages; i++)
			{
				float x = left + length * i / stages, r = (i == 0 || i == stages ? 7 : 5) * k;
				var p = new[] { new PointF(x - r, meter), new PointF(x, meter - r), new PointF(x + r, meter), new PointF(x, meter + r) };
				g.FillPolygon(i <= stage ? brass : unlit, p);
				g.DrawPolygon(line, p);
			}
		}
		if (!splash)
		{
			var margin = Band(.948f, .055f);
			Label(g, footer, margin, "TABMP   /   " + ModInfo.Version, Mist, StringAlignment.Near);
			string actions = leaving ? "Press Esc again to leave" : (details ? "Tab   Hide details" : "Tab   Details") + "        Esc ×2   Leave";
			Label(g, footer, margin, actions, leaving ? accent : Ivory, StringAlignment.Far);
		}
		return image;
	}

	public static Bitmap Details(int w, int h, string[] steps)
	{
		var image = new Bitmap(w, h);
		using Graphics g = Canvas(image);
		g.Clear(Color.FromArgb(244, Ink));
		using var title = new Font("Segoe UI", h * .064f, FontStyle.Bold, GraphicsUnit.Pixel);
		using var line = new Font("Segoe UI", h * .057f, FontStyle.Regular, GraphicsUnit.Pixel);
		using var edge = new Pen(Color.FromArgb(150, Gold), Math.Max(1f, h / 260f));
		g.DrawRectangle(edge, 2, 2, w - 5, h - 5);
		RectangleF Row(float y) => new RectangleF(w * .04f, h * y, w * .92f, h * .12f);
		Label(g, title, Row(.04f), "CONNECTION DETAILS", Gold, StringAlignment.Near);
		if (steps.Length == 0) Label(g, line, Row(.21f), "Waiting for connection activity…", Mist, StringAlignment.Near);
		for (int i = 0; i < steps.Length; i++) Label(g, line, Row(.2f + i * .125f), steps[i], i + 1 == steps.Length ? Ivory : Mist, StringAlignment.Near);
		return image;
	}
}
