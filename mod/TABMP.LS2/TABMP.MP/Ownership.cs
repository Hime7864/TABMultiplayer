using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// Multi-colony stage 1 (mc14, doc 26): who owns what. On a map with two or more command centers every player's
/// entity (team Player) belongs to one colony, and each player selects and commands only their colony's (teams: the
/// players of one colour share a colony, <see cref="ColonyMap"/> - "owner" and "acting" here are colonies).
/// <list type="bullet">
/// <item>At the lockstep's start the table is rebuilt identically on every PC: from the owners carried over from
/// before the session's save (a resync), or else the command centers in id order are colonies 0, 1, ... and every
/// player entity belongs to the nearest command center's colony.</item>
/// <item>In the simulation, an entity made while an entity is updating belongs to that entity's owner (a unit trained
/// in a barracks, a colonist from a house); one made by a command belongs to the colony of the command's player (a building placed).
/// Every 30 ticks, player entities still without an owner (a neutral village that joined) take the nearest command
/// center's.</item>
/// <item>Entity ids change when a game is saved and loaded (every session start, every resync), so owners are carried
/// over by entity type and exact position: snapshot before the save, rebuilt after the load, and sent to the other
/// player at the end of start.bin.</item>
/// <item>The table is in the checksum (an order-free hash).</item>
/// </list>
/// Off (and costing nothing) on a normal one-colony map.
/// </summary>
public static class Ownership
{
	/// <summary>On for this session: the map had two or more command centers (or owners were carried over).</summary>
	public static volatile bool On;

	private static readonly ConcurrentDictionary<ulong, byte> _owner = new ConcurrentDictionary<ulong, byte>();

	private static readonly object _lock = new object();

	private static long _hash;

	/// <summary>The acting player + 1 on this thread (0: nobody): the updating entity's owner, or the command's player.</summary>
	[ThreadStatic]
	private static int _acting;

	/// <summary>The owners carried over a save and load: (type, x, y, owner), x and y in 1/64 cells... of scene units.</summary>
	private static List<(string type, int x, int y, byte owner)> _carry = new List<(string, int, int, byte)>();

	private static Func<object, int> _team;

	private static MethodInfo _selectedSetter;

	/// <summary>Player entities seen without an owner and given the nearest command center's (for the log).</summary>
	public static int Adopted;

	/// <summary>Entities given an owner as they were made.</summary>
	public static long Inherited;

	/// <summary>Selections of another player's entities refused on this PC.</summary>
	public static int SelectRefused;

	/// <summary>Command selections trimmed to the command's player's own entities.</summary>
	public static int CommandTrimmed;

	public static int Acting
	{
		get
		{
			return _acting - 1;
		}
		set
		{
			_acting = value + 1;
		}
	}

	/// <summary>
	/// mc36: the colony an updating entity nobody owns (zombies, giants, mutants, doom buildings) faces, + 1 (0: none):
	/// the player of the nearest command center. The colony state accessor and the HUD's command center answer with it
	/// in the simulation when nobody acts, so "the command center" in the zombies' code is the nearest one. It doesn't
	/// make anyone act (new entities aren't given to that player).
	/// </summary>
	[ThreadStatic]
	private static int _target;

	public static int Target => _target - 1;

	/// <summary>Swaps the acting player in; returns the previous one (give it back to <see cref="Restore"/>).</summary>
	public static int Enter(int player)
	{
		int result = _acting | (_target << 16);
		_acting = player + 1;
		return result;
	}

	public static void Restore(int saved)
	{
		_acting = saved & 0xFFFF;
		_target = saved >> 16;
	}

	/// <summary>An entity's update starts: its owner acts (returns the previous acting player for <see cref="Restore"/>).</summary>
	public static int EnterEntity(DXEntity e)
	{
		int result = _acting | (_target << 16);
		if (_owner.TryGetValue(e.ID, out var value))
		{
			_acting = value + 1;
		}
		else
		{
			_acting = 0;
			// a wave zombie faces the colony it was sent to (WaveSplit), anything else the nearest
			_target = (Colonies.On ? (WaveSplit.TargetOf(e) + 1) : 0);
		}
		return result;
	}

	/// <summary>The owner of an entity, or -1.</summary>
	public static int Of(DXEntity e)
	{
		if (e == null || !_owner.TryGetValue(e.ID, out var value))
		{
			return -1;
		}
		return value;
	}

