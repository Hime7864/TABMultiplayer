using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// The simulation context: whether the current thread is running game logic inside a lockstep tick ("in sim"),
/// and the deterministic sources that logic must use there - random numbers and entity ids.
/// <para><b>Random numbers.</b> Every DXRandom draw in a tick goes through <see cref="TryNext"/>. Before each entity
/// update, command and system update the driver calls <see cref="Reseed"/>(key) with a key for what runs next
/// (entity id and handler, command sequence, ...), so a unit's random numbers depend only on the session seed, the
/// tick and the unit - not on what ran before it or on which PC. Randoms a game object made with its own seed
/// ("native") keep a stream of their own derived from that seed and the current key.</para>
/// <para><b>Ids.</b> DXGuid ids are 64-bit: the high half is a band, the low half a counter. Entities made in a tick
/// get the simulation band (<see cref="SimHi"/>) with the shared <see cref="NextId"/>; entities read from a save get the
/// load band with their own counter (the same on every PC); anything else - drawing, UI, effects - gets this PC's local
/// band (host and client differ), so local objects never shift the shared ids.</para>
/// <para><b>Visual scope.</b> Code marked as presentation (<see cref="EnterVisual"/>) inside a tick uses the engine's
/// normal randoms and local ids.</para>
/// </summary>
public static class SimContext
{
	[StructLayout(LayoutKind.Sequential, Size = 1)]
	/// <summary>Returned by <see cref="Enter"/>; disposing it leaves the simulation scope.</summary>
	public struct Scope : IDisposable
	{
		public void Dispose()
		{
			_depth--;
		}
	}

	/// <summary>A self-seeded DXRandom's stream: its seed, the reseed key it last drew under and how many it drew under that key.</summary>
	private sealed class NativeState
	{
		public ulong Seed;

		public ulong Ctx;

		public ulong N;
	}

	[ThreadStatic]
	/// <summary>Simulation scope nesting on this thread (the tile workers have their own).</summary>
	private static int _depth;

	[ThreadStatic]
	/// <summary>This thread's stand-in for DXRandom.Global while in sim (fixed seed; its draws are replaced anyway).</summary>
	private static DXRandom _rng;

	[ThreadStatic]
	/// <summary>The current draw stream's state (a SplitMix64-style counter), set by <see cref="Reseed"/>.</summary>
	private static ulong _rngState;

	/// <summary>The session's random seed (from the host's start state header).</summary>
	public static ulong SessionSeed;

	/// <summary>The tick being run (or last run).</summary>
	public static long Tick;

	/// <summary>The last id given in the simulation band; part of the checked state (a desync if it differs).</summary>
	public static long NextId = 1L;

	private static long _localId = 1L;

	/// <summary>The lockstep is running (false while loading or before the start). The woven engine's every-N checks
	/// follow it (<see cref="TickScale.Sync"/>).</summary>
	public static bool Active
	{
		get
		{
			return _active;
		}
		set
		{
			_active = value;
			TickScale.Sync();
		}
	}

	private static bool _active;

	[ThreadStatic]
	/// <summary>Visual scope nesting on this thread.</summary>
	private static int _visual;

	private static readonly FieldInfo _globalField = typeof(DXRandom).GetField("_Global", BindingFlags.Static | BindingFlags.NonPublic);

	private static FieldInfo _behaviourRandomField;

	private static bool _behaviourRandomBroken;

	private static int _behaviourInstalls;

	[ThreadStatic]
	/// <summary>This thread has the shared global/behaviour randoms installed (checked on every reseed when FastReseed is off).</summary>
	private static bool _installed;

	public static bool FastReseed = true;

	/// <summary>Engine randoms that are shared state (see Driver.RegisterSharedRandoms): their draws use the main stream, not a native one.</summary>
	private static DXRandom[] _shared = new DXRandom[0];

	[ThreadStatic]
	/// <summary>The current reseed key, mixed; native randoms restart their count when it changes.</summary>
	private static ulong _ctxKey;

	/// <summary>Self-seeded randoms made in a tick (weak: they go away with their owners).</summary>
	private static readonly ConditionalWeakTable<DXRandom, NativeState> _native = new ConditionalWeakTable<DXRandom, NativeState>();

	/// <summary>Id bands (the high 32 bits): 0x7FFFFFFE simulation, 0x7FFFFFFD host-local, 0x7FFFFFFC client-local, 0x7FFFFFFB loaded from a save.</summary>
	public const uint SimHi = 2147483646u;

