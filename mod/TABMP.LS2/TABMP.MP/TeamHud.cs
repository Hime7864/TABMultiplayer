using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// Co-op team panel: one line per player (multi-colony) or one for the shared colony, with the civilian population
/// (the colony's colonists), the army (living soldiers, rangers, snipers... of that player), the zombies killed, the
/// losses and a score.
///
/// Score (the same on every PC: everything comes from the simulation, at the same ticks):
/// <code>
/// score = building points + colonists + army points + kills - infected building points - lost building points - lost army points - lost colonists
/// </code>
/// - a building's (or wall's, tower's) points are its resource cost (gold + wood + stone + iron + oil) / 10, at least 1;
///   only finished buildings count, an overrun (infected) building counts against its owner instead;
/// - an army unit's points are its cost / 10, at least 2; each colonist is 1; each zombie killed is 1;
/// - losses are counted as they happen (ZXLevelState.method_41, the game's own "an entity died" call, from CLife's
///   death step on every PC at the same tick): a destroyed finished building or a killed army unit costs its points
///   again (so losing something costs twice what it adds), a killed colonist 1. Demolishing your own building isn't a
///   loss (the game's Destroy command doesn't go through the death step);
/// - a zombie's kill goes to the colony that hit it last (ZXCommand.method_24, an attack's damage to one target: a
///   soldier's or tower's shot, its area damage); hits of several colonies in the same tick go to the lowest of them,
///   so it doesn't depend on the tile threads' order. A zombie that dies without a colony's hit (traps, fire,
///   explosions) counts for nobody. With the shared colony every zombie that dies is its kill.
/// The standing part is read every <see cref="Every"/> ticks after the tick (<see cref="AfterTick"/>); the loss
/// counters are carried over resyncs and game saves (start.bin, the save's .tabmp) like the owners. Neither is part of
/// the checksum, and nothing here writes game state. The table is the Team page of the co-op panel
/// (<see cref="CoopHud"/>), in the HUD's own number font and icons. The final scores are written to the log when the
/// session ends.
/// </summary>
public static class TeamHud
{
	private sealed class RefEq : IEqualityComparer<object>
	{
		public static readonly RefEq I = new RefEq();

		public new bool Equals(object a, object b)
		{
			return a == b;
		}

		public int GetHashCode(object o)
		{
			return RuntimeHelpers.GetHashCode(o);
		}
	}

	/// <summary>One colony's line (a team: its players' names), or the shared colony's, as of a tick.</summary>
	private sealed class Row
	{
		/// <summary>The colony.</summary>
		public int Player;

		public int Colonists;

		public int Army;

		public long ArmyPts;

		public int Buildings;

		public long BuildingPts;

		public long InfectedPts;

		public long LostBuildings;

		public long LostBuildingPts;

		public long LostUnits;

		public long LostUnitPts;

		public long LostColonists;

		public long Kills;

		public long Score => BuildingPts + Colonists + ArmyPts + Kills - InfectedPts - LostBuildingPts - LostUnitPts - LostColonists;
	}

	private sealed class Snapshot
	{
		public long Tick;

		/// <summary>One row per player (multi-colony); false: one row for the shared colony.</summary>
		public bool PerPlayer;

		public Row[] Rows;
	}

	private const int Max = 8;

	/// <summary>The standing part is read every this many ticks (twice a second).</summary>
	private const int Every = 15;

	private const int Magic = 0x31444854;

	/// <summary>Loss counters by player (the shared colony is 0), counted in the simulation (tile threads: Interlocked).</summary>
	private static readonly long[] _lostBuildings = new long[Max];

	private static readonly long[] _lostBuildingPts = new long[Max];

	private static readonly long[] _lostUnits = new long[Max];

	private static readonly long[] _lostUnitPts = new long[Max];

	private static readonly long[] _lostColonists = new long[Max];

	/// <summary>Zombies killed by player (the shared colony is 0).</summary>
	private static readonly long[] _kills = new long[Max];

	/// <summary>Per zombie hit by a colony: (tick &lt;&lt; 4) | the colony of its last hit; taken out at its death.</summary>
	private static readonly ConcurrentDictionary<ulong, long> _hitBy = new ConcurrentDictionary<ulong, long>();

	/// <summary>The counters per player in the carry: 5 losses, then the kills (older files: the 5 losses only).</summary>
	private const int CarryStride = 6;

	/// <summary>A lockstep session is running (losses are counted).</summary>
	private static volatile bool _live;

	/// <summary>The counters carried over the next start (<see cref="CarryStride"/> per player), or null: from zero.</summary>
	private static long[] _carry;

