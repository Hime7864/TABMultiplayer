using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// Multi-colony stage 2 (mc15, doc 26): one colony state per colony (teams: the players of one colour share one,
/// <see cref="ColonyMap"/>; "player" below means the colony). The game keeps the colony - resources, production,
/// workers, food, energy, population, research, mayors, its command center - in one ZXLevelState, and all its code
/// reaches it through one accessor (ZXLevelState.smethod_0). With ownership on, player 1 gets a copy, and the accessor
/// answers with the acting player's state:
/// <list type="bullet">
/// <item>in the simulation: the updating entity's owner, or the running command's player; anyone else (zombies, the
/// level's own events) acts as player 0;</item>
/// <item>outside the simulation (the HUD, drawing, input): this PC's player's colony (<see cref="Session.MyColony"/>).</item>
/// </list>
/// The copy shares everything that belongs to the world - the entities, the fog (shared vision), the zombie noise grid,
/// the waves, script variables - by reference; value fields that belong to the world are kept equal after every tick
/// (a change on either side wins). Per player: the resource and colony numbers, research (one-off commands finished),
/// mayors, bonus templates, per-template counts, control groups and the command center.
/// <para>The colony numbers are recomputed per player once per tick (LevelStats), with the other players' entities set
/// to team None meanwhile (HideOthers). The HUD's own counts of "the player's" entities (the army counters, the resource
/// tooltips, "repair all") see only this PC's player's entities (TeamAs, PatchHudCounts).</para>
/// <para>Rebuilt at every lockstep start on both PCs: player 1's state is a copy of player 0's (a new game: the same
/// start), and over a save and reload (a resync) player 1's own values are carried in start.bin.</para>
/// </summary>
public static class Colonies
{
	/// <summary>Per-player colony states are in use.</summary>
	public static volatile bool On;

	/// <summary>The states by player (index 0 is the game's own).</summary>
	private static object[] _states = new object[0];

	private static Type _lsType;

	private static MethodInfo _clone;

	/// <summary>Per-player fields (decompiled names). Everything else is the world's.</summary>
	private static readonly string[] PerPlayerValueNames = Enumerable.Range(2, 44).Select((int i) => "int_" + i).Concat(new string[4] { "float_0", "nullable_1", "bool_2", "point_0" }).ToArray();

	private static readonly string[] PerPlayerRefNames = new string[11] { "commandCenter_0", "dictionary_2", "list_2", "list_3", "list_4", "list_5", "dictionary_3", "dictionary_5", "dictionary_6", "dictionary_7", "list_7" };

	private static FieldInfo[] _perPlayer;

	/// <summary>Runtime field -> decompiled name (the runtime names are obfuscated).</summary>
	private static readonly Dictionary<FieldInfo, string> _dname = new Dictionary<FieldInfo, string>();

	private static string DName(FieldInfo f)
	{
		if (!_dname.TryGetValue(f, out var value))
		{
			return f.Name;
		}
		return value;
	}

	/// <summary>World value fields kept equal between the states, with the value last made equal.</summary>
	private static FieldInfo[] _shared;

	private static object[] _sharedLast;

	/// <summary>Player 1's carried state from before a save (or from start.bin), applied at the next start.</summary>
	private static byte[] _carry;

	private static Func<object, int> _team;

	public static int Players => _states.Length;

	/// <summary>Installed before the game runs, so no code calls an inlined copy of the accessor.</summary>
	private static bool _installed;

	public static void InstallEarly(Harmony h)
	{
		if (_installed)
		{
			return;
		}
		_installed = true;
		try
		{
			h.Patch(G.M("ZX.ZXLevelState::smethod_0"), new HarmonyMethod(typeof(Colonies), "Accessor_Prefix"));
			Log.Info("Colonies: colony state accessor patched");
		}
		catch (Exception e)
		{
			Log.Error("Colonies: patching the colony state accessor failed", e);
		}
		PatchInstanceLimits(h);
		PatchHudCounts(h);
		try
		{
			h.Patch(G.M("Class54::get_CurrentCommandCenter"), new HarmonyMethod(typeof(Colonies), "HudCC_Prefix"));
			Log.Info("Colonies: the HUD's command center patched");
		}
		catch (Exception e)
		{
			Log.Error("Colonies: patching the colony state accessor failed", e);
		}
		// mc34: after the HUD's command center getter - a patched method compiled before it is patched keeps the
		// game's own getter inlined (the energy sweep read this PC's command center for every colony: desyncs)
		ColonyParams.InstallEarly(h);
		ColonyPower.InstallEarly(h);
		// mc40: colonists wander between their own colony's buildings
		try
		{
			_scList = G.F("ZX.Systems.SysColonists::list_0");
			_scLock = G.F("ZX.Systems.SysColonists::dxsimpleLock_0");
			h.Patch(G.M("ZX.Systems.SysColonists::method_1"), new HarmonyMethod(typeof(Colonies), "Wander_Prefix"));
			Log.Info("Colonies: colonists' wandering patched (a building of their own colony)");
		}
		catch (Exception e2)
		{
			Log.Error("Colonies: patching the colonists' wandering failed", e2);
		}
		PatchColonistStorage(h);
	}

