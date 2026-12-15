using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace TABMP.MP;

internal static class HudAstrarium
{
	private const int Ink = 0x130e0c, Patina = 0x386567, Copper = 0xb56537, Gold = 0xeab463, Light = 0xffebac;

	private static Color Tint(int rgb, int alpha = 255) => Color.FromArgb(alpha, Color.FromArgb(rgb));

	private static LinearGradientBrush Wash(float x, float y, float u, float v, params int[] colors)
	{
		var blend = new ColorBlend(colors.Length);
		for (int i = 0; i < colors.Length; i++)
		{
			blend.Colors[i] = Tint(colors[i]);
			blend.Positions[i] = (float)i / (colors.Length - 1);
		}
		return new LinearGradientBrush(new PointF(x, y), new PointF(u, v), Color.Black, Color.Black)
		{
			InterpolationColors = blend
		};
	}

	private static RectangleF Circle(float r, float x = 0, float y = 0) => new RectangleF(x - r, y - r, r * 2, r * 2);

	private static void Disc(Graphics g, float r, int color, float x = 0, float y = 0, int alpha = 255)
	{
		using var fill = new SolidBrush(Tint(color, alpha));
		g.FillEllipse(fill, Circle(r, x, y));
	}

	private static void Arc(Graphics g, float r, float start, float span, float width, int color, int alpha = 255)
	{
		using var pen = new Pen(Tint(color, alpha), width);
		g.DrawArc(pen, Circle(r), start, span);
	}

	internal static void Paint(Graphics g)
	{
		var desk = g.Save();
		try
		{
			g.TranslateTransform(438, 86);
			PlanetaryRail(g);
			Winder(g);
			Case(g);
			Wing(g);
			Enamel(g);
			ChapterRing(g);
			Glass(g);
		}
		finally { g.Restore(desk); }
	}

	// A captive amber planet on the exposed end of a pair of tilted armillary hoops.
	private static void PlanetaryRail(Graphics g)
	{
		var saved = g.Save();
		g.RotateTransform(-24);
		using var shadow = new Pen(Tint(Ink), 6);
		using var band = Wash(56, -33, 72, 29, Light, Copper, 0x43211c, Gold, Patina);
		using var rail = new Pen(band, 3.6f);
		using var lip = new Pen(Tint(Light, 185), 1.1f);
		g.DrawArc(shadow, -79, -40, 158, 80, -65, 130);
		g.DrawArc(rail, -79, -40, 158, 80, -65, 130);
		g.DrawArc(lip, -80, -41, 160, 82, -50, 58);
		g.DrawArc(rail, -70, -33, 140, 66, -48, 96);
		g.TranslateTransform(75, 4);
		Disc(g, 10, Ink, 1, 1);
		using var mount = Wash(-7, -8, 7, 8, Light, Gold, 0x6e3222, 0x39201a, Copper);
		g.FillEllipse(mount, Circle(9));
		Disc(g, 6.7f, Ink);
		using var amber = Wash(-3, -5, 3, 5, 0xffed85, 0xf19020, 0x982d0c, 0x5d1d12);
		g.FillEllipse(amber, Circle(5.5f));
		Disc(g, 1.6f, 0xffffe3, -2, -2.5f);
		g.DrawArc(shadow, -11, -3, 22, 6, 2, 175);
		g.DrawArc(rail, -11, -3, 22, 6, 2, 175);
		g.DrawArc(lip, -11, -4, 22, 6, 80, 95);
		g.Restore(saved);
	}