	private static volatile Snapshot _snap;

	private static Type _structure;

	private static Type _building;

	private static Type _army;

	private static Type _colonist;

	private static Type _zombie;

	private static Func<object, object> _params;

	private static Func<object, bool> _beingBuilt;

	private static Func<object, bool> _infected;

	private static Func<object, object> _life;

	private static Func<object, bool> _alive;

	private static MethodInfo _colonists;

	private static PropertyInfo[] _costs;

	private static readonly HashSet<string> _logged = new HashSet<string>();

	private static int _errors;

	// ---- the team page (main thread only) ----

	/// <summary>Game data ids (ZXGame.dxprj): images the HUD itself uses.</summary>
	private const ulong ImgColonist = 985513713645294486uL;

	private const ulong ImgMilitary = 5210535968325598442uL;

	private const ulong ImgVictory = 528829249000669640uL;

	/// <summary>Sizes in art pixels of the bottom bar (times the HUD's scale on screen).</summary>
	private const float RowH = 52f;

	private const float IconSize = 40f;

	private const float Gap = 22f;

	private static bool _artMade;

	private static DXObject _mine;

	private static DXImage _mineImg;

	private static DXObject _iconCiv;

	private static DXObject _iconArmy;

	private static DXObject _iconScore;

	private static HudKit.Cell _lostLabel;

	private static HudKit.Cell _killsLabel;

	private static HudKit.Cell _scoreLabel;

	/// <summary>Header words used only when the game's icon isn't found.</summary>
	private static HudKit.Cell _civLabel;

	private static HudKit.Cell _armyLabel;

	/// <summary>Per row: name, colonists, army, kills, losses, score.</summary>
	private static readonly HudKit.Cell[,] _cells = new HudKit.Cell[Max, Cols];

	private const int Cols = 6;

	/// <summary>Shared colony: the players' names on one line, with separators.</summary>
	private static readonly HudKit.Cell[] _names = new HudKit.Cell[Max];

	private static readonly HudKit.Cell[] _seps = new HudKit.Cell[Max];

	private static Snapshot _drawn;

	/// <summary>The HUD scale generation the texts were made for.</summary>
	private static int _composedGen = -1;

	private static int _rows;

	private static int _nameCount;

	private static int _myRow = -1;

	/// <summary>Column widths (screen pixels) from the last compose.</summary>
	private static float _wName;

	private static float _wCiv;

	private static float _wArmy;

	private static float _wKills;

	private static float _wLost;

	private static float _wScore;

	private static float _wNames;

	private static readonly Color MineColor = Color.FromArgb(255, 170, 220, 110);

	private static readonly Color SepColor = Color.FromArgb(150, 160, 140);

	private static readonly Color ColonyColor = Color.FromArgb(235, 232, 210);

	private static readonly Color LostColor = Color.FromArgb(225, 140, 100);

	public static void Patch(Harmony h)
	{
		_structure = G.T("ZX.Entities.Structure");
		_building = G.T("ZX.Entities.Building");
		_army = G.T("ZX.Entities.HumanArmyUnit");
		_colonist = G.T("ZX.Entities.Colonist");
		_zombie = G.T("ZX.Entities.Zombie");
		_params = Getter<object>(G.M("ZX.Entities.ZXEntity::method_22"));
		_beingBuilt = Getter<bool>(G.M("ZX.Entities.Structure::get_IsBeingBuilt"));
		_infected = Getter<bool>(G.M("ZX.Entities.Building::get_Infected"));
		_life = Getter<object>(G.M("ZX.Entities.ZXEntity::method_10"));
		_alive = Getter<bool>(G.M("ZX.Components.CLife::get_IsAlive"));
		_colonists = G.M("ZX.ZXLevelState::method_23");
		Type type = G.M("ZX.Entities.ZXEntity::method_22").ReturnType;
		_costs = new PropertyInfo[5];
		string[] array = new string[5] { "GoldCost", "WoodCost", "StoneCost", "IronCost", "OilCost" };
		for (int i = 0; i < array.Length; i++)
		{
			_costs[i] = type.GetProperty(array[i], BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) ?? throw new MissingMemberException(type.Name + "." + array[i] + " not found");
		}
		if (_colonists == null)
		{
			throw new MissingMemberException("ZXLevelState.method_23 not found");
		}
		h.Patch(G.M("ZX.ZXLevelState::method_41"), null, new HarmonyMethod(typeof(TeamHud), "Died_Postfix"));
		if (_zombie != null)
		{
			h.Patch(G.M("ZX.Commands.ZXCommand::method_24"), new HarmonyMethod(typeof(TeamHud), "Hit_Prefix"));
		}
		Log.Info("Team panel: losses counted from the game's entity deaths" + (_zombie != null ? ", kills from the attacks' hits" : " (no zombie type: no kills)"));
	}

