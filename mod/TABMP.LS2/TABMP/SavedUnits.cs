using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP;

/// <summary>
/// 0.20.0 (issue #3): a saved game's units while the game sets the level up again (Class54::method_5).
/// <para>
/// How the game loads a survival save: the map's scenery is made again from the map's seed (about 50k objects, with
/// new ids from this PC's counter); then the saved units (ZXLevelState.LevelEntities: buildings, units, the horde
/// generators, ...) are added - each one only if no scenery object has its id - and the zombies
/// (LevelFastSerializedEntities: template, id, position) are made and given their saved ids, and the game gives one a
/// new id if its id is taken. A save keeps its units' ids, many in the host's local band, so when the counter passed
/// over them while the scenery was made, saved units were silently left out (on this PC only) and zombies got new ids
/// (on this PC only): "units exist on one PC only" after a reload, and once the four horde generators (N, S, E, W) had
/// been left out, the save had none and no hordes came ("Scanning Events Generator: Generator not found").
/// </para>
/// <para>
/// DXEntity.Flags is saved with every unit, so a unit that was disposed or being freed when the game was saved came back
/// after a load as one the game never updates or removes (no damage taken, no moves, no death, not selectable), and a
/// dead one stayed dead for good: <see cref="DropDeadUnits"/> keeps both out of a save and out of a load.
/// </para>
/// </summary>
public static class SavedUnits
{
	/// <summary>The local counter moves past the saved ids (off with --no-reserve-load-ids: the ids are only counted).</summary>
	public static bool Reserve = true;

	private static readonly Dictionary<Type, PropertyInfo> _tupleA = new Dictionary<Type, PropertyInfo>();

	/// <summary>Before the level is set up: dead or removed units are dropped, then this PC's id counter moves past every saved id (see SimContext.ReserveSavedIds).</summary>
	public static void BeforeSetup(DXLevel level)
	{
		TABMP.Sim.BehaviourTable.Prepare("as a level was set up (the main menu's call didn't come)");
		List<ulong> list = new List<ulong>();
		int levelEntities = 0;
		int salvable = 0;
		int fast = 0;
		int extra = 0;
		if (level?.Entities != null)
		{
			foreach (DXEntity entity in level.Entities)
			{
				if (entity != null)
				{
					list.Add(entity.ID);
					levelEntities++;
				}
			}
		}
		object obj = Hud.LevelState();
		if (obj != null)
		{
			if (Prop(obj, "LevelEntities") is IDictionary dictionary)
			{
				DropDeadUnits(dictionary, "Level load");
				foreach (object key in dictionary.Keys)
				{
					if (key is ulong item)
					{
						list.Add(item);
						salvable++;
					}
				}
			}
			if (Prop(obj, "LevelFastSerializedEntities") is IDictionary dictionary2)
			{
				foreach (object value in dictionary2.Values)
				{
					if (!(value is IEnumerable enumerable))
					{
						continue;
					}
					foreach (object item2 in enumerable)
					{
						if (item2 != null && TupleA(item2) is ulong item3)
						{
							list.Add(item3);
							fast++;
						}
					}
				}
			}
		}
		try
		{
			if (Prop(Prop(level?.Extension, "MapDrawer"), "ExtraEntities") is IEnumerable enumerable2)
			{
				foreach (object item4 in enumerable2)
				{
					if (item4 is DXEntity dXEntity)
					{
						list.Add(dXEntity.ID);
						extra++;
					}
				}
			}
		}
		catch
		{
		}
		SimContext.ReserveSavedIds(list, $"{salvable} saved units, {fast} zombies, {levelEntities} level objects, {extra} map extras", Reserve);
	}

	/// <summary>The level set up last (Class54::method_5), checked when it is ready (<see cref="CheckReady"/>).</summary>
	private static DXLevel _pending;

	/// <summary>After the level is set up: its units are only added to the game over the next frames, so the check waits.</summary>
	public static void AfterSetup(DXLevel level)
	{
		_pending = level;
	}

	/// <summary>
	/// The level is ready (Session.OnLevelReady): saved units the game left out are logged; with <paramref name="restoreGenerators"/>
	/// (the host, before it saves the start state for the other player) missing horde generators are made again.
	/// </summary>
	public static void CheckReady(bool restoreGenerators)
	{
		DXLevel level = _pending;
		_pending = null;
		if (level == null)
		{
			return;
		}
		CheckLevel(level, restoreGenerators);
	}

