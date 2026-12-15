using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace TABMP.MP;

internal static partial class HudBrass
{
	internal const float MapX = 1664, MapY = 45;
	private static readonly Color Copper = Color.FromArgb(175, 89, 43);
	private static readonly Color Verdigris = Color.FromArgb(66, 102, 87);
	private static readonly Color Glint = Color.FromArgb(255, 225, 158);

	internal static Bitmap Desk()
	{
		// The shell is baked once at the project's reference density. The cutout, unlike the
		// other glass faces, is an actual opening: the live minimap draws and takes clicks behind it.
		var image = new Bitmap(3840, 593, PixelFormat.Format32bppArgb);
		using (var g = Surface(image))
		{
			g.ScaleTransform(2, 2);
			g.TranslateTransform(0, -3.5f);
			Frame(g, 1, 157, 1918, 157, 11);
			Stores(g);
			Timeworks(g);
			Orders(g);
			Inspection(g);
			Chart(g);
		}
		HammeredFinish(image);
		return image;
	}

	// Larger damp patches collect islands of oxide and undercut the enamel. Keep the
	// cutout and anti-aliased silhouette intact; only the colour of solid metal changes.
	private static unsafe void HammeredFinish(Bitmap image)
	{
		var bits = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
		try
		{
			const int pitch = 512;
			var lattice = new byte[pitch * ((bits.Height >> 3) + 2)];
			new Random(7381).NextBytes(lattice);
			int Damp(int x, int y, int scale)
			{
				int step = 1 << scale, u = x & (step - 1), v = y & (step - 1);
				int i = (y >> scale) * pitch + (x >> scale);
				int top = lattice[i] * (step - u) + lattice[i + 1] * u;
				i += pitch;
				int bottom = lattice[i] * (step - u) + lattice[i + 1] * u;
				return (top * (step - v) + bottom * v) >> (2 * scale);
			}

			uint seed = 0xaf37b103;
			for (int y = 0; y < bits.Height; y++)
			{
				int streak = 0;
				byte* p = (byte*)bits.Scan0 + y * bits.Stride;
				for (int x = 0; x < bits.Width; x++, p += 4)
				{
					if (p[3] < 245) continue;
					seed ^= seed << 13;
					seed ^= seed >> 17;
					seed ^= seed << 5;
					if ((seed & 31) == 0) streak = (int)(seed >> 28) - 8;
					int grain = streak + (int)(seed >> 27) - 16;
					int r = p[2], green = p[1], b = p[0];
					if (r < 47) grain /= 4;
					else if (green > 36 && r > green + 7 && r > b + 25 && !UnderGlass(x >> 1, (y + 7) >> 1))
					{
						int stain = Damp(x, y, 7);
						int oxide = (stain + 2 * Damp(x, y, 5) + Damp(x, y, 3) + grain * 2) >> 2;
						if (oxide < 85)
						{
							// Blackened pits with a scab of iron red around them.
							p[2] = (byte)(17 + (r >> 2));
							p[1] = (byte)(10 + (green >> 2));
							p[0] = (byte)(8 + (b >> 2));
						}
						else if (oxide < 103)
						{
							p[2] = (byte)(33 + (r >> 1));
							p[1] = (byte)(12 + green / 3);
							p[0] = (byte)(7 + (b >> 2));
						}
						else if (oxide > 155)
						{
							// Turquoise salts in the hollows, dull pewter at the exposed edge.
							int light = oxide > 165 ? green / 3 : green / 2;
							p[2] = (byte)(9 + light);
							p[1] = (byte)(24 + light + green / 6);
							p[0] = (byte)(22 + light + green / 9);
						}
						else
						{
							grain -= (255 - stain) >> 3;
							if (oxide == 103 || oxide == 154) grain += 47;
						}
					}
					for (int channel = 0; channel < 3; channel++)
						p[channel] = (byte)Math.Max(0, Math.Min(255, p[channel] + grain));
				}
			}
		}
		finally { image.UnlockBits(bits); }
	}

	// Reference-space coordinates of the dial, furnace, lamps and sight glass.
	private static bool UnderGlass(int x, int y)
	{
		if (y > 135) return false;
		if (x < 330) return x >= 247 && x <= 299 && y >= 71 && y <= 120;
		if (x < 515) return (x - 438) * (x - 438) + (y - 86) * (y - 86) < 49 * 49 || (x >= 498 && y < 69);
		if (x < 900) return (x >= 652 && x <= 752 && y >= 68 && y <= 84) ||
			(y >= 77 && y <= 93 && (Math.Abs(x - 813) < 8 || Math.Abs(x - 883) < 9));
		return (Math.Abs(x - 1239) < 8 && Math.Abs(y - 74) < 8) ||
			(x >= 1610 && x <= 1658 && y >= 53 && y <= 108);
	}