	/// <summary>A compiled getter for an instance method or property getter without parameters.</summary>
	private static Func<object, T> Getter<T>(MethodInfo m)
	{
		if (m == null)
		{
			throw new MissingMethodException("TeamHud: a getter was not found");
		}
		ParameterExpression parameterExpression = Expression.Parameter(typeof(object), "o");
		return Expression.Lambda<Func<object, T>>(Expression.Convert(Expression.Call(Expression.Convert(parameterExpression, m.DeclaringType), m), typeof(T)), new ParameterExpression[1] { parameterExpression }).Compile();
	}

	/// <summary>An entity's resource cost / 10 (from its own parameter set: its owner's, the same on every PC).</summary>
	private static int Points(DXEntity e, Dictionary<object, int> cache)
	{
		object obj = _params(e);
		if (obj == null)
		{
			return 0;
		}
		if (cache != null && cache.TryGetValue(obj, out var value))
		{
			return value;
		}
		long num = 0L;
		PropertyInfo[] costs = _costs;
		foreach (PropertyInfo propertyInfo in costs)
		{
			num += Math.Max(0, (int)propertyInfo.GetValue(obj));
		}
		value = (int)Math.Min(int.MaxValue, num / 10);
		if (cache != null)
		{
			cache[obj] = value;
		}
		return value;
	}

	/// <summary>Whose an entity is: its owner (multi-colony), the shared colony (0) for a player entity, or -1.</summary>
	private static int OwnerOf(DXEntity e, bool perPlayer)
	{
		if (perPlayer)
		{
			return Ownership.Of(e);
		}
		if (!Ownership.IsPlayers(e))
		{
			return -1;
		}
		return 0;
	}

	private static bool PerPlayer => Ownership.On && Colonies.On;

	/// <summary>
	/// ZXCommand.method_24(attacker, target, damage): an attack's damage to one target (in the simulation). A zombie hit
	/// by a colony's unit or tower remembers that colony for its kill.
	/// </summary>
	private static void Hit_Prefix(object __0, object __1)
	{
		if (!_live || !PerPlayer || !(__0 is DXEntity sender) || !(__1 is DXEntity target) || !_zombie.IsInstanceOfType(target))
		{
			return;
		}
		int c = Ownership.Of(sender);
		if (c < 0 || c >= Max)
		{
			return;
		}
		long hit = (SimContext.Tick << 4) | (uint)c;
		ulong id = target.ID;
		while (true)
		{
			if (!_hitBy.TryGetValue(id, out long old))
			{
				if (_hitBy.TryAdd(id, hit))
				{
					return;
				}
				continue;
			}
			// the same tick: the lowest colony (whichever thread came first); a later tick: this hit
			long now = (old >> 4) == (hit >> 4) ? Math.Min(old, hit) : hit;
			if (now == old || _hitBy.TryUpdate(id, now, old))
			{
				return;
			}
		}
	}

	/// <summary>ZXLevelState.method_41(entity): an entity's death step ran (CLife, in the simulation, on every PC).</summary>
	private static void Died_Postfix(object __0)
	{
		if (!_live || !SimContext.Active || !(__0 is DXEntity dXEntity))
		{
			return;
		}
		try
		{
			if (_zombie != null && _zombie.IsInstanceOfType(dXEntity))
			{
				if (!PerPlayer)
				{
					Interlocked.Increment(ref _kills[0]);
				}
				else if (_hitBy.TryRemove(dXEntity.ID, out long hit))
				{
					Interlocked.Increment(ref _kills[(int)(hit & 15)]);
				}
				return;
			}
			bool flag = _structure.IsInstanceOfType(dXEntity);
			bool flag2 = !flag && _army.IsInstanceOfType(dXEntity);
			if (!flag && !flag2 && (_colonist == null || !_colonist.IsInstanceOfType(dXEntity)))
			{
				return;
			}
			int num = OwnerOf(dXEntity, PerPlayer);
			if (num < 0 || num >= Max)
			{
				return;
			}
			if (flag)
			{
				if (!_beingBuilt(dXEntity))
				{
					Interlocked.Increment(ref _lostBuildings[num]);
					Interlocked.Add(ref _lostBuildingPts[num], Math.Max(1, Points(dXEntity, null)));
				}
			}
			else if (flag2)
			{
				Interlocked.Increment(ref _lostUnits[num]);
				Interlocked.Add(ref _lostUnitPts[num], Math.Max(2, Points(dXEntity, null)));
			}
			else
			{
				Interlocked.Increment(ref _lostColonists[num]);
			}
		}
		catch (Exception e)
		{
			if (Interlocked.Increment(ref _errors) <= 3)
			{
				Log.Error("Team panel: counting a loss failed", e);
			}
		}
	}

