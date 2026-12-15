using System.Drawing;
using System.Drawing.Drawing2D;

namespace TABMP.MP;

internal static partial class HudBrass
{
	private static Color Dye(int rgb) => Color.FromArgb(rgb | unchecked((int)0xff000000));

	private static void Flake(Graphics g, int rgb, params Point[] edge)
	{
		using var paint = new SolidBrush(Dye(rgb));
		g.FillPolygon(paint, edge);
	}

	private static void Score(Graphics g, int rgb, float width, params Point[] stroke)
	{
		using var pen = new Pen(Dye(rgb), width) { LineJoin = LineJoin.Bevel };
		g.DrawLines(pen, stroke);
	}

	private static void Wire(Graphics g, params Point[] bends)
	{
		using var strand = new Pen(Dye(0x120e0c), 4) { LineJoin = LineJoin.Round };
		g.DrawLines(strand, bends);
		strand.Width = 1.6f;
		strand.Color = Dye(0xb4b396);
		g.DrawLines(strand, bends);
	}

	// A scrap of an old enamel sign, bolted across a split in the inspection rail.
	private static void WatchPlate(Graphics g)
	{
		var state = g.Save();
		g.TranslateTransform(1404, 63);
		g.RotateTransform(-4);
		Point[] patch = { new(0,4), new(7,-3), new(26,-3), new(32,-1), new(38,-4), new(77,-4),
			new(83,1), new(91,1), new(89,20), new(93,30), new(76,34), new(66,32), new(59,35),
			new(23,34), new(16,31), new(2,33), new(-2,23) };
		using var rim = new Pen(Iron, 5) { LineJoin = LineJoin.Bevel };
		using var enamel = Gradient(-5, 41, Dye(0x829482), Dye(0x354c46), Dye(0x192621), Dye(0x352418));
		g.DrawPolygon(rim, patch);
		g.FillPolygon(enamel, patch);
		Score(g, 0xc4b893, 1.5f, new(0,4), new(7,-2), new(26,-2), new(31,0));
		Score(g, 0x968262, 2, new(39,-3), new(62,-3), new(67,0), new(76,-3));
		Flake(g, 0x72341d, new(-1,22), new(8,11), new(9,18), new(18,21), new(11,23), new(20,31), new(3,33));
		Flake(g, 0x241713, new(0,24), new(5,18), new(15,29), new(5,32));
		Flake(g, 0x48251b, new(68,-3), new(76,-4), new(82,2), new(90,1), new(89,17),
			new(83,13), new(81,23), new(78,10), new(72,9), new(74,4));
		Score(g, 0xb47336, 2, new(68,1), new(75,3), new(74,8), new(77,9));
		Score(g, 0x7d7057, 1.4f, new(31,31), new(35,29), new(49,29));
		Bolt(g, 8, 7, 4.4f);
		Bolt(g, 83, 26, 3.6f);
		Flake(g, 0x100f0d, new(76,9), new(78,3), new(85,2), new(89,7), new(87,13), new(80,14));
		Flake(g, 0x978466, new(77,8), new(79,3), new(85,3), new(87,7), new(85,11), new(80,12));
		g.FillEllipse(Brushes.Black, 80, 5, 5, 5);
		g.FillEllipse(Brushes.Black, 6, 23, 6, 6);
		Score(g, 0xa5683e, 1.5f, new(6,28), new(9,30), new(12,28));

		// Uneven strokes scratched through the green, not a typeset counter.
		void Tally(int x, int y, int u, int v)
		{
			Score(g, 0x110e0a, 4, new(x + 1,y + 1), new(u + 1,v + 1));
			Score(g, 0xdedbb7, 2.2f, new(x,y), new(u,v));
		}
		Tally(18, 7, 19, 25);
		Tally(24, 5, 24, 23);
		Tally(30, 6, 29, 26);
		Tally(36, 4, 35, 24);
		Tally(15, 22, 39, 8);
		Tally(45, 7, 43, 25);
		Tally(51, 5, 50, 24);
		Tally(56, 6, 56, 26);
		Tally(62, 7, 63, 23);
		Tally(41, 24, 65, 9);
		Tally(71, 9, 70, 25);
		g.Restore(state);
	}

