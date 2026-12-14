using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// Multi-colony waves: every colony gets a horde of its own from every wave, coming at that colony, with its own
/// horde icon on the minimap.
/// <para>A wave (ZXLevelEvent.method_10) hands its generators (N, S, E, W at the map's edges) one generation request
/// per zombie type; each generator (CUnitGenerator.method_0) makes the request's zombies over the next frames with
/// AttackCommandCenter set, and such a zombie walks to ZXLevelState.DefaultCellInfectedDestiny of the colony state the
/// accessor answers with. For a zombie nobody owns that was the nearest command center's colony (mc36,
/// <see cref="Ownership.EnterEntity"/>), so a wave from one side of the map went whole to the colony on that side.</para>
/// <para>With two or more standing colonies, the first standing colony keeps the game's requests and every other
/// standing colony gets a copy of each (the same zombies, a new event id): one horde per command center, each the
/// game's full size, as every colony would meet alone. A copy's event id gets a horde icon of its own (the game's
/// ZXMiniMapIndicatorInfectedSwarn follows the zombies of its request's event id), so the minimap shows one icon per
/// colony instead of one icon midway between them. Every zombie of a request goes to that request's colony and faces
/// it in all its updates (<see cref="TargetOf"/>); if that colony falls, the nearest standing one again. Requests
/// the waves didn't make (a script's generation) are shared round-robin over the standing players.</para>
/// <para>Each colony's horde is moved, as it is made (before it enters the scene), to a spot on the wave's side of its
/// own colony (<see cref="WaveSpawn"/>), worked out when the wave fires.</para>
/// <para>The game's generator.method_1 (add a request) is two lines and gets inlined into the wave's trigger, so its
/// patch never runs for a wave: the trigger's requests are picked up from the generators after it (new since before
/// it), in the event's generator order and each generator's request order.</para>
/// <para>Determinism: the requests are made by the level's events and each generator's zombies in its own update, in
/// creation order (one thread per generator); the standing players change only after a tick. The table (entity id to
/// player) is in the checksum, and it is carried over a save and reload by entity type and position like the owners
/// (start.bin, the .tabmp beside a save). Zombies the final wave sends from all over the map
/// (AllInfectedToCommandCenter) and zombies that join a passing horde keep going for the nearest colony.</para>
/// Off on one-colony maps and in single-colony co-op (<see cref="Colonies.On"/> false): nothing changes there.
/// </summary>
public static class WaveSplit
{
	/// <summary>One wave (one trigger of a level event, or a script's generation) for the log.</summary>
	private sealed class Wave
	{
		public int Number;

		public string Name;

		public bool Final;

		/// <summary>Where the wave's round-robin starts (its number: the odd zombies alternate between waves).</summary>
		public int Base;

		/// <summary>Requests registered so far (each starts one player further on).</summary>
		public int Splits;

		/// <summary>Requests not yet finished, + 1 while the trigger runs.</summary>
		public int Pending;

		public int Total;

		public int[] PerPlayer;

		/// <summary>The generators' requests before the trigger ran (its own are the new ones).</summary>
		public HashSet<object> Before;

		/// <summary>
		/// The generators the trigger uses (ZXLevelEvent.CurrentUnitGenerators, taken before it runs): at its end the
		/// trigger picks the generators of its next time, so reading them afterwards found a wave from a random side
		/// (N | S | E | W: the swarms) only one time in four, and its zombies went unsplit from the one generator.
		/// </summary>
		public IList Generators;

		/// <summary>Generator entity id -> each player's share's spawn (null: the shares stay at the generators).</summary>
		public Dictionary<ulong, WaveSpawn.Plan[]> Plans;

		/// <summary>The plans in the order they were made, for the log.</summary>
		public List<WaveSpawn.Plan> PlanList;
	}

	/// <summary>One generation request's colony (touched only by its generator's update).</summary>
	private sealed class Split
	{
		public Wave Wave;

		public int Offset;

		public int Next;

		/// <summary>The colony all of the request's zombies go to (-1: round-robin over the standing colonies).</summary>
		public int Player = -1;
	}

	/// <summary>The requests at the start of a generator's update.</summary>
	private sealed class Snap
	{
		public object[] Reqs;

		public int[] Counts;

		public bool[] Attack;

		public int Before;
	}

