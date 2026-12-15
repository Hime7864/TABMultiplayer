using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace TABMP.MP;

internal static class HudFurnace
{
	private static readonly Color Soot = Color.FromArgb(17, 12, 10);
	private static readonly Color Glint = Color.FromArgb(255, 225, 157);

	internal static void Paint(Graphics g)
	{
		var state = g.Save();
		try
		{
			using var bounds = new Region(new Rectangle(205, 18, 133, 124));
			bounds.Union(new Rectangle(6, 36, 209, 45));
			g.SetClip(bounds, CombineMode.Intersect);
			Feed(g);
			Stack(g);
			Manifold(g);
			Boiler(g);
			Firebox(g);
			Shutoff(g);
		}
		finally { g.Restore(state); }
	}

	private static Color Pigment(int rgb) => Color.FromArgb(rgb | unchecked((int)0xff000000));

	private static LinearGradientBrush Wash(float x, float y, float dx, float dy, params int[] colors)
	{
		var blend = new ColorBlend(colors.Length);
		for (int i = 0; i < colors.Length; i++)
		{
			blend.Colors[i] = Pigment(colors[i]);
			blend.Positions[i] = (float)i / (colors.Length - 1);
		}
		return new LinearGradientBrush(new PointF(x, y), new PointF(x + dx, y + dy), Soot, Glint)
		{
			InterpolationColors = blend
		};
	}

	// Offset the smaller strokes towards the light, even as a pipe turns a corner.
	private static void Tube(Graphics g, GraphicsPath path, float bore, bool copper = true)
	{
		var state = g.Save();
		using var p = new Pen(Soot, bore + 4) { LineJoin = LineJoin.Round };
		g.DrawPath(p, path);
		void Layer(float width, float offset, int color)
		{
			g.TranslateTransform(-offset * bore, -offset * bore);
			p.Width = width * bore;
			p.Color = Pigment(color);
			g.DrawPath(p, path);
		}
		Layer(1, 0, copper ? 0x592818 : 0x233032);
		Layer(.69f, .12f, copper ? 0xb05b2e : 0x46615b);
		Layer(.31f, .09f, copper ? 0xe99e59 : 0x829786);
		Layer(.115f, .06f, copper ? 0xffdd95 : 0xe4d19c);
		g.Restore(state);
	}

	private static void Sleeve(Graphics g, float x, float y, float w, float diameter, float angle = 0)
	{
		var state = g.Save();
		g.TranslateTransform(x, y);
		g.RotateTransform(-angle);
		float r = diameter / 2;
		using var metal = Wash(0, -r, 0, diameter, 0x84572c, 0xffdd86, 0xb88443, 0x693d20, 0x332018, 0x8a582f);
		using var rim = new Pen(Soot, 2);
		g.FillRectangle(metal, -w / 2, -r, w, diameter);
		g.DrawRectangle(rim, -w / 2, -r, w, diameter);
		rim.Color = Color.FromArgb(145, Glint);
		g.DrawLine(rim, 2 - w / 2, 2 - r, 2 - w / 2, r - 3);
		g.Restore(state);
	}

