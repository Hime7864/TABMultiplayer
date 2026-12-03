using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// Multi-colony co-op (branch "multicolony", doc 26), stage 1: spawning only. With --colonies 2 a new map gets:
/// <list type="bullet">
/// <item>no zombies and no extras: the zombie layer is emptied, and doom villages, giants, mutants and ravens are set to 0
/// while the map is made (restored afterwards);</item>
/// <item>two command centers with their starting units, placed symmetrically about the map's centre along the screen's
/// horizontal (left and right), so both are equally far from the map's edges.</item>
/// </list>
/// The game makes the map as usual (one colony in the middle); this moves that colony to the first spot and copies the
/// command center and its starting units (from their templates) to the second. Map making is host-only, so this can't
/// desync. Who controls what, and the resource pools, are later stages.
/// </summary>
public static class MultiColony
{
	private static readonly BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	/// <summary>How far the colonies sit from the centre, as a share of the map's half-width along the screen's horizontal.</summary>
	public const double SpreadShare = 0.45;

	/// <summary>Extra free cells wanted around a command center (its starting units stand within this margin).</summary>
	private const int Margin = 6;

	public static bool On(Config cfg)
	{
		return cfg != null && cfg.Colonies >= 2;
	}

	/// <summary>Before the map is made: no doom villages, giants, mutants or ravens. Returns the undo.</summary>
	public static Action BeforeGenerate(object p, Config cfg)
	{
		if (!On(cfg))
		{
			return null;
		}
		object theme = Theme(p);
		if (theme == null)
		{
			Log.Warn("Multi-colony: the map theme wasn't found - extras left as they are");
			return null;
		}
		try
		{
			Type type = theme.GetType();
			PropertyInfo villages = type.GetProperty("NumDoomVillages", Inst);
			PropertyInfo ravens = type.GetProperty("NumRavens", Inst);
			PropertyInfo giants = type.GetProperty("NumInfectedGiants", Inst);
			PropertyInfo mutants = type.GetProperty("NumInfectedMutants", Inst);
			object v0 = villages.GetValue(theme);
			object r0 = ravens.GetValue(theme);
			object g0 = giants.GetValue(theme);
			object m0 = mutants.GetValue(theme);
			villages.SetValue(theme, new DXRange<int>(0, 0));
			ravens.SetValue(theme, new DXRange<int>(0, 0));
			giants.SetValue(theme, 0);
			mutants.SetValue(theme, 0);
			Log.Info("Multi-colony: no doom villages, giants, mutants or ravens on this map");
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
			Log.Error("Multi-colony: turning the extras off failed", e);
			return null;
		}
	}

