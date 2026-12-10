using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// The picture of a freshly made survival map: the land the generator filled, seen from above as the game's view
/// shows it (isometric: a cell is twice as wide as tall), in detail - the theme's own ground textures, mountains with
/// light and shadow, water, forest as the theme's own trees, stone, iron and gold, oil, the infected as red dots by
/// strength, the doom villages, and the command centers as the game's colony medallions in the players' colours.
/// Up to 10 pixels per cell step (20 x 10 per cell), at most 4096 pixels wide. Read-only: it reads the generator's
/// layers before the game sets the map up and touches no game state or random stream.
/// </summary>
internal static class MapPicture
{
	/// <summary>Pixels per unit of a = x - y (a cell is 2 units wide and, at half scale, 1 unit tall).</summary>
	private const float MaxScale = 10f;

	private const int MaxWidth = 4096;

	/// <summary>The side of the ground texture samples (each texture scaled to this once).</summary>
	private const int Tex = 256;

	// what is on a cell
	private const byte None = 0;

	private const byte Tree = 1;

	private const byte Mountain = 2;

	private const byte Stone = 3;

	private const byte Iron = 4;

	private const byte Gold = 5;

	private const byte WaterObject = 6;

	// the ground
	private const byte Earth = 1;

	private const byte Grass = 2;

	private const byte Water = 3;

	private static bool _valuesLogged;

	/// <summary>Per theme: the ground textures for Earth and Grass (folder Terrains), the mountains', the water's and the forest floor's colours.</summary>
	private static (string earth, string grass, int rock, int water, int forest) Look(int theme)
	{
		return theme switch
		{
			1 => ("TerrainEarth_B", "Grass 1", Rgb(96, 90, 84), Rgb(40, 66, 80), Rgb(30, 44, 26)),
			2 => ("TerrainEarth_A", "GrassA", Rgb(110, 102, 90), Rgb(42, 80, 98), Rgb(34, 58, 28)),
			3 => ("TerrainSnowA", "TerrainEarth_AL", Rgb(150, 152, 160), Rgb(110, 146, 170), Rgb(58, 72, 66)),
			4 => ("TerrainSandA", "Grass 1", Rgb(140, 110, 80), Rgb(46, 88, 100), Rgb(70, 76, 40)),
			5 => ("Texture_FallenLeaves_SoftBase", "GrassA", Rgb(122, 112, 100), Rgb(40, 74, 92), Rgb(36, 52, 26)),
			6 => ("VOEarthTerrain", "VOGrassTerrain", Rgb(70, 66, 64), Rgb(76, 150, 64), Rgb(40, 42, 36)),
			_ => ("TerrainEarth_A", "GrassA", Rgb(104, 96, 86), Rgb(40, 74, 92), Rgb(34, 56, 28)),
		};
	}