	private static void Winder(Graphics g)
	{
		using var bow = new GraphicsPath();
		bow.AddBezier(0, -67, -27, -54, -25, -91, 0, -69);
		bow.AddBezier(0, -69, 25, -91, 27, -54, 0, -67);
		bow.CloseFigure();
		using var shade = new Pen(Tint(Ink), 7) { LineJoin = LineJoin.Round };
		using var gilt = Wash(0, -81, 0, -60, Light, Gold, 0x71341d, Copper, 0x382019);
		using var rim = new Pen(gilt, 4.5f);
		using var shine = new Pen(Tint(Light), 1.4f);
		g.DrawPath(shade, bow);
		g.DrawPath(rim, bow);
		g.DrawBezier(shine, -18, -73, -16, -80, -8, -77, -3, -73);
		g.DrawBezier(shine, 3, -73, 10, -78, 16, -78, 18, -74);
		using var spindle = Wash(-9, 0, 9, 0, 0x512a19, Gold, Light, Copper, 0x4e2619, Gold);
		g.FillRectangle(Brushes.Black, -10, -69, 20, 13);
		g.FillRectangle(spindle, -8.8f, -68, 17.6f, 12);
		using var groove = new Pen(Tint(0x341914), 1.5f);
		for (int x = -7; x <= 7; x += 3) g.DrawLine(groove, x, -67, x, -61);
		g.DrawLine(rim, -11, -61, 11, -61);
		g.DrawLine(shine, -10, -63, 3, -63);
		Disc(g, 5.8f, Ink, 0, -71);
		g.FillEllipse(spindle, Circle(4.8f, 0, -71));
		Disc(g, 3, 0x16403d, 0, -71);
		Disc(g, 1.5f, 0x97f6c8, -1, -72);
	}

	private static void Case(Graphics g)
	{
		Disc(g, 61, 0x080606, 1, 3, 195);
		Disc(g, 60.5f, Ink, 0, 1);
		using var flange = Wash(-42, -43, 42, 43, Light, Copper, 0x743b26, 0xd99959, 0x39211e, Patina, 0x221514);
		g.FillEllipse(flange, Circle(59.5f));
		Disc(g, 57.5f, 0x341b15);
		using var bronze = Wash(-40, -40, 40, 40, 0xe59c54, 0x814125, 0x4e2720, 0xba6433, 0x79361f, 0x452420, 0x633d25);
		g.FillEllipse(bronze, Circle(56));
		Arc(g, 55.5f, 138, 129, 1.4f, Light, 165);
		Arc(g, 54, 28, 107, 2.8f, 0x284944, 185);
		Arc(g, 53.5f, 201, 104, 1.5f, 0x421c15);
		Arc(g, 53.5f, -48, 64, 1.8f, Gold, 155);
		Arc(g, 58.8f, 216, 33, 1.7f, 0xfff8cd);
		Arc(g, 58.5f, 36, 21, 1.7f, Copper);

		// Little planishing scars break up the specular bands on the copper.
		var random = new Random(871);
		using var pits = new Pen(Tint(0x261313, 151), 1.5f);
		using var glints = new Pen(Tint(Light, 145), 1.1f);
		for (int i = 0; i < 94; i++)
		{
			float r = 52 + random.Next(7), angle = random.Next(360);
			g.DrawArc(i % 3 == 0 ? glints : pits, Circle(r), angle, 1 + random.Next(4));
		}
		Disc(g, 52, Ink);
		using var bead = Wash(-37, -37, 37, 37, 0xfff7b9, 0xe5a054, 0x874220, 0xffde8c, 0x9a5027, 0x4b271b, Gold);
		g.FillEllipse(bead, Circle(51));
		Disc(g, 48.8f, 0x241412);
		Arc(g, 48, 0, 133, 1.6f, Gold);
	}

	// Layered bronze flight feathers, fastened to a single turquoise pivot.
	private static void Wing(Graphics g)
	{
		var saved = g.Save();
		g.TranslateTransform(-53, -13);
		using var plume = new GraphicsPath();
		plume.AddBezier(0, 0, -9, -15, -28, -6, -45, -24);
		plume.AddBezier(-45, -24, -42, -8, -23, 3, 0, 0);
		using var outline = new Pen(Tint(Ink), 4) { LineJoin = LineJoin.Round };
		using var feather = Wash(-26, -19, -32, -1, Light, Gold, Copper, 0x73321a, Patina, Ink);
		using var light = new Pen(Tint(Light), 1.6f);
		using var flute = new Pen(Tint(0x542718), 2.1f);
		for (int i = 3; i >= 0; i--)
		{
			var hinge = g.Save();
			g.RotateTransform(15 - 20 * i);
			float scale = 1 - i * .135f;
			g.ScaleTransform(scale, scale);
			g.DrawPath(outline, plume);
			g.FillPath(feather, plume);
			g.DrawBezier(light, -6, -6, -19, -15, -30, -7, -45, -24);
			g.DrawBezier(flute, -1, -1, -17, -6, -31, -6, -40, -17);
			g.Restore(hinge);
		}
		Disc(g, 9.6f, Ink, 0, 1);
		using var cap = Wash(-6, -6, 6, 6, Light, Gold, 0x6e3520, Copper);
		g.FillEllipse(cap, Circle(8.5f));
		Disc(g, 6.2f, Ink);
		using var stone = Wash(-3, -4, 3, 4, 0x8fdbaf, 0x15847a, 0x133c41, 0x487962);
		g.FillEllipse(stone, Circle(4.9f));
		Disc(g, 1.5f, 0xf0ffcf, -2, -2);
		g.Restore(saved);
	}