	// Lit from above left. Offset layers give bent pipes a round cross-section even on a turn.
	private static void Bend(Graphics g, GraphicsPath run, float bore, Color finish)
	{
		var state = g.Save();
		using var pen = new Pen(Color.FromArgb(215, 9, 6, 5), bore + 4) { LineJoin = LineJoin.Round };
		g.TranslateTransform(1, 2);
		g.DrawPath(pen, run);
		g.TranslateTransform(-1, -2);
		pen.Color = Shade;
		pen.Width = bore + 1;
		g.DrawPath(pen, run);
		pen.Color = finish;
		pen.Width = bore * .73f;
		g.TranslateTransform(-.4f, -bore * .09f);
		g.DrawPath(pen, run);
		pen.Color = finish == Verdigris ? Color.FromArgb(168, 188, 136) : Glint;
		pen.Width = Math.Max(.85f, bore * .13f);
		g.TranslateTransform(-.45f, -bore * .16f);
		g.DrawPath(pen, run);
		g.Restore(state);
	}

	private static void Hose(Graphics g, float bore, Color color, Point a, Point b, Point c, Point d)
	{
		using var curve = new GraphicsPath();
		curve.AddBezier(a, b, c, d);
		Bend(g, curve, bore, color);
	}

	private static void Collar(Graphics g, float x, float y, float length, float angle = 0)
	{
		var state = g.Save();
		g.TranslateTransform(x, y);
		g.RotateTransform(angle);
		using var band = Metal(-length / 2, length);
		g.FillRectangle(Brushes.Black, -7, -length / 2 - 1, 15, length + 3);
		g.FillRectangle(band, -6, -length / 2, 12, length);
		g.DrawLine(Pens.Black, -3, -length / 2, -3, length / 2);
		g.DrawLine(Pens.SaddleBrown, 4, -length / 2, 4, length / 2);
		g.Restore(state);
	}

	private static void Lens(Graphics g, float x, float y, float r, Color light)
	{
		using var socket = Metal(y-r-4, 2*r+8);
		using var glass = Gradient(y-r, r*2, Iron, light, Glint);
		g.FillEllipse(Brushes.Black, x-r-4, y-r-3, r*2+8, r*2+9);
		g.FillEllipse(socket, x-r-3, y-r-3, r*2+6, r*2+6);
		g.FillEllipse(Brushes.Black, x-r-1, y-r-1, r*2+2, r*2+2);
		g.FillEllipse(glass, x-r, y-r, r*2, r*2);
		g.FillEllipse(Brushes.Ivory, x-r*.6f, y-r*.7f, r*.6f, r*.43f);
	}

	private static void Stores(Graphics g)
	{
		Frame(g, 2, 119, 337, 189, 16);
		Frame(g, 7, 80, 203, 69, 14);
		Inset(g, 14, 87, 188, 49, 4);
		Pipe(g, 4, 136, 325, 10);
		HudFurnace.Paint(g);
		// A separate, deeper pocket for incoming crates than for population and utilities.
		Inset(g, 12, 149, 98, 137, 7);
		Inset(g, 116, 148, 201, 140, 12);
		using var patina = new Pen(Color.FromArgb(122, 118, 100, 59), 1.3f);
		for (int i = 0; i < 4; i++) g.DrawLine(patina, 146, 177+i*27, 301-i*6, 177+i*27);
		using var rail = new GraphicsPath();
		rail.AddBezier(11, 277, 11, 298, 37, 293, 79, 293);
		rail.AddLine(79, 293, 300, 293);
		rail.AddBezier(300, 293, 326, 293, 324, 268, 324, 248);
		Bend(g, rail, 6, Verdigris);
		Collar(g, 86, 293, 11);
		Bolt(g, 10, 88, 4);
		Bolt(g, 322, 152, 4);
		Bolt(g, 114, 228, 2.3f);
	}

