using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using TABMP.Net;

namespace TABMP.Launcher.Ui;

/// <summary>A save in the game's save folder.</summary>
internal sealed class SaveFile
{
	/// <summary>The file name without ".zxsav" (what the host loads).</summary>
	public string Name;

	/// <summary>The .zxsav's full path.</summary>
	public string Path;

	public DateTime Time;

	/// <summary>One of the game's auto-saves ("&lt;game&gt; (autosave 1|2)").</summary>
	public bool AutoSave;

	/// <summary>A multi-colony save's teams (its .tabmp's table); null if not known.</summary>
	public SaveTeams Teams;

	/// <summary>"3 players, 2 colonies" ("" if not known).</summary>
	public string PlayersText => Teams == null ? "" : Teams.Summary;
}

/// <summary>
/// The teams kept in a save's .tabmp (TABMP.MP.ColonyMap.Table): each colony's colour and who played which colony. As
/// the lobby data "saveteams" (the party's host, resuming a save): "1;&lt;colour&gt;,...;&lt;escaped name&gt;=&lt;colony&gt;,...".
/// </summary>
internal sealed class SaveTeams
{
	/// <summary>Each colony's colour (0..7; -1: not known).</summary>
	public int[] Colors = new int[0];

	/// <summary>The saved players (names as the game has them, <see cref="SaveFiles.NormName"/>) and their colonies.</summary>
	public List<(string Name, int Colony)> Known = new List<(string, int)>();

	/// <summary>
	/// The game's save mode (two colonies or more, one with a known colour): a saved player keeps their colony and its
	/// colour, a newcomer joins a team. Else (one colony) the players' own colours count.
	/// </summary>
	public bool Forced => Colors.Length >= 2 && Colors.Any(c => c >= 0);

	public List<string> Names => Known.Select(k => k.Name).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

	public string Summary
	{
		get
		{
			int n = Names.Count;
			return n + (n == 1 ? " player" : " players") + (Colors.Length >= 2 ? ", " + Colors.Length + " colonies" : "");
		}
	}