	private static void Enamel(Graphics g)
	{
		using var sky = Wash(0, -48, 0, 48, 0x06101d, 0x10223d, 0x163553, 0x2d5966, 0x9c6036, 0xe18d2f, 0x562b1d);
		g.FillEllipse(sky, Circle(47));
		var saved = g.Save();
		using var field = new GraphicsPath();
		field.AddEllipse(Circle(38));
		g.SetClip(field, CombineMode.Intersect);
		using var orbit = new Pen(Tint(0x93cec8, 125), 1.1f);
		g.DrawEllipse(orbit, -44, -39, 85, 46);
		g.DrawArc(orbit, -27, -50, 60, 55, 12, 158);
		g.DrawArc(orbit, -18, -40, 37, 36, 53, 176);
		using var stars = new SolidBrush(Tint(0xf8f4d5, 198));
		var random = new Random(1517);
		for (int i = 0; i < 60; i++)
		{
			int x = random.Next(-36, 37), y = random.Next(-37, 5);
			if (x * x + y * y < 37 * 37) g.FillEllipse(stars, Circle(.65f + (i % 4) * .15f, x, y));
		}
		Star(g, -22, -16, 4);
		Star(g, 17, -23, 3.5f);
		Star(g, 27, -7, 2.7f);
		using var moon = new GraphicsPath();
		moon.AddBezier(4, -33, -11, -36, -18, -17, -4, -12);
		moon.AddBezier(-4, -12, 3, -9, 10, -14, 10, -21);
		moon.AddBezier(10, -21, 4, -11, -10, -25, 4, -33);
		using var ivory = Wash(-5, -33, 1, -10, 0xffffec, 0xffefbb, 0xc79452);
		g.FillPath(ivory, moon);
		Sun(g);
		g.Restore(saved);
	}

	private static void Star(Graphics g, float x, float y, float r)
	{
		using var white = new SolidBrush(Tint(0xfffbd7));
		g.FillPolygon(white, new[] { new PointF(x, y-r), new PointF(x+1, y-1), new PointF(x+r, y),
			new PointF(x+1, y+1), new PointF(x, y+r), new PointF(x-1, y+1), new PointF(x-r, y), new PointF(x-1, y-1) });
	}

	private static void Sun(Graphics g)
	{
		g.TranslateTransform(1, 24);
		Arc(g, 25, 167, 204, 1.1f, Gold, 165);
		Arc(g, 18, 150, 227, 1.2f, Gold, 165);
		using var flame = new GraphicsPath();
		flame.AddBezier(-2, -9, -5, -15, 1, -17, 0, -23);
		flame.AddBezier(0, -23, 4, -17, -1, -14, 2, -9);
		using var ray = Wash(0, -24, 0, -8, 0xfbb64e, 0xffdb73, 0xcc5114);
		using var beam = new Pen(Tint(0xffd45f, 189), 1.5f);
		for (int i = 0; i < 16; i++)
		{
			g.FillPath(ray, flame);
			g.RotateTransform(11.25f);
			g.DrawLine(beam, 0, -11, 0, i % 2 == 0 ? -28 : -16);
			g.RotateTransform(11.25f);
		}
		Disc(g, 12, 0x9a4015);
		Disc(g, 10.8f, 0xffc44c);
		using var sun = Wash(0, -10, 0, 10, 0xfffed3, 0xffdf72, 0xffab29, 0xd65918);
		g.FillEllipse(sun, Circle(9.5f));
		Arc(g, 8, 195, 85, 1.5f, Light);
	}