	private static void Timeworks(Graphics g)
	{
		Hose(g, 13, Copper, new Point(308,132), new Point(348,139), new Point(325,45), new Point(397,74));
		Hose(g, 5, Verdigris, new Point(319,128), new Point(355,118), new Point(313,18), new Point(427,85));
		Frame(g, 330, 118, 215, 192, 24);
		using var saddle = new GraphicsPath();
		saddle.AddBezier(351, 155, 344, 127, 349, 103, 394, 97);
		saddle.AddLine(394, 97, 496, 57);
		saddle.AddBezier(496, 57, 548, 50, 537, 118, 530, 147);
		saddle.CloseFigure();
		using var tarnish = Gradient(62, 89, Copper, Shade, Verdigris, Shade);
		g.FillPath(tarnish, saddle);
		Hose(g, 9, Brass, new Point(473,104), new Point(506,108), new Point(515,18), new Point(566,80));
		Inset(g, 335, 147, 75, 140, 9);
		Pipe(g, 337, 213, 70, 5);
		using var ring = Metal(154, 119);
		g.FillEllipse(Brushes.Black, 406, 159, 110, 114);
		g.FillEllipse(ring, 409, 161, 104, 105);
		g.FillEllipse(Brushes.Black, 414, 166, 94, 95);
		Hose(g, 8, Copper, new Point(432,257), new Point(414,292), new Point(484,305), new Point(507,270));
		Hose(g, 4, Brass, new Point(415,219), new Point(393,272), new Point(455,293), new Point(491,273));
		Collar(g, 437, 284, 13, 31);
		Bolt(g, 345, 136, 4.5f);
		Bolt(g, 485, 172);
		Bolt(g, 419, 238, 3.4f);
		HudAstrarium.Paint(g);
	}

	internal static Bitmap Rotor()
	{
		var b = new Bitmap(108, 108, PixelFormat.Format32bppArgb);
		using var g = Surface(b);
		g.TranslateTransform(54, 54);
		g.ScaleTransform(2, 2);
		using var teeth = new GraphicsPath();
		for (int i = 0; i < 16; i++)
		{
			// A cast ring with daylight between the spokes rather than a solid toothed coin.
			float a = i * (float)Math.PI / 8f;
			PointF At(float radius, float angle) => new PointF(radius * (float)Math.Cos(a+angle), radius * (float)Math.Sin(a+angle));
			teeth.AddLines(new[] { At(21,-.19f), At(21,-.115f), At(25,-.086f), At(25,.086f), At(21,.115f) });
		}
		teeth.CloseFigure();
		teeth.AddEllipse(-15, -15, 30, 30);
		using var brass = Gradient(-25, 49, Glint, Copper, Gold, Shade, Brass);
		using var black = new Pen(Iron, 2.6f);
		using var line = new Pen(Glint, .6f);
		g.DrawPath(black, teeth);
		g.FillPath(brass, teeth);
		g.DrawEllipse(line, -19, -19, 38, 38);
		for (int i = 0; i < 5; i++)
		{
			g.FillRectangle(brass, -2.5f, -17, 5, 18);
			g.DrawLine(line, -2, -15, -2, -7);
			g.RotateTransform(72);
		}
		Bolt(g, 0, 0, 7);
		Bolt(g, 0, -12, 2.5f);
		return b;
	}

	private static void Orders(Graphics g)
	{
		// A green glass accumulator behind the exposed moving pinions. The descending
		// copper supply line follows their housing rather than repeating a rectangular rim.
		using var tube = new GraphicsPath();
		tube.AddBezier(518, 147, 518, 85, 510, 46, 586, 68);
		tube.AddBezier(586, 68, 647, 86, 768, 22, 814, 80);
		tube.AddBezier(814, 80, 851, 130, 838, 45, 896, 97);
		Bend(g, tube, 12, Copper);
		Hose(g, 5, Verdigris, new Point(717,101), new Point(753,5), new Point(828,50), new Point(873,107));
		Hose(g, 7, Brass, new Point(762,121), new Point(801,68), new Point(805,14), new Point(854,92));
		Collar(g, 787, 60, 17, 24);
		Collar(g, 520, 112, 17, 93);
		Frame(g, 533, 88, 324, 220, 18);
		Inset(g, 541, 99, 309, 188, 8);
		using var casting = Gradient(50, 50, Brass, Shade, Iron);
		g.FillEllipse(casting, 547, 47, 66, 61);
		g.FillEllipse(casting, 595, 40, 46, 43);
		Pipe(g, 629, 87, 196, 8);
		using var liquid = Gradient(68, 17, Verdigris, Color.FromArgb(161, 236, 162), Color.FromArgb(38, 111, 79), Iron);
		g.FillRectangle(Brushes.Black, 641, 65, 122, 22);
		g.FillRectangle(liquid, 646, 68, 115, 17);
		for (int i = 0; i < 9; i++) g.DrawLine(Pens.DarkOliveGreen, 655+i*11, 84, 657+i*11, i%4==0 ? 75 : 80);
		g.DrawLine(Pens.Honeydew, 658, 71, 720, 71);
		Collar(g, 646, 76, 26);
		Collar(g, 759, 76, 26);
		Lens(g, 813, 85, 6, Color.FromArgb(230, 82, 20));
		Bolt(g, 542, 103, 4);
		Bolt(g, 845, 281, 3.7f);
		Pipe(g, 548, 289, 175, 8);
		Pipe(g, 715, 291, 125, 6);
	}