	/// <summary>After every tick (every PC, the same state): every <see cref="Every"/> ticks, the standing part is read.</summary>
	public static void AfterTick(long tick)
	{
		if (!_live || tick % Every != 0L || _structure == null)
		{
			return;
		}
		try
		{
			_snap = Take(tick);
		}
		catch (Exception e)
		{
			LogOnce("reading the colonies", e);
		}
	}

	private static Snapshot Take(long tick)
	{
		DXGame current = DXGame.Current;
		if (current == null)
		{
			return null;
		}
		bool perPlayer = PerPlayer;
		int num = (perPlayer ? Math.Min(Max, Colonies.Players) : 1);
		Row[] array = new Row[num];
		for (int i = 0; i < num; i++)
		{
			array[i] = new Row
			{
				Player = i,
				LostBuildings = Interlocked.Read(ref _lostBuildings[i]),
				LostBuildingPts = Interlocked.Read(ref _lostBuildingPts[i]),
				LostUnits = Interlocked.Read(ref _lostUnits[i]),
				LostUnitPts = Interlocked.Read(ref _lostUnitPts[i]),
				LostColonists = Interlocked.Read(ref _lostColonists[i]),
				Kills = Interlocked.Read(ref _kills[i])
			};
		}
		Dictionary<object, int> cache = new Dictionary<object, int>(RefEq.I);
		foreach (DXEntity item in current.EntitiesOfType(_structure))
		{
			if (item == null || item.Disposed)
			{
				continue;
			}
			int num2 = OwnerOf(item, perPlayer);
			if (num2 < 0 || num2 >= num || _beingBuilt(item))
			{
				continue;
			}
			int num3 = Math.Max(1, Points(item, cache));
			if (_building.IsInstanceOfType(item) && _infected(item))
			{
				array[num2].InfectedPts += num3;
				continue;
			}
			array[num2].Buildings++;
			array[num2].BuildingPts += num3;
		}
		foreach (DXEntity item2 in current.EntitiesOfType(_army))
		{
			if (item2 == null || item2.Disposed)
			{
				continue;
			}
			int num4 = OwnerOf(item2, perPlayer);
			if (num4 < 0 || num4 >= num)
			{
				continue;
			}
			object obj = _life(item2);
			if (obj != null && !_alive(obj))
			{
				continue;
			}
			array[num4].Army++;
			array[num4].ArmyPts += Math.Max(2, Points(item2, cache));
		}
		for (int j = 0; j < num; j++)
		{
			object obj2 = (perPlayer ? Colonies.StateOf(j) : Hud.LevelState());
			if (obj2 != null)
			{
				array[j].Colonists = (int)_colonists.Invoke(obj2, null);
			}
		}
		return new Snapshot
		{
			Tick = tick,
			PerPlayer = perPlayer,
			Rows = array
		};
	}

	/// <summary>The lockstep starts (after Colonies.Begin, every PC, the same loaded state): the counters from the carry.</summary>
	public static void Begin()
	{
		long[] carry = _carry;
		_carry = null;
		// older files carry the 5 losses per player only
		int stride = (carry != null && carry.Length < Max * CarryStride) ? 5 : CarryStride;
		for (int i = 0; i < Max; i++)
		{
			int num = i * stride;
			bool flag = carry != null && carry.Length >= num + stride;
			Interlocked.Exchange(ref _lostBuildings[i], flag ? carry[num] : 0);
			Interlocked.Exchange(ref _lostBuildingPts[i], flag ? carry[num + 1] : 0);
			Interlocked.Exchange(ref _lostUnits[i], flag ? carry[num + 2] : 0);
			Interlocked.Exchange(ref _lostUnitPts[i], flag ? carry[num + 3] : 0);
			Interlocked.Exchange(ref _lostColonists[i], flag ? carry[num + 4] : 0);
			Interlocked.Exchange(ref _kills[i], (flag && stride > 5) ? carry[num + 5] : 0);
		}
		_hitBy.Clear();
		_drawn = null;
		_live = true;
		// the panel shows the colonies at once, not only after the first ticks have run (a game starts paused)
		_snap = null;
		if (_structure != null)
		{
			try
			{
				_snap = Take(SimContext.Tick);
			}
			catch (Exception e)
			{
				LogOnce("reading the colonies", e);
			}
		}
		if (carry != null)
		{
			Log.Info("Team panel: losses carried over (" + LossText() + ")");
		}
	}