	/// <summary>
	/// A citizen that visited a resource building carries its goods to the nearest command center, warehouse or market
	/// (a ZXBehaviour node: DXGame.EntitiesOfType&lt;CommandCenter / WareHouse / Market&gt;, then the nearest) - any
	/// colony's, so citizens walked to the other players' town centers. In that node the lists go through
	/// <see cref="OwnOrUnowned{T}"/>: the colonist's own colony's (its owner acts in its update), the same on every PC.
	/// </summary>
	private static void PatchColonistStorage(Harmony h)
	{
		try
		{
			Type market = G.T("ZX.Entities.Market");
			Type cc = G.T("ZX.Entities.CommandCenter");
			Type zb = G.T("ZX.Behaviours.ZXBehaviour");
			List<Type> types = new List<Type> { zb };
			for (int i = 0; i < types.Count; i++)
			{
				types.AddRange(types[i].GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));
			}
			int patched = 0;
			foreach (MethodInfo m in types.SelectMany((Type t) => t.GetMethods(G.All)))
			{
				if (m.IsAbstract || m.ContainsGenericParameters)
				{
					continue;
				}
				List<Type> listed = PatchProcessor.ReadMethodBody(m).Select((KeyValuePair<OpCode, object> i) => i.Value).OfType<MethodInfo>().Where(IsEntitiesOfTypeT).Select((MethodInfo mi) => mi.GetGenericArguments()[0]).ToList();
				if (listed.Contains(market) && listed.Contains(cc))
				{
					h.Patch(m, null, null, new HarmonyMethod(typeof(Colonies), "Storage_Transpiler"));
					patched++;
				}
			}
			if (patched == 0)
			{
				Log.Warn("Colonies: the citizens' nearest storage wasn't found - they may carry goods to another colony");
			}
			else
			{
				Log.Info($"Colonies: citizens carry goods to their own colony's command center, warehouses and markets ({patched} methods)");
			}
		}
		catch (Exception e)
		{
			Log.Error("Colonies: patching the citizens' storage failed", e);
		}
	}

	private static IEnumerable<CodeInstruction> Storage_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo own = AccessTools.Method(typeof(Colonies), "OwnOrUnowned");
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.operand is MethodInfo mi && IsEntitiesOfTypeT(mi))
			{
				instruction.opcode = OpCodes.Call;
				instruction.operand = own.MakeGenericMethod(mi.GetGenericArguments());
			}
			yield return instruction;
		}
	}

	private static FieldInfo _scList;

	private static FieldInfo _scLock;

	private static int _wanderLogged;

	/// <summary>
	/// mc40: SysColonists.method_1, "a random working building" for a colonist to walk to (30 % of the time the command
	/// center, else the next building in the game's list of every player building, in turn).
	/// <para>The game's "in turn" is one counter shared by every colonist. The multi-core simulation updates colonists of
	/// different tiles at the same time, so which colonist got which turn depended on the threads' timing: colonists
	/// walked to different buildings on each PC (the Worker_A/Worker_B target desyncs). In the simulation the building is
	/// now drawn from the updating colonist's own random stream, among the buildings sorted by id - the same on every
	/// PC. With colonies on, only the acting player's (the colonist's owner's) buildings; none: their command center.</para>
	/// </summary>
	private static bool Wander_Prefix(object __instance, ref object __result)
	{
		if (!(SimContext.InSim && SimContext.Active))
		{
			return true;
		}
		int acting = -1;
		if (On)
		{
			// a colonist nobody owns yet (adopted every 30 ticks): the colony of the nearest command center, never the
			// game's shared counter
			acting = Ownership.Acting;
			if (acting < 0)
			{
				acting = Math.Max(0, Ownership.Target);
			}
		}
		List<DXEntity> candidates = new List<DXEntity>();
		DXSimpleLock dXSimpleLock = _scLock.GetValue(__instance) as DXSimpleLock;
		dXSimpleLock?.Enter();
		try
		{
			if (_scList.GetValue(__instance) is IList list)
			{
				foreach (object o in list)
				{
					// no Disposed check: a building destroyed this tick by another tile's update would be in or out of the
					// list depending on the threads' timing (the game's own pick doesn't check it either)
					if (o is DXEntity e && (!On || Math.Max(0, Ownership.Of(e)) == acting))
					{
						candidates.Add(e);
					}
				}
			}
		}
		finally
		{
			dXSimpleLock?.Exit();
		}
		object obj;
		if (candidates.Count > 0)
		{
			candidates.Sort((a, b) => a.ID.CompareTo(b.ID));
			obj = candidates[(int)(SimContext.NextDraw() % (uint)candidates.Count)];
		}
		else if (On)
		{
			_ccField = _ccField ?? G.F("ZX.ZXLevelState::commandCenter_0");
			object obj2 = StateOf(acting);
			obj = ((obj2 != null) ? _ccField.GetValue(obj2) : null);
		}
		else
		{
			// no building: the game returns the command center without touching its counter
			return true;
		}
		if (System.Threading.Interlocked.Increment(ref _wanderLogged) == 1)
		{
			Log.Info($"Colonies: a colonist (player {acting}) wanders to {obj?.GetType().Name} (drawn from its own stream among {candidates.Count} buildings)");
		}
		__result = obj;
		return false;
	}

	private static int _teamSites;

	/// <summary>The acting player's colony state (see the class summary).</summary>
	private static bool Accessor_Prefix(ref object __result)
	{
		if (!On)
		{
			return true;
		}
		int num = Ownership.Acting;
		if (num < 0)
		{
			if (SimContext.InSim)
			{
				// mc36: an unowned entity's update (a zombie): the colony of the nearest command center
				num = Ownership.Target;
				if (num <= 0)
				{
					return true;
				}
			}
			else
			{
				num = Session.Instance?.MyColony ?? 0;
			}
		}
		if (num <= 0)
		{
			return true;
		}
		object[] states = _states;
		if (num >= states.Length || states[num] == null)
		{
			return true;
		}
		__result = states[num];
		return false;
	}

	private static FieldInfo _ccField;

	/// <summary>
	/// mc17: the HUD's own "current command center" (Class54, set at load to the first player command center; the build
	/// menu is shown only for it, and colonists and zombie behaviours use it) answers per player like the colony state:
	/// the acting player's, or this PC's player outside the simulation.
	/// </summary>
	private static bool HudCC_Prefix(ref object __result)
	{
		if (!On)
		{
			return true;
		}
		int num = Ownership.Acting;
		if (num < 0)
		{
			num = (SimContext.InSim ? Math.Max(0, Ownership.Target) : (Session.Instance?.MyColony ?? 0));
		}
		object[] states = _states;
		if (num < 0 || num >= states.Length)
		{
			return true;
		}
		if (_ccField == null)
		{
			_ccField = G.F("ZX.ZXLevelState::commandCenter_0");
		}
		if (!(_ccField?.GetValue(states[num]) is DXEntity { Disposed: false } dXEntity))
		{
			return true;
		}
		__result = dXEntity;
		return false;
	}

	private static MethodInfo _entitiesOfType;

	/// <summary>
	/// mc22: limits per building type (MaxInstances: one research workshop, one of each wonder; the colonists needed
	/// growing with each one built) count every entity of the type in the game (DXGame.EntitiesOfType(Type)). In the
	/// build and research commands' code (ZX.Commands.Build, ZX.Commands.Technology and their compiler-made classes)
	/// those calls are rewritten to <see cref="OwnEntitiesOfType"/>: only the acting player's entities.
	/// </summary>
	private static void PatchInstanceLimits(Harmony h)
	{
		int num = 0;
		int num2 = 0;
		try
		{
			_entitiesOfType = AccessTools.Method(typeof(DXGame), "EntitiesOfType", new Type[1] { typeof(Type) });
			List<Type> list = new List<Type>();
			foreach (string item in new string[2] { "ZX.Commands.Build", "ZX.Commands.Technology" })
			{
				Type type = G.T(item);
				if (type != null)
				{
					list.Add(type);
					list.AddRange(type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));
				}
			}
			foreach (Type item2 in list)
			{
				MethodInfo[] methods = item2.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
				foreach (MethodInfo methodInfo in methods)
				{
					if (methodInfo.IsAbstract || methodInfo.ContainsGenericParameters)
					{
						continue;
					}
					try
					{
						if (!PatchProcessor.ReadMethodBody(methodInfo).Any((KeyValuePair<OpCode, object> i) => i.Value is MethodInfo mi && mi == _entitiesOfType))
						{
							continue;
						}
						h.Patch(methodInfo, null, null, new HarmonyMethod(typeof(Colonies), "Limits_Transpiler"));
						num++;
					}
					catch (Exception ex)
					{
						num2++;
						Log.Warn("Colonies: building limit in " + item2.Name + "::" + methodInfo.Name + " not made per player: " + ex.Message);
					}
				}
			}
			Log.Info($"Colonies: building-type limits counted per player in {num} methods" + ((num2 > 0) ? $" ({num2} failed)" : ""));
		}
		catch (Exception e)
		{
			Log.Error("Colonies: patching the building-type limits failed", e);
		}
	}

	private static IEnumerable<CodeInstruction> Limits_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo operand = AccessTools.Method(typeof(Colonies), "OwnEntitiesOfType");
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.Calls(_entitiesOfType))
			{
				instruction.opcode = OpCodes.Call;
				instruction.operand = operand;
			}
			yield return instruction;
		}
	}

	/// <summary>The game's entities of a type, only the acting player's (this PC's player outside the simulation)
	/// when colonies are on; all of them otherwise (and in the simulation with nobody acting).</summary>
	public static IEnumerable<DXEntity> OwnEntitiesOfType(DXGame g, Type t)
	{
		IEnumerable<DXEntity> enumerable = g.EntitiesOfType(t);
		if (!On)
		{
			return enumerable;
		}
		int p = Ownership.Acting;
		if (p < 0)
		{
			if (SimContext.InSim)
			{
				return enumerable;
			}
			p = Session.Instance?.MyColony ?? 0;
		}
		return enumerable.Where((DXEntity e) => Ownership.Of(e) == p).ToList();
	}

	/// <summary>
	/// The HUD's own counts of "the player's" entities test Team == Player over every entity of the game, so with
	/// colonies on they counted every colony's: the army counters at the right edge (Class54.method_37, one per army
	/// unit type), the resource panel's tooltips (method_5's ZXDynamicHelp delegates: the buildings and units listed
	/// under wood, stone, iron, oil, gold, food, workers, energy and colonists) and the damaged structures of "repair
	/// all" (method_10: its button's tooltip, and the structures the replayed command repairs). In those methods and
	/// their lambdas the team tests go through <see cref="TeamAs"/> and the generic entity lists through
	/// <see cref="OwnOrUnowned{T}"/>: another player's entities are left out. The army counters and tooltips are drawn
	/// outside the simulation (this PC's player); the replayed "repair all" runs with its command's player acting, the
	/// same on every PC.
	/// </summary>
	private static void PatchHudCounts(Harmony h)
	{
		try
		{
			Type hud = G.T("Class54");
			Type help = G.T("ZX.ZXHelp");
			MethodInfo getTeam = G.M("ZX.Entities.ZXEntity::get_Team");
			List<MethodInfo> roots = new List<MethodInfo>
			{
				G.M("Class54::method_37"),
				G.M("Class54::method_10")
			};
			roots.AddRange(Lambdas(G.M("Class54::method_5"), hud).Where((MethodInfo m) => m.ReturnType == help));
			HashSet<MethodInfo> targets = new HashSet<MethodInfo>();
			foreach (MethodInfo root in roots)
			{
				targets.Add(root);
				targets.UnionWith(Lambdas(root, hud));
			}
			int patched = 0;
			foreach (MethodInfo target in targets)
			{
				if (PatchProcessor.ReadMethodBody(target).Any((KeyValuePair<OpCode, object> i) => i.Value is MethodInfo mi && (mi == getTeam || IsEntitiesOfTypeT(mi))))
				{
					h.Patch(target, null, null, new HarmonyMethod(typeof(Colonies), "HudCounts_Transpiler"));
					patched++;
				}
			}
			Log.Info($"Colonies: the HUD's army counters, resource tooltips and repair-all list count only the player's own entities ({patched} methods, {_teamSites} sites)");
		}
		catch (Exception e)
		{
			Log.Error("Colonies: patching the HUD's counts failed", e);
		}
	}

	/// <summary>The methods a method makes delegates of (ldftn) that are declared in <paramref name="owner"/> or its
	/// nested (compiler-made) classes.</summary>
	private static IEnumerable<MethodInfo> Lambdas(MethodInfo m, Type owner)
	{
		foreach (KeyValuePair<OpCode, object> item in PatchProcessor.ReadMethodBody(m))
		{
			if (item.Key == OpCodes.Ldftn && item.Value is MethodInfo mi)
			{
				Type type = mi.DeclaringType;
				while (type != null && type != owner)
				{
					type = type.DeclaringType;
				}
				if (type != null)
				{
					yield return mi;
				}
			}
		}
	}

	private static bool IsEntitiesOfTypeT(MethodInfo mi)
	{
		return mi.IsGenericMethod && mi.Name == "EntitiesOfType" && mi.DeclaringType == typeof(DXGame) && mi.GetParameters().Length == 0;
	}

	private static IEnumerable<CodeInstruction> HudCounts_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo getTeam = G.M("ZX.Entities.ZXEntity::get_Team");
		MethodInfo teamAs = AccessTools.Method(typeof(Colonies), "TeamAs");
		MethodInfo own = AccessTools.Method(typeof(Colonies), "OwnOrUnowned");
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.operand is MethodInfo mi)
			{
				if (mi == getTeam)
				{
					instruction.opcode = OpCodes.Call;
					instruction.operand = teamAs;
					_teamSites++;
				}
				else if (IsEntitiesOfTypeT(mi))
				{
					instruction.opcode = OpCodes.Call;
					instruction.operand = own.MakeGenericMethod(mi.GetGenericArguments());
					_teamSites++;
				}
			}
			yield return instruction;
		}
	}

	/// <summary>Whose entities "the player's" are (see <see cref="TeamAs"/>), or -1: everyone's (the game's own way).</summary>
	private static int Viewer()
	{
		if (!On)
		{
			return -1;
		}
		int acting = Ownership.Acting;
		if (acting < 0 && !SimContext.InSim)
		{
			acting = Session.Instance?.MyColony ?? (-1);
		}
		return acting;
	}

	/// <summary>The game's entities of a type, without the other players' (see <see cref="Viewer"/>); nobody's stay.</summary>
	public static IEnumerable<T> OwnOrUnowned<T>(DXGame g) where T : DXEntity
	{
		IEnumerable<T> enumerable = g.EntitiesOfType<T>();
		int p = Viewer();
		if (p < 0)
		{
			return enumerable;
		}
		return enumerable.Where((T e) =>
		{
			int owner = Ownership.Of(e);
			return owner < 0 || owner == p;
		});
	}

	/// <summary>An entity's team as the acting player sees it (this PC's player outside the simulation): another
	/// player's entity is "None" (3), not "Player". In the simulation with nobody acting, the game's own team.</summary>
	public static int TeamAs(object e)
	{
		if (_team == null)
		{
			MethodInfo getMethod = G.M("ZX.Entities.ZXEntity::get_Team");
			System.Linq.Expressions.ParameterExpression parameterExpression = System.Linq.Expressions.Expression.Parameter(typeof(object), "o");
			_team = System.Linq.Expressions.Expression.Lambda<Func<object, int>>(System.Linq.Expressions.Expression.Convert(System.Linq.Expressions.Expression.Call(System.Linq.Expressions.Expression.Convert(parameterExpression, getMethod.DeclaringType), getMethod), typeof(int)), new System.Linq.Expressions.ParameterExpression[1] { parameterExpression }).Compile();
		}
		int num = _team(e);
		if (num == 0)
		{
			int viewer = Viewer();
			if (viewer >= 0)
			{
				int num2 = Ownership.Of(e as DXEntity);
				if (num2 >= 0 && num2 != viewer)
				{
					return 3;
				}
			}
		}
		return num;
	}

	private static void Init(object ls)
	{
		if (_lsType != null)
		{
			return;
		}
		_lsType = ls.GetType();
		_clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic);
		List<FieldInfo> list = new List<FieldInfo>();
		foreach (string item in PerPlayerValueNames.Concat(PerPlayerRefNames))
		{
			FieldInfo fieldInfo = G.F("ZX.ZXLevelState::" + item);
			if (fieldInfo != null)
			{
				list.Add(fieldInfo);
				_dname[fieldInfo] = item;
			}
			else
			{
				Log.Warn("Colonies: level state field " + item + " not found");
			}
		}
		_perPlayer = list.ToArray();
		HashSet<FieldInfo> per = new HashSet<FieldInfo>(_perPlayer);
		List<FieldInfo> list2 = new List<FieldInfo>();
		for (Type type = _lsType; type != null && type != typeof(object); type = type.BaseType)
		{
			FieldInfo[] fields = type.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			foreach (FieldInfo fieldInfo2 in fields)
			{
				if (fieldInfo2.FieldType.IsValueType && !per.Contains(fieldInfo2))
				{
					list2.Add(fieldInfo2);
				}
			}
		}
		_shared = list2.OrderBy((FieldInfo f) => G.NeutralTypeName(f.DeclaringType) + "::" + G.NeutralFieldName(f), StringComparer.Ordinal).ToArray();
		Log.Info($"Colonies: {_perPlayer.Length} per-player fields, {_shared.Length} world value fields kept equal: " + string.Join(", ", _shared.Select((FieldInfo f) => G.ReadableFieldName("ZX.ZXLevelState", f.Name))));
	}

	/// <summary>The lockstep starts (after Ownership.Begin, both PCs): one state per player.</summary>
	public static void Begin(DXGame g)
	{
		On = false;
		_states = new object[0];
		ColonyParams.Reset();
		ColonyPower.Reset();
		byte[] carry = _carry;
		_carry = null;
		if (!Ownership.On)
		{
			return;
		}
		object obj = Hud.LevelStateCurrent.Invoke(null, null);
		if (obj == null)
		{
			Log.Warn("Colonies: no colony state - one shared colony");
			return;
		}
		try
		{
			Init(obj);
			List<DXEntity> source = Engine.Entities(g).Where((DXEntity e) => e != null && !e.Disposed && e.GetType().Name == "CommandCenter").ToList();
			int num = Math.Max(2, source.Select((DXEntity c) => Ownership.Of(c)).DefaultIfEmpty(0).Max() + 1);
			// mc37: a colony whose command center was destroyed has none after a reload: the carry still counts it
			if (carry != null && carry.Length >= 4)
			{
				num = Math.Max(num, BitConverter.ToInt32(carry, 0));
			}
			// teams: every colony a player plays here has a state (ColonyMap, the same on every PC)
			num = Math.Max(num, ColonyMap.Count);
			object[] array = new object[num];
			array[0] = obj;
			for (int i = 1; i < num; i++)
			{
				array[i] = MakeCopy(obj);
			}
			FieldInfo cc = G.F("ZX.ZXLevelState::commandCenter_0");
			FieldInfo ccCell = G.F("ZX.ZXLevelState::nullable_1");
			for (int j = 0; j < num; j++)
			{
				DXEntity dXEntity = source.Where((DXEntity c) => Ownership.Of(c) == j).OrderBy((DXEntity c) => c.ID).FirstOrDefault();
				if (dXEntity != null && cc != null && cc.FieldType.IsInstanceOfType(dXEntity))
				{
					cc.SetValue(array[j], dXEntity);
					ccCell?.SetValue(array[j], dXEntity.Cell);
					// mc36: where the infected head (DefaultCellInfectedDestiny): this colony's command center. Also after a
					// reload: state 0 is the game's own, whose destiny the game set at load to the first command center (any
					// player's), so every colony's wave walked to that one colony.
					G.F("ZX.ZXLevelState::point_0")?.SetValue(array[j], dXEntity.Cell);
				}
			}
			string text = "";
			if (carry != null)
			{
				text = ApplyCarry(carry, array);
			}
			_sharedLast = _shared.Select((FieldInfo f) => f.GetValue(obj)).ToArray();
			_states = array;
			RefreshCCs();
			On = true;
			Log.Info("Colonies: entities nobody owns (zombies, giants, mutants) face the nearest command center's colony; infected head for: " + string.Join(", ", Enumerable.Range(0, num).Select((int p) => $"player {p} {G.F("ZX.ZXLevelState::point_0")?.GetValue(array[p])}")));
			ColonyParams.Begin(array);
			ColonyPower.Begin(num);
			PointHudAtMyColony();
			Log.Info($"Colonies on: {num} colony states" + text + "; " + string.Join("; ", Enumerable.Range(0, num).Select((int p) => $"player {p}: " + Describe(array[p]))));
		}
		catch (Exception e)
		{
			Log.Error("Colonies: making the per-player colony states failed - one shared colony", e);
			On = false;
			_states = new object[0];
		}
	}

	/// <summary>
	/// mc18: the HUD's own command center field (Class54.commandCenter_0) - the build menu lists its commands, the
	/// "select command center" key and the camera use it - is set to this PC's player's command center. The HUD sets it
	/// at load to the first command center; reads from other classes go through the patched getter.
	/// </summary>
	private static void PointHudAtMyColony()
	{
		try
		{
			int num = Session.Instance?.MyColony ?? 0;
			object obj = G.M("Class54::smethod_1").Invoke(null, null);
			FieldInfo fieldInfo = G.F("Class54::commandCenter_0");
			if (_ccField == null)
			{
				_ccField = G.F("ZX.ZXLevelState::commandCenter_0");
			}
			if (obj == null || fieldInfo == null || !(_ccField.GetValue(StateOf(num)) is DXEntity dXEntity))
			{
				Log.Warn("Colonies: the HUD's command center couldn't be set");
				return;
			}
			fieldInfo.SetValue(obj, dXEntity);
			// mc41: the game selected its "first" command center as the level started (Class54: CurrentCommandCenter =
			// the first CC, then method_2(true) selects it) - on the PC whose colony that isn't, the other player's CC
			// stayed selected and the command panel showed its build menu. method_2(true) does what the game does when
			// the selection isn't the HUD's CC: clears the selection, closes any command category, selects our CC.
			try
			{
				G.M("Class54::method_2")?.Invoke(obj, new object[1] { true });
			}
			catch (Exception ex2)
			{
				Log.Warn("Colonies: selecting our command center: " + (ex2.InnerException ?? ex2).Message);
			}
			try
			{
				PropertyInfo property = obj.GetType().GetProperty("NewCameraCenter");
				object obj2 = dXEntity.SceneObject?.GetType().GetProperty("Center")?.GetValue(dXEntity.SceneObject);
				if (property != null && obj2 != null)
				{
					property.SetValue(obj, obj2);
				}
			}
			catch
			{
			}
			Log.Info($"Colonies: the HUD's command center is player {num}'s at ({dXEntity.CellX}, {dXEntity.CellY})");
		}
		catch (Exception ex)
		{
			Log.Warn("Colonies: setting the HUD's command center: " + (ex.InnerException ?? ex).Message);
		}
	}

	private static FieldInfo _hudCCField;

	/// <summary>mc24 diagnostics: a build order (captured here, or replayed) with what the game says about it on each
	/// selected entity - visible / possible, and the reason when not - and the HUD's command center at the time.</summary>
	public static void LogBuild(string what, object cmd, List<DXEntity> sel)
	{
		try
		{
			Type type = G.T("ZX.Commands.Build");
			if (cmd == null || type == null || !type.IsInstanceOfType(cmd))
			{
				return;
			}
			object obj = cmd.GetType().GetProperty("Entity")?.GetValue(cmd);
			MethodInfo methodInfo = G.M("ZX.Commands.ZXCommand::vmethod_17");
			MethodInfo methodInfo2 = G.M("ZX.Commands.ZXCommand::vmethod_18");
			FieldInfo fieldInfo = G.F("ZX.Commands.ZXCommand::string_1");
			List<string> list = new List<string>();
			foreach (DXEntity item in sel)
			{
				bool flag = (bool)methodInfo2.Invoke(cmd, new object[1] { item });
				bool flag2 = (bool)methodInfo.Invoke(cmd, new object[1] { item });
				list.Add($"{item.GetType().Name}#{item.ID:X} (player {Ownership.Of(item)}): visible {flag}, possible {flag2}" + (flag2 ? "" : (" - " + fieldInfo?.GetValue(cmd))));
			}
			object obj2 = G.M("Class54::smethod_1").Invoke(null, null);
			_hudCCField = _hudCCField ?? G.F("Class54::commandCenter_0");
			DXEntity dXEntity = ((obj2 == null) ? null : (_hudCCField.GetValue(obj2) as DXEntity));
			Log.Info($"Build {what}: {obj?.GetType().Name} acting {Ownership.Acting}, HUD's CC #{dXEntity?.ID:X} (player {Ownership.Of(dXEntity)}); " + string.Join("; ", list));
		}
		catch (Exception ex)
		{
			Log.Warn("Build log: " + (ex.InnerException ?? ex).Message);
		}
	}

	private static readonly object NoSwap = new object();

	/// <summary>mc23: sets the HUD's own command center field to player p's while their command runs; returns what to
	/// give back to <see cref="RestoreHudCC"/>.</summary>
	public static object SetHudCC(int p)
	{
		if (!On || p < 0)
		{
			return NoSwap;
		}
		try
		{
			object obj = G.M("Class54::smethod_1").Invoke(null, null);
			_hudCCField = _hudCCField ?? G.F("Class54::commandCenter_0");
			_ccField = _ccField ?? G.F("ZX.ZXLevelState::commandCenter_0");
			if (obj == null || _hudCCField == null || !(_ccField.GetValue(StateOf(p)) is DXEntity dXEntity))
			{
				return NoSwap;
			}
			object value = _hudCCField.GetValue(obj);
			_hudCCField.SetValue(obj, dXEntity);
			return value;
		}
		catch
		{
			return NoSwap;
		}
	}

	public static void RestoreHudCC(object saved)
	{
		if (saved == NoSwap)
		{
			return;
		}
		try
		{
			object obj = G.M("Class54::smethod_1").Invoke(null, null);
			if (obj != null)
			{
				_hudCCField.SetValue(obj, saved);
			}
		}
		catch
		{
		}
	}

	/// <summary>Player p's state (player 0's for an unknown player), or null when off.</summary>
	/// <summary>mc29: the player whose colony state this is (-1 if none).</summary>
	public static int IndexOf(object state)
	{
		object[] states = _states;
		for (int i = 0; i < states.Length; i++)
		{
			if (states[i] == state)
			{
				return i;
			}
		}
		return -1;
	}

	public static object StateOf(int p)
	{
		object[] states = _states;
		if (states.Length == 0)
		{
			return null;
		}
		return states[(p >= 0 && p < states.Length) ? p : 0];
	}

	/// <summary>A copy of the colony state: the world shared, the player's own collections fresh copies.</summary>
	private static object MakeCopy(object ls)
	{
		object obj = _clone.Invoke(ls, null);
		foreach (FieldInfo item in _perPlayer)
		{
			if (!item.FieldType.IsValueType)
			{
				object value = item.GetValue(ls);
				string text = DName(item);
				item.SetValue(obj, CopyCollection(value, text == "list_2" || text == "list_3" || text == "list_7", item.FieldType));
			}
		}
		// the dictionaries' locks
		foreach (string item2 in new string[2] { "dxsimpleLock_1", "dxsimpleLock_2" })
		{
			FieldInfo fieldInfo = G.F("ZX.ZXLevelState::" + item2);
			if (fieldInfo != null)
			{
				try
				{
					fieldInfo.SetValue(obj, Activator.CreateInstance(fieldInfo.FieldType, nonPublic: true));
				}
				catch
				{
				}
			}
		}
		return obj;
	}

	/// <summary>A copy of a list, dictionary or array of lists (empty when <paramref name="empty"/>); null stays null.</summary>
	private static object CopyCollection(object v, bool empty, Type declared)
	{
		if (v == null)
		{
			return null;
		}
		Type type = v.GetType();
		if (type.IsArray)
		{
			Array array = (Array)v;
			Array array2 = Array.CreateInstance(type.GetElementType(), array.Length);
			for (int i = 0; i < array.Length; i++)
			{
				object value = array.GetValue(i);
				array2.SetValue((value == null) ? null : CopyCollection(value, empty, type.GetElementType()), i);
			}
			return array2;
		}
		if (v is IDictionary dictionary)
		{
			IDictionary dictionary2 = (IDictionary)Activator.CreateInstance(type);
			if (!empty)
			{
				foreach (DictionaryEntry item in dictionary)
				{
					dictionary2[item.Key] = item.Value;
				}
			}
			return dictionary2;
		}
		if (v is IList list)
		{
			IList list2 = (IList)Activator.CreateInstance(type);
			if (!empty)
			{
				foreach (object item2 in list)
				{
					list2.Add(item2);
				}
			}
			return list2;
		}
		// an entity (the command center) or anything else: the same object
		return v;
	}

	/// <summary>Each colony's standing command center (null: none), as of the last refresh.</summary>
	private static DXEntity[] _ccs = new DXEntity[0];

	/// <summary>The player's standing command center (null when it has none or not multi-colony), as of the last tick.</summary>
	public static DXEntity StandingCC(int p)
	{
		DXEntity[] ccs = _ccs;
		if (On && p >= 0 && p < ccs.Length)
		{
			return ccs[p];
		}
		return null;
	}

	private static int _nearestLogged;

	/// <summary>
	/// mc36: each colony's standing command center, for <see cref="NearestPlayer"/> and <see cref="StandingCC"/>; 0.24.2:
	/// one that stood after the last refresh and doesn't now has fallen, which ends the game (<see cref="Fallen.AfterRefresh"/>).
	/// A colony stands while its player owns a command center that is neither infected nor gone. This is read from the
	/// entities and the owner table (sim state, the same on every PC), not from the colony state's command center
	/// field: a copied state starts with player 0's command center there and keeps it when the player has none of its
	/// own (after a reload, e.g. a resync, with their command center destroyed), and the game's getter fills an empty
	/// field with the first command center it finds - either way a fallen colony looked like it still stood.
	/// The first refresh of a session only takes the baseline: a save from before 0.24.2 may hold a colony that had fallen.
	/// </summary>
	private static void RefreshCCs()
	{
		int n = _states.Length;
		DXEntity[] array = new DXEntity[n];
		Type type = Fallen.CommandCenterType;
		DXGame current = DXGame.Current;
		if (type != null && current != null)
		{
			foreach (DXEntity item in current.EntitiesOfType(type))
			{
				if (item != null && !item.Disposed && !Fallen.IsInfected(item))
				{
					int num = Ownership.Of(item);
					// the lowest id if a player has several (the set's order isn't the same on every PC)
					if (num >= 0 && num < n && (array[num] == null || item.ID < array[num].ID))
					{
						array[num] = item;
					}
				}
			}
		}
		DXEntity[] last = _ccs;
		_ccs = array;
		List<int> fell = null;
		if (last.Length == n)
		{
			for (int i = 0; i < n; i++)
			{
				if (last[i] != null && array[i] == null)
				{
					(fell ?? (fell = new List<int>())).Add(i);
				}
			}
		}
		if (On && n > 0)
		{
			Fallen.AfterRefresh(fell);
		}
	}

	/// <summary>mc36: the player whose command center is nearest to an entity (-1: none standing).</summary>
	public static int NearestPlayer(DXEntity e)
	{
		DXEntity[] ccs = _ccs;
		int result = -1;
		float num = float.MaxValue;
		System.Drawing.PointF position = e.Position;
		for (int i = 0; i < ccs.Length; i++)
		{
			DXEntity dXEntity = ccs[i];
			if (dXEntity != null && !dXEntity.Disposed)
			{
				System.Drawing.PointF position2 = dXEntity.Position;
				float num2 = position2.X - position.X;
				float num3 = position2.Y - position.Y;
				float num4 = num2 * num2 + num3 * num3;
				if (num4 < num)
				{
					num = num4;
					result = i;
				}
			}
		}
		return result;
	}

	/// <summary>After every tick (every PC): the command centers refreshed, and the world's value fields made equal again (a change on either side wins).</summary>
	public static void AfterTick()
	{
		if (!On)
		{
			return;
		}
		RefreshCCs();
		object[] states = _states;
		for (int i = 0; i < _shared.Length; i++)
		{
			FieldInfo fieldInfo = _shared[i];
			object obj = _sharedLast[i];
			object obj2 = fieldInfo.GetValue(states[0]);
			object obj3 = obj2;
			if (object.Equals(obj2, obj))
			{
				for (int j = 1; j < states.Length; j++)
				{
					object value = fieldInfo.GetValue(states[j]);
					if (!object.Equals(value, obj))
					{
						obj3 = value;
						break;
					}
				}
			}
			for (int k = 0; k < states.Length; k++)
			{
				if (!object.Equals(fieldInfo.GetValue(states[k]), obj3))
				{
					fieldInfo.SetValue(states[k], obj3);
				}
			}
			_sharedLast[i] = obj3;
		}
	}

	private static FieldInfo _teamField;

	private static Action<object, int> _setTeam;

	private static Func<object, int> _getTeam;

	/// <summary>
	/// mc16: before player p's colony stats are worked out (method_53 counts every entity whose team is Player; its
	/// "catch when" filters keep Harmony from rewriting it), the other players' entities are set to team None (3) and
	/// back afterwards (<see cref="ShowOthers"/>). The recompute runs on the tick thread before a tick, where nothing
	/// else updates entities. Returns the entities changed.
	/// </summary>
	public static List<DXEntity> HideOthers(int p)
	{
		List<DXEntity> list = new List<DXEntity>();
		if (!On)
		{
			return list;
		}
		if (_setTeam == null)
		{
			_teamField = G.F("ZX.Entities.ZXEntity::zxteamType_0");
			System.Linq.Expressions.ParameterExpression o = System.Linq.Expressions.Expression.Parameter(typeof(object), "o");
			System.Linq.Expressions.ParameterExpression v = System.Linq.Expressions.Expression.Parameter(typeof(int), "v");
			System.Linq.Expressions.MemberExpression fld = System.Linq.Expressions.Expression.Field(System.Linq.Expressions.Expression.Convert(o, _teamField.DeclaringType), _teamField);
			_setTeam = System.Linq.Expressions.Expression.Lambda<Action<object, int>>(System.Linq.Expressions.Expression.Assign(fld, System.Linq.Expressions.Expression.Convert(v, _teamField.FieldType)), new System.Linq.Expressions.ParameterExpression[2] { o, v }).Compile();
			_getTeam = System.Linq.Expressions.Expression.Lambda<Func<object, int>>(System.Linq.Expressions.Expression.Convert(fld, typeof(int)), new System.Linq.Expressions.ParameterExpression[1] { o }).Compile();
		}
		DXGame current = DXGame.Current;
		foreach (KeyValuePair<ulong, byte> entry in Ownership.Entries)
		{
			if (entry.Value == p)
			{
				continue;
			}
			DXEntity entityByID = current.GetEntityByID(entry.Key);
			if (entityByID != null && !entityByID.Disposed && _teamField.DeclaringType.IsInstanceOfType(entityByID) && _getTeam(entityByID) == 0)
			{
				_setTeam(entityByID, 3);
				list.Add(entityByID);
			}
		}
		return list;
	}

	public static void ShowOthers(List<DXEntity> hidden)
	{
		foreach (DXEntity item in hidden)
		{
			_setTeam(item, 0);
		}
	}

	/// <summary>The players' colony numbers for the checksum (player 0's are in the checksum's globals already).</summary>
	public static ulong ExtraHash()
	{
		if (!On)
		{
			return 0uL;
		}
		ulong num = 1469598103934665603uL ^ ColonyParams.Hash();
		object[] states = _states;
		// mc21: research (one-off commands finished), bonus templates and mayors, every player's (these are
		// collections, so the checksum's globals never saw them: a client granted every technology still matched)
		for (int j = 0; j < states.Length; j++)
		{
			foreach (FieldInfo item2 in _perPlayer)
			{
				string text = DName(item2);
				if (text == "dictionary_2" || text == "dictionary_3" || text == "list_5")
				{
					num = (num ^ CollectionHash(item2.GetValue(states[j]))) * 1099511628211L;
				}
			}
		}
		// the other players' colony values; not the wall-clock bookkeeping (TotalTimePausedSeconds: added to by the PC
		// whose player pauses, so a client's pause changed its colony's copy on that PC only)
		HashSet<string> wallClock = Checksum.WallClockFields(_lsType);
		for (int i = 1; i < states.Length; i++)
		{
			foreach (FieldInfo item in _perPlayer)
			{
				if (item.FieldType.IsValueType && !wallClock.Contains(item.Name))
				{
					num = (num ^ (ulong)ValueBits(item.GetValue(states[i]))) * 1099511628211L;
				}
			}
		}
		return num;
	}

	/// <summary>An order-free hash of a dictionary's entries or a list's length.</summary>
	private static ulong CollectionHash(object v)
	{
		if (v is IDictionary dictionary)
		{
			ulong num = (ulong)dictionary.Count;
			foreach (DictionaryEntry item in dictionary)
			{
				ulong num2 = (ulong)ValueBits(item.Key) * 0x9E3779B97F4A7C15uL + (ulong)ValueBits(item.Value);
				num += num2 ^ (num2 >> 31);
			}
			return num;
		}
		if (v is IList list)
		{
			return (ulong)(list.Count + 1);
		}
		return 0uL;
	}

	private static long ValueBits(object v)
	{
		if (v == null)
		{
			return 0L;
		}
		if (v is float value)
		{
			return BitConverter.ToInt32(BitConverter.GetBytes(value), 0);
		}
		if (v is double value2)
		{
			return BitConverter.DoubleToInt64Bits(value2);
		}
		if (v is bool flag)
		{
			return flag ? 1 : 0;
		}
		if (v is System.Drawing.Point point)
		{
			return ((long)point.X << 32) ^ (uint)point.Y;
		}
		try
		{
			return Convert.ToInt64(v);
		}
		catch
		{
			return v.GetHashCode();
		}
	}

	private static string Describe(object ls)
	{
		try
		{
			Type type = ls.GetType();
			return string.Join(" ", new string[6] { "Wood", "Stone", "Iron", "Oil", "Gold", "MaxColonists" }.Select((string n) => n + " " + type.GetProperty(n)?.GetValue(ls)));
		}
		catch
		{
			return "?";
		}
	}

	/// <summary>Before the session's save: the other players' own values, to carry over the reload.</summary>
	public static void SnapshotForSave()
	{
		_carry = null;
		if (_states.Length < 2 || !Ownership.On)
		{
			return;
		}
		try
		{
			using MemoryStream memoryStream = new MemoryStream();
			using (BinaryWriter binaryWriter = new BinaryWriter(memoryStream))
			{
				binaryWriter.Write(_states.Length);
				for (int i = 1; i < _states.Length; i++)
				{
					binaryWriter.Write(_perPlayer.Length);
					foreach (FieldInfo item in _perPlayer)
					{
						string text = DName(item);
						binaryWriter.Write(text);
						if (text == "commandCenter_0" || text == "list_2" || text == "list_3" || text == "list_7")
						{
							binaryWriter.Write((byte)0);
							continue;
						}
						byte[] array = Ser(item.FieldType, item.GetValue(_states[i]));
						if (array == null)
						{
							binaryWriter.Write((byte)0);
							Log.Warn("Colonies: " + text + " (" + item.FieldType.Name + ") can't be carried over");
							continue;
						}
						binaryWriter.Write((byte)1);
						binaryWriter.Write(array.Length);
						binaryWriter.Write(array);
					}
				}
			}
			_carry = memoryStream.ToArray();
			Log.Info($"Colonies: player 1's colony state kept for the reload ({_carry.Length} bytes; {Describe(_states[1])})");
		}
		catch (Exception e)
		{
			Log.Error("Colonies: keeping the colony states failed", e);
			_carry = null;
		}
	}

	/// <summary>At the end of start.bin (after the owners).</summary>
	public static void Write(BinaryWriter w)
	{
		w.Write(0x314C4F43);
		byte[] array = _carry ?? new byte[0];
		w.Write(array.Length);
		w.Write(array);
	}

	public static void Read(BinaryReader r)
	{
		_carry = null;
		Stream baseStream = r.BaseStream;
		if (baseStream.Length - baseStream.Position < 8 || r.ReadInt32() != 0x314C4F43)
		{
			return;
		}
		int num = r.ReadInt32();
		if (num > 0)
		{
			_carry = r.ReadBlock(num);
			Log.Info($"Colonies: colony states received with the start state ({num} bytes)");
		}
	}

	/// <summary>The carried states of the save's colonies 1, 2, ... into <paramref name="states"/>.</summary>
	private static string ApplyCarry(byte[] carry, object[] states)
	{
		int num = 0;
		using (BinaryReader binaryReader = new BinaryReader(new MemoryStream(carry)))
		{
			int num2 = binaryReader.ReadInt32();
			Dictionary<string, FieldInfo> dictionary = _perPlayer.ToDictionary((FieldInfo f) => DName(f));
			for (int i = 1; i < num2; i++)
			{
				int num3 = binaryReader.ReadInt32();
				for (int j = 0; j < num3; j++)
				{
					string key = binaryReader.ReadString();
					if (binaryReader.ReadByte() == 0)
					{
						continue;
					}
					byte[] b = binaryReader.ReadBytes(binaryReader.ReadInt32());
					if (i < states.Length && dictionary.TryGetValue(key, out var value))
					{
						value.SetValue(states[i], Deser(value.FieldType, b));
						num++;
					}
				}
			}
		}
		return $", {num} carried values applied";
	}

	// A small serializer for the colony state's own fields: primitives, enums, strings, nullable and plain structs,
	// lists and dictionaries of those. Returns null for anything else.
	private static byte[] Ser(Type t, object v)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter w = new BinaryWriter(memoryStream);
		if (!SerValue(w, t, v, 0))
		{
			return null;
		}
		w.Flush();
		return memoryStream.ToArray();
	}

	private static bool SerValue(BinaryWriter w, Type t, object v, int depth)
	{
		if (depth > 4)
		{
			return false;
		}
		if (t == typeof(string))
		{
			w.Write(v != null);
			if (v != null)
			{
				w.Write((string)v);
			}
			return true;
		}
		if (t.IsPrimitive || t.IsEnum || (t.IsValueType && StateSync.IsPlain(t)))
		{
			StateSync.WriteValue(w, t, v);
			return true;
		}
		if (t.IsValueType)
		{
			foreach (FieldInfo item in StructFieldsOf(t))
			{
				if (!SerValue(w, item.FieldType, item.GetValue(v), depth + 1))
				{
					return false;
				}
			}
			return true;
		}
		if (v == null)
		{
			w.Write(-1);
			return true;
		}
		if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<, >))
		{
			Type[] genericArguments = t.GetGenericArguments();
			IDictionary dictionary = (IDictionary)v;
			w.Write(dictionary.Count);
			foreach (DictionaryEntry item2 in dictionary)
			{
				if (!SerValue(w, genericArguments[0], item2.Key, depth + 1) || !SerValue(w, genericArguments[1], item2.Value, depth + 1))
				{
					return false;
				}
			}
			return true;
		}
		if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
		{
			Type t2 = t.GetGenericArguments()[0];
			IList list = (IList)v;
			w.Write(list.Count);
			foreach (object item3 in list)
			{
				if (!SerValue(w, t2, item3, depth + 1))
				{
					return false;
				}
			}
			return true;
		}
		return false;
	}

	private static object Deser(Type t, byte[] b)
	{
		using BinaryReader r = new BinaryReader(new MemoryStream(b));
		return DeserValue(r, t, 0);
	}

	private static object DeserValue(BinaryReader r, Type t, int depth)
	{
		if (t == typeof(string))
		{
			if (!r.ReadBoolean())
			{
				return null;
			}
			return r.ReadString();
		}
		if (t.IsPrimitive || t.IsEnum || (t.IsValueType && StateSync.IsPlain(t)))
		{
			return StateSync.ReadValue(r, t);
		}
		if (t.IsValueType)
		{
			object obj = Activator.CreateInstance(t);
			foreach (FieldInfo item in StructFieldsOf(t))
			{
				item.SetValue(obj, DeserValue(r, item.FieldType, depth + 1));
			}
			return obj;
		}
		int num = r.ReadInt32();
		if (num < 0)
		{
			return null;
		}
		if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<, >))
		{
			Type[] genericArguments = t.GetGenericArguments();
			IDictionary dictionary = (IDictionary)Activator.CreateInstance(t);
			for (int i = 0; i < num; i++)
			{
				object key = DeserValue(r, genericArguments[0], depth + 1);
				dictionary[key] = DeserValue(r, genericArguments[1], depth + 1);
			}
			return dictionary;
		}
		Type t2 = t.GetGenericArguments()[0];
		IList list = (IList)Activator.CreateInstance(t);
		for (int j = 0; j < num; j++)
		{
			list.Add(DeserValue(r, t2, depth + 1));
		}
		return list;
	}

	private static FieldInfo[] StructFieldsOf(Type t)
	{
		return (from f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
			orderby f.MetadataToken
			select f).ToArray();
	}

	/// <summary>Repairs: player p's per-player value fields as name/value text (to compare and correct).</summary>
	public static IEnumerable<(string name, object value, FieldInfo f)> PlayerValues(int p)
	{
		object ls = StateOf(p);
		if (ls == null)
		{
			yield break;
		}
		foreach (FieldInfo item in _perPlayer)
		{
			if (item.FieldType.IsValueType)
			{
				yield return (DName(item), item.GetValue(ls), item);
			}
		}
	}

	/// <summary>The session ends or a new game starts.</summary>
	public static void Reset()
	{
		On = false;
		_states = new object[0];
		_carry = null;
		_ccs = new DXEntity[0];
	}
}
