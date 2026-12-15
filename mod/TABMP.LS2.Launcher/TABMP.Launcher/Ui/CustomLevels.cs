using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;

namespace TABMP.Launcher.Ui;

/// <summary>A custom level found on this PC: its file and what its header says.</summary>
internal sealed class CustomLevel
{
	/// <summary>The full path of the level's .TABLevel file (what the game is started with).</summary>
	public string Path;

	/// <summary>The level's title, author and description, as the game's own custom level window shows them (English).</summary>
	public string Title = "";

	public string Author = "";

	public string Description = "";

	/// <summary>The difficulty the author gave it (the game's ZXModFileCustomLevel.TDifficulty name, e.g. "VeryHard").</summary>
	public string Difficulty = "";

	/// <summary>The level's map theme (the game's ZXMapThemeType, 1-6), or 0 when the level leaves it to the player.</summary>
	public int Theme;

	/// <summary>The Steam Workshop item the level came from; 0 for a level in the player's own CustomLevels folder.</summary>
	public ulong WorkshopId;

	/// <summary>The level's preview picture (a PNG), or null.</summary>
	public byte[] Preview;

	public bool Workshop => WorkshopId != 0;

	/// <summary>The difficulty in words ("Very hard").</summary>
	public string DifficultyText
	{
		get
		{
			// the game's own spelling of this one
			string d = Difficulty == "Accesible" ? "Accessible" : Difficulty ?? "";
			StringBuilder sb = new StringBuilder();
			foreach (char c in d)
			{
				if (char.IsUpper(c) && sb.Length > 0)
				{
					sb.Append(' ').Append(char.ToLowerInvariant(c));
				}
				else
				{
					sb.Append(c);
				}
			}
			return sb.ToString();
		}
	}
}

/// <summary>What a custom level's scripts do that matters for co-op (read from the level itself, <see cref="CustomLevels.Traits"/>).</summary>
internal sealed class CustomLevelTraits
{
	/// <summary>The level has no map of its own: the game makes a random survival map for it each time.</summary>
	public bool RandomMap;

	/// <summary>Windows the level's scripts open during the game (not its opening or ending ones): all of them, and those that ask for a choice.</summary>
	public int Windows;

	public int Choices;

	/// <summary>Windows the level opens when it starts (its start script's), before the game is sent to the other players.</summary>
	public int Opening;
}

/// <summary>
/// The custom levels on this PC, for the Game setup page: the levels made in the game's editor (the CustomLevels
/// folder beside the save folder) and the Steam Workshop items installed for the game. A level is a .TABLevel file: a
/// ZIP with two password-protected XML entries, "Info" (the header: title, author, difficulty, theme, preview) and
/// "Data" (the level). The password comes from the file's name, as the game's reader (DXVision's
/// ZipSerializer.ReadCrypted) makes it. Texts that start with "@" are keys into the Strings.csv in the level's folder.
/// </summary>
internal static class CustomLevels
{
	/// <summary>The extension of a level file, and the name every Workshop item's level file has.</summary>
	public const string Extension = ".TABLevel";

	public const string WorkshopFile = "CustomLevel.TABLevel";

	/// <summary>The game's Steam app id (its Workshop items are in steamapps\workshop\content\644930).</summary>
	public const string SteamAppId = "644930";

	/// <summary>The game's theme codes by theme type (ZXMapThemeType's names).</summary>
	private static readonly string[] ThemeCodes = { "None", "BR", "TM", "AL", "DS", "FA", "VO" };

	private static readonly uint[] Crc = MakeCrc();