	private sealed class RefComparer : IEqualityComparer<object>
	{
		public new bool Equals(object a, object b)
		{
			return a == b;
		}

		public int GetHashCode(object o)
		{
			return RuntimeHelpers.GetHashCode(o);
		}
	}

	/// <summary>Wave zombie id -> its colony's player.</summary>
	private static readonly ConcurrentDictionary<ulong, byte> _assigned = new ConcurrentDictionary<ulong, byte>();

	private static volatile bool _any;

	private static readonly object _lock = new object();

	private static long _hash;

	private static readonly ConcurrentDictionary<object, Split> _splits = new ConcurrentDictionary<object, Split>(new RefComparer());

	/// <summary>The wave whose trigger is running on this thread.</summary>
	[ThreadStatic]
	private static Wave _open;

	/// <summary>Generations started by scripts (not a level event's wave).</summary>
	private static int _scriptWaves;

	/// <summary>The table carried over a save and reload: (type, x, y in 1/64 scene units, player).</summary>
	private static List<(string type, int x, int y, byte player)> _carry = new List<(string, int, int, byte)>();

	private static MethodInfo _requests;

	private static FieldInfo _made;

	private static MethodInfo _reqCount;

	private static MethodInfo _reqAttack;

	private static MethodInfo _unitAttack;

	private static Type _unit;

	private static MethodInfo _evTimes;

	private static MethodInfo _evName;

	private static MethodInfo _evFinal;

	private static MethodInfo _evGenerators;

	private static MethodInfo _genConfig;

	private static MethodInfo _cfgName;

	private static MethodInfo _allGenerators;

	private static FieldInfo _destiny;

	private static MethodInfo _reqEvent;

	private static MethodInfo _reqEventSet;

	private static MethodInfo _memberwiseClone;

	private static Type _iconType;

	private static MethodInfo _iconOf;

	private static MethodInfo _addIcon;

	private static PropertyInfo _iconText;

	private static PropertyInfo _iconTitle;

	private static PropertyInfo _iconCell;

	private static PropertyInfo _iconLevelEvent;

	private static PropertyInfo _iconRequestEvent;

	private static int _errors;

	/// <summary>The table's order-free hash (for the checksum).</summary>
	public static ulong Hash => (ulong)Interlocked.Read(ref _hash);