	public static int Of(ulong id)
	{
		if (!_owner.TryGetValue(id, out var value))
		{
			return -1;
		}
		return value;
	}

	/// <summary>Every (entity id, owner) in the table.</summary>
	public static IEnumerable<KeyValuePair<ulong, byte>> Entries => _owner;

	/// <summary>The table's order-free hash (for the checksum).</summary>
	public static ulong Hash => (ulong)System.Threading.Interlocked.Read(ref _hash);

	public static int Count => _owner.Count;

	private static long Mix(ulong id, byte owner)
	{
		ulong num = id * 0x9E3779B97F4A7C15uL ^ (ulong)(owner + 1) * 0xC2B2AE3D27D4EB4FuL;
		num ^= num >> 29;
		num *= 0xBF58476D1CE4E5B9uL;
		return (long)(num ^ (num >> 32));
	}

	public static void Set(ulong id, int player)
	{
		if (player < 0 || player > 250)
		{
			return;
		}
		byte b = (byte)player;
		lock (_lock)
		{
			if (_owner.TryGetValue(id, out var value))
			{
				if (value == b)
				{
					return;
				}
				_hash ^= Mix(id, value);
			}
			_owner[id] = b;
			_hash ^= Mix(id, b);
		}
		ColonyParams.OwnerChanged(id, player);
	}

	private static void Remove(ulong id)
	{
		lock (_lock)
		{
			if (_owner.TryRemove(id, out var value))
			{
				_hash ^= Mix(id, value);
			}
		}
	}

	/// <summary>A sim id was just given (SimContext): the acting player owns the new entity.</summary>
	public static void Created(ulong id)
	{
		if (On && _acting > 0)
		{
			Set(id, _acting - 1);
			System.Threading.Interlocked.Increment(ref Inherited);
		}
	}

	private static int Team(DXEntity e)
	{
		if (_team == null)
		{
			MethodInfo getMethod = Hud.ZXEntityType.GetProperty("Team").GetGetMethod(nonPublic: true);
			ParameterExpression parameterExpression = Expression.Parameter(typeof(object), "o");
			_team = Expression.Lambda<Func<object, int>>(Expression.Convert(Expression.Call(Expression.Convert(parameterExpression, Hud.ZXEntityType), getMethod), typeof(int)), new ParameterExpression[1] { parameterExpression }).Compile();
		}
		return _team(e);
	}

	/// <summary>A player's entity (ZX entity, team Player = 0, not this PC's local scenery).</summary>
	public static bool IsPlayers(DXEntity e)
	{
		if (e != null && !e.Disposed && Hud.ZXEntityType.IsInstanceOfType(e) && !SimContext.IsPrivate(e.ID))
		{
			return Team(e) == 0;
		}
		return false;
	}

	private static bool IsCC(DXEntity e)
	{
		return e != null && !e.Disposed && e.GetType().Name == "CommandCenter";
	}

	private static int Key(float v)
	{
		return (int)Math.Round(v * 64f);
	}

	/// <summary>mc43: how many owners the last snapshot (or start.bin / a .tabmp) carries.</summary>
	public static int CarryCount => _carry.Count;

	/// <summary>The colonies the carried owners use (the highest owner + 1; 0 without a carry).</summary>
	public static int CarrySeats => (_carry.Count == 0) ? 0 : (_carry.Max(c => c.owner) + 1);

	/// <summary>How many carried owners find their entity in <paramref name="all"/> (ColonySaves: is a .tabmp this save's?).</summary>
	public static int CarryMatches(List<DXEntity> all)
	{
		return Match(all, _carry, null);
	}

	/// <summary>
	/// The carried owners given to the player entities of the same type at the very same position (ids change with a save
	/// and load, the positions don't), the entities in id order; <paramref name="set"/> null only counts. Returns how many.
	/// </summary>
	private static int Match(List<DXEntity> all, List<(string type, int x, int y, byte owner)> carry, Action<DXEntity, byte> set)
	{
		Dictionary<(string, int, int), Queue<byte>> dictionary = new Dictionary<(string, int, int), Queue<byte>>();
		foreach (var item in carry)
		{
			(string, int, int) key = (item.type, item.x, item.y);
			if (!dictionary.TryGetValue(key, out var value))
			{
				value = (dictionary[key] = new Queue<byte>());
			}
			value.Enqueue(item.owner);
		}
		int num = 0;
		foreach (DXEntity item2 in all.Where((DXEntity e) => e != null && !e.Disposed).OrderBy((DXEntity e) => e.ID))
		{
			if (IsPlayers(item2))
			{
				PointF position = item2.Position;
				if (dictionary.TryGetValue((item2.GetType().FullName, Key(position.X), Key(position.Y)), out var value2) && value2.Count > 0)
				{
					byte b = value2.Dequeue();
					set?.Invoke(item2, b);
					num++;
				}
			}
		}
		return num;
	}