	public const uint HostLocalHi = 2147483645u;

	public const uint ClientLocalHi = 2147483644u;

	public const uint LoadHi = 2147483643u;

	/// <summary>This PC's local band (host or client, <see cref="SetRole"/>).</summary>
	public static uint LocalHi = 2147483645u;

	private static readonly object _idLock = new object();

	/// <summary>
	/// DXGuid.New asks for two 32-bit halves in a row: the high half is returned first and the low half kept here for the
	/// second call. Per thread: both calls of one DXGuid.New run on its thread, and threads (drawing, tile workers) can
	/// make ids at the same time.
	/// </summary>
	[ThreadStatic]
	private static bool _haveLow;

	[ThreadStatic]
	private static int _pendingLow;

	private static long _loadId;

	[ThreadStatic]
	/// <summary>0.20.0 (issue #3): this thread is in DXGame.AddEntityToList during a deterministic load (see <see cref="BeginReid"/>).</summary>
	private static int _reidScope;

	/// <summary>Diagnostics: the first few thousand sim ids are logged with their call site.</summary>
	public static long IdTraceUntil = -1L;

	private static int IdTraceLogged;

	/// <summary>Counters for effects whose sim id was moved to the local band (see Patches.EntityId_Postfix).</summary>
	public static long EffectIdsRebanded;

	public static long EffectIdsNotRolledBack;

	/// <summary>A load of the start state is running: entities read from the save get load-band ids.</summary>
	public static volatile bool DeterministicLoad;

	[ThreadStatic]
	private static int _deserializing;

	/// <summary>The local id counter when the start state was ready: local ids up to it belong to the loaded level (shared), later ones are this PC's own.</summary>
	private static long _localAtReady = long.MaxValue;

	/// <summary>This thread is running simulation code.</summary>
	public static bool InSim => _depth > 0;

	/// <summary>This thread is in visual (presentation) scope.</summary>
	public static bool InVisual => _visual > 0;

	/// <summary>How many load-band ids the last load gave out (equal on every PC loading the same save).</summary>
	public static long LoadIdsAllocated
	{
		get
		{
			lock (_idLock)
			{
				return _loadId;
			}
		}
	}

	/// <summary>Enters visual scope: until <see cref="ExitVisual"/>, randoms and ids are local even inside a tick.</summary>
	public static void EnterVisual()
	{
		_visual++;
	}

	public static void ExitVisual()
	{
		if (_visual > 0)
		{
			_visual--;
		}
	}

	/// <summary>0.19.8: leaves one level of simulation scope whose <see cref="Scope"/> was never disposed (a frame abandoned by a native fault).</summary>
	public static void LeaveAbandoned()
	{
		if (_depth > 0)
		{
			_depth--;
		}
	}

	/// <summary>Enters simulation scope on this thread (use with <c>using</c>).</summary>
	public static Scope Enter()
	{
		_depth++;
		EnsureRng();
		return default(Scope);
	}

