using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// The mod's HUD art, made at run time from the game's own art (<see cref="GameArt"/>, read from the player's install)
/// so it matches the game: the co-op panel's frame (the bottom bar's resource panel frame and its brass ornaments,
/// composed into one image of the panel's size), the minimap's command center marker and the other players' cursors
/// (the game's own art recoloured in the player's colour), and the mod's button icons (drawn here, in the style of
/// the HUD's white button icons: there is no trade or team icon in the game). Only System.Drawing: no engine types,
/// so the art can also be rendered outside the game (tools). Every method returns a new bitmap the caller owns.
/// </summary>
public static class HudArt
{
	/// <summary>The bottom bar art (GUIBackgroundControls, 3840 x 593) and the parts of it the panel is made of.</summary>
	private const string BarFolder = "Interface";

	private const string BarName = "GUIBackgroundControls";

	/// <summary>The resource panel's frame: left, inner left, inner right, right; its bottom band (the top is the same
	/// band flipped) and a middle band of plain frame and screen lines.</summary>
	private static readonly float[] SliceX = new float[4] { 3179f, 3239f, 3780f, 3840f };

	private const float BandTop = 548f;

	private const float BandBottom = 593f;

	private const float MidTop = 320f;

	private const float MidBottom = 470f;

	/// <summary>The frame's corner and band sizes in art pixels.</summary>
	public const float CornerW = 60f;

	public const float BandH = 45f;

	/// <summary>The bar's pressure gauge with its pipe housing, and the copper pipe coupling (art pixels).</summary>
	private static readonly RectangleF Gauge = new RectangleF(2703f, 98f, 160f, 90f);

	private static readonly RectangleF Coupling = new RectangleF(3628f, 189f, 190f, 40f);

	/// <summary>How far the ornaments stand above the panel's frame (art pixels): the image is this much taller.</summary>
	public const float OrnamentRise = 62f;

	public enum Glyph
	{
		Trade,
		Team
	}

	// ------------------------------------------------------------------ the panel frame

	/// <summary>
	/// The co-op panel's frame for a <paramref name="w"/> x <paramref name="h"/> pixel panel at the HUD's scale
	/// <paramref name="k"/> (screen pixels per art pixel): the resource panel's frame in nine pieces (fixed corners,
	/// stretched edges, the screen lines inside), the gauge on its top left and the pipe coupling on its top right. The
	/// image is <see cref="OrnamentRise"/> x k taller than the panel (the panel starts that far down). Without the
	/// game's art: a plain dark panel with a brass edge.
	/// </summary>
	public static Bitmap PanelFrame(int w, int h, float k)
	{
		int rise = (int)Math.Ceiling(OrnamentRise * k);
		Bitmap bitmap = new Bitmap(Math.Max(1, w), Math.Max(1, h + rise), PixelFormat.Format32bppArgb);
		using Graphics g = Graphics.FromImage(bitmap);
		g.InterpolationMode = InterpolationMode.HighQualityBicubic;
		g.PixelOffsetMode = PixelOffsetMode.HighQuality;
		g.SmoothingMode = SmoothingMode.AntiAlias;
		Bitmap bar = GameArt.Sprite(BarFolder, BarName);
		if (bar == null)
		{
			using (SolidBrush fill = new SolidBrush(Color.FromArgb(235, 22, 26, 16)))
			{
				g.FillRectangle(fill, 0, rise, w, h);
			}
			using Pen pen = new Pen(Color.FromArgb(200, 165, 120), Math.Max(2f, 6f * k));
			g.DrawRectangle(pen, pen.Width / 2f, rise + pen.Width / 2f, w - pen.Width, h - pen.Width);
			return bitmap;
		}
		using ImageAttributes clamp = new ImageAttributes();
		clamp.SetWrapMode(WrapMode.TileFlipXY);
		float cw = Math.Min(CornerW * k, w / 2f);
		float bh = Math.Min(BandH * k, h / 2f);
		for (int i = 0; i < 3; i++)
		{
			float sy = (i == 1) ? MidTop : BandTop;
			float sh = ((i == 1) ? MidBottom : BandBottom) - sy;
			float dy = rise + ((i == 0) ? 0f : ((i == 1) ? bh : (h - bh)));
			float dh = (i == 1) ? (h - 2f * bh) : bh;
			for (int j = 0; j < 3; j++)
			{
				float dx = (j == 0) ? 0f : ((j == 1) ? cw : (w - cw));
				float dw = (j == 1) ? (w - 2f * cw) : cw;
				if (dw <= 0f || dh <= 0f)
				{
					continue;
				}
				Rectangle src = Rectangle.Round(new RectangleF(SliceX[j], sy, SliceX[j + 1] - SliceX[j], sh));
				// the top band is the bottom one upside down
				PointF[] dest = (i == 0)
					? new PointF[3] { new PointF(dx, dy + dh), new PointF(dx + dw, dy + dh), new PointF(dx, dy) }
					: new PointF[3] { new PointF(dx, dy), new PointF(dx + dw, dy), new PointF(dx, dy + dh) };
				g.DrawImage(bar, dest, src, GraphicsUnit.Pixel, clamp);
			}
		}
		// the coupling sits on the top edge at the right, the gauge on the top left corner
		float cpW = Coupling.Width * k;
		float cpH = Coupling.Height * k;
		if (w > cw * 2f + cpW + Gauge.Width * k)
		{
			g.DrawImage(bar, new RectangleF(w - cw - cpW, rise - cpH * 0.45f, cpW, cpH), Coupling, GraphicsUnit.Pixel);
		}
		float gW = Gauge.Width * k;
		float gH = Gauge.Height * k;
		g.DrawImage(bar, new RectangleF(cw * 0.35f, rise + 22f * k - gH, gW, gH), Gauge, GraphicsUnit.Pixel);
		return bitmap;
	}