	/// <summary>Before the session's save (StartRecording): the owners by entity type and position.</summary>
	public static void SnapshotForSave()
	{
		_carry = new List<(string, int, int, byte)>();
		if (!On)
		{
			return;
		}
		List<DXEntity> all = Engine.Entities(DXGame.Current).ToList();
		// mc37: one command center left can be this game with a colony's destroyed - then its entities are in the table
		if (all.Count((DXEntity e) => IsCC(e)) < 2 && !all.Any((DXEntity e) => e != null && !e.Disposed && _owner.ContainsKey(e.ID)))
		{
			// a different game (one colony) than the last multi-colony session
			Reset();
			return;
		}
		foreach (DXEntity item in all)
		{
			if (item != null && !item.Disposed && _owner.TryGetValue(item.ID, out var value) && IsPlayers(item))
			{
				PointF position = item.Position;
				_carry.Add((item.GetType().FullName, Key(position.X), Key(position.Y), value));
			}
		}
		Log.Info($"Ownership: {_carry.Count} owners kept for the reload (" + string.Join(", ", from c in _carry
			group c by c.owner into g
			orderby g.Key
			select "player " + g.Key + ": " + g.Count()) + ")");
	}

	/// <summary>At the end of start.bin (the host): the carried owners.</summary>
	public static void Write(BinaryWriter w)
	{
		w.Write(0x314E574F);
		w.Write(_carry.Count);
		foreach (var item in _carry)
		{
			w.Write(item.type);
			w.Write(item.x);
			w.Write(item.y);
			w.Write(item.owner);
		}
	}

	/// <summary>From the end of start.bin (the client, a replay): the carried owners, if there are any.</summary>
	public static void Read(BinaryReader r)
	{
		_carry = new List<(string, int, int, byte)>();
		Stream baseStream = r.BaseStream;
		if (baseStream.Length - baseStream.Position < 8 || r.ReadInt32() != 0x314E574F)
		{
			return;
		}
		// An entry is at least a 1-byte name length, two ints and a byte.
		int num = r.CheckCount(r.ReadInt32(), 10);
		for (int i = 0; i < num; i++)
		{
			string item = r.ReadStringBounded(1024);
			int item2 = r.ReadInt32();
			int item3 = r.ReadInt32();
			byte item4 = r.ReadByte();
			_carry.Add((item, item2, item3, item4));
		}
		Log.Info($"Ownership: {num} owners received with the start state");
	}

	/// <summary>The lockstep starts (both PCs, the same loaded state): rebuilds the table.</summary>
	public static void Begin(DXGame g)
	{
		lock (_lock)
		{
			_owner.Clear();
			_hash = 0L;
		}
		Adopted = 0;
		Inherited = 0L;
		SelectRefused = 0;
		CommandTrimmed = 0;
		List<DXEntity> list = Engine.Entities(g).Where((DXEntity e) => e != null && !e.Disposed).ToList();
		List<DXEntity> list2 = (from e in list
			where IsCC(e)
			orderby e.ID
			select e).ToList();
		List<(string, int, int, byte)> carry = _carry;
		_carry = new List<(string, int, int, byte)>();
		On = list2.Count >= 2 || carry.Count > 0;
		if (!On)
		{
			return;
		}
		InstallPatches();
		int num = 0;
		if (carry.Count > 0)
		{
			num = Match(list, carry, delegate(DXEntity e, byte o)
			{
				Set(e.ID, o);
			});
		}
		else
		{
			for (int i = 0; i < list2.Count; i++)
			{
				Set(list2[i].ID, i);
			}
		}
		int num2 = Adopt(list);
		string text = string.Join(", ", from e in list
			where Of(e) >= 0
			group e by Of(e) into gr
			orderby gr.Key
			select $"player {gr.Key}: {gr.Count()}");
		string text2 = string.Join(", ", list2.Select((DXEntity c) => $"player {Of(c)} at ({c.CellX}, {c.CellY})"));
		if (carry.Count > 0)
		{
			Log.Info($"Ownership on: {list2.Count} command centers ({text2}); {num} of {carry.Count} carried owners matched by type and position ({carry.Count - num} found no entity), {num2} player entities without one given the nearest command center's; {text}");
			if (num2 > 0 && num2 * 10 > num)
			{
				Log.Warn($"Ownership: {num2} player entities had no carried owner (only {num} did) - they went to the nearest command center's player, which may not be who built them");
			}
		}
		else
		{
			Log.Info($"Ownership on: {list2.Count} command centers ({text2}); no carried owners (a new game, or a save without its .tabmp): the command centers in id order are players 0, 1, ... and the other {num2} player entities go to the nearest command center's player; {text}");
		}
	}

