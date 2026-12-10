using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace TABMP;

/// <summary>
/// The launcher's list of maps played (TABMP_seeds.txt, tab-separated): the last 10 plus the ones marked as
/// favourites, so a good map can be played again with the same seed. Also the game's choices for map length and
/// zombie population, with their names.
/// </summary>
public static class SeedBook
{
	public const string FileName = "TABMP_seeds.txt";

	public const int Recent = 10;

	/// <summary>The game's FactorGameDuration values (x 100 = days), from easy to brutal.</summary>
	public static readonly float[] Durations = new float[4] { 1.5f, 1.2f, 1f, 0.8f };

	public static readonly string[] DurationNames = new string[4] { "150 days (easy)", "120 days (accessible)", "100 days (challenging)", "80 days (brutal)" };

	/// <summary>The game's FactorZombiePopulation values, from very easy to nightmare.</summary>
	public static readonly float[] Populations = new float[6] { 0.2f, 0.5f, 0.8f, 1f, 1.2f, 1.5f };

	public static readonly string[] PopulationNames = new string[6] { "Very easy", "Easy", "Accessible", "Challenging", "Brutal", "Nightmare" };

	/// <summary>0.16.0: the map size steps: x1 to x2 the vanilla map's area, in quarters (0.16.2: the maximum was x4;
	/// the user lowered it - x2 is room for four colonies and already much heavier).</summary>
	public const double MinMapScale = 1.0, MaxMapScale = 2.0, MapScaleStep = 0.25;

	/// <summary>The vanilla survival map's width in cells.</summary>
	public const int VanillaCells = 256;

	/// <summary>
	/// The map width (cells) for an area scale: 256 x sqrt(scale), so x1.5 is 314 cells and x2 (the maximum) is 362. The game's generator takes any width from 128 to 512; one that isn't a power of two is made on the
	/// next power-of-two grid with the playable square scaled down to it (Class44.smethod_1).
	/// </summary>
	public static int CellsForScale(double scale)
	{
		scale = Math.Max(MinMapScale, Math.Min(MaxMapScale, scale));
		return Math.Max(VanillaCells, Math.Min(512, (int)Math.Round(VanillaCells * Math.Sqrt(scale))));
	}

	/// <summary>The area scale (to the nearest quarter) of a map width.</summary>
	public static double ScaleForCells(int cells)
	{
		double s = (double)cells / VanillaCells;
		return Math.Max(MinMapScale, Math.Min(MaxMapScale, Math.Round(s * s / MapScaleStep) * MapScaleStep));
	}

	/// <summary>0.22.0, multi-colony: the most colonies a map can have (one per team, up to one per player).</summary>
	public const int MaxColonies = 8;

	/// <summary>The engine's largest map: the generator (Class44.smethod_1) limits NCells to 128..512, i.e. x4 the
	/// vanilla area.</summary>
	public const int MaxCells = 512;

	/// <summary>
	/// 0.22.0, multi-colony: the area scale of a new map with this many colonies. Up to 2 colonies it is the chosen scale;
	/// with 3 to 8 it grows by colonies / 2, so every colony has about the land it has in a 2-colony game (x1 with 4
	/// colonies is x2, with 8 x4), up to the engine's largest map (512 cells, x4): 8 colonies at x1 already reach it, and a
	/// larger chosen scale can't make that map any larger.
	/// </summary>
	public static double ColonyMapScale(double scale, int colonies)
	{
		scale = Math.Max(MinMapScale, Math.Min(MaxMapScale, scale));
		if (colonies <= 2)
		{
			return scale;
		}
		double max = (double)MaxCells * MaxCells / ((double)VanillaCells * VanillaCells);
		return Math.Min(max, scale * Math.Min(colonies, MaxColonies) / 2.0);
	}