	// Hand-cut overlapping flight feathers on the winged enamel crest, each with a folded edge.
	private static void Wing(Graphics g, float x, float y, int side)
	{
		var state = g.Save();
		g.TranslateTransform(x, y);
		g.ScaleTransform(side, 1);
		using var outline = new Pen(Iron, 3f);
		using var sun = new Pen(Glint, 1.3f);
		using var cut = new Pen(Shade, 1.25f);
		for (int i = 0; i < 5; i++)
		{
			float tx = 156 - i * 17 - i * i * 2, ty = -41 + i * 14;
			using var feather = new GraphicsPath();
			bool snapped = side < 0 && i == 0;
			if (snapped)
			{
				feather.AddBezier(8, -9, 41, -19, 90, -13, 133, -34);
				feather.AddLines(new Point[] { new(133,-34), new(125,-25), new(109,-19), new(123,-20),
					new(120,-15), new(130,-16), new(113,-9) });
				feather.AddBezier(113, -9, 86, 5, 48, 11, 12, 7);
			}
			else
			{
				if (side < 0 && i == 1) { tx = 101; ty = -12; }
				feather.AddBezier(8, 3*i-9, 32, -23+9*i, tx-37, ty+26, tx, ty);
				feather.AddBezier(tx, ty, tx-21, ty+30, 57, 17+i*3, 12, 7+i*3);
			}
			feather.CloseFigure();
			using var leaf = Gradient(ty-1, 59-i*10, Gold, Copper, Color.FromArgb(106, 62, 31), Shade);
			g.DrawPath(outline, feather);
			g.FillPath(leaf, feather);
			if (snapped)
			{
				g.DrawBezier(sun, 10, -8, 41, -18, 90, -12, 131, -32);
				g.DrawLines(sun, new Point[] { new(109,-18), new(122,-19), new(119,-15) });
				g.DrawBezier(cut, 25, 5, 52, 2, 84, 4, 112, -12);
			}
			else
			{
				g.DrawBezier(sun, 10, 3*i-8, 38, -18+i*8, tx-37, ty+25, tx-3, ty+3);
				g.DrawBezier(cut, 25, 5+i*3, 52, 2+i*5, tx-25, ty+23, tx-7, ty+7);
			}
		}
		g.Restore(state);
	}

	private static void Inspection(Graphics g)
	{
		Hose(g, 9, Verdigris, new Point(839,103), new Point(913,-12), new Point(966,137), new Point(1108,91));
		Hose(g, 6, Copper, new Point(878,102), new Point(887,41), new Point(997,67), new Point(1073,98));
		Hose(g, 7, Copper, new Point(1421,108), new Point(1505,39), new Point(1497,122), new Point(1656,46));
		Frame(g, 857, 86, 778, 219, 19);
		Inset(g, 861, 96, 52, 201, 8);
		Inset(g, 918, 103, 700, 187, 14);
		using var smoked = new Pen(Color.FromArgb(105, 109, 94, 59), 1.6f);
		g.DrawLine(smoked, 1041, 125, 1041, 266);
		g.DrawLine(smoked, 1327, 136, 1327, 255);
		Pipe(g, 879, 83, 307, 12);
		Pipe(g, 1242, 82, 380, 13);
		// A dangling cable and splices interrupt the long handrail.
		Hose(g, 5, Brass, new Point(958,85), new Point(1030,40), new Point(1053,115), new Point(1141,79));
		Collar(g, 945, 89, 19);
		Collar(g, 969, 89, 16);
		Collar(g, 1507, 88, 20);
		WatchPlate(g);
		Wing(g, 1239, 76, -1);
		Wing(g, 1239, 76, 1);
		BrokenStandard(g);
		using var bezel = Metal(44, 62);
		g.FillEllipse(Brushes.Black, 1207, 43, 66, 64);
		g.FillEllipse(bezel, 1209, 44, 61, 60);
		g.FillEllipse(Brushes.Black, 1214, 49, 51, 50);
		using var field = Gradient(49, 50, Verdigris, Color.FromArgb(21, 49, 41), Iron);
		g.FillEllipse(field, 1216, 51, 47, 46);
		for (int i = 0; i < 8; i++)
		{
			var state = g.Save();
			g.TranslateTransform(1239, 74);
			g.RotateTransform(i*45);
			int r = i % 2 == 0 ? 24 : 16;
			g.FillPolygon(Brushes.Wheat, new[] {new Point(0, -r), new Point(4, -6), new Point(0,0)});
			g.FillPolygon(Brushes.Peru, new[] {new Point(0, -r), new Point(-4,-6), new Point(0,0)});
			g.Restore(state);
		}
		Lens(g, 1239, 74, 5.5f, Color.DarkOrange);
		ChippedCompass(g);
		Lens(g, 883, 85, 7, Color.YellowGreen);
		Bolt(g, 917, 105, 4.5f);
		Bolt(g, 1617, 282, 4);
		Pipe(g, 925, 292, 186, 7);
		Pipe(g, 1466, 292, 149, 8);
	}

