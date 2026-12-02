using System;
using System.Collections;
using System.Drawing;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// 0.19.1: zombie population control on maps larger than x1 (doc 25). Map making is host-only (the clients load the
/// host's save), so this can change the generated map freely; it uses its own seeded random numbers, never the game's.
/// <list type="bullet">
/// <item><see cref="Config.ZombieExtras"/> = 0: before the map is made, the theme's doom village, giant, mutant and raven
/// counts are multiplied by the area factor (restored afterwards).</item>
/// <item>After the map is made, before it is painted, the zombie layer is post-processed: cells are thinned
/// (<see cref="Config.ZombieSpread"/>) and each kept cell's class is re-rolled with the game's own odds but with the
/// medium / strong / powerful distances stretched by the map's width (<see cref="Config.ZombieTypes"/> = 0).</item>
/// </list>
/// At x1 nothing changes.
/// </summary>
public static class ZombieScale
{
	/// <summary>The vanilla map's playable diamond radius (|dx| + |dy| in cells) around the colony.</summary>
	private const double VanillaReach = 128.0;

	/// <summary>Spread 0: beyond the vanilla reach a cell is kept with probability (reach / distance)^this
	/// (x2: about 1.4x a normal map's zombies in all).</summary>
	private const double FarFalloff = 6.0;

	private static readonly BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	/// <summary>The area factor of the map to be made (1 at x1).</summary>
	public static double AreaFactor(object p)
	{
		int num = Convert.ToInt32(Prop(p, "NCells") ?? 256);
		double num2 = (double)num / 256.0;
		return Math.Max(1.0, num2 * num2);
	}

	/// <summary>Before the map is made: scales the theme's extras when asked. Returns the undo (or null).</summary>
	public static Action BeforeGenerate(object p, Config cfg)
	{
		double area = AreaFactor(p);
		if (area <= 1.0001 || cfg.ZombieExtras != 0)
		{
			return null;
		}
		object theme = Theme(p);
		if (theme == null)
		{
			return null;
		}
		try
		{
			PropertyInfo villages = theme.GetType().GetProperty("NumDoomVillages", Inst);
			PropertyInfo ravens = theme.GetType().GetProperty("NumRavens", Inst);
			PropertyInfo giants = theme.GetType().GetProperty("NumInfectedGiants", Inst);
			PropertyInfo mutants = theme.GetType().GetProperty("NumInfectedMutants", Inst);
			object v0 = villages.GetValue(theme);
			object r0 = ravens.GetValue(theme);
			int g0 = (int)giants.GetValue(theme);
			int m0 = (int)mutants.GetValue(theme);
			// 0.19.4: random rounding (from the map seed): x1.5 of 1 village is 1 or 2, so on average 1.5.
			Random random = new Random(Convert.ToInt32(Prop(p, "Seed") ?? 0) * 17 + 3);
			DXRange<int> v1 = Scaled((DXRange<int>)v0, area, random.NextDouble());
			DXRange<int> r1 = Scaled((DXRange<int>)r0, area, random.NextDouble());
			int g1 = RoundRandom((double)g0 * area, random.NextDouble());
			int m1 = RoundRandom((double)m0 * area, random.NextDouble());
			villages.SetValue(theme, v1);
			ravens.SetValue(theme, r1);
			giants.SetValue(theme, g1);
			mutants.SetValue(theme, m1);
			Log.Info($"Zombie scale: map area x{area:0.##}: doom villages {((DXRange<int>)v0).First}..{((DXRange<int>)v0).Last} -> {v1.First}..{v1.Last}, giants {g0} -> {g1}, mutants {m0} -> {m1}, ravens {((DXRange<int>)r0).First}..{((DXRange<int>)r0).Last} -> {r1.First}..{r1.Last} (per population step, before the game's own multipliers)");
			return delegate
			{
				villages.SetValue(theme, v0);
				ravens.SetValue(theme, r0);
				giants.SetValue(theme, g0);
				mutants.SetValue(theme, m0);
			};
		}
		catch (Exception e)
		{
			Log.Error("Zombie scale: scaling the theme's extras failed", e);
			return null;
		}
	}

