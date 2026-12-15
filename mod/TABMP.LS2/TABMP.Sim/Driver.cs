using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;
using TABMP.Net;

namespace TABMP.Sim;

/// <summary>
/// The lockstep driver: replaces the engine's per-frame game logic with fixed ticks (33.3 ms at the game's own 30 a
/// second; 0.25.15: the host's tick rate, <see cref="TickRate"/>, with the game's per-tick steps rescaled by
/// <see cref="TickScale"/>). Every frame
/// (<see cref="OnFrame"/>) it runs the ticks that are due - but only when the lockstep has every player's commands for
/// that tick. A tick (<see cref="RunTickBody"/>) does exactly what the engine's frame logic did, in a fixed order, on
/// game time derived from the tick number: physics steps, systems' start updates, every entity's update (shared units
/// in id order, or by map tiles in the multi-core simulation), sprite steps, systems' finish updates, path finding,
/// then the state checksum. Because the order, the time and every random number are fixed, every PC computes the
/// same state.
/// </summary>
public static class Driver
{
	/// <summary>0.25.15: ticks per second of game time - the host's game rule (Config.TickRate, 12 to 120; 30 is the game's
	/// own). Every player's game runs the host's: a client and a replay take it from the start state's header. Set
	/// between sessions only (<see cref="SetTickRate"/>).</summary>
	public static int TickRate { get; private set; } = Config.DefaultTickRate;

	/// <summary>Game time per tick, ms: 1000 / <see cref="TickRate"/> (33.3 at 30 a second).</summary>
	public static double TickMs { get; private set; } = 1000.0 / Config.DefaultTickRate;

	/// <summary>The engine steps physics every 83.3 ms of game time (12 per second): every 2.5 ticks at 30 a second.</summary>
	public const double PhysicsMs = 83.33333333333333;

	/// <summary>The tick rate of the next session (clamped to 12..120): pacing, game time and the game's per-tick steps.</summary>
	public static void SetTickRate(int rate)
	{
		rate = Config.ClampTickRate(rate);
		TickRate = rate;
		TickMs = 1000.0 / rate;
		TickScale.SetRate(rate, TickMs);
	}

	/// <summary>The game time at tick 0; tick n runs at base + n x TickMs.</summary>
	private static double _baseGameTime;

	private static readonly Stopwatch _wall = Stopwatch.StartNew();

	/// <summary>Milliseconds per <see cref="Stopwatch"/> timestamp.</summary>
	private static readonly double _msPerTimestamp = 1000.0 / Stopwatch.Frequency;

	/// <summary>Milliseconds since a <see cref="Stopwatch.GetTimestamp"/> reading (the per-phase timing, always on).</summary>
	private static double Since(long timestamp)
	{
		return (Stopwatch.GetTimestamp() - timestamp) * _msPerTimestamp;
	}

	/// <summary>Pacing: wall time of the anchor and ticks run since, so ticks run at <see cref="TickRate"/> per second of wall time.</summary>
	private static double _accumulatorStart = -1.0;

	private static long _ticksSinceAnchor;

	/// <summary>0.25.18: the tick clock still has this much to move later (ms; <see cref="Slew"/>), and the wall time
	/// the move was last applied.</summary>
	private static double _slewMs;

	private static double _slewAt;

	/// <summary>While the tick clock moves later its ticks come this much further apart: 5%, too little to see.</summary>
	private const double SlewRate = 0.05;

	/// <summary>
	/// 0.25.18: moves this PC's tick clock <paramref name="ms"/> later, gradually (<see cref="SlewRate"/>): the ticks
	/// after it are due that much later than they were (<see cref="ClockSync"/>). Returns how long the move takes (ms).
	/// </summary>
	public static double Slew(double ms)
	{
		if (ms <= 0.0)
		{
			return 0.0;
		}
		if (_slewMs <= 0.0)
		{
			_slewAt = _wall.Elapsed.TotalMilliseconds;
		}
		_slewMs += ms;
		return _slewMs / SlewRate;
	}

	/// <summary>Stop the tick clock. Only a fresh anchor on resume starts the margin settling period.</summary>
	internal static void ResetPacing()
	{
		SetPacingAnchor(-1.0, double.PositiveInfinity);
	}

	private static void SetPacingAnchor(double start, double sampleFrom)
	{
		_accumulatorStart = start;
		_ticksSinceAnchor = 0L;
		_slewMs = 0.0;
		_slewAt = 0.0;
		ClockSync.ResetWindow(sampleFrom);
		ClientSim.ResetTiming();
	}

	/// <summary>Wall time on the pacing clock (ms).</summary>
	public static double WallMs => _wall.Elapsed.TotalMilliseconds;

	/// <summary>Timing statistics (logged by Diag every 10 s).</summary>
	public static long TicksRun;

	public static double LastTickMs;

	public static double AvgTickMs;

	public static double MaxTickMs;

	public static double LockWaitMs;

	public static double TickMsSum;

	public static double ChecksumMsSum;

	/// <summary>Checksums taken so far (with <see cref="ChecksumMsSum"/>, so the stats can show the cost of one).</summary>
	public static long ChecksumsTaken;

	/// <summary>Per-phase tick time in ms, always on (cheap timestamp deltas; Diag shows the averages every 10 s).</summary>
	public static double PhaseSystemsMs;

	public static double PhaseLocalMs;

	public static double PhaseTilesMs;

	public static double PhaseSharedMs;

	public static double PhaseSpritesMs;

	public static double PhaseEventMs;

	public static double PhaseFinishMs;

	public static double PhasePathsMs;

	public static double PhaseInterpMs;

	/// <summary>0.25.16: the players' units' drawn state recorded for the frames (<see cref="ClientSim.AfterTick"/>).</summary>
	public static double PhaseClientSimMs;

	public static double PhaseAfterMs;

	public static double PhaseChecksumMs;

	/// <summary>Time spent running the final native step inline instead of overlapping the frame.</summary>
	public static double PhasePhysicsWaitMs;

	/// <summary>The rest of the tick's parts, for the performance panel: the final physics step's end, the trace block,
	/// and each after-tick hook (<see cref="PhaseAfterMs"/> is their sum).</summary>
	public static double PhasePhysicsEndMs;

	public static double PhaseTraceMs;

	public static double PhaseOwnersMs;

	public static double PhaseTelescopeMs;

	public static double PhaseColoniesMs;

	public static double PhaseWavesMs;

	public static double PhaseMayorsMs;

	public static double PhaseTeamMs;

	/// <summary>Shared units updated, summed over the ticks.</summary>
	public static long PhaseSharedUnits;

	/// <summary>The tick's timed parts in order, for the performance panel (<see cref="ReadPhases"/> gives their sums).</summary>
	internal static readonly string[] PhaseNames = new string[19]
	{
		"physics end", "systems start", "local entities", "unit tiles", "units", "sprites", "game event", "systems finish", "pathfinding", "positions",
		"client sim", "trace", "owners", "telescope", "colonies", "waves", "mayors", "team panel", "checksum"
	};

	/// <summary>The sums of <see cref="PhaseNames"/>' parts in ms since the start.</summary>
	internal static void ReadPhases(double[] into)
	{
		into[0] = PhasePhysicsEndMs;
		into[1] = PhaseSystemsMs;
		into[2] = PhaseLocalMs;
		into[3] = PhaseTilesMs;
		into[4] = PhaseSharedMs;
		into[5] = PhaseSpritesMs;
		into[6] = PhaseEventMs;
		into[7] = PhaseFinishMs;
		into[8] = PhasePathsMs;
		into[9] = PhaseInterpMs;
		into[10] = PhaseClientSimMs;
		into[11] = PhaseTraceMs;
		into[12] = PhaseOwnersMs;
		into[13] = PhaseTelescopeMs;
		into[14] = PhaseColoniesMs;
		into[15] = PhaseWavesMs;
		into[16] = PhaseMayorsMs;
		into[17] = PhaseTeamMs;
		into[18] = PhaseChecksumMs;
	}

	/// <summary>Adds the time since <paramref name="since"/> to <paramref name="sum"/> and returns now.</summary>
	private static long Lap(ref double sum, long since)
	{
		long now = Stopwatch.GetTimestamp();
		sum += (now - since) * _msPerTimestamp;
		return now;
	}

	/// <summary>Entities updated in the tick's local pass, and how many of them were plain scenery (no update of their own).</summary>
	public static long PhaseLocalEntities;

	public static long PhaseLocalPlain;

	public static long TicksTimed;

	public static int LastEntityCount;

	/// <summary>The last frame couldn't run its tick because the other player's commands hadn't arrived.</summary>
	public static bool Stalled;

	/// <summary>The tick whose deferred work last ran (the session checks it before taking state between ticks).</summary>
	public static long DeferredRanFor = -1L;

	/// <summary>0.12.4: after a repair both games rebuild the physics space at this tick (as at tick 0), so the
	/// repaired bodies' native order and contacts are the same on both.</summary>
	/// <summary>0.12.4: a tick at which the physics space is rebuilt in canonical order (both PCs, after a repair).</summary>
	public static long RebuildPhysicsAt = -1L;

	public static long StallFrames;

	private static long _frameNo;

	/// <summary>--fields-active: each entity's last position, to find the ones that moved.</summary>
	private static readonly Dictionary<ulong, PointF> _lastPos = new Dictionary<ulong, PointF>();

	private static volatile bool _detail;

	/// <summary>Our own handle survives the engine's wait and clearing of TaskLogic. Only the main thread publishes a result.</summary>
	private static volatile Task<(List<NetCommand> Commands, ulong? Hash, Exception Error)> _tickTask;

