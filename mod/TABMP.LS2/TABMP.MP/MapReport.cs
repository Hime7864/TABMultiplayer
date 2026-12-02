using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// 0.19.0: a report on a freshly made survival map's zombie population (doc 25): the theme's generation values, the
/// level parameters, and per distance ring from the command center the land, the zombie cells and the zombies by class,
/// plus the extra entities (villages, giants, mutants, ravens). Written to map-report-&lt;seed&gt;-&lt;cells&gt;.txt
/// beside the log and summed up in the log. Read-only: it doesn't touch the map or any random stream.
/// </summary>
public static class MapReport
{
	private const int Ring = 16;

	private static readonly string[] Classes = new string[9] { "Weak", "Runners", "Medium", "Strong", "Powerful", "Ultra", "Harpies", "Venoms", "Chubbies" };

	private sealed class RingStat
	{
		public int Land;

		public int Open;

		public int ZombieCells;

		public readonly int[] ByClass = new int[Classes.Length];

		public readonly int[] CellsByLevel = new int[4];
	}

	public static void Write(object level, object p, int seed)
	{
		try
		{
			StringBuilder sb = new StringBuilder();
			int nCells = Convert.ToInt32(Prop(level, "NCells"));
			float playable = Convert.ToSingle(Prop(level, "FactorPlayableArea") ?? 1f);
			object ext = Prop(level, "Extension");
			object drawer = Prop(ext, "MapDrawer");
			Array zombies = CellsOf(Prop(drawer, "LayerZombies"));
			Array terrain = CellsOf(Prop(drawer, "LayerTerrain"));
			Array objects = CellsOf(Prop(drawer, "LayerObjects"));
			IList extras = Prop(drawer, "ExtraEntities") as IList;
			if (zombies == null || extras == null)
			{
				Log.Warn("Map report: the map's zombie layer or extra entities weren't found");
				return;
			}
			Point cc = new Point(nCells / 2, nCells / 2);
			foreach (object item in extras)
			{
				if (item is DXEntity dXEntity && dXEntity.GetType().Name == "CommandCenter")
				{
					cc = dXEntity.Cell;
					break;
				}
			}
			object themeType = Prop(p, "ThemeType");
			object theme = null;
			if (G.M("ZX.GameSystems.ZXMapTheme::smethod_2").Invoke(null, null) is IDictionary dictionary && themeType != null && dictionary.Contains(themeType))
			{
				theme = dictionary[themeType];
			}
			int playableCells = (int)Math.Round((double)nCells * (double)playable);
			sb.AppendLine($"TABMP {ModInfo.Version} map report - {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
			sb.AppendLine($"seed {seed}, theme {themeType} ({Prop(theme, "Name") ?? "?"}), grid {nCells} x {nCells}, playable factor {playable.ToString("0.###", CultureInfo.InvariantCulture)} (~{playableCells} x {playableCells} cells), command center at ({cc.X}, {cc.Y})");
			if (playableCells > 256 && Config.Current != null)
			{
				sb.AppendLine($"zombie options: spread {Config.Current.ZombieSpread} (0 near/far, 1 even, 2 vanilla), types {Config.Current.ZombieTypes} (0 stretched, 1 vanilla), extras {Config.Current.ZombieExtras} (0 scaled, 1 vanilla); the theme values below are the game's own (extras were scaled only while the map was made)");
			}
			sb.AppendLine("level params: " + string.Join(", ", from n in new string[6] { "FactorZombiePopulation", "FactorGameDuration", "DifficultyType", "NCells", "ThemeType", "Name" }
				select n + "=" + Fmt(Prop(p, n))));
			sb.AppendLine();
			sb.AppendLine("Theme values (ZXMapTheme, from ZXRules MapThemes):");
			if (theme != null)
			{
				foreach (PropertyInfo item2 in from pi in theme.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
					where pi.GetIndexParameters().Length == 0
					orderby pi.Name
					select pi)
				{
					object value;
					try
					{
						value = item2.GetValue(theme);
					}
					catch
					{
						continue;
					}
					string text = Fmt(value);
					if (text != null)
					{
						sb.AppendLine("  " + item2.Name + " = " + text);
					}
				}
			}
			int num = (int)Math.Ceiling((double)nCells * 0.7072 / (double)Ring) + 1;
			RingStat[] rings = new RingStat[num];
			for (int i = 0; i < num; i++)
			{
				rings[i] = new RingStat();
			}
			int[] totalByClass = new int[Classes.Length];
			int totalCells = 0;
			int[] minDist = Enumerable.Repeat(int.MaxValue, Classes.Length).ToArray();
			for (int x = 0; x < nCells; x++)
			{
				for (int y = 0; y < nCells; y++)
				{
					double d = Math.Sqrt((double)((x - cc.X) * (x - cc.X) + (y - cc.Y) * (y - cc.Y)));
					RingStat ringStat = rings[Math.Min(num - 1, (int)(d / (double)Ring))];
					string t = terrain?.GetValue(x, y)?.ToString();
					// 0.19.1: only the playable diamond counts as land (|dx| + |dy| from the grid's centre).
					bool land = (t == "Earth" || t == "Grass") && Math.Abs(x - nCells / 2) + Math.Abs(y - nCells / 2) <= playableCells / 2;
					if (land)
					{
						ringStat.Land++;
						if (objects == null || objects.GetValue(x, y)?.ToString() == "None")
						{
							ringStat.Open++;
						}
					}
					string z = zombies.GetValue(x, y)?.ToString();
					if (string.IsNullOrEmpty(z) || z == "None")
					{
						continue;
					}
					int count = (z.Length > 0 && char.IsDigit(z[z.Length - 1])) ? (z[z.Length - 1] - 48) : 1;
					int c = Array.FindIndex(Classes, (string k) => z.StartsWith(k, StringComparison.Ordinal));
					if (c >= 0)
					{
						ringStat.ByClass[c] += count;
						totalByClass[c] += count;
						minDist[c] = Math.Min(minDist[c], (int)d);
					}
					ringStat.ZombieCells++;
					ringStat.CellsByLevel[Math.Min(3, Math.Max(0, count))]++;
					totalCells++;
				}
			}
			int total = totalByClass.Sum();
			sb.AppendLine();
			sb.AppendLine($"Zombie layer: {total} zombies in {totalCells} cells. By class: " + string.Join(", ", from i in Enumerable.Range(0, Classes.Length)
				where totalByClass[i] > 0
				select $"{Classes[i]} {totalByClass[i]} (nearest {minDist[i]} cells)"));
			sb.AppendLine();
			sb.AppendLine($"By distance from the command center (rings of {Ring} cells; open = land without trees/mountains):");
			sb.AppendLine("  ring       land    open  z-cells  1/2/3 per cell     zombies  per 1000 open   " + string.Join(" ", from k in Classes
				select k.PadLeft(8)));
			for (int j = 0; j < num; j++)
			{
				RingStat r = rings[j];
				if (r.Land == 0 && r.ZombieCells == 0)
				{
					continue;
				}
				int zs = r.ByClass.Sum();
				string per = ((r.Open > 0) ? ((double)zs * 1000.0 / (double)r.Open).ToString("0.0", CultureInfo.InvariantCulture) : "-");
				sb.AppendLine(string.Format("  {0,3}-{1,-3}  {2,7} {3,7} {4,8}  {5,16} {6,10} {7,14}   ", j * Ring, (j + 1) * Ring, r.Land, r.Open, r.ZombieCells, $"{r.CellsByLevel[1]}/{r.CellsByLevel[2]}/{r.CellsByLevel[3]}", zs, per) + string.Join(" ", from v in r.ByClass
					select v.ToString().PadLeft(8)));
			}
			Dictionary<string, List<int>> dictionary2 = new Dictionary<string, List<int>>();
			foreach (object item3 in extras)
			{
				if (item3 is DXEntity dXEntity2)
				{
					string key = dXEntity2.TemplateName ?? dXEntity2.GetType().Name;
					if (!dictionary2.TryGetValue(key, out var value2))
					{
						value2 = (dictionary2[key] = new List<int>());
					}
					value2.Add((int)Math.Round(Math.Sqrt((double)((dXEntity2.CellX - cc.X) * (dXEntity2.CellX - cc.X) + (dXEntity2.CellY - cc.Y) * (dXEntity2.CellY - cc.Y)))));
				}
			}
			sb.AppendLine();
			sb.AppendLine("Extra entities (placed by the generator; count, distance from the command center min/median/max):");
			foreach (KeyValuePair<string, List<int>> item4 in dictionary2.OrderByDescending((KeyValuePair<string, List<int>> kv) => kv.Value.Count))
			{
				List<int> list = item4.Value.OrderBy((int v) => v).ToList();
				sb.AppendLine($"  {item4.Key,-36} {list.Count,6}   {list[0]}/{list[list.Count / 2]}/{list[list.Count - 1]}");
			}
			Config current = Config.Current;
			string opts = ((playableCells > 256 && current != null) ? ("-" + new string[3] { "nearfar", "even", "vanilla" }[Math.Max(0, Math.Min(2, current.ZombieSpread))] + ((current.ZombieTypes == 0) ? "-stretched" : "-vanillatypes") + ((current.ZombieExtras == 0) ? "-moreextras" : "")) : "");
			string inst = (string.IsNullOrEmpty(current?.Instance) ? "" : ("-" + current.Instance));
			string text2 = $"map-report-{themeType}-{seed}-{playableCells}{opts}{inst}.txt";
			string directoryName = Path.GetDirectoryName(Log.FilePath);
			if (!string.IsNullOrEmpty(directoryName))
			{
				File.WriteAllText(Path.Combine(directoryName, text2), sb.ToString());
			}
			Log.Info($"Map report: {total} zombies in {totalCells} cells (" + string.Join(", ", from i in Enumerable.Range(0, Classes.Length)
				where totalByClass[i] > 0
				select $"{Classes[i]} {totalByClass[i]}") + $"); {extras.Count} extra entities; written to {text2}");
		}
		catch (Exception e)
		{
			Log.Error("Map report failed", e);
		}
	}

	private static Array CellsOf(object layer)
	{
		if (layer == null)
		{
			return null;
		}
		return layer.GetType().GetField("_Cells", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(layer) as Array;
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

	/// <summary>Numbers, enums, strings and ranges (First..Last); null for anything else.</summary>
	private static string Fmt(object v)
	{
		if (v == null)
		{
			return null;
		}
		if (v is string s)
		{
			return "\"" + s + "\"";
		}
		if (v is Enum || v is bool)
		{
			return v.ToString();
		}
		if (v is IConvertible convertible && v.GetType().IsPrimitive)
		{
			return convertible.ToString(CultureInfo.InvariantCulture);
		}
		Type type = v.GetType();
		if (type.Name.StartsWith("DXRange", StringComparison.Ordinal))
		{
			object first = type.GetProperty("First")?.GetValue(v) ?? type.GetField("First")?.GetValue(v);
			object last = type.GetProperty("Last")?.GetValue(v) ?? type.GetField("Last")?.GetValue(v);
			return Fmt(first) + ".." + Fmt(last);
		}
		return null;
	}
}