	private static string LossText()
	{
		StringBuilder stringBuilder = new StringBuilder();
		for (int i = 0; i < Max; i++)
		{
			long num = Interlocked.Read(ref _lostBuildings[i]);
			long num2 = Interlocked.Read(ref _lostUnits[i]);
			long num3 = Interlocked.Read(ref _lostColonists[i]);
			long num4 = Interlocked.Read(ref _kills[i]);
			if (num != 0L || num2 != 0L || num3 != 0L || num4 != 0L)
			{
				if (stringBuilder.Length > 0)
				{
					stringBuilder.Append("; ");
				}
				stringBuilder.Append($"player {i}: {num} buildings, {num2} army units, {num3} colonists lost, {num4} kills");
			}
		}
		if (stringBuilder.Length <= 0)
		{
			return "none";
		}
		return stringBuilder.ToString();
	}

	/// <summary>
	/// Before a save: the loss counters to carry over (a resync's start state, a game save's .tabmp). A session's first
	/// start (<paramref name="resync"/> false) starts from zero, or from a loaded save's .tabmp (ColonySaves.TakePending).
	/// </summary>
	public static void SnapshotForSave(bool resync)
	{
		_carry = null;
		if (!resync)
		{
			return;
		}
		long[] array = new long[Max * CarryStride];
		for (int i = 0; i < Max; i++)
		{
			int num = i * CarryStride;
			array[num] = Interlocked.Read(ref _lostBuildings[i]);
			array[num + 1] = Interlocked.Read(ref _lostBuildingPts[i]);
			array[num + 2] = Interlocked.Read(ref _lostUnits[i]);
			array[num + 3] = Interlocked.Read(ref _lostUnitPts[i]);
			array[num + 4] = Interlocked.Read(ref _lostColonists[i]);
			array[num + 5] = Interlocked.Read(ref _kills[i]);
		}
		_carry = array;
	}

	/// <summary>After the wave split (start.bin, .tabmp).</summary>
	public static void Write(BinaryWriter w)
	{
		w.Write(Magic);
		long[] carry = _carry;
		w.Write((carry != null) ? carry.Length : 0);
		if (carry != null)
		{
			foreach (long value in carry)
			{
				w.Write(value);
			}
		}
	}

	/// <summary>From after the wave split (start.bin, .tabmp), if there is anything there (older files have nothing).</summary>
	public static void Read(BinaryReader r)
	{
		_carry = null;
		Stream baseStream = r.BaseStream;
		if (baseStream.Length - baseStream.Position < 8 || r.ReadInt32() != Magic)
		{
			return;
		}
		int num = r.ReadInt32();
		if (num <= 0 || num > 1024)
		{
			return;
		}
		long[] array = new long[num];
		for (int i = 0; i < num; i++)
		{
			array[i] = r.ReadInt64();
		}
		_carry = array;
	}

	/// <summary>The session ends (or stops for a resync): no more counting; the final scores to the log (not for a resync).</summary>
	public static void End(string why)
	{
		bool live = _live;
		_live = false;
		Snapshot snap = _snap;
		if (live && snap != null && (why == null || !why.StartsWith("resync", StringComparison.Ordinal)))
		{
			StringBuilder stringBuilder = new StringBuilder();
			stringBuilder.Append($"Team panel: final scores at tick {snap.Tick} ({why}):");
			foreach (Row item in Ranked(snap))
			{
				stringBuilder.Append("\r\n  ").Append(snap.PerPlayer ? ColonyMap.Label(item.Player) : "Colony").Append($": score {item.Score} - {item.Buildings} buildings ({item.BuildingPts} pts), {item.Colonists} colonists, {item.Army} army ({item.ArmyPts} pts), {item.Kills} kills; lost {item.LostBuildings} buildings (-{item.LostBuildingPts}), {item.LostUnits} army units (-{item.LostUnitPts}), {item.LostColonists} colonists (-{item.LostColonists})");
				if (item.InfectedPts > 0)
				{
					stringBuilder.Append($", infected buildings -{item.InfectedPts}");
				}
			}
			Log.Info(stringBuilder.ToString());
		}
		Reset();
	}

	private static List<Row> Ranked(Snapshot snap)
	{
		List<Row> list = new List<Row>(snap.Rows);
		list.Sort((Row a, Row b) => (a.Score != b.Score) ? b.Score.CompareTo(a.Score) : a.Player.CompareTo(b.Player));
		return list;
	}

