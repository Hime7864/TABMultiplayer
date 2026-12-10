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
/// Multi-colony waves: every horde is shared between the standing colonies.
/// <para>A wave (ZXLevelEvent.method_10) hands its generators (N, S, E, W at the map's edges) one generation request
/// per zombie type; each generator (CUnitGenerator.method_0) makes the request's zombies over the next frames with
/// AttackCommandCenter set, and such a zombie walks to ZXLevelState.DefaultCellInfectedDestiny of the colony state the
/// accessor answers with. For a zombie nobody owns that was the nearest command center's colony (mc36,
/// <see cref="Ownership.EnterEntity"/>), so a wave from one side of the map went whole to the colony on that side.</para>
/// <para>Now, with two or more standing colonies, each wave zombie is given a colony as it is made: per request (one
/// zombie type from one generator) round-robin over the standing players in player order, the start shifted by the
/// wave's number and the request's place in the wave, so every colony gets the same share of every type and the odd
/// ones alternate. The wave's size is the game's (not multiplied). The zombie then faces its colony in all its
/// updates (<see cref="TargetOf"/>); if that colony falls, the nearest standing one again.</para>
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
	}

	/// <summary>One generation request's round-robin (touched only by its generator's update).</summary>
	private sealed class Split
	{
		public Wave Wave;

		public int Offset;

		public int Next;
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
			h.Patch(G.M("ZX.GameSystems.ZXLevelEvent::method_10"), new HarmonyMethod(typeof(WaveSplit), "Trigger_Prefix"), null, null, new HarmonyMethod(typeof(WaveSplit), "Trigger_Finalizer"));
			h.Patch(G.M("ZX.Components.CUnitGenerator::method_1"), new HarmonyMethod(typeof(WaveSplit), "AddRequest_Prefix"));
			h.Patch(G.M("ZX.Components.CUnitGenerator::method_0"), new HarmonyMethod(typeof(WaveSplit), "Generate_Prefix"), new HarmonyMethod(typeof(WaveSplit), "Generate_Postfix"));
			Log.Info("Wave split: with two or more standing colonies every wave's zombies are shared between them");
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
		if (_any && _assigned.TryGetValue(e.ID, out var value) && value < Colonies.Players && !Colonies.IsOut(value))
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

	/// <summary>The standing players, in player order.</summary>
	private static int[] Standing()
	{
		int players = Colonies.Players;
		List<int> list = new List<int>(players);
		for (int i = 0; i < players; i++)
		{
			if (!Colonies.IsOut(i))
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
			_open = __state;
		}
		catch (Exception e)
		{
			Fail(e);
		}
	}

	private static Exception Trigger_Finalizer(Exception __exception, Wave __state)
	{
		if (__state != null)
		{
			_open = null;
			Done(__state);
		}
		return __exception;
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
				for (int i = 0; i < num4 && num < list.Count; i++)
				{
					if (list[num++] is DXEntity dXEntity && Ownership.Of(dXEntity) < 0 && _unit.IsInstanceOfType(dXEntity) && (bool)_unitAttack.Invoke(dXEntity, null))
					{
						Assign(dXEntity, value, array ?? (array = Standing()));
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

	private static void Assign(DXEntity e, Split s, int[] standing)
	{
		int num;
		if (standing.Length >= 2)
		{
			num = standing[(int)((uint)(s.Offset + s.Next++) % (uint)standing.Length)];
			Set(e.ID, num);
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
		Log.Info($"Wave {w.Number} ('{w.Name}'{(w.Final ? ", final" : "")}) at tick {SimContext.Tick}: {w.Total} zombies -> " + string.Join(", ", Enumerable.Range(0, w.PerPlayer.Length).Select((int p) => $"player{p} {w.PerPlayer[p]}" + (Colonies.IsOut(p) ? " (out)" : ""))) + ((standing.Length < 2) ? " (one colony standing: the nearest)" : ""));
	}

	private static void Fail(Exception e)
	{
		if (Interlocked.Increment(ref _errors) <= 3)
		{
			Log.Error("Wave split", e);
		}
	}

	/// <summary>After every tick (both PCs): every 900 ticks, the entries of zombies that are gone are dropped.</summary>
	public static void AfterTick(long tick)
	{
		if (!_any || tick % 900 != 0L)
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

	/// <summary>The session ends: off.</summary>
	public static void Reset()
	{
		Clear();
	}
}