	public static Bitmap Render(object level, int theme)
	{
		int n = Convert.ToInt32(Prop(level, "NCells"));
		float playable = Convert.ToSingle(Prop(level, "FactorPlayableArea") ?? 1f);
		object drawer = Prop(Prop(level, "Extension"), "MapDrawer");
		Array terrain = CellsOf(Prop(drawer, "LayerTerrain"));
		Array objects = CellsOf(Prop(drawer, "LayerObjects"));
		Array zombies = CellsOf(Prop(drawer, "LayerZombies"));
		IList extras = Prop(drawer, "ExtraEntities") as IList;
		if (n <= 0 || terrain == null)
		{
			Log.Warn("Map preview: the map's layers weren't found");
			return null;
		}
		LogValues(terrain, objects, zombies, n);
		// the layers as bytes (each distinct value is classified once)
		byte[] ground = new byte[n * n];
		byte[] thing = new byte[n * n];
		byte[] zed = new byte[n * n];
		Dictionary<string, byte> tClass = new Dictionary<string, byte>();
		Dictionary<string, byte> oClass = new Dictionary<string, byte>();
		// how many filled cells per screen column (a = x - y + n) and row (b = x + y), for the land's bounds
		int[] aCount = new int[2 * n];
		int[] bCount = new int[2 * n];
		int filled = 0;
		for (int x = 0; x < n; x++)
		{
			for (int y = 0; y < n; y++)
			{
				int k = y * n + x;
				string t = terrain.GetValue(x, y)?.ToString() ?? "";
				if (!tClass.TryGetValue(t, out var tc))
				{
					tc = (tClass[t] = GroundOf(t));
				}
				ground[k] = tc;
				string o = objects?.GetValue(x, y)?.ToString() ?? "";
				if (!oClass.TryGetValue(o, out var oc))
				{
					oc = (oClass[o] = ThingOf(o));
				}
				thing[k] = oc;
				string z = zombies?.GetValue(x, y)?.ToString();
				if (!string.IsNullOrEmpty(z) && z != "None")
				{
					// e.g. Weak2, Medium1, Strong3: the strength in the high bits, the count in the low ones
					int strength = z.StartsWith("Strong", StringComparison.Ordinal) ? 3 : (z.StartsWith("Medium", StringComparison.Ordinal) ? 2 : 1);
					int count = char.IsDigit(z[z.Length - 1]) ? Math.Max(1, z[z.Length - 1] - '0') : 1;
					zed[k] = (byte)((strength << 4) | Math.Min(count, 15));
				}
				// the land the generator filled (outside it there is bare ground only)
				if (zed[k] != 0 || (o.Length > 0 && o != "None"))
				{
					aCount[x - y + n]++;
					bCount[x + y]++;
					filled++;
				}
			}
		}
		int aMin;
		int aMax;
		int bMin;
		int bMax;
		if (filled < 100)
		{
			// nothing on the map: the playable square of the grid
			int p0 = (int)(n * (1f - playable) / 2f);
			aMin = -(n - 2 * p0);
			aMax = n - 2 * p0;
			bMin = 2 * p0;
			bMax = 2 * (n - p0);
		}
		else
		{
			// the bounds that hold all but a few stray cells (a mountain or two the generator left past the edge)
			int stray = filled / 400;
			Trim(aCount, stray, out aMin, out aMax);
			Trim(bCount, stray, out bMin, out bMax);
			aMin -= n;
			aMax -= n;
		}
		float a0 = aMin;
		float b0 = bMin;
		float aSpan = aMax + 1 - aMin;
		float bSpan = bMax + 2 - bMin;
		float scale = Math.Min(MaxScale, MaxWidth / Math.Max(1f, aSpan));
		int w = Math.Max(32, (int)Math.Round(aSpan * scale));
		int h = Math.Max(32, (int)Math.Round(bSpan * scale / 2f));
		var look = Look(theme);
		int[] earthTex = TextureSamples(look.earth);
		int[] grassTex = TextureSamples(look.grass) ?? earthTex;
		int[] rockTex = TextureSamples("TerrainRockyA");
		// one texture tile every 16 cells across
		float texStep = Tex / (32f * scale);
		int[] px = new int[w * h];
		for (int j = 0; j < h; j++)
		{
			float b = b0 + (j + 0.5f) * 2f / scale;
			int tv = (int)(j * texStep) & (Tex - 1);
			for (int i = 0; i < w; i++)
			{
				float a = a0 + (i + 0.5f) / scale;
				float cx = (a + b) / 2f;
				float cy = (b - a) / 2f;
				int gx = (int)Math.Floor(cx);
				int gy = (int)Math.Floor(cy);
				if (gx < 0 || gy < 0 || gx >= n || gy >= n)
				{
					continue;
				}
				int k = gy * n + gx;
				// where in the cell: 0 at its top corner, 2 at its bottom one
				float depth = (cx - gx) + (cy - gy);
				int tu = (int)(i * texStep) & (Tex - 1);
				int texel = tv * Tex + tu;
				int argb;
				switch (thing[k])
				{
				case Mountain:
				{
					// rock, lit from the top: a bright rim where the cell above isn't mountain, a dark face where the cell below isn't
					float lum = (rockTex != null) ? (0.75f + 0.9f * Lum(rockTex[texel])) : 1f;
					if (!Is(thing, n, gx - 1, gy - 1, Mountain) && depth < 0.7f)
					{
						lum *= 1.4f;
					}
					else if (!Is(thing, n, gx + 1, gy + 1, Mountain) && depth > 1.3f)
					{
						lum *= 0.5f;
					}
					else if (!Is(thing, n, gx + 1, gy, Mountain) || !Is(thing, n, gx, gy + 1, Mountain))
					{
						lum *= 0.8f;
					}
					argb = Scale(look.rock, lum);
					break;
				}
				case Tree:
					argb = Scale(look.forest, 0.8f + 0.5f * Lum(earthTex?[texel] ?? 0));
					break;
				case Stone:
					argb = Gem(Rgb(176, 172, 160), depth, cx - gx, cy - gy);
					break;
				case Iron:
					argb = Gem(Rgb(118, 140, 176), depth, cx - gx, cy - gy);
					break;
				case Gold:
					argb = Gem(Rgb(232, 190, 64), depth, cx - gx, cy - gy);
					break;
				case WaterObject:
					argb = WaterAt(look.water, thing, ground, n, gx, gy, depth, earthTex, texel);
					break;
				default:
					if (ground[k] == Water)
					{
						argb = WaterAt(look.water, thing, ground, n, gx, gy, depth, earthTex, texel);
						break;
					}
					argb = (ground[k] == Grass && grassTex != null) ? grassTex[texel] : (earthTex?[texel] ?? Rgb(96, 84, 60));
					argb = Scale(argb, 1.12f);
					// the mountains' shadow on the ground below them
					if (Is(thing, n, gx - 1, gy - 1, Mountain))
					{
						argb = Scale(argb, 0.62f);
					}
					else if (Is(thing, n, gx - 1, gy, Mountain) || Is(thing, n, gx, gy - 1, Mountain))
					{
						argb = Scale(argb, 0.8f);
					}
					break;
				}
				px[j * w + i] = argb;
			}
		}
		Bitmap bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
		BitmapData data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
		try
		{
			for (int r = 0; r < h; r++)
			{
				Marshal.Copy(px, r * w, data.Scan0 + r * data.Stride, w);
			}
		}
		finally
		{
			bitmap.UnlockBits(data);
		}
		// the cell's middle in the picture
		PointF At(float x, float y) => new PointF((x - y - a0) * scale, (x + y - b0) * scale / 2f);
		using (Graphics g = Graphics.FromImage(bitmap))
		{
			g.SmoothingMode = SmoothingMode.AntiAlias;
			g.InterpolationMode = InterpolationMode.HighQualityBicubic;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			DrawTrees(g, thing, n, theme, scale, At);
			DrawInfected(g, zed, n, scale, At);
			DrawExtras(g, extras, scale, At);
		}
		return bitmap;
	}