	public static void Patch(Harmony h)
	{
		try
		{
			_requests = G.M("ZX.Components.CUnitGenerator::get_Requests");
			_made = G.F("ZX.Components.CUnitGenerator::list_0");
			_reqCount = G.M("ZX.Components.CUnitGenerator+GenerationRequest::get_Count");
			_reqAttack = G.M("ZX.Components.CUnitGenerator+GenerationRequest::get_AttackCommandCenter");
			_unit = G.T("ZX.Entities.Unit");
			_unitAttack = G.M("ZX.Entities.Unit::get_AttackCommandCenter");
			_evTimes = G.M("ZX.GameSystems.ZXLevelEvent::get_NTimesTriggered");
			_evName = G.M("ZX.GameSystems.ZXLevelEvent::get_Name");
			_evFinal = G.M("ZX.GameSystems.ZXLevelEvent::get_FinalSwarm");
			_evGenerators = G.M("ZX.GameSystems.ZXLevelEvent::get_CurrentUnitGenerators");
			_genConfig = G.M("ZX.Components.CUnitGenerator::get_Configuration");
			_cfgName = G.M("ZX.Components.CUnitGenerator+UnitGeneratorConfiguration::get_Name");
			_allGenerators = typeof(DXGame).GetMethod("ComponentsOfType", Type.EmptyTypes).MakeGenericMethod(G.T("ZX.Components.CUnitGenerator"));
			_destiny = G.F("ZX.ZXLevelState::point_0");
			_reqEvent = G.M("ZX.Components.CUnitGenerator+GenerationRequest::get_IDEvent");
			_reqEventSet = G.M("ZX.Components.CUnitGenerator+GenerationRequest::set_IDEvent");
			_memberwiseClone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic);
			_iconType = G.T("ZX.ZXMiniMapIndicatorInfectedSwarn");
			_iconOf = G.M("ZX.ZXMiniMapIndicatorInfectedSwarn::smethod_0");
			_addIcon = G.M("ZX.ZXLevelState::method_82");
			const BindingFlags pub = BindingFlags.Instance | BindingFlags.Public;
			_iconText = _iconType.GetProperty("Text", pub);
			_iconTitle = _iconType.GetProperty("Title", pub);
			_iconCell = _iconType.GetProperty("Cell", pub);
			_iconLevelEvent = _iconType.GetProperty("IDLevelEvent", pub);
			_iconRequestEvent = _iconType.GetProperty("IDRequestEvent", pub);
			h.Patch(G.M("ZX.GameSystems.ZXLevelEvent::method_10"), new HarmonyMethod(typeof(WaveSplit), "Trigger_Prefix"), null, null, new HarmonyMethod(typeof(WaveSplit), "Trigger_Finalizer"));
			h.Patch(G.M("ZX.Components.CUnitGenerator::method_1"), new HarmonyMethod(typeof(WaveSplit), "AddRequest_Prefix"));
			h.Patch(G.M("ZX.Components.CUnitGenerator::method_0"), new HarmonyMethod(typeof(WaveSplit), "Generate_Prefix"), new HarmonyMethod(typeof(WaveSplit), "Generate_Postfix"));
			Log.Info("Wave split: with two or more standing colonies every wave sends a horde (and a horde icon) at each colony");
		}
		catch (Exception e)
		{
			Log.Error("Wave split: patching failed - each wave goes for the nearest colony", e);
		}
	}

	/// <summary>
	/// The colony an updating entity nobody owns faces (-1: none standing): a wave zombie's own colony while it stands,
	/// else the nearest command center's.
	/// </summary>
	public static int TargetOf(DXEntity e)
	{
		if (_any && _assigned.TryGetValue(e.ID, out var value) && value < Colonies.Players && Colonies.StandingCC(value) != null)
		{
			return value;
		}
		return Colonies.NearestPlayer(e);
	}

	private static long Mix(ulong id, byte player)
	{
		ulong num = id * 0x9E3779B97F4A7C15uL ^ (ulong)(player + 1) * 0xC2B2AE3D27D4EB4FuL;
		num ^= num >> 31;
		num *= 0x94D049BB133111EBuL;
		return (long)(num ^ (num >> 29));
	}

	private static void Set(ulong id, int player)
	{
		byte b = (byte)player;
		lock (_lock)
		{
			if (_assigned.TryGetValue(id, out var value))
			{
				if (value == b)
				{
					return;
				}
				_hash ^= Mix(id, value);
			}
			_assigned[id] = b;
			_hash ^= Mix(id, b);
			_any = true;
		}
	}

	private static void Clear()
	{
		lock (_lock)
		{
			_assigned.Clear();
			_hash = 0L;
			_any = false;
		}
		_splits.Clear();
		_scriptWaves = 0;
	}

	/// <summary>The players whose command center stands, in player order.</summary>
	private static int[] Standing()
	{
		int players = Colonies.Players;
		List<int> list = new List<int>(players);
		for (int i = 0; i < players; i++)
		{
			if (Colonies.StandingCC(i) != null)
			{
				list.Add(i);
			}
		}
		return list.ToArray();
	}

	private static Wave NewWave(int number, string name, bool final, int pending)
	{
		return new Wave
		{
			Number = number,
			Name = name,
			Final = final,
			Base = number,
			Pending = pending,
			PerPlayer = new int[Math.Max(2, Colonies.Players)]
		};
	}

	/// <summary>A level event fires its wave (in the simulation, on every PC at the same tick).</summary>
	private static void Trigger_Prefix(object __instance, out Wave __state)
	{
		__state = null;
		if (!Colonies.On || !SimContext.InSim)
		{
			return;
		}
		try
		{
			__state = NewWave((int)_evTimes.Invoke(__instance, null) + 1, _evName.Invoke(__instance, null) as string, (bool)_evFinal.Invoke(__instance, null), 1);
			// the getter makes the pick the trigger would make first (same draw, same order): the trigger then uses it
			__state.Generators = _evGenerators.Invoke(__instance, null) as IList;
			__state.Before = new HashSet<object>(new RefComparer());
			foreach (object item in (IEnumerable)_allGenerators.Invoke(DXGame.Current, null))
			{
				if (_requests.Invoke(item, null) is IList list)
				{
					foreach (object item2 in list)
					{
						__state.Before.Add(item2);
					}
				}
			}
			_open = __state;
		}
		catch (Exception e)
		{
			Fail(e);
		}
	}

	private static Exception Trigger_Finalizer(object __instance, Exception __exception, Wave __state)
	{
		if (__state != null)
		{
			_open = null;
			if (__exception == null)
			{
				try
				{
					Register(__instance, __state);
				}
				catch (Exception e)
				{
					Fail(e);
				}
			}
			Done(__state);
		}
		return __exception;
	}

	/// <summary>
	/// After the trigger: its requests (new on the event's generators) join the wave, and with two or more standing
	/// colonies each generator's horde is made once per colony (<see cref="OneHordePerColony"/>), each with its spawn.
	/// </summary>
	private static void Register(object ev, Wave w)
	{
		if (!((w.Generators ?? _evGenerators.Invoke(ev, null)) is IList list))
		{
			return;
		}
		int[] array = Standing();
		WaveSpawn.Survey survey = null;
		bool flag = array.Length >= 2;
		int copies = 0;
		foreach (object item in list)
		{
			if (!(item is DXComponent dXComponent) || dXComponent.Entity == null || !(_requests.Invoke(item, null) is IList list2))
			{
				continue;
			}
			List<object> mine = new List<object>();
			foreach (object item2 in list2)
			{
				if (item2 == null || w.Before.Contains(item2))
				{
					continue;
				}
				if (_splits.TryGetValue(item2, out var value))
				{
					// registered by the request patch (where the game didn't inline it)
					if (value.Wave == w)
					{
						mine.Add(item2);
					}
				}
				else if ((int)_reqCount.Invoke(item2, null) > 0 && (bool)_reqAttack.Invoke(item2, null))
				{
					_splits[item2] = new Split
					{
						Wave = w,
						Offset = w.Base + w.Splits++
					};
					Interlocked.Increment(ref w.Pending);
					mine.Add(item2);
				}
			}
			if (mine.Count == 0 || !flag)
			{
				continue;
			}
			if (survey == null)
			{
				survey = WaveSpawn.Survey.Take(array);
				if (survey == null)
				{
					flag = false;
					Log.Warn($"Wave {w.Number} ('{w.Name}'): fewer than two command centers found - the zombies are shared from the generators");
					continue;
				}
				w.Plans = new Dictionary<ulong, WaveSpawn.Plan[]>();
				w.PlanList = new List<WaveSpawn.Plan>();
			}
			string side = _cfgName.Invoke(_genConfig.Invoke(item, null), null) as string;
			WaveSpawn.Plan[] array2 = new WaveSpawn.Plan[w.PerPlayer.Length];
			foreach (int p in array)
			{
				if (p < array2.Length)
				{
					array2[p] = survey.PlanFor(dXComponent.Entity, side, p);
					w.PlanList.Add(array2[p]);
				}
			}
			w.Plans[dXComponent.Entity.ID] = array2;
			copies += OneHordePerColony(list2, mine, array, array2, w);
		}
		if (w.PlanList != null && w.PlanList.Count > 0)
		{
			Log.Info($"Wave {w.Number} ('{w.Name}'{(w.Final ? ", final" : "")}) fires at tick {SimContext.Tick}, {w.Splits} requests, {copies} copies (one horde per colony): " + string.Join("; ", w.PlanList.Select((WaveSpawn.Plan pl) => $"player{pl.Player} from {pl}, heads for {HeadsFor(pl.Player)}")));
		}
	}

	/// <summary>
	/// One generator's new requests of a wave: the first standing colony keeps them; every other standing colony gets a
	/// copy of each (added to the generator, with an event id per colony and, where the game shows the horde on the
	/// minimap, a horde icon of its own at that colony's spawn). Returns how many copies were made.
	/// </summary>
	private static int OneHordePerColony(IList requests, List<object> mine, int[] standing, WaveSpawn.Plan[] plans, Wave w)
	{
		Dictionary<ulong, ulong[]> ids = new Dictionary<ulong, ulong[]>();
		int made = 0;
		foreach (object r in mine)
		{
			_splits[r].Player = standing[0];
			ulong id = (ulong)_reqEvent.Invoke(r, null);
			if (!ids.TryGetValue(id, out var perColony))
			{
				perColony = new ulong[standing.Length];
				perColony[0] = id;
				object icon = _iconOf.Invoke(null, new object[1] { r });
				for (int k = 1; k < standing.Length; k++)
				{
					perColony[k] = DXGuid.New();
					if (icon != null)
					{
						AddIcon(icon, perColony[k], (standing[k] < plans.Length) ? plans[standing[k]] : null);
					}
				}
				ids[id] = perColony;
			}
			for (int k = 1; k < standing.Length; k++)
			{
				object copy = _memberwiseClone.Invoke(r, null);
				_reqEventSet.Invoke(copy, new object[1] { perColony[k] });
				_splits[copy] = new Split
				{
					Wave = w,
					Player = standing[k]
				};
				Interlocked.Increment(ref w.Pending);
				requests.Add(copy);
				made++;
			}
		}
		return made;
	}

	/// <summary>A horde icon like the game's <paramref name="like"/> for the requests of event <paramref name="id"/>, at the colony's spawn until its zombies are out.</summary>
	private static void AddIcon(object like, ulong id, WaveSpawn.Plan plan)
	{
		object icon = Activator.CreateInstance(_iconType, nonPublic: true);
		_iconText.SetValue(icon, _iconText.GetValue(like));
		_iconTitle.SetValue(icon, _iconTitle.GetValue(like));
		_iconLevelEvent.SetValue(icon, _iconLevelEvent.GetValue(like));
		_iconRequestEvent.SetValue(icon, id);
		if (plan != null)
		{
			_iconCell.SetValue(icon, (plan.Cells != null) ? plan.Centre : plan.Gen);
		}
		// the same colony state the game's own icon went to (the trigger's)
		_addIcon.Invoke(Hud.LevelStateCurrent.Invoke(null, null), new object[1] { icon });
	}

	private static string HeadsFor(int p)
	{
		try
		{
			object obj = Colonies.StateOf(p);
			return (obj != null && _destiny != null) ? _destiny.GetValue(obj).ToString() : "?";
		}
		catch
		{
			return "?";
		}
	}

	/// <summary>CUnitGenerator.method_1: a generation request is added (by a wave, or a script outside one).</summary>
	private static void AddRequest_Prefix(object __0)
	{
		if (__0 == null || !Colonies.On || !SimContext.InSim)
		{
			return;
		}
		try
		{
			if ((int)_reqCount.Invoke(__0, null) <= 0 || !(bool)_reqAttack.Invoke(__0, null))
			{
				return;
			}
			Wave wave = _open;
			if (wave == null)
			{
				// a script's generation: scripts run in entity updates on parallel tile threads, so the round-robin start
				// comes from the updating entity's own stream (the same on every PC), not from the order threads got here
				wave = NewWave(Interlocked.Increment(ref _scriptWaves), "script", final: false, 0);
				wave.Base = (int)(SimContext.NextDraw() & 0x3FFF);
			}
			Split value = new Split
			{
				Wave = wave,
				Offset = wave.Base + wave.Splits++
			};
			Interlocked.Increment(ref wave.Pending);
			_splits[__0] = value;
		}
		catch (Exception e)
		{
			Fail(e);
		}
	}

	/// <summary>CUnitGenerator.method_0 (a generator's update) starts: its requests and what it has made so far.</summary>
	private static void Generate_Prefix(object __instance, out Snap __state)
	{
		__state = null;
		if (!Colonies.On || !SimContext.InSim)
		{
			return;
		}
		try
		{
			if (!(_requests.Invoke(__instance, null) is IList list) || list.Count == 0 || !(_made.GetValue(__instance) is IList list2))
			{
				return;
			}
			int count = list.Count;
			Snap snap = new Snap
			{
				Reqs = new object[count],
				Counts = new int[count],
				Attack = new bool[count],
				Before = list2.Count
			};
			for (int i = 0; i < count; i++)
			{
				object obj = list[i];
				snap.Reqs[i] = obj;
				snap.Counts[i] = (int)_reqCount.Invoke(obj, null);
				snap.Attack[i] = (bool)_reqAttack.Invoke(obj, null);
			}
			__state = snap;
		}
		catch (Exception e)
		{
			Fail(e);
		}
	}

	/// <summary>
	/// The generator's update made its zombies: the game goes through its requests from the last to the first, making
	/// (count before - count after) entities for each into its list of new entities, so they are matched in that order.
	/// </summary>
	private static void Generate_Postfix(object __instance, Snap __state)
	{
		if (__state == null)
		{
			return;
		}
		try
		{
			if (!(_made.GetValue(__instance) is IList list))
			{
				return;
			}
			int num = __state.Before;
			int[] array = null;
			for (int num2 = __state.Reqs.Length - 1; num2 >= 0; num2--)
			{
				object obj = __state.Reqs[num2];
				int num3 = (int)_reqCount.Invoke(obj, null);
				int num4 = __state.Counts[num2] - num3;
				if (num4 <= 0)
				{
					continue;
				}
				if (!__state.Attack[num2])
				{
					num += num4;
					continue;
				}
				if (!_splits.TryGetValue(obj, out var value))
				{
					// a request from before this session's start (a reload during a wave): a wave of its own
					value = new Split
					{
						Wave = NewWave(0, "carried", final: false, 1),
						Offset = num2
					};
					_splits[obj] = value;
				}
				WaveSpawn.Plan[] value2 = null;
				value.Wave.Plans?.TryGetValue(((DXComponent)__instance).Entity.ID, out value2);
				for (int i = 0; i < num4 && num < list.Count; i++)
				{
					if (list[num++] is DXEntity dXEntity && Ownership.Of(dXEntity) < 0 && _unit.IsInstanceOfType(dXEntity) && (bool)_unitAttack.Invoke(dXEntity, null))
					{
						Assign(dXEntity, value, array ?? (array = Standing()), value2);
					}
				}
				if (num3 <= 0 && _splits.TryRemove(obj, out var _))
				{
					Done(value.Wave);
				}
			}
		}
		catch (Exception e)
		{
			Fail(e);
		}
	}

	/// <summary>Gives a wave zombie its colony and, with a spawn planned for that colony, moves it there.</summary>
	private static void Assign(DXEntity e, Split s, int[] standing, WaveSpawn.Plan[] plans)
	{
		int num;
		if (standing.Length >= 2)
		{
			num = (s.Player >= 0 && Array.IndexOf(standing, s.Player) >= 0) ? s.Player : standing[(int)((uint)(s.Offset + s.Next++) % (uint)standing.Length)];
			Set(e.ID, num);
			if (plans != null && num < plans.Length && plans[num] != null)
			{
				WaveSpawn.Place(e, plans[num]);
			}
		}
		else
		{
			// one colony standing (or none): the game's own choice
			num = Colonies.NearestPlayer(e);
		}
		Wave wave = s.Wave;
		Interlocked.Increment(ref wave.Total);
		if (num >= 0 && num < wave.PerPlayer.Length)
		{
			Interlocked.Increment(ref wave.PerPlayer[num]);
		}
	}

	/// <summary>A request finished (or the trigger ended): the wave's line once all its zombies are made.</summary>
	private static void Done(Wave w)
	{
		if (Interlocked.Decrement(ref w.Pending) != 0 || w.Total == 0)
		{
			return;
		}
		int[] standing = Standing();
		Log.Info($"Wave {w.Number} ('{w.Name}'{(w.Final ? ", final" : "")}) at tick {SimContext.Tick}: {w.Total} zombies -> " + string.Join(", ", Enumerable.Range(0, w.PerPlayer.Length).Select((int p) => $"player{p} {w.PerPlayer[p]}" + ((Colonies.StandingCC(p) == null) ? " (no command center)" : "") + PlansOf(w, p))) + ((standing.Length < 2) ? " (one colony standing: the nearest)" : ""));
	}

	/// <summary>A player's spawns in the wave's line: how many were moved there, and where.</summary>
	private static string PlansOf(Wave w, int p)
	{
		List<WaveSpawn.Plan> planList = w.PlanList;
		if (planList == null)
		{
			return "";
		}
		List<string> list = new List<string>();
		foreach (WaveSpawn.Plan item in planList)
		{
			if (item.Player == p)
			{
				list.Add($"{item.Moved} from {item}");
			}
		}
		if (list.Count != 0)
		{
			return " [" + string.Join("; ", list) + "]";
		}
		return "";
	}

	private static void Fail(Exception e)
	{
		if (Interlocked.Increment(ref _errors) <= 3)
		{
			Log.Error("Wave split", e);
		}
	}

	/// <summary>After every tick (both PCs): every 30 s (900 ticks at 30 a second), the entries of zombies that are gone are dropped.</summary>
	public static void AfterTick(long tick)
	{
		if (!_any || tick % (30L * Driver.TickRate) != 0L)
		{
			return;
		}
		HashSet<ulong> hashSet = new HashSet<ulong>();
		foreach (DXEntity item in Engine.Entities(DXGame.Current))
		{
			if (item != null && !item.Disposed)
			{
				hashSet.Add(item.ID);
			}
		}
		lock (_lock)
		{
			foreach (ulong item2 in _assigned.Keys.ToList())
			{
				if (!hashSet.Contains(item2) && _assigned.TryRemove(item2, out var value))
				{
					_hash ^= Mix(item2, value);
				}
			}
		}
	}

	private static int Key(float v)
	{
		return (int)Math.Round(v * 64f);
	}

	/// <summary>Before a save (the session's start state, or a game save's .tabmp): the table by type and position.</summary>
	public static void SnapshotForSave()
	{
		_carry = new List<(string, int, int, byte)>();
		if (!Colonies.On || !_any)
		{
			return;
		}
		foreach (DXEntity item in Engine.Entities(DXGame.Current))
		{
			if (item != null && !item.Disposed && _assigned.TryGetValue(item.ID, out var value))
			{
				PointF position = item.Position;
				_carry.Add((item.GetType().FullName, Key(position.X), Key(position.Y), value));
			}
		}
		Log.Info($"Wave split: {_carry.Count} wave zombies' colonies kept for the reload");
	}

	/// <summary>After the owners and colonies (start.bin, .tabmp).</summary>
	public static void Write(BinaryWriter w)
	{
		w.Write(0x31565753);
		w.Write(_carry.Count);
		foreach (var item in _carry)
		{
			w.Write(item.type);
			w.Write(item.x);
			w.Write(item.y);
			w.Write(item.player);
		}
	}

	/// <summary>From after the colonies (start.bin, .tabmp), if there is anything there (older files have nothing).</summary>
	public static void Read(BinaryReader r)
	{
		_carry = new List<(string, int, int, byte)>();
		Stream baseStream = r.BaseStream;
		if (baseStream.Length - baseStream.Position < 8 || r.ReadInt32() != 0x31565753)
		{
			return;
		}
		int num = r.ReadInt32();
		for (int i = 0; i < num; i++)
		{
			string item = r.ReadString();
			int item2 = r.ReadInt32();
			int item3 = r.ReadInt32();
			byte item4 = r.ReadByte();
			_carry.Add((item, item2, item3, item4));
		}
		Log.Info($"Wave split: {num} wave zombies' colonies received with the start state");
	}

	/// <summary>The lockstep starts (after Colonies.Begin, every PC, the same loaded state): the table rebuilt from the carry.</summary>
	public static void Begin(DXGame g)
	{
		List<(string, int, int, byte)> carry = _carry;
		_carry = new List<(string, int, int, byte)>();
		Clear();
		if (!Colonies.On || carry.Count == 0)
		{
			return;
		}
		Dictionary<(string, int, int), Queue<byte>> dictionary = new Dictionary<(string, int, int), Queue<byte>>();
		foreach (var item in carry)
		{
			(string, int, int) key = (item.Item1, item.Item2, item.Item3);
			if (!dictionary.TryGetValue(key, out var value))
			{
				value = (dictionary[key] = new Queue<byte>());
			}
			value.Enqueue(item.Item4);
		}
		int num = 0;
		foreach (DXEntity item2 in Engine.Entities(g).Where((DXEntity e) => e != null && !e.Disposed && Ownership.Of(e) < 0).OrderBy((DXEntity e) => e.ID))
		{
			PointF position = item2.Position;
			if (dictionary.TryGetValue((item2.GetType().FullName, Key(position.X), Key(position.Y)), out var value2) && value2.Count > 0)
			{
				Set(item2.ID, value2.Dequeue());
				num++;
			}
		}
		Log.Info($"Wave split: {num} of {carry.Count} carried wave zombies matched");
	}

	/// <summary>The session ends or a new game starts: off, and nothing carried.</summary>
	public static void Reset()
	{
		Clear();
		_carry = new List<(string, int, int, byte)>();
	}
}
