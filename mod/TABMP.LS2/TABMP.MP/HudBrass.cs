using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace TABMP.MP;

/// <summary>The campaign desk and its detachable instrument plates. Drawn once, not per frame.
/// Dimensions below use a 1920-wide desk; the engine sizes the desk and its native controls as a unit.</summary>
internal static partial class HudBrass
{
	private static readonly Color Iron = Color.FromArgb(12, 13, 11);
	private static readonly Color Brass = Color.FromArgb(151, 112, 64);
	private static readonly Color Gold = Color.FromArgb(218, 186, 115);
	private static readonly Color Shade = Color.FromArgb(57, 33, 18);
	private static readonly Color Glass = Color.FromArgb(18, 26, 23);

	private static Graphics Surface(Bitmap image)
	{
		var g = Graphics.FromImage(image);
		g.SmoothingMode = SmoothingMode.AntiAlias;
		g.PixelOffsetMode = PixelOffsetMode.HighQuality;
		return g;
	}

	internal static Bitmap Plate(int width, int height, float scale)
	{
		var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
		using var g = Surface(bitmap);
		float k = Math.Max(0.35f, Math.Min(scale, Math.Min(width, height) / 23f));
		g.ScaleTransform(k, k);
		float w = width / k, h = height / k;
		Frame(g, 1, 1, w - 2, h - 2, 9);
		Inset(g, 6, 5, w - 11, h - 11, 4);
		if (h >= 35 && w >= 35)
		{
			// Crimped hinge on the left, rolled edge on the right.
			Pipe(g, 10, 1, Math.Min(136, w * .42f), 4);
			Bolt(g, 6, 8);
			Bolt(g, 6, h - 7, 2.5f);
			Bolt(g, w - 8, h - 6, 2.3f);
			using var band = Metal(4, 13);
			g.FillPolygon(band, new[] { new PointF(w-26, 1), new PointF(w-10, 1), new PointF(w-2, 9), new PointF(w-2, 22), new PointF(w-8, 10) });
			if (w > 104) Scuff(g, w * .6f, 1);
		}
		return bitmap;
	}

	private static GraphicsPath Cut(float x, float y, float w, float h, float r)
	{
		r = Math.Min(r, Math.Min(w, h) / 2);
		var p = new GraphicsPath();
		p.AddPolygon(new[]
		{
			new PointF(x+r,y), new PointF(x+w-r,y), new PointF(x+w,y+r), new PointF(x+w,y+h-r),
			new PointF(x+w-r,y+h), new PointF(x+r,y+h), new PointF(x,y+h-r), new PointF(x,y+r)
		});
		return p;
	}

	private static LinearGradientBrush Gradient(float y, float h, params Color[] stops)
	{
		var b = new LinearGradientBrush(new PointF(0, y), new PointF(0, y + h), stops[0], stops[stops.Length - 1]);
		if (stops.Length > 2)
		{
			var positions = new float[stops.Length];
			for (int i = 1; i < stops.Length; i++) positions[i] = (float)i / (stops.Length - 1);
			b.InterpolationColors = new ColorBlend { Colors = stops, Positions = positions };
		}
		return b;
	}

	private static LinearGradientBrush Metal(float y, float h) => Gradient(y, h, Shade, Brass, Color.FromArgb(248, 213, 145),
		Color.FromArgb(166, 116, 62), Color.FromArgb(92, 55, 29), Color.FromArgb(53, 30, 17), Brass);

	private static void Frame(Graphics g, float x, float y, float w, float h, float r)
	{
		using var shell = Cut(x, y, w, h, r);
		using var wood = Gradient(y, h, Color.FromArgb(147, 88, 37), Color.FromArgb(75, 42, 23), Color.FromArgb(39, 27, 23), Color.FromArgb(100, 51, 25));
		using var black = new Pen(Iron, 3);
		using var edge = new Pen(Brass, 1.5f);
		using var glint = new Pen(Gold, 0.85f);
		g.FillPath(wood, shell);
		g.DrawPath(black, shell);
		g.DrawPath(edge, shell);
		g.DrawLine(glint, x + r, y + 1, x + w - r, y + 1);
		using var lip = Cut(x+3, y+3, w-6, h-6, Math.Max(1, r-1));
		using var groove = new Pen(Shade, 1.6f);
		g.DrawPath(groove, lip);
	}

	private static void Inset(Graphics g, float x, float y, float w, float h, float r)
	{
		using var face = Cut(x, y, w, h, r);
		using var glass = Gradient(y, h, Color.FromArgb(5, 8, 7), Color.FromArgb(26, 36, 28), Glass, Color.FromArgb(15, 19, 14));
		using var rim = new Pen(Color.FromArgb(116, 86, 48), 1.4f);
		using var lines = new Pen(Color.FromArgb(35, 0, 0, 0), 1f);
		g.FillPath(glass, face);
		g.DrawLine(lines, x + r, y + h - 2, x + w - r, y + h - 2);
		g.DrawPath(rim, face);
		using var bevel = new Pen(Color.FromArgb(170, 0, 0, 0), 1.7f);
		g.DrawLine(bevel, x + r, y + 1.6f, x + w - r, y + 1.6f);
	}