	/// <summary>The map width (cells) for an area scale and a number of colonies (1 or 2: <see cref="CellsForScale"/>).</summary>
	public static int CellsFor(double scale, int colonies)
	{
		if (colonies <= 2)
		{
			return CellsForScale(scale);
		}
		return Math.Max(VanillaCells, Math.Min(MaxCells, (int)Math.Round(VanillaCells * Math.Sqrt(ColonyMapScale(scale, colonies)))));
	}

	/// <summary>The chosen area scale (to the nearest quarter) that makes a map this wide with this many colonies.</summary>
	public static double ScaleForCells(int cells, int colonies)
	{
		if (colonies <= 2)
		{
			return ScaleForCells(cells);
		}
		double s = (double)cells / VanillaCells;
		s = s * s / (Math.Min(colonies, MaxColonies) / 2.0);
		return Math.Max(MinMapScale, Math.Min(MaxMapScale, Math.Round(s / MapScaleStep) * MapScaleStep));
	}

	/// <summary>0.22.0: the area (to the nearest quarter, up to x4) of a map this wide, for the list of maps played.</summary>
	public static double AreaOfCells(int cells)
	{
		double s = (double)cells / VanillaCells;
		return Math.Round(s * s / MapScaleStep) * MapScaleStep;
	}

	/// <summary>"x3 (443 x 443 cells; x1.5 for 4 colonies)" - the size a new map gets with this many colonies.</summary>
	public static string MapSizeText(double scale, int colonies)
	{
		if (colonies <= 2)
		{
			return MapSizeText(scale);
		}
		int c = CellsFor(scale, colonies);
		return "x" + ColonyMapScale(scale, colonies).ToString("0.##", CultureInfo.InvariantCulture) + " (" + c + " x " + c + " cells; x" + Math.Max(MinMapScale, Math.Min(MaxMapScale, scale)).ToString("0.##", CultureInfo.InvariantCulture) + " for " + Math.Min(colonies, MaxColonies) + " colonies)";
	}

	/// <summary>"x1.5 (314 x 314)" for the launcher and the logs.</summary>
	public static string MapSizeText(double scale)
	{
		int c = CellsForScale(scale);
		return "x" + scale.ToString("0.##", CultureInfo.InvariantCulture) + " (" + c + " x " + c + " cells)";
	}

	/// <summary>The index of a duration in <see cref="Durations"/> (100 days if it isn't one of them).</summary>
	public static int DurationIndex(float f)
	{
		int num = Array.FindIndex(Durations, (float x) => Math.Abs(x - f) < 0.01f);
		if (num >= 0)
		{
			return num;
		}
		return 2;
	}

	/// <summary>The index of a population in <see cref="Populations"/> ("Challenging" if it isn't one of them).</summary>
	public static int PopulationIndex(float f)
	{
		int num = Array.FindIndex(Populations, (float x) => Math.Abs(x - f) < 0.01f);
		if (num >= 0)
		{
			return num;
		}
		return 3;
	}

	public static string DurationText(float f)
	{
		return (int)Math.Round(100f * f) + " days";
	}

	public static string PopulationText(float f)
	{
		return PopulationNames[PopulationIndex(f)];
	}

	/// <summary>
	/// Where a map's preview picture is kept (mod folder\previews\): the game writes it when it makes a new map (and
	/// for the launcher's "Preview map"). The same map is the same file: theme, seed, duration, population and width,
	/// as for <see cref="SeedEntry.SameMap"/>. The file may not exist.
	/// </summary>
	public static string PreviewPath(string modDir, int theme, int seed, float duration, float population, int cells)
	{
		return Path.Combine(modDir, "previews", string.Format(CultureInfo.InvariantCulture, "map-{0}-{1}-d{2}-p{3}-{4}.png", theme, seed, DurationIndex(duration), PopulationIndex(population), cells));
	}

	private static string Path_(string modDir)
	{
		return Path.Combine(modDir, "TABMP_seeds.txt");
	}