	/// <summary>Forest: one of the theme's own trees on every forest cell, back to front, each a little off the middle.</summary>
	private static void DrawTrees(Graphics g, byte[] thing, int n, int theme, float scale, Func<float, float, PointF> at)
	{
		List<Bitmap> sprites = new List<Bitmap>();
		try
		{
			int height = Math.Max(6, (int)Math.Round(3.4f * scale));
			foreach (string name in HudArt.ThemeTrees(theme))
			{
				Bitmap src = GameArt.Sprite("Vegetation", name);
				if (src == null)
				{
					continue;
				}
				int width = Math.Max(3, (int)Math.Round((double)height * src.Width / Math.Max(1, src.Height)));
				Bitmap small = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
				using (Graphics sg = Graphics.FromImage(small))
				{
					sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
					sg.PixelOffsetMode = PixelOffsetMode.HighQuality;
					sg.DrawImage(src, 0, 0, width, height);
				}
				sprites.Add(small);
			}
			if (sprites.Count == 0)
			{
				return;
			}
			// back to front: by x + y
			for (int sum = 0; sum <= 2 * (n - 1); sum++)
			{
				for (int x = Math.Max(0, sum - n + 1); x <= Math.Min(n - 1, sum); x++)
				{
					int y = sum - x;
					if (thing[y * n + x] != Tree)
					{
						continue;
					}
					uint hash = (uint)(x * 73856093) ^ (uint)(y * 19349663);
					hash ^= hash >> 13;
					hash *= 0x5bd1e995;
					Bitmap sprite = sprites[(int)(hash % (uint)sprites.Count)];
					PointF p = at(x + 0.5f + ((hash >> 8) & 0xFF) / 640f - 0.2f, y + 0.5f + ((hash >> 16) & 0xFF) / 640f - 0.2f);
					g.DrawImageUnscaled(sprite, (int)(p.X - sprite.Width / 2f), (int)(p.Y - sprite.Height * 0.9f));
				}
			}
		}
		finally
		{
			foreach (Bitmap sprite in sprites)
			{
				sprite.Dispose();
			}
		}
	}