	private static void Bolt(Graphics g, float x, float y, float r = 3.1f)
	{
		using var metal = Metal(y - r, 2 * r);
		g.FillEllipse(Brushes.Black, x - r - 1, y - r - 0.3f, r * 2 + 2, r * 2 + 2);
		g.FillEllipse(metal, x - r, y - r, 2 * r, 2 * r);
		using var screw = new Pen(Shade, Math.Max(0.8f, r * 0.42f));
		double angle = x * .66 + y * .31;
		float dx = r * .77f * (float)Math.Cos(angle), dy = r * .77f * (float)Math.Sin(angle);
		g.DrawLine(screw, x - dx, y - dy, x + dx, y + dy);
	}

	private static void Pipe(Graphics g, float x, float y, float w, float h = 10)
	{
		using var body = Metal(y, h);
		using var ferrule = Metal(y - 2, h + 4);
		g.FillRectangle(Brushes.Black, x, y - 1, w, h + 4);
		g.FillRectangle(body, x, y, w, h);
		foreach (float a in new[] { x + 3, x + w - 15 })
		{
			g.FillRectangle(Brushes.Black, a - 1, y - 3, 14, h + 7);
			g.FillRectangle(ferrule, a, y - 2, 12, h + 4);
			g.DrawLine(Pens.Black, a + 3, y - 2, a + 3, y + h + 2);
			g.DrawLine(Pens.Black, a + 9, y - 2, a + 9, y + h + 2);
		}
	}

	internal static Bitmap Keycap(int size)
	{
		var b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
		using var g = Surface(b);
		g.ScaleTransform(size / 40f, size / 40f);
		using var rim = Metal(1, 38);
		using var enamel = Gradient(4, 32, Color.FromArgb(76, 91, 71), Color.FromArgb(23, 38, 31), Iron);
		g.FillEllipse(Brushes.Black, 0, 0, 40, 40);
		g.FillEllipse(rim, 1, 1, 38, 38);
		g.FillEllipse(Brushes.Black, 3, 3, 34, 34);
		g.FillEllipse(enamel, 5, 5, 30, 30);
		g.DrawArc(Pens.Wheat, 3, 3, 34, 34, 190, 105);
		return b;
	}

	internal static Bitmap Ledger(int width, int height, float k)
	{
		int rise = (int)Math.Round(15f * k);
		var b = new Bitmap(width, height + rise, PixelFormat.Format32bppArgb);
		using var g = Surface(b);
		g.TranslateTransform(0, rise);
		g.ScaleTransform(k, k);
		float w = width / k, h = height / k;
		Frame(g, 2, 1, w - 4, h - 3, 10);
		Inset(g, 8, 7, w - 16, h - 14, 5);
		Pipe(g, 9, 1, w - 18, 6);
		if (w > 126)
		{
			Hanger(g, 29);
			// Repaired with a strip of canvas and three uneven turns of binding wire.
			using var cloth = Gradient(-13, 12, Shade, Color.FromArgb(155, 125, 83), Shade);
			g.FillPolygon(cloth, new[] { new Point(20,-10), new Point(37,-13), new Point(36,-4), new Point(34,-5), new Point(20,-1) });
			g.DrawLine(Pens.Black, 20, -8, 38, -10);
			g.DrawLine(Pens.Tan, 20, -7, 37, -9);
			g.DrawLine(Pens.SaddleBrown, 22, -10, 36, -4);
			g.DrawLine(Pens.BurlyWood, 21, -6, 37, -7);
			g.DrawLine(Pens.Black, 20, -3, 37, -6);
			g.DrawLine(Pens.Peru, 21, -3, 18, 3);
			Scuff(g, w * .42f, 2);
		}
		Hanger(g, w - 28);
		using var gold = Metal(h - 9, 9);
		g.FillPolygon(gold, new[] {new PointF(6,h-17), new PointF(16,h-7), new PointF(51,h-5), new PointF(14,h-2), new PointF(5,h-9)});
		Bolt(g, 10, h - 9);
		Bolt(g, w - 9, h - 9);
		return b;
	}

	private static void Scuff(Graphics g, float x, float y)
	{
		// Chipped lip and oxidised nicks. Stop short of the text well.
		using var rust = new SolidBrush(Color.FromArgb(205, 82, 37, 20));
		g.FillPolygon(rust, new[] { new PointF(x-9,y), new PointF(x+24,y), new PointF(x+11,y+2),
			new PointF(x+8,y+5), new PointF(x+5,y+3), new PointF(x-14,y+5) });
		g.DrawLine(Pens.Black, x-3, y+5, x+2, y);
		g.DrawLine(Pens.BurlyWood, x-2, y+5, x+3, y);
		g.DrawLine(Pens.Black, x+5, y+3, x+8, y);
		g.FillEllipse(rust, x+27, y+1, 4, 3);
	}

	private static void Hanger(Graphics g, float x)
	{
		using var leather = Gradient(-16, 28, Shade, Color.FromArgb(141, 64, 28), Shade);
		g.FillRectangle(Brushes.Black, x-8, -16, 16, 26);
		g.FillRectangle(leather, x-6, -16, 12, 25);
		g.DrawLine(Pens.Peru, x-4, -14, x-4, 1);
		Bolt(g, x, 4, 4.4f);
	}
}