	private static void Feed(Graphics g)
	{
		// Narrow return line and a sagging stay behind the insulated elbow.
		using var pipe = new GraphicsPath();
		pipe.AddBezier(39, 60, 58, 60, 55, 43, 78, 43);
		pipe.AddLine(78, 43, 153, 43);
		pipe.AddBezier(153, 43, 178, 43, 149, 76, 193, 65);
		Tube(g, pipe, 7, false);
		Sleeve(g, 127, 43, 7, 12);
		using var stay = new Pen(Soot, 3);
		g.DrawBezier(stay, 112, 59, 126, 81, 168, 80, 188, 63);
		stay.Color = Pigment(0xa86839);
		stay.Width = 1.5f;
		g.DrawBezier(stay, 112, 58, 126, 80, 168, 79, 188, 62);

		pipe.Reset();
		pipe.AddBezier(23, 76, 23, 64, 27, 58, 40, 58);
		pipe.AddLine(40, 58, 141, 58);
		pipe.AddBezier(141, 58, 159, 58, 161, 67, 182, 67);
		pipe.AddLine(182, 67, 229, 67);
		Tube(g, pipe, 14);
		Sleeve(g, 23, 75, 8, 30, 90);
		Sleeve(g, 44, 58, 10, 22);
		Sleeve(g, 137, 58, 8, 19);
		Sleeve(g, 185, 67, 12, 22);
		Sleeve(g, 197, 67, 6, 19);

		// Oil-soaked insulation torn back to the iron, tied off with fence wire.
		using var lagging = Wash(0, 44, 0, 34, 0x564232, 0xf4e2b4, 0xb6a47d, 0x574938, 0x211e1a);
		using var seam = new Pen(Soot, 2.4f) { LineJoin = LineJoin.Bevel };
		using var cord = new Pen(Pigment(0xe2d4a8), 1.4f);
		void Wrap(params Point[] fold)
		{
			g.DrawPolygon(seam, fold);
			g.FillPolygon(lagging, fold);
			g.DrawLine(cord, fold[0], fold[1]);
		}
		Wrap(new(58,65), new(65,49), new(82,47), new(73,69), new(64,67), new(62,70));
		Wrap(new(68,67), new(80,46), new(94,49), new(89,55), new(90,63), new(84,60),
			new(79,74), new(76,69), new(72,78), new(71,69));
		Wrap(new(98,68), new(93,48), new(108,49), new(119,66), new(111,64), new(110,70));
		using var stain = new SolidBrush(Pigment(0x661d12));
		g.FillPolygon(stain, new Point[] { new(64,54), new(72,57), new(78,54), new(75,61), new(82,63),
			new(78,66), new(73,71), new(72,62), new(64,64) });
		cord.Color = Pigment(0xbcbb94);
		foreach (var p in new Point[][] {
			new Point[] { new(101,68), new(111,49), new(114,48), new(105,68), new(105,71), new(111,77) },
			new Point[] { new(100,49), new(115,66), new(119,66), new(109,49), new(115,44) } })
		{
			seam.Width = 3.5f;
			g.DrawLines(seam, p);
			g.DrawLines(cord, p);
		}
	}

	private static void Stack(Graphics g)
	{
		var state = g.Save();
		g.TranslateTransform(305, 34);
		g.RotateTransform(14);
		using var outline = new Pen(Soot, 3) { LineJoin = LineJoin.Round };
		using var flute = new GraphicsPath();
		flute.AddBezier(-20, 3, -18, 19, -9, 33, -15, 53);
		flute.AddLine(-15, 53, 15, 53);
		flute.AddBezier(15, 53, 9, 33, 18, 19, 20, 3);
		flute.CloseFigure();
		using var iron = Wash(-21, 0, 42, 0, 0x392619, 0x9c794e, 0x69614b, 0x2f3b39, 0x131719, 0x46332a);
		g.FillPath(iron, flute);
		g.DrawPath(outline, flute);
		using var streak = new Pen(Color.FromArgb(128, Soot), 3);
		for (int i = -3; i <= 3; i++)
			g.DrawLine(streak, i * 5, 7, i * 3, 19 + (i + 3) * 7 % 17);
		streak.Color = Pigment(0xb99a61);
		streak.Width = 1.6f;
		g.DrawBezier(streak, -16, 10, -14, 23, -9, 26, -11, 37);
		Sleeve(g, 0, 39, 8, 31, 90);
		Sleeve(g, 0, 11, 6, 40, 90);
		// The far side has peeled back in the heat. Its jagged lip rises behind the bore.
		Point[] curl = { new(-13,0), new(-8,-11), new(-1,-6), new(6,-15), new(7,-10),
			new(13,-12), new(18,-5), new(23,-8), new(19,3) };
		g.DrawPolygon(outline, curl);
		g.FillPolygon(iron, curl);
		streak.Color = Pigment(0xdd9952);
		g.DrawLines(streak, new Point[] { new(-1,-5), new(5,-13), new(6,-7), new(12,-10) });
		using var lip = Wash(-25, 0, 50, 0, 0x78432b, 0xf9d280, 0x946235, 0x39241b, 0x61371e);
		g.FillRectangle(lip, -24, 0, 48, 7);
		g.DrawRectangle(outline, -24, 0, 48, 7);
		g.FillEllipse(Brushes.Black, -24, -7, 48, 12);
		outline.Color = Pigment(0x936238);
		g.DrawEllipse(outline, -24, -7, 48, 12);
		outline.Color = Glint;
		outline.Width = 2;
		g.DrawArc(outline, -24, -7, 48, 12, 107, 147);
		using var coke = new SolidBrush(Soot);
		g.FillPolygon(coke, new Point[] { new(-9,1), new(15,-2), new(11,8), new(8,5), new(5,21),
			new(2,8), new(-4,12), new(-3,5), new(-8,7) });
		outline.Width = 1.3f;
		g.DrawLines(outline, new Point[] { new(2,9), new(5,7), new(5,13) });
		g.Restore(state);
	}