	/// <summary>The infected: up to three dots per cell, bigger and redder the stronger the group.</summary>
	private static void DrawInfected(Graphics g, byte[] zed, int n, float scale, Func<float, float, PointF> at)
	{
		using SolidBrush weak = new SolidBrush(Color.FromArgb(225, 196, 76, 52));
		using SolidBrush medium = new SolidBrush(Color.FromArgb(235, 222, 46, 30));
		using SolidBrush strong = new SolidBrush(Color.FromArgb(245, 255, 28, 16));
		using Pen edge = new Pen(Color.FromArgb(160, 30, 6, 4), Math.Max(0.6f, scale * 0.08f));
		for (int y = 0; y < n; y++)
		{
			for (int x = 0; x < n; x++)
			{
				int z = zed[y * n + x];
				if (z == 0)
				{
					continue;
				}
				int strength = z >> 4;
				int count = Math.Min(3, z & 0xF);
				float r = scale * (0.22f + 0.08f * strength);
				SolidBrush brush = (strength == 3) ? strong : ((strength == 2) ? medium : weak);
				for (int c = 0; c < count; c++)
				{
					PointF p = at(x + 0.3f + 0.4f * ((c * 7 + x) % 3) / 2f, y + 0.3f + 0.4f * ((c * 5 + y) % 3) / 2f);
					g.FillEllipse(brush, p.X - r, p.Y - r * 0.8f, 2f * r, 1.6f * r);
					g.DrawEllipse(edge, p.X - r, p.Y - r * 0.8f, 2f * r, 1.6f * r);
				}
			}
		}
	}

