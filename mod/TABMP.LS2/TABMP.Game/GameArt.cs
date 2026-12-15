using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Xml;

namespace TABMP.Game;

/// <summary>
/// The game's own art, read from the player's install (nothing of the game is shipped with the mod): sprites from the
/// texture atlases in ZXGame_Data\Images\&lt;folder&gt;\Atlas1_HQ.* (a zipped XML index, .dxatlas, and a DXT3/DXT5 DDS
/// page, .dat) and the cursor images in Cursors\. The mod recolours and composes them into its own HUD art
/// (<see cref="TABMP.MP.HudArt"/>); the bitmaps are cached and must not be disposed by callers.
/// </summary>
public static class GameArt
{
	private struct Entry
	{
		public int X;

		public int Y;

		public int W;

		public int H;

		/// <summary>Where the trimmed sprite sits in its original frame, and that frame's size (0: not trimmed).</summary>
		public int OX;

		public int OY;

		public int OW;

		public int OH;
	}

	/// <summary>The game folder (in the game the AppDomain's base; tools may point it elsewhere).</summary>
	public static string GameDir = AppDomain.CurrentDomain.BaseDirectory;

	private static readonly Dictionary<string, Dictionary<string, Entry>> _atlases = new Dictionary<string, Dictionary<string, Entry>>(StringComparer.OrdinalIgnoreCase);