	private static void Manifold(Graphics g)
	{
		using var pipe = new GraphicsPath();
		pipe.AddLine(218, 87, 218, 64);
		pipe.AddBezier(218, 64, 218, 42, 248, 40, 248, 63);
		pipe.AddLine(248, 63, 248, 75);
		Tube(g, pipe, 9, false);
		pipe.Reset();
		pipe.AddLine(235, 84, 235, 54);
		pipe.AddBezier(235, 54, 235, 25, 275, 25, 275, 54);
		pipe.AddLine(275, 54, 275, 74);
		Tube(g, pipe, 13);
		Sleeve(g, 235, 55, 10, 21, 90);
		Sleeve(g, 275, 53, 8, 20, 90);
		pipe.Reset();
		pipe.AddBezier(300, 74, 322, 74, 326, 77, 326, 94);
		pipe.AddLine(326, 94, 326, 109);
		pipe.AddBezier(326, 109, 326, 126, 316, 125, 301, 125);
		Tube(g, pipe, 12);
		Sleeve(g, 326, 92, 9, 19, 90);
		Sleeve(g, 326, 109, 6, 17, 90);
	}

	private static void Boiler(Graphics g)
	{
		using var ink = new Pen(Soot, 4) { LineJoin = LineJoin.Round };
		using var shell = new GraphicsPath();
		shell.AddBezier(221, 123, 221, 86, 215, 62, 255, 59);
		shell.AddBezier(255, 59, 308, 54, 315, 72, 315, 98);
		shell.AddLine(315, 98, 315, 130);
		shell.AddLine(315, 130, 221, 130);
		shell.CloseFigure();
		using var steel = Wash(219, 0, 98, 0, 0x3b2019, 0x96663c, 0x53645a, 0x2c3735, 0x332222, 0x171516, 0x573223);
		g.FillPath(steel, shell);
		g.DrawPath(ink, shell);
		using var scallop = new Pen(Pigment(0xbf8c53), 3);
		g.DrawBezier(scallop, 226, 81, 233, 57, 264, 60, 285, 62);
		scallop.Color = Glint;
		g.DrawLine(scallop, 242, 64, 256, 61);
		// The second strap is four brush periods below the first.
		using var strip = Wash(0, 77, 0, 11, 0x6b341e, 0xf2c16c, 0x92502a, 0x291a13);
		ink.Width = 2;
		g.FillRectangle(strip, 219, 77, 97, 10);
		g.DrawRectangle(ink, 219, 77, 97, 10);
		g.FillRectangle(strip, 216, 121, 103, 10);
		g.DrawRectangle(ink, 216, 121, 103, 10);
		using var pits = new Pen(Color.FromArgb(145, Soot), 1.6f);
		var grain = new Random(731);
		for (int i = 0; i < 42; i++)
		{
			int x = grain.Next(223, 311), y = grain.Next(123, 130);
			g.DrawLine(pits, x, y, x + grain.Next(1, 5), y - 1);
		}
		pits.Width = 3;
		g.DrawLine(pits, 304, 88, 305, 105);
		g.DrawLine(pits, 312, 88, 312, 94);
		using var foot = Wash(0, 130, 0, 10, 0x191311, 0x524338, 0x231713, 0x0f0d0c);
		g.FillRectangle(foot, 210, 131, 115, 9);
		g.DrawRectangle(ink, 210, 131, 115, 9);
		using var hot = new Pen(Pigment(0xe56321), 2);
		g.DrawLine(hot, 254, 133, 292, 133);
		using var head = new SolidBrush(Pigment(0xbf8749));
		using var shine = new SolidBrush(Glint);
		void Stud(int x, int y)
		{
			g.FillEllipse(Brushes.Black, x - 3, y - 3, 7, 7);
			g.FillEllipse(head, x - 3, y - 3, 5, 5);
			g.FillEllipse(shine, x - 2, y - 2, 2, 2);
		}
		Stud(228, 126);
		Stud(308, 126);
		Stud(308, 82);
		Stud(308, 97);
		Stud(308, 112);
	}