	/// <summary>After the map is made, before it is painted: thins the zombie layer and re-rolls the zombie types.</summary>
	public static void AfterGenerate(object level, object p, int seed, Config cfg)
	{
		try
		{
			double area = AreaFactor(p);
			if (area <= 1.0001 || (cfg.ZombieSpread == 2 && cfg.ZombieTypes != 0))
			{
				return;
			}
			double linear = Math.Sqrt(area);
			object drawer = Prop(Prop(level, "Extension"), "MapDrawer");
			object layer = Prop(drawer, "LayerZombies");
			Array cells = layer?.GetType().GetField("_Cells", Inst)?.GetValue(layer) as Array;
			IList extras = Prop(drawer, "ExtraEntities") as IList;
			object theme = Theme(p);
			if (cells == null || extras == null || theme == null)
			{
				Log.Warn("Zombie scale: the map's zombie layer wasn't found - left as the game made it");
				return;
			}
			Type enumType = cells.GetType().GetElementType();
			int nCells = cells.GetLength(0);
			Point cc = new Point(nCells / 2, nCells / 2);
			foreach (object item in extras)
			{
				if (item is DXEntity dXEntity && dXEntity.GetType().Name == "CommandCenter")
				{
					cc = dXEntity.Cell;
					break;
				}
			}
			bool reroll = cfg.ZombieTypes == 0;
			Random random = new Random(seed * 31 + 7);
			object none = Enum.ToObject(enumType, 0);
			int before = 0;
			int after = 0;
			int cellsBefore = 0;
			int cellsAfter = 0;
			// Pass 1: thin. One draw per cell for keeping, one for the type, in cell order: the same seed and options
			// make the same map.
			System.Collections.Generic.List<(int x, int y, string name, int r)> kept = new System.Collections.Generic.List<(int, int, string, int)>();
			int keptZombies = 0;
			for (int x = 0; x < nCells; x++)
			{
				for (int y = 0; y < nCells; y++)
				{
					object value = cells.GetValue(x, y);
					if (Convert.ToInt32(value) == 0)
					{
						continue;
					}
					string name = value.ToString();
					int n = Count(name);
					before += n;
					cellsBefore++;
					int dx = x - cc.X;
					int dy = y - cc.Y;
					double keep = Keep(cfg.ZombieSpread, area, (double)(Math.Abs(dx) + Math.Abs(dy)));
					double k = random.NextDouble();
					int r = random.Next(30, 100);
					if (k >= keep)
					{
						cells.SetValue(none, x, y);
						continue;
					}
					kept.Add((x, y, name, r));
					keptZombies += n;
				}
			}
			// 0.19.3: how far the type distances stretch. Spread evenly or at normal density, the zombies cover the whole
			// larger map: stretch by its width (sqrt of the area). Near/far keeps them mostly within a normal map's reach,
			// so stretching by the width put most strong/powerful zones in the thinned outskirts (easier than normal):
			// stretch by sqrt(kept zombies / a normal map's), i.e. as if they filled a map of that size.
			if (cfg.ZombieSpread == 0 && before > 0)
			{
				double normal = (double)before / area;
				linear = Math.Max(1.0, Math.Min(linear, Math.Sqrt((double)keptZombies / normal)));
			}
			double med = Convert.ToDouble(Prop(theme, "MinDistanceForMediumInfected")) * linear;
			double strong = Convert.ToDouble(Prop(theme, "MinDistanceForStrongInfected")) * linear;
			double pow = Convert.ToDouble(Prop(theme, "MinDistanceForPowerfulInfected")) * linear;
			// Pass 2: the types.
			foreach (var c in kept)
			{
				int n2 = Count(c.name);
				int dx2 = c.x - cc.X;
				int dy2 = c.y - cc.Y;
				if (reroll && TryReroll(c.name, Math.Sqrt((double)(dx2 * dx2 + dy2 * dy2)), c.r, med, strong, pow, out var newName))
				{
					cells.SetValue(Enum.Parse(enumType, newName), c.x, c.y);
					n2 = Count(newName);
				}
				after += n2;
				cellsAfter++;
			}
			Log.Info(string.Format("Zombie scale: map area x{0:0.##}, {1}, types {2}: {3} zombies in {4} cells -> {5} in {6} (x{7:0.00} vs the game's map; a normal map of this kind ~{8:0})", area, new string[3] { "normal density near the colony, fewer further out", "a normal map's total spread evenly", "normal density everywhere" }[Math.Max(0, Math.Min(2, cfg.ZombieSpread))], reroll ? $"stretched x{linear:0.00} (medium {med:0}, strong {strong:0}, powerful {pow:0} cells)" : "at the game's distances", before, cellsBefore, after, cellsAfter, (before > 0) ? ((double)after / (double)before) : 1.0, (double)before / area));
		}
		catch (Exception e)
		{
			Log.Error("Zombie scale: changing the zombie layer failed (the map keeps the game's zombies)", e);
		}
	}