	/// <summary>A failed tick cannot be retried: its commands or part of its state may already have been applied.</summary>
	private static volatile Exception _failure;

	/// <summary>This tick's shared units (ZXEntity, not private): the ones whose updates must be deterministic.</summary>
	private static readonly List<DXEntity> _shared = new List<DXEntity>();

	private static readonly Comparison<DXEntity> _byId = (DXEntity a, DXEntity b) => a.ID.CompareTo(b.ID);

	private static readonly Dictionary<Type, string> _sysNames = new Dictionary<Type, string>();

	/// <summary>A tick task is running.</summary>
	public static volatile bool InTick;

	/// <summary>Test update orders (--update-order): 0 = by id, 1 = reverse, 2 = shuffled per tick, 3 = tiles.</summary>
	private static int[] _perm = new int[0];

	private static int _orderMode = -1;

	private static ulong _orderSeed;

	/// <summary>
	/// The multi-core simulation's tiles: the map is cut into TileCells x TileCells-cell tiles, coloured in a TileK x TileK
	/// pattern. Tiles of one colour are at least (TileK-1) tiles apart, so units in them can't affect each other within a
	/// tick and they can update in parallel; the colours run one after another.
	/// </summary>
	public static int TileCells = 16;

	public static int TileK = 3;

	private static bool _tileRev;

	public static int TilesUsed;

	public static int TileMax;

	private static int[] _tileOf = new int[0];

	private static DXEntity[] _tileEnts = new DXEntity[0];

	private static readonly int[] _tileCount = new int[4096];

	private static readonly int[] _tileFill = new int[4096];

	private static TilePhase.Tile[][] _colourTiles = new TilePhase.Tile[0][];

	private static int[] _colourCount = new int[0];

	private static TilePhase.Tile[] _allTiles = new TilePhase.Tile[0];

	private static int _allCount;

	private static int[] _runOrder = new int[0];

	/// <summary>The 2 x 2 grouping used for the "near" passes (sprite steps, interpolation), which touch only the unit itself.</summary>
	private static readonly TilePhase.Tile[][] _groupTiles = new TilePhase.Tile[4][]
	{
		new TilePhase.Tile[0],
		new TilePhase.Tile[0],
		new TilePhase.Tile[0],
		new TilePhase.Tile[0]
	};

	private static readonly int[] _groupCount = new int[4];

	private static readonly TilePhase.Tile[] _keyTile = new TilePhase.Tile[4096];

	private static int _tilesEnts;

	private static long _tilesTick = -1L;

	private static readonly Action<DXEntity> _tileUpdate = delegate(DXEntity e)
	{
		// mc14: while an entity updates, its owner acts (what it makes is theirs)
		int saved = (Ownership.On ? Ownership.EnterEntity(e) : 0);
		long t = (Perf.SampleTick ? Stopwatch.GetTimestamp() : 0);
		try
		{
			Engine.EntityUpdate(e);
		}
		finally
		{
			if (t != 0)
			{
				Perf.Entity(e, Stopwatch.GetTimestamp() - t);
			}
			if (Ownership.On)
			{
				Ownership.Restore(saved);
			}
		}
	};

	private static readonly Action<DXEntity> _tileInterp = InterpolateOne;

	private static readonly Comparer<DXEntity> _byIdCmp = Comparer<DXEntity>.Create((DXEntity a, DXEntity b) => a.ID.CompareTo(b.ID));

	// Within a tile, units update in id order.
	private static readonly Action<int> _sortTile = delegate(int i)
	{
		TilePhase.Tile tile = _allTiles[i];
		if (tile.Count > 1)
		{
			// 0.18.0: the units mostly arrive in id order already (the list keeps the canonical id order and new units get
			// higher ids): check first, and only sort a tile that isn't. Same result (ids are unique).
			DXEntity[] a = _tileEnts;
			int start = tile.Start;
			int end = start + tile.Count;
			ulong prev = a[start].ID;
			int k = start + 1;
			while (k < end)
			{
				ulong id = a[k].ID;
				if (id < prev)
				{
					break;
				}
				prev = id;
				k++;
			}
			if (k < end)
			{
				Array.Sort(a, start, tile.Count, _byIdCmp);
			}
		}
	};

	/// <summary>The entity list is classified in chunks of 2048 on worker threads: shared units vs local entities.</summary>
	private const int Chunk = 2048;

	private static DXEntity[][] _chunkShared = new DXEntity[0][];

	private static DXEntity[][] _chunkLocal = new DXEntity[0][];

	private static int[] _chunkSharedN = new int[0];

	private static int[] _chunkLocalN = new int[0];

	private static int[] _chunkPlainN = new int[0];

	private static List<DXEntity> _classifyList;

	private static int _classifyCount;

	// Plain local entities are done here at once; the others are updated afterwards, on the tick thread.
	private static readonly Action<int> _classify = delegate(int ci)
	{
		int num = ci * 2048;
		DXEntity[] shared = _chunkShared[ci] ?? (_chunkShared[ci] = new DXEntity[2048]);
		DXEntity[] local = _chunkLocal[ci] ?? (_chunkLocal[ci] = new DXEntity[2048]);
		Engine.ClassifyChunk(_classifyList, num, Math.Min(_classifyCount, num + 2048), shared, local, out _chunkSharedN[ci], out _chunkLocalN[ci], out _chunkPlainN[ci]);
	};

	private static int ThreadsWanted
	{
		get
		{
			if (Config.Current.Parallel <= 0)
			{
				return Config.AutoThreads;
			}
			return Config.Current.Parallel;
		}
	}

	/// <summary>
	/// 0.14.0 (cross-play): the Steam engine's DXBehaviour&lt;T&gt; static constructor draws one number from the engine's
	/// global random (GOG's doesn't). It normally runs while the level loads; running it here, before the simulation
	/// starts, makes sure it can never run inside a tick, where that draw would come from the shared stream on Steam only.
	/// </summary>
	private static void InitBehaviourType()
	{
		try
		{
			Type t = typeof(DXBehaviour<>).MakeGenericType(G.T("ZX.Behaviours.BData"));
			System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(t.TypeHandle);
		}
		catch (Exception e)
		{
			Log.Warn("Behaviour type initialisation: " + e.Message);
		}
	}