	private static void Firebox(Graphics g)
	{
		using var door = new GraphicsPath();
		door.AddLine(248, 119, 248, 96);
		door.AddBezier(248, 96, 248, 65, 298, 65, 298, 96);
		door.AddLine(298, 96, 298, 119);
		door.CloseFigure();
		using var rim = new Pen(Soot, 13) { LineJoin = LineJoin.Round };
		g.DrawPath(rim, door);
		using var casting = Wash(0, 68, 0, 58, 0xffdb90, 0xaf7138, 0x60321b, 0x98401b, 0xe49339);
		using var lip = new Pen(casting, 8) { LineJoin = LineJoin.Round };
		g.DrawPath(lip, door);
		using var fire = Wash(0, 73, 0, 48, 0x45110d, 0xc7270d, 0xfe5c0b, 0xffae16, 0xffe983, 0xf1470d);
		g.FillPath(fire, door);
		var state = g.Save();
		g.SetClip(door, CombineMode.Intersect);
		using var flame = new SolidBrush(Pigment(0xfff59e));
		g.FillPolygon(flame, new Point[] { new(253, 115), new(262, 100), new(264, 108), new(280, 88), new(277, 106), new(290, 97), new(286, 115) });
		using var grate = new Pen(Pigment(0x230e0b), 6);
		using var heat = new Pen(Pigment(0xb8320d), 2);
		for (int x = 239; x < 299; x += 11)
		{
			g.DrawLine(heat, x - 4, 121, x + 10, 73);
			g.DrawLine(grate, x, 121, x + 14, 73);
		}
		g.Restore(state);
		rim.Width = 4;
		g.DrawPath(rim, door);
		Sleeve(g, 298, 104, 16, 10, 90);
	}

	private static void Shutoff(Graphics g)
	{
		g.TranslateTransform(226, 96);
		g.RotateTransform(-24);
		using var shadow = new SolidBrush(Color.FromArgb(180, Soot));
		g.FillEllipse(shadow, -16, -14, 38, 39);
		using var iron = new Pen(Soot, 9);
		g.DrawEllipse(iron, -16, -16, 32, 32);
		using var enamel = Wash(0, -20, 0, 40, 0xff8750, 0xcf2e1b, 0x8d130e, 0x5b1915, 0xbb3620);
		using var red = new Pen(enamel, 5);
		g.DrawLine(red, -16, 0, 16, 0);
		g.DrawLine(red, 0, -16, 0, 16);
		g.DrawEllipse(red, -16, -16, 32, 32);
		using var flash = new Pen(Pigment(0xffb273), 2);
		g.DrawArc(flash, -18, -18, 36, 36, 194, 84);
		g.DrawArc(flash, -14, -14, 28, 28, 41, 48);
		g.DrawLine(flash, -14, -2, -7, -2);
		using var chip = new SolidBrush(Pigment(0x333b36));
		g.FillPolygon(chip, new Point[] { new(-13,-13), new(-7,-17), new(-9,-13), new(-6,-12),
			new(-13,-8), new(-14,-5), new(-18,-6) });
		flash.Color = Pigment(0xbeb392);
		g.DrawLines(flash, new Point[] { new(-16,-6), new(-12,-9), new(-9,-10) });
		g.DrawLine(flash, 9, -2, 14, 1);
		using var brass = Wash(0, -6, 0, 12, 0xffdf88, 0xba7936, 0x633a1d);
		g.FillEllipse(Brushes.Black, -7, -7, 14, 14);
		g.FillPolygon(brass, new Point[] { new(-6, 0), new(-3, -5), new(3, -5), new(6, 0), new(3, 5), new(-3, 5) });
		g.FillEllipse(Brushes.Black, -2, -2, 4, 4);
	}
}