	private static readonly Dictionary<string, Bitmap> _sprites = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);

	private static readonly object _lock = new object();

	private static string ImagesDir => Path.Combine(GameDir, "ZXGame_Data", "Images");

	/// <summary>Forgets the cached atlas indexes and sprites (after <see cref="GameDir"/> changed: the launcher's game folder).</summary>
	public static void Reset()
	{
		lock (_lock)
		{
			_atlases.Clear();
			_sprites.Clear();
		}
	}

	/// <summary>
	/// A whole-texture image of the game (not in an atlas: ZXGame_Data\Images\&lt;folder&gt;\&lt;hash&gt;.dxtexture, a PNG
	/// named by the engine's hash of the image's name, e.g. Terrains/TerrainSnowA or Backgrounds/Background_Sky), or
	/// null if it can't be read. Cached; don't dispose.
	/// </summary>
	public static Bitmap Texture(string folder, string name)
	{
		string key = "tex:" + folder + "/" + name;
		lock (_lock)
		{
			if (_sprites.TryGetValue(key, out var cached))
			{
				return cached;
			}
			Bitmap bitmap = null;
			string path = Path.Combine(ImagesDir, folder, Math.Abs(NameHash(name)) + ".dxtexture");
			try
			{
				using (Bitmap file = new Bitmap(new MemoryStream(File.ReadAllBytes(path))))
				{
					bitmap = new Bitmap(file.Width, file.Height, PixelFormat.Format32bppArgb);
					using Graphics g = Graphics.FromImage(bitmap);
					g.DrawImage(file, 0, 0, file.Width, file.Height);
				}
			}
			catch (Exception ex)
			{
				Log.Warn("Game art: the texture " + folder + "/" + name + " couldn't be read: " + ex.Message);
			}
			_sprites[key] = bitmap;
			return bitmap;
		}
	}

	/// <summary>The engine's name hash for texture files (DXHelper_HashCode.From: the 32-bit .NET Framework string hash,
	/// over the name's UTF-16 code units read two at a time, the string's terminating 0 included).</summary>
	private static int NameHash(string s)
	{
		int a = 352654597;
		int b = a;
		int i = 0;
		for (int left = s.Length; left > 0; left -= 4)
		{
			a = ((a << 5) + a + (a >> 27)) ^ Pair(s, i);
			if (left <= 2)
			{
				break;
			}
			b = ((b << 5) + b + (b >> 27)) ^ Pair(s, i + 2);
			i += 4;
		}
		return a + b * 1566083941;
	}

	/// <summary>Two UTF-16 code units as one little-endian int (past the end: 0, the terminator).</summary>
	private static int Pair(string s, int i)
	{
		int lo = (i < s.Length) ? s[i] : 0;
		int hi = (i + 1 < s.Length) ? s[i + 1] : 0;
		return lo | (hi << 16);
	}

	/// <summary>A sprite in its original frame (transparent where the atlas trimmed it), or null if it can't be read.</summary>
	public static Bitmap Sprite(string folder, string name)
	{
		string key = folder + "/" + name;
		lock (_lock)
		{
			if (_sprites.TryGetValue(key, out var cached))
			{
				return cached;
			}
			Bitmap bitmap = null;
			try
			{
				Dictionary<string, Entry> atlas = Atlas(folder);
				if (atlas != null && atlas.TryGetValue(name + ".png", out var e))
				{
					bitmap = Decode(Path.Combine(ImagesDir, folder, "Atlas1_HQ.dat"), e);
				}
				else
				{
					Log.Warn("Game art: " + key + " isn't in the game's atlas");
				}
			}
			catch (Exception ex)
			{
				Log.Warn("Game art: reading " + key + " failed: " + ex.Message);
			}
			_sprites[key] = bitmap;
			return bitmap;
		}
	}

	/// <summary>A cursor image of the game (Cursors\&lt;name&gt;Image.png) and its hot spot (from &lt;name&gt;.cur), or null.</summary>
	public static Bitmap Cursor(string name, out Point hotSpot)
	{
		hotSpot = Point.Empty;
		string key = "Cursors/" + name;
		string dir = Path.Combine(GameDir, "Cursors");
		try
		{
			byte[] cur = File.ReadAllBytes(Path.Combine(dir, name + ".cur"));
			// ICONDIR (6 bytes), then the first ICONDIRENTRY: width, height, colours, reserved, hot spot x, hot spot y
			if (cur.Length >= 14)
			{
				hotSpot = new Point(BitConverter.ToUInt16(cur, 10), BitConverter.ToUInt16(cur, 12));
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Game art: the hot spot of " + name + ".cur couldn't be read: " + ex.Message);
		}
		lock (_lock)
		{
			if (_sprites.TryGetValue(key, out var cached))
			{
				return cached;
			}
			Bitmap bitmap = null;
			try
			{
				using (Bitmap file = new Bitmap(Path.Combine(dir, name + "Image.png")))
				{
					bitmap = new Bitmap(file.Width, file.Height, PixelFormat.Format32bppArgb);
					using Graphics g = Graphics.FromImage(bitmap);
					g.DrawImage(file, 0, 0, file.Width, file.Height);
				}
			}
			catch (Exception ex2)
			{
				Log.Warn("Game art: the cursor " + name + " couldn't be read: " + ex2.Message);
			}
			_sprites[key] = bitmap;
			return bitmap;
		}
	}

	/// <summary>The sprite index of an atlas folder (cached; null if it can't be read).</summary>
	private static Dictionary<string, Entry> Atlas(string folder)
	{
		if (_atlases.TryGetValue(folder, out var cached))
		{
			return cached;
		}
		Dictionary<string, Entry> map = null;
		try
		{
			map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
			using ZipArchive zip = ZipFile.OpenRead(Path.Combine(ImagesDir, folder, "Atlas1_HQ.dxatlas"));
			foreach (ZipArchiveEntry z in zip.Entries)
			{
				using Stream s = z.Open();
				ReadIndex(s, map);
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Game art: the atlas index of " + folder + " couldn't be read: " + ex.Message);
			map = null;
		}
		_atlases[folder] = map;
		return map;
	}

	/// <summary>The index's sprites: each a Properties element of Simple n/x/y/w/h/oX/oY/oW/oH values.</summary>
	private static void ReadIndex(Stream s, Dictionary<string, Entry> map)
	{
		using XmlReader r = XmlReader.Create(s, new XmlReaderSettings { IgnoreComments = true, IgnoreWhitespace = true });
		string name = null;
		Entry e = default(Entry);
		while (r.Read())
		{
			if (r.NodeType == XmlNodeType.Element && r.Name == "Properties")
			{
				name = null;
				e = default(Entry);
			}
			else if (r.NodeType == XmlNodeType.Element && r.Name == "Simple")
			{
				string n = r.GetAttribute("name");
				string v = r.GetAttribute("value");
				if (n == "n")
				{
					name = v;
					continue;
				}
				int.TryParse(v, out var i);
				switch (n)
				{
				case "x": e.X = i; break;
				case "y": e.Y = i; break;
				case "w": e.W = i; break;
				case "h": e.H = i; break;
				case "oX": e.OX = i; break;
				case "oY": e.OY = i; break;
				case "oW": e.OW = i; break;
				case "oH": e.OH = i; break;
				}
			}
			else if (r.NodeType == XmlNodeType.EndElement && r.Name == "Properties" && name != null && e.W > 0 && e.H > 0)
			{
				map[name] = e;
				name = null;
			}
		}
	}

	/// <summary>Decodes a sprite's blocks from the DDS page (DXT3 or DXT5) into its original frame.</summary>
	private static Bitmap Decode(string dds, Entry e)
	{
		using FileStream f = new FileStream(dds, FileMode.Open, FileAccess.Read, FileShare.Read);
		byte[] header = new byte[128];
		if (f.Read(header, 0, 128) != 128 || BitConverter.ToUInt32(header, 0) != 0x20534444u)
		{
			throw new InvalidDataException("not a DDS file");
		}
		int pageW = BitConverter.ToInt32(header, 16);
		string fourCC = System.Text.Encoding.ASCII.GetString(header, 84, 4);
		bool dxt5 = fourCC == "DXT5";
		if (!dxt5 && fourCC != "DXT3")
		{
			throw new InvalidDataException("unsupported texture format " + fourCC);
		}
		return DecodeBlocks(f, 128, (pageW + 3) / 4 * 16, dxt5, e);
	}

	/// <summary>Decode a mapped top-level BC2/BC3 texture. The returned bitmap belongs to the caller.</summary>
	internal static Bitmap DecodeAtlas(Stream f, int pitch, Size size, bool dxt5) =>
		DecodeBlocks(f, 0, pitch, dxt5, new Entry { W = size.Width, H = size.Height });

	private static Bitmap DecodeBlocks(Stream f, int start, int pitch, bool dxt5, Entry e)
	{
		int fw = (e.OW > 0) ? e.OW : e.W;
		int fh = (e.OH > 0) ? e.OH : e.H;
		var bitmap = new Bitmap(fw, fh, PixelFormat.Format32bppArgb);
		try
		{
			var data = bitmap.LockBits(new Rectangle(0, 0, fw, fh), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
			try
			{
				ReadBlocks(f, start, pitch, dxt5, e, data);
			}
			finally
			{
				bitmap.UnlockBits(data);
			}
			return bitmap;
		}
		catch
		{
			bitmap.Dispose();
			throw;
		}
	}

	private static void ReadBlocks(Stream f, int start, int pitch, bool dxt5, Entry e, BitmapData data)
	{
		int fw = data.Width, fh = data.Height;
		// Four scan lines suffice, even for 16K sheets.
		int[] px = new int[4 * e.W];
		int bx0 = e.X / 4;
		int bx1 = (e.X + e.W - 1) / 4;
		byte[] row = new byte[(bx1 - bx0 + 1) * 16];
		int[] colors = new int[4];
		int[] alphas = new int[8];
		for (int by = e.Y / 4; by <= (e.Y + e.H - 1) / 4; by++)
		{
			f.Position = start + (long)by * pitch + bx0 * 16;
			int got = 0;
			while (got < row.Length)
			{
				int n = f.Read(row, got, row.Length - got);
				if (n <= 0)
				{
					throw new EndOfStreamException("the texture ends early");
				}
				got += n;
			}
			for (int bx = bx0; bx <= bx1; bx++)
			{
				int o = (bx - bx0) * 16;
				Palette(BitConverter.ToUInt16(row, o + 8), BitConverter.ToUInt16(row, o + 10), colors);
				uint idx = BitConverter.ToUInt32(row, o + 12);
				ulong abits = 0uL;
				if (dxt5)
				{
					AlphaPalette(row[o], row[o + 1], alphas);
					for (int k = 0; k < 6; k++)
					{
						abits |= (ulong)row[o + 2 + k] << (8 * k);
					}
				}
				for (int py = 0; py < 4; py++)
				{
					int sy = by * 4 + py - e.Y;
					if (sy < 0 || sy >= e.H)
					{
						continue;
					}
					for (int pxi = 0; pxi < 4; pxi++)
					{
						int sx = bx * 4 + pxi - e.X;
						if (sx < 0 || sx >= e.W)
						{
							continue;
						}
						int i = py * 4 + pxi;
						int a = dxt5 ? alphas[(int)((abits >> (3 * i)) & 7)] : (((row[o + (i >> 1)] >> ((i & 1) * 4)) & 0xF) * 17);
						px[py * e.W + sx] = (a << 24) | colors[(int)((idx >> (2 * i)) & 3)];
					}
				}
			}
			int first = Math.Max(0, -e.OX), end = Math.Min(e.W, fw - e.OX);
			for (int py = 0; py < 4 && end > first; py++)
			{
				int sy = by * 4 + py - e.Y;
				int dy = sy + e.OY;
				if ((uint)sy < (uint)e.H && (uint)dy < (uint)fh)
					Marshal.Copy(px, py * e.W + first, data.Scan0 + dy * data.Stride + (first + e.OX) * 4, end - first);
			}
		}
	}

	/// <summary>The four colours (RGB, no alpha) of a DXT colour block (always the four-colour mode in DXT3/5).</summary>
	private static void Palette(ushort c0, ushort c1, int[] p)
	{
		int r0 = ((c0 >> 11) & 31) * 255 / 31, g0 = ((c0 >> 5) & 63) * 255 / 63, b0 = (c0 & 31) * 255 / 31;
		int r1 = ((c1 >> 11) & 31) * 255 / 31, g1 = ((c1 >> 5) & 63) * 255 / 63, b1 = (c1 & 31) * 255 / 31;
		p[0] = (r0 << 16) | (g0 << 8) | b0;
		p[1] = (r1 << 16) | (g1 << 8) | b1;
		p[2] = ((2 * r0 + r1) / 3 << 16) | ((2 * g0 + g1) / 3 << 8) | ((2 * b0 + b1) / 3);
		p[3] = ((r0 + 2 * r1) / 3 << 16) | ((g0 + 2 * g1) / 3 << 8) | ((b0 + 2 * b1) / 3);
	}

	/// <summary>The eight alphas of a DXT5 alpha block.</summary>
	private static void AlphaPalette(int a0, int a1, int[] p)
	{
		p[0] = a0;
		p[1] = a1;
		if (a0 > a1)
		{
			for (int k = 1; k < 7; k++)
			{
				p[k + 1] = ((7 - k) * a0 + k * a1) / 7;
			}
			return;
		}
		for (int k = 1; k < 5; k++)
		{
			p[k + 1] = ((5 - k) * a0 + k * a1) / 5;
		}
		p[6] = 0;
		p[7] = 255;
	}
}