	// ---- the team page of the co-op panel (CoopHud places it; main thread only) ----

	/// <summary>There is something to show (the first reading after the start is in).</summary>
	internal static bool HasData => _snap != null;

	/// <summary>
	/// The page's size in pixels at the HUD's current scale: the texts are made again when a new reading is in (twice a
	/// second at most) or the scale changed. Empty before the first reading.
	/// </summary>
	internal static SizeF Measure(Session s)
	{
		Snapshot snap = _snap;
		if (snap == null)
		{
			return SizeF.Empty;
		}
		MakeArt();
		if (snap != _drawn || _composedGen != HudKit.Gen)
		{
			Compose(s, snap);
		}
		float k = HudKit.K;
		float rowH = RowH * k;
		int rows = 1 + _rows + ((_nameCount > 0) ? 1 : 0);
		float w = Math.Max(_wName + _wCiv + _wArmy + _wKills + _wLost + _wScore + 5f * Gap * k, _wNames);
		return new SizeF(w, rows * rowH);
	}

	/// <summary>The page's images: the HUD's colonist, soldier and trophy icons; the light behind this PC's row.</summary>
	private static void MakeArt()
	{
		if (!_artMade)
		{
			_artMade = true;
			_iconCiv = HudKit.NewImage("_TABMPTeamCiv", HudKit.GameImage(ImgColonist, "IconFColonist", "@ColonistsLabel"), additive: true);
			_iconArmy = HudKit.NewImage("_TABMPTeamArmy", HudKit.GameImage(ImgMilitary, "IconMilitary", null), additive: true);
			_iconScore = HudKit.NewImage("_TABMPTeamScore", HudKit.GameImage(ImgVictory, "IconFVictoryPoints", null), additive: true);
		}
		if (_mine == null)
		{
			_mineImg = DXImage.FromColor(MineColor);
			_mine = HudKit.NewImage("_TABMPTeamMine", _mineImg, additive: false);
			_mine.Opacity = 0.13f;
		}
	}

	/// <summary>A player's name for the panel (at most 14 characters).</summary>
	private static string PlayerName(int p)
	{
		string text = Session.Instance?.PlayerNameOf(p);
		if (string.IsNullOrEmpty(text))
		{
			text = "Player " + (p + 1);
		}
		text = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
		if (text.Length <= 14)
		{
			return text;
		}
		return text.Substring(0, 13) + "..";
	}

	/// <summary>A colony's row name: its team's names (at most 24 characters), or "Colony n" when nobody plays it.</summary>
	private static string TeamName(int colony)
	{
		List<int> players = ColonyMap.PlayersOf(colony).ToList();
		if (players.Count == 1)
		{
			return PlayerName(players[0]);
		}
		string text = ColonyMap.NamesOf(colony) ?? ("Colony " + (colony + 1));
		text = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
		if (text.Length <= 24)
		{
			return text;
		}
		return text.Substring(0, 23) + "..";
	}