	// ------------------------------------------------------------------ recoloured game art

	/// <summary>
	/// The minimap's command center marker: the game's own minimap colony icon (a gold medallion with a black castle)
	/// with its gold turned into the player's colour, <paramref name="size"/> pixels square. Without the game's art, a
	/// drawn medallion of the same kind.
	/// </summary>
	public static Bitmap ColonyMarker(Color color, int size)
	{
		Bitmap src = GameArt.Sprite("Icons", "IconMinimapColony");
		Bitmap bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
		using (Graphics g = Graphics.FromImage(bitmap))
		{
			g.InterpolationMode = InterpolationMode.HighQualityBicubic;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			g.SmoothingMode = SmoothingMode.AntiAlias;
			if (src != null)
			{
				g.DrawImage(src, new Rectangle(0, 0, size, size));
			}
			else
			{
				DrawMedallion(g, size);
			}
		}
		Recolour(bitmap, color, 0.62f);
		return bitmap;
	}

	/// <summary>A gold medallion with a dark rim and a black castle (the minimap colony icon's look).</summary>
	private static void DrawMedallion(Graphics g, int size)
	{
		float s = size;
		using (SolidBrush rim = new SolidBrush(Color.FromArgb(255, 20, 16, 8)))
		{
			g.FillEllipse(rim, s * 0.03f, s * 0.03f, s * 0.94f, s * 0.94f);
		}
		using (LinearGradientBrush gold = new LinearGradientBrush(new PointF(0f, s * 0.1f), new PointF(0f, s * 0.9f), Color.FromArgb(255, 250, 220, 90), Color.FromArgb(255, 200, 140, 20)))
		{
			g.FillEllipse(gold, s * 0.09f, s * 0.09f, s * 0.82f, s * 0.82f);
		}
		using SolidBrush black = new SolidBrush(Color.FromArgb(255, 10, 8, 4));
		// a keep with two towers and battlements
		g.FillRectangle(black, s * 0.30f, s * 0.42f, s * 0.40f, s * 0.36f);
		g.FillRectangle(black, s * 0.22f, s * 0.34f, s * 0.12f, s * 0.44f);
		g.FillRectangle(black, s * 0.66f, s * 0.34f, s * 0.12f, s * 0.44f);
		g.FillPolygon(black, new PointF[3] { new PointF(s * 0.40f, s * 0.42f), new PointF(s * 0.50f, s * 0.20f), new PointF(s * 0.60f, s * 0.42f) });
		g.FillPolygon(black, new PointF[3] { new PointF(s * 0.20f, s * 0.34f), new PointF(s * 0.28f, s * 0.22f), new PointF(s * 0.36f, s * 0.34f) });
		g.FillPolygon(black, new PointF[3] { new PointF(s * 0.64f, s * 0.34f), new PointF(s * 0.72f, s * 0.22f), new PointF(s * 0.80f, s * 0.34f) });
	}

	/// <summary>
	/// Another player's cursor: the game's own arrow cursor in their colour, <paramref name="height"/> pixels high, and
	/// its hot spot in that image. Without the game's cursor, a drawn arrow of the same shape and colours.
	/// </summary>
	public static Bitmap PlayerCursor(Color color, int height, out PointF hotSpot)
	{
		Bitmap src = GameArt.Cursor("CursorArrow", out var hot);
		if (src == null)
		{
			return DrawnCursor(color, height, out hotSpot);
		}
		float f = (float)height / src.Height;
		int w = Math.Max(1, (int)Math.Round(src.Width * f));
		Bitmap bitmap = new Bitmap(w, height, PixelFormat.Format32bppArgb);
		using (Graphics g = Graphics.FromImage(bitmap))
		{
			g.InterpolationMode = InterpolationMode.HighQualityBicubic;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			g.DrawImage(src, new Rectangle(0, 0, w, height));
		}
		Recolour(bitmap, color, 0.55f);
		// the .cur's hot spot, unless it falls outside the arrow in the image (then the arrow's tip: its topmost pixel)
		if (hot.X >= src.Width || hot.Y >= src.Height || src.GetPixel(hot.X, hot.Y).A < 64)
		{
			hot = Tip(src);
		}
		hotSpot = new PointF(hot.X * f, hot.Y * f);
		return bitmap;
	}

	/// <summary>The topmost (then leftmost) clearly opaque pixel: an arrow cursor's tip.</summary>
	private static Point Tip(Bitmap b)
	{
		for (int y = 0; y < b.Height; y++)
		{
			for (int x = 0; x < b.Width; x++)
			{
				if (b.GetPixel(x, y).A >= 128)
				{
					return new Point(x, y);
				}
			}
		}
		return Point.Empty;
	}

