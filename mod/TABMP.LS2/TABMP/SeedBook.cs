using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace TABMP;

public static class SeedBook
{
	public const string FileName = "TABMP_seeds.txt";

	public const int Recent = 10;

	public static readonly float[] Durations = new float[4] { 1.5f, 1.2f, 1f, 0.8f };

	public static readonly string[] DurationNames = new string[4] { "150 days (easy)", "120 days (accessible)", "100 days (challenging)", "80 days (brutal)" };

	public static readonly float[] Populations = new float[6] { 0.2f, 0.5f, 0.8f, 1f, 1.2f, 1.5f };

	public static readonly string[] PopulationNames = new string[6] { "Very easy", "Easy", "Accessible", "Challenging", "Brutal", "Nightmare" };

	public static int DurationIndex(float f)
	{
		int num = Array.FindIndex(Durations, (float x) => Math.Abs(x - f) < 0.01f);
		if (num >= 0)
		{
			return num;
		}
		return 2;
	}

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

	private static string Path_(string modDir)
	{
		return Path.Combine(modDir, "TABMP_seeds.txt");
	}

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
							Favourite = (array[8] == "1")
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

	public static void Save(string modDir, List<SeedEntry> list)
	{
		List<string> list2 = new List<string> { "# TABMP maps: date, seed, theme, theme name, duration, population, game name, your name for it, favourite" };
		foreach (SeedEntry item in Trim(list))
		{
			list2.Add(string.Join("\t", item.When.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), item.Seed.ToString(CultureInfo.InvariantCulture), item.Theme.ToString(CultureInfo.InvariantCulture), Clean(item.ThemeName), item.Duration.ToString("0.##", CultureInfo.InvariantCulture), item.Population.ToString("0.##", CultureInfo.InvariantCulture), Clean(item.GameName), Clean(item.Label), item.Favourite ? "1" : "0"));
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
