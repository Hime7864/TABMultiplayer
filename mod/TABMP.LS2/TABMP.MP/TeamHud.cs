using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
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
/// (the colony's colonists), the army (living soldiers, rangers, snipers... of that player), the losses and a score.
///
/// Score (the same on every PC: everything comes from the simulation, at the same ticks):
/// <code>
/// score = building points + colonists + army points - infected building points - lost building points - lost army points - lost colonists
/// </code>
/// - a building's (or wall's, tower's) points are its resource cost (gold + wood + stone + iron + oil) / 10, at least 1;
///   only finished buildings count, an overrun (infected) building counts against its owner instead;
/// - an army unit's points are its cost / 10, at least 2; each colonist is 1;
/// - losses are counted as they happen (ZXLevelState.method_41, the game's own "an entity died" call, from CLife's
///   death step on every PC at the same tick): a destroyed finished building or a killed army unit costs its points
///   again (so losing something costs twice what it adds), a killed colonist 1. Demolishing your own building isn't a
///   loss (the game's Destroy command doesn't go through the death step).
/// The standing part is read every <see cref="Every"/> ticks after the tick (<see cref="AfterTick"/>); the loss
/// counters are carried over resyncs and game saves (start.bin, the save's .tabmp) like the owners. Neither is part of
/// the checksum, and nothing here writes game state. The panel looks like the game's own resource panel (its frame cut
/// from the bottom bar's art, the HUD's colonist icon and number font) and sits above the bottom bar's right end, left
/// of the idle army buttons; it hides with the HUD and never takes the mouse (option ShowTeamHud; Ctrl+Shift+S shows
/// or hides it during the game). The final scores are written to the log when the session ends.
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

	/// <summary>One player's (or the shared colony's) line, as of a tick.</summary>
	private sealed class Row
	{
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

		public long Score => BuildingPts + Colonists + ArmyPts - InfectedPts - LostBuildingPts - LostUnitPts - LostColonists;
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

	/// <summary>A lockstep session is running (losses are counted).</summary>
	private static volatile bool _live;

	/// <summary>The counters carried over the next start (5 per player), or null: from zero.</summary>
	private static long[] _carry;

	private static volatile Snapshot _snap;

	private static Type _structure;

	private static Type _building;

	private static Type _army;

	private static Type _colonist;

	private static Func<object, object> _params;

	private static Func<object, bool> _beingBuilt;

	private static Func<object, bool> _infected;

	private static Func<object, object> _life;

	private static Func<object, bool> _alive;

	private static MethodInfo _colonists;

	private static PropertyInfo[] _costs;

	private static readonly HashSet<string> _logged = new HashSet<string>();

	private static int _errors;

	// ---- presentation (main thread only) ----

	/// <summary>A text cell: re-rendered only when its text, colour or the panel's scale changed.</summary>
	private sealed class Cell
	{
		public DXTextObject T;

		public string Text;

		public Color Color;

		public int Kind = -1;

		public int Gen = -1;

		public bool On;

		public float W;

		public float H;
	}

	/// <summary>Cell kinds: the HUD's resource numbers, a player name, the HUD's small labels, a coloured note.</summary>
	private const int KNum = 0;

	private const int KName = 1;

	private const int KLabel = 2;

	private const int KNote = 3;

	/// <summary>Game data ids (ZXGame.dxprj): images and text templates the HUD itself uses.</summary>
	private const ulong ImgColonist = 985513713645294486uL;

	private const ulong ImgMilitary = 5210535968325598442uL;

	private const ulong ImgVictory = 528829249000669640uL;

	private const ulong ImgHudBar = 8460684020460675772uL;

	/// <summary>"FixedBig": the resource panel's numbers (yellow-green, bold).</summary>
	private const ulong TplNumbers = 117301871088107162uL;

	/// <summary>"Button": the HUD's Day / Hour labels.</summary>
	private const ulong TplLabels = 15835174368056943375uL;

	/// <summary>The bottom bar art (GUIBackgroundControls, 3840 x 593): the resource panel's frame is cut from it.</summary>
	private const float ArtW = 3840f;

	private const float ArtH = 593f;

	/// <summary>The resource panel's frame in the art: left, inner left, inner right, right; the bottom band (the top is
	/// the same band flipped) and a middle band of plain frame and screen lines, stretched to the panel's height.</summary>
	private static readonly float[] SliceX = new float[4] { 3179f, 3239f, 3780f, 3840f };

	private const float BandTop = 548f;

	private const float BandBottom = 593f;

	private const float MidTop = 320f;

	private const float MidBottom = 470f;

	/// <summary>Sizes in art pixels (times the HUD's scale on screen).</summary>
	private const float RowH = 52f;

	private const float IconSize = 40f;

	private const float NumPx = 30f;

	private const float NamePx = 28f;

	private const float LabelPx = 22f;

	private const float PadL = 46f;

	private const float PadR = 42f;

	private const float PadT = 36f;

	private const float PadB = 34f;

	private const float Gap = 22f;

	private const float CornerW = 60f;

	private const float BandH = 45f;

	private static bool? _shown;

	private static bool _key;

	private static FieldInfo _fRoot;

	/// <summary>The HUD (Class54.dxobject_ProjectClip_0: the MapGUI clip) and the parts of it the panel docks to.</summary>
	private static DXObject_ProjectClip _root;

	private static DXObject _hudBar;

	private static DXObject _armyArea;

	/// <summary>The HUD's scale (screen pixels per art pixel) the cells were made for, and that generation.</summary>
	private static float _k;

	private static int _gen;

	private static readonly DXTextRenderer[] _renderers = new DXTextRenderer[4];

	private static readonly DXObject[] _frame = new DXObject[9];

	private static DXObject _mine;

	private static DXImage _mineImg;

	private static DXObject _iconCiv;

	private static DXObject _iconArmy;

	private static DXObject _iconScore;

	private static Cell _lostLabel;

	private static Cell _scoreLabel;

	/// <summary>Header words used only when the game's icon isn't found.</summary>
	private static Cell _civLabel;

	private static Cell _armyLabel;

	/// <summary>Per row: name, colonists, army, losses, score.</summary>
	private static readonly Cell[,] _cells = new Cell[Max, 5];

	/// <summary>Shared colony: the players' names on one line, with separators.</summary>
	private static readonly Cell[] _names = new Cell[Max];

	private static readonly Cell[] _seps = new Cell[Max];

	private static Snapshot _drawn;

	private static int _rows;

	private static int _nameCount;

	private static int _myRow = -1;

	/// <summary>Column widths (screen pixels) from the last compose.</summary>
	private static float _wName;

	private static float _wCiv;

	private static float _wArmy;

	private static float _wLost;

	private static float _wScore;

	private static float _wNames;

	private static readonly Color MineColor = Color.FromArgb(255, 170, 220, 110);

	private static readonly Color SepColor = Color.FromArgb(150, 160, 140);

	private static readonly Color ColonyColor = Color.FromArgb(235, 232, 210);

	private static readonly Color LostColor = Color.FromArgb(225, 140, 100);

	private static readonly Color FallenColor = Color.FromArgb(220, 70, 50);

	private static bool Shown => _shown ?? Session.Instance?.Cfg?.ShowTeamHud ?? true;

	public static void Patch(Harmony h)
	{
		_structure = G.T("ZX.Entities.Structure");
		_building = G.T("ZX.Entities.Building");
		_army = G.T("ZX.Entities.HumanArmyUnit");
		_colonist = G.T("ZX.Entities.Colonist");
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
		Log.Info("Team panel: losses counted from the game's entity deaths");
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

	/// <summary>ZXLevelState.method_41(entity): an entity's death step ran (CLife, in the simulation, on every PC).</summary>
	private static void Died_Postfix(object __0)
	{
		if (!_live || !SimContext.Active || !(__0 is DXEntity dXEntity))
		{
			return;
		}
		try
		{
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
				LostColonists = Interlocked.Read(ref _lostColonists[i])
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
		for (int i = 0; i < Max; i++)
		{
			int num = i * 5;
			bool flag = carry != null && carry.Length >= num + 5;
			Interlocked.Exchange(ref _lostBuildings[i], flag ? carry[num] : 0);
			Interlocked.Exchange(ref _lostBuildingPts[i], flag ? carry[num + 1] : 0);
			Interlocked.Exchange(ref _lostUnits[i], flag ? carry[num + 2] : 0);
			Interlocked.Exchange(ref _lostUnitPts[i], flag ? carry[num + 3] : 0);
			Interlocked.Exchange(ref _lostColonists[i], flag ? carry[num + 4] : 0);
		}
		_snap = null;
		_drawn = null;
		_live = true;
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
			if (num != 0L || num2 != 0L || num3 != 0L)
			{
				if (stringBuilder.Length > 0)
				{
					stringBuilder.Append("; ");
				}
				stringBuilder.Append($"player {i}: {num} buildings, {num2} army units, {num3} colonists");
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
		long[] array = new long[Max * 5];
		for (int i = 0; i < Max; i++)
		{
			array[i * 5] = Interlocked.Read(ref _lostBuildings[i]);
			array[i * 5 + 1] = Interlocked.Read(ref _lostBuildingPts[i]);
			array[i * 5 + 2] = Interlocked.Read(ref _lostUnits[i]);
			array[i * 5 + 3] = Interlocked.Read(ref _lostUnitPts[i]);
			array[i * 5 + 4] = Interlocked.Read(ref _lostColonists[i]);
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
				stringBuilder.Append("\r\n  ").Append(snap.PerPlayer ? Pings.NameOf(item.Player) : "Colony").Append($": score {item.Score} - {item.Buildings} buildings ({item.BuildingPts} pts), {item.Colonists} colonists, {item.Army} army ({item.ArmyPts} pts); lost {item.LostBuildings} buildings (-{item.LostBuildingPts}), {item.LostUnits} army units (-{item.LostUnitPts}), {item.LostColonists} colonists (-{item.LostColonists})");
				if (item.InfectedPts > 0)
				{
					stringBuilder.Append($", infected buildings -{item.InfectedPts}");
				}
				if (snap.PerPlayer && Colonies.IsOut(item.Player))
				{
					stringBuilder.Append(" - colony fallen");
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

	/// <summary>Every frame of a running co-op game (not in replays): the toggle key and the panel.</summary>
	public static void Frame(Session s)
	{
		KeyFrame(s);
		Snapshot snap = _snap;
		DXScene dXScene = DXGame.Current?.Scene;
		if (dXScene == null || snap == null || !Shown || !FindHud(dXScene))
		{
			Hide();
			return;
		}
		try
		{
			Draw(s, dXScene, snap);
		}
		catch (Exception e)
		{
			LogOnce("drawing", e);
			Hide();
		}
	}

	/// <summary>Ctrl+Shift+S: shows or hides the panel on this PC (the real keyboard: local, never part of the game).</summary>
	private static void KeyFrame(Session s)
	{
		bool flag = false;
		try
		{
			flag = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.S);
		}
		catch
		{
		}
		if (flag && !_key)
		{
			_shown = !Shown;
			Log.Info("Team panel " + ((_shown == true) ? "shown" : "hidden") + " (Ctrl+Shift+S)");
			s.ShowNotice("Team panel " + ((_shown == true) ? "shown" : "hidden") + " (Ctrl+Shift+S)", 2500);
		}
		_key = flag;
	}

	/// <summary>
	/// The HUD's clip (Class54.dxobject_ProjectClip_0) in this scene and shown; false without a HUD or while the game
	/// hides it (its own hide key, the screens that take the whole window), so the panel goes with it.
	/// </summary>
	private static bool FindHud(DXScene scene)
	{
		object obj = Hud.Current();
		if (obj == null)
		{
			return false;
		}
		_fRoot = _fRoot ?? G.F("Class54::dxobject_ProjectClip_0");
		DXObject_ProjectClip dXObject_ProjectClip = _fRoot?.GetValue(obj) as DXObject_ProjectClip;
		if (dXObject_ProjectClip == null || dXObject_ProjectClip.Scene != scene || !dXObject_ProjectClip.Visible)
		{
			return false;
		}
		if (dXObject_ProjectClip != _root)
		{
			_root = dXObject_ProjectClip;
			_hudBar = dXObject_ProjectClip.GetObjectFromID("@GUIBackgroundControls", throwException: false);
			_armyArea = dXObject_ProjectClip.GetObjectFromID("@AreaArmy", throwException: false);
		}
		return true;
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

	/// <summary>A HUD text template's renderer (by its id in the game's project; else the HUD object's), or null.</summary>
	private static DXTextRenderer Template(ulong id, string hudObject)
	{
		try
		{
			SortedList<ulong, DXProjectTextTemplate> sortedList = DXProject.Current?.TextTemplates;
			if (sortedList != null && sortedList.TryGetValue(id, out var value) && value?.TextRenderer?.Font != null)
			{
				return value.TextRenderer;
			}
		}
		catch
		{
		}
		try
		{
			if (_root?.GetObjectFromID(hudObject, throwException: false) is DXTextObject dXTextObject && dXTextObject.TextRenderer?.Font != null)
			{
				return dXTextObject.TextRenderer;
			}
		}
		catch
		{
		}
		return null;
	}

	/// <summary>A copy of a renderer at a pixel size (top-left aligned; one solid colour for names and notes).</summary>
	private static DXTextRenderer Sized(DXTextRenderer src, float px, bool solid)
	{
		DXTextRenderer dXTextRenderer;
		if (src == null)
		{
			dXTextRenderer = new DXTextRenderer();
			try
			{
				dXTextRenderer.Font = new Font("Arial", px, FontStyle.Bold, GraphicsUnit.Pixel);
			}
			catch
			{
				dXTextRenderer.Font = DXTextRenderer.DefaultFont;
			}
			dXTextRenderer.ColorText = Color.FromArgb(205, 230, 120);
			dXTextRenderer.ColorBorder = Color.Black;
		}
		else
		{
			dXTextRenderer = (DXTextRenderer)src.Clone();
			Font font = dXTextRenderer.Font;
			float num = ((font.Unit == GraphicsUnit.Pixel) ? font.Size : (font.SizeInPoints * 96f / 72f));
			if (num > 0f)
			{
				dXTextRenderer.Scale(px / num);
			}
		}
		dXTextRenderer.BorderWidth = Math.Max(dXTextRenderer.BorderWidth, Math.Max(1f, px / 14f));
		dXTextRenderer.TextAlign = ContentAlignment.TopLeft;
		if (solid)
		{
			dXTextRenderer.TextDrawing = DXTextRenderer.TTypeOfTextDrawing.Solid;
			dXTextRenderer.ColorText2 = null;
		}
		return dXTextRenderer;
	}

	/// <summary>The renderers for the HUD's scale: its resource numbers' font, its Day / Hour labels' font.</summary>
	private static void MakeRenderers(float k)
	{
		DXTextRenderer dXTextRenderer = Template(TplNumbers, "@Colonists");
		DXTextRenderer src = Template(TplLabels, "@DayLabel") ?? dXTextRenderer;
		_renderers[KNum] = Sized(dXTextRenderer, NumPx * k, solid: false);
		_renderers[KName] = Sized(src, NamePx * k, solid: true);
		_renderers[KLabel] = Sized(src, LabelPx * k, solid: false);
		_renderers[KNote] = Sized(src, LabelPx * k, solid: true);
	}

	/// <summary>
	/// A game image as the game draws it: the texture, the image's rectangle in it (null: the whole texture) and where
	/// that rectangle sits in the image's original frame (null: all of it). Shipped images are packed in atlases: the
	/// texture is the whole atlas page and the sprite is trimmed of its transparent edges.
	/// </summary>
	private sealed class Art
	{
		public DXImage Image;

		public RectangleF? Area;

		public RectangleF? Factor;
	}

	/// <summary>A game image by its id in the game's project, or by name, or the HUD object's.</summary>
	private static Art GameImage(ulong id, string name, string hudObject)
	{
		try
		{
			DXProject current = DXProject.Current;
			DXProjectImage dXProjectImage = current?.ImageGalleryFromID(id) ?? current?.ProjectImageFromName(name);
			DXImage dXImage = dXProjectImage?.Image;
			if (dXImage != null)
			{
				return new Art
				{
					Image = dXImage,
					Area = dXProjectImage.ImageArea,
					Factor = dXProjectImage.ImageAreaFactor
				};
			}
		}
		catch
		{
		}
		if (hudObject != null)
		{
			try
			{
				DXObject dXObject = _root?.GetObjectFromID(hudObject, throwException: false);
				if (dXObject?.Image != null)
				{
					return new Art
					{
						Image = dXObject.Image,
						Area = dXObject.ImageArea,
						Factor = dXObject.ImageAreaFactor
					};
				}
			}
			catch
			{
			}
		}
		return null;
	}

	/// <summary>
	/// A rectangle of an image's original frame (in art pixels of an <paramref name="artW"/> x <paramref name="artH"/>
	/// image) as a rectangle of its texture; empty if the atlas trimmed any of it away.
	/// </summary>
	private static RectangleF Source(Art art, float artW, float artH, RectangleF r)
	{
		Size size = art.Image.Size;
		RectangleF rectangleF = art.Area ?? new RectangleF(0f, 0f, size.Width, size.Height);
		RectangleF rectangleF2 = art.Factor ?? new RectangleF(0f, 0f, 1f, 1f);
		if (rectangleF.Width <= 0f || rectangleF.Height <= 0f || rectangleF2.Width <= 0f || rectangleF2.Height <= 0f)
		{
			return RectangleF.Empty;
		}
		float num = (r.X / artW - rectangleF2.X) / rectangleF2.Width;
		float num2 = (r.Y / artH - rectangleF2.Y) / rectangleF2.Height;
		float num3 = r.Width / artW / rectangleF2.Width;
		float num4 = r.Height / artH / rectangleF2.Height;
		// 1/1000 of slack for the float round trip
		if (num < -0.001f || num2 < -0.001f || num + num3 > 1.001f || num2 + num4 > 1.001f)
		{
			return RectangleF.Empty;
		}
		return new RectangleF(rectangleF.X + num * rectangleF.Width, rectangleF.Y + num2 * rectangleF.Height, num3 * rectangleF.Width, num4 * rectangleF.Height);
	}

	/// <summary>A screen object in pixels showing an image; never takes the mouse.</summary>
	private static DXObject NewImage(string id, DXImage img, bool additive)
	{
		DXObject dXObject = new DXObject(id)
		{
			Image = img,
			InheritImageAttributes = false,
			PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible,
			MouseClickInteractionEnabled = false
		};
		if (additive)
		{
			// as the HUD draws these icons
			dXObject.BlendMode = DXObject.TBlendMode.Add;
		}
		dXObject.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
		return dXObject;
	}

	/// <summary>A screen object showing a whole game image (its atlas sprite where it sits in its frame).</summary>
	private static DXObject NewImage(string id, Art art, bool additive)
	{
		if (art == null)
		{
			return null;
		}
		DXObject dXObject = NewImage(id, art.Image, additive);
		dXObject.ImageArea = art.Area;
		dXObject.ImageAreaFactor = art.Factor;
		return dXObject;
	}

	/// <summary>
	/// The resource panel's frame, cut from the bottom bar's art in nine pieces (fixed corners, edges stretched along, the
	/// screen lines in the middle); without the art, a plain dark panel. The HUD's icons; the light behind this PC's row.
	/// </summary>
	private static void MakeArt()
	{
		if (_frame[4] == null)
		{
			Art art = GameImage(ImgHudBar, "GUIBackgroundControls", "@GUIBackgroundControls");
			RectangleF[] array = new RectangleF[9];
			bool flag = art != null;
			for (int i = 0; i < 3 && flag; i++)
			{
				float num = ((i == 1) ? MidTop : BandTop);
				float num2 = ((i == 1) ? MidBottom : BandBottom);
				for (int j = 0; j < 3 && flag; j++)
				{
					array[i * 3 + j] = Source(art, ArtW, ArtH, new RectangleF(SliceX[j], num, SliceX[j + 1] - SliceX[j], num2 - num));
					flag = array[i * 3 + j].Width > 0f && array[i * 3 + j].Height > 0f;
				}
			}
			if (flag)
			{
				for (int k = 0; k < 9; k++)
				{
					DXObject dXObject = NewImage("_TABMPTeamFrame" + k, art.Image, additive: false);
					dXObject.ImageArea = array[k];
					// the top band is the bottom one upside down
					dXObject.FlipY = k < 3;
					_frame[k] = dXObject;
				}
			}
			else
			{
				_frame[4] = NewImage("_TABMPTeamFrame4", DXImage.FromColor(Color.FromArgb(210, 14, 18, 10)), additive: false);
			}
		}
		if (_iconCiv == null && _iconArmy == null && _iconScore == null)
		{
			_iconCiv = NewImage("_TABMPTeamCiv", GameImage(ImgColonist, "IconFColonist", "@ColonistsLabel"), additive: true);
			_iconArmy = NewImage("_TABMPTeamArmy", GameImage(ImgMilitary, "IconMilitary", null), additive: true);
			_iconScore = NewImage("_TABMPTeamScore", GameImage(ImgVictory, "IconFVictoryPoints", null), additive: true);
		}
		if (_mine == null)
		{
			_mineImg = DXImage.FromColor(MineColor);
			_mine = NewImage("_TABMPTeamMine", _mineImg, additive: false);
			_mine.Opacity = 0.13f;
		}
	}

	private static DXTextObject NewText()
	{
		DXTextObject dXTextObject = new DXTextObject();
		dXTextObject.ImageFilter = DXObject.TImageFilter.Point;
		dXTextObject.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
		dXTextObject.PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible;
		dXTextObject.MouseClickInteractionEnabled = false;
		return dXTextObject;
	}

	/// <summary>Sets a cell's text; it is rendered again only when the text, colour, kind or scale changed.</summary>
	private static Cell Put(ref Cell c, int kind, string text, Color color)
	{
		if (c == null)
		{
			c = new Cell
			{
				T = NewText()
			};
		}
		c.On = true;
		if (c.Gen == _gen && c.Kind == kind && c.Text == text && c.Color == color)
		{
			return c;
		}
		DXTextObject t = c.T;
		if (c.Gen != _gen || c.Kind != kind)
		{
			t.TextRenderer = (DXTextRenderer)_renderers[kind].Clone();
			c.Gen = _gen;
			c.Kind = kind;
		}
		if (kind == KName || kind == KNote)
		{
			t.TextRenderer.ColorText = color;
		}
		c.Text = text;
		c.Color = color;
		t.Text = text;
		t.Image = null;
		t.Create((float)Math.Ceiling(t.ComputeWidth()) + 4f);
		c.W = t.Width;
		c.H = t.Height;
		return c;
	}

	private static Color Dim(Color c)
	{
		return Color.FromArgb((c.R + 110) / 2, (c.G + 110) / 2, (c.B + 110) / 2);
	}

	/// <summary>The cells' texts (twice a second at most: when a new snapshot is drawn) and the columns' widths.</summary>
	private static void Compose(Session s, Snapshot snap)
	{
		_drawn = snap;
		AllCellsOff();
		float k = _k;
		float num = IconSize * k;
		Put(ref _lostLabel, KLabel, "Lost", Color.Empty);
		Put(ref _scoreLabel, KLabel, "Score", Color.Empty);
		float num2 = num;
		float num3 = num;
		if (_iconCiv == null)
		{
			num2 = Put(ref _civLabel, KLabel, "Civil", Color.Empty).W;
		}
		if (_iconArmy == null)
		{
			num3 = Put(ref _armyLabel, KLabel, "Army", Color.Empty).W;
		}
		float num4 = 0f;
		float num5 = _lostLabel.W;
		float num6 = ((_iconScore != null) ? (num + 4f * k) : 0f) + _scoreLabel.W;
		_rows = Math.Min(snap.Rows.Length, Max);
		_myRow = -1;
		for (int i = 0; i < _rows; i++)
		{
			Row row = snap.Rows[i];
			bool perPlayer = snap.PerPlayer;
			bool flag = perPlayer && Colonies.IsOut(row.Player);
			Color color = (perPlayer ? Pings.ColorOf(row.Player) : ColonyColor);
			if (flag)
			{
				color = Dim(color);
			}
			num4 = Math.Max(num4, Put(ref _cells[i, 0], KName, perPlayer ? PlayerName(row.Player) : "Colony", color).W);
			num2 = Math.Max(num2, Put(ref _cells[i, 1], KNum, row.Colonists.ToString(), Color.Empty).W);
			num3 = Math.Max(num3, Put(ref _cells[i, 2], KNum, row.Army.ToString(), Color.Empty).W);
			Cell cell = (flag ? Put(ref _cells[i, 3], KNote, "fallen", FallenColor) : Put(ref _cells[i, 3], KNote, row.LostBuildings + "/" + row.LostUnits, LostColor));
			num5 = Math.Max(num5, cell.W);
			num6 = Math.Max(num6, Put(ref _cells[i, 4], KNum, row.Score.ToString(), Color.Empty).W);
			if (perPlayer && row.Player == s.Me)
			{
				_myRow = i;
			}
		}
		// the shared colony: who plays it, each name in their colour, on one line
		_nameCount = 0;
		_wNames = 0f;
		if (!snap.PerPlayer)
		{
			int[] array = (s.Lock as LockstepN)?.Players;
			int num7 = Math.Min(Max, (array != null) ? array.Length : s.PlayerCount);
			for (int j = 0; j < num7; j++)
			{
				int num8 = ((array != null) ? array[j] : j);
				if (j > 0)
				{
					_wNames += Put(ref _seps[j], KNote, "·", SepColor).W + 8f * k;
				}
				_wNames += Put(ref _names[j], KName, PlayerName(num8), Pings.ColorOf(num8)).W;
			}
			_nameCount = num7;
		}
		_wName = num4;
		_wCiv = num2;
		_wArmy = num3;
		_wLost = num5;
		_wScore = num6;
	}

	private static void AllCellsOff()
	{
		Off(_lostLabel);
		Off(_scoreLabel);
		Off(_civLabel);
		Off(_armyLabel);
		for (int i = 0; i < Max; i++)
		{
			for (int j = 0; j < 5; j++)
			{
				Off(_cells[i, j]);
			}
			Off(_names[i]);
			Off(_seps[i]);
		}
	}

	private static void Off(Cell c)
	{
		if (c != null)
		{
			c.On = false;
		}
	}

	/// <summary>
	/// Every frame: docked above the bottom bar's right end, left of the idle army buttons, sized by the HUD's scale (the
	/// bar art's width on screen), so it follows resolution changes. Nothing is allocated unless the scale or the texts
	/// changed.
	/// </summary>
	private static void Draw(Session s, DXScene scene, Snapshot snap)
	{
		Rectangle screenArea = DXScene.ScreenArea;
		RectangleF rectangleF = ((_hudBar != null && _hudBar.Visible) ? _hudBar.PixelArea : RectangleF.Empty);
		bool flag = rectangleF.Width > 100f && rectangleF.Height > 10f;
		float num = Math.Max(0.25f, (flag ? rectangleF.Width : ((float)screenArea.Width)) / ArtW);
		if (Math.Abs(num - _k) > _k * 0.01f)
		{
			_k = num;
			_gen++;
			MakeRenderers(num);
			_drawn = null;
		}
		MakeArt();
		if (snap != _drawn)
		{
			Compose(s, snap);
		}
		float k = _k;
		float num2 = (flag ? rectangleF.Top : ((float)screenArea.Height - ArtH * k));
		float num3 = (flag ? rectangleF.Right : ((float)screenArea.Width));
		// left of the idle army buttons (the HUD's army area at the right edge); without it, the buttons' usual width
		RectangleF rectangleF2 = ((_armyArea != null) ? _armyArea.PixelArea : RectangleF.Empty);
		num3 = ((rectangleF2.Width > 1f && rectangleF2.Left > (float)screenArea.Width * 0.6f && rectangleF2.Left < num3) ? rectangleF2.Left : (num3 - 140f * k));
		num3 -= 6f * k;
		float num4 = RowH * k;
		float num5 = Gap * k;
		int num6 = 1 + _rows + ((_nameCount > 0) ? 1 : 0);
		float num7 = Math.Max(_wName + _wCiv + _wArmy + _wLost + _wScore + 4f * num5, _wNames);
		float num8 = (PadL + PadR) * k + num7;
		float num9 = (PadT + PadB) * k + (float)num6 * num4;
		float num10 = (float)Math.Round(num3 - num8);
		// right of the bar's big gear it may come down to the resource panel's pipes; else above the whole bar
		float num11 = ((flag && num10 >= rectangleF.Left + 3200f * k) ? (num2 + 100f * k) : (num2 - 4f * k));
		float num12 = (float)Math.Round(num11 - num9);
		// just above the HUD (its windows and menus come over it)
		int num13 = _root.Z + 1;
		PlaceFrame(scene, num10, num12, num8, num9, k, num13);
		float num14 = num10 + PadL * k;
		float num15 = num12 + PadT * k;
		float num16 = num14 + _wName + num5;
		float num17 = num16 + _wCiv + num5;
		float num18 = num17 + _wArmy + num5;
		float num19 = num18 + _wLost + num5;
		int z = num13 + 2;
		// the header: the HUD's colonist icon, the soldier icon, "Lost", the trophy and "Score"
		float num20 = IconSize * k;
		PlaceIcon(scene, _iconCiv, num16 + (_wCiv - num20) / 2f, num15 + (num4 - num20) / 2f, num20, z);
		PlaceIcon(scene, _iconArmy, num17 + (_wArmy - num20) / 2f, num15 + (num4 - num20) / 2f, num20, z);
		PlaceText(scene, _civLabel, num16 + (_wCiv - W(_civLabel)) / 2f, num15, num4, z);
		PlaceText(scene, _armyLabel, num17 + (_wArmy - W(_armyLabel)) / 2f, num15, num4, z);
		PlaceText(scene, _lostLabel, num18 + (_wLost - W(_lostLabel)) / 2f, num15, num4, z);
		float num21 = num19 + _wScore - W(_scoreLabel);
		PlaceText(scene, _scoreLabel, num21, num15, num4, z);
		PlaceIcon(scene, _iconScore, num21 - 4f * k - num20, num15 + (num4 - num20) / 2f, num20, z);
		for (int i = 0; i < _rows; i++)
		{
			float rowTop = num15 + (float)(i + 1) * num4;
			PlaceText(scene, _cells[i, 0], num14, rowTop, num4, z);
			PlaceText(scene, _cells[i, 1], num16 + (_wCiv - W(_cells[i, 1])) / 2f, rowTop, num4, z);
			PlaceText(scene, _cells[i, 2], num17 + (_wArmy - W(_cells[i, 2])) / 2f, rowTop, num4, z);
			PlaceText(scene, _cells[i, 3], num18 + (_wLost - W(_cells[i, 3])) / 2f, rowTop, num4, z);
			PlaceText(scene, _cells[i, 4], num19 + _wScore - W(_cells[i, 4]), rowTop, num4, z);
		}
		// this PC's own row: a faint light behind it
		if (_myRow >= 0)
		{
			Place(scene, _mine, num14 - 10f * k, num15 + (float)(_myRow + 1) * num4, num7 + 20f * k, num4, num13 + 1);
		}
		else
		{
			_mine.Visible = false;
		}
		if (_nameCount > 0)
		{
			float rowTop2 = num15 + (float)(1 + _rows) * num4;
			float num22 = num14;
			for (int j = 0; j < _nameCount; j++)
			{
				if (j > 0)
				{
					num22 += 4f * k;
					PlaceText(scene, _seps[j], num22, rowTop2, num4, z);
					num22 += W(_seps[j]) + 4f * k;
				}
				PlaceText(scene, _names[j], num22, rowTop2, num4, z);
				num22 += W(_names[j]);
			}
		}
		HideCellsOff();
	}

	private static float W(Cell c)
	{
		if (c == null || !c.On)
		{
			return 0f;
		}
		return c.W;
	}

	/// <summary>The nine frame pieces (or the plain panel) on the panel's rectangle.</summary>
	private static void PlaceFrame(DXScene scene, float x, float y, float w, float h, float k, int z)
	{
		if (_frame[0] == null)
		{
			Place(scene, _frame[4], x, y, w, h, z);
			return;
		}
		float num = Math.Min(CornerW * k, w / 2f);
		float num2 = Math.Min(BandH * k, h / 2f);
		for (int i = 0; i < 3; i++)
		{
			float y2 = ((i == 0) ? y : ((i == 1) ? (y + num2) : (y + h - num2)));
			float h2 = ((i == 1) ? (h - 2f * num2) : num2);
			for (int j = 0; j < 3; j++)
			{
				float x2 = ((j == 0) ? x : ((j == 1) ? (x + num) : (x + w - num)));
				float w2 = ((j == 1) ? (w - 2f * num) : num);
				Place(scene, _frame[i * 3 + j], x2, y2, w2, h2, z);
			}
		}
	}

	private static void Place(DXScene scene, DXObject o, float x, float y, float w, float h, int z)
	{
		if (o == null)
		{
			return;
		}
		o.X = x;
		o.Y = y;
		o.Size = new SizeF(Math.Max(1f, w), Math.Max(1f, h));
		if (o.Z != z)
		{
			o.Z = z;
		}
		Attach(scene, o);
		o.Visible = true;
	}

	private static void PlaceIcon(DXScene scene, DXObject o, float x, float y, float size, int z)
	{
		Place(scene, o, (float)Math.Round(x), (float)Math.Round(y), size, size, z);
	}

	/// <summary>A cell at x, centred in the row starting at <paramref name="rowTop"/>.</summary>
	private static void PlaceText(DXScene scene, Cell c, float x, float rowTop, float rowH, int z)
	{
		if (c == null || !c.On)
		{
			return;
		}
		DXTextObject t = c.T;
		t.X = (float)Math.Round(x);
		t.Y = (float)Math.Round(rowTop + (rowH - c.H) / 2f);
		if (t.Z != z)
		{
			t.Z = z;
		}
		Attach(scene, t);
		t.Visible = true;
	}

	private static void HideCellsOff()
	{
		HideOff(_lostLabel);
		HideOff(_scoreLabel);
		HideOff(_civLabel);
		HideOff(_armyLabel);
		for (int i = 0; i < Max; i++)
		{
			for (int j = 0; j < 5; j++)
			{
				HideOff(_cells[i, j]);
			}
			HideOff(_names[i]);
			HideOff(_seps[i]);
		}
	}

	private static void HideOff(Cell c)
	{
		if (c != null && !c.On)
		{
			c.T.Visible = false;
		}
	}

	private static void Attach(DXScene scene, DXObject o)
	{
		if (o.Scene != scene)
		{
			o.RemoveFromParent();
			scene.AddObjectSafe(o);
		}
	}

	private static void Hide()
	{
		for (int i = 0; i < _frame.Length; i++)
		{
			HideObject(_frame[i]);
		}
		HideObject(_mine);
		HideObject(_iconCiv);
		HideObject(_iconArmy);
		HideObject(_iconScore);
		HideObject(_lostLabel?.T);
		HideObject(_scoreLabel?.T);
		HideObject(_civLabel?.T);
		HideObject(_armyLabel?.T);
		for (int j = 0; j < Max; j++)
		{
			for (int k = 0; k < 5; k++)
			{
				HideObject(_cells[j, k]?.T);
			}
			HideObject(_names[j]?.T);
			HideObject(_seps[j]?.T);
		}
	}

	private static void HideObject(DXObject o)
	{
		if (o != null)
		{
			o.Visible = false;
		}
	}

	private static void Remove(DXObject o)
	{
		try
		{
			o?.RemoveFromParent();
		}
		catch
		{
		}
	}

	private static void Remove(ref Cell c)
	{
		Remove(c?.T);
		c = null;
	}

	/// <summary>Removes the panel's screen objects (session end or resync); the counters stay for the carry.</summary>
	private static void Reset()
	{
		for (int i = 0; i < _frame.Length; i++)
		{
			Remove(_frame[i]);
			_frame[i] = null;
		}
		Remove(_mine);
		Remove(_iconCiv);
		Remove(_iconArmy);
		Remove(_iconScore);
		_mine = null;
		_mineImg = null;
		_iconCiv = null;
		_iconArmy = null;
		_iconScore = null;
		Remove(ref _lostLabel);
		Remove(ref _scoreLabel);
		Remove(ref _civLabel);
		Remove(ref _armyLabel);
		for (int j = 0; j < Max; j++)
		{
			for (int k = 0; k < 5; k++)
			{
				Remove(ref _cells[j, k]);
			}
			Remove(ref _names[j]);
			Remove(ref _seps[j]);
		}
		_root = null;
		_hudBar = null;
		_armyArea = null;
		_k = 0f;
		_drawn = null;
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