	/// <summary>A gold-and-colour arrow with a black outline, tip at the top left (when the game's cursor is missing).</summary>
	private static Bitmap DrawnCursor(Color color, int height, out PointF hotSpot)
	{
		float s = height / 21f;
		Bitmap bitmap = new Bitmap((int)Math.Ceiling(14f * s) + 2, height + 2, PixelFormat.Format32bppArgb);
		PointF[] arrow = new PointF[7]
		{
			new PointF(0f, 0f), new PointF(0f, 17f), new PointF(4f, 13.5f), new PointF(7f, 20f),
			new PointF(10f, 18.8f), new PointF(7.2f, 12.4f), new PointF(12.4f, 12.4f)
		};
		for (int i = 0; i < arrow.Length; i++)
		{
			arrow[i] = new PointF(1f + arrow[i].X * s, 1f + arrow[i].Y * s);
		}
		using (Graphics g = Graphics.FromImage(bitmap))
		{
			g.SmoothingMode = SmoothingMode.AntiAlias;
			using (SolidBrush brush = new SolidBrush(color))
			{
				g.FillPolygon(brush, arrow);
			}
			using Pen pen = new Pen(Color.Black, Math.Max(1.2f, 1.3f * s / 1.35f)) { LineJoin = LineJoin.Round };
			g.DrawPolygon(pen, arrow);
		}
		hotSpot = new PointF(1f, 1f);
		return bitmap;
	}

	/// <summary>
	/// Turns the coloured (gold, brass) pixels of a bitmap into <paramref name="color"/>, keeping their light and shade:
	/// a pixel as bright as <paramref name="mid"/> gets the colour itself, darker ones a darker colour, brighter ones
	/// go towards white. Black, grey and white pixels (outlines, the castle) are kept.
	/// </summary>
	private static void Recolour(Bitmap bitmap, Color color, float mid)
	{
		Rectangle rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
		BitmapData data = bitmap.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
		int[] px = new int[bitmap.Width * bitmap.Height];
		try
		{
			for (int y = 0; y < bitmap.Height; y++)
			{
				Marshal.Copy(data.Scan0 + y * data.Stride, px, y * bitmap.Width, bitmap.Width);
			}
			for (int i = 0; i < px.Length; i++)
			{
				int p = px[i];
				int a = (p >> 24) & 0xFF;
				int r = (p >> 16) & 0xFF;
				int gr = (p >> 8) & 0xFF;
				int b = p & 0xFF;
				int max = Math.Max(r, Math.Max(gr, b));
				int min = Math.Min(r, Math.Min(gr, b));
				if (a == 0 || max < 24)
				{
					continue;
				}
				float sat = (float)(max - min) / max;
				// how much of the pixel is "metal colour": none below 15% saturation, all above 35%
				float amount = Math.Max(0f, Math.Min(1f, (sat - 0.15f) / 0.2f));
				if (amount <= 0f)
				{
					continue;
				}
				float t = (0.30f * r + 0.59f * gr + 0.11f * b) / 255f / mid;
				float nr = Shade(color.R, t);
				float ng = Shade(color.G, t);
				float nb = Shade(color.B, t);
				int or = (int)(r + (nr - r) * amount);
				int og = (int)(gr + (ng - gr) * amount);
				int ob = (int)(b + (nb - b) * amount);
				px[i] = (a << 24) | (Clamp(or) << 16) | (Clamp(og) << 8) | Clamp(ob);
			}
			for (int y = 0; y < bitmap.Height; y++)
			{
				Marshal.Copy(px, y * bitmap.Width, data.Scan0 + y * data.Stride, bitmap.Width);
			}
		}
		finally
		{
			bitmap.UnlockBits(data);
		}
	}

	private static float Shade(int c, float t)
	{
		if (t <= 1f)
		{
			return c * t;
		}
		return c + (255 - c) * Math.Min(1f, (t - 1f) / 0.6f);
	}

	private static int Clamp(int v)
	{
		return (v < 0) ? 0 : ((v > 255) ? 255 : v);
	}

	// ------------------------------------------------------------------ the progress bar

	/// <summary>The HUD's green glass bar (Interface/ButtonBar, 1168 x 318): where its glass is, and where its slices are cut.</summary>
	private static readonly Rectangle BarGlass = new Rectangle(176, 110, 822, 196);

	private const int BarLeftCap = 176;

	/// <summary>The right end is cut before the pipe on top, so the pipe isn't stretched.</summary>
	private const int BarRightCap = 870;