	/// <summary>After the map is made, before it is painted: empties the zombie layer and places the colonies.</summary>
	public static void AfterGenerate(object level, object p, int seed, Config cfg)
	{
		if (!On(cfg))
		{
			return;
		}
		try
		{
			object drawer = Prop(Prop(level, "Extension"), "MapDrawer");
			IList extras = Prop(drawer, "ExtraEntities") as IList;
			Array zombies = CellsOf(Prop(drawer, "LayerZombies"));
			Array terrain = CellsOf(Prop(drawer, "LayerTerrain"));
			Array objects = CellsOf(Prop(drawer, "LayerObjects"));
			if (extras == null || zombies == null || terrain == null || objects == null)
			{
				Log.Warn("Multi-colony: the map's layers weren't found - left as the game made it");
				return;
			}
			// 1. No zombies.
			Type elementType = zombies.GetType().GetElementType();
			object none = Enum.ToObject(elementType, 0);
			int cleared = 0;
			int nCells = zombies.GetLength(0);
			for (int x = 0; x < nCells; x++)
			{
				for (int y = 0; y < nCells; y++)
				{
					if (Convert.ToInt32(zombies.GetValue(x, y)) != 0)
					{
						zombies.SetValue(none, x, y);
						cleared++;
					}
				}
			}
			int removedZombies = 0;
			for (int num = extras.Count - 1; num >= 0; num--)
			{
				if (extras[num] is DXEntity dXEntity && IsZombie(dXEntity))
				{
					extras.RemoveAt(num);
					removedZombies++;
				}
			}
			Log.Info($"Multi-colony: zombie layer emptied ({cleared} cells), {removedZombies} placed zombies removed");
			// 2. The game's colony: the command center and its starting units (the units near it).
			DXEntity cc = extras.OfType<DXEntity>().FirstOrDefault((DXEntity e) => e.GetType().Name == "CommandCenter");
			if (cc == null)
			{
				Log.Warn("Multi-colony: no command center on the map - nothing placed");
				return;
			}
			Point ccCell = cc.Cell;
			List<DXEntity> units = extras.OfType<DXEntity>().Where((DXEntity e) => e != cc && IsStartingUnit(e) && Dist(e.Cell, ccCell) <= 10.0).ToList();
			Log.Info($"Multi-colony: the game's colony at ({ccCell.X}, {ccCell.Y}): command center {cc.CellSize.Width}x{cc.CellSize.Height}, starting units: " + string.Join(", ", from u in units
				group u by u.GetType().Name into g
				select g.Key + " x" + g.Count()));
			// 3. The spots: symmetric about the playable area's centre along the screen's horizontal, which is the cell
			// direction (1, -1) (the playable area is the diamond |dx| + |dy| <= half-width in cells).
			int playable = (int)Math.Round((double)nCells * Convert.ToDouble(Prop(level, "FactorPlayableArea") ?? 1.0));
			Point centre = new Point(nCells / 2, nCells / 2);
			int t = (int)Math.Round((double)playable / 2.0 * SpreadShare / 2.0);
			Point[] wanted = new Point[2]
			{
				new Point(centre.X - t, centre.Y + t),
				new Point(centre.X + t, centre.Y - t)
			};
			int w = cc.CellSize.Width;
			int h = cc.CellSize.Height;
			Point[] spots = new Point[2];
			for (int i = 0; i < 2; i++)
			{
				Point? point = FindFreeSpot(wanted[i], w + 2 * Margin, h + 2 * Margin, terrain, objects, extras, cc, units, nCells);
				if (!point.HasValue)
				{
					Log.Warn($"Multi-colony: no free {w + 2 * Margin}x{h + 2 * Margin} area near ({wanted[i].X}, {wanted[i].Y}) - colony {i + 1} placed there anyway");
				}
				spots[i] = point ?? wanted[i];
			}
			// 4. Colony 1 = the game's colony, moved. Colony 2 = copies from the templates.
			Point offset1 = new Point(spots[0].X - ccCell.X, spots[0].Y - ccCell.Y);
			cc.Cell = spots[0];
			foreach (DXEntity item in units)
			{
				item.Cell = new Point(item.CellX + offset1.X, item.CellY + offset1.Y);
			}
			ClearAround(spots[0], w, h, extras, cc, units);
			DXEntity cc2 = Copy(cc);
			if (cc2 == null)
			{
				Log.Warn("Multi-colony: the command center couldn't be copied - only one colony");
				return;
			}
			cc2.Cell = spots[1];
			extras.Add(cc2);
			List<DXEntity> units2 = new List<DXEntity>();
			foreach (DXEntity item2 in units)
			{
				DXEntity dXEntity2 = Copy(item2);
				if (dXEntity2 != null)
				{
					dXEntity2.Cell = new Point(item2.CellX - spots[0].X + spots[1].X, item2.CellY - spots[0].Y + spots[1].Y);
					extras.Add(dXEntity2);
					units2.Add(dXEntity2);
				}
			}
			ClearAround(spots[1], w, h, extras, cc2, units2);
			double d = Dist(spots[0], spots[1]);
			Log.Info($"Multi-colony: 2 colonies at ({spots[0].X}, {spots[0].Y}) and ({spots[1].X}, {spots[1].Y}) (wanted ({wanted[0].X}, {wanted[0].Y}) and ({wanted[1].X}, {wanted[1].Y})), {d:0} cells apart; edge distance (|dx|+|dy| from the centre vs the half-width {playable / 2}): {Diamond(spots[0], centre)} and {Diamond(spots[1], centre)}; colony 2 got {units2.Count} of {units.Count} starting units");
		}
		catch (Exception e)
		{
			Log.Error("Multi-colony: placing the colonies failed", e);
		}
	}