	/// <summary>
	/// Makes this thread's DXRandom.Global and the AI behaviours' global random the fixed shared instances, so code that
	/// keeps a reference to them sees the same object every tick.
	/// </summary>
	private static void EnsureRng()
	{
		if (_rng == null)
		{
			_rng = new DXRandom(12345);
		}
		if (_globalField.GetValue(null) != _rng)
		{
			_globalField.SetValue(null, _rng);
		}
		if (_behaviourRandomBroken)
		{
			_installed = true;
			return;
		}
		try
		{
			if (_behaviourRandomField == null)
			{
				Type type = G.T("ZX.Behaviours.BData");
				_behaviourRandomField = typeof(DXBehaviour<>).MakeGenericType(type).GetField("_GlobalRandom", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			}
			object value = _behaviourRandomField.GetValue(null);
			if (value != Patches.BehaviourRandom)
			{
				_behaviourRandomField.SetValue(null, Patches.BehaviourRandom);
				int num = Interlocked.Increment(ref _behaviourInstalls);
				if (num <= 8 || num % 100 == 0)
				{
					Log.Info(string.Format("Shared behaviour random installed on thread {0} (replaced {1}; {2} threads so far)", Thread.CurrentThread.ManagedThreadId, (value == null) ? "nothing" : "this thread's own generator", num));
				}
			}
		}
		catch (Exception e)
		{
			_behaviourRandomBroken = true;
			Log.Error("Installing the shared behaviour random failed", e);
		}
		_installed = true;
	}

	/// <summary>
	/// Starts the random stream for the next piece of game logic, keyed by (<paramref name="a"/>, <paramref name="b"/>):
	/// e.g. an entity id and one of its update handlers. Also the trace context (what the following draws belong to).
	/// </summary>
	public static void Reseed(ulong a, ulong b = 0uL)
	{
		if (!FastReseed || !_installed)
		{
			EnsureRng();
		}
		Trace.Context(a, b);
		_ctxKey = Mix((a * 15485907386658061715uL) ^ (b * 11562461410679940143uL) ^ (ulong)(Tick * -1800455987208640293L) ^ 0x8EBC6AF09C88C6E3uL);
		_rngState = Mix(SessionSeed ^ (ulong)(Tick * -7046029254386353131L) ^ (a * 13787848793156543929uL) ^ (b * 10723151780598845931uL));
	}

	/// <summary>SplitMix64's finaliser: a good 64-bit hash.</summary>
	private static ulong Mix(ulong z)
	{
		z = (z ^ (z >> 30)) * 13787848793156543929uL;
		z = (z ^ (z >> 27)) * 10723151780598845931uL;
		return z ^ (z >> 31);
	}

	/// <summary>Sets the engine randoms that count as shared state (they draw from the main stream).</summary>
	public static void SetShared(IEnumerable<DXRandom> rs)
	{
		List<DXRandom> list = new List<DXRandom>();
		foreach (DXRandom r in rs)
		{
			if (r != null && !list.Contains(r))
			{
				list.Add(r);
			}
		}
		_shared = list.ToArray();
	}

	private static bool IsShared(DXRandom inst)
	{
		DXRandom[] shared = _shared;
		for (int i = 0; i < shared.Length; i++)
		{
			if (shared[i] == inst)
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>
	/// The replacement for a DXRandom draw (genrand_uint32): false outside sim or in visual scope (the engine draws
	/// normally). In sim, a native random draws from its own seed + key + count, anything else from the main stream.
	/// </summary>
	public static bool TryNext(DXRandom inst, out uint value)
	{
		if (_depth <= 0 || _visual > 0)
		{
			value = 0u;
			return false;
		}
		if (inst != _rng && !IsShared(inst) && _native.TryGetValue(inst, out var value2))
		{
			if (value2.Ctx != _ctxKey)
			{
				value2.Ctx = _ctxKey;
				value2.N = 0uL;
			}
			value = (uint)(Mix(value2.Seed ^ _ctxKey ^ (++value2.N * 11400714819323198485uL)) >> 32);
			if (Trace.Enabled)
			{
				Trace.NativeDraw();
			}
			return true;
		}
		_rngState += 11400714819323198485uL;
		value = (uint)(Mix(_rngState) >> 32);
		if (Trace.Enabled)
		{
			Trace.Draw(value);
		}
		return true;
	}

	/// <summary>Registers a DXRandom made in a tick with its own seed: it gets its own deterministic stream.</summary>
	public static void MarkNative(DXRandom r, int seed)
	{
		if (_depth > 0 && r != null && r != _rng)
		{
			NativeState value = _native.GetValue(r, (DXRandom _) => new NativeState());
			value.Seed = Mix((ulong)((uint)seed * -7046029254386353131L + 7146057691288625177L));
			value.Ctx = ulong.MaxValue;
		}
	}

	/// <summary>A seed from the main stream, for a DXRandom made in a tick without a seed.</summary>
	public static int NextSeed()
	{
		_rngState += 11400714819323198485uL;
		return (int)(Mix(_rngState) >> 33);
	}

	/// <summary>
	/// A draw from this thread's current stream (keyed by the updating entity and tick, see <see cref="Reseed"/>): the same
	/// on every PC whatever thread runs the entity. For mod code that must choose in the simulation.
	/// </summary>
	public static uint NextDraw()
	{
		_rngState += 11400714819323198485uL;
		uint value = (uint)(Mix(_rngState) >> 32);
		if (Trace.Enabled)
		{
			Trace.Draw(value);
		}
		return value;
	}

	/// <summary>Host and client use different local bands, so a local object can never collide with the other PC's.</summary>
	public static void SetRole(bool client)
	{
		LocalHi = (client ? 2147483644u : 2147483645u);
	}

	public static void ResetIdTrace()
	{
		IdTraceLogged = 0;
	}

	/// <summary>
	/// The replacement for DXGuid's random: returns the band (first call) and then the counter (second call) of the next
	/// id - simulation band in sim, load band while a deterministic load reads a save, otherwise the local band.
	/// </summary>
	public static int NextGuidPart()
	{
		lock (_idLock)
		{
			if (_haveLow)
			{
				_haveLow = false;
				return _pendingLow;
			}
			uint result;
			long n;
			if (_depth > 0 && _visual == 0)
			{
				result = 2147483646u;
				// In the multi-core simulation, tile workers take ids from per-tile ranges (deterministic whatever thread runs a tile).
				if (!TilePhase.TryNextSimId(out n))
				{
					n = ++NextId;
				}
				// mc14: the acting player (the updating entity's owner, or the command's player) owns the new entity.
				if (TABMP.MP.Ownership.On)
				{
					TABMP.MP.Ownership.Created(((ulong)result << 32) | (ulong)(n & 0x7FFFFFFF));
				}
				if (IdTraceLogged < 3000)
				{
					Config current = Config.Current;
					if (current == null || current.Diagnostics)
					{
						IdTraceLogged++;
						Log.Info(string.Format("Sim id {0} (tick {1}{2}): {3}", n, Tick, Driver.InTick ? "" : ", between ticks", Trace.SiteOf(10)));
					}
				}
			}
			else if (_deserializing > 0 || _reidScope > 0)
			{
				result = 2147483643u;
				n = ++_loadId;
			}
			else
			{
				result = LocalHi;
				n = ++_localId;
			}
			_pendingLow = (int)(n & 0x7FFFFFFF);
			_haveLow = true;
			return (int)result;
		}
	}

	/// <summary>
	/// Moves an effect's freshly given sim id to the local band. If it was the last id given, the sim counter is wound
	/// back (rolledBack), so the next unit gets the id it would have had without the effect.
	/// </summary>
	public static bool TryRebandEffectId(ulong id, out ulong local, out bool rolledBack)
	{
		local = 0uL;
		rolledBack = false;
		if ((int)(id >> 32) != 2147483646)
		{
			return false;
		}
		lock (_idLock)
		{
			if (_haveLow)
			{
				return false;
			}
			long num = (long)(id & 0xFFFFFFFFu);
			rolledBack = TilePhase.TryGiveBack(num, out var handled);
			if (!handled && num == NextId)
			{
				NextId--;
				rolledBack = true;
			}
			local = ((ulong)LocalHi << 32) | (ulong)(++_localId & 0x7FFFFFFF);
			return true;
		}
	}

	/// <summary>Called around the engine's save reader: while it runs during a deterministic load, new ids come from the load band.</summary>
	public static void BeginDeserialize()
	{
		if (DeterministicLoad)
		{
			_deserializing++;
		}
	}

	public static void EndDeserialize()
	{
		if (_deserializing > 0)
		{
			_deserializing--;
		}
	}

	/// <summary>
	/// 0.20.0 (issue #3): around DXGame.AddEntityToList on this thread. The game gives an entity a new id there when its id
	/// is taken (or 0). During a deterministic load that id now comes from the load band, whose counter is the same on both
	/// PCs, so a save that holds two objects with one id loads the same way on both (before, each PC gave the unit an id
	/// of its own band, and it existed "on one PC only").
	/// </summary>
	public static void BeginReid()
	{
		if (DeterministicLoad)
		{
			_reidScope++;
		}
	}

	public static void EndReid()
	{
		if (_reidScope > 0)
		{
			_reidScope--;
		}
	}

	/// <summary>A load of the start state begins: the load counter restarts at 0 (the same on every PC).</summary>
	public static void StartLoad()
	{
		lock (_idLock)
		{
			_loadId = 0L;
		}
		DeterministicLoad = true;
	}

	/// <summary>
	/// The start state is ready: local ids given so far belong to the shared level.
	/// 0.20.0 (issue #2): a save keeps its entities' ids, and a game's entities carry ids of the host's local band (the map
	/// is made, and the game's own load gives ids, outside the simulation). After the host's game restarted, its local
	/// counter began again from 1, so a loaded save's entities with higher counters counted as this PC's private objects
	/// (scenery, effects): left out of the checksum, the census, the start state and the repairs, and updated as local -
	/// while the other PC (another band) counted them as shared. The CC, the units and the zombies were "only on the
	/// client" and every resync failed again. Now the local counter is moved past every loaded id in this band first.
	/// </summary>
	public static void MarkLoadReady()
	{
		long num = 0L;
		int num2 = 0;
		try
		{
			DXGame current = DXGame.Current;
			if (current != null)
			{
				foreach (DXEntity item in TABMP.Game.Engine.Entities(current))
				{
					if (item != null && (uint)(item.ID >> 32) == LocalHi)
					{
						long num3 = (long)(item.ID & 0x7FFFFFFF);
						if (num3 > num)
						{
							num = num3;
						}
						num2++;
					}
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Load ready: scanning the loaded ids failed: " + ex.Message);
		}
		lock (_idLock)
		{
			if (num > _localId)
			{
				Log.Info($"Load ready: {num2} loaded entities carry this PC's local-band ids, up to {num} (the local counter was {_localId}) - all shared; the local counter continues after them");
				_localId = num;
			}
			_localAtReady = _localId;
		}
	}

	/// <summary>
	/// 0.20.0 (issue #3): called before the game sets a level up (Class54::method_5), with every id the save holds (see
	/// TABMP.SavedUnits). A save keeps its units' ids, and many are in the host's local band. While the level is set up,
	/// the game makes about 50k scenery objects with ids from this PC's local counter; a saved unit whose id one of them
	/// took was left out (or, for a zombie, given a new id) - on this PC only. The other PC (another band) kept it, and
	/// every resync failed with "units exist on one PC only" until this PC's counter happened to have passed the save's
	/// ids; a save that had lost its horde generators this way had no hordes again. Now the counter moves past them first.
	/// </summary>
	public static void ReserveSavedIds(IEnumerable<ulong> saved, string what, bool move = true)
	{
		if (saved == null)
		{
			return;
		}
		long num = 0L;
		int num2 = 0;
		foreach (ulong item in saved)
		{
			if ((uint)(item >> 32) == LocalHi)
			{
				long num3 = (long)(item & 0x7FFFFFFF);
				if (num3 > num)
				{
					num = num3;
				}
				num2++;
			}
		}
		lock (_idLock)
		{
			if (num > _localId && !move)
			{
				Log.Info($"Level load ({what}): {num2} carry this PC's local-band ids, up to {num} (the local counter is {_localId}) - not reserved (--no-reserve-load-ids): what the level makes now can take their ids");
			}
			else if (num > _localId)
			{
				Log.Info($"Level load ({what}): {num2} carry this PC's local-band ids, up to {num} (the local counter was {_localId}) - the counter moves past them before the level is set up");
				_localId = num;
			}
			else
			{
				Log.Info($"Level load ({what}): {num2} carry this PC's local-band ids, up to {num} - the local counter ({_localId}) is already past them");
			}
		}
	}

	public static bool IsLocalId(ulong id)
	{
		return (uint)(id >> 32) == LocalHi;
	}

	/// <summary>A local-band id given after the level was ready: an object only this PC has (scenery, effects), left out of checksums and state copies.</summary>
	public static bool IsPrivate(ulong id)
	{
		if ((uint)(id >> 32) == LocalHi)
		{
			return (long)(id & 0xFFFFFFFFu) > _localAtReady;
		}
		return false;
	}

	/// <summary>The id is in either PC's local band.</summary>
	public static bool IsAnyLocalBand(ulong id)
	{
		uint num = (uint)(id >> 32);
		if (num != 2147483645)
		{
			return num == 2147483644;
		}
		return true;
	}

	/// <summary>One more than the highest sim-band counter among the entities (where the sim counter continues from).</summary>
	public static long NextIdAfter(IEnumerable<DXEntity> ents)
	{
		long num = 0L;
		foreach (DXEntity ent in ents)
		{
			if (ent != null && (int)(ent.ID >> 32) == 2147483646)
			{
				num = Math.Max(num, (long)(ent.ID & 0xFFFFFFFFu));
			}
		}
		return num + 1;
	}

	/// <summary>The frame counter as game logic sees it: in a tick, 2 x tick (frames differ between PCs; this doesn't).</summary>
	public static int RenderIterationFor(DXScene scene)
	{
		if (_depth <= 0 || !Active)
		{
			return scene.Render_Iteration;
		}
		return (int)(Tick * 2);
	}
}