	/// <summary>
	/// The HUD's glass bar at <paramref name="width"/> x <paramref name="height"/>, for a progress bar: its brass ends
	/// kept in proportion (only the middle is stretched), its glass made see-through so a bar drawn under it shows as
	/// the glass lighting up. <paramref name="glass"/>: the glass in the picture's pixels (draw the progress there,
	/// under the picture). Null if the game's art can't be read.
	/// </summary>
	public static Bitmap ProgressBar(int width, int height, out RectangleF glass)
	{
		glass = RectangleF.Empty;
		Bitmap src = GameArt.Sprite("Interface", "ButtonBar");
		if (src == null || width < 8 || height < 4)
		{
			return null;
		}
		// the glass see-through: its green and dark pixels (the brass rims, orange, stay solid)
		using Bitmap clear = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
		using (Graphics g = Graphics.FromImage(clear))
		{
			g.DrawImage(src, 0, 0, src.Width, src.Height);
		}
		BitmapData data = clear.LockBits(new Rectangle(0, 0, clear.Width, clear.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
		try
		{
			int[] row = new int[clear.Width];
			for (int y = BarGlass.Top; y < Math.Min(clear.Height, BarGlass.Bottom); y++)
			{
				IntPtr line = data.Scan0 + y * data.Stride;
				Marshal.Copy(line, row, 0, row.Length);
				for (int x = BarGlass.Left; x < Math.Min(clear.Width, BarGlass.Right); x++)
				{
					int c = row[x];
					int r = (c >> 16) & 0xFF;
					int gr = (c >> 8) & 0xFF;
					if (gr >= r - 6)
					{
						row[x] = (c & 0x00FFFFFF) | (100 << 24);
					}
				}
				Marshal.Copy(row, 0, line, row.Length);
			}
		}
		finally
		{
			clear.UnlockBits(data);
		}
		float s = (float)height / src.Height;
		int left = (int)Math.Round(BarLeftCap * s);
		int right = (int)Math.Round((src.Width - BarRightCap) * s);
		if (left + right >= width)
		{
			// too short to keep the ends: the whole bar stretched
			left = (int)(width * (float)BarLeftCap / src.Width);
			right = (int)(width * (float)(src.Width - BarRightCap) / src.Width);
		}
		Bitmap bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
		using (Graphics g = Graphics.FromImage(bitmap))
		{
			g.InterpolationMode = InterpolationMode.HighQualityBicubic;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			using ImageAttributes clamp = new ImageAttributes();
			clamp.SetWrapMode(WrapMode.TileFlipXY);
			g.DrawImage(clear, new Rectangle(0, 0, left, height), 0, 0, BarLeftCap, src.Height, GraphicsUnit.Pixel, clamp);
			g.DrawImage(clear, new Rectangle(left, 0, width - left - right, height), BarLeftCap, 0, BarRightCap - BarLeftCap, src.Height, GraphicsUnit.Pixel, clamp);
			g.DrawImage(clear, new Rectangle(width - right, 0, right, height), BarRightCap, 0, src.Width - BarRightCap, src.Height, GraphicsUnit.Pixel, clamp);
		}
		// the glass: from the left cap to its right edge inside the right end
		float glassRight = width - (src.Width - BarGlass.Right) * ((float)right / (src.Width - BarRightCap));
		glass = RectangleF.FromLTRB(left, BarGlass.Top * s, glassRight, BarGlass.Bottom * s);
		return bitmap;
	}

	// ------------------------------------------------------------------ map theme pictures

	/// <summary>Per map theme (the game's theme numbers, 1 = BR ... 6 = VO): its ground textures and its trees.</summary>
	private static readonly (string[] ground, string[] trees)[] Themes = new (string[], string[])[7]
	{
		(new string[0], new string[0]),
		// 1 BR, the dark moorland
		(new string[2] { "TerrainEarth_B", "TerrainEarth_A" }, new string[5] { "Pine_A", "DeadTree_A", "Tree_C", "Tree_E", "BushB" }),
		// 2 TM, the peaceful lowlands (temperate)
		(new string[2] { "GrassA", "Grass 1" }, new string[6] { "Tree_A", "Tree_B", "Tree_D", "Tree_F", "Tree_G", "Bush1" }),
		// 3 AL, the frozen highlands (alpine)
		(new string[2] { "TerrainSnowA", "TerrainEarth_AL" }, new string[6] { "TreeSnowA", "TreeSnowB", "TreeSnowC", "TreeSnowD", "TreeSnowE", "BushSnowA" }),
		// 4 DS, the desolated wasteland
		(new string[1] { "TerrainSandA" }, new string[6] { "TreeDesert_A", "TreeDesert_B", "TreeDesert_C", "TreeDesert_E", "TreeDesert_G", "BushDryA" }),
		// 5 FA, the deep forest
		(new string[1] { "Texture_FallenLeaves_SoftBase" }, new string[6] { "TreeFall_A", "TreeFall_B", "TreeFall_C", "TreeFall_D", "TreeAutumnA", "GrassHerbFall1" }),
		// 6 VO, the caustic lands
		(new string[2] { "VOEarthTerrain", "VOGrassTerrain" }, new string[6] { "VODeadTreeA", "VODeadTreeB", "VODeadTreeC", "VODeadTreeE", "VODeadTreeG", "VODeadTreeI" })
	};

	/// <summary>The vegetation sprites (atlas Vegetation) of a map theme; empty for an unknown theme.</summary>
	internal static string[] ThemeTrees(int theme)
	{
		return (theme >= 1 && theme < Themes.Length) ? Themes[theme].trees : new string[0];
	}

	/// <summary>
	/// A picture of a map theme, <paramref name="width"/> x <paramref name="height"/>: the theme's own ground texture with
	/// a stand of its own trees (the game's art, the same scatter every time), darker at the edges and at the bottom so
	/// text over it reads. Null for an unknown theme or when the game's art can't be read.
	/// </summary>
	public static Bitmap ThemeImage(int theme, int width, int height)
	{
		if (theme < 1 || theme >= Themes.Length || width < 8 || height < 8)
		{
			return null;
		}
		Bitmap ground = null;
		foreach (string name in Themes[theme].ground)
		{
			ground = GameArt.Texture("Terrains", name);
			if (ground != null)
			{
				break;
			}
		}
		if (ground == null)
		{
			return null;
		}
		Bitmap bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
		using Graphics g = Graphics.FromImage(bitmap);
		g.InterpolationMode = InterpolationMode.HighQualityBicubic;
		g.PixelOffsetMode = PixelOffsetMode.HighQuality;
		g.SmoothingMode = SmoothingMode.AntiAlias;
		// the ground, tiled
		float tile = Math.Max(16f, height * 0.6f);
		float tw = tile * ground.Width / Math.Max(1, ground.Height);
		for (float y = 0f; y < height; y += tile)
		{
			for (float x = 0f; x < width; x += tw)
			{
				g.DrawImage(ground, x, y, tw + 1f, tile + 1f);
			}
		}
		// a stand of trees, back to front, the same every time
		Random rnd = new Random(theme * 7919);
		string[] trees = Themes[theme].trees;
		var placed = new System.Collections.Generic.List<(float x, float y, Bitmap b, float h)>();
		int count = 10 + width / 40;
		for (int i = 0; i < count; i++)
		{
			Bitmap tree = GameArt.Sprite("Vegetation", trees[rnd.Next(trees.Length)]);
			if (tree == null)
			{
				continue;
			}
			// two stands at the sides and a few at the back; a clearing in the middle (where a colony would stand)
			float u = (float)rnd.NextDouble();
			float x = (u < 0.5f) ? (u * 0.76f - 0.05f) : (0.29f + u * 0.76f);
			// the tree's foot, from the back (upper) third down to the bottom edge
			float foot = 0.42f + (float)rnd.NextDouble() * 0.62f;
			float size = height * (0.34f + (float)rnd.NextDouble() * 0.22f) * (0.75f + 0.45f * foot);
			placed.Add((x * width, foot * height, tree, size));
		}
		placed.Sort((a, b) => a.y.CompareTo(b.y));
		foreach (var t in placed)
		{
			float h = t.h;
			float w = h * t.b.Width / Math.Max(1, t.b.Height);
			g.DrawImage(t.b, t.x - w / 2f, t.y - h, w, h);
		}
		// vignette and a darker bottom for the caption
		using (GraphicsPath edge = new GraphicsPath())
		{
			edge.AddEllipse(-width * 0.25f, -height * 0.35f, width * 1.5f, height * 1.7f);
			using PathGradientBrush vignette = new PathGradientBrush(edge)
			{
				CenterColor = Color.FromArgb(0, 0, 0, 0),
				SurroundColors = new Color[1] { Color.FromArgb(170, 0, 0, 0) }
			};
			g.FillRectangle(vignette, 0, 0, width, height);
		}
		using (LinearGradientBrush bottom = new LinearGradientBrush(new PointF(0f, height * 0.55f), new PointF(0f, height + 1f), Color.FromArgb(0, 0, 0, 0), Color.FromArgb(200, 0, 0, 0)))
		{
			g.FillRectangle(bottom, 0f, height * 0.55f, width, height * 0.45f + 1f);
		}
		return bitmap;
	}

	// ------------------------------------------------------------------ the mod's own icons

	/// <summary>
	/// One of the mod's button icons, <paramref name="size"/> pixels square: a white silhouette with a soft dark shadow,
	/// like the HUD's own button icons (the command center, repair, mayor buttons).
	/// </summary>
	public static Bitmap Icon(Glyph glyph, int size)
	{
		Bitmap mask = new Bitmap(size, size, PixelFormat.Format32bppArgb);
		using (Graphics g = Graphics.FromImage(mask))
		{
			g.SmoothingMode = SmoothingMode.AntiAlias;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			DrawGlyph(g, glyph, size);
		}
		Bitmap bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
		using (Graphics g2 = Graphics.FromImage(bitmap))
		{
			g2.SmoothingMode = SmoothingMode.AntiAlias;
			// the shadow: the silhouette in black, spread a little and offset down
			using (ImageAttributes shadow = new ImageAttributes())
			{
				shadow.SetColorMatrix(new ColorMatrix(new float[5][]
				{
					new float[5] { 0f, 0f, 0f, 0f, 0f },
					new float[5] { 0f, 0f, 0f, 0f, 0f },
					new float[5] { 0f, 0f, 0f, 0f, 0f },
					new float[5] { 0f, 0f, 0f, 0.16f, 0f },
					new float[5] { 0f, 0f, 0f, 0f, 1f }
				}));
				float d = Math.Max(1f, size / 40f);
				for (int dx = -2; dx <= 2; dx++)
				{
					for (int dy = -1; dy <= 3; dy++)
					{
						g2.DrawImage(mask, new Rectangle((int)Math.Round(dx * d), (int)Math.Round(dy * d), size, size), 0, 0, size, size, GraphicsUnit.Pixel, shadow);
					}
				}
			}
			g2.DrawImage(mask, 0, 0, size, size);
		}
		mask.Dispose();
		return bitmap;
	}

	/// <summary>The glyph in white (the back figures of the team in light grey), inside a 12% margin.</summary>
	private static void DrawGlyph(Graphics g, Glyph glyph, int size)
	{
		float s = size;
		using SolidBrush white = new SolidBrush(Color.White);
		switch (glyph)
		{
		case Glyph.Trade:
		{
			// two arrows passing each other: supplies going one way, supplies coming the other
			using GraphicsPath right = Arrow(s * 0.12f, s * 0.86f, s * 0.33f, s * 0.15f, s * 0.36f, s * 0.22f);
			using GraphicsPath left = Arrow(s * 0.88f, s * 0.14f, s * 0.67f, s * 0.15f, s * 0.36f, s * 0.22f);
			g.FillPath(white, right);
			g.FillPath(white, left);
			break;
		}
		case Glyph.Team:
		{
			using (SolidBrush grey = new SolidBrush(Color.FromArgb(255, 205, 205, 200)))
			{
				Bust(g, grey, s * 0.27f, s * 0.20f, s * 0.36f);
				Bust(g, grey, s * 0.73f, s * 0.20f, s * 0.36f);
			}
			// the front figure, cut out of the two behind it so it stands apart
			CompositingMode mode = g.CompositingMode;
			g.CompositingMode = CompositingMode.SourceCopy;
			using (SolidBrush clear = new SolidBrush(Color.Transparent))
			{
				Bust(g, clear, s * 0.50f, s * 0.215f, s * 0.50f, s * 0.055f);
			}
			g.CompositingMode = mode;
			Bust(g, white, s * 0.50f, s * 0.215f, s * 0.50f);
			break;
		}
		}
	}

	/// <summary>
	/// A horizontal arrow from <paramref name="x0"/> (the tail) towards <paramref name="tip"/> (left or right) at
	/// height <paramref name="cy"/>: a shaft <paramref name="shaft"/> thick, a head <paramref name="head"/> tall and
	/// <paramref name="headLen"/> long.
	/// </summary>
	private static GraphicsPath Arrow(float x0, float tip, float cy, float shaft, float head, float headLen)
	{
		float dir = (tip > x0) ? 1f : -1f;
		float neck = tip - dir * headLen;
		GraphicsPath path = new GraphicsPath();
		path.AddPolygon(new PointF[7]
		{
			new PointF(x0, cy - shaft / 2f),
			new PointF(neck, cy - shaft / 2f),
			new PointF(neck, cy - head / 2f),
			new PointF(tip, cy),
			new PointF(neck, cy + head / 2f),
			new PointF(neck, cy + shaft / 2f),
			new PointF(x0, cy + shaft / 2f)
		});
		return path;
	}

	private static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
	{
		GraphicsPath path = new GraphicsPath();
		float d = r * 2f;
		path.AddArc(x, y, d, d, 180f, 90f);
		path.AddArc(x + w - d, y, d, d, 270f, 90f);
		path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
		path.AddArc(x, y + h - d, d, d, 90f, 90f);
		path.CloseFigure();
		return path;
	}

	/// <summary>A head and shoulders centred at <paramref name="cx"/>, the head's top at <paramref name="top"/>,
	/// <paramref name="width"/> across the shoulders; <paramref name="grow"/> widens it (for cutting a gap).</summary>
	private static void Bust(Graphics g, Brush brush, float cx, float top, float width, float grow = 0f)
	{
		float head = width * 0.48f;
		g.FillEllipse(brush, cx - head / 2f - grow, top - grow, head + 2f * grow, head + 2f * grow);
		float shoulderTop = top + head * 1.08f;
		float sh = width * 0.62f;
		using GraphicsPath body = new GraphicsPath();
		body.AddArc(cx - width / 2f - grow, shoulderTop - grow, width + 2f * grow, sh * 2f + 2f * grow, 180f, 180f);
		body.CloseFigure();
		g.FillPath(brush, body);
	}

	// ------------------------------------------------------------------ the loading screen (the launcher's look)

	/// <summary>The launcher's palette (Styles.xaml): window, card, brass rim, gold, HUD green.</summary>
	public static readonly Color LBg = Color.FromArgb(18, 20, 12);

	public static readonly Color LText = Color.FromArgb(242, 235, 211);

	public static readonly Color LSub = Color.FromArgb(189, 180, 145);

	public static readonly Color LDim = Color.FromArgb(133, 128, 102);

	public static readonly Color LAccent = Color.FromArgb(232, 192, 96);

	public static readonly Color LLine = Color.FromArgb(58, 52, 36);

	public static readonly Color LHud = Color.FromArgb(205, 230, 120);

	public static readonly Color LHudLo = Color.FromArgb(110, 154, 44);

	/// <summary>The mod's logo (the launcher's, embedded in this dll), or null.</summary>
	public static Bitmap Logo()
	{
		using System.IO.Stream s = typeof(HudArt).Assembly.GetManifestResourceStream("TABMP.logo.png");
		if (s == null)
		{
			return null;
		}
		using Bitmap file = new Bitmap(s);
		Bitmap bitmap = new Bitmap(file.Width, file.Height, PixelFormat.Format32bppArgb);
		using Graphics g = Graphics.FromImage(bitmap);
		g.DrawImage(file, 0, 0, file.Width, file.Height);
		return bitmap;
	}

	/// <summary>
	/// The loading screen's backdrop, <paramref name="width"/> x <paramref name="height"/>: the main menu's own
	/// landscape (sky, three rows of hills and trees, the ground, the game's Backgrounds), darkened towards the launcher's
	/// window colour with a vignette, so the card and the logo over it read. Without the game's art: the plain gradient.
	/// </summary>
	public static Bitmap LoadBackdrop(int width, int height)
	{
		width = Math.Max(8, width);
		height = Math.Max(8, height);
		Bitmap bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
		using Graphics g = Graphics.FromImage(bitmap);
		g.InterpolationMode = InterpolationMode.HighQualityBicubic;
		g.PixelOffsetMode = PixelOffsetMode.HighQuality;
		g.SmoothingMode = SmoothingMode.AntiAlias;
		using (LinearGradientBrush plain = new LinearGradientBrush(new Point(0, 0), new Point(width, height), Color.FromArgb(23, 27, 16), Color.FromArgb(21, 18, 11)))
		{
			g.FillRectangle(plain, 0, 0, width, height);
		}
		// back to front; each layer spans the width, its foot on the bottom edge (the sky fills the picture)
		string[] layers = new string[5] { "Background_Sky", "Background_Row3", "Background_Row2", "Background_Row1", "Background_Ground" };
		for (int i = 0; i < layers.Length; i++)
		{
			Bitmap layer = GameArt.Texture("Backgrounds", layers[i]);
			if (layer == null)
			{
				continue;
			}
			float lw = width;
			float lh = lw * layer.Height / Math.Max(1, layer.Width);
			if (i == 0 && lh < height)
			{
				lh = height;
				lw = lh * layer.Width / Math.Max(1, layer.Height);
			}
			g.DrawImage(layer, (width - lw) / 2f, (i == 0) ? 0f : (height - lh), lw, lh);
		}
		using (SolidBrush shade = new SolidBrush(Color.FromArgb(115, LBg)))
		{
			g.FillRectangle(shade, 0, 0, width, height);
		}
		using (GraphicsPath edge = new GraphicsPath())
		{
			edge.AddEllipse(-width * 0.2f, -height * 0.25f, width * 1.4f, height * 1.5f);
			using PathGradientBrush vignette = new PathGradientBrush(edge)
			{
				CenterColor = Color.FromArgb(0, LBg),
				SurroundColors = new Color[1] { Color.FromArgb(230, 8, 9, 5) }
			};
			g.FillRectangle(vignette, 0, 0, width, height);
		}
		using (LinearGradientBrush bottom = new LinearGradientBrush(new PointF(0f, height * 0.7f), new PointF(0f, height + 1f), Color.FromArgb(0, 0, 0, 0), Color.FromArgb(170, 8, 9, 5)))
		{
			g.FillRectangle(bottom, 0f, height * 0.7f, width, height * 0.3f + 1f);
		}
		return bitmap;
	}

	/// <summary>
	/// A launcher card, <paramref name="w"/> x <paramref name="h"/> at <paramref name="u"/> pixels per 1080p pixel: the
	/// dark olive panel with its brass rim (lighter at the top), a dark inner line and a faint gold sheen along the top.
	/// </summary>
	public static Bitmap LauncherCard(int w, int h, float u)
	{
		w = Math.Max(8, w);
		h = Math.Max(8, h);
		Bitmap bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
		using Graphics g = Graphics.FromImage(bitmap);
		g.SmoothingMode = SmoothingMode.AntiAlias;
		g.PixelOffsetMode = PixelOffsetMode.HighQuality;
		float rim = Math.Max(1.5f, 2.5f * u);
		float r = Math.Max(3f, 8f * u);
		RectangleF outer = new RectangleF(rim / 2f, rim / 2f, w - rim, h - rim);
		using (GraphicsPath body = Rounded(outer, r))
		{
			// every brush spans the whole card (a gradient brush repeats past its ends)
			using (LinearGradientBrush fill = new LinearGradientBrush(new PointF(-1f, -1f), new PointF(w + 1f, h + 1f), Color.FromArgb(242, 31, 36, 22), Color.FromArgb(242, 24, 28, 17)))
			{
				g.FillPath(fill, body);
			}
			// a faint gold sheen under the top edge
			g.SetClip(body);
			using (LinearGradientBrush sheen = new LinearGradientBrush(new PointF(0f, -1f), new PointF(0f, h * 0.35f + 1f), Color.FromArgb(30, LAccent), Color.FromArgb(0, LAccent)))
			{
				g.FillRectangle(sheen, 0f, 0f, w, h * 0.35f);
			}
			g.ResetClip();
			using (LinearGradientBrush brass = new LinearGradientBrush(new PointF(0f, -1f), new PointF(0f, h + 1f), Color.FromArgb(154, 122, 64), Color.FromArgb(94, 72, 38)))
			{
				using Pen pen = new Pen(brass, rim);
				g.DrawPath(pen, body);
			}
		}
		float inset = rim * 1.5f;
		using (GraphicsPath inner = Rounded(new RectangleF(inset, inset, w - 2f * inset, h - 2f * inset), Math.Max(2f, r - rim)))
		{
			using Pen line = new Pen(Color.FromArgb(160, 10, 11, 6), Math.Max(1f, u));
			g.DrawPath(line, inner);
		}
		return bitmap;
	}

	/// <summary>The loading bar's liquid: the frames of its loop, its sheen, its leading glow and its stage marks.</summary>
	public const int LiquidW = 256, LiquidH = 64, ShineW = 384;

	/// <summary>
	/// The loading bar's liquid, prerendered as <paramref name="frames"/> frames of a loop (LiquidW x LiquidH each, seamless
	/// left to right and from the last frame back to the first): the HUD's green, lighter where three slow waves of
	/// different lengths meet - each leaning its own way and running at its own speed, so the liquid churns rather than
	/// slides -, darker towards the bottom, with a soft light along the top like a liquid's surface. The bar tiles it,
	/// scrolls it and fades from one frame to the next.
	/// </summary>
	public static Bitmap[] LiquidFrames(int frames)
	{
		Bitmap[] result = new Bitmap[frames];
		int[] px = new int[LiquidW * LiquidH];
		for (int f = 0; f < frames; f++)
		{
			double t = 2.0 * Math.PI * f / frames;
			for (int y = 0; y < LiquidH; y++)
			{
				double v = y / (double)(LiquidH - 1);
				double body = Math.Max(0.45, 1.0 - 0.55 * Math.Pow((v - 0.38) / 0.62, 2));
				double surface = Math.Exp(-Math.Pow((v - 0.16) / 0.07, 2));
				for (int x = 0; x < LiquidW; x++)
				{
					double u = 2.0 * Math.PI * x / LiquidW;
					double w1 = Math.Sin(2 * u + 2.2 * v + t);
					double w2 = Math.Sin(5 * u - 5.0 * v - 2 * t + 1.3);
					double w3 = Math.Sin(9 * u + 10.7 * v + 3 * t + 2.1);
					double k = Clamp01(0.5 + 0.24 * w1 + 0.16 * w2 + 0.08 * w3);
					double r = (LHudLo.R + (LHud.R - LHudLo.R) * (0.1 + 0.8 * k)) * body;
					double g = (LHudLo.G + (LHud.G - LHudLo.G) * (0.1 + 0.8 * k)) * body;
					double b = (LHudLo.B + (LHud.B - LHudLo.B) * (0.1 + 0.8 * k)) * body;
					double light = 0.26 * surface * (0.75 + 0.25 * w2);
					r += (255 - r) * light;
					g += (255 - g) * light;
					b += (235 - b) * light;
					px[y * LiquidW + x] = Argb(255, r, g, b);
				}
			}
			result[f] = FromPixels(px, LiquidW, LiquidH);
		}
		return result;
	}

	/// <summary>
	/// The liquid's sheen (ShineW x LiquidH, seamless left to right; drawn additively, black adds nothing): thin bright
	/// ripples that wander up and down, scrolled against the liquid so the light seems to move inside it.
	/// </summary>
	public static Bitmap LiquidShine()
	{
		int[] px = new int[ShineW * LiquidH];
		for (int y = 0; y < LiquidH; y++)
		{
			double v = y / (double)(LiquidH - 1);
			double env = Math.Exp(-Math.Pow((v - 0.45) / 0.3, 2));
			for (int x = 0; x < ShineW; x++)
			{
				double u = 2.0 * Math.PI * x / ShineW;
				double a = Math.Pow(Math.Max(0, Math.Sin(3 * u + 1.4 * Math.Sin(u + 3.5 * v))), 12);
				double c = Math.Pow(Math.Max(0, Math.Sin(7 * u - 2.6 * v + 0.8)), 24) * 0.6;
				double i = (a + c) * env * 0.55;
				px[y * ShineW + x] = Argb(255, 220 * i, 255 * i, 170 * i);
			}
		}
		return FromPixels(px, ShineW, LiquidH);
	}

	/// <summary>The liquid's leading edge (48 x LiquidH, additive): a warm glow brightest near its right side.</summary>
	public static Bitmap LiquidHead()
	{
		const int w = 48;
		int[] px = new int[w * LiquidH];
		for (int y = 0; y < LiquidH; y++)
		{
			double v = y / (double)(LiquidH - 1);
			double env = Math.Exp(-Math.Pow((v - 0.42) / 0.38, 2));
			for (int x = 0; x < w; x++)
			{
				double i = Math.Exp(-Math.Pow((x - 34) / 11.0, 2)) * env * 0.8;
				px[y * w + x] = Argb(255, LAccent.R * i + 30 * i, LAccent.G * i + 30 * i, LAccent.B * i);
			}
		}
		return FromPixels(px, w, LiquidH);
	}

	/// <summary>A stage mark on the bar (4 x LiquidH): a fine groove - a dark line with a faint light one beside it, fading at its ends.</summary>
	public static Bitmap BarTick()
	{
		const int w = 4;
		int[] px = new int[w * LiquidH];
		for (int y = 0; y < LiquidH; y++)
		{
			double v = y / (double)(LiquidH - 1);
			double fade = Math.Min(1.0, Math.Min(v, 1 - v) / 0.18);
			px[y * w] = Argb(110 * fade, 0, 0, 0);
			px[y * w + 1] = Argb(70 * fade, 0, 0, 0);
			px[y * w + 2] = Argb(45 * fade, 255, 255, 220);
			px[y * w + 3] = 0;
		}
		return FromPixels(px, w, LiquidH);
	}

	private static double Clamp01(double x) => x < 0 ? 0 : (x > 1 ? 1 : x);

	private static int Argb(double a, double r, double g, double b)
	{
		int A = (int)Math.Max(0, Math.Min(255, a)), R = (int)Math.Max(0, Math.Min(255, r)), G = (int)Math.Max(0, Math.Min(255, g)), B = (int)Math.Max(0, Math.Min(255, b));
		return (A << 24) | (R << 16) | (G << 8) | B;
	}

	private static Bitmap FromPixels(int[] px, int w, int h)
	{
		Bitmap bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
		BitmapData data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
		try
		{
			for (int y = 0; y < h; y++)
			{
				System.Runtime.InteropServices.Marshal.Copy(px, y * w, data.Scan0 + y * data.Stride, w);
			}
		}
		finally
		{
			bitmap.UnlockBits(data);
		}
		return bitmap;
	}

	/// <summary>A rounded rectangle path.</summary>
	private static GraphicsPath Rounded(RectangleF r, float radius)
	{
		float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
		GraphicsPath p = new GraphicsPath();
		p.AddArc(r.X, r.Y, d, d, 180f, 90f);
		p.AddArc(r.Right - d, r.Y, d, d, 270f, 90f);
		p.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
		p.AddArc(r.X, r.Bottom - d, d, d, 90f, 90f);
		p.CloseFigure();
		return p;
	}
}
