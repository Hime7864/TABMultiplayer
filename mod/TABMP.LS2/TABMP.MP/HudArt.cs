using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// The mod's HUD art, made at run time from the game's own art (<see cref="GameArt"/>, read from the player's install)
/// so it matches the game: the minimap's command center marker and the other players' cursors
/// (the game's own art recoloured in the player's colour), and the mod's button icons (drawn here, in the style of
/// the HUD's white button icons: there is no trade or team icon in the game). Only System.Drawing: no engine types,
/// so the art can also be rendered outside the game (tools). Every method returns a new bitmap the caller owns.
/// </summary>
public static class HudArt
{
	public enum Glyph
	{
		Trade,
		Team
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

	// ------------------------------------------------------------------ shared launcher colours and logo

	public static readonly Color LText = Color.FromArgb(242, 235, 211);

	public static readonly Color LDim = Color.FromArgb(133, 128, 102);

	public static readonly Color LAccent = Color.FromArgb(232, 192, 96);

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

}