	private static void CheckLevel(DXLevel level, bool restoreGenerators)
	{
		object obj = Hud.LevelState();
		if (obj == null)
		{
			return;
		}
		DXGame current = DXGame.Current;
		if (current != null && Prop(obj, "LevelEntities") is IDictionary dictionary)
		{
			int num = 0;
			int num2 = 0;
			Dictionary<string, int> dictionary2 = new Dictionary<string, int>();
			foreach (object value in dictionary.Values)
			{
				if (value is DXEntity dXEntity)
				{
					num2++;
					if (current.GetEntityByID(dXEntity.ID) != dXEntity)
					{
						num++;
						string key = G.ReadableTypeName(dXEntity.GetType()) ?? dXEntity.GetType().Name;
						dictionary2.TryGetValue(key, out var value2);
						dictionary2[key] = value2 + 1;
						if (num <= 12)
						{
							DXEntity entityByID = current.GetEntityByID(dXEntity.ID);
							Log.Warn($"Level load: saved {key} #{dXEntity.ID:X} at ({dXEntity.Position.X:0.#}, {dXEntity.Position.Y:0.#}) was left out - its id is taken by {((entityByID == null) ? "nothing (?)" : (G.ReadableTypeName(entityByID.GetType()) ?? entityByID.GetType().Name))}");
						}
					}
				}
			}
			if (num > 0)
			{
				Log.Warn($"Level load: {num} of {num2} saved units were left out by the game (their ids were taken): " + string.Join(", ", dictionary2.Select((KeyValuePair<string, int> p) => $"{p.Key} x{p.Value}")));
			}
			else
			{
				Log.Info($"Level load: all {num2} saved units are in the game");
			}
		}
		if (restoreGenerators)
		{
			RestoreGenerators(level, obj);
		}
	}