	private static void BrokenStandard(Graphics g)
	{
		// Three dragged cuts descend across the snapped wing. The burr catches the light
		// on the lower bank; dark residue has collected between the overlapping feathers.
		Flake(g, 0x36544a, new(1118,52), new(1132,56), new(1155,58), new(1140,63), new(1144,67),
			new(1128,64), new(1123,61), new(1135,57));
		Score(g, 0x95ac8f, 1.8f, new(1125,54), new(1139,57), new(1146,57));
		void Rake(int x, int y, int reach, int drop)
		{
			int u = x - reach, v = y + drop;
			Flake(g, 0x321215, new(x,y), new(x-5,y+11), new(u+10,v-6), new(u,v),
				new(u+8,v-11), new(u+4,v-10), new(x-11,y+6));
			Score(g, 0x941f11, 2.8f, new(x-4,y+5), new(x-12,y+13), new(u+5,v-5));
			Score(g, 0xe2d1a0, 1.6f, new(u+4,v-1), new(u+13,v-8), new(x-4,y+10));
		}
		Rake(1168, 57, 34, 23);
		Rake(1185, 58, 36, 32);
		Rake(1200, 61, 33, 34);
		Flake(g, 0x55150e, new(1155,77), new(1164,73), new(1159,83), new(1158,94), new(1155,86));
		Flake(g, 0x781910, new(1172,83), new(1181,79), new(1178,87), new(1176,98));
		Score(g, 0x32100c, 2.5f, new(1141,69), new(1130,65), new(1126,65));

		// The surviving wing is splinted with canvas and two twists of fence wire.
		Score(g, 0x171310, 4, new(1347,54), new(1337,65), new(1342,66), new(1324,87));
		Score(g, 0xe4c989, 1.5f, new(1349,54), new(1340,64), new(1345,66), new(1335,75));
		using var cloth = Gradient(48, 53, Dye(0x594939), Dye(0xe1d7ae), Dye(0xa99d7b), Dye(0x453528), Dye(0x291e1a));
		using var seam = new Pen(Iron, 3) { LineJoin = LineJoin.Bevel };
		void Bind(params Point[] fold)
		{
			g.DrawPolygon(seam, fold);
			g.FillPolygon(cloth, fold);
		}
		Bind(new(1295,58), new(1308,54), new(1326,84), new(1319,84), new(1315,93), new(1312,88), new(1306,91));
		Bind(new(1313,55), new(1325,54), new(1319,69), new(1311,83), new(1305,99), new(1303,90),
			new(1297,98), new(1298,86), new(1294,89), new(1296,81));
		Flake(g, 0x842419, new(1316,55), new(1321,55), new(1316,66), new(1307,77), new(1303,88), new(1302,82));
		Score(g, 0xece3bd, 1.7f, new(1297,81), new(1302,75), new(1314,56));
		Score(g, 0x70644b, 1.4f, new(1300,92), new(1300,99), new(1296,102));
		Wire(g, new(1324,55), new(1336,78), new(1332,81), new(1321,55), new(1326,51),
			new(1330,53), new(1322,60), new(1317,53), new(1321,43), new(1316,39));
		Wire(g, new(1330,53), new(1328,62), new(1322,74), new(1321,86));
	}

	private static void ChippedCompass(Graphics g)
	{
		Flake(g, 0x172021, new(1210,70), new(1213,60), new(1222,51), new(1220,57),
			new(1228,59), new(1223,63), new(1220,62), new(1217,71));
		Score(g, 0x86a088, 2, new(1211,69), new(1215,59), new(1222,52));
		Score(g, 0x0b0c0a, 2.6f, new(1215,59), new(1223,66), new(1220,69), new(1227,76));
		Score(g, 0xc6c6a4, 1.1f, new(1217,59), new(1225,66), new(1222,69), new(1227,74));
		Score(g, 0x101615, 2, new(1222,66), new(1230,64), new(1234,58));
		Flake(g, 0x421b14, new(1250,97), new(1257,91), new(1257,96), new(1267,85), new(1263,95), new(1250,103));
		Score(g, 0xd4aa70, 1.7f, new(1256,99), new(1263,94), new(1266,87));
	}