	/// <summary>The nearest spot (spiral search, up to 40 cells) whose surrounding area is open land: earth or grass, no
	/// trees, mountains or other objects, and no generated entity in it (other than the colony being moved).</summary>
	private static Point? FindFreeSpot(Point wanted, int bw, int bh, Array terrain, Array objects, IList extras, DXEntity cc, List<DXEntity> units, int nCells)
	{
		List<Rectangle> taken = new List<Rectangle>();
		foreach (object extra in extras)
		{
			if (extra is DXEntity dXEntity && dXEntity != cc && !units.Contains(dXEntity))
			{
				Rectangle cellArea = dXEntity.CellArea;
				taken.Add((cellArea.Width > 0) ? cellArea : new Rectangle(dXEntity.CellX, dXEntity.CellY, 1, 1));
			}
		}
		for (int r = 0; r <= 40; r++)
		{
			for (int dx = -r; dx <= r; dx++)
			{
				for (int dy = -r; dy <= r; dy++)
				{
					if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r)
					{
						continue;
					}
					Point point = new Point(wanted.X + dx, wanted.Y + dy);
					Rectangle area = new Rectangle(point.X - bw / 2, point.Y - bh / 2, bw, bh);
					if (area.Left < 2 || area.Top < 2 || area.Right > nCells - 2 || area.Bottom > nCells - 2 || !Open(area, terrain, objects) || taken.Any((Rectangle tr) => tr.IntersectsWith(area)))
					{
						continue;
					}
					return point;
				}
			}
		}
		return null;
	}

	private static bool Open(Rectangle area, Array terrain, Array objects)
	{
		for (int x = area.Left; x < area.Right; x++)
		{
			for (int y = area.Top; y < area.Bottom; y++)
			{
				string text = terrain.GetValue(x, y)?.ToString();
				if (text != "Earth" && text != "Grass")
				{
					return false;
				}
				if (objects.GetValue(x, y)?.ToString() != "None")
				{
					return false;
				}
			}
		}
		return true;
	}

	/// <summary>Removes generated entities (pickups, ruins, ...) that would overlap a colony.</summary>
	private static void ClearAround(Point spot, int w, int h, IList extras, DXEntity cc, List<DXEntity> units)
	{
		Rectangle rectangle = new Rectangle(spot.X - w / 2 - 2, spot.Y - h / 2 - 2, w + 4, h + 4);
		for (int num = extras.Count - 1; num >= 0; num--)
		{
			if (extras[num] is DXEntity dXEntity && dXEntity != cc && !units.Contains(dXEntity) && dXEntity.GetType().Name != "CommandCenter" && rectangle.Contains(dXEntity.Cell))
			{
				Log.Info($"Multi-colony: removed {dXEntity.GetType().Name} at ({dXEntity.CellX}, {dXEntity.CellY}) from a colony's spot");
				extras.RemoveAt(num);
			}
		}
	}

	/// <summary>A new entity from the same template (null if there is none).</summary>
	private static DXEntity Copy(DXEntity e)
	{
		object template = e.Template;
		if (template == null)
		{
			return null;
		}
		// mc2: DXEntityTemplate.CreateInstance(DXRandom random = null) - one optional parameter (mc1 looked for none).
		MethodInfo method = template.GetType().GetMethods(Inst).FirstOrDefault((MethodInfo m) => m.Name == "CreateInstance" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.Name == "DXRandom");
		return method?.Invoke(template, new object[1]) as DXEntity;
	}

	private static int _inGameLogged;

	private static double _inGameAt;

	/// <summary>
	/// mc2: once the level is running (and again 10 s later), logs every command center and starting unit actually in
	/// the game: where it is, whether it's enabled, in the scene and drawn. To see what became of the placed colonies.
	/// </summary>
	public static void InGameFrame(Config cfg)
	{
		if (!On(cfg) || _inGameLogged >= 2)
		{
			return;
		}
		try
		{
			DXGame current = DXGame.Current;
			if (current == null)
			{
				return;
			}
			double num = (double)Environment.TickCount / 1000.0;
			if (_inGameLogged == 0 && _inGameAt == 0.0)
			{
				_inGameAt = num + 3.0;
				return;
			}
			if (num < _inGameAt)
			{
				return;
			}
			_inGameLogged++;
			_inGameAt = num + 10.0;
			Type type = G.T("ZX.Entities.CommandCenter");
			Type type2 = G.T("ZX.Entities.Unit");
			List<DXEntity> list = current.EntitiesOfType(type).ToList();
			Log.Info($"Multi-colony (in game, check {_inGameLogged}): {list.Count} command center(s), {current.EntitiesOfType(type2).Count()} units, {current.EntitiesOfType(typeof(DXEntity)).Count()} entities in all");
			foreach (DXEntity item in list)
			{
				Log.Info($"  CommandCenter id {item.ID} at ({item.CellX}, {item.CellY}), position ({item.Position.X:0.0}, {item.Position.Y:0.0}), enabled {Prop(item, "Enabled") ?? "?"}, disposed {item.Disposed}, in scene {item.InScene}, scene object {((item.SceneObject == null) ? "none" : ("visible " + item.SceneObject.Visible))}");
			}
			foreach (DXEntity item2 in current.EntitiesOfType(type2).Where((DXEntity u) => IsStartingUnit(u)).Take(12))
			{
				Log.Info($"  {item2.GetType().Name} id {item2.ID} at ({item2.CellX}, {item2.CellY}), enabled {Prop(item2, "Enabled") ?? "?"}");
			}
		}
		catch (Exception e)
		{
			_inGameLogged = 2;
			Log.Error("Multi-colony: the in-game check failed", e);
		}
	}

	private static bool IsZombie(DXEntity e)
	{
		for (Type type = e.GetType(); type != null; type = type.BaseType)
		{
			if (type.Name == "Zombie")
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>A colonist unit (rangers, soldiers, ...): a ZX unit that isn't a building, a zombie or a pickup.</summary>
	private static bool IsStartingUnit(DXEntity e)
	{
		bool flag = false;
		for (Type type = e.GetType(); type != null; type = type.BaseType)
		{
			string name = type.Name;
			if (name == "Building" || name == "Zombie" || name.StartsWith("Pickable", StringComparison.Ordinal))
			{
				return false;
			}
			if (name == "HumanArmyUnit" || name == "Human" || name == "Unit")
			{
				flag = true;
			}
		}
		return flag;
	}

	private static double Dist(Point a, Point b)
	{
		return Math.Sqrt((double)((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y)));
	}

	private static int Diamond(Point a, Point c)
	{
		return Math.Abs(a.X - c.X) + Math.Abs(a.Y - c.Y);
	}

	private static Array CellsOf(object layer)
	{
		return layer?.GetType().GetField("_Cells", Inst)?.GetValue(layer) as Array;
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