	/// <summary>The cells' texts and the columns' widths.</summary>
	private static void Compose(Session s, Snapshot snap)
	{
		_drawn = snap;
		_composedGen = HudKit.Gen;
		AllCellsOff();
		float k = HudKit.K;
		float icon = IconSize * k;
		HudKit.Put(ref _lostLabel, HudKit.KLabel, "Lost", Color.Empty);
		HudKit.Put(ref _killsLabel, HudKit.KLabel, "Kills", Color.Empty);
		HudKit.Put(ref _scoreLabel, HudKit.KLabel, "Score", Color.Empty);
		float wCiv = icon;
		float wArmy = icon;
		if (_iconCiv == null)
		{
			wCiv = HudKit.Put(ref _civLabel, HudKit.KLabel, "Civil", Color.Empty).W;
		}
		if (_iconArmy == null)
		{
			wArmy = HudKit.Put(ref _armyLabel, HudKit.KLabel, "Army", Color.Empty).W;
		}
		float wName = 0f;
		float wLost = _lostLabel.W;
		float wKills = _killsLabel.W;
		float wScore = ((_iconScore != null) ? (icon + 4f * k) : 0f) + _scoreLabel.W;
		_rows = Math.Min(snap.Rows.Length, Max);
		_myRow = -1;
		for (int i = 0; i < _rows; i++)
		{
			Row row = snap.Rows[i];
			bool perPlayer = snap.PerPlayer;
			wName = Math.Max(wName, HudKit.Put(ref _cells[i, 0], HudKit.KName, perPlayer ? TeamName(row.Player) : "Colony", perPlayer ? Pings.Colors[ColonyMap.ColonyColor(row.Player)] : ColonyColor).W);
			wCiv = Math.Max(wCiv, HudKit.Put(ref _cells[i, 1], HudKit.KNum, row.Colonists.ToString(), Color.Empty).W);
			wArmy = Math.Max(wArmy, HudKit.Put(ref _cells[i, 2], HudKit.KNum, row.Army.ToString(), Color.Empty).W);
			wKills = Math.Max(wKills, HudKit.Put(ref _cells[i, 5], HudKit.KNum, row.Kills.ToString(), Color.Empty).W);
			HudKit.Cell lost = HudKit.Put(ref _cells[i, 3], HudKit.KNote, row.LostBuildings + "/" + row.LostUnits, LostColor);
			wLost = Math.Max(wLost, lost.W);
			wScore = Math.Max(wScore, HudKit.Put(ref _cells[i, 4], HudKit.KNum, row.Score.ToString(), Color.Empty).W);
			if (perPlayer && row.Player == s.MyColony)
			{
				_myRow = i;
			}
		}
		// the shared colony: who plays it, each name in their colour, on one line
		_nameCount = 0;
		_wNames = 0f;
		if (!snap.PerPlayer)
		{
			int[] players = (s.Lock as LockstepHub)?.Players;
			int n = Math.Min(Max, (players != null) ? players.Length : s.PlayerCount);
			for (int j = 0; j < n; j++)
			{
				int p = (players != null) ? players[j] : j;
				if (j > 0)
				{
					_wNames += HudKit.Put(ref _seps[j], HudKit.KNote, "·", SepColor).W + 8f * k;
				}
				_wNames += HudKit.Put(ref _names[j], HudKit.KName, PlayerName(p), Pings.ColorOf(p)).W;
			}
			_nameCount = n;
		}
		_wName = wName;
		_wCiv = wCiv;
		_wArmy = wArmy;
		_wLost = wLost;
		_wScore = wScore;
	}

	private static void AllCellsOff()
	{
		HudKit.Off(_lostLabel);
		HudKit.Off(_killsLabel);
		HudKit.Off(_scoreLabel);
		HudKit.Off(_civLabel);
		HudKit.Off(_armyLabel);
		for (int i = 0; i < Max; i++)
		{
			for (int j = 0; j < Cols; j++)
			{
				HudKit.Off(_cells[i, j]);
			}
			HudKit.Off(_names[i]);
			HudKit.Off(_seps[i]);
		}
	}