	/// <summary>The chance a zombie cell at diamond distance <paramref name="dd"/> from the colony stays.</summary>
	private static double Keep(int spread, double area, double dd)
	{
		switch (spread)
		{
		case 1:
			return 1.0 / area;
		case 2:
			return 1.0;
		default:
			if (!(dd <= VanillaReach))
			{
				return Math.Pow(VanillaReach / dd, FarFalloff);
			}
			return 1.0;
		}
	}

	/// <summary>
	/// The game's type rule (Class44: a roll r in 30..99 for a cell that has zombies; weak below the medium distance or
	/// r &lt; 50; beyond it medium, strong beyond the strong distance, powerful for r &gt;= 60 beyond the powerful one) at
	/// the stretched distances. The zombie count per cell is kept (powerful cells hold 1-2: count 1-2 maps to Powerful1).
	/// </summary>
	private static bool TryReroll(string name, double d, int r, double med, double strong, double pow, out string newName)
	{
		newName = null;
		string cls = (name.StartsWith("Weak", StringComparison.Ordinal) ? "Weak" : (name.StartsWith("Medium", StringComparison.Ordinal) ? "Medium" : (name.StartsWith("Strong", StringComparison.Ordinal) ? "Strong" : (name.StartsWith("Powerful", StringComparison.Ordinal) ? "Powerful" : null))));
		if (cls == null)
		{
			return false;
		}
		int level = ((cls == "Powerful") ? ((name == "Powerful1") ? 2 : 3) : Math.Max(1, Math.Min(3, Count(name))));
		string to = ((d < med || r < 50) ? "Weak" : ((r >= 60 && d >= pow) ? "Powerful" : ((d >= strong) ? "Strong" : "Medium")));
		newName = ((to == "Powerful") ? ((level <= 2) ? "Powerful1" : "Powerful2") : (to + level));
		return true;
	}

	private static int Count(string name)
	{
		if (string.IsNullOrEmpty(name) || !char.IsDigit(name[name.Length - 1]))
		{
			return 1;
		}
		return name[name.Length - 1] - 48;
	}

	/// <summary>Rounds down or up at random, in proportion to the fraction (u: a uniform draw in [0, 1)).</summary>
	private static int RoundRandom(double v, double u)
	{
		return (int)Math.Floor(v + u);
	}

	private static DXRange<int> Scaled(DXRange<int> r, double area, double u)
	{
		int first = RoundRandom((double)r.First * area, u);
		int last = RoundRandom((double)r.Last * area, u);
		if (r.First > 0 && first < 1)
		{
			first = 1;
		}
		return new DXRange<int>(first, Math.Max(first, last));
	}

	private static object Theme(object p)
	{
		object obj = Prop(p, "ThemeType");
		if (obj != null && G.M("ZX.GameSystems.ZXMapTheme::smethod_2").Invoke(null, null) is IDictionary dictionary && dictionary.Contains(obj))
		{
			return dictionary[obj];
		}
		return null;
	}

	private static object Prop(object o, string name)
	{
		if (o == null)
		{
			return null;
		}
		try
		{
			return o.GetType().GetProperty(name, Inst)?.GetValue(o);
		}
		catch
		{
			return null;
		}
	}
}
