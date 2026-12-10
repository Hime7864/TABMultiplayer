using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// mc29 (step 2b): per-player game parameters. The game keeps one set of parameter objects (ZXDefaultParams: one
/// ZXEntityDefaultParams per entity type, one ZXCommandDefaultParams per command) and a mayor's percentage bonuses
/// change them in place (ZXDefaultParams.smethod_6), so one player's mayor changed both colonies.
///
/// With colonies on, every player above 0 gets a copy of the whole set; player 0 keeps the game's own. The copies
/// are made at Begin from the defaults plus every mod applied so far except player 0's mayors', then that player's
/// own mayors (so a resync gives the same sets). Then:
/// - a mod (smethod_6) goes to one player's set: the player whose colony state ZXMayor.method_1 was given, or the
///   acting player; with nobody (a level script in the simulation) to every player's. While it runs, the game's
///   set and applied-mod list are swapped for that player's, and its refresh of existing entities (life, building
///   supply) only reaches that player's entities;
/// - an entity's parameter field points at its owner's copy (mc31: set at Begin, at init and on an owner change,
///   so ZXEntity.method_22 stays a plain field read); a command's (ZXCommand.method_15) and the type lookups
///   (Class39.method_0 / method_1 / method_4: costs in the build menu) answer with the acting player's copy, player
///   0's in the simulation with nobody acting, this PC's player outside it.
/// These getters are patched early (before the game runs), like the colony state accessor, so callers don't keep
/// inlined copies.
/// </summary>
public static class ColonyParams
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

	/// <summary>Per player: game object -> that player's copy (null for player 0).</summary>
	private static Dictionary<object, object>[] _map = new Dictionary<object, object>[0];

	/// <summary>Per player: the parameter list (List&lt;ZXDefaultParams&gt;) and applied-mod set (HashSet&lt;ZXParameterModificator&gt;).</summary>
	private static object[] _lists = new object[0];

	private static object[] _applied = new object[0];

	private static volatile bool _ready;

	private static FieldInfo _listField;

	private static FieldInfo _appliedField;

	private static MethodInfo _apply;

	private static MethodInfo _resetToDefaults;

	private static MethodInfo _clone;

	private static MethodInfo _entitiesOfType;

	private static MethodInfo _entitiesOfTypeT;

	/// <summary>The player a mod being applied is for (-1 = not set; -2 = forced by the all-players loop).</summary>
	[ThreadStatic]
	private static int _for;

	[ThreadStatic]
	private static bool _forSet;

	/// <summary>Inside smethod_6: whose entities its refresh reaches (-1 = everyone's).</summary>
	[ThreadStatic]
	private static int _pass;

	[ThreadStatic]
	private static bool _inApply;

	[ThreadStatic]
	private static bool _forced;

	private static int _applies;

	private static int _errors;

	public static bool Ready => _ready;

	public static void InstallEarly(Harmony h)
	{
		try
		{
			Type zxdp = G.T("ZX.ZXDefaultParams");
			_listField = G.F("ZX.ZXDefaultParams::list_0");
			_appliedField = G.F("ZX.ZXDefaultParams::hashSet_0");
			_apply = G.M("ZX.ZXDefaultParams::smethod_6");
			_resetToDefaults = G.M("ZX.ZXDefaultParams::method_0");
			_clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic);
			_entitiesOfType = AccessTools.Method(typeof(DXGame), "EntitiesOfType", new Type[1] { typeof(Type) });
			_entitiesOfTypeT = typeof(DXGame).GetMethods().First((MethodInfo m) => m.Name == "EntitiesOfType" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
			if (zxdp == null || _listField == null || _appliedField == null || _apply == null || _resetToDefaults == null)
			{
				Log.Error("Colony parameters: the game's parameter set wasn't found - parameters stay shared");
				return;
			}
			_entityParams = G.F("ZX.Entities.ZXEntity::zxentityDefaultParams_0");
			h.Patch(G.M("ZX.Entities.ZXEntity::method_26"), null, new HarmonyMethod(typeof(ColonyParams), "Init_Postfix"));
			h.Patch(G.M("ZX.Commands.ZXCommand::method_15"), null, new HarmonyMethod(typeof(ColonyParams), "Acting_Postfix"));
			foreach (string item in new string[3] { "Class39::method_0", "Class39::method_1", "Class39::method_4" })
			{
				MethodInfo methodInfo = G.M(item);
				if (methodInfo != null)
				{
					h.Patch(methodInfo, null, new HarmonyMethod(typeof(ColonyParams), "Acting_Postfix"));
				}
			}
			h.Patch(_apply, new HarmonyMethod(typeof(ColonyParams), "Apply_Prefix"), null, new HarmonyMethod(typeof(ColonyParams), "Apply_Transpiler"), new HarmonyMethod(typeof(ColonyParams), "Apply_Finalizer"));
			h.Patch(G.M("ZX.ZXMayor::method_1"), new HarmonyMethod(typeof(ColonyParams), "Mayor_Prefix"), null, null, new HarmonyMethod(typeof(ColonyParams), "Mayor_Finalizer"));
			Log.Info("Colony parameters: the game's parameter readers and mod application patched (per-player parameters with colonies on)");
		}
		catch (Exception e)
		{
			Log.Error("Colony parameters: patching failed - parameters stay shared", e);
		}
	}

	public static void Reset()
	{
		_ready = false;
		_map = new Dictionary<object, object>[0];
		_lists = new object[0];
		_applied = new object[0];
		_orig = new Dictionary<object, object>(RefEq.I);
	}

	/// <summary>
	/// Colonies.Begin, once the colony states (and any carry) are in place: each player's copy of the set.
	/// <paramref name="own"/>: the player whose mayors the game applied to its own set at the load - the save's player 0,
	/// who may sit at another seat now (ColonySaves); player 0's set is then made again with player 0's own mayors.
	/// </summary>
	public static void Begin(object[] states, int own = 0)
	{
		Reset();
		if (_apply == null || states.Length < 2)
		{
			return;
		}
		try
		{
			IList list = (IList)_listField.GetValue(null);
			object obj = _appliedField.GetValue(null);
			// Every mod applied so far, in order, without the save's player 0's mayors' (the game applied those at load or when chosen).
			HashSet<object> hashSet = new HashSet<object>(MayorMods(states[(own > 0 && own < states.Length) ? own : 0]), RefEq.I);
			List<object> list2 = ((IEnumerable)obj).Cast<object>().Where((object m) => !hashSet.Contains(m)).ToList();
			int num = states.Length;
			Dictionary<object, object>[] array = new Dictionary<object, object>[num];
			object[] array2 = new object[num];
			object[] array3 = new object[num];
			Dictionary<object, object> dictionary2 = new Dictionary<object, object>(RefEq.I);
			array2[0] = list;
			array3[0] = obj;
			for (int i = 1; i < num; i++)
			{
				IList list3 = (IList)Activator.CreateInstance(_listField.FieldType);
				Dictionary<object, object> dictionary = new Dictionary<object, object>(RefEq.I);
				foreach (object item in list)
				{
					object obj2 = _clone.Invoke(item, null);
					_resetToDefaults.Invoke(obj2, null);
					list3.Add(obj2);
					dictionary[item] = obj2;
					dictionary2[obj2] = item;
				}
				array[i] = dictionary;
				array2[i] = list3;
				array3[i] = Activator.CreateInstance(_appliedField.FieldType);
			}
			_map = array;
			_lists = array2;
			_applied = array3;
			_orig = dictionary2;
			_ready = true;
			BindAll(DXGame.Current);
			int num2 = 0;
			for (int j = 1; j < num; j++)
			{
				foreach (object item2 in list2)
				{
					ApplyFor(j, item2);
				}
				List<object> list4 = MayorMods(states[j]).ToList();
				foreach (object item3 in list4)
				{
					ApplyFor(j, item3);
				}
				num2 += list4.Count;
			}
			if (own > 0 && own < num)
			{
				// the game's own set has the mayors of the colony now at seat `own` (applied to it above): player 0's is
				// made again from the defaults, as the copies are
				foreach (object item4 in list)
				{
					_resetToDefaults.Invoke(item4, null);
				}
				obj.GetType().GetMethod("Clear").Invoke(obj, null);
				List<object> list5 = MayorMods(states[0]).ToList();
				foreach (object item5 in list2.Concat(list5))
				{
					ApplyFor(0, item5);
				}
				Log.Info($"Colony parameters: the save's player 0's colony is player {own}'s now - player 0's parameters made again with its own {list5.Count} mayor mod(s)");
			}
			_ready = true;
			Log.Info($"Colony parameters: {num - 1} more parameter set(s) of {list.Count} entries; {list2.Count} level mod(s) each, {hashSet.Count} of the game's own mayor mods kept to player {Math.Max(0, own)}, {num2} other players' mayor mods applied to theirs");
		}
		catch (Exception e)
		{
			Reset();
			Log.Error("Colony parameters: making the per-player sets failed - parameters stay shared", e);
		}
	}

	private static IEnumerable<object> MayorMods(object state)
	{
		List<object> list = new List<object>();
		if (state == null)
		{
			return list;
		}
		if (!(state.GetType().GetProperty("Mayors")?.GetValue(state) is IEnumerable enumerable))
		{
			return list;
		}
		foreach (object item in enumerable)
		{
			if (item?.GetType().GetProperty("Mods")?.GetValue(item) is IEnumerable enumerable2)
			{
				list.AddRange(enumerable2.Cast<object>());
			}
		}
		return list;
	}

	/// <summary>Runs the game's smethod_6 for one player's set (from Begin, or the all-players loop). It runs as that
	/// player: from Begin it is outside the simulation, where the colony state and the parameter rule would otherwise
	/// answer with this PC's player (host 0, client 1) while the game refreshes its shared command objects.</summary>
	private static void ApplyFor(int p, object mod)
	{
		bool forced = _forced;
		int @for = _for;
		bool forSet = _forSet;
		_forced = true;
		_for = p;
		_forSet = true;
		int saved = Ownership.Enter(p);
		try
		{
			_apply.Invoke(null, new object[1] { mod });
		}
		finally
		{
			Ownership.Restore(saved);
			_forced = forced;
			_for = @for;
			_forSet = forSet;
		}
	}

	private static int ActingRule()
	{
		int acting = Ownership.Acting;
		if (acting >= 0)
		{
			return acting;
		}
		if (SimContext.InSim)
		{
			return 0;
		}
		return Session.Instance?.Me ?? 0;
	}

	private static void Swap(ref object __result, int p)
	{
		if (p <= 0)
		{
			return;
		}
		Dictionary<object, object>[] map = _map;
		if (p < map.Length && __result != null && map[p].TryGetValue(__result, out var value))
		{
			__result = value;
		}
	}

	private static FieldInfo _entityParams;

	/// <summary>Every player's copy -> the game's own object.</summary>
	private static Dictionary<object, object> _orig = new Dictionary<object, object>(RefEq.I);

	private static long _rebound;

	/// <summary>
	/// mc31: an entity's parameter field points at its owner's copy (the game's own object for player 0 and for
	/// entities nobody owns, zombies included), so ZXEntity.method_22 - read many times per entity per tick - stays the
	/// plain field read it is in the game. Set at Begin, at init (ZXEntity.method_26, also on a pooled entity's reuse)
	/// and when an owner is set or changes (Ownership.Set).
	/// </summary>
	private static void Bind(DXEntity e, int p)
	{
		if (_entityParams == null || e == null || e.Disposed || !_entityParams.DeclaringType.IsInstanceOfType(e))
		{
			return;
		}
		object value = _entityParams.GetValue(e);
		if (value == null)
		{
			return;
		}
		if (_orig.TryGetValue(value, out var value2))
		{
			value = value2;
		}
		object obj = value;
		Dictionary<object, object>[] map = _map;
		if (p >= 1 && p < map.Length && map[p].TryGetValue(value, out var value3))
		{
			obj = value3;
		}
		if (obj != _entityParams.GetValue(e))
		{
			_entityParams.SetValue(e, obj);
			System.Threading.Interlocked.Increment(ref _rebound);
		}
	}

	/// <summary>ZXEntity.method_26 (init: the parameters from the type): the owner's copy - the acting player's if the
	/// owner isn't recorded yet (the same player Ownership.Created gives it).</summary>
	private static void Init_Postfix(object __instance)
	{
		if (!_ready || !Colonies.On || !(__instance is DXEntity dXEntity))
		{
			return;
		}
		int num = Ownership.Of(dXEntity);
		if (num < 0)
		{
			num = Ownership.Acting;
		}
		Bind(dXEntity, num);
	}

	/// <summary>Ownership.Set: an owner set or changed.</summary>
	public static void OwnerChanged(ulong id, int player)
	{
		if (!_ready || !Colonies.On)
		{
			return;
		}
		try
		{
			Bind(DXGame.Current?.GetEntityByID(id), player);
		}
		catch
		{
		}
	}

	private static void BindAll(DXGame g)
	{
		int num = 0;
		foreach (DXEntity item in Engine.Entities(g))
		{
			int num2 = Ownership.Of(item);
			Bind(item, num2);
			if (num2 >= 1)
			{
				num++;
			}
		}
		Log.Info($"Colony parameters: {num} entities of other players than player 0 point at their owner's parameters");
	}

	private static void Acting_Postfix(ref object __result)
	{
		if (_ready && Colonies.On)
		{
			Swap(ref __result, ActingRule());
		}
	}

	/// <summary>ZXMayor.method_1(state): the mods it applies are for that state's player.</summary>
	private static void Mayor_Prefix(object __0, out int __state)
	{
		__state = _forSet ? _for : (-1);
		if (_ready && Colonies.On)
		{
			int num = Colonies.IndexOf(__0);
			if (num >= 0)
			{
				_for = num;
				_forSet = true;
			}
		}
	}

	private static Exception Mayor_Finalizer(Exception __exception, int __state)
	{
		_for = __state;
		_forSet = __state >= 0;
		return __exception;
	}

	private struct Saved
	{
		public bool Swapped;

		public object List;

		public object Applied;

		public int Pass;

		public bool InApply;
	}

	private static bool Apply_Prefix(object __0, out Saved __state)
	{
		__state = new Saved
		{
			Pass = _pass,
			InApply = _inApply
		};
		if (_forced)
		{
			// Begin or the all-players loop: this player's set.
			Enter(_for, ref __state);
			return true;
		}
		if (!_ready || !Colonies.On)
		{
			return true;
		}
		int num = (_forSet ? _for : Ownership.Acting);
		if (num < 0 && !SimContext.InSim)
		{
			// Outside the simulation with nobody acting (not expected in a game): every player's, as below.
			num = -1;
		}
		if (num >= 0)
		{
			Enter(num, ref __state);
			return true;
		}
		// Nobody's (a level script in the simulation): every player's set; player 0's by the call itself.
		for (int i = 1; i < _lists.Length; i++)
		{
			try
			{
				ApplyFor(i, __0);
			}
			catch (Exception ex)
			{
				if (_errors++ < 5)
				{
					Log.Warn($"Colony parameters: a mod for player {i}: " + (ex.InnerException ?? ex).Message);
				}
			}
		}
		Enter(0, ref __state);
		return true;
	}

	private static void Enter(int p, ref Saved s)
	{
		if (p < 0 || p >= _lists.Length)
		{
			return;
		}
		s.Swapped = true;
		s.List = _listField.GetValue(null);
		s.Applied = _appliedField.GetValue(null);
		_listField.SetValue(null, _lists[p]);
		_appliedField.SetValue(null, _applied[p]);
		_pass = p;
		_inApply = true;
		if (p > 0 && !_forced && _applies++ < 40)
		{
			Log.Info($"Colony parameters: a mod applied to player {p}'s parameters only");
		}
	}

	private static Exception Apply_Finalizer(Exception __exception, Saved __state)
	{
		if (__state.Swapped)
		{
			_listField.SetValue(null, __state.List);
			_appliedField.SetValue(null, __state.Applied);
		}
		_pass = __state.Pass;
		_inApply = __state.InApply;
		return __exception;
	}

	/// <summary>smethod_6's refresh of existing entities goes through <see cref="PassEntities"/> / <see cref="PassEntitiesT{T}"/>.</summary>
	private static IEnumerable<CodeInstruction> Apply_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo passEntities = AccessTools.Method(typeof(ColonyParams), "PassEntities");
		MethodInfo passEntitiesT = AccessTools.Method(typeof(ColonyParams), "PassEntitiesT");
		int n = 0;
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.operand is MethodInfo methodInfo)
			{
				if (methodInfo == _entitiesOfType)
				{
					instruction.opcode = OpCodes.Call;
					instruction.operand = passEntities;
					n++;
				}
				else if (methodInfo.IsGenericMethod && methodInfo.GetGenericMethodDefinition() == _entitiesOfTypeT)
				{
					instruction.opcode = OpCodes.Call;
					instruction.operand = passEntitiesT.MakeGenericMethod(methodInfo.GetGenericArguments());
					n++;
				}
			}
			yield return instruction;
		}
		_transpiled = n;
	}

	private static int _transpiled;

	private static bool InPass(DXEntity e)
	{
		int pass = _pass;
		if (!_inApply || pass < 0 || !_ready)
		{
			return true;
		}
		int num = Ownership.Of(e);
		if (pass != 0)
		{
			return num == pass;
		}
		return num <= 0;
	}

	public static IEnumerable<DXEntity> PassEntities(DXGame g, Type t)
	{
		IEnumerable<DXEntity> enumerable = g.EntitiesOfType(t);
		if (!_inApply || !_ready)
		{
			return enumerable;
		}
		return enumerable.Where(InPass).ToList();
	}

	public static IEnumerable<T> PassEntitiesT<T>(DXGame g) where T : DXEntity
	{
		IEnumerable<T> enumerable = g.EntitiesOfType<T>();
		if (!_inApply || !_ready)
		{
			return enumerable;
		}
		return enumerable.Where((T e) => InPass(e)).ToList();
	}

	/// <summary>mc35: every parameter object of the players above 0 (for quick start's build / research times).</summary>
	public static List<object> OtherPlayersParams()
	{
		List<object> list = new List<object>();
		if (!_ready)
		{
			return list;
		}
		object[] lists = _lists;
		for (int i = 1; i < lists.Length; i++)
		{
			if (lists[i] is IEnumerable enumerable)
			{
				list.AddRange(enumerable.Cast<object>());
			}
		}
		return list;
	}

	/// <summary>mc35: the copies of one of the game's parameter objects, one per player above 0.</summary>
	public static List<object> CopiesOf(object game)
	{
		List<object> list = new List<object>();
		if (!_ready || game == null)
		{
			return list;
		}
		Dictionary<object, object>[] map = _map;
		for (int i = 1; i < map.Length; i++)
		{
			if (map[i] != null && map[i].TryGetValue(game, out var value))
			{
				list.Add(value);
			}
		}
		return list;
	}

	/// <summary>For the checksum: how many mods each player's set has had.</summary>
	public static ulong Hash()
	{
		if (!_ready)
		{
			return 0uL;
		}
		ulong num = 7uL;
		object[] applied = _applied;
		for (int i = 0; i < applied.Length; i++)
		{
			int num2 = ((IEnumerable)applied[i])?.Cast<object>().Count() ?? 0;
			num = (num ^ (ulong)(num2 + i * 1000)) * 1099511628211L;
		}
		return num;
	}

	public static string Describe()
	{
		if (!_ready)
		{
			return "off";
		}
		return string.Join(", ", _applied.Select((object a, int i) => $"player {i}: {((IEnumerable)a).Cast<object>().Count()} mods"));
	}
}