	/// <summary>Reads the seed book; lines that don't parse are skipped.</summary>
	public static List<SeedEntry> Load(string modDir)
	{
		List<SeedEntry> list = new List<SeedEntry>();
		try
		{
			string text = Path_(modDir);
			if (!File.Exists(text))
			{
				return list;
			}
			foreach (string item in ReadShared(text))
			{
				string[] array = item.Split('\t');
				if (array.Length >= 9 && !item.StartsWith("#"))
				{
					try
					{
						list.Add(new SeedEntry
						{
							When = DateTime.ParseExact(array[0], "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
							Seed = int.Parse(array[1], CultureInfo.InvariantCulture),
							Theme = int.Parse(array[2], CultureInfo.InvariantCulture),
							ThemeName = array[3],
							Duration = float.Parse(array[4], CultureInfo.InvariantCulture),
							Population = float.Parse(array[5], CultureInfo.InvariantCulture),
							GameName = array[6],
							Label = array[7],
							Favourite = (array[8] == "1"),
							Cells = ((array.Length >= 10 && int.TryParse(array[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cells)) ? cells : VanillaCells)
						});
					}
					catch
					{
					}
				}
			}
		}
		catch
		{
		}
		return list;
	}

	/// <summary>Writes the seed book, trimmed. Retries briefly: the game and the launcher can both be writing it.</summary>
	public static void Save(string modDir, List<SeedEntry> list)
	{
		List<string> list2 = new List<string> { "# TABMP maps: date, seed, theme, theme name, duration, population, game name, your name for it, favourite, map width in cells" };
		foreach (SeedEntry item in Trim(list))
		{
			list2.Add(string.Join("\t", item.When.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), item.Seed.ToString(CultureInfo.InvariantCulture), item.Theme.ToString(CultureInfo.InvariantCulture), Clean(item.ThemeName), item.Duration.ToString("0.##", CultureInfo.InvariantCulture), item.Population.ToString("0.##", CultureInfo.InvariantCulture), Clean(item.GameName), Clean(item.Label), item.Favourite ? "1" : "0", item.Cells.ToString(CultureInfo.InvariantCulture)));
		}
		for (int i = 0; i < 5; i++)
		{
			try
			{
				File.WriteAllLines(Path_(modDir), list2);
				break;
			}
			catch (IOException)
			{
				Thread.Sleep(100);
			}
			catch
			{
				break;
			}
		}
		static string Clean(string s)
		{
			return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ')
				.Trim();
		}
	}

	/// <summary>The favourites plus the 10 most recent other maps, newest first.</summary>
	public static List<SeedEntry> Trim(List<SeedEntry> list)
	{
		IEnumerable<SeedEntry> second = (from e in list
			where !e.Favourite
			orderby e.When descending
			select e).Take(10);
		return (from e in list.Where((SeedEntry e) => e.Favourite).Concat(second)
			orderby e.When descending
			select e).ToList();
	}

	/// <summary>Adds a played map, or moves it to the top if the same map is already in the book.</summary>
	public static void Add(string modDir, SeedEntry e)
	{
		List<SeedEntry> list = Load(modDir);
		SeedEntry seedEntry = list.FirstOrDefault((SeedEntry x) => x.SameMap(e));
		if (seedEntry != null)
		{
			seedEntry.When = e.When;
			if (string.IsNullOrWhiteSpace(seedEntry.GameName))
			{
				seedEntry.GameName = e.GameName;
			}
			if (string.IsNullOrWhiteSpace(seedEntry.ThemeName))
			{
				seedEntry.ThemeName = e.ThemeName;
			}
		}
		else
		{
			list.Add(e);
		}
		Save(modDir, list);
	}

	/// <summary>Reads all lines while allowing another process to have the file open for writing.</summary>
	private static IEnumerable<string> ReadShared(string p)
	{
		using FileStream stream = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		using StreamReader streamReader = new StreamReader(stream);
		List<string> list = new List<string>();
		string item;
		while ((item = streamReader.ReadLine()) != null)
		{
			list.Add(item);
		}
		return list;
	}
}