	/// <summary>Per entity type for <see cref="Adopt"/>: bit 1 a game unit type (ZXEntity), bit 2 a command center.</summary>
	private static readonly Dictionary<Type, int> _kinds = new Dictionary<Type, int>();

	private static readonly List<DXEntity> _ccs = new List<DXEntity>();

	private static readonly List<DXEntity> _orphans = new List<DXEntity>();

	/// <summary>
	/// Player entities without an owner take the nearest owned command center's. Returns how many. 0.25.14: one walk over
	/// the entity list with the type tests cached per type (was a LINQ pass for the command centers, then a second walk
	/// testing each entity's type name and type), some 77,000 entities every 30 ticks. The same entities, the same order,
	/// the same owners.
	/// </summary>
	private static int Adopt(List<DXEntity> all)
	{
		lock (_kinds)
		{
			_ccs.Clear();
			_orphans.Clear();
			Type lastT = null;
			int kind = 0;
			for (int i = 0; i < all.Count; i++)
			{
				DXEntity e = all[i];
				if (e == null || e.Disposed)
				{
					continue;
				}
				Type t = e.GetType();
				if ((object)t != lastT)
				{
					if (!_kinds.TryGetValue(t, out kind))
					{
						kind = (Hud.ZXEntityType.IsAssignableFrom(t) ? 1 : 0) | ((t.Name == "CommandCenter") ? 2 : 0);
						_kinds[t] = kind;
					}
					lastT = t;
				}
				if (kind == 0)
				{
					continue;
				}
				bool owned = _owner.ContainsKey(e.ID);
				if ((kind & 2) != 0 && owned)
				{
					_ccs.Add(e);
				}
				// IsPlayers, its tests in the same order
				if ((kind & 1) != 0 && !owned && !SimContext.IsPrivate(e.ID) && Team(e) == 0)
				{
					_orphans.Add(e);
				}
			}
			if (_ccs.Count == 0)
			{
				return 0;
			}
			int num = 0;
			foreach (DXEntity item in _orphans)
			{
				// an entity listed twice: the first one set its id's owner
				if (_owner.ContainsKey(item.ID))
				{
					continue;
				}
				DXEntity dXEntity = null;
				double num2 = double.MaxValue;
				foreach (DXEntity item2 in _ccs)
				{
					double num3 = (double)(item2.CellX - item.CellX) * (double)(item2.CellX - item.CellX) + (double)(item2.CellY - item.CellY) * (double)(item2.CellY - item.CellY);
					if (num3 < num2)
					{
						num2 = num3;
						dXEntity = item2;
					}
				}
				Set(item.ID, Of(dXEntity));
				num++;
			}
			_ccs.Clear();
			_orphans.Clear();
			return num;
		}
	}