	/// <summary>The saved players of a colony.</summary>
	public List<string> NamesOf(int colony) => Known.Where(k => k.Colony == colony && k.Name.Length > 0).Select(k => k.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

	/// <summary>The colonies' colours as shown: an unknown one gets the lowest colour no colony has (in colony order).</summary>
	public int[] ShownColors()
	{
		int[] c = (int[])Colors.Clone();
		for (int i = 0; i < c.Length; i++)
		{
			if (c[i] < 0)
			{
				c[i] = Enumerable.Range(0, Fx.PlayerColors.Length).FirstOrDefault(q => Array.IndexOf(c, q) < 0);
			}
		}
		return c;
	}

	public string Format() => "1;" + string.Join(",", Colors) + ";" + string.Join(",", Known.Select(k => Uri.EscapeDataString(k.Name) + "=" + k.Colony));

	/// <summary>The lobby data "saveteams"; null if empty or unreadable.</summary>
	public static SaveTeams Parse(string s)
	{
		string[] p = (s ?? "").Split(';');
		if (p.Length != 3 || p[0] != "1")
		{
			return null;
		}
		try
		{
			SaveTeams t = new SaveTeams { Colors = p[1].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => int.Parse(x)).Select(x => x >= 0 && x < 8 ? x : -1).ToArray() };
			if (t.Colors.Length == 0 || t.Colors.Length > 8)
			{
				return null;
			}
			foreach (string e in p[2].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
			{
				int eq = e.LastIndexOf('=');
				if (eq > 0 && int.TryParse(e.Substring(eq + 1), out int colony) && colony >= 0 && colony < t.Colors.Length)
				{
					t.Known.Add((SaveFiles.NormName(Uri.UnescapeDataString(e.Substring(0, eq))), colony));
				}
			}
			return t;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// What the game will do with these players (in slot order) when it resumes the save in save mode
	/// (TABMP.MP.ColonyMap.DecideTeams; <see cref="Forced"/>): a saved player (by name) keeps their colony; then a
	/// newcomer whose colour is a colony's joins it (taking over a missing player's colony if nobody here plays it); then
	/// the other newcomers each join the team with the fewest players here (ties: the lowest colony) - never a colony of
	/// their own. Everyone plays in their colony's colour.
	/// </summary>
	public TeamPlan Plan(IReadOnlyList<string> names, IReadOnlyList<int> wants)
	{
		int k = Colors.Length;
		int n = names.Count;
		TeamPlan plan = new TeamPlan { Colony = Enumerable.Repeat(-1, n).ToArray(), Color = new int[n], Saved = new bool[n], ByPick = new bool[n] };
		List<(string Name, int Colony)> known = Known.Where(e => e.Colony < k).ToList();
		for (int i = 0; i < n; i++)
		{
			string name = SaveFiles.NormName(names[i]);
			int j = name.Length == 0 ? -1 : known.FindIndex(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
			if (j >= 0)
			{
				plan.Colony[i] = known[j].Colony;
				plan.Saved[i] = true;
				known.RemoveAt(j);
			}
		}
		int[] colors = (int[])Colors.Clone();
		// a colony of saved players whose colour isn't known: the colour of its first player's pick, if no colony has it
		for (int i = 0; i < n; i++)
		{
			int c = plan.Colony[i];
			if (c >= 0 && colors[c] < 0 && wants[i] >= 0 && Array.IndexOf(colors, wants[i]) < 0)
			{
				colors[c] = wants[i];
			}
		}
		int[] count = new int[k];
		for (int i = 0; i < n; i++)
		{
			if (plan.Saved[i])
			{
				count[plan.Colony[i]]++;
			}
		}
		// newcomers whose colour is a colony's join it
		for (int i = 0; i < n; i++)
		{
			int c = plan.Saved[i] || wants[i] < 0 ? -1 : Array.IndexOf(colors, wants[i]);
			if (c >= 0)
			{
				plan.Colony[i] = c;
				plan.ByPick[i] = true;
				count[c]++;
			}
		}
		// the others: the team with the fewest players here (only colonies someone here plays; else coloured ones; else any)
		for (int i = 0; i < n; i++)
		{
			if (plan.Colony[i] >= 0)
			{
				continue;
			}
			IEnumerable<int> all = Enumerable.Range(0, k);
			List<int> candidates = all.Where(q => count[q] > 0).ToList();
			if (candidates.Count == 0)
			{
				candidates = all.Where(q => colors[q] >= 0).ToList();
			}
			if (candidates.Count == 0)
			{
				candidates = all.ToList();
			}
			int c = candidates.OrderBy(q => count[q]).ThenBy(q => q).First();
			plan.Colony[i] = c;
			count[c]++;
		}
		// a colony played here still without a colour: the lowest colour no colony and no player here has
		for (int c = 0; c < k; c++)
		{
			if (colors[c] < 0 && count[c] > 0)
			{
				HashSet<int> used = new HashSet<int>(colors.Concat(wants));
				colors[c] = Enumerable.Range(0, Fx.PlayerColors.Length).FirstOrDefault(q => !used.Contains(q));
			}
		}
		for (int i = 0; i < n; i++)
		{
			plan.Color[i] = Math.Max(0, colors[plan.Colony[i]]);
		}
		plan.Missing = known.Select(e => e.Name).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		return plan;
	}

	/// <summary>The saved players nobody here plays (by name).</summary>
	public List<string> MissingFrom(IEnumerable<string> names)
	{
		HashSet<string> here = new HashSet<string>(names.Select(SaveFiles.NormName), StringComparer.OrdinalIgnoreCase);
		return Names.Where(x => !here.Contains(x)).ToList();
	}
}

/// <summary>A <see cref="SaveTeams.Plan"/>: each player's colony and colour, whether the save knows them (and so keeps
/// their colony), whether a newcomer's own colour chose their team, and the saved players who aren't here.</summary>
internal sealed class TeamPlan
{
	public int[] Colony;

	public int[] Color;

	public bool[] Saved;

	public bool[] ByPick;

	public List<string> Missing;
}

/// <summary>A picture of one seat's base, kept with a save (TABMP.MP.SaveShots).</summary>
internal sealed class SaveShot
{
	/// <summary>The seat in the save; -1: a single colony every player shares.</summary>
	public int Seat;

	/// <summary>Who played that seat ("" if not known).</summary>
	public string Name;

	public byte[] Jpeg;
}

/// <summary>The host's saves (not the mod's own TABMP_ saves), newest first, as the save picker and Game setup list them.</summary>
internal static class SaveFiles
{
	private static readonly Regex AutoName = new Regex(@"\(autosave \d+\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	/// <summary>The teams' tag in a .tabmp (TABMP.MP.ColonySaves: the last section, then ColonyMap.WriteTable).</summary>
	private const int TeamsMagic = 0x534D4554;

	/// <summary>The seats' tag in a .tabmp saved before teams ("SEAT", the count, the names: seat n = colony n in colour n).</summary>
	private const int SeatsMagic = 0x54414553;

	/// <summary>A .tabmp written this long before or after its save belongs to another save of that name (a later single-colony game writes none).</summary>
	private static readonly TimeSpan SidecarSlack = TimeSpan.FromMinutes(10);

	private static readonly Dictionary<string, (DateTime time, SaveTeams teams)> TeamsCache = new Dictionary<string, (DateTime, SaveTeams)>(StringComparer.OrdinalIgnoreCase);

	/// <summary>The pictures' file beside a save (TABMP.MP.SaveShots: "SHOT", version 1, then seat, name and JPEG per picture).</summary>
	public const string ShotsExtension = ".tabmp-shots";

	private const int ShotsMagic = 0x544F4853;

	private static readonly Dictionary<string, (DateTime time, List<SaveShot> shots)> ShotCache = new Dictionary<string, (DateTime, List<SaveShot>)>(StringComparer.OrdinalIgnoreCase);

	/// <summary>The saves in <paramref name="dir"/>, newest first (throws if the folder can't be read).</summary>
	public static List<SaveFile> List(string dir)
	{
		return new DirectoryInfo(dir).GetFiles("*.zxsav")
			.Where(f => !f.Name.StartsWith("TABMP_", StringComparison.OrdinalIgnoreCase))
			.OrderByDescending(f => f.LastWriteTime)
			.Select(Make)
			.ToList();
	}

	/// <summary>The save named <paramref name="name"/> in <paramref name="dir"/>; null if it isn't there.</summary>
	public static SaveFile Find(string dir, string name)
	{
		if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name))
		{
			return null;
		}
		try
		{
			FileInfo f = new FileInfo(Path.Combine(dir, name + ".zxsav"));
			return f.Exists ? Make(f) : null;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>The files of a save: the game's .zxsav and .zxcheck, TABMP's .tabmp and its pictures.</summary>
	private static readonly string[] SaveExtensions = { ".zxsav", ".zxcheck", ".tabmp", ShotsExtension };

	/// <summary>Moves a save's files to the Recycle Bin; the files that couldn't be moved, with why.</summary>
	public static List<string> Delete(string dir, string name)
	{
		List<string> failed = new List<string>();
		foreach (string ext in SaveExtensions)
		{
			string path = Path.Combine(dir, name + ext);
			if (!File.Exists(path))
			{
				continue;
			}
			try
			{
				Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
			}
			catch (Exception ex)
			{
				failed.Add(Path.GetFileName(path) + ": " + ex.Message);
			}
		}
		return failed;
	}

	private static SaveFile Make(FileInfo f)
	{
		string name = Path.GetFileNameWithoutExtension(f.Name);
		return new SaveFile { Name = name, Path = f.FullName, Time = f.LastWriteTime, AutoSave = AutoName.IsMatch(name), Teams = Teams(f) };
	}

	/// <summary>The teams kept in a save's .tabmp (written with it), or null.</summary>
	private static SaveTeams Teams(FileInfo save)
	{
		try
		{
			FileInfo side = new FileInfo(Path.ChangeExtension(save.FullName, ".tabmp"));
			if (!side.Exists || (side.LastWriteTimeUtc - save.LastWriteTimeUtc).Duration() > SidecarSlack)
			{
				return null;
			}
			if (TeamsCache.TryGetValue(side.FullName, out var hit) && hit.time == side.LastWriteTimeUtc)
			{
				return hit.teams;
			}
			byte[] b = File.ReadAllBytes(side.FullName);
			SaveTeams teams = ReadTeams(b) ?? ReadSeats(b);
			TeamsCache[side.FullName] = (side.LastWriteTimeUtc, teams);
			return teams;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>The teams at the end of a .tabmp: the last teams tag whose table ends exactly at the end of the file.</summary>
	private static SaveTeams ReadTeams(byte[] b)
	{
		for (int i = b.Length - 6; i >= 0; i--)
		{
			if (BitConverter.ToInt32(b, i) != TeamsMagic)
			{
				continue;
			}
			try
			{
				using BinaryReader r = new BinaryReader(new MemoryStream(b, i + 4, b.Length - i - 4), Encoding.UTF8);
				int k = r.ReadByte();
				if (k == 0 || k > 8)
				{
					continue;
				}
				SaveTeams t = new SaveTeams { Colors = new int[k] };
				for (int c = 0; c < k; c++)
				{
					int color = r.ReadSByte();
					t.Colors[c] = color >= 0 && color < 8 ? color : -1;
				}
				int n = r.ReadByte();
				for (int j = 0; j < n; j++)
				{
					string name = NormName(r.ReadString());
					int colony = r.ReadByte();
					r.ReadSByte();
					if (colony < k)
					{
						t.Known.Add((name, colony));
					}
				}
				if (r.BaseStream.Position == r.BaseStream.Length)
				{
					return t;
				}
			}
			catch
			{
			}
		}
		return null;
	}

	/// <summary>
	/// A .tabmp saved before teams: the last "SEAT" tag whose names end exactly at the end of the file; seat n was
	/// colony n in colour n (TABMP.MP.ColonyMap.FromSeats). Null without one.
	/// </summary>
	private static SaveTeams ReadSeats(byte[] b)
	{
		for (int i = b.Length - 8; i >= 0; i--)
		{
			if (BitConverter.ToInt32(b, i) != SeatsMagic)
			{
				continue;
			}
			try
			{
				using BinaryReader r = new BinaryReader(new MemoryStream(b, i + 4, b.Length - i - 4), Encoding.UTF8);
				int n = r.ReadInt32();
				if (n <= 0 || n > 255)
				{
					continue;
				}
				string[] names = new string[n];
				for (int k = 0; k < n; k++)
				{
					names[k] = NormName(r.ReadString());
				}
				if (r.BaseStream.Position != r.BaseStream.Length)
				{
					continue;
				}
				SaveTeams t = new SaveTeams { Colors = Enumerable.Range(0, Math.Min(8, n)).ToArray() };
				for (int k = 0; k < t.Colors.Length; k++)
				{
					if (names[k].Length > 0)
					{
						t.Known.Add((names[k], k));
					}
				}
				return t;
			}
			catch
			{
			}
		}
		return null;
	}

	/// <summary>
	/// A save's players as text runs: with two colonies or more each colony's players after a dot in its colour; else
	/// the names. Nothing without known players.
	/// </summary>
	public static void TeamRuns(InlineCollection into, SaveTeams t, Brush text)
	{
		into.Clear();
		if (t == null || t.Names.Count == 0)
		{
			return;
		}
		if (t.Colors.Length < 2)
		{
			into.Add(new Run(string.Join(", ", t.Names)) { Foreground = text });
			return;
		}
		int[] colors = t.ShownColors();
		for (int c = 0; c < colors.Length; c++)
		{
			List<string> names = t.NamesOf(c);
			if (names.Count == 0)
			{
				continue;
			}
			if (into.Count > 0)
			{
				into.Add(new Run("    "));
			}
			into.Add(new Run("\u25CF ") { Foreground = Fx.PlayerColors[colors[c]] });
			into.Add(new Run(string.Join(", ", names)) { Foreground = text });
		}
	}

	/// <summary>The pictures of a save's bases (written with it), or null.</summary>
	public static List<SaveShot> Shots(SaveFile save)
	{
		try
		{
			FileInfo zx = new FileInfo(save.Path);
			FileInfo side = new FileInfo(System.IO.Path.ChangeExtension(save.Path, ShotsExtension));
			if (!side.Exists || !zx.Exists || (side.LastWriteTimeUtc - zx.LastWriteTimeUtc).Duration() > SidecarSlack)
			{
				return null;
			}
			if (ShotCache.TryGetValue(side.FullName, out var hit) && hit.time == side.LastWriteTimeUtc)
			{
				return hit.shots;
			}
			List<SaveShot> shots = new List<SaveShot>();
			using (BinaryReader r = new BinaryReader(File.OpenRead(side.FullName), Encoding.UTF8))
			{
				if (r.ReadInt32() == ShotsMagic && r.ReadInt32() == 1)
				{
					int n = r.ReadInt32();
					for (int i = 0; i < n && i < 64; i++)
					{
						SaveShot s = new SaveShot { Seat = r.ReadInt32(), Name = r.ReadStringBounded(256) };
						if (!SeatOk(s.Seat))
						{
							break;
						}
						int len = r.ReadInt32();
						if (len <= 0 || len > 4 << 20 || len > r.Remaining())
						{
							break;
						}
						s.Jpeg = r.ReadBytes(len);
						shots.Add(s);
					}
				}
			}
			List<SaveShot> result = shots.Count > 0 ? shots : null;
			ShotCache[side.FullName] = (side.LastWriteTimeUtc, result);
			return result;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>A seat a picture can carry: 0-7 (8 players at most), or negative (-1) for the shared colony.</summary>
	public static bool SeatOk(int seat)
	{
		return seat >= -1 && seat <= 7;
	}

	/// <summary>A player name as the game has it (TABMP.MP.ColonySaves.Norm, after the launcher's cleaning).</summary>
	public static string NormName(string name)
	{
		string t = new string((name ?? "").Where(ch => ch != '|' && ch != '=' && !char.IsControl(ch)).ToArray()).Trim();
		return t.Length <= 24 ? t : t.Substring(0, 24);
	}

	/// <summary>
	/// The picture of <paramref name="party"/>[<paramref name="me"/>]'s base, the players in seat order (the host
	/// first). As the game seats a loaded save (TABMP.MP.ColonySaves.Decide): a player gets the colony saved under their
	/// name; the others, in order, the colony of their own seat number if nobody here had it, else the first one nobody
	/// here had. <paramref name="byName"/>: found by the name (the others' seat numbers are only the launcher's guess).
	/// </summary>
	public static SaveShot ShotFor(List<SaveShot> shots, IList<string> party, int me, out bool byName)
	{
		byName = false;
		if (shots == null || shots.Count == 0 || me < 0 || me >= party.Count)
		{
			return null;
		}
		SaveShot shared = shots.FirstOrDefault(s => s.Seat < 0);
		if (shared != null)
		{
			return shared;
		}
		int n = shots.Max(s => s.Seat) + 1;
		string[] saved = new string[n];
		foreach (SaveShot s in shots)
		{
			saved[s.Seat] = NormName(s.Name);
		}
		int[] taken = Enumerable.Repeat(-1, n).ToArray();
		List<int> unmatched = new List<int>();
		for (int p = 0; p < party.Count; p++)
		{
			string name = NormName(party[p]);
			int seat = -1;
			for (int k = 0; k < n && name.Length > 0; k++)
			{
				if (taken[k] < 0 && string.Equals(saved[k], name, StringComparison.OrdinalIgnoreCase))
				{
					seat = k;
					break;
				}
			}
			if (seat >= 0)
			{
				taken[seat] = p;
			}
			else
			{
				unmatched.Add(p);
			}
		}
		foreach (int p in unmatched)
		{
			int seat = p < n && taken[p] < 0 ? p : Array.IndexOf(taken, -1);
			if (seat >= 0)
			{
				taken[seat] = p;
			}
		}
		int mine = Array.IndexOf(taken, me);
		byName = mine >= 0 && !unmatched.Contains(me);
		return mine < 0 ? null : shots.FirstOrDefault(s => s.Seat == mine);
	}

	/// <summary>
	/// The host's own base in a save: the colony the save's teams have the host's name in, else the picture with the
	/// host's name, else seat 0 (or the shared colony).
	/// </summary>
	public static SaveShot OwnShot(List<SaveShot> shots, string me, SaveTeams teams)
	{
		if (shots == null || shots.Count == 0)
		{
			return null;
		}
		string name = NormName(me);
		int colony = teams == null || name.Length == 0 ? -1 : teams.Known.FindIndex(k => string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase));
		colony = colony < 0 ? -1 : teams.Known[colony].Colony;
		return shots.FirstOrDefault(s => s.Seat < 0)
			?? (colony >= 0 ? shots.FirstOrDefault(s => s.Seat == colony) : null)
			?? (name.Length > 0 ? shots.FirstOrDefault(s => HasName(s.Name, name)) : null)
			?? shots.FirstOrDefault(s => s.Seat == 0)
			?? shots[0];
	}

	/// <summary>A picture's names ("Ann, Bob": a colony's team) include this player.</summary>
	private static bool HasName(string names, string me)
	{
		string name = NormName(me);
		return name.Length > 0 && (names ?? "").Split(new[] { ", " }, StringSplitOptions.None).Any(x => string.Equals(NormName(x), name, StringComparison.OrdinalIgnoreCase));
	}

	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], BitmapSource> Pictures = new System.Runtime.CompilerServices.ConditionalWeakTable<byte[], BitmapSource>();

	/// <summary>A JPEG as a frozen image (decoded once per array); null if it can't be read.</summary>
	public static BitmapSource Picture(byte[] jpeg)
	{
		if (jpeg == null || jpeg.Length == 0)
		{
			return null;
		}
		if (Pictures.TryGetValue(jpeg, out BitmapSource hit))
		{
			return hit;
		}
		try
		{
			BitmapImage bi = new BitmapImage();
			bi.BeginInit();
			bi.CacheOption = BitmapCacheOption.OnLoad;
			bi.StreamSource = new MemoryStream(jpeg);
			bi.EndInit();
			bi.Freeze();
			Pictures.Add(jpeg, bi);
			return bi;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>A JPEG of at most <paramref name="max"/> bytes (lower quality, then smaller); null if it can't be made.</summary>
	public static byte[] Shrink(byte[] jpeg, int max)
	{
		if (jpeg == null || jpeg.Length <= max)
		{
			return jpeg;
		}
		BitmapSource src = Picture(jpeg);
		if (src == null)
		{
			return null;
		}
		foreach (double scale in new[] { 1.0, 0.8, 0.6 })
		{
			BitmapSource img = scale == 1.0 ? src : new TransformedBitmap(src, new ScaleTransform(scale, scale));
			foreach (int q in new[] { 70, 58, 46, 36 })
			{
				JpegBitmapEncoder enc = new JpegBitmapEncoder { QualityLevel = q };
				enc.Frames.Add(BitmapFrame.Create(img));
				using MemoryStream ms = new MemoryStream();
				enc.Save(ms);
				if (ms.Length <= max)
				{
					return ms.ToArray();
				}
			}
		}
		return null;
	}

	/// <summary>A picture with rounded corners, a larger copy in its tooltip.</summary>
	public static FrameworkElement Thumb(ImageSource img, double width, string tip)
	{
		StackPanel big = new StackPanel();
		big.Children.Add(new Image { Source = img, Width = 320, Height = 180, Stretch = Stretch.UniformToFill });
		if (!string.IsNullOrEmpty(tip))
		{
			big.Children.Add(new TextBlock { Text = tip, Margin = new Thickness(0, 6, 0, 0) });
		}
		return new Border
		{
			Width = width,
			Height = Math.Round(width * 9 / 16),
			CornerRadius = new CornerRadius(4),
			BorderThickness = new Thickness(1),
			BorderBrush = Fx.Brush(0x40FFFFFF),
			Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill },
			ToolTip = big,
			VerticalAlignment = VerticalAlignment.Center
		};
	}

	/// <summary>What a picture shows, for the host (<see cref="OwnShot"/>).</summary>
	public static string ShotCaption(SaveShot shot, string me)
	{
		if (shot == null)
		{
			return null;
		}
		if (shot.Seat < 0)
		{
			return "Your colony when this was saved";
		}
		return HasName(shot.Name, me)
			? "Your base when this was saved"
			: "Player " + (shot.Seat + 1) + "'s base" + (string.IsNullOrEmpty(shot.Name) ? "" : " (" + shot.Name + ")") + " when this was saved";
	}

	/// <summary>
	/// A save's row in a list: its name (auto-saves marked), the players of a multi-colony save in their colonies'
	/// colours, and its date; with <paramref name="me"/> (the host's player name) the picture of the host's own base, if
	/// the save has pictures.
	/// </summary>
	public static ListBoxItem Row(SaveFile s, FrameworkElement res, string me = null)
	{
		FontFamily icons = (FontFamily)res.FindResource("IconFont");
		Grid row = new Grid();
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		SaveShot shot = me != null ? OwnShot(Shots(s), me, s.Teams) : null;
		ImageSource img = Picture(shot?.Jpeg);
		if (img != null)
		{
			FrameworkElement thumb = Thumb(img, 96, ShotCaption(shot, me));
			thumb.Margin = new Thickness(0, 0, 12, 0);
			row.Children.Add(thumb);
		}
		else
		{
			row.Children.Add(new TextBlock { Text = s.AutoSave ? "\uE823" : "\uE74E", FontFamily = icons, Foreground = Fx.Accent, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 12, 0) });
		}
		StackPanel text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
		text.Children.Add(new TextBlock { Text = s.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
		if (s.Teams != null && s.Teams.Names.Count > 0)
		{
			TextBlock players = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) };
			TeamRuns(players.Inlines, s.Teams, Fx.Sub);
			text.Children.Add(players);
		}
		StackPanel right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
		if (s.AutoSave)
		{
			right.Children.Add(new Border
			{
				CornerRadius = new CornerRadius(3),
				Background = Fx.Brush(0x26E8C060),
				Padding = new Thickness(7, 1, 7, 2),
				Margin = new Thickness(0, 0, 12, 0),
				VerticalAlignment = VerticalAlignment.Center,
				Child = new TextBlock { Text = "Auto-save", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Fx.Accent }
			});
		}
		right.Children.Add(new TextBlock { Text = s.Time.ToString("yyyy-MM-dd HH:mm"), Foreground = Fx.Sub, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
		Grid.SetColumn(text, 1);
		Grid.SetColumn(right, 2);
		row.Children.Add(text);
		row.Children.Add(right);
		return new ListBoxItem { Content = row, Tag = s.Name, ToolTip = s.Teams != null && s.Teams.Names.Count > 0 ? "Players: " + string.Join(", ", s.Teams.Names) + " (" + s.PlayersText + ")" : null };
	}
}