	/// <summary>The folder of the player's own levels: "CustomLevels" beside the game's save folder; null if that isn't known.</summary>
	public static string LocalDir(string saveDir)
	{
		try
		{
			string parent = string.IsNullOrEmpty(saveDir) ? null : Path.GetDirectoryName(saveDir.TrimEnd('\\', '/'));
			return string.IsNullOrEmpty(parent) ? null : Path.Combine(parent, "CustomLevels");
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// The game's Workshop folder in the Steam library the game is installed in
	/// (library\steamapps\common\They Are Billions -> library\steamapps\workshop\content\644930); null if it can't be worked out.
	/// </summary>
	public static string WorkshopDir(string gameDir)
	{
		try
		{
			string common = string.IsNullOrEmpty(gameDir) ? null : Path.GetDirectoryName(gameDir.TrimEnd('\\', '/'));
			string steamApps = string.IsNullOrEmpty(common) ? null : Path.GetDirectoryName(common);
			return string.IsNullOrEmpty(steamApps) ? null : Path.Combine(steamApps, "workshop", "content", SteamAppId);
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// The Workshop item a level file belongs to (it is ...\644930\&lt;item id&gt;\CustomLevel.TABLevel), or 0 for any
	/// other file. The game side (Session.HostCustomLevel) tells them apart the same way.
	/// </summary>
	public static ulong WorkshopIdOf(string path)
	{
		try
		{
			if (!string.Equals(Path.GetFileName(path), WorkshopFile, StringComparison.OrdinalIgnoreCase))
			{
				return 0;
			}
			string item = Path.GetDirectoryName(path);
			string app = Path.GetDirectoryName(item);
			return Path.GetFileName(app) == SteamAppId && ulong.TryParse(Path.GetFileName(item), out ulong id) ? id : 0;
		}
		catch
		{
			return 0;
		}
	}

	/// <summary>Every level found (the player's own, then the Workshop's), by title. Levels that can't be read are left out.</summary>
	public static List<CustomLevel> Find(string saveDir, string gameDir)
	{
		List<string> files = new List<string>();
		try
		{
			string local = LocalDir(saveDir);
			if (local != null && Directory.Exists(local))
			{
				files.AddRange(Directory.GetFiles(local, "*" + Extension, SearchOption.AllDirectories));
			}
		}
		catch (Exception ex)
		{
			LauncherLog.Warn("Custom levels: the CustomLevels folder couldn't be listed: " + ex.Message);
		}
		try
		{
			string workshop = WorkshopDir(gameDir);
			if (workshop != null && Directory.Exists(workshop))
			{
				files.AddRange(Directory.GetDirectories(workshop).Select(d => Path.Combine(d, WorkshopFile)).Where(File.Exists));
			}
		}
		catch (Exception ex)
		{
			LauncherLog.Warn("Custom levels: the Workshop folder couldn't be listed: " + ex.Message);
		}
		List<CustomLevel> levels = new List<CustomLevel>();
		foreach (string file in files)
		{
			CustomLevel level = Read(file);
			if (level != null)
			{
				levels.Add(level);
			}
			else
			{
				LauncherLog.Warn("Custom levels: " + file + " couldn't be read (not a level file, or renamed since it was made)");
			}
		}
		return levels.OrderBy(l => l.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
	}

	/// <summary>Reads a level file's header; null if the file isn't there or isn't a level the game could read.</summary>
	public static CustomLevel Read(string path)
	{
		try
		{
			if (string.IsNullOrEmpty(path) || !File.Exists(path))
			{
				return null;
			}
			string xml = Entry(path, "Info");
			if (xml == null || xml.IndexOf("ZX.ZXFileInfo", StringComparison.Ordinal) < 0)
			{
				return null;
			}
			string folder = Path.GetDirectoryName(path);
			string[] strings = null;
			CustomLevel level = new CustomLevel
			{
				Path = path,
				Title = Text(folder, Value(xml, "Title"), ref strings),
				Description = Text(folder, Value(xml, "Description"), ref strings),
				Author = Value(xml, "Author") ?? "",
				Difficulty = Value(xml, "Difficulty") ?? "",
				Theme = Math.Max(0, Array.IndexOf(ThemeCodes, Value(xml, "MapThemeType") ?? "None")),
				WorkshopId = WorkshopIdOf(path)
			};
			if (level.Title.Length == 0)
			{
				level.Title = Path.GetFileNameWithoutExtension(path);
			}
			try
			{
				string png = Value(xml, "PreviewImage");
				level.Preview = string.IsNullOrEmpty(png) ? null : Convert.FromBase64String(png);
			}
			catch
			{
				level.Preview = null;
			}
			return level;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// What the level's scripts do that matters for co-op, from the level itself (its "Data" entry, a few megabytes of
	/// XML: call it off the UI thread); null if it can't be read.
	/// </summary>
	public static CustomLevelTraits Traits(string path)
	{
		try
		{
			string xml = Entry(path, "Data");
			if (xml == null)
			{
				return null;
			}
			// the scripts the level runs at its start and at its end sit together, before the user variables: their windows
			// open before the game is sent to the other players, or after it has ended
			int first = xml.IndexOf("<Complex name=\"ScriptOnGameStart\">", StringComparison.Ordinal);
			int last = first < 0 ? -1 : xml.IndexOf("<Collection name=\"UserVariables\"", first, StringComparison.Ordinal);
			if (last < 0)
			{
				first = last = 0;
			}
			string[] windows =
			{
				"type=\"ZX.Editor.ZXAction_ChooseOption, TheyAreBillions\"",
				"type=\"ZX.Editor.ZXAction_ShowWindow, TheyAreBillions\"",
				// giving resources, units or technologies with a window
				"<Simple name=\"ShowWindow\" value=\"True\""
			};
			int choices = Count(xml, windows[0], first, last);
			// the start script alone: from its beginning to the won script's
			int won = first < last ? xml.IndexOf("<Complex name=\"ScriptOnGameWon\">", first, StringComparison.Ordinal) : -1;
			string start = won > first && won <= last ? xml.Substring(first, won - first) : "";
			return new CustomLevelTraits
			{
				RandomMap = xml.IndexOf("<Simple name=\"ForceRandomGeneration\" value=\"True\"", StringComparison.Ordinal) >= 0,
				Choices = choices,
				Windows = choices + Count(xml, windows[1], first, last) + Count(xml, windows[2], first, last),
				Opening = windows.Sum(w => Count(start, w, 0, 0))
			};
		}
		catch
		{
			return null;
		}
	}

	/// <summary>How often <paramref name="what"/> is in the text, outside the part from <paramref name="skipFrom"/> to <paramref name="skipTo"/>.</summary>
	private static int Count(string xml, string what, int skipFrom, int skipTo)
	{
		int n = 0;
		for (int i = xml.IndexOf(what, StringComparison.Ordinal); i >= 0; i = xml.IndexOf(what, i + what.Length, StringComparison.Ordinal))
		{
			if (i < skipFrom || i >= skipTo)
			{
				n++;
			}
		}
		return n;
	}

	/// <summary>A simple property's value in a serialized object's XML (the first one of that name), or null.</summary>
	private static string Value(string xml, string name)
	{
		string start = "<Simple name=\"" + name + "\" value=\"";
		int i = xml.IndexOf(start, StringComparison.Ordinal);
		if (i < 0)
		{
			return null;
		}
		i += start.Length;
		int end = xml.IndexOf('"', i);
		return end < 0 ? null : WebUtility.HtmlDecode(xml.Substring(i, end - i));
	}

	/// <summary>
	/// A level's text as the game shows it: a key of the Strings.csv in the level's folder (the keys start with "@";
	/// lines of "key;EN;ES;..." under a header line) gives its English text, any other text is itself.
	/// <paramref name="strings"/>: the file's lines, read at the first call.
	/// </summary>
	private static string Text(string folder, string text, ref string[] strings)
	{
		text = (text ?? "").Trim();
		if (text.Length == 0)
		{
			return "";
		}
		try
		{
			if (strings == null)
			{
				string csv = Path.Combine(folder, "Strings.csv");
				strings = File.Exists(csv) ? File.ReadAllLines(csv) : new string[0];
			}
			if (strings.Length > 1)
			{
				int column = Array.IndexOf(strings[0].Split(';').Select(c => c.Trim()).ToArray(), "EN");
				foreach (string line in strings.Skip(1))
				{
					if (line.StartsWith(text + ";", StringComparison.Ordinal))
					{
						string[] cells = line.Split(';');
						string found = column > 0 && column < cells.Length ? cells[column].Trim() : "";
						return found.Length > 0 ? found : text;
					}
				}
			}
		}
		catch
		{
		}
		return text;
	}

	// ---------------------------------------------------------------- the level file

	/// <summary>
	/// One entry of a level file as text: found in the ZIP's directory, decrypted (the classic ZIP encryption) with the
	/// password the game derives from the file's name, and inflated. Null if the entry isn't there or the file isn't
	/// such a ZIP; a wrong password (a renamed file) fails in the inflating.
	/// </summary>
	private static string Entry(string path, string name)
	{
		using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		// the end record is the last thing in the file, after at most 64 KB of comment
		int tailLength = (int)Math.Min(fs.Length, 65557);
		if (tailLength < 22)
		{
			return null;
		}
		byte[] tail = ReadAt(fs, fs.Length - tailLength, tailLength);
		int end = tailLength - 22;
		while (end >= 0 && BitConverter.ToUInt32(tail, end) != 0x06054b50)
		{
			end--;
		}
		if (end < 0)
		{
			return null;
		}
		int count = BitConverter.ToUInt16(tail, end + 10);
		uint directorySize = BitConverter.ToUInt32(tail, end + 12);
		uint directoryAt = BitConverter.ToUInt32(tail, end + 16);
		if ((long)directoryAt + directorySize > fs.Length)
		{
			return null;
		}
		byte[] dir = ReadAt(fs, directoryAt, (int)directorySize);
		int p = 0;
		for (int i = 0; i < count && p + 46 <= dir.Length; i++)
		{
			if (BitConverter.ToUInt32(dir, p) != 0x02014b50)
			{
				return null;
			}
			int flags = BitConverter.ToUInt16(dir, p + 8);
			int method = BitConverter.ToUInt16(dir, p + 10);
			uint packed = BitConverter.ToUInt32(dir, p + 20);
			int nameLength = BitConverter.ToUInt16(dir, p + 28);
			int extraLength = BitConverter.ToUInt16(dir, p + 30);
			int commentLength = BitConverter.ToUInt16(dir, p + 32);
			uint headerAt = BitConverter.ToUInt32(dir, p + 42);
			if (p + 46 + nameLength > dir.Length)
			{
				return null;
			}
			string entry = Encoding.UTF8.GetString(dir, p + 46, nameLength);
			p += 46 + nameLength + extraLength + commentLength;
			if (entry != name)
			{
				continue;
			}
			if ((long)headerAt + 30 > fs.Length)
			{
				return null;
			}
			byte[] header = ReadAt(fs, headerAt, 30);
			if (BitConverter.ToUInt32(header, 0) != 0x04034b50)
			{
				return null;
			}
			long dataAt = (long)headerAt + 30 + BitConverter.ToUInt16(header, 26) + BitConverter.ToUInt16(header, 28);
			if (dataAt + packed > fs.Length)
			{
				return null;
			}
			byte[] data = ReadAt(fs, dataAt, (int)packed);
			int skip = 0;
			if ((flags & 1) != 0)
			{
				// the first 12 bytes are the encryption's own header
				if (data.Length < 12)
				{
					return null;
				}
				Decrypt(data, Password(Path.GetFileName(path)));
				skip = 12;
			}
			using MemoryStream raw = new MemoryStream(data, skip, data.Length - skip);
			if (method == 0)
			{
				using StreamReader stored = new StreamReader(raw, Encoding.UTF8);
				return stored.ReadToEnd();
			}
			if (method != 8)
			{
				return null;
			}
			using DeflateStream inflate = new DeflateStream(raw, CompressionMode.Decompress);
			using StreamReader reader = new StreamReader(inflate, Encoding.UTF8);
			return reader.ReadToEnd();
		}
		return null;
	}

	private static byte[] ReadAt(FileStream fs, long at, int length)
	{
		byte[] buffer = new byte[length];
		fs.Seek(at, SeekOrigin.Begin);
		int done = 0;
		while (done < length)
		{
			int n = fs.Read(buffer, done, length - done);
			if (n <= 0)
			{
				throw new EndOfStreamException();
			}
			done += n;
		}
		return buffer;
	}

	/// <summary>
	/// The password of a level file, as DXVision's ZipSerializer.ReadCrypted makes it: the hash of the file's name as
	/// text, then twice more the hash of the password so far appended to it.
	/// </summary>
	private static string Password(string fileName)
	{
		string password = Hash(fileName).ToString();
		password += Hash(password);
		password += Hash(password);
		return password;
	}

	/// <summary>DXVision's DXHelper_HashCode.From(string): the .NET Framework's classic 32-bit string hash (two characters at a time, a zero after the last).</summary>
	private static int Hash(string s)
	{
		unchecked
		{
			int a = 352654597;
			int b = a;
			for (int i = 0, left = s.Length; left > 0; i += 4, left -= 4)
			{
				a = ((a << 5) + a + (a >> 27)) ^ Pair(s, i);
				if (left <= 2)
				{
					break;
				}
				b = ((b << 5) + b + (b >> 27)) ^ Pair(s, i + 2);
			}
			return a + b * 1566083941;
		}
	}

	/// <summary>Two characters of the text as one 32-bit number (the first is the low half); past the end they are zero.</summary>
	private static int Pair(string s, int i)
	{
		int low = i < s.Length ? s[i] : 0;
		int high = i + 1 < s.Length ? s[i + 1] : 0;
		return low | (high << 16);
	}

	/// <summary>The classic ZIP ("ZipCrypto") decryption, in place.</summary>
	private static void Decrypt(byte[] data, string password)
	{
		unchecked
		{
			uint k0 = 0x12345678, k1 = 0x23456789, k2 = 0x34567890;
			foreach (char c in password)
			{
				UpdateKeys(ref k0, ref k1, ref k2, (byte)c);
			}
			for (int i = 0; i < data.Length; i++)
			{
				uint t = (k2 | 2) & 0xFFFF;
				byte plain = (byte)(data[i] ^ (byte)((t * (t ^ 1)) >> 8));
				data[i] = plain;
				UpdateKeys(ref k0, ref k1, ref k2, plain);
			}
		}
	}

	private static void UpdateKeys(ref uint k0, ref uint k1, ref uint k2, byte b)
	{
		unchecked
		{
			k0 = Crc[(k0 ^ b) & 0xFF] ^ (k0 >> 8);
			k1 = (k1 + (k0 & 0xFF)) * 134775813 + 1;
			k2 = Crc[(k2 ^ (k1 >> 24)) & 0xFF] ^ (k2 >> 8);
		}
	}

	private static uint[] MakeCrc()
	{
		uint[] table = new uint[256];
		for (uint i = 0; i < 256; i++)
		{
			uint c = i;
			for (int k = 0; k < 8; k++)
			{
				c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320 : c >> 1;
			}
			table[i] = c;
		}
		return table;
	}
}