	/// <summary>
	/// A survival map's hordes come from four generator objects named N, S, E and W at the map's edges (Class44.smethod_2).
	/// A save that lost them (see above) never has hordes again; the ones the level's events name and the game lacks are
	/// made again here, the way the game makes them for a new map.
	/// </summary>
	private static void RestoreGenerators(DXLevel level, object levelState)
	{
		try
		{
			if (level == null || G.M("ZX.ZXCampaign::smethod_0").Invoke(null, null) != null)
			{
				return;
			}
			object obj = Prop(level.Extension, "LevelType");
			if (obj == null || obj.ToString() != "Exterior")
			{
				return;
			}
			HashSet<string> hashSet = new HashSet<string>(StringComparer.Ordinal);
			if (Prop(levelState, "LevelEvents") is IEnumerable enumerable)
			{
				foreach (object item in enumerable)
				{
					if (!(Prop(item, "Generators") is string text) || string.IsNullOrWhiteSpace(text))
					{
						continue;
					}
					string[] array = text.Trim().ToUpperInvariant().Replace("AND", "&").Replace("OR", "|")
						.Split(new char[2] { '&', '|' }, StringSplitOptions.RemoveEmptyEntries);
					foreach (string text2 in array)
					{
						string text3 = text2.Trim().Split(new char[3] { ' ', '\t', '(' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
						if (!string.IsNullOrEmpty(text3))
						{
							hashSet.Add(text3);
						}
					}
				}
			}
			if (hashSet.Count == 0)
			{
				return;
			}
			Type type = G.T("ZX.Components.CUnitGenerator");
			HashSet<string> hashSet2 = new HashSet<string>(StringComparer.Ordinal);
			IEnumerable enumerable2 = (IEnumerable)typeof(DXGame).GetMethod("ComponentsOfType", Type.EmptyTypes).MakeGenericMethod(type).Invoke(DXGame.Current, null);
			List<string> present = new List<string>();
			foreach (object item2 in enumerable2)
			{
				if (Prop(Prop(item2, "Configuration"), "Name") is string item3)
				{
					present.Add(item3 + ((item2 is DXComponent dc && dc.Entity != null) ? $" #{dc.Entity.ID:X}" : ""));
					hashSet2.Add(item3);
				}
			}
			List<string> list = hashSet.Where((string n) => !hashSet2.Contains(n)).ToList();
			if (list.Count == 0)
			{
				Log.Info("Level load: horde generators present (" + string.Join(", ", present.OrderBy((string n) => n)) + ")");
				return;
			}
			if (!(G.M("Class44::smethod_2").Invoke(null, new object[1] { level }) is IEnumerable enumerable3))
			{
				Log.Warn("Level load: the horde generators " + string.Join(", ", list) + " are missing, and the game made none to put back");
				return;
			}
			MethodInfo methodInfo = typeof(DXEntity).GetMethods().First((MethodInfo m) => m.Name == "AddComponent" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0).MakeGenericMethod(G.T("ZX.Components.CSalvable"));
			MethodInfo getComponent = typeof(DXEntity).GetMethods().First((MethodInfo m) => m.Name == "GetComponent" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0).MakeGenericMethod(type);
			List<string> list2 = new List<string>();
			HashSet<string> hashSet3 = new HashSet<string>(StringComparer.Ordinal);
			foreach (object item4 in enumerable3)
			{
				if (item4 is DXEntity dXEntity && Prop(Prop(getComponent.Invoke(dXEntity, null), "Configuration"), "Name") is string text4 && list.Contains(text4) && hashSet3.Add(text4))
				{
					// CSalvable: a save keeps the objects that have it, so the generator is saved with the game from now on
					methodInfo.Invoke(dXEntity, null);
					dXEntity.AddToScene();
					list2.Add($"{text4} #{dXEntity.ID:X} at ({dXEntity.Position.X:0}, {dXEntity.Position.Y:0})");
				}
			}
			List<string> list3 = list.Where((string n) => !hashSet3.Contains(n)).ToList();
			Log.Warn("Level load: the save had lost horde generators (no hordes could come): made again " + ((list2.Count > 0) ? string.Join("; ", list2) : "none") + ((list3.Count > 0) ? (" - still missing (not one of the game's own N/S/E/W): " + string.Join(", ", list3)) : ""));
		}
		catch (Exception ex)
		{
			Log.Warn("Level load: checking the horde generators failed: " + (ex.InnerException ?? ex).Message);
		}
	}

	/// <summary>
	/// After the game gathers a save's units (ZXLevelState.vmethod_0): dead or removed ones are dropped
	/// (<see cref="DropDeadUnits"/>); then how many there are and which generators (diagnostics).
	/// </summary>
	public static void AfterSaveGather(object levelState)
	{
		try
		{
			if (!(Prop(levelState, "LevelEntities") is IDictionary dictionary))
			{
				return;
			}
			DropDeadUnits(dictionary, "Save");
			Type type = G.T("ZX.Components.CUnitGenerator");
			MethodInfo getComponent = typeof(DXEntity).GetMethods().First((MethodInfo m) => m.Name == "GetComponent" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0).MakeGenericMethod(type);
			List<string> list = new List<string>();
			foreach (object value in dictionary.Values)
			{
				if (value is DXEntity dXEntity)
				{
					object obj = getComponent.Invoke(dXEntity, null);
					if (obj != null)
					{
						list.Add($"{Prop(Prop(obj, "Configuration"), "Name")} #{dXEntity.ID:X}");
					}
				}
			}
			Log.Info($"Save: {dictionary.Count} units kept, horde generators: " + ((list.Count > 0) ? string.Join(", ", list.OrderBy((string n) => n)) : "none"));
		}
		catch (Exception ex)
		{
			Log.Warn("Save: checking the kept units failed: " + ex.Message);
		}
	}

	/// <summary>
	/// Takes out of a save's units (ZXLevelState.LevelEntities, by id) the ones the game's own gather never means to keep:
	/// <list type="bullet">
	/// <item>flagged disposed or being freed to the pool: removed in the tick before the save, still in the game's lists
	/// until the next frame - saved with those flags (DXEntity.Flags is a saved property), such a unit came back as one
	/// the game never updates or removes;</item>
	/// <item>dead: the death step has run (CLife.DeathProccessed), or no life is left - unless it is a structure still
	/// being built, which the gather keeps too.</item>
	/// </list>
	/// A save made on a player above 0's PC used to hold the units the level had been loaded with, in their state at the
	/// save (see ColonySaves), the destroyed buildings and dead units among them; at a load these are dropped, which mends
	/// such a save. The same on every PC: only the save's own data, before any of it is made.
	/// </summary>
	private static void DropDeadUnits(IDictionary units, string where)
	{
		if (units == null || units.Count == 0)
		{
			return;
		}
		Type lifeType = G.T("ZX.Components.CLife");
		PropertyInfo life = lifeType.GetProperty("Life", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		PropertyInfo deathDone = lifeType.GetProperty("DeathProccessed", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		Type structure = G.T("ZX.Entities.Structure");
		PropertyInfo beingBuilt = structure.GetProperty("IsBeingBuilt", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		List<(ulong id, object key, string text)> dropped = null;
		foreach (DictionaryEntry item in units)
		{
			if (!(item.Value is DXEntity dXEntity))
			{
				continue;
			}
			string why = null;
			if (dXEntity.Disposed)
			{
				why = "disposed";
			}
			else if ((dXEntity.Flags & DXEntity.DXEntityFlags.FreeingToPool) != 0)
			{
				why = "being freed";
			}
			else
			{
				DXComponent dXComponent = dXEntity.Components?.FirstOrDefault((DXComponent c) => lifeType.IsInstanceOfType(c));
				if (dXComponent != null)
				{
					if ((bool)deathDone.GetValue(dXComponent))
					{
						why = "dead";
					}
					else if ((int)life.GetValue(dXComponent) <= 0 && !(structure.IsInstanceOfType(dXEntity) && (bool)beingBuilt.GetValue(dXEntity)))
					{
						why = "no life left";
					}
				}
			}
			if (why != null)
			{
				(dropped ?? (dropped = new List<(ulong, object, string)>())).Add((dXEntity.ID, item.Key, $"{G.ReadableTypeName(dXEntity.GetType()) ?? dXEntity.GetType().Name} #{dXEntity.ID:X} at ({dXEntity.CellX}, {dXEntity.CellY}) {why}"));
			}
		}
		if (dropped == null)
		{
			return;
		}
		foreach (var d in dropped)
		{
			units.Remove(d.key);
		}
		Log.Warn($"{where}: {dropped.Count} of the saved units were dead or already removed and are left out (kept, they would come back as units nothing can select, damage, move or kill): " + string.Join("; ", from d in dropped.OrderBy((d) => d.id).Take(16) select d.text) + ((dropped.Count > 16) ? $"; and {dropped.Count - 16} more" : ""));
	}

	/// <summary>
	/// Test (Ctrl+Shift+H with the test keys, host): removes every horde generator from this game, as a save that lost them,
	/// to try <see cref="RestoreGenerators"/>. The client keeps its own, so the save should be made and loaded right away.
	/// </summary>
	public static int RemoveGeneratorsForTest()
	{
		try
		{
			Type type = G.T("ZX.Components.CUnitGenerator");
			IEnumerable enumerable = (IEnumerable)typeof(DXGame).GetMethod("ComponentsOfType", Type.EmptyTypes).MakeGenericMethod(type).Invoke(DXGame.Current, null);
			List<DXEntity> list = new List<DXEntity>();
			foreach (object item in enumerable)
			{
				if (item is DXComponent dXComponent && dXComponent.Entity != null)
				{
					list.Add(dXComponent.Entity);
				}
			}
			// A generator has no scene object (it isn't drawn), so RemoveFromScene did nothing and the save kept it (the save
			// takes every object with CSalvable from the game's component lists): take it out of the game's lists directly.
			MethodInfo removeComponent = typeof(DXGame).GetMethod("RemoveComponentFromList", BindingFlags.Instance | BindingFlags.NonPublic);
			MethodInfo removeEntity = typeof(DXGame).GetMethod("RemoveEntityFromList", BindingFlags.Instance | BindingFlags.NonPublic);
			List<string> list2 = new List<string>();
			foreach (DXEntity item2 in list.Distinct())
			{
				list2.Add($"#{item2.ID:X} at ({item2.Position.X:0}, {item2.Position.Y:0})");
				if (Prop(item2, "Components") is IEnumerable enumerable2)
				{
					foreach (object item3 in enumerable2.Cast<object>().ToList())
					{
						removeComponent.Invoke(DXGame.Current, new object[1] { item3 });
					}
				}
				removeEntity.Invoke(DXGame.Current, new object[1] { item2 });
				try
				{
					DXLevel.Current?.Entities?.Remove(item2);
					(Prop(Prop(DXLevel.Current?.Extension, "MapDrawer"), "ExtraEntities") as IList)?.Remove(item2);
				}
				catch
				{
				}
			}
			int num = ((IEnumerable)typeof(DXGame).GetMethod("ComponentsOfType", Type.EmptyTypes).MakeGenericMethod(type).Invoke(DXGame.Current, null)).Cast<object>().Count();
			Log.Info($"TEST (Ctrl+Shift+H): {list2.Count} horde generators removed from this game: " + string.Join(", ", list2) + $"; {num} left in the game's lists");
			return list2.Count;
		}
		catch (Exception ex)
		{
			Log.Warn("TEST (Ctrl+Shift+H): removing the horde generators failed: " + (ex.InnerException ?? ex).Message);
			return 0;
		}
	}

	private static object Prop(object o, string name)
	{
		if (o == null)
		{
			return null;
		}
		return o.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(o);
	}

	private static object TupleA(object t)
	{
		Type type = t.GetType();
		if (!_tupleA.TryGetValue(type, out var value))
		{
			value = (_tupleA[type] = type.GetProperty("A"));
		}
		return value?.GetValue(t);
	}
}