	/// <summary>The command centers (the colony medallion, in each colony's colour in order), the doom villages and the oil.</summary>
	private static void DrawExtras(Graphics g, IList extras, float scale, Func<float, float, PointF> at)
	{
		if (extras == null)
		{
			return;
		}
		int colony = 0;
		List<(PointF at, int kind, int player)> marks = new List<(PointF, int, int)>();
		Dictionary<string, int> kinds = new Dictionary<string, int>();
		foreach (object item in extras)
		{
			if (!(item is DXEntity e))
			{
				continue;
			}
			string type = e.GetType().Name;
			string template = e.TemplateName ?? type;
			kinds.TryGetValue(type + "/" + template, out var k);
			kinds[type + "/" + template] = k + 1;
			bool cc = type == "CommandCenter";
			bool doom = template.IndexOf("Doom", StringComparison.OrdinalIgnoreCase) >= 0 && template.IndexOf("Building", StringComparison.OrdinalIgnoreCase) >= 0;
			bool oil = type == "OilSource";
			if (!cc && !doom && !oil)
			{
				continue;
			}
			marks.Add((at(e.CellX + 0.5f, e.CellY + 0.5f), cc ? 0 : (doom ? 1 : 2), cc ? colony++ : -1));
		}
		Log.Info("Map preview: extra entities: " + string.Join(", ", kinds.Select((KeyValuePair<string, int> kv) => kv.Key + " " + kv.Value)));
		// oil: a black pool with a sheen
		using (SolidBrush oil = new SolidBrush(Color.FromArgb(255, 10, 9, 8)))
		using (Pen sheen = new Pen(Color.FromArgb(220, 150, 140, 110), Math.Max(1f, scale * 0.15f)))
		{
			foreach (var m in marks.Where(m => m.kind == 2))
			{
				float r = Math.Max(2.5f, scale * 1.1f);
				g.FillEllipse(oil, m.at.X - r, m.at.Y - r * 0.55f, 2f * r, 1.1f * r);
				g.DrawEllipse(sheen, m.at.X - r, m.at.Y - r * 0.55f, 2f * r, 1.1f * r);
			}
		}
		// doom villages: a dark ground ringed in red
		using (SolidBrush dark = new SolidBrush(Color.FromArgb(200, 24, 8, 6)))
		using (Pen red = new Pen(Color.FromArgb(255, 226, 52, 30), Math.Max(1.5f, scale * 0.45f)))
		{
			foreach (var m in marks.Where(m => m.kind == 1))
			{
				float r = Math.Max(6f, scale * 5f);
				g.FillEllipse(dark, m.at.X - r, m.at.Y - r * 0.6f, 2f * r, 1.2f * r);
				g.DrawEllipse(red, m.at.X - r, m.at.Y - r * 0.6f, 2f * r, 1.2f * r);
			}
		}
		int s = Math.Max(12, (int)(scale * 5f));
		foreach (var m in marks.Where(m => m.kind == 0))
		{
			using Bitmap marker = HudArt.ColonyMarker(Pings.Colors[ColonyMap.ColonyColor(m.player)], s);
			g.DrawImage(marker, m.at.X - s / 2f, m.at.Y - s / 2f, s, s);
		}
	}

	/// <summary>Water: its colour, the ground's grain in it, a lighter shore where the cell above is dry.</summary>
	private static int WaterAt(int water, byte[] thing, byte[] ground, int n, int gx, int gy, float depth, int[] grain, int texel)
	{
		float lum = 0.85f + 0.3f * Lum(grain?[texel] ?? 0);
		bool dryAbove = gx > 0 && gy > 0 && ground[(gy - 1) * n + gx - 1] != Water && thing[(gy - 1) * n + gx - 1] != WaterObject;
		if (dryAbove && depth < 0.45f)
		{
			lum *= 1.45f;
		}
		return Scale(water, lum);
	}

	/// <summary>A mineral cell: lit at its top, a dark rim so the single deposits show.</summary>
	private static int Gem(int color, float depth, float fx, float fy)
	{
		float lum = 1.2f - 0.25f * depth;
		if (fx < 0.12f || fy < 0.12f || fx > 0.88f || fy > 0.88f)
		{
			lum *= 0.6f;
		}
		return Scale(color, lum);
	}

	private static bool Is(byte[] thing, int n, int x, int y, byte what)
	{
		return x >= 0 && y >= 0 && x < n && y < n && thing[y * n + x] == what;
	}

	private static byte GroundOf(string t)
	{
		string v = t.ToLowerInvariant();
		if (v.Contains("water") || v.Contains("lake") || v.Contains("river"))
		{
			return Water;
		}
		if (v.Contains("grass"))
		{
			return Grass;
		}
		return Earth;
	}

	private static byte ThingOf(string o)
	{
		string v = o.ToLowerInvariant();
		if (v.Length == 0 || v == "none")
		{
			return None;
		}
		if (v.Contains("gold"))
		{
			return Gold;
		}
		if (v.Contains("iron"))
		{
			return Iron;
		}
		if (v.Contains("stone"))
		{
			return Stone;
		}
		if (v.Contains("tree") || v.Contains("forest") || v.Contains("wood") || v.Contains("vegetation"))
		{
			return Tree;
		}
		if (v.Contains("mountain") || v.Contains("rock") || v.Contains("cliff"))
		{
			return Mountain;
		}
		if (v.Contains("water"))
		{
			return WaterObject;
		}
		return None;
	}