	/// <summary>Places the page with its top left at (x, y) (after <see cref="Measure"/>): a header of icons, a row per player.</summary>
	internal static void Place(DXScene scene, float x, float y, int z)
	{
		float k = HudKit.K;
		float rowH = RowH * k;
		float gap = Gap * k;
		float xCiv = x + _wName + gap;
		float xArmy = xCiv + _wCiv + gap;
		float xKills = xArmy + _wArmy + gap;
		float xLost = xKills + _wKills + gap;
		float xScore = xLost + _wLost + gap;
		int zText = z + 2;
		// the header: the HUD's colonist icon, the soldier icon, "Kills", "Lost", the trophy and "Score"
		float icon = IconSize * k;
		PlaceIcon(scene, _iconCiv, xCiv + (_wCiv - icon) / 2f, y + (rowH - icon) / 2f, icon, zText);
		PlaceIcon(scene, _iconArmy, xArmy + (_wArmy - icon) / 2f, y + (rowH - icon) / 2f, icon, zText);
		HudKit.PlaceText(scene, _civLabel, xCiv + (_wCiv - HudKit.W(_civLabel)) / 2f, y, rowH, zText);
		HudKit.PlaceText(scene, _armyLabel, xArmy + (_wArmy - HudKit.W(_armyLabel)) / 2f, y, rowH, zText);
		HudKit.PlaceText(scene, _killsLabel, xKills + (_wKills - HudKit.W(_killsLabel)) / 2f, y, rowH, zText);
		HudKit.PlaceText(scene, _lostLabel, xLost + (_wLost - HudKit.W(_lostLabel)) / 2f, y, rowH, zText);
		float xScoreLabel = xScore + _wScore - HudKit.W(_scoreLabel);
		HudKit.PlaceText(scene, _scoreLabel, xScoreLabel, y, rowH, zText);
		PlaceIcon(scene, _iconScore, xScoreLabel - 4f * k - icon, y + (rowH - icon) / 2f, icon, zText);
		for (int i = 0; i < _rows; i++)
		{
			float top = y + (i + 1) * rowH;
			HudKit.PlaceText(scene, _cells[i, 0], x, top, rowH, zText);
			HudKit.PlaceText(scene, _cells[i, 1], xCiv + (_wCiv - HudKit.W(_cells[i, 1])) / 2f, top, rowH, zText);
			HudKit.PlaceText(scene, _cells[i, 2], xArmy + (_wArmy - HudKit.W(_cells[i, 2])) / 2f, top, rowH, zText);
			HudKit.PlaceText(scene, _cells[i, 5], xKills + (_wKills - HudKit.W(_cells[i, 5])) / 2f, top, rowH, zText);
			HudKit.PlaceText(scene, _cells[i, 3], xLost + (_wLost - HudKit.W(_cells[i, 3])) / 2f, top, rowH, zText);
			HudKit.PlaceText(scene, _cells[i, 4], xScore + _wScore - HudKit.W(_cells[i, 4]), top, rowH, zText);
		}
		// this PC's own row: a faint light behind it
		if (_myRow >= 0)
		{
			float w = _wName + _wCiv + _wArmy + _wKills + _wLost + _wScore + 5f * gap;
			HudKit.Place(scene, _mine, x - 10f * k, y + (_myRow + 1) * rowH, w + 20f * k, rowH, z + 1);
		}
		else
		{
			HudKit.Hide(_mine);
		}
		if (_nameCount > 0)
		{
			float top2 = y + (1 + _rows) * rowH;
			float nx = x;
			for (int j = 0; j < _nameCount; j++)
			{
				if (j > 0)
				{
					nx += 4f * k;
					HudKit.PlaceText(scene, _seps[j], nx, top2, rowH, zText);
					nx += HudKit.W(_seps[j]) + 4f * k;
				}
				HudKit.PlaceText(scene, _names[j], nx, top2, rowH, zText);
				nx += HudKit.W(_names[j]);
			}
		}
		HudKit.HideOff(_lostLabel);
		HudKit.HideOff(_scoreLabel);
		HudKit.HideOff(_civLabel);
		HudKit.HideOff(_armyLabel);
		HudKit.HideOff(_killsLabel);
		for (int i = 0; i < Max; i++)
		{
			for (int j = 0; j < Cols; j++)
			{
				HudKit.HideOff(_cells[i, j]);
			}
			HudKit.HideOff(_names[i]);
			HudKit.HideOff(_seps[i]);
		}
	}

	private static void PlaceIcon(DXScene scene, DXObject o, float x, float y, float size, int z)
	{
		HudKit.Place(scene, o, x, y, size, size, z);
	}

	/// <summary>Hides the page (another page is shown, the panel is folded, or the HUD is hidden).</summary>
	internal static void Hide()
	{
		HudKit.Hide(_mine);
		HudKit.Hide(_iconCiv);
		HudKit.Hide(_iconArmy);
		HudKit.Hide(_iconScore);
		HudKit.Hide(_lostLabel);
		HudKit.Hide(_killsLabel);
		HudKit.Hide(_scoreLabel);
		HudKit.Hide(_civLabel);
		HudKit.Hide(_armyLabel);
		for (int i = 0; i < Max; i++)
		{
			for (int j = 0; j < Cols; j++)
			{
				HudKit.Hide(_cells[i, j]);
			}
			HudKit.Hide(_names[i]);
			HudKit.Hide(_seps[i]);
		}
	}

	/// <summary>Removes the page's screen objects (session end or resync); the counters stay for the carry.</summary>
	private static void Reset()
	{
		HudKit.Remove(_mine);
		HudKit.Remove(_iconCiv);
		HudKit.Remove(_iconArmy);
		HudKit.Remove(_iconScore);
		_mine = null;
		_mineImg = null;
		_iconCiv = null;
		_iconArmy = null;
		_iconScore = null;
		_artMade = false;
		HudKit.Remove(ref _lostLabel);
		HudKit.Remove(ref _killsLabel);
		HudKit.Remove(ref _scoreLabel);
		HudKit.Remove(ref _civLabel);
		HudKit.Remove(ref _armyLabel);
		for (int i = 0; i < Max; i++)
		{
			for (int j = 0; j < Cols; j++)
			{
				HudKit.Remove(ref _cells[i, j]);
			}
			HudKit.Remove(ref _names[i]);
			HudKit.Remove(ref _seps[i]);
		}
		_drawn = null;
		_composedGen = -1;
		_rows = 0;
		_nameCount = 0;
		_myRow = -1;
	}

	private static void LogOnce(string what, Exception e)
	{
		lock (_logged)
		{
			if (!_logged.Add(what))
			{
				return;
			}
		}
		Log.Warn("Team panel (" + what + "): " + (e.InnerException ?? e).Message);
	}
}