	/// <summary>
	/// 0.14.1 (cross-play diagnostics): behaviour-tree nodes are numbered in creation order (DXNode: count * 10000 +
	/// name hash) and units' AI state saves those numbers, so both builds must number them alike. Logs the count and a
	/// hash of (id, name) and writes the table to behaviour-nodes-&lt;build&gt;.txt beside the log, for comparing the two PCs.
	/// </summary>
	private static void LogBehaviourNodes()
	{
		try
		{
			var nodes = new List<KeyValuePair<uint, string>>();
			foreach (KeyValuePair<uint, DXNode> kv in DXNode.DicNodeByID)
			{
				nodes.Add(new KeyValuePair<uint, string>(kv.Key, kv.Value?.Name ?? ""));
			}
			nodes.Sort((a, b) => a.Key.CompareTo(b.Key));
			ulong h = 14695981039346656037uL;
			var sb = new System.Text.StringBuilder();
			foreach (var kv in nodes)
			{
				string line = kv.Key + "\t" + kv.Value;
				sb.AppendLine(line);
				foreach (char c in line)
				{
					h ^= c;
					h *= 1099511628211uL;
				}
			}
			Log.Info($"Behaviour nodes: {nodes.Count}, table hash {h:X16} (must match the other PC in a cross-play game)");
			string dir = System.IO.Path.GetDirectoryName(Log.FilePath);
			if (!string.IsNullOrEmpty(dir))
			{
				System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "behaviour-nodes-" + ModInfo.Build.Id + ".txt"), sb.ToString());
			}
		}
		catch (Exception e)
		{
			Log.Warn("Behaviour node table: " + e.Message);
		}
	}

	/// <summary>Starts the driver for a new lockstep session at tick 0: game time anchored, AI iteration counter reset, shared randoms registered, canonical order applied.</summary>
	public static void Begin(DXGame g)
	{
		Engine.WaitForGameLogic.Invoke(g, null);
		PhysicsStep.Reset();
		_failure = null;
		DeferredRanFor = -1L;
		ClientSim.Reset();
		// A native fault disables the canonical rebuild only for the session it happened in.
		PhysicsRebuild.Faulted = false;
		_physicsDoneFor = -1L;
		InitBehaviourType();
		LogBehaviourNodes();
		_baseGameTime = g.GameTime;
		DXGame.LastGameTimeIAUpdate = g.GameTime;
		DXPhysicWorld.LastGameTimeUpdatePhysics = g.GameTime;
		SimContext.Tick = 0L;
		SimContext.Active = true;
		Log.Info($"AI iteration was {g.IAIterationInt}; resetting to 0");
		g.IAIteration = 0L;
		g.IAIterationInt = 0;
		TickScale.Begin();
		Log.Info(TickRate == Config.DefaultTickRate
			? "Tick rate: 30 a second (the game's own)"
			: $"Tick rate: {TickRate} a second ({TickMs:0.##} ms of game time per tick; the game's per-tick steps and every-N-ticks work keep its own pace)");
		ClockSync.Reset();
		ResetPacing();
		TicksRun = 0L;
		RegisterSharedRandoms();
		Canonical.Apply(g);
		if (Session.Instance?.Coop == true)
		{
			LogGraphicsSettings(g);
		}
		LogLocalEntities(g);
		Trace.Enabled = Config.Current.Verbose || Config.Current.DrawTrace;
		RenderCheck.Every = (Config.Current.Verbose ? 15 : 0);
		Trace.Clear();
		FieldTrace.Clear();
		if (Config.Current.Verbose)
		{
			List<DXEntity> list = new List<DXEntity>();
			foreach (DXEntity item in Engine.Entities(g))
			{
				if (item != null && !item.Disposed && !SimContext.IsPrivate(item.ID) && Hud.ZXEntityType.IsInstanceOfType(item))
				{
					list.Add(item);
				}
			}
			list.Sort(_byId);
			FieldTrace.Record(-1L, list);
		}
		Log.Info($"Driver begin at GameTime {g.GameTime:0.###}");
		LevelStats.Begin();
		SimContext.ResetIdTrace();
	}

	/// <summary>The game's current configuration object (its graphics settings), or null if this build's game type isn't there.</summary>
	private static object GameConfiguration(DXGame g)
	{
		try
		{
			PropertyInfo property = g.GetType().GetProperty("Configuration", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			return property?.GetValue(g, null);
		}
		catch
		{
			return null;
		}
	}

	/// <summary>A named setting of the game's configuration as text; "unknown" if this build doesn't have it.</summary>
	private static string ConfigurationValue(object configuration, string name)
	{
		try
		{
			object value = configuration?.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(configuration, null);
			return (value == null) ? "unknown" : value.ToString();
		}
		catch
		{
			return "unknown";
		}
	}

	/// <summary>Co-op: log once the graphics settings that make this PC's local scenery (grass, trees, effects). It is
	/// what the other PCs don't have and what this one spends its tick time on.</summary>
	private static void LogGraphicsSettings(DXGame g)
	{
		object configuration = GameConfiguration(g);
		if (configuration == null)
		{
			Log.Info("Graphics: unknown (the game's configuration isn't there)");
			return;
		}
		Log.Info($"Graphics: grass quality {ConfigurationValue(configuration, "GrassQuality")}, shader quality {ConfigurationValue(configuration, "ShaderQuality")}, texture quality {ConfigurationValue(configuration, "TextureQuality")}");
	}

	/// <summary>Diagnostics: this PC's local entities - the ones the driver doesn't share or checksum (private ids,
	/// and anything that isn't a ZX entity: scenery and effects) - and the five most common of their types. Logged
	/// once at lockstep begin, next to the canonical order line, to explain a PC's extra entities and tick cost.</summary>
	private static void LogLocalEntities(DXGame g)
	{
		try
		{
			int local = 0;
			int shared = 0;
			Dictionary<string, int> byType = new Dictionary<string, int>();
			foreach (DXEntity entity in Engine.Entities(g))
			{
				if (entity == null || entity.Disposed || Engine.FreeingToPool(entity))
				{
					continue;
				}
				if (Hud.ZXEntityType.IsInstanceOfType(entity) && !SimContext.IsPrivate(entity.ID))
				{
					shared++;
					continue;
				}
				local++;
				string type = G.ReadableTypeName(entity.GetType()) ?? entity.GetType().Name;
				byType.TryGetValue(type, out int count);
				byType[type] = count + 1;
			}
			string top = string.Join(", ", byType.OrderByDescending((KeyValuePair<string, int> kv) => kv.Value).ThenBy((KeyValuePair<string, int> kv) => kv.Key, StringComparer.Ordinal).Take(5).Select((KeyValuePair<string, int> kv) => kv.Key + " " + kv.Value));
			Log.Info((top.Length == 0) ? $"Local entities: 0, shared {shared}" : $"Local entities: {local} ({top}), shared {shared}");
		}
		catch (Exception e)
		{
			Log.Warn("Local entities: " + e.Message);
		}
	}

	/// <summary>The engine's and game's global DXRandoms: their draws in a tick come from the session's main stream.</summary>
	private static void RegisterSharedRandoms()
	{
		List<DXRandom> list = new List<DXRandom>();
		try
		{
			Type type = G.T("ZX.Behaviours.BData");
			Add(typeof(DXBehaviour<>).MakeGenericType(type).GetProperty("GlobalRandom").GetValue(null));
		}
		catch (Exception ex)
		{
			Log.Warn("Behaviour random: " + ex.Message);
		}
		Add(DXScene.GlobalRandom);
		Add(AccessTools.Field(typeof(DXHelper_Random), "_Random")?.GetValue(null));
		Add(Patches.BehaviourRandom);
		Add(Patches.HelperRandom);
		Add(DXHelper_Random.Random);
		Add(AccessTools.Field(typeof(DXGuid), "_Random")?.GetValue(null));
		Add(DXLevel.Current?.Random);
		try
		{
			object obj = G.M("ZX.ZXGameState::smethod_0").Invoke(null, null);
			Add(obj?.GetType().GetProperty("Random")?.GetValue(obj));
		}
		catch
		{
		}
		SimContext.SetShared(list);
		Log.Info("Deterministic shared randoms: " + list.Count);
		void Add(object o)
		{
			if (o is DXRandom item)
			{
				list.Add(item);
			}
		}
	}

	/// <summary>The most ticks a paced game runs in one frame to catch up with its clock (a slow frame rate, a hitch): 4 at
	/// 30 a second, and as many more as a higher tick rate needs to keep up at the same frame rates.</summary>
	private static int MaxTicksPerFrame => Math.Max(4, (4 * TickRate + 29) / 30);

	/// <summary>Keep up to 200 ms of recoverable wall-clock debt. Never advance the input or game tick to pay it.</summary>
	private const double MaxDebtMs = 200.0;

	private static double NextDueMs => _accumulatorStart + _ticksSinceAnchor * TickMs;

	/// <summary>One admission horizon per frame, even if the driver waits for several tasks during this frame.</summary>
	private static double _frameStartMs;

	private static double _framePeriodMs;
	private static double _frameWorkMs;

	/// <summary>Advance the wall clock once, not while catching up. Return this frame's deadline for extra ticks.</summary>
	private static double BeginPacedFrame()
	{
		double now = WallMs;
		double interval = now - _frameStartMs;
		_frameStartMs = now;
		if (_accumulatorStart < 0.0)
		{
			_framePeriodMs = 0.0;
		}
		else
		{
			// Learn the drawing cadence. Don't let a costly catch-up batch teach us to make every batch longer.
			if (_framePeriodMs == 0.0 || interval < _framePeriodMs || _frameWorkMs < 0.8 * interval)
			{
				double sample = Math.Min(interval, 100.0);
				_framePeriodMs += (_framePeriodMs == 0.0 ? 1.0 : 0.125) * (sample - _framePeriodMs);
			}
			if (_slewMs > 0.0)
			{
				double take = Math.Min(_slewMs, SlewRate * Math.Max(0.0, Math.Min(100.0, now - _slewAt)));
				_slewAt = now;
				_slewMs -= take;
				_accumulatorStart += take;
			}
			double excess = now - NextDueMs - MaxDebtMs;
			if (excess > 0.0)
			{
				// Trim only the excess after a long hitch. The current slew and the client's interpolation
				// history survive sustained overload; old commit margins no longer describe this clock.
				_accumulatorStart += excess;
				ClockSync.ResetWindow(now);
			}
		}
		_frameWorkMs = 0.0;
		// A slow display can need a fractional number of ticks per frame. Allow rounding up by one tick
		// (at most 25 ms), not an ever-growing batch. A single due tick is never rejected for its cost.
		return now + Math.Min(100.0, Math.Max(50.0, _framePeriodMs + Math.Min(TickMs, 25.0)));
	}

	/// <summary>Test (--fps-cap): when the next frame may start (wall ms; -1 = not yet).</summary>
	private static double _nextFrameMs = -1.0;

	/// <summary>Test (--tick-cost): logged once, when the extra tick cost is first applied.</summary>
	private static bool _tickCostLogged;

	/// <summary>Test (--fps-cap N): holds the frame so the game draws at most N frames a second, as a slower PC would.</summary>
	private static void CapFrames()
	{
		int cap = Config.Current.FpsCap;
		if (cap <= 0)
		{
			return;
		}
		if (_nextFrameMs < 0.0)
		{
			Peer.FineTimer();
			Log.Info($"TEST: frames capped at {cap} a second");
		}
		double period = 1000.0 / cap;
		double now = _wall.Elapsed.TotalMilliseconds;
		// after a long frame (loading) start over rather than run frames back to back to catch up
		if (_nextFrameMs < 0.0 || now - _nextFrameMs > 4.0 * period)
		{
			_nextFrameMs = now;
		}
		if (_nextFrameMs > now)
		{
			Thread.Sleep((int)Math.Ceiling(_nextFrameMs - now));
		}
		_nextFrameMs += period;
	}

	/// <summary>Called every frame instead of the engine's game logic: session housekeeping, then as many ticks as are due (a fast replay runs several per frame).</summary>
	public static void OnFrame(DXGame g)
	{
		CapFrames();
		// 0.17.0: a native physics step started last frame is joined first. 0.17.1: its end (the new positions into the
		// units) runs at the start of the tick task, under the logic lock, so a frame never draws the un-interpolated
		// post-step positions (that showed as moving units jittering).
		Session instance = Session.Instance;
		long t = Perf.T;
		try
		{
			if (_physicsBeforeStage != 0)
			{
				RecoverAbandonedPhysicsBefore(TicksRun);
			}
			CheckFailure();
			JoinTick();
			PhysicsStep.Join();
			if (PhysicsStep.Pending && !Session.LockstepRunning)
			{
				PhysicsStep.Reset();
			}
		}
		catch (Exception error)
		{
			Fail(instance, error);
			return;
		}
		Perf.Add(Perf.F.PhysicsJoin, t);
		t = Perf.T;
		instance.Pump();
		Perf.Add(Perf.F.Pump, t);
		instance.LateUpdate();
		if (_failure != null && Session.LockstepRunning)
		{
			Fail(instance, _failure);
			return;
		}
		ILockstep @lock = instance.Lock;
		if (!Session.LockstepRunning || @lock == null)
		{
			if (_accumulatorStart >= 0.0)
			{
				ResetPacing();
			}
		}
		else
		{
			// Only in a level (not in a menu scene).
			if (!(DXScene.Current?.RootObject is DXIsometricGridObject))
			{
				return;
			}
			if (instance.Replaying && Config.Current.LiveInput)
			{
				LiveInput.Frame();
			}
			int framesPerTick = Config.Current.FramesPerTick;
			if (instance.Unpaced && framesPerTick > 1 && ++_frameNo % framesPerTick != 0L)
			{
				return;
			}
			// The simulation keeps its own clock, not the frame rate: a paced game runs every tick that is due this
			// frame (up to MaxTicksPerFrame), so a PC drawing 20 frames a second still runs 30 ticks - before, one tick per
			// frame held it (and, through the lockstep, every player) to its frame rate.
			bool paced = !instance.Unpaced;
			int limit = paced ? MaxTicksPerFrame : Math.Max(1, Config.Current.TicksPerFrame);
			bool serialize = Config.Current.SerializeTicks;
			bool ran = false;
			t = Perf.T;
			try
			{
				double deadline = paced ? BeginPacedFrame() : 0.0;
				for (int i = 0; i < limit; i++)
				{
					// Read cost only between workers. A slow first tick shouldn't get a second just because
					// the moving average started at zero.
					double cost = paced ? Math.Max(LastTickMs, AvgTickMs) : 0.0;
					if (!Step(g, instance, @lock))
					{
						break;
					}
					ran = true;
					bool more = i + 1 < limit && (!paced || (_accumulatorStart >= 0.0 && NextDueMs < _frameStartMs));
					// If a second tick won't fit, draw over this one instead of waiting for it just to find out.
					if (!serialize && (!more || (paced && WallMs + 2.0 * cost > deadline)))
					{
						if (paced)
						{
							_frameWorkMs = cost; // the one task left to overlap the frame
						}
						break;
					}
					long tw = Perf.T;
					Engine.WaitForGameLogic.Invoke(g, null);
					JoinTick();
					Perf.Add(Perf.F.TickWait, tw);
					if (!more || !Session.LockstepRunning || instance.Lock != @lock
						|| (paced && WallMs + Math.Max(LastTickMs, AvgTickMs) > deadline))
					{
						break;
					}
				}
				if (paced && ran)
				{
					_frameWorkMs += WallMs - _frameStartMs;
				}
			}
			catch (Exception error)
			{
				Fail(instance, error);
				return;
			}
			Perf.Add(Perf.F.Ticks, t);
			// The network sends at the tick rate: what this tick committed (and everything held since the last tick)
			// goes out now, one write per peer.
			if (ran)
			{
				t = Perf.T;
				Peer.FlushAll();
				Perf.Add(Perf.F.Flush, t);
			}
		}
	}

	/// <summary>The entities the field dump covers this tick: the player's own, plus (--fields-active) every unit that moved.</summary>
	private static HashSet<ulong> PlayerScope(DXGame g)
	{
		bool fieldsActive = Config.Current.FieldsActive;
		HashSet<ulong> hashSet = new HashSet<ulong>();
		bool flag = fieldsActive && _lastPos.Count == 0;
		foreach (DXEntity item in Engine.Entities(g))
		{
			if (item == null || item.Disposed)
			{
				continue;
			}
			if (Trace.IsPlayerEntity(item))
			{
				hashSet.Add(item.ID);
			}
			else
			{
				if (!fieldsActive || !Hud.ZXEntityType.IsInstanceOfType(item) || SimContext.IsPrivate(item.ID))
				{
					continue;
				}
				PointF position = item.Position;
				if (!_lastPos.TryGetValue(item.ID, out var value) || value != position)
				{
					if (!flag)
					{
						hashSet.Add(item.ID);
					}
					_lastPos[item.ID] = position;
				}
			}
		}
		return hashSet;
	}

	/// <summary>
	/// Tries to start the next tick. In order: between-ticks events and deferred work due before it, pause and pacing
	/// checks, the lockstep check (every player's commands for the tick are here), then the tick's commands run (each with
	/// its own reseed) and the tick itself is started as the engine's logic task. False if no tick could start.
	/// </summary>
	private static bool Step(DXGame g, Session s, ILockstep ls)
	{
		long i = ls.NextTick;
		// 0.24.2: the game is over (on every PC after the same tick): no tick after it runs
		if (EndGame.Stops(i))
		{
			if (_accumulatorStart >= 0.0)
			{
				ResetPacing();
			}
			Stalled = false;
			return false;
		}
		// Publish the boundary only after the previous checksum and all work due at i have run. A pause, a
		// repair hold or an async physics step can leave us at this same boundary for several frames.
		long since;
		if (DeferredRanFor != i)
		{
			SimContext.Tick = i;
			since = (Profiler.On ? Profiler.T : 0);
			long tb = Perf.T;
			s.BetweenTicks(i, 1);
			if (Profiler.On)
			{
				Profiler.Add(17, since);
				since = Profiler.T;
			}
			Deferred.RunDue(i);
			if (!Session.LockstepRunning || s.Lock != ls)
			{
				return false;
			}
			DeferredRanFor = i;
			if (Profiler.On)
			{
				Profiler.Add(16, since);
			}
			Perf.Add(Perf.F.TickBetween, tb);
		}
		if (g.Paused || (ls is Lockstep held && i >= held.HoldAt))
		{
			if (_accumulatorStart >= 0.0)
			{
				ResetPacing();
			}
			Stalled = false;
			return false;
		}
		if (!s.Unpaced)
		{
			if (_accumulatorStart < 0.0)
			{
				double now = WallMs;
				SetPacingAnchor(now, now);
				return false;
			}
			if (NextDueMs >= _frameStartMs)
			{
				return false;
			}
		}
		if (!ls.CanRun(i))
		{
			Stalled = true;
			StallFrames++;
			return false;
		}
		// The client waits for state the host sends with this tick (command kind 4) before running it.
		if (!s.IsHost && ls.Has(i, 4) && !s.HasTickState(i))
		{
			Stalled = true;
			StallFrames++;
			return false;
		}
		Stalled = false;
		// 0.17.0: tick i's physics (the canonical rebuild when due, then its steps) runs now, before its commands. With
		// async physics the native step runs on a worker thread during this frame and the tick starts next frame.
		if (_physicsDoneFor != i)
		{
			long tp = Perf.T;
			bool later = PhysicsBefore(g, s, i);
			Perf.Add(Perf.F.TickPhysics, tp);
			if (later)
			{
				return false;
			}
		}
		since = (Profiler.On ? Profiler.T : 0);
		long tc = Perf.T;
		s.BetweenTicks(i, 2);
		if (Profiler.On)
		{
			Profiler.Add(17, since);
			since = Profiler.T;
		}
		LevelStats.Tick();
		if (Profiler.On)
		{
			Profiler.Add(15, since);
		}
		Perf.Add(Perf.F.ColonyStats, tc);
		Config current = Config.Current;
		bool flag = current.Verbose && current.InDetailWindow(i);
		if (flag != _detail && current.FieldsEvery <= 1)
		{
			Log.Info(string.Format("Verbose detail {0} from tick {1}", flag ? "on" : "off", i));
		}
		_detail = flag;
		Trace.Enabled = flag || current.DrawTrace;
		Trace.DrawSites = flag;
		RenderCheck.Every = (flag ? 15 : 0);
		HashSet<ulong> hashSet = ((current.Verbose && current.FieldsPlayer && (flag || current.FieldsActive)) ? PlayerScope(g) : null);
		Trace.PlayerScope = ((flag && current.FieldsPlayer) ? hashSet : null);
		RenderCheck.BeforeTick(i);
		Trace.BeginTick(i);
		double num2 = _baseGameTime + (double)i * TickMs;
		g.GameTime = num2;
		DXGame.LastGameTimeIAUpdate = num2;
		since = (Profiler.On ? Profiler.T : 0);
		long tcmd = Perf.T;
		List<NetCommand> list = ls.Take(i);
		Volatile.Write(ref NetLog.Tick, i);
		// This player's commands for tick i + delay are final now: send them to the others.
		(long, List<NetCommand>) tuple = ls.CommitFor(i);
		if (tuple.Item1 >= 0)
		{
			s.SendCommit(tuple.Item1, tuple.Item2);
		}
		foreach (NetCommand item in list)
		{
			using (SimContext.Enter())
			{
				// Each command's random stream: key 0xC0DE0000 + sequence, player.
				SimContext.Reseed(3235774464uL + (ulong)item.Seq, item.Player);
				Replay.Execute(item, s.Me);
			}
			Deferred.RunDue(i);
		}
		if (Profiler.On)
		{
			Profiler.Add(14, since);
		}
		Perf.Add(Perf.F.TickCommands, tcmd);
		// 0.25.18: how long before this tick was due the other player's commit for it came in (the tick clocks' margin)
		if (!s.Unpaced && _accumulatorStart >= 0.0 && ls is Lockstep two && !two.Solo && two.RemoteArrival(i, out double arrived))
		{
			ClockSync.OnTick(NextDueMs, arrived, WallMs);
		}
		_ticksSinceAnchor++;
		StartTick(g, i, list);
		return true;
	}

	// Keep a real engine logic task even for serialized and intermediate ticks. Save callbacks observe that
	// handle, and logic has its own thread-local simulation context and CPU accounting. Isolate the capture
	// here so frames waiting on the clock or commands don't allocate a closure.
	private static void StartTick(DXGame g, long i, List<NetCommand> list)
	{
		_tickTask = Task.Run(() => RunTick(g, i, list));
		Engine.TaskLogic(g) = _tickTask;
	}

	private static void InterpolatePositions(List<DXEntity> shared)
	{
		for (int i = 0; i < shared.Count; i++)
		{
			InterpolateOne(shared[i]);
		}
	}

	/// <summary>A moving unit's position from its physics body at the end of the tick (the engine did this per frame).</summary>
	private static void InterpolateOne(DXEntity e)
	{
		if (!e.Disposed && e.PhysicalType == DXBodyType.Dynamic)
		{
			DXPhysicBody body = e.Body;
			if (body != null && body.Handle != IntPtr.Zero)
			{
				e.Position = body.InterpolatedPosition;
			}
		}
	}

	private static string SysName(object sys)
	{
		Type type = sys.GetType();
		if (!_sysNames.TryGetValue(type, out var value))
		{
			Dictionary<Type, string> sysNames = _sysNames;
			string obj = G.ReadableTypeName(type) ?? type.FullName;
			value = obj;
			sysNames[type] = obj;
		}
		return value;
	}

	/// <summary>Only local scenery and effects may fail independently of the shared tick.</summary>
	private static void Update(DXEntity e, bool shared = false)
	{
		bool own = Ownership.On;
		int saved = (own ? Ownership.EnterEntity(e) : 0);
		long t = 0L;
		try
		{
			if (Profiler.Sample)
			{
				Engine.EntityUpdateProfiled(e, shared);
			}
			else
			{
				t = (Perf.SampleTick ? Stopwatch.GetTimestamp() : 0);
				Engine.EntityUpdate(e);
				if (t != 0)
				{
					Perf.Entity(e, Stopwatch.GetTimestamp() - t);
				}
			}
		}
		catch (Exception e2) when (!shared)
		{
			if (TicksRun % 300 == 0L)
			{
				Log.Error("Local entity update " + e.GetType().Name, e2);
			}
		}
		finally
		{
			if (own)
			{
				Ownership.Restore(saved);
			}
		}
	}

	/// <summary>The update order of this tick's shared units for the test orders (null = id order).</summary>
	private static int[] OrderFor(long tick, int count)
	{
		if (_orderMode < 0)
		{
			string text = Config.Current.UpdateOrder ?? "";
			_orderMode = ((text == "reverse") ? 1 : (text.StartsWith("shuffle") ? 2 : (text.StartsWith("tiles") ? 3 : 0)));
			if (_orderMode == 3 && OrderFree.On)
			{
				// Tile workers update concurrently, so which damage counts as "fresh" would depend on thread timing.
				Log.Warn("--order-free cannot be combined with tile updates: shared units are updated one by one in id order instead");
				_orderMode = 0;
			}
			if (_orderMode == 2)
			{
				int num = text.IndexOf(':');
				ulong.TryParse((num > 0) ? text.Substring(num + 1) : "1", out _orderSeed);
			}
			if (_orderMode == 3)
			{
				if (Config.Current.TileCells > 0)
				{
					TileCells = Config.Current.TileCells;
				}
				if (Config.Current.TileColours > 1)
				{
					TileK = Config.Current.TileColours;
				}
				Log.Info($"Tile updates: {TileCells}-cell tiles, {TileK}x{TileK} colours (tiles of one colour {(TileK - 1) * TileCells} cells apart)");
				int num2 = text.IndexOf(':');
				string text2 = ((num2 > 0) ? text.Substring(num2 + 1) : "");
				_tileRev = text2 == "rev";
				_orderSeed = 0uL;
				if (!_tileRev && text2 != "")
				{
					ulong.TryParse(text2, out _orderSeed);
				}
			}
			if (_orderMode != 0)
			{
				Log.Info("TEST: shared entities are updated in order '" + text + "' (not by id)");
			}
		}
		if (_orderMode == 0)
		{
			return null;
		}
		if (_perm.Length < count)
		{
			_perm = new int[count + 1024];
		}
		if (_orderMode == 3)
		{
			return null;
		}
		if (_orderMode == 1)
		{
			for (int i = 0; i < count; i++)
			{
				_perm[i] = count - 1 - i;
			}
			return _perm;
		}
		for (int j = 0; j < count; j++)
		{
			_perm[j] = j;
		}
		ulong num3 = (ulong)((long)_orderSeed * -7046029254386353131L + tick * -4658895280553007687L + 1);
		for (int num4 = count - 1; num4 > 0; num4--)
		{
			num3 += 11400714819323198485uL;
			ulong num5 = num3;
			long num6 = (long)(num5 ^ (num5 >> 30)) * -4658895280553007687L;
			long num7 = (num6 ^ (num6 >>> 27)) * -7723592293110705685L;
			int num8 = (int)((ulong)(num7 ^ (num7 >>> 31)) % (ulong)(num4 + 1));
			int num9 = _perm[num4];
			_perm[num4] = _perm[num8];
			_perm[num8] = num9;
		}
		return _perm;
	}

	/// <summary>Back to the default order and tile settings (a new session reads them from its recording).</summary>
	public static void ResetOrder()
	{
		_orderMode = -1;
		TileCells = 16;
		TileK = 3;
		_tileRev = false;
		_orderSeed = 0uL;
		TileMax = 0;
	}

	/// <summary>
	/// Sorts this tick's shared units into tiles by their cell (a counting sort into <see cref="_tileEnts"/>), lists each
	/// colour's tiles and the 2 x 2 groups, and sorts each tile by id.
	/// </summary>
	private static void BuildTiles(long tick)
	{
		int num = TileK * TileK;
		if (_colourTiles.Length != num)
		{
			_colourTiles = new TilePhase.Tile[num][];
			for (int i = 0; i < num; i++)
			{
				_colourTiles[i] = new TilePhase.Tile[0];
			}
			_colourCount = new int[num];
		}
		int count = _shared.Count;
		if (_tileOf.Length < count)
		{
			_tileOf = new int[count + 1024];
		}
		if (_tileEnts.Length < count)
		{
			_tileEnts = new DXEntity[count + 1024];
		}
		Array.Clear(_tileCount, 0, _tileCount.Length);
		int num2 = 0;
		for (int j = 0; j < count; j++)
		{
			Point cell = _shared[j].Cell;
			int num3 = Math.Max(0, cell.X) / TileCells;
			int num4 = Math.Max(0, cell.Y) / TileCells;
			if (num3 > 62)
			{
				num3 = 62;
			}
			if (num4 > 62)
			{
				num4 = 62;
			}
			// Tile key: x | y << 6 (at most 63 x 63 tiles; units beyond are put in the last row/column).
			int num5 = num3 | (num4 << 6);
			_tileOf[j] = num5;
			_tileCount[num5]++;
			if (num3 >= num2)
			{
				num2 = num3 + 1;
			}
			if (num4 >= num2)
			{
				num2 = num4 + 1;
			}
		}
		int num6 = 0;
		_allCount = 0;
		for (int k = 0; k < num; k++)
		{
			int num7 = 0;
			int num8 = k % TileK;
			for (int l = k / TileK; l < num2; l += TileK)
			{
				for (int m = num8; m < num2; m += TileK)
				{
					int num9 = m | (l << 6);
					int num10 = _tileCount[num9];
					if (num10 != 0)
					{
						TilePhase.Tile[] array = _colourTiles[k];
						if (num7 == array.Length)
						{
							Array.Resize(ref array, Math.Max(16, array.Length * 2));
							_colourTiles[k] = array;
						}
						TilePhase.Tile tile = array[num7] ?? (array[num7] = new TilePhase.Tile());
						tile.Key = num9;
						tile.Start = num6;
						tile.Count = num10;
						_tileFill[num9] = num6;
						num6 += num10;
						num7++;
						_keyTile[num9] = tile;
						if (num10 > TileMax)
						{
							TileMax = num10;
						}
						if (_allCount == _allTiles.Length)
						{
							Array.Resize(ref _allTiles, Math.Max(64, _allTiles.Length * 2));
						}
						_allTiles[_allCount++] = tile;
					}
				}
			}
			_colourCount[k] = num7;
		}
		TilesUsed = _allCount;
		Array.Clear(_groupCount, 0, 4);
		for (int n = 0; n < num2; n++)
		{
			for (int num11 = 0; num11 < num2; num11++)
			{
				int num12 = num11 | (n << 6);
				if (_tileCount[num12] != 0)
				{
					int num13 = (num11 & 1) | ((n & 1) << 1);
					int num14 = _groupCount[num13];
					TilePhase.Tile[] array2 = _groupTiles[num13];
					if (num14 == array2.Length)
					{
						Array.Resize(ref array2, Math.Max(16, array2.Length * 2));
						_groupTiles[num13] = array2;
					}
					array2[num14] = _keyTile[num12];
					_groupCount[num13] = num14 + 1;
				}
			}
		}
		for (int num15 = 0; num15 < count; num15++)
		{
			_tileEnts[_tileFill[_tileOf[num15]]++] = _shared[num15];
		}
		TilePhase.ParallelFor(_allCount, _sortTile, ThreadsWanted, TilePhase.Pass.Sort);
		_tilesEnts = count;
		_tilesTick = tick;
	}

	/// <summary>
	/// Runs <paramref name="body"/> on every shared unit, colour by colour; the tiles of one colour run in parallel
	/// (<see cref="TilePhase.RunColour"/>). The test orders reverse or shuffle the tiles within a colour - the result must not change.
	/// </summary>
	private static void RunPass(long tick, Action<DXEntity> body, TilePhase.Pass pass, bool near = false)
	{
		TilePhase.Tile[][] array = (near ? _groupTiles : _colourTiles);
		int[] array2 = (near ? _groupCount : _colourCount);
		for (int i = 0; i < array2.Length; i++)
		{
			int num = array2[i];
			if (num == 0)
			{
				continue;
			}
			if (_runOrder.Length < num)
			{
				_runOrder = new int[num + 64];
			}
			for (int j = 0; j < num; j++)
			{
				_runOrder[j] = j;
			}
			if (_tileRev)
			{
				Array.Reverse(_runOrder, 0, num);
			}
			else if (_orderSeed != 0L)
			{
				ulong num2 = (ulong)((long)_orderSeed * -7046029254386353131L + tick * -4658895280553007687L + i + 1);
				for (int num3 = num - 1; num3 > 0; num3--)
				{
					num2 += 11400714819323198485uL;
					ulong num4 = num2;
					long num5 = (long)(num4 ^ (num4 >> 30)) * -4658895280553007687L;
					long num6 = (num5 ^ (num5 >>> 27)) * -7723592293110705685L;
					int num7 = (int)((ulong)(num6 ^ (num6 >>> 31)) % (ulong)(num3 + 1));
					int num8 = _runOrder[num3];
					_runOrder[num3] = _runOrder[num7];
					_runOrder[num7] = num8;
				}
			}
			TilePhase.RunColour(array[i], num, _runOrder, _tileEnts, body, ThreadsWanted, pass);
		}
	}

	private static void ClearTiles()
	{
		if (_tilesEnts > 0)
		{
			Array.Clear(_tileEnts, 0, _tilesEnts);
		}
		_tilesEnts = 0;
	}

	/// <summary>Classifies the entity list on worker threads, collects the shared units in list order, then updates the local entities.</summary>
	private static int LocalPassParallel(List<DXEntity> ents, int count, out int plain)
	{
		int num = (count + 2048 - 1) / 2048;
		if (_chunkShared.Length < num)
		{
			Array.Resize(ref _chunkShared, num);
			Array.Resize(ref _chunkLocal, num);
			Array.Resize(ref _chunkSharedN, num);
			Array.Resize(ref _chunkLocalN, num);
			Array.Resize(ref _chunkPlainN, num);
		}
		_classifyList = ents;
		_classifyCount = count;
		TilePhase.ParallelFor(num, _classify, ThreadsWanted, TilePhase.Pass.Classify);
		_classifyList = null;
		for (int i = 0; i < num; i++)
		{
			DXEntity[] array = _chunkShared[i];
			int num2 = _chunkSharedN[i];
			for (int j = 0; j < num2; j++)
			{
				_shared.Add(array[j]);
				array[j] = null;
			}
		}
		int numLocal = 0;
		plain = 0;
		for (int k = 0; k < num; k++)
		{
			plain += _chunkPlainN[k];
			DXEntity[] array2 = _chunkLocal[k];
			int num3 = _chunkLocalN[k];
			for (int l = 0; l < num3; l++)
			{
				DXEntity dXEntity = array2[l];
				array2[l] = null;
				if (!dXEntity.Disposed && !Engine.FreeingToPool(dXEntity))
				{
					Update(dXEntity);
					numLocal++;
				}
			}
		}
		return numLocal;
	}

	/// <summary>The tick whose physics has run (rebuild and steps); -1 for none.</summary>
	private static long _physicsDoneFor = -1L;

	/// <summary>Repair must read a completed boundary, not the gap between a native step and its Post.</summary>
	internal static bool AtBoundary(long tick)
	{
		return _failure == null && _tickTask == null && !InTick && !PhysicsStep.Pending && _physicsBeforeStage == 0
			&& TicksRun == tick && DeferredRanFor == tick && _physicsDoneFor != tick;
	}

	private static void Fail(Session session, Exception error)
	{
		_failure ??= error;
		session.SimulationFailed(TicksRun, _failure);
	}

	/// <summary>Join before any session pump, subsequent tick or save. Take advances the input cursor, not the
	/// completed tick count. Only a successful worker result can reach the recording or the next boundary.</summary>
	private static void JoinTick(bool observeOnly = false)
	{
		var task = _tickTask;
		if (task == null)
		{
			return;
		}
		if (observeOnly && !task.IsCompleted)
		{
			throw new InvalidOperationException("Game logic is still running");
		}
		(List<NetCommand> Commands, ulong? Hash, Exception Error) result;
		try
		{
			result = task.GetAwaiter().GetResult();
			if (result.Error != null)
			{
				ExceptionDispatchInfo.Capture(result.Error).Throw();
			}
		}
		catch (Exception error)
		{
			_failure ??= error;
			throw;
		}
		finally
		{
			if (!observeOnly && task.IsCompleted)
			{
				_tickTask = null;
			}
		}
		if (observeOnly || _failure != null)
		{
			return;
		}
		long n = TicksRun;
		Session.Instance.OnTickCommands(n, result.Commands);
		if (result.Hash.HasValue)
		{
			PublishChecksum(n, result.Hash.Value);
			ChecksumsTaken++;
		}
		TicksRun++;
		if (Trace.Enabled && _detail)
		{
			try
			{
				Trace.TickTrace trace = Trace.Get(n);
				if (trace != null)
				{
					Session.Instance.OnTraceHash(n, trace.Hash);
				}
			}
			catch (Exception error)
			{
				Log.Error("Recording trace hash for tick " + n, error);
			}
		}
	}

	private static void PublishChecksum(long tick, ulong hash)
	{
		Deferred.Add(() => Session.Instance.OnChecksum(tick, hash), tick + 1);
	}

	private static void CheckFailure()
	{
		Exception error = _failure;
		if (error == null)
		{
			return;
		}
		if (Session.LockstepRunning)
		{
			ExceptionDispatchInfo.Capture(error).Throw();
		}
		_failure = null;
	}

	/// <summary>Observe worker failures before reading the world, without moving Post ahead of the tick's commands.</summary>
	internal static void WaitForSimulation()
	{
		CheckFailure();
		// A save can be invoked from inside the engine. Never block a thread or lock needed by the
		// worker, and never let a callback thread publish commands or consume a fault meant for OnFrame.
		if (_physicsBeforeStage != 0 || (InTick && SimContext.InSim))
		{
			throw new InvalidOperationException("Cannot save from inside a simulation update");
		}
		bool otherThread = Diag.MainThread != null && Thread.CurrentThread != Diag.MainThread;
		if (otherThread || ((_tickTask != null || PhysicsStep.Pending)
			&& (Monitor.IsEntered(DXGame.SyncLogic) || Monitor.IsEntered(DXPhysicWorld.Sync))))
		{
			JoinTick(observeOnly: true);
			PhysicsStep.ObserveCompleted();
			if (otherThread)
			{
				return;
			}
		}
		try
		{
			JoinTick();
			PhysicsStep.Join();
		}
		catch (Exception error)
		{
			_failure = error;
			throw;
		}
	}

	/// <summary>When leaving or replacing the world, also publish the final positions for the save.</summary>
	public static void SettlePhysics()
	{
		WaitForSimulation();
		try
		{
			if (PhysicsStep.Pending && DXGame.Current != null)
			{
				FinishPhysicsBefore(DXGame.Current, _physicsDoneFor);
			}
		}
		catch (Exception error)
		{
			_failure ??= error;
			throw;
		}
	}

	/// <summary>Drain work before the session closes its writers or replaces the world. Process exit must not
	/// block on a tick waiting for the engine's logic lock. No worker writes to a session writer.</summary>
	internal static Exception StopSimulation(bool closing)
	{
		if (closing && _tickTask != null && !_tickTask.IsCompleted)
		{
			return _failure;
		}
		try
		{
			try
			{
				if (!closing && _failure == null)
				{
					SettlePhysics();
				}
				else
				{
					JoinTick();
				}
			}
			finally
			{
				PhysicsStep.Reset();
			}
		}
		catch (Exception error)
		{
			_failure ??= error;
		}
		if (_failure != null)
		{
			// The failed pass may not have reached the normal release of entity and captured-write references.
			Perf.SampleTick = false;
			_classifyList = null;
			_shared.Clear();
			Array.Clear(_chunkLocal, 0, _chunkLocal.Length);
			Array.Clear(_chunkShared, 0, _chunkShared.Length);
			Array.Clear(_tileEnts, 0, _tileEnts.Length);
			_tilesEnts = 0;
			for (int i = 0; i < _allCount; i++)
			{
				_allTiles[i].Ops.Clear();
			}
			Deferred.Clear();
		}
		return _failure;
	}

	/// <summary>The game time of tick <paramref name="i"/>.</summary>
	private static double TickTime(long i)
	{
		return _baseGameTime + (double)i * TickMs;
	}

	/// <summary>
	/// 0.17.0: tick <paramref name="i"/>'s physics, before the tick: the canonical rebuild (tick 0, or after a repair),
	/// then the physics steps that fall in the tick (every 83.3 ms of game time; the tiny margin absorbs floating-point
	/// error in the sum), each with its own reseed (0x5150000). Only earlier steps publish here. The final native step
	/// can overlap the frame (return true) or finish now; either way its Post waits for the tick task.
	/// </summary>
	private static bool PhysicsBefore(DXGame g, Session s, long i)
	{
		bool on = Profiler.On;
		long since = (on ? Profiler.T : 0);
		double tickTime = TickTime(i);
		double gameTimeBefore = g.GameTime;
		double iaTimeBefore = DXGame.LastGameTimeIAUpdate;
		g.GameTime = tickTime;
		DXGame.LastGameTimeIAUpdate = tickTime;
		bool async = false;
		lock (DXGame.SyncLogic)
		{
			_physicsBeforeStage = 1;
			try
			{
			using (SimContext.Enter())
			{
				_physicsBeforeStage = 2;
				SimContext.Tick = i;
				Engine.SetUpdatingGameLogic(v: true);
				try
				{
					// The physics space's internal order differs between a fresh load and a long-running game: rebuild it in canonical order.
					if (i == 0L || i == RebuildPhysicsAt)
					{
						PhysicsRebuild.Run();
					}
					while (tickTime - DXPhysicWorld.LastGameTimeUpdatePhysics >= 83.33323333333333)
					{
						DXPhysicWorld.LastGameTimeUpdatePhysics += 83.33333333333333;
						SimContext.Reseed(85262336uL, 0uL);
						if (on)
						{
							Profiler.Physics_Steps++;
						}
						bool last = tickTime - DXPhysicWorld.LastGameTimeUpdatePhysics < 83.33323333333333;
						if (last)
						{
							PhysicsStep.Pre(g);
							// Overlap only if we can spare a draw before this tick. At 25 fps and 30 TPS
							// a dedicated draw for each 12 Hz step would cap even a ready client at ~18 TPS.
							// This depends on the current deadline, not on a future tick's commands.
							bool spareFrame = Config.Current.AsyncPhysics && !s.Unpaced && !Config.Current.SerializeTicks
								&& WallMs + Math.Max(_framePeriodMs, AvgTickMs) < NextDueMs + TickMs;
							long start = spareFrame ? 0L : Stopwatch.GetTimestamp();
							async = PhysicsStep.StartNative(spareFrame);
							if (!spareFrame)
							{
								PhasePhysicsWaitMs += Since(start);
							}
						}
						else
						{
							PhysicsStep.Whole(g);
						}
					}
				}
				finally
				{
					Engine.SetUpdatingGameLogic(v: false);
				}
			}
			}
			finally
			{
				_physicsBeforeStage = 0;
			}
		}
		if (on)
		{
			Profiler.Add(0, since);
		}
		_physicsDoneFor = i;
		if (async)
		{
			// 0.17.2: the frame drawn while the native step runs still belongs to the previous tick. The engine
			// interpolates the units it draws from the game time (DXPhysicBody.InterpolatedPosition), and with the game
			// time already at tick i but the step's positions not in yet it extrapolated them ahead (up to 1.5 steps);
			// the next tick pulled them back: the jitter. The tick sets the game time to tick i again itself.
			g.GameTime = gameTimeBefore;
			DXGame.LastGameTimeIAUpdate = iaTimeBefore;
		}
		return async;
	}

	/// <summary>
	/// 0.19.8: how far the last <see cref="PhysicsBefore"/> got: 0 = it finished (or never started), 1 = it held
	/// DXGame.SyncLogic, 2 = it was also in the simulation scope. Still non-zero on the next call only if a native fault
	/// .NET couldn't catch (seen under Wine/Proton) abandoned it without running its finally blocks.
	/// </summary>
	private static int _physicsBeforeStage;

	/// <summary>
	/// 0.19.8: the last <see cref="PhysicsBefore"/> was abandoned half way (no exception, no finally blocks: a native
	/// fault under Wine/Proton). Undoes what it left behind - one level of each lock it held, the simulation scope, the
	/// "updating game logic" flag. Only a fault while inspecting or preparing a replacement space is recoverable.
	/// </summary>
	private static void RecoverAbandonedPhysicsBefore(long i)
	{
		int stage = _physicsBeforeStage;
		_physicsBeforeStage = 0;
		string doing = PhysicsRebuild.Doing;
		Log.Warn($"Physics before tick {i}: the last attempt stopped without an error (a native fault .NET couldn't catch; stage {stage}, rebuild {doing ?? "not running"}" + ((doing == "listing bodies") ? (", reading " + PhysicsRebuild.ReadingText()) : "") + "). Undoing what it left behind.");
		try
		{
			if (doing == "recreating bodies")
			{
				PhysicsRebuild.RestoreHandles();
			}
			if (PhysicsRebuild.HoldsSync)
			{
				PhysicsRebuild.HoldsSync = false;
				if (Monitor.IsEntered(DXPhysicWorld.Sync))
				{
					Monitor.Exit(DXPhysicWorld.Sync);
				}
			}
			if (stage >= 2)
			{
				SimContext.LeaveAbandoned();
				Engine.SetUpdatingGameLogic(v: false);
			}
			if (stage >= 1 && Monitor.IsEntered(DXGame.SyncLogic))
			{
				Monitor.Exit(DXGame.SyncLogic);
			}
		}
		finally
		{
			PhysicsRebuild.Doing = null;
		}
		if (doing != "listing bodies" && doing != "learning sizes" && doing != "sorting" && doing != "creating space" && doing != "recreating bodies")
		{
			throw new InvalidOperationException("A native fault interrupted physics before tick " + i);
		}
		PhysicsRebuild.Faulted = true;
		Session.Instance?.DiagNotice("Physics: a native fault stopped the physics rebuild at tick " + i + "; continuing without it (a desync may follow)");
	}

	/// <summary>Finishes the pending physics step for tick <paramref name="i"/> outside the normal tick task.</summary>
	private static void FinishPhysicsBefore(DXGame g, long i)
	{
		bool on = Profiler.On;
		long since = (on ? Profiler.T : 0);
		if (i >= 0)
		{
			g.GameTime = TickTime(i);
			DXGame.LastGameTimeIAUpdate = g.GameTime;
		}
		lock (DXGame.SyncLogic)
		{
			using (SimContext.Enter())
			{
				SimContext.Tick = i;
				Engine.SetUpdatingGameLogic(v: true);
				try
				{
					SimContext.Reseed(85262336uL, 1uL);
					PhysicsStep.Finish(g);
				}
				finally
				{
					Engine.SetUpdatingGameLogic(v: false);
				}
			}
		}
		if (on)
		{
			Profiler.Add(0, since);
		}
		_physicsDoneFor = i;
	}

	/// <summary>Return failures to our join, not the engine's unrelated waits during drawing and shutdown.</summary>
	private static (List<NetCommand> Commands, ulong? Hash, Exception Error) RunTick(DXGame g, long n, List<NetCommand> commands)
	{
		try
		{
			long cpu = Perf.ThreadCpu();
			InTick = true;
			try
			{
				return (commands, RunTickBody(g, n), null);
			}
			finally
			{
				InTick = false;
				Perf.TickCpu += Perf.ThreadCpu() - cpu;
			}
		}
		catch (Exception error)
		{
			return (null, null, error);
		}
	}

	/// <summary>
	/// One tick of game logic, under the engine's logic lock and in simulation scope. Every step reseeds the random
	/// stream with its own key (physics 0x5150000, system i start 0x5A500000 + i / finish 0x5A510000 + i, the global
	/// update event 0xE7E70000; entities by id), then the checksum is taken and handed to the session.
	/// </summary>
	private static ulong? RunTickBody(DXGame g, long n)
	{
		ulong? hash = null;
		Stopwatch stopwatch = Stopwatch.StartNew();
		bool on = Profiler.On;
		Profiler.BeginTick(n);
		// the performance panel: every system timed, and every 10th tick each entity update
		bool perSystem = Perf.Detail;
		Perf.SampleTick = perSystem && n % 10 == 5;
		if (Perf.SampleTick)
		{
			Perf.SampledTicks++;
		}
		long num = (on ? Profiler.T : 0);
		long since = num;
		long t0;
		lock (DXGame.SyncLogic)
		{
			LockWaitMs += stopwatch.Elapsed.TotalMilliseconds;
			using (SimContext.Enter())
			{
				Engine.SetUpdatingGameLogic(v: true);
				try
				{
					// Publish the final step here in every mode, after commands and under the logic lock. The frame
					// never sees the post-step positions before InterpolatePositions has run.
					if (PhysicsStep.Pending)
					{
						long since0 = (on ? Profiler.T : 0);
						long tp = Stopwatch.GetTimestamp();
						SimContext.Tick = n;
						SimContext.Reseed(85262336uL, 1uL);
						PhysicsStep.Finish(g);
						if (on)
						{
							Profiler.Add(0, since0);
						}
						PhasePhysicsEndMs += Since(tp);
					}
					t0 = Stopwatch.GetTimestamp();
					List<DXSystem> list = Engine.Systems(g);
					for (int i = 0; i < list.Count; i++)
					{
						DXSystem dXSystem = list[i];
						if (dXSystem != null && dXSystem.Enabled)
						{
							SimContext.Reseed(1515192320uL + (ulong)i, 0uL);
							long since2 = ((on || perSystem) ? Profiler.T : 0);
							dXSystem.OnStartUpdate();
							if (on)
							{
								Profiler.System(SysName(dXSystem), start: true, since2);
							}
							if (perSystem)
							{
								Perf.System(SysName(dXSystem), since2);
							}
						}
					}
					PhaseSystemsMs += Since(t0);
					if (on)
					{
						Profiler.Add(1, since);
						since = Profiler.T;
					}
					t0 = Stopwatch.GetTimestamp();
					long plain0 = Engine.PlainSkipped;
					int localTicked = 0;
					int plainTicked = 0;
					List<DXEntity> list2 = Engine.Entities(g);
					int num2 = (LastEntityCount = list2.Count);
					// Local entities (effects, scenery) update in list order; shared units are collected and updated below.
					Engine.FastTick(n, num2);
					_shared.Clear();
					if (_orderMode < 0)
					{
						OrderFor(n, 0);
					}
					bool flag = _orderMode == 3;
					if (flag && Engine.Fast && !Profiler.Sample)
					{
						localTicked = LocalPassParallel(list2, num2, out plainTicked);
					}
					else
					{
						bool skipScenery = Engine.Fast && !Profiler.Sample && !Perf.SampleTick;
						for (int j = 0; j < num2 && j < list2.Count; j++)
						{
							DXEntity dXEntity = list2[j];
							if (dXEntity != null && !dXEntity.Disposed && !Engine.FreeingToPool(dXEntity))
							{
								if (skipScenery && Engine.TryUpdateScenery(dXEntity))
								{
									localTicked++;
									continue;
								}
								if (Engine.IsUnit(dXEntity) && !SimContext.IsPrivate(dXEntity.ID))
								{
									_shared.Add(dXEntity);
								}
								else
								{
									Update(dXEntity);
									localTicked++;
								}
							}
						}
					}
					if (!flag)
					{
						plainTicked = (int)(Engine.PlainSkipped - plain0);
					}
					PhaseLocalPlain += plainTicked;
					PhaseLocalEntities += localTicked;
					PhaseLocalMs += Since(t0);
					if (on)
					{
						Profiler.Add(2, since);
						since = Profiler.T;
					}
					t0 = Stopwatch.GetTimestamp();
					if (flag)
					{
						BuildTiles(n);
					}
					else
					{
						_shared.Sort(_byId);
					}
					PhaseTilesMs += Since(t0);
					if (on)
					{
						Profiler.Add(4, since);
						since = Profiler.T;
					}
					// The shared units' updates: by tile in parallel, or one by one in id (or test) order.
					t0 = Stopwatch.GetTimestamp();
					int[] array = OrderFor(n, _shared.Count);
					bool on2 = OrderFree.On;
					if (on2)
					{
						OrderFree.BeginPhase();
					}
					if (flag)
					{
						RunPass(n, _tileUpdate, TilePhase.Pass.Units);
					}
					else
					{
						for (int k = 0; k < _shared.Count; k++)
						{
							DXEntity dXEntity2 = _shared[(array == null) ? k : array[k]];
							if (dXEntity2.Disposed || Engine.FreeingToPool(dXEntity2))
							{
								continue;
							}
							if (on2)
							{
								OrderFree.Fresh f = OrderFree.BeginEntity(dXEntity2);
								try
								{
									Update(dXEntity2, shared: true);
								}
								finally
								{
									OrderFree.EndEntity(f);
								}
							}
							else
							{
								Update(dXEntity2, shared: true);
							}
						}
					}
					if (on2)
					{
						OrderFree.EndPhase();
					}
					PhaseSharedMs += Since(t0);
					PhaseSharedUnits += _shared.Count;
					if (on)
					{
						Profiler.Add(3, since);
						since = Profiler.T;
					}
					t0 = Stopwatch.GetTimestamp();
					if (flag)
					{
						// The sprite steps the game did per frame (SpritePull), now per tick.
						RunPass(n, SpritePull.OneAction, TilePhase.Pass.Sprites, near: true);
					}
					else
					{
						SpritePull.Run(_shared);
					}
					PhaseSpritesMs += Since(t0);
					if (on)
					{
						Profiler.Add(5, since);
						since = Profiler.T;
					}
					t0 = Stopwatch.GetTimestamp();
					SimContext.Reseed(3890675712uL, 0uL);
					Engine.RaiseOnUpdate(g);
					PhaseEventMs += Since(t0);
					if (on)
					{
						Profiler.Add(6, since);
						since = Profiler.T;
					}
					t0 = Stopwatch.GetTimestamp();
					for (int l = 0; l < list.Count; l++)
					{
						DXSystem dXSystem2 = list[l];
						if (dXSystem2 != null && dXSystem2.Enabled)
						{
							SimContext.Reseed(1515257856uL + (ulong)l, 0uL);
							long since3 = ((on || perSystem) ? Profiler.T : 0);
							dXSystem2.OnFinishUpdate();
							if (on)
							{
								Profiler.System(SysName(dXSystem2), start: false, since3);
							}
							if (perSystem)
							{
								Perf.System(SysName(dXSystem2), since3);
							}
						}
					}
					PhaseFinishMs += Since(t0);
					if (on)
					{
						Profiler.Add(7, since);
						since = Profiler.T;
					}
					TickScale.AfterTick(g, n);
					// Path requests made during the tick are solved now, in request order.
					t0 = Stopwatch.GetTimestamp();
					Paths.Process();
					PhasePathsMs += Since(t0);
					if (on)
					{
						Profiler.Add(8, since);
						since = Profiler.T;
					}
					t0 = Stopwatch.GetTimestamp();
					if (flag)
					{
						RunPass(n, _tileInterp, TilePhase.Pass.Positions, near: true);
					}
					else
					{
						InterpolatePositions(_shared);
					}
					PhaseInterpMs += Since(t0);
					if (on)
					{
						Profiler.Add(9, since);
						since = Profiler.T;
					}
					// 0.25.16: the players' units' drawn state at this tick, for the frames until the next (ClientSim).
					t0 = Stopwatch.GetTimestamp();
					ClientSim.AfterTick(g, n);
					PhaseClientSimMs += Since(t0);
					long tt = Stopwatch.GetTimestamp();
					if (flag)
					{
						ClearTiles();
						if (Trace.Enabled)
						{
							_shared.Sort(_byId);
						}
					}
					RenderCheck.AfterTick(n, _shared);
					if (on)
					{
						Profiler.Add(10, since);
						since = Profiler.T;
					}
					if (Trace.Enabled)
					{
						if (_detail)
						{
							Trace.EndTick(_shared);
							TraceDump.Tick(n, _shared);
							if (DrawTrace.On)
							{
								DrawTrace.Tick(n, Trace.Get(n), _shared);
							}
						}
						else
						{
							Trace.TickTrace t = Trace.EndDraws();
							if (DrawTrace.On)
							{
								DrawTrace.Tick(n, t, _shared);
							}
						}
					}
					if (on)
					{
						Profiler.Add(11, since);
						since = Profiler.T;
					}
					PhaseTraceMs += Since(tt);
					_shared.Clear();
				}
				finally
				{
					Engine.SetUpdatingGameLogic(v: false);
					Engine.SetLastTimeIAUpdate(DXHelper_Environment.Ticks);
				}
			}
			t0 = Stopwatch.GetTimestamp();
			long ta = t0;
			Ownership.AfterTick(n);
			ta = Lap(ref PhaseOwnersMs, ta);
			Telescope.AfterTick();
			ta = Lap(ref PhaseTelescopeMs, ta);
			Colonies.AfterTick();
			ta = Lap(ref PhaseColoniesMs, ta);
			WaveSplit.AfterTick(n);
			ta = Lap(ref PhaseWavesMs, ta);
			Mayors.ColonyTick(n);
			ta = Lap(ref PhaseMayorsMs, ta);
			TeamHud.AfterTick(n);
			Lap(ref PhaseTeamMs, ta);
			PhaseAfterMs += Since(t0);
			int checksumInterval = Config.Current.ChecksumInterval;
			if (n % checksumInterval == 0L)
			{
				if (on)
				{
					since = Profiler.T;
				}
				long t1 = Stopwatch.GetTimestamp();
				double totalMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
				Checksum.Snapshot snapshot = Checksum.Take(n);
				ChecksumMsSum += stopwatch.Elapsed.TotalMilliseconds - totalMilliseconds;
				PhaseChecksumMs += Since(t1);
				if (on)
				{
					Profiler.Add(12, since);
				}
				hash = snapshot.Hash;
			}
			if (Perf.SampleTick)
			{
				Perf.MergeTypes();
				Perf.SampleTick = false;
			}
		}
		if (on)
		{
			Profiler.TickDone(num);
		}
		// Test (--tick-cost): a PC whose ticks are this much slower. The spin is inside the tick task, so the frame's
		// tick budget and the stats see the cost; it touches no game state.
		if (Config.Current.TickCost > 0)
		{
			if (!_tickCostLogged)
			{
				_tickCostLogged = true;
				Log.Info($"TEST: each tick costs {Config.Current.TickCost} ms more");
			}
			double until = stopwatch.Elapsed.TotalMilliseconds + Config.Current.TickCost;
			while (stopwatch.Elapsed.TotalMilliseconds < until)
			{
			}
		}
		LastTickMs = stopwatch.Elapsed.TotalMilliseconds;
		AvgTickMs = AvgTickMs * 0.95 + LastTickMs * 0.05;
		if (LastTickMs > MaxTickMs)
		{
			MaxTickMs = LastTickMs;
		}
		TickMsSum += LastTickMs;
		TicksTimed++;
		Engine.TotalTimeInLogic(g) += LastTickMs;
		return hash;
	}
}