	/// <summary>A ground texture of the game scaled to <see cref="Tex"/> square, as ARGB values; null if it can't be read.</summary>
	private static int[] TextureSamples(string name)
	{
		Bitmap src = GameArt.Texture("Terrains", name);
		if (src == null)
		{
			return null;
		}
		using Bitmap small = new Bitmap(Tex, Tex, PixelFormat.Format32bppArgb);
		using (Graphics g = Graphics.FromImage(small))
		{
			g.InterpolationMode = InterpolationMode.HighQualityBicubic;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			// a quarter of the texture: its grain at the picture's scale
			g.DrawImage(src, new Rectangle(0, 0, Tex, Tex), 0, 0, src.Width / 2, src.Height / 2, GraphicsUnit.Pixel);
		}
		int[] samples = new int[Tex * Tex];
		BitmapData data = small.LockBits(new Rectangle(0, 0, Tex, Tex), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
		try
		{
			for (int r = 0; r < Tex; r++)
			{
				Marshal.Copy(data.Scan0 + r * data.Stride, samples, r * Tex, Tex);
			}
		}
		finally
		{
			small.UnlockBits(data);
		}
		return samples;
	}

	/// <summary>The first and last index of <paramref name="counts"/> once <paramref name="stray"/> counts are dropped from each end.</summary>
	private static void Trim(int[] counts, int stray, out int first, out int last)
	{
		first = 0;
		for (int sum = 0; first < counts.Length - 1; first++)
		{
			sum += counts[first];
			if (sum > stray)
			{
				break;
			}
		}
		last = counts.Length - 1;
		for (int sum = 0; last > first; last--)
		{
			sum += counts[last];
			if (sum > stray)
			{
				break;
			}
		}
	}

	private static int Rgb(int r, int g, int b)
	{
		return unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
	}

	/// <summary>0 to 1.</summary>
	private static float Lum(int argb)
	{
		return (((argb >> 16) & 0xFF) * 0.3f + ((argb >> 8) & 0xFF) * 0.59f + (argb & 0xFF) * 0.11f) / 255f;
	}

	private static int Scale(int argb, float f)
	{
		int r = Math.Min(255, (int)(((argb >> 16) & 0xFF) * f));
		int g = Math.Min(255, (int)(((argb >> 8) & 0xFF) * f));
		int b = Math.Min(255, (int)((argb & 0xFF) * f));
		return Rgb(r, g, b);
	}

	/// <summary>Once per run: the layers' distinct values with their counts (what the classes are matched on).</summary>
	private static void LogValues(Array terrain, Array objects, Array zombies, int n)
	{
		if (_valuesLogged)
		{
			return;
		}
		_valuesLogged = true;
		foreach (var (name, layer) in new (string, Array)[3] { ("terrain", terrain), ("objects", objects), ("zombies", zombies) })
		{
			if (layer == null)
			{
				continue;
			}
			Dictionary<string, int> counts = new Dictionary<string, int>();
			for (int x = 0; x < n; x++)
			{
				for (int y = 0; y < n; y++)
				{
					string v = layer.GetValue(x, y)?.ToString() ?? "null";
					counts.TryGetValue(v, out var c);
					counts[v] = c + 1;
				}
			}
			Log.Info("Map preview: " + name + " values: " + string.Join(", ", counts.Select((KeyValuePair<string, int> kv) => kv.Key + " " + kv.Value)));
		}
	}

	private static Array CellsOf(object layer)
	{
		return layer?.GetType().GetField("_Cells", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(layer) as Array;
	}

	private static object Prop(object o, string name)
	{
		if (o == null)
		{
			return null;
		}
		try
		{
			return o.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(o);
		}
		catch
		{
			return null;
		}
	}
}