	private static void ChapterRing(Graphics g)
	{
		var saved = g.Save();
		Arc(g, 42.5f, 0, 360, 9, 0x050c15, 207);
		Arc(g, 38, 0, 360, 1.2f, Gold, 189);
		using var minute = new Pen(Tint(0xffdf9d), 1.9f);
		using var hour = new SolidBrush(Tint(0xfff5c6));
		using var point = new GraphicsPath();
		point.AddPolygon(new[] { new Point(0, -46), new Point(3, -42), new Point(0, -34), new Point(-3, -42) });
		using var outline = new Pen(Tint(Ink), 2);
		for (int i = 0; i < 24; i++)
		{
			if (i % 6 == 0)
			{
				g.DrawPath(outline, point);
				g.FillPath(hour, point);
				Disc(g, 1.25f, 0x984625, 0, -42);
			}
			else if (i % 3 == 0) g.FillRectangle(hour, -1.6f, -45, 3.2f, 7);
			else g.DrawLine(minute, 0, -45, 0, -40.5f);
			g.RotateTransform(15);
		}
		g.Restore(saved);
	}

	private static void Glass(Graphics g)
	{
		using var reflection = new GraphicsPath();
		reflection.AddBezier(-35, -5, -36, -24, -20, -36, -5, -35);
		reflection.AddBezier(-5, -35, -21, -29, -26, -18, -35, -5);
		using var mist = new SolidBrush(Tint(0xd0ffff, 50));
		g.FillPath(mist, reflection);
		Arc(g, 35, 201, 36, 2.2f, 0xebffff, 145);
		Arc(g, 35, 241, 9, 2, 0xebffff, 125);
		Arc(g, 36, 9, 38, 1.7f, 0x90f2ff, 110);
		Arc(g, 46, 141, 156, 2, 0x02060b, 128);
	}

	internal static Bitmap Hand()
	{
		var image = new Bitmap(184, 184, PixelFormat.Format32bppArgb);
		using var g = Graphics.FromImage(image);
		g.SmoothingMode = SmoothingMode.AntiAlias;
		g.PixelOffsetMode = PixelOffsetMode.HighQuality;
		g.ScaleTransform(2, 2);
		g.TranslateTransform(46, 46);
		using var lance = new GraphicsPath();
		lance.AddPolygon(new[] { new Point(0, -44), new Point(5, -27), new Point(2, -29), new Point(1, -10),
			new Point(3, -4), new Point(1, 12), new Point(-1, 12), new Point(-3, -4), new Point(-1, -10),
			new Point(-2, -29), new Point(-5, -27) });
		using var shade = new Pen(Tint(0x140907), 3.6f) { LineJoin = LineJoin.Round };
		using var gilt = Wash(-5, 0, 5, 0, 0xb66c31, 0xffecab, 0xfffbd3, 0xe9a344, Copper);
		using var edge = new Pen(gilt, 1.35f) { LineJoin = LineJoin.Round };
		using var lacquer = Wash(-2, 0, 3, 0, 0xff7042, 0xef251b, 0x840b10, 0x51050b);
		g.DrawPath(shade, lance);
		g.FillPath(lacquer, lance);
		g.DrawPath(edge, lance);
		using var flash = new Pen(Tint(0xffd78b), 1.2f);
		g.DrawLine(flash, -1, -31, 0, -40);
		g.DrawEllipse(shade, Circle(3.6f, 0, 15));
		using var loop = new Pen(gilt, 1.8f);
		g.DrawEllipse(loop, Circle(3.6f, 0, 15));
		Disc(g, 6.7f, Ink, .4f, .6f);
		using var cap = Wash(-4, -4, 4, 4, Light, Gold, Copper, 0x5b2117, Gold);
		g.FillEllipse(cap, Circle(5.7f));
		Disc(g, 3.8f, Ink);
		g.FillEllipse(lacquer, Circle(2.8f));
		Disc(g, 1.1f, 0xfffbc5, -1, -1);
		return image;
	}
}