	private static void Chart(Graphics g)
	{
		Frame(g, 1645, 30, 274, 277, 24);
		Inset(g, 1659, 40, 247, 247, 11);
		// A folded survey strip and bell-mouthed eyepiece over the chart table.
		using var paper = Gradient(6, 33, Shade, Color.FromArgb(212, 160, 84), Color.FromArgb(145, 93, 51), Shade);
		g.FillPolygon(paper, new Point[] { new(1697,15), new(1706,10), new(1721,12), new(1724,17),
			new(1726,10), new(1746,7), new(1751,10), new(1768,8), new(1796,21), new(1841,17),
			new(1868,37), new(1694,37), new(1698,25), new(1695,23) });
		using var ink = new Pen(Color.FromArgb(162, 74, 45, 18), 1.4f);
		g.DrawCurve(ink, new[] {new Point(1710,26),new Point(1736,24),new Point(1765,31),new Point(1791,29),new Point(1828,33)});
		LastSurvey(g);
		Pipe(g, 1660, 33, 232, 9);
		var state = g.Save();
		g.TranslateTransform(1823, 27);
		g.RotateTransform(-7);
		Pipe(g, -41, -6, 59, 11);
		Pipe(g, 7, -9, 52, 17);
		Collar(g, 54, 0, 24);
		g.Restore(state);
		using var post = new LinearGradientBrush(new Point(1625,0), new Point(1658,0), Copper, Iron);
		g.FillRectangle(post, 1626, 88, 31, 215);
		Hose(g, 9, Brass, new Point(1646,279),new Point(1616,279),new Point(1656,118),new Point(1634,119));
		Hose(g, 6, Verdigris, new Point(1663,289),new Point(1617,276),new Point(1677,191),new Point(1634,131));
		Collar(g, 1639, 211, 22, 90);
		Collar(g, 1639, 258, 21, 91);
		// Caged oil lamp with a blown-glass chimney and a loop of dark wire.
		using var wire = new Pen(Iron, 4);
		g.DrawEllipse(wire, 1620, 19, 26, 31);
		using var cap = Metal(41, 18);
		g.FillPolygon(cap, new[] {new Point(1609,60),new Point(1623,41),new Point(1641,41),new Point(1657,60)});
		using var light = new LinearGradientBrush(new Point(1619,0), new Point(1648,0), Copper, Copper);
		light.InterpolationColors = new ColorBlend { Colors = new[] {Shade,Color.DarkOrange,Color.LightYellow,Color.Gold,Copper}, Positions = new[] {0f,.18f,.42f,.68f,1f} };
		g.FillEllipse(light, 1618, 56, 31, 45);
		g.DrawLine(wire, 1614, 57, 1619, 99);
		g.DrawLine(wire, 1650, 57, 1647, 98);
		g.DrawLine(ink, 1622, 61, 1644, 96);
		g.DrawLine(ink, 1644, 61, 1621, 96);
		Pipe(g, 1611, 55, 44, 6);
		Pipe(g, 1614, 96, 38, 10);
		using var bloom = new GraphicsPath();
		bloom.AddEllipse(1578, 23, 110, 110);
		using var flame = new PathGradientBrush(bloom) { CenterColor = Color.FromArgb(165, 255, 178, 40), SurroundColors = new[] {Color.FromArgb(0,249,123,16)} };
		g.FillPath(flame, bloom);
		Pipe(g, 1660, 286, 242, 11);
		Bolt(g, 1655, 112, 4);
		Bolt(g, 1909, 50, 5);
		Bolt(g, 1908, 282, 4);
		FieldRepairs(g);
		g.CompositingMode = CompositingMode.SourceCopy;
		g.FillRectangle(Brushes.Transparent, MapX + 1, MapY + 1, 235, 235);
	}
}