	/// <summary>After every tick (both PCs): every 30 ticks, owners for player entities without one; every 900, entries of
	/// entities that are gone are dropped.</summary>
	public static void AfterTick(long tick)
	{
		if (!On || tick % 30 != 0L)
		{
			return;
		}
		List<DXEntity> list = Engine.Entities(DXGame.Current);
		int num = Adopt(list);
		Adopted += num;
		if (tick % 900 == 0L)
		{
			HashSet<ulong> hashSet = new HashSet<ulong>();
			foreach (DXEntity item in list)
			{
				if (item != null && !item.Disposed)
				{
					hashSet.Add(item.ID);
				}
			}
			int num2 = 0;
			foreach (ulong item2 in _owner.Keys.ToList())
			{
				if (!hashSet.Contains(item2))
				{
					Remove(item2);
					num2++;
				}
			}
			Log.Info($"Ownership at tick {tick}: {_owner.Count} owners, {Inherited} inherited at birth, {Adopted} adopted (nearest command center), {num2} gone dropped; selections refused here {SelectRefused}, command selections trimmed {CommandTrimmed}");
		}
	}

	/// <summary>A command's selection, cut to the entities of the command's player's colony (on every PC, the same).</summary>
	public static List<DXEntity> OwnOnly(List<DXEntity> sel, int colony)
	{
		if (!On || sel.Count == 0)
		{
			return sel;
		}
		List<DXEntity> list = sel.Where((DXEntity e) => Of(e) == colony).ToList();
		if (list.Count != sel.Count)
		{
			CommandTrimmed++;
		}
		return list;
	}

	/// <summary>The session ends or a new game starts: off, and nothing carried.</summary>
	public static void Reset()
	{
		On = false;
		lock (_lock)
		{
			_owner.Clear();
			_hash = 0L;
		}
		_carry = new List<(string, int, int, byte)>();
	}

	private static bool _patched;

	private static void InstallPatches()
	{
		if (_patched)
		{
			return;
		}
		_patched = true;
		try
		{
			_selectedSetter = G.M("ZX.Components.CSelectable::set_Selected");
			new Harmony("tabmp.ownership").Patch(_selectedSetter, new HarmonyMethod(typeof(Ownership), "Selected_Prefix"));
			Log.Info("Ownership: selection filter installed");
		}
		catch (Exception e)
		{
			Log.Error("Ownership: installing the selection filter failed", e);
		}
		try
		{
			// the HUD's click (method_43) and double click (method_45) on the map
			Harmony h = new Harmony("tabmp.ownership");
			foreach (string click in new string[2] { "Class54::method_43", "Class54::method_45" })
			{
				h.Patch(G.M(click), new HarmonyMethod(typeof(Ownership), "Click_Prefix"), null, null, new HarmonyMethod(typeof(Ownership), "Click_Finalizer"));
			}
			Log.Info("Ownership: a click on another player's entity selects nothing (its double click no longer selects one's own of its type)");
		}
		catch (Exception e2)
		{
			Log.Error("Ownership: patching the HUD's clicks failed", e2);
		}
	}

	/// <summary>
	/// The HUD's click being handled is on another player's entity. A double click (and Ctrl+click) selects every
	/// entity of the clicked one's type: the other player's were refused, so this PC's player's own of that type were
	/// left selected - a double click on a friend's house and Delete destroyed all of one's own houses. While such a
	/// click is handled nothing is selected (the click only clears the selection).
	/// </summary>
	[ThreadStatic]
	private static bool _clickOnOther;

	private static void Click_Prefix(object __instance)
	{
		_clickOnOther = false;
		if (!On || Replay.Active)
		{
			return;
		}
		try
		{
			Session instance = Session.Instance;
			if (instance != null && Hud.F_MouseEntity.GetValue(__instance) is DXEntity e)
			{
				int owner = Of(e);
				_clickOnOther = owner >= 0 && owner != instance.MyColony;
			}
		}
		catch
		{
		}
	}

	private static Exception Click_Finalizer(Exception __exception)
	{
		_clickOnOther = false;
		return __exception;
	}

	/// <summary>This PC's player can't select another player's entities (the HUD's own selection; a replayed command
	/// builds its selection set directly and isn't affected), nor anything while a click on one is handled.</summary>
	private static void Selected_Prefix(object __instance, ref bool __0)
	{
		if (!__0 || !On || Replay.Active || SimContext.InSim)
		{
			return;
		}
		if (_clickOnOther)
		{
			__0 = false;
			SelectRefused++;
			return;
		}
		try
		{
			Session instance = Session.Instance;
			if (instance != null && __instance is DXComponent dXComponent)
			{
				int num = Of(dXComponent.Entity);
				if (num >= 0 && num != instance.MyColony)
				{
					__0 = false;
					SelectRefused++;
				}
			}
		}
		catch
		{
		}
	}
}