	private static void LastSurvey(Graphics g)
	{
		Score(g, 0xe3c288, 1.3f, new(1698,16), new(1707,11), new(1720,13), new(1723,19));
		Score(g, 0x673a1d, 1.3f, new(1724,16), new(1728,23), new(1727,34));
		Score(g, 0x6d2216, 2, new(1706,18), new(1719,30));
		Score(g, 0x6d2216, 1.7f, new(1705,30), new(1717,18));
		// A small dried print on the torn paper, tucked behind the rolled chart edge.
		Flake(g, 0x63180f, new(1744,23), new(1749,21), new(1754,23), new(1761,21), new(1763,26),
			new(1760,33), new(1751,36), new(1743,31), new(1735,26), new(1736,23), new(1741,24));
		using var blood = new Pen(Dye(0x72190f), 3.6f) { StartCap = LineCap.Round };
		g.DrawLine(blood, 1741, 14, 1746, 24);
		g.DrawLine(blood, 1748, 12, 1751, 24);
		g.DrawLine(blood, 1756, 13, 1756, 24);
		g.DrawLine(blood, 1764, 16, 1760, 24);
		Score(g, 0xa74926, 1.2f, new(1747,29), new(1752,27), new(1756,28));
		Score(g, 0x47130d, 1.8f, new(1757,30), new(1761,26), new(1760,24));
	}

	private static void FieldRepairs(Graphics g)
	{
		// A pulled joint where the copper feed passes behind the green accumulator.
		Wire(g, new(752,70), new(766,57), new(773,41), new(767,36), new(759,46), new(761,63),
			new(764,72), new(759,85), new(754,87), new(758,76), new(753,60), new(752,46));
		Wire(g, new(757,53), new(764,44), new(771,44), new(780,35), new(790,37));
		Flake(g, 0x381c10, new(674,90), new(705,88), new(700,92), new(687,93), new(692,95), new(679,94));
		Score(g, 0xd7c79a, 1.5f, new(680,94), new(685,92), new(699,91));

		// Swaged splice and a loose barb on the handrail.
		Wire(g, new(965,97), new(960,87), new(966,73), new(973,65), new(980,66), new(988,74), new(987,95));
		Wire(g, new(979,97), new(974,84), new(978,67), new(974,59), new(968,56));
		Score(g, 0x311d13, 3, new(1029,85), new(1059,88), new(1074,85));
		Score(g, 0xb58a60, 1.7f, new(1039,88), new(1056,90), new(1066,88));

		// A split pipe on the lamp standard, cinched against the post with a leather strap.
		var state = g.Save();
		g.TranslateTransform(1640, 169);
		g.RotateTransform(-12);
		using var hide = Gradient(-15, 32, Dye(0xb57c49), Dye(0x6b361f), Dye(0x371c14), Dye(0x603c2a));
		Point[] cuff = { new(-13,-12), new(11,-14), new(14,10), new(3,14), new(-13,11) };
		using var ink = new Pen(Iron, 3);
		g.DrawPolygon(ink, cuff);
		g.FillPolygon(hide, cuff);
		Score(g, 0xbd8e62, 1.5f, new(-12,-10), new(7,-12), new(10,-10));
		Score(g, 0x26120d, 2.5f, new(-13,4), new(3,1), new(10,3), new(13,1));
		Bolt(g, 5, -5, 3.6f);
		Wire(g, new(-12,12), new(14,5), new(13,10), new(-12,7), new(-14,11), new(-13,23));
		g.Restore(state);

		// Crushed ledge and bright torn edge of a soldered-on strip below the map.
		Flake(g, 0x151312, new(984,292), new(1008,290), new(1019,294), new(1037,292),
			new(1058,295), new(1025,298), new(1012,296), new(997,298));
		Score(g, 0x9b5730, 2.3f, new(986,293), new(1006,292), new(1014,295), new(1023,295));
		Score(g, 0xc0c0a1, 1.3f, new(1018,297), new(1039,295), new(1047,296));
		Flake(g, 0x231e18, new(1711,285), new(1765,285), new(1772,290), new(1766,298), new(1714,299));
		Flake(g, 0x546057, new(1713,286), new(1738,287), new(1742,289), new(1763,286),
			new(1769,290), new(1764,296), new(1716,297));
		Score(g, 0xc9c49e, 1.6f, new(1714,287), new(1736,288), new(1741,291), new(1754,288));
		Bolt(g, 1721, 292, 3.1f);
		Bolt(g, 1761, 291, 2.7f);
	}
}
