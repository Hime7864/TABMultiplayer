using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// 0.26.0: the hint sync - how a co-op game stays together without the lockstep.
/// <para>Every PC runs the game's own fast simulation (<see cref="Driver"/>'s free tick), with the players' shared
/// random streams and ids (<see cref="SimContext.Free"/>): where the games agree, they make the same choices and the same
/// units with the same ids. The players send only what they do: their commands (<see cref="HintRelay"/>: the host runs
/// them at its next tick and sends them on with that tick) and their presence (cursors, pings, ghosts, as before). The
/// host's game is the reference, and the host sends hints about it, ten times a second:</para>
/// <list type="bullet">
/// <item>movement: where the units that moved are (closely near the players' units and buildings, elsewhere once they
/// moved a few cells), most-moved first within a byte budget; a joining PC slides its copy there when it drifted, and
/// jumps it when it is far off;</item>
/// <item>life and deaths: a joining PC takes no damage from its own simulation, and infects no building: the host
/// decides every hit, every death and every infection, and the end of the game;</item>
/// <item>units made and lost: a unit the host made (a soldier trained, a wave, a zombie raised) normally has the same id
/// on the joining PC already; else it is made from the hint, and a unit the joining PC made that the host never confirms
/// is taken away;</item>
/// <item>building progress, and the colonies' stocks (gold, wood, stone, iron, oil) every second;</item>
/// <item>a census: every unit's id, type, place and life (when not full), a slice per hint, the whole map every 60 s,
/// which mends whatever the hints missed.</item>
/// </list>
/// <para>A joining PC runs a few ticks behind the host's newest tick and plays the host's commands and hints at the host's
/// own ticks; it reports its tick twice a second, and the host waits for a PC that trails far behind.</para>
/// </summary>
public static class HintSync
{
	private const byte Version = 4;

	/// <summary>A hint frame every this many ticks (10 a second).</summary>
	private const int FrameTicks = 3;

	/// <summary>The stocks every this many ticks (once a second).</summary>
	private const int StockTicks = 30;

	/// <summary>The census goes round the whole map in about this many frames (60 s).</summary>
	private const int CensusFrames = 600;

	/// <summary>A joining PC moves a unit to the census's place only when it drifted this far (cells): the census is the
	/// slow safety net; the moves are the close hints.</summary>
	private const float CensusTolerance = 3f;

	/// <summary>The bytes a hint frame may spend on movement and life (the rest - units made and lost - always goes).</summary>
	private const int Budget = 8 * 1024;

	/// <summary>A unit that moved less than this (cells) since its last hint isn't worth one (the threshold rises when
	/// too many moved).</summary>
	private const float MoveMin = 0.2f;

	/// <summary>A joining PC leaves a drift smaller than this (cells) alone.</summary>
	private const float DriftTolerance = 0.45f;

	/// <summary>A drift bigger than this (cells) is a jump, not a slide.</summary>
	private const float SnapDistance = 10f;

	/// <summary>
	/// A correction slides over at least this many ticks, and at most <see cref="SlideStep"/> cells a tick: a zombie
	/// that roamed off while far from every player and came to attack slid back 2 to 5 cells in 2 ticks, or jumped
	/// from 5 cells on - it looked like a teleport.
	/// </summary>
	private const int SlideTicks = 5;

	private const float SlideStep = 0.35f;

	/// <summary>Ticks between the host's frame and this PC beyond which the positions aren't carried forward further.</summary>
	private const int MaxLagTicks = 6;

	/// <summary>The frame being applied: this PC's tick minus the host's (see <see cref="Correct"/>).</summary>
	private static int _frameLag;

	/// <summary>A correction under way: what is left of it and in how many ticks.</summary>
	private struct Slide
	{
		public DXEntity E;

		public float Dx;

		public float Dy;

		public int Left;
	}

	private static readonly List<Slide> _slides = new List<Slide>();

	private static readonly Dictionary<DXEntity, int> _slideAt = new Dictionary<DXEntity, int>();

	/// <summary>Starts (or restarts, from where the unit is now) a unit's slide by (dx, dy).</summary>
	private static void StartSlide(DXEntity e, float dx, float dy, float d)
	{
		Slide s = new Slide
		{
			E = e,
			Dx = dx,
			Dy = dy,
			Left = Math.Max(SlideTicks, (int)Math.Ceiling(d / SlideStep))
		};
		if (_slideAt.TryGetValue(e, out var i))
		{
			_slides[i] = s;
		}
		else
		{
			_slideAt[e] = _slides.Count;
			_slides.Add(s);
		}
	}

	/// <summary>Each tick (before the entities update): every slide moves its unit's body one step on.</summary>
	private static void StepSlides()
	{
		for (int i = _slides.Count - 1; i >= 0; i--)
		{
			Slide s = _slides[i];
			DXPhysicBody body = s.E.Body;
			bool live = !s.E.Disposed && body != null && body.Handle != IntPtr.Zero && s.E.PhysicalType == DXBodyType.Dynamic;
			if (live)
			{
				float f = 1f / s.Left;
				float sx = s.Dx * f;
				float sy = s.Dy * f;
				PointF p = body.PhysicPosition;
				body.PhysicPosition = new PointF(p.X + sx, p.Y + sy);
				s.Dx -= sx;
				s.Dy -= sy;
				s.Left--;
			}
			if (!live || s.Left <= 0)
			{
				RemoveSlideAt(i);
			}
			else
			{
				_slides[i] = s;
			}
		}
	}

	private static void RemoveSlideAt(int i)
	{
		int last = _slides.Count - 1;
		_slideAt.Remove(_slides[i].E);
		if (i != last)
		{
			_slides[i] = _slides[last];
			_slideAt[_slides[i].E] = i;
		}
		_slides.RemoveAt(last);
	}

	/// <summary>How far (cells) a unit the joining PC made may be from the host's to be taken as the same one.</summary>
	private const float AdoptUnit = 4f;

	private const float AdoptStructure = 0.75f;

	/// <summary>A unit the joining PC made that the host hasn't confirmed after this long (ms) is taken away.</summary>
	private const double ProvisionalMs = 3000.0;

	public static volatile bool On;

	public static bool Host { get; private set; }

	private static Session _s;

	private static bool _solo;

	// ---- statistics (logged every 10 s) ----

	public static long FramesSent, FramesApplied, BytesSent, BytesReceived, CmdsRelayed, CmdsRefused, CmdsRun;

	public static long Spawns, Gones, Deads, MovesSent, LivesSent, BuildsSent;

	public static long Adopted, Created, CreateFailed, Corrected, Jumped, LifeSet, Killed, Disposed, ProvRemoved, CensusExtra, CensusMissing;

	private static long _lastStatsAt;

	/// <summary>Stopwatch ticks spent in the hint work (collecting or applying) since the last stats line.</summary>
	private static long _workTicks;

	/// <summary>Diagnostics (joining PC): corrections by unit type and their summed drift (cells) since the last stats
	/// line; provisional units taken away by type.</summary>
	private static readonly Dictionary<string, (int n, double drift)> _corrByType = new Dictionary<string, (int, double)>();

	private static readonly Dictionary<string, int> _provByType = new Dictionary<string, int>();

	private static readonly Stopwatch _clock = Stopwatch.StartNew();

	// ---- the entity types ----

	private sealed class TInfo
	{
		public bool Synced;

		public bool Structure;

		public ushort Code;

		public bool Announced;

		public string Name;
	}

	private static readonly ConcurrentDictionary<Type, TInfo> _types = new ConcurrentDictionary<Type, TInfo>();

	private static readonly List<Type> _byCode = new List<Type>();

	private static readonly Dictionary<ushort, Type> _remoteTypes = new Dictionary<ushort, Type>();

	private static Type _structureType;

	private static TInfo InfoOf(Type t)
	{
		if (_types.TryGetValue(t, out var info))
		{
			return info;
		}
		info = new TInfo();
		bool zx = Hud.ZXEntityType.IsAssignableFrom(t);
		string name = G.ReadableTypeName(t) ?? t.FullName;
		info.Name = name;
		// the ambient animals are this PC's own scenery
		info.Synced = zx && !name.EndsWith(".Rat", StringComparison.Ordinal) && !name.EndsWith(".Raven", StringComparison.Ordinal);
		info.Structure = _structureType != null && _structureType.IsAssignableFrom(t);
		return _types.GetOrAdd(t, info);
	}

	/// <summary>The type's code in this session (host), announced in the next frame the first time it's used.</summary>
	private static ushort CodeOf(Type t, TInfo info, List<Type> announce)
	{
		if (!info.Announced)
		{
			lock (_byCode)
			{
				if (!info.Announced)
				{
					info.Code = (ushort)_byCode.Count;
					_byCode.Add(t);
					info.Announced = true;
					announce.Add(t);
				}
			}
		}
		return info.Code;
	}

	private static Type TypeByName(string name)
	{
		try
		{
			Type t = G.T(name);
			if (t != null)
			{
				return t;
			}
		}
		catch
		{
		}
		return G.Asm?.GetType(name, throwOnError: false);
	}

	// ---- the game's life and construction state (compiled accessors) ----

	private static Type _lifeType;

	private static Func<DXEntity, DXComponent> _getLife;

	private static Func<object, int> _lifeGet;

	private static Action<object, int> _lifeSet;

	private static Func<object, int> _pendingGet;

	private static Action<object, int> _pendingSet;

	private static Func<object, bool> _deathDone;

	private static Func<DXEntity, DXComponent> _getBuildable;

	/// <summary>Makes an entity a player's (team Player, relation Friend), as the game's placement does.</summary>
	private static Action<DXEntity> _makePlayers;

	private static Func<object, float> _buildGet;

	private static Action<object, float> _buildSet;

	private static FieldInfo[] _stockFields;

	private static bool _ready;

	private static bool _broken;

	/// <summary>Set while this PC applies a hint (the life patches let it through).</summary>
	[ThreadStatic]
	private static bool _applying;

	/// <summary>This PC is making or changing units from the host's hints right now.</summary>
	public static bool Applying => _applying;

	private static Func<DXEntity, DXComponent> ComponentGetter(Type t)
	{
		MethodInfo generic = typeof(DXEntity).GetMethods().First((MethodInfo m) => m.Name == "GetComponent" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
		ParameterExpression e = Expression.Parameter(typeof(DXEntity), "e");
		return Expression.Lambda<Func<DXEntity, DXComponent>>(Expression.Convert(Expression.Call(e, generic.MakeGenericMethod(t)), typeof(DXComponent)), e).Compile();
	}

	/// <summary>A property's getter as a delegate on an object (the instance cast to the property's type).</summary>
	private static Func<object, T> PropGetter<T>(Type type, string name)
	{
		MethodInfo m = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).GetGetMethod(nonPublic: true);
		ParameterExpression o = Expression.Parameter(typeof(object), "o");
		return Expression.Lambda<Func<object, T>>(Expression.Convert(Expression.Call(Expression.Convert(o, type), m), typeof(T)), o).Compile();
	}

	/// <summary>CLife.Damage: how far its life is below full (its parameters' life).</summary>
	private static Func<object, int> _lifeDamage;

	/// <summary>The census's life when the unit's life is full (the census then carries none).</summary>
	private const int FullLife = int.MaxValue;

	private static Func<object, T> Getter<T>(FieldInfo f)
	{
		ParameterExpression o = Expression.Parameter(typeof(object), "o");
		return Expression.Lambda<Func<object, T>>(Expression.Convert(Expression.Field(Expression.Convert(o, f.DeclaringType), f), typeof(T)), o).Compile();
	}

	private static Action<object, T> Setter<T>(FieldInfo f)
	{
		ParameterExpression o = Expression.Parameter(typeof(object), "o");
		ParameterExpression v = Expression.Parameter(typeof(T), "v");
		return Expression.Lambda<Action<object, T>>(Expression.Assign(Expression.Field(Expression.Convert(o, f.DeclaringType), f), Expression.Convert(v, f.FieldType)), o, v).Compile();
	}

	/// <summary>Resolves the game members the hint sync uses and installs its patches (once; inert outside a hint-sync
	/// game). False if this game build lacks one of them: the hint sync then can't run.</summary>
	public static bool Init(Harmony h)
	{
		if (_ready)
		{
			return true;
		}
		if (_broken)
		{
			return false;
		}
		try
		{
			_structureType = G.T("ZX.Entities.Structure");
			_lifeType = G.T("ZX.Components.CLife");
			_getLife = ComponentGetter(_lifeType);
			_lifeGet = Getter<int>(G.F("ZX.Components.CLife::int_0"));
			_lifeSet = Setter<int>(G.F("ZX.Components.CLife::int_0"));
			_lifeDamage = PropGetter<int>(_lifeType, "Damage");
			_pendingGet = Getter<int>(G.F("ZX.Components.CLife::int_1"));
			_pendingSet = Setter<int>(G.F("ZX.Components.CLife::int_1"));
			_deathDone = Getter<bool>(G.F("ZX.Components.CLife::bool_2"));
			ParameterExpression te = Expression.Parameter(typeof(DXEntity), "e");
			PropertyInfo teamProp = Hud.ZXEntityType.GetProperty("Team", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			MethodInfo teamGet = teamProp.GetGetMethod(nonPublic: true);
			_team = Expression.Lambda<Func<DXEntity, int>>(Expression.Convert(Expression.Call(Expression.Convert(te, Hud.ZXEntityType), teamGet), typeof(int)), te).Compile();
			// a player's entity made from a hint is the player's, as the game's own placement makes it
			PropertyInfo relationProp = Hud.ZXEntityType.GetProperty("Relation", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			object teamPlayer = Enum.Parse(teamProp.PropertyType, "Player");
			object relationFriend = Enum.Parse(relationProp.PropertyType, "Friend");
			_makePlayers = delegate(DXEntity e)
			{
				teamProp.SetValue(e, teamPlayer);
				relationProp.SetValue(e, relationFriend);
			};
			Type buildable = G.T("ZX.Components.CBuildable");
			_getBuildable = ComponentGetter(buildable);
			// BuildingFactor's field (the property clamps; the field is what the update reads)
			_buildGet = Getter<float>(G.F("ZX.Components.CBuildable::float_0"));
			_buildSet = Setter<float>(G.F("ZX.Components.CBuildable::float_0"));
			string[] stocks = new string[5] { "int_6", "int_2", "int_3", "int_4", "int_5" };
			_stockFields = stocks.Select((string f) => G.F("ZX.ZXLevelState::" + f)).ToArray();
			if (_stockFields.Any((FieldInfo f) => f == null))
			{
				throw new InvalidOperationException("a stock field of the colony state wasn't found");
			}
			// A joining PC's own simulation never hurts or heals a unit: the host's hints set its life.
			// Buildings becoming infected (CInfected.method_1): the host reports them; a joining PC infects only on its hints
			// (the gate is Fallen.Infect_Prefix).
			_infectedType = G.T("ZX.Components.CInfected");
			_infectMethod = G.M("ZX.Components.CInfected::method_1");
			_addInfected = typeof(DXEntity).GetMethod("AddComponent", Type.EmptyTypes).MakeGenericMethod(_infectedType);
			_buildingInfected = PropGetter<bool>(G.T("ZX.Entities.Building"), "Infected");
			_buildingType = G.T("ZX.Entities.Building");
			h.Patch(_infectMethod, null, new HarmonyMethod(typeof(HintSync), "Infected_Postfix"));
			h.Patch(G.M("ZX.Components.CLife::method_6"), new HarmonyMethod(typeof(HintSync), "Damage_Prefix"));
			h.Patch(G.M("ZX.Components.CLife::method_8"), new HarmonyMethod(typeof(HintSync), "Heal_Prefix"));
			_ready = true;
			Log.Info("Hint sync: ready");
			return true;
		}
		catch (Exception e)
		{
			_broken = true;
			Log.Error("Hint sync: this game build lacks something it needs - co-op falls back to the lockstep", e);
			return false;
		}
	}

	/// <summary>True when a joining PC must leave this entity's life to the host.</summary>
	private static bool HostsLife(object lifeComponent)
	{
		if (!On || Host || _applying || !SimContext.Follower)
		{
			return false;
		}
		DXEntity e = ((DXComponent)lifeComponent).Entity;
		return e != null && InfoOf(e.GetType()).Synced;
	}

	private static bool Damage_Prefix(object __instance, ref bool __result)
	{
		if (!HostsLife(__instance))
		{
			return true;
		}
		__result = false;
		return false;
	}

	private static bool Heal_Prefix(object __instance)
	{
		return !HostsLife(__instance);
	}

	private static Type _infectedType;

	private static Type _buildingType;

	private static MethodInfo _infectMethod;

	private static MethodInfo _addInfected;

	private static Func<object, bool> _buildingInfected;

	/// <summary>Buildings that became infected on the host since its last frame (any thread).</summary>
	private static readonly ConcurrentQueue<DXEntity> _infected = new ConcurrentQueue<DXEntity>();

	/// <summary>CInfected.method_1 ran (a building became infected): the host's next frame tells the joining PCs.</summary>
	private static void Infected_Postfix(object __instance)
	{
		if (On && Host && __instance is DXComponent { Entity: { } e })
		{
			_infected.Enqueue(e);
		}
	}

	/// <summary>
	/// A joining PC may infect a building only from the host's hint (its own zombies are a tick or two from the host's:
	/// it would infect other buildings, or at other moments). See Fallen.Infect_Prefix.
	/// </summary>
	public static bool InfectsHere => !SimContext.Free || !SimContext.Follower || _applying;

	/// <summary>A joining PC: the host's building became infected - here too (the game's own infection: it raises its zombies).</summary>
	private static void InfectHere(DXEntity e)
	{
		if (!_buildingType.IsInstanceOfType(e) || _buildingInfected(e))
		{
			return;
		}
		object c = _addInfected.Invoke(e, null);
		// a component added before (its infection was refused here) is there already, without its infection
		if (!_buildingInfected(e) && c != null)
		{
			_infectMethod.Invoke(c, null);
		}
		Infections++;
	}

	public static long Infections;

	// ---- session ----

	/// <summary>Starts the hint sync for a session that has just begun (after the start state): the host takes stock
	/// of every unit (the joining PCs have the same ones), a joining PC starts following.</summary>
	public static void Begin(Session s, bool host, bool solo)
	{
		_s = s;
		Host = host;
		_solo = solo;
		_types.Clear();
		_byCode.Clear();
		_remoteTypes.Clear();
		_recs.Clear();
		_recList.Clear();
		while (_added.TryDequeue(out _))
		{
		}
		_frameNo = 0;
		_threshold = MoveMin;
		_census = new ulong[0];
		_censusPos = 0;
		_censusCycle = 0;
		_lastFrameTick = -1000L;
		while (_inbound.TryDequeue(out _))
		{
		}
		while (_newLocal.TryDequeue(out _))
		{
		}
		_prov.Clear();
		_seen.Clear();
		_seenCycle = -1;
		_seenSince = 0.0;
		_hostMade.Clear();
		_bornAt.Clear();
		lock (_heardLock)
		{
			_heardTick = -1L;
			_heardAt = 0.0;
		}
		lock (_acks)
		{
			_acks.Clear();
		}
		_goneIds.Clear();
		_returnedTypes.Clear();
		Returned = 0L;
		HeldBack = 0L;
		_bufferTicks = BufferMin;
		_lateItems = 0;
		_lateWorst = 0;
		_bufferCheckAt = 0.0;
		LateTotal = 0L;
		_slides.Clear();
		_slideAt.Clear();
		_frameLag = 0;
		_lastHostTick = -1L;
		FramesSent = FramesApplied = BytesSent = BytesReceived = CmdsRelayed = CmdsRefused = CmdsRun = 0L;
		Spawns = Gones = Deads = MovesSent = LivesSent = BuildsSent = 0L;
		Adopted = Created = CreateFailed = Corrected = Jumped = LifeSet = Killed = Disposed = ProvRemoved = CensusExtra = CensusMissing = Confirmed = TookOver = SteppedAside = Infections = 0L;
		while (_infected.TryDequeue(out _))
		{
		}
		_provById.Clear();
		_lastStatsAt = _clock.ElapsedMilliseconds;
		On = true;
		if (host && !solo)
		{
			TakeStock();
		}
		Log.Info("Hint sync: begin as " + (solo ? "solo (no hints)" : (host ? "the host (the reference game)" : "a joining player (following the host)")));
	}

	public static void End(string why)
	{
		if (!On)
		{
			return;
		}
		On = false;
		LogStats(final: true);
		Log.Info("Hint sync: end (" + why + ")");
		_recs.Clear();
		_recList.Clear();
		_prov.Clear();
		while (_inbound.TryDequeue(out _))
		{
		}
	}

	// ---- commands ----

	/// <summary>
	/// Host: the commands it runs at <paramref name="tick"/> (its own and the players', in its order) go to every joining
	/// PC with that tick, which runs them at the same tick of its own game (see <see cref="FollowerBeforeTick"/>).
	/// </summary>
	private static void RelayCommands(List<NetCommand> cmds, long tick)
	{
		if (!On || _s == null || cmds.Count == 0)
		{
			return;
		}
		byte[] payload;
		using (MemoryStream ms = new MemoryStream())
		{
			using BinaryWriter w = new BinaryWriter(ms);
			w.Write(tick);
			NetCommand.WriteList(w, cmds);
			w.Flush();
			payload = ms.ToArray();
		}
		_s.HintBroadcast(MsgType.HintCmd, payload);
		CmdsRelayed += cmds.Count;
	}

	/// <summary>
	/// The host ran this tick's commands: every joining PC runs the ones its game carried out at this same tick of its
	/// game. One that did nothing here (<see cref="NetCommand.Refused"/>: a building it didn't place, an order its colony
	/// couldn't afford) isn't sent: a joining PC's colony may look richer for a moment, and it placed buildings that the
	/// host never confirmed and that vanished 3 s later.
	/// </summary>
	public static void AfterCommands(List<NetCommand> cmds, long tick)
	{
		if (!On || !Host || _solo || cmds.Count == 0)
		{
			return;
		}
		List<NetCommand> pass = cmds;
		int refused = cmds.Count((NetCommand c) => c.Refused);
		if (refused > 0)
		{
			CmdsRefused += refused;
			pass = cmds.Where((NetCommand c) => !c.Refused).ToList();
		}
		RelayCommands(pass, tick);
	}

	/// <summary>A joining player: its own command goes to the host (it runs here when the host relays it back).</summary>
	public static void SendCommandUp(NetCommand c)
	{
		if (!On || _s == null)
		{
			return;
		}
		_s.HintSendUp(MsgType.HintCmd, delegate(BinaryWriter w)
		{
			c.Write(w);
		});
	}

	/// <summary>A hint-sync message (the network thread's queue, handled on the game thread by the session's pump).</summary>
	public static void OnMessage(MsgType type, BinaryReader r, int fromPlayer)
	{
		if (!On)
		{
			return;
		}
		long len = r.BaseStream.Length - r.BaseStream.Position;
		BytesReceived += len;
		if (type == MsgType.HintCmd)
		{
			if (Host)
			{
				// a player's command: it runs at the host's next tick, then goes to everyone with that tick
				NetCommand c = NetCommand.Read(r);
				// the sender is whoever this connection is
				c.Player = (byte)fromPlayer;
				(_s?.Lock as HintRelay)?.AddRemote(c);
			}
			else
			{
				long tick = r.ReadInt64();
				foreach (NetCommand c in NetCommand.ReadList(r))
				{
					_inbound.Enqueue((type, c, null, tick));
				}
				Arrived(tick);
			}
		}
		else if (type == MsgType.HintAck && Host)
		{
			long at = r.ReadInt64();
			lock (_acks)
			{
				_acks[fromPlayer] = (at, NowMs);
			}
		}
		else if (type == MsgType.Hints && !Host)
		{
			byte[] data = r.ReadBytes((int)len);
			// the frame's tick: after its version byte
			long tick = (data.Length >= 9) ? BitConverter.ToInt64(data, 1) : 0;
			_inbound.Enqueue((type, null, data, tick));
			Arrived(tick);
		}
	}

	/// <summary>Host: each joining player's last reported tick, and when it came (this PC's clock, ms).</summary>
	private static readonly Dictionary<int, (long tick, double at)> _acks = new Dictionary<int, (long, double)>();

	/// <summary>
	/// How far (ticks) a joining PC's game may trail the host's - beyond its buffer and the network's delay - before the
	/// host holds back: a PC that can't keep up isn't left minutes behind (its player's orders would take that long).
	/// </summary>
	private const int TrailLimit = 20;

	/// <summary>Host: units that left the game's list without being disposed (they may come back), and how many did.</summary>
	private static readonly HashSet<ulong> _goneIds = new HashSet<ulong>();

	public static long Returned;

	private static readonly Dictionary<string, int> _returnedTypes = new Dictionary<string, int>();

	/// <summary>Frames the host's tick waited for a trailing player.</summary>
	public static long HeldBack;

	/// <summary>
	/// Host, before each tick: false (the tick waits) while the slowest joining PC heard of in the last 5 s trails by
	/// more than its report interval, the network's delay, its buffer and <see cref="TrailLimit"/> - the game then goes
	/// at that PC's pace. A PC that keeps up never holds the host.
	/// </summary>
	public static bool HostMayRun(long tick)
	{
		if (!On || !Host || _solo)
		{
			return true;
		}
		double now = NowMs;
		long slowest = long.MaxValue;
		int who = -1;
		double heardAt = 0.0;
		lock (_acks)
		{
			foreach (var kv in _acks)
			{
				if (now - kv.Value.at < 5000.0 && kv.Value.tick < slowest)
				{
					slowest = kv.Value.tick;
					who = kv.Key;
					heardAt = kv.Value.at;
				}
			}
		}
		if (slowest == long.MaxValue)
		{
			return true;
		}
		double allowed = slowest + AckTicks + (_s?.RoundTripMs ?? 0.0) / Driver.TickMs + BufferMax + TrailLimit;
		if (tick <= allowed)
		{
			return true;
		}
		HeldBack++;
		if (now - _heldLoggedAt >= 5000.0)
		{
			_heldLoggedAt = now;
			Log.Info($"Hint sync: waiting for player {who} - its game reported tick {slowest} {now - heardAt:0} ms ago, this game is at {tick} (it may run to {allowed:0})");
		}
		return false;
	}

	private static double _heldLoggedAt = -1e9;

	/// <summary>Host: a player left (their game isn't waited for any more).</summary>
	public static void Forget(int player)
	{
		lock (_acks)
		{
			_acks.Remove(player);
		}
	}

	/// <summary>A joining PC reports its tick every this many ticks.</summary>
	private const int AckTicks = 15;

	/// <summary>The host's newest tick heard of (frames and commands), and when (this PC's clock, ms).</summary>
	private static long _heardTick = -1L;

	private static double _heardAt;

	private static readonly object _heardLock = new object();

	/// <summary>
	/// How many ticks behind the host's newest this PC's game runs: the host's commands and hints for a tick are here
	/// before this PC plays it (network jitter, a hint frame every 3 ticks). Grows when they come late, shrinks slowly.
	/// </summary>
	private static int _bufferTicks = BufferMin;

	private const int BufferMin = 3;

	private const int BufferMax = 12;

	/// <summary>Items applied after their tick in the current interval (they came late), and the worst lateness.</summary>
	private static int _lateItems;

	private static int _lateWorst;

	private static double _bufferCheckAt;

	private static void Arrived(long tick)
	{
		lock (_heardLock)
		{
			if (tick > _heardTick)
			{
				_heardTick = tick;
				_heardAt = NowMs;
			}
		}
	}

	/// <summary>
	/// A joining PC, every tick: its clock follows the host's, <see cref="_bufferTicks"/> ticks behind the newest it
	/// heard of (carried on by the time since, a few ticks at most: the host may be paused).
	/// </summary>
	private static void FollowHostClock(long tick, double now)
	{
		long heard;
		double at;
		lock (_heardLock)
		{
			heard = _heardTick;
			at = _heardAt;
		}
		if (heard < 0)
		{
			return;
		}
		// nothing new for a while (the host paused, the link stalled): no carrying on - its next tick may be a while away
		double since = now - at;
		double host = heard + ((since <= 300.0) ? (since / Driver.TickMs) : 0.0);
		double err = host - _bufferTicks - tick;
		if (Math.Abs(err) > 1.0)
		{
			Driver.NudgeClock(Math.Max(-3.0, Math.Min(3.0, err * 0.3)));
		}
		// every 5 s: more buffer if things came late, else a tick less
		if (now - _bufferCheckAt >= 5000.0)
		{
			_bufferCheckAt = now;
			if (_lateItems > 0)
			{
				_bufferTicks = Math.Min(BufferMax, _bufferTicks + Math.Max(1, Math.Min(3, _lateWorst)));
			}
			else if (_bufferTicks > BufferMin)
			{
				_bufferTicks--;
			}
			LateTotal += _lateItems;
			_lateItems = 0;
			_lateWorst = 0;
		}
	}

	/// <summary>The host's commands and hints this PC applied after their tick (they came late).</summary>
	public static long LateTotal;

	/// <summary>
	/// Called by the driver before each free tick, with the world at rest: the host collects and sends its hints
	/// (every <see cref="FrameTicks"/> ticks), a joining PC applies what arrived - the host's hints and the commands it
	/// relayed, in the order they came - and tidies its own provisional units.
	/// </summary>
	public static void BeforeTick(long tick)
	{
		if (!On || _solo || !_ready)
		{
			return;
		}
		long t = Perf.T;
		long w0 = Stopwatch.GetTimestamp();
		try
		{
			if (Host)
			{
				if (tick - _lastFrameTick >= FrameTicks)
				{
					_lastFrameTick = tick;
					HostFrame(tick);
				}
			}
			else
			{
				FollowerBeforeTick(tick);
			}
		}
		catch (Exception e)
		{
			Log.Error("Hint sync", e);
		}
		_workTicks += Stopwatch.GetTimestamp() - w0;
		Perf.Add(Perf.F.TickBetween, t);
		if (_clock.ElapsedMilliseconds - _lastStatsAt >= 10000)
		{
			LogStats(final: false);
		}
	}

	private static void LogStats(bool final)
	{
		long now = _clock.ElapsedMilliseconds;
		double s = Math.Max(0.001, (now - _lastStatsAt) / 1000.0);
		_lastStatsAt = now;
		double workMs = _workTicks * 1000.0 / Stopwatch.Frequency / s;
		_workTicks = 0;
		if (Host)
		{
			Log.Info($"hints{(final ? " (total)" : "")}: host, {workMs:F1} ms/s of work, {FramesSent} frames, {BytesSent / 1024} KB sent ({BytesSent / 1024.0 / s:F1} KB/s{(final ? " over the last interval" : "")}); units made {Spawns}, gone {Gones}, died {Deads}, infected {Infections}; moves {MovesSent} (threshold {_threshold:F2} cells), life {LivesSent}, building {BuildsSent}; {_recs.Count} units tracked; commands relayed {CmdsRelayed} (refused here, kept back {CmdsRefused}); {HeldBack} frames waited for a trailing player; {Returned} units came back to the game's list");
			if (_returnedTypes.Count > 0)
			{
				Log.Info("hints: units that left the game's list and came back, by type: " + string.Join(", ", _returnedTypes.OrderByDescending((KeyValuePair<string, int> kv) => kv.Value).Take(8).Select((KeyValuePair<string, int> kv) => kv.Key + " " + kv.Value)));
				_returnedTypes.Clear();
			}
		}
		else
		{
			Log.Info($"hints{(final ? " (total)" : "")}: joining, {workMs:F1} ms/s of work, {FramesApplied} frames, {BytesReceived / 1024} KB received; adopted {Adopted}, made {Created} (failed {CreateFailed}), corrected {Corrected} (jumps {Jumped}), life set {LifeSet}, killed {Killed}, disposed {Disposed}, own units taken away {ProvRemoved}, confirmed by id {Confirmed}, took over {TookOver}, stepped aside {SteppedAside}, infected {Infections}, census extra {CensusExtra} / missing {CensusMissing}; commands run {CmdsRun}; host tick {_lastHostTick}, here {SimContext.Tick}, {_bufferTicks} ticks behind the host's newest, {LateTotal + _lateItems} items late");
			if (_corrByType.Count > 0)
			{
				Log.Info("hints: corrections by type (count, mean drift in cells): " + string.Join(", ", _corrByType.OrderByDescending((KeyValuePair<string, (int n, double drift)> kv) => kv.Value.n).Take(8).Select((KeyValuePair<string, (int n, double drift)> kv) => $"{kv.Key} {kv.Value.n} {kv.Value.drift / Math.Max(1, kv.Value.n):F2}")));
				_corrByType.Clear();
			}
			if (_provByType.Count > 0)
			{
				Log.Info("hints: own units taken away by type: " + string.Join(", ", _provByType.OrderByDescending((KeyValuePair<string, int> kv) => kv.Value).Take(8).Select((KeyValuePair<string, int> kv) => kv.Key + " " + kv.Value)));
				_provByType.Clear();
			}
		}
		BytesSent = 0;
		if (!Host)
		{
			BytesReceived = 0;
		}
	}

	// ---- the host ----

	private sealed class Rec
	{
		public ulong Id;

		public DXEntity E;

		/// <summary>A player's unit or building (team Player): the zombies near it are "relevant".</summary>
		public bool Player;

		public DXComponent Life;

		public DXComponent Build;

		public bool HasBuild;

		public float X, Y;

		public int LifeSent;

		public float BuildSent;

		public bool Dead;

		public ushort Code;
	}

	private static readonly Dictionary<ulong, Rec> _recs = new Dictionary<ulong, Rec>();

	/// <summary>The same records as a list, for the frame's walk (removal swaps the last one in).</summary>
	private static readonly List<Rec> _recList = new List<Rec>();

	/// <summary>Host: entities added to the game since the last frame (from DXGame.AddEntityToList, any thread).</summary>
	private static readonly ConcurrentQueue<DXEntity> _added = new ConcurrentQueue<DXEntity>();

	/// <summary>DXEntity._Index: -1 once the entity left the game's list.</summary>
	private static readonly AccessTools.FieldRef<DXEntity, int> _index = AccessTools.FieldRefAccess<DXEntity, int>("_Index");

	private static Func<DXEntity, int> _team;

	/// <summary>
	/// Where the players are: a coarse grid (cells / <see cref="Bucket"/>) of the buckets within <see cref="Reach"/>
	/// buckets of a player's unit or building. Units there are hinted closely; the rest (zombies roaming the wilds) only
	/// when they stray far, which is most of the traffic saved.
	/// </summary>
	private const int Bucket = 8;

	private const int Reach = 3;

	private const int GridSide = 1024 / Bucket;

	private static readonly bool[] _near = new bool[GridSide * GridSide];

	/// <summary>A unit away from every player is hinted when it moved this far (cells) since its last hint.</summary>
	private const float FarMove = 3f;

	/// <summary>Host: a new entity in the game's list (any thread); the next frame looks at it.</summary>
	public static void OnAdded(DXEntity e)
	{
		if (On && Host && !_solo && e != null)
		{
			_added.Enqueue(e);
		}
	}

	private static int BucketOf(float v)
	{
		int b = (int)(v / Bucket);
		return (b < 0) ? 0 : ((b >= GridSide) ? (GridSide - 1) : b);
	}

	private static bool IsNear(PointF p)
	{
		return _near[BucketOf(p.Y) * GridSide + BucketOf(p.X)];
	}

	/// <summary>Remakes the grid of where the players are (every few frames: buildings don't move, armies slowly).</summary>
	private static void MarkNear()
	{
		Array.Clear(_near, 0, _near.Length);
		for (int i = 0; i < _recList.Count; i++)
		{
			Rec rec = _recList[i];
			if (!rec.Player || rec.Dead)
			{
				continue;
			}
			PointF p = rec.E.Position;
			int bx = BucketOf(p.X);
			int by = BucketOf(p.Y);
			int y0 = Math.Max(0, by - Reach);
			int y1 = Math.Min(GridSide - 1, by + Reach);
			int x0 = Math.Max(0, bx - Reach);
			int x1 = Math.Min(GridSide - 1, bx + Reach);
			for (int y = y0; y <= y1; y++)
			{
				int row = y * GridSide;
				for (int x = x0; x <= x1; x++)
				{
					_near[row + x] = true;
				}
			}
		}
	}

	private static void AddRec(Rec rec)
	{
		_recs[rec.Id] = rec;
		_recList.Add(rec);
	}

	private static long _frameNo;

	private static long _lastFrameTick;

	private static float _threshold = MoveMin;

	private static ulong[] _census = new ulong[0];

	private static int _censusPos;

	private static int _censusCycle;

	private static bool IsAlive(DXComponent life)
	{
		return life == null || (_lifeGet(life) + _pendingGet(life) > 0 && !_deathDone(life));
	}

	private static Rec NewRec(DXEntity e, TInfo info, List<Type> announce)
	{
		Rec rec = new Rec
		{
			Id = e.ID,
			E = e,
			Code = CodeOf(e.GetType(), info, announce)
		};
		Refresh(rec);
		rec.X = e.Position.X;
		rec.Y = e.Position.Y;
		rec.LifeSent = (rec.Life != null) ? _lifeGet(rec.Life) : 0;
		rec.Dead = !IsAlive(rec.Life);
		rec.BuildSent = (rec.Build != null) ? _buildGet(rec.Build) : 1f;
		return rec;
	}

	/// <summary>The entity's life and construction components (they come and go with the entity's state).</summary>
	private static void Refresh(Rec rec)
	{
		rec.Life = _getLife(rec.E);
		try
		{
			rec.Player = _team(rec.E) == 0;
		}
		catch
		{
			rec.Player = false;
		}
		if (InfoOf(rec.E.GetType()).Structure)
		{
			rec.Build = _getBuildable(rec.E);
			rec.HasBuild = rec.Build != null || rec.HasBuild;
		}
	}

	/// <summary>The host's units at the start: the joining PCs loaded the same ones, so nothing is sent for them.</summary>
	private static void TakeStock()
	{
		List<Type> announce = new List<Type>();
		foreach (DXEntity e in Engine.Entities(DXGame.Current))
		{
			if (e == null || e.Disposed || Engine.FreeingToPool(e) || SimContext.IsPrivate(e.ID))
			{
				continue;
			}
			TInfo info = InfoOf(e.GetType());
			if (info.Synced && !_recs.ContainsKey(e.ID))
			{
				AddRec(NewRec(e, info, announce));
			}
		}
		while (_added.TryDequeue(out _))
		{
		}
		MarkNear();
		// the codes in use from the start are announced with the first frame
		_pendingAnnounce.AddRange(announce);
		Log.Info($"Hint sync: {_recs.Count} units at the start");
	}

	private static readonly List<Type> _pendingAnnounce = new List<Type>();

	private struct Move
	{
		public Rec Rec;

		public float X, Y, D;
	}

	private static readonly List<Move> _moves = new List<Move>();

	/// <summary>One hint frame: what changed since the last one, within the budget, plus a census slice.</summary>
	private static void HostFrame(long tick)
	{
		DXGame g = DXGame.Current;
		if (g == null)
		{
			return;
		}
		_frameNo++;
		List<Type> announce = new List<Type>(_pendingAnnounce);
		_pendingAnnounce.Clear();
		List<Rec> spawns = new List<Rec>();
		List<ulong> dead = new List<ulong>();
		List<(Rec rec, int life)> lives = new List<(Rec, int)>();
		List<(Rec rec, float b)> builds = new List<(Rec, float)>();
		List<ulong> gone = null;
		_moves.Clear();
		// new entities since the last frame
		while (_added.TryDequeue(out var e))
		{
			if (e.Disposed || _index(e) < 0)
			{
				continue;
			}
			TInfo info = InfoOf(e.GetType());
			if (!info.Synced || SimContext.IsPrivate(e.ID) || (_recs.TryGetValue(e.ID, out var old) && old.E == e))
			{
				continue;
			}
			if (old != null)
			{
				// the id now belongs to another entity: the old one is gone
				RemoveRecAt(_recList.IndexOf(old));
				(gone ?? (gone = new List<ulong>())).Add(old.Id);
			}
			if (_goneIds.Remove(e.ID))
			{
				// it left the game's list and came back under the same id
				Returned++;
				_returnedTypes.TryGetValue(info.Name, out var rc);
				_returnedTypes[info.Name] = rc + 1;
			}
			Rec rec = NewRec(e, info, announce);
			AddRec(rec);
			spawns.Add(rec);
		}
		if ((_frameNo & 7) == 1)
		{
			MarkNear();
		}
		float near2 = _threshold * _threshold;
		const float far2 = FarMove * FarMove;
		bool refresh = (_frameNo & 15) == 0;
		for (int i = _recList.Count - 1; i >= 0; i--)
		{
			Rec rec = _recList[i];
			DXEntity e = rec.E;
			// gone: out of the game's list, disposed, or the object reused under another id
			if (e.Disposed || _index(e) < 0 || e.ID != rec.Id)
			{
				(gone ?? (gone = new List<ulong>())).Add(rec.Id);
				if (!e.Disposed && e.ID == rec.Id && _goneIds.Count < 100000)
				{
					_goneIds.Add(rec.Id);
				}
				RemoveRecAt(i);
				continue;
			}
			if (refresh && (rec.Life == null || rec.HasBuild || rec.Player))
			{
				Refresh(rec);
			}
			PointF p = e.Position;
			float dx = p.X - rec.X;
			float dy = p.Y - rec.Y;
			float d2 = dx * dx + dy * dy;
			if (d2 >= near2 && !rec.Dead && (d2 >= far2 || rec.Player || IsNear(p)))
			{
				_moves.Add(new Move
				{
					Rec = rec,
					X = p.X,
					Y = p.Y,
					// a unit near the players before one roaming the wilds
					D = (d2 >= far2 && !rec.Player && !IsNear(p)) ? d2 : (d2 + 1000f)
				});
			}
			if (rec.Life != null)
			{
				int life = _lifeGet(rec.Life);
				bool alive = IsAlive(rec.Life);
				if (!alive && !rec.Dead)
				{
					rec.Dead = true;
					rec.LifeSent = life;
					dead.Add(rec.Id);
				}
				else if (alive && life != rec.LifeSent)
				{
					lives.Add((rec, life));
				}
			}
			if (rec.HasBuild)
			{
				float b = (rec.Build != null) ? _buildGet(rec.Build) : 1f;
				if (rec.Build == null || Math.Abs(b - rec.BuildSent) >= 0.03f)
				{
					builds.Add((rec, b));
				}
			}
		}
		// the budget: most-moved first (near the players first); the threshold follows how many there are
		int budget = Budget;
		int lifeCap = Math.Max(64, budget / 2 / 12);
		if (lives.Count > lifeCap)
		{
			lives.RemoveRange(lifeCap, lives.Count - lifeCap);
		}
		int moveCap = Math.Max(32, (budget - lives.Count * 12 - builds.Count * 12) / MoveBytes);
		if (_moves.Count > moveCap)
		{
			_moves.Sort((Move a, Move b) => b.D.CompareTo(a.D));
			_moves.RemoveRange(moveCap, _moves.Count - moveCap);
			_threshold = Math.Min(2f, _threshold * 1.15f);
		}
		else if (_moves.Count < moveCap / 2)
		{
			_threshold = Math.Max(MoveMin, _threshold / 1.1f);
		}
		byte[] payload;
		using (MemoryStream ms = new MemoryStream(4096))
		{
			using BinaryWriter w = new BinaryWriter(ms);
			w.Write(Version);
			w.Write(tick);
			// types
			WriteCount(w, announce.Count);
			foreach (Type t in announce)
			{
				TInfo ti = InfoOf(t);
				w.Write(ti.Code);
				w.Write(ti.Name);
			}
			// units made
			WriteCount(w, spawns.Count);
			foreach (Rec rec in spawns)
			{
				PointF p = rec.E.Position;
				w.Write(rec.Id);
				w.Write(rec.Code);
				w.Write(p.X);
				w.Write(p.Y);
				w.Write(rec.LifeSent);
				w.Write((sbyte)Ownership.Of(rec.Id));
				w.Write(rec.HasBuild ? rec.BuildSent : 1f);
				w.Write((byte)(rec.Dead ? 1 : 0));
			}
			Spawns += spawns.Count;
			// gone and died
			WriteCount(w, gone?.Count ?? 0);
			if (gone != null)
			{
				foreach (ulong id in gone)
				{
					w.Write(id);
				}
				Gones += gone.Count;
			}
			WriteCount(w, dead.Count);
			foreach (ulong id in dead)
			{
				w.Write(id);
			}
			Deads += dead.Count;
			// moves: id and the place in 1/64 cells
			WriteCount(w, _moves.Count);
			foreach (Move m in _moves)
			{
				w.Write(m.Rec.Id);
				w.Write(Quant(m.X));
				w.Write(Quant(m.Y));
				m.Rec.X = m.X;
				m.Rec.Y = m.Y;
			}
			MovesSent += _moves.Count;
			// life
			WriteCount(w, lives.Count);
			foreach (var (rec, life) in lives)
			{
				w.Write(rec.Id);
				w.Write(life);
				rec.LifeSent = life;
			}
			LivesSent += lives.Count;
			// construction
			WriteCount(w, builds.Count);
			foreach (var (rec, b) in builds)
			{
				w.Write(rec.Id);
				w.Write(b);
				rec.BuildSent = b;
				if (rec.Build == null || b >= 1f)
				{
					rec.HasBuild = rec.Build != null;
				}
			}
			BuildsSent += builds.Count;
			// buildings infected
			List<ulong> infected = null;
			while (_infected.TryDequeue(out var ie))
			{
				if (!ie.Disposed && _recs.ContainsKey(ie.ID))
				{
					(infected ?? (infected = new List<ulong>())).Add(ie.ID);
				}
			}
			WriteCount(w, infected?.Count ?? 0);
			if (infected != null)
			{
				foreach (ulong id in infected)
				{
					w.Write(id);
				}
				Infections += infected.Count;
			}
			// the colonies' stocks: in the frame after any change (a joining PC decides on its orders' costs with them:
			// a colony that looked richer there placed buildings the host couldn't afford), and once a second
			if (ReadStockValues() || tick / StockTicks != (tick - FrameTicks) / StockTicks)
			{
				WriteStocks(w);
			}
			else
			{
				w.Write((byte)0);
			}
			WriteCensus(w);
			w.Flush();
			payload = ms.ToArray();
		}
		_s.HintBroadcast(MsgType.Hints, payload);
		FramesSent++;
		BytesSent += payload.Length;
	}

	/// <summary>A move's bytes on the wire (id, two quantized coordinates).</summary>
	private const int MoveBytes = 12;

	/// <summary>A coordinate in 1/64 cells (maps are at most 1024 cells wide).</summary>
	private static ushort Quant(float v)
	{
		int q = (int)Math.Round(v * 64f);
		return (ushort)((q < 0) ? 0 : ((q > 65535) ? 65535 : q));
	}

	private static float Dequant(ushort q)
	{
		return q / 64f;
	}

	private static void RemoveRecAt(int i)
	{
		if (i < 0)
		{
			return;
		}
		Rec rec = _recList[i];
		int last = _recList.Count - 1;
		_recList[i] = _recList[last];
		_recList.RemoveAt(last);
		if (_recs.TryGetValue(rec.Id, out var cur) && cur == rec)
		{
			_recs.Remove(rec.Id);
		}
	}

	private static void WriteCount(BinaryWriter w, int n)
	{
		uint v = (uint)n;
		while (v >= 0x80)
		{
			w.Write((byte)(v | 0x80));
			v >>= 7;
		}
		w.Write((byte)v);
	}

	private static int ReadCount(BinaryReader r)
	{
		int v = 0;
		int shift = 0;
		while (true)
		{
			byte b = r.ReadByte();
			v |= (b & 0x7F) << shift;
			if (b < 0x80)
			{
				break;
			}
			shift += 7;
			if (shift > 28)
			{
				throw new InvalidDataException("bad count");
			}
		}
		if (v < 0 || v > 1000000)
		{
			throw new InvalidDataException("bad count " + v);
		}
		return v;
	}

	private static List<object> ColonyStates()
	{
		List<object> states = new List<object>();
		if (Colonies.On)
		{
			for (int p = 0; p < Colonies.Players; p++)
			{
				states.Add(Colonies.StateOf(p));
			}
		}
		else
		{
			object ls = Hud.LevelState();
			if (ls != null)
			{
				states.Add(ls);
			}
		}
		return states;
	}

	/// <summary>Host: the colonies' stocks now (-1 for a colony without a state), colony by colony.</summary>
	private static int[] _stocks = new int[0];

	/// <summary>Host: reads the colonies' stocks into <see cref="_stocks"/>; true if they changed since the last read.</summary>
	private static bool ReadStockValues()
	{
		List<object> states = ColonyStates();
		int n = states.Count * _stockFields.Length;
		bool changed = n != _stocks.Length;
		if (changed)
		{
			_stocks = new int[n];
		}
		for (int p = 0; p < states.Count; p++)
		{
			for (int k = 0; k < _stockFields.Length; k++)
			{
				int v = (states[p] == null) ? (-1) : ((int)_stockFields[k].GetValue(states[p]));
				int at = p * _stockFields.Length + k;
				if (_stocks[at] != v)
				{
					_stocks[at] = v;
					changed = true;
				}
			}
		}
		return changed;
	}

	/// <summary>The stocks last read (<see cref="ReadStockValues"/>): the colony count, then each colony's.</summary>
	private static void WriteStocks(BinaryWriter w)
	{
		w.Write((byte)(_stocks.Length / Math.Max(1, _stockFields.Length)));
		foreach (int v in _stocks)
		{
			w.Write(v);
		}
	}

	/// <summary>A slice of the census: the next few hundred units by id, with type, place and life.</summary>
	private static void WriteCensus(BinaryWriter w)
	{
		if (_censusPos >= _census.Length)
		{
			_census = _recs.Keys.ToArray();
			Array.Sort(_census);
			_censusPos = 0;
			_censusCycle++;
		}
		int per = Math.Max(1, (_census.Length + CensusFrames - 1) / CensusFrames);
		int from = _censusPos;
		int to = Math.Min(_census.Length, from + per);
		_censusPos = to;
		w.Write(_censusCycle);
		w.Write((byte)((to >= _census.Length) ? 1 : 0));
		int n = 0;
		for (int i = from; i < to; i++)
		{
			if (_recs.ContainsKey(_census[i]))
			{
				n++;
			}
		}
		WriteCount(w, n);
		for (int i = from; i < to; i++)
		{
			if (_recs.TryGetValue(_census[i], out var rec))
			{
				PointF p = rec.E.Position;
				w.Write(_census[i]);
				w.Write(rec.Code);
				w.Write(Quant(p.X));
				w.Write(Quant(p.Y));
				// flags: 1 dead, 2 its life follows (not full)
				bool hurt = rec.Life != null && _lifeDamage(rec.Life) > 0;
				w.Write((byte)((rec.Dead ? 1 : 0) | (hurt ? 2 : 0)));
				if (hurt)
				{
					w.Write(_lifeGet(rec.Life));
				}
			}
		}
	}

	// ---- a joining PC ----

	/// <summary>What came from the host, in its order: relayed commands and hint frames, each with the host's tick.</summary>
	private static readonly ConcurrentQueue<(MsgType type, NetCommand cmd, byte[] data, long tick)> _inbound = new ConcurrentQueue<(MsgType, NetCommand, byte[], long)>();

	/// <summary>Units this PC's own simulation made, from any thread (they are provisional until the host confirms them).</summary>
	private static readonly ConcurrentQueue<DXEntity> _newLocal = new ConcurrentQueue<DXEntity>();

	private sealed class Prov
	{
		public DXEntity E;

		public double At;

		/// <summary>Its id when it became provisional (another id later: it was adopted as one of the host's).</summary>
		public ulong LocalId;
	}

	private static readonly List<Prov> _prov = new List<Prov>();

	private static readonly Dictionary<ulong, Prov> _provById = new Dictionary<ulong, Prov>();

	/// <summary>Units this PC made that took over a copy made from the host's hint (the same id, see <see cref="BeforeAdd"/>).</summary>
	public static long TookOver;

	/// <summary>The host's hint or census names this id: a provisional unit with it is the host's (confirmed).</summary>
	private static void Confirm(ulong id)
	{
		if (_provById.TryGetValue(id, out var p))
		{
			_provById.Remove(id);
			_prov.Remove(p);
			Confirmed++;
		}
	}

	public static long Confirmed;

	private static void DropProv(int i)
	{
		Prov p = _prov[i];
		_prov.RemoveAt(i);
		if (_provById.TryGetValue(p.LocalId, out var cur) && cur == p)
		{
			_provById.Remove(p.LocalId);
		}
	}

	/// <summary>
	/// A joining PC, before an entity joins the game's list, when its id is taken already:
	/// <list type="bullet">
	/// <item>by a copy made from the host's hint of the same type (the streams agree, this PC's own unit just came
	/// later): the copy steps aside and this PC's own unit, with the game's full state behind it, takes the id;</item>
	/// <item>by anything else (this PC's game made something else there): this PC's unit takes a local id - provisional,
	/// it goes unless the host's hints claim it - instead of the game giving it a new one from its maker's stream,
	/// which would shift every id that maker gives later.</item>
	/// </list>
	/// </summary>
	public static void BeforeAdd(DXEntity entity)
	{
		if (!On || Host || entity == null)
		{
			return;
		}
		DXGame g = DXGame.Current;
		ulong id = entity.ID;
		DXEntity old = g?.GetEntityByID(id);
		if (old == null || old == entity)
		{
			return;
		}
		try
		{
			if (_hostMade.ContainsKey(id) && old.GetType() == entity.GetType())
			{
				ReId(old, SimContext.NewLocalId());
				old.Dispose();
				TookOver++;
			}
			else
			{
				entity.ID = SimContext.NewLocalId();
				SteppedAside++;
			}
		}
		catch (Exception e)
		{
			Log.Warn("Hint sync: the id " + id.ToString("X") + " taken: " + e.Message);
		}
	}

	/// <summary>Units this PC made whose id was taken by something else (see <see cref="BeforeAdd"/>).</summary>
	public static long SteppedAside;

	/// <summary>Ids the census has shown in the current cycle, and since when the cycle runs.</summary>
	private static readonly HashSet<ulong> _seen = new HashSet<ulong>();

	private static int _seenCycle = -1;

	private static double _seenSince;

	/// <summary>Units made here from the host's hints, by id, when (a later local duplicate of one is dropped).</summary>
	private static readonly Dictionary<ulong, double> _hostMade = new Dictionary<ulong, double>();

	/// <summary>Units this PC's own simulation made, by id, when (kept <see cref="BornKeepMs"/>).</summary>
	private static readonly Dictionary<ulong, double> _bornAt = new Dictionary<ulong, double>();

	private const double BornKeepMs = 120000.0;

	private static long _lastHostTick = -1L;

	/// <summary>Called when an entity gets an id (any thread): a unit this PC's simulation made itself is provisional
	/// (not one made from the host's hints, nor the drawing's).</summary>
	public static void OnIdAssigned(DXEntity e, ulong id)
	{
		if (On && !Host && !_applying && e != null && SimContext.InSim && !SimContext.InVisual && Hud.ZXEntityType.IsInstanceOfType(e))
		{
			_newLocal.Enqueue(e);
		}
	}

	private static double NowMs => _clock.Elapsed.TotalMilliseconds;

	private static void FollowerBeforeTick(long tick)
	{
		double now = NowMs;
		// new provisional units (made by this PC's simulation since the last tick); one the host already has is confirmed
		while (_newLocal.TryDequeue(out var e))
		{
			ulong id = e.ID;
			if (e.Disposed || !InfoOf(e.GetType()).Synced)
			{
				continue;
			}
			// a census cycle that began before it can't have it (see CensusSweep)
			_bornAt[id] = now;
			if (_hostMade.ContainsKey(id) || _provById.ContainsKey(id))
			{
				continue;
			}
			Prov p = new Prov
			{
				E = e,
				At = now,
				LocalId = id
			};
			_prov.Add(p);
			_provById[id] = p;
		}
		// what came from the host for this tick and before, in its order (later ticks wait: this PC runs behind the host)
		FollowHostClock(tick, now);
		if (tick % AckTicks == 0)
		{
			_s.HintSendUp(MsgType.HintAck, delegate(BinaryWriter w)
			{
				w.Write(tick);
			});
		}
		int frames = 0;
		while (_inbound.TryPeek(out var head) && head.tick <= tick && _inbound.TryDequeue(out var item))
		{
			if (item.tick < tick)
			{
				_lateItems++;
				_lateWorst = (int)Math.Max(_lateWorst, Math.Min(int.MaxValue, tick - item.tick));
			}
			if (item.type == MsgType.HintCmd)
			{
				using (SimContext.Enter())
				{
					// the command's own stream, as on the host: what it makes gets the host's ids
					SimContext.FreeEnterContext(Driver.CommandKey(item.cmd));
					if (Patches._freeIdTrace)
					{
						SimContext.FreeNote = $"command {item.cmd.Player}/{item.cmd.Seq}";
					}
					try
					{
						Replay.Execute(item.cmd, _s.Me);
						CmdsRun++;
					}
					catch (Exception ex)
					{
						Log.Error("Hint sync: relayed command failed", ex);
					}
					finally
					{
						SimContext.FreeLeave();
					}
				}
				Deferred.RunDueFree(tick);
				continue;
			}
			ApplyFrame(item.data, tick);
			frames++;
		}
		// the corrections under way move on a step (the new ones take their first)
		if (_slides.Count > 0)
		{
			using (SimContext.Enter())
			{
				StepSlides();
			}
		}
		// provisional units the host never confirmed
		for (int i = _prov.Count - 1; i >= 0; i--)
		{
			Prov p = _prov[i];
			if (p.E.Disposed || p.E.ID != p.LocalId)
			{
				DropProv(i);
				continue;
			}
			if (now - p.At >= ProvisionalMs)
			{
				DropProv(i);
				if (_index(p.E) < 0)
				{
					// never joined the game (a building whose placement failed, a unit the game dropped): nothing to take away
					continue;
				}
				string pn = p.E.GetType().Name;
				_provByType.TryGetValue(pn, out var pc);
				_provByType[pn] = pc + 1;
				Remove(p.E);
				ProvRemoved++;
			}
		}
		if (_hostMade.Count > 0 && (tick & 1023) == 0)
		{
			// kept for two census cycles: a cycle's sweep must not take away a unit made here from a hint during it
			foreach (ulong id in _hostMade.Where((KeyValuePair<ulong, double> kv) => now - kv.Value > BornKeepMs).Select((KeyValuePair<ulong, double> kv) => kv.Key).ToList())
			{
				_hostMade.Remove(id);
			}
		}
		if (_bornAt.Count > 0 && (tick & 1023) == 0)
		{
			// two census cycles back is as far as a sweep looks
			foreach (ulong id in _bornAt.Where((KeyValuePair<ulong, double> kv) => now - kv.Value > BornKeepMs).Select((KeyValuePair<ulong, double> kv) => kv.Key).ToList())
			{
				_bornAt.Remove(id);
			}
		}
	}

	private static Type Resolve(ushort code)
	{
		_remoteTypes.TryGetValue(code, out var t);
		return t;
	}

	private static void ApplyFrame(byte[] data, long tick)
	{
		DXGame g = DXGame.Current;
		if (g == null)
		{
			return;
		}
		FramesApplied++;
		using MemoryStream ms = new MemoryStream(data);
		using BinaryReader r = new BinaryReader(ms);
		if (r.ReadByte() != Version)
		{
			return;
		}
		long hostTick = r.ReadInt64();
		_lastHostTick = hostTick;
		// the frame's positions are the host's after its tick hostTick - 1, this PC's are after tick - 1
		_frameLag = (int)Math.Max(-MaxLagTicks, Math.Min(MaxLagTicks, tick - hostTick));
		int n = ReadCount(r);
		for (int i = 0; i < n; i++)
		{
			ushort code = r.ReadUInt16();
			string name = r.ReadString();
			Type t = TypeByName(name);
			if (t == null)
			{
				Log.Warn("Hint sync: unknown unit type " + name);
			}
			_remoteTypes[code] = t;
		}
		_applying = true;
		try
		{
			using (SimContext.Enter())
			{
				// what the hints set off here (a death's effects...) draws from a stream of its own, not the shared ones
				SimContext.FreeEnterContext(0x4817000000000000uL);
				// units made
				n = ReadCount(r);
				for (int i = 0; i < n; i++)
				{
					ulong id = r.ReadUInt64();
					ushort code = r.ReadUInt16();
					float x = r.ReadSingle();
					float y = r.ReadSingle();
					int life = r.ReadInt32();
					int owner = r.ReadSByte();
					float build = r.ReadSingle();
					bool dead = r.ReadByte() != 0;
					Spawned(g, id, Resolve(code), x, y, life, owner, build, dead);
				}
				// gone
				n = ReadCount(r);
				for (int i = 0; i < n; i++)
				{
					DXEntity e = g.GetEntityByID(r.ReadUInt64());
					if (e != null && !e.Disposed)
					{
						Remove(e);
						Disposed++;
					}
				}
				// died
				n = ReadCount(r);
				for (int i = 0; i < n; i++)
				{
					DXEntity e = g.GetEntityByID(r.ReadUInt64());
					if (e != null && !e.Disposed)
					{
						Kill(e);
					}
				}
				// moves
				n = ReadCount(r);
				for (int i = 0; i < n; i++)
				{
					DXEntity e = g.GetEntityByID(r.ReadUInt64());
					float x = Dequant(r.ReadUInt16());
					float y = Dequant(r.ReadUInt16());
					if (e != null && !e.Disposed)
					{
						Correct(e, x, y, DriftTolerance, extrapolate: true);
					}
				}
				// life
				n = ReadCount(r);
				for (int i = 0; i < n; i++)
				{
					DXEntity e = g.GetEntityByID(r.ReadUInt64());
					int life = r.ReadInt32();
					if (e != null && !e.Disposed)
					{
						SetLife(e, life);
					}
				}
				// construction
				n = ReadCount(r);
				for (int i = 0; i < n; i++)
				{
					DXEntity e = g.GetEntityByID(r.ReadUInt64());
					float b = r.ReadSingle();
					if (e != null && !e.Disposed)
					{
						SetBuild(e, b);
					}
				}
				// buildings infected
				n = ReadCount(r);
				for (int i = 0; i < n; i++)
				{
					DXEntity e = g.GetEntityByID(r.ReadUInt64());
					if (e != null && !e.Disposed)
					{
						try
						{
							InfectHere(e);
						}
						catch (Exception ex)
						{
							Log.Warn("Hint sync: infecting " + e.GetType().Name + ": " + (ex.InnerException ?? ex).Message);
						}
					}
				}
				ReadStocks(r);
				ReadCensus(g, r);
			}
		}
		finally
		{
			SimContext.FreeLeave();
			_applying = false;
		}
	}

	/// <summary>The host made a unit: this PC's own copy becomes it (same type nearby), or it is made here.</summary>
	private static void Spawned(DXGame g, ulong id, Type t, float x, float y, int life, int owner, float build, bool dead)
	{
		DXEntity e = g.GetEntityByID(id);
		if (e != null && t != null && (object)e.GetType() != t)
		{
			// this PC made something else under the id (the games went apart there): the host's wins
			Remove(e);
			e = null;
		}
		if (e != null)
		{
			Confirm(id);
		}
		if (e == null && dead)
		{
			// a body the host has and this PC never had: nothing to show for it
			return;
		}
		if (e == null && t != null)
		{
			e = Adopt(t, id, x, y);
			if (e == null)
			{
				e = Create(g, t, id, x, y, owner);
			}
		}
		if (e == null)
		{
			return;
		}
		if (owner >= 0 && Ownership.On && Ownership.Of(id) != owner)
		{
			Ownership.Set(id, owner);
		}
		Correct(e, x, y, DriftTolerance);
		SetLife(e, life);
		if (build < 1f)
		{
			SetBuild(e, build);
		}
		if (dead)
		{
			Kill(e);
		}
	}

	/// <summary>The nearest provisional unit of the same type within reach takes the host's id.</summary>
	private static DXEntity Adopt(Type t, ulong id, float x, float y)
	{
		float reach = (InfoOf(t).Structure ? AdoptStructure : AdoptUnit);
		float best = reach * reach;
		int at = -1;
		for (int i = 0; i < _prov.Count; i++)
		{
			Prov p = _prov[i];
			DXEntity e = p.E;
			if (e.Disposed || (object)e.GetType() != t || e.ID != p.LocalId)
			{
				continue;
			}
			float dx = e.Position.X - x;
			float dy = e.Position.Y - y;
			float d = dx * dx + dy * dy;
			if (d <= best)
			{
				best = d;
				at = i;
			}
		}
		if (at < 0)
		{
			return null;
		}
		DXEntity found = _prov[at].E;
		DropProv(at);
		ReId(found, id);
		_hostMade[id] = NowMs;
		Adopted++;
		return found;
	}

	private static readonly FieldInfo _byIdField = AccessTools.Field(typeof(DXGame), "_EntitiesByID");

	/// <summary>Gives an entity another id: the engine's id table follows, the hash code stays (the per-type sets hash it).</summary>
	private static void ReId(DXEntity e, ulong id)
	{
		DXGame g = DXGame.Current;
		lock (DXGame.SyncLogic)
		{
			Dictionary<ulong, DXEntity> byId = _byIdField.GetValue(g) as Dictionary<ulong, DXEntity>;
			ulong old = e.ID;
			bool registered = byId != null && byId.TryGetValue(old, out var cur) && cur == e;
			int hash = e.HashCode;
			e.ID = id;
			e.HashCode = hash;
			if (registered)
			{
				byId.Remove(old);
				byId[id] = e;
			}
		}
	}

	/// <summary>Makes the host's unit here (from its template), with the host's id; a player's (owner &gt;= 0) is the
	/// player's before it joins the scene (what looks at it then - colours, the colony's lists - sees its colony).</summary>
	private static DXEntity Create(DXGame g, Type t, ulong id, float x, float y, int owner)
	{
		try
		{
			DXEntityTemplate tmpl = g.GetTemplateFromEntityType(t);
			if (tmpl == null)
			{
				CreateFailed++;
				return null;
			}
			DXEntity e = tmpl.CreateInstance(null) as DXEntity;
			if (e == null)
			{
				CreateFailed++;
				return null;
			}
			int hash = e.HashCode;
			e.ID = id;
			e.HashCode = hash;
			e.Position = new PointF(x, y);
			if (owner >= 0)
			{
				_makePlayers(e);
				if (Ownership.On)
				{
					Ownership.Set(id, owner);
				}
			}
			e.InvokeAddToScene(null);
			_hostMade[id] = NowMs;
			Created++;
			return e;
		}
		catch (Exception ex)
		{
			CreateFailed++;
			if (CreateFailed <= 5)
			{
				Log.Warn("Hint sync: making a " + t.Name + " failed: " + (ex.InnerException ?? ex).Message);
			}
			return null;
		}
	}

	/// <summary>Takes a unit away (the host no longer has it, or never had it).</summary>
	private static void Remove(DXEntity e)
	{
		try
		{
			e.Dispose();
		}
		catch (Exception ex)
		{
			Log.Warn("Hint sync: removing a " + e.GetType().Name + " failed: " + ex.Message);
		}
	}

	/// <summary>The host's unit died: this PC's copy dies too (the game's own death: sounds, effects, the body stays).</summary>
	private static void Kill(DXEntity e)
	{
		DXComponent life = _getLife(e);
		if (life == null)
		{
			Remove(e);
			Disposed++;
			return;
		}
		if (!IsAlive(life))
		{
			return;
		}
		_pendingSet(life, -(Math.Max(0, _lifeGet(life)) + 100000));
		Killed++;
	}

	private static void SetLife(DXEntity e, int life)
	{
		DXComponent c = _getLife(e);
		if (c == null || !IsAlive(c) || life <= 0)
		{
			return;
		}
		if (life == FullLife)
		{
			life = _lifeGet(c) + _lifeDamage(c);
		}
		if (_lifeGet(c) != life)
		{
			_lifeSet(c, life);
			LifeSet++;
		}
		_pendingSet(c, 0);
	}

	private static void SetBuild(DXEntity e, float b)
	{
		DXComponent c = _getBuildable(e);
		if (c == null)
		{
			return;
		}
		float cur = _buildGet(c);
		// finished on the host: the game finishes it here when it gets there
		float to = Math.Min(1f, b);
		if (Math.Abs(cur - to) >= 0.01f)
		{
			_buildSet(c, to);
		}
	}

	/// <summary>
	/// Moves a unit to where the host has it, if it is more than <paramref name="tolerance"/> cells off. With
	/// <paramref name="extrapolate"/> the host's position (from its tick, a tick or two from this PC's) is first carried
	/// forward by the unit's last step here. A moving unit up to <see cref="SnapDistance"/> off slides there over a few
	/// ticks (the drawn unit doesn't hop); one further off, or one without a moving body, jumps.
	/// </summary>
	private static void Correct(DXEntity e, float x, float y, float tolerance, bool extrapolate = false)
	{
		PointF cur = e.Position;
		if (extrapolate && _frameLag != 0 && !_slideAt.ContainsKey(e))
		{
			PointF last = e.LastPosition;
			x += (cur.X - last.X) * _frameLag;
			y += (cur.Y - last.Y) * _frameLag;
		}
		float dx = x - cur.X;
		float dy = y - cur.Y;
		float d2 = dx * dx + dy * dy;
		if (d2 < tolerance * tolerance)
		{
			return;
		}
		string tn = e.GetType().Name;
		_corrByType.TryGetValue(tn, out var ct);
		_corrByType[tn] = (ct.n + 1, ct.drift + Math.Sqrt(d2));
		PointF p = new PointF(x, y);
		DXPhysicBody body = e.Body;
		bool dynamic = body != null && body.Handle != IntPtr.Zero && e.PhysicalType == DXBodyType.Dynamic;
		if (dynamic && d2 < SnapDistance * SnapDistance)
		{
			StartSlide(e, dx, dy, (float)Math.Sqrt(d2));
			Corrected++;
			return;
		}
		if (_slideAt.TryGetValue(e, out var at))
		{
			RemoveSlideAt(at);
		}
		if (dynamic)
		{
			body.PhysicPosition = p;
		}
		if (body != null)
		{
			body.LastPositionComputed = p;
			body.PositionComputed = p;
		}
		e.LastPosition = p;
		e.Position = p;
		Jumped++;
		Corrected++;
	}

	private static void ReadStocks(BinaryReader r)
	{
		int n = r.ReadByte();
		if (n == 0)
		{
			return;
		}
		List<object> states = ColonyStates();
		for (int p = 0; p < n; p++)
		{
			for (int k = 0; k < _stockFields.Length; k++)
			{
				int v = r.ReadInt32();
				if (p < states.Count && states[p] != null && v >= 0)
				{
					_stockFields[k].SetValue(states[p], v);
				}
			}
		}
	}

	/// <summary>A census slice: units missing here are made, a drifted one moved; at the end of a cycle the units this
	/// PC has that the host hasn't shown in the whole cycle (and that aren't provisional) are taken away.</summary>
	private static void ReadCensus(DXGame g, BinaryReader r)
	{
		int cycle = r.ReadInt32();
		bool last = r.ReadByte() != 0;
		int n = ReadCount(r);
		if (cycle != _seenCycle)
		{
			_seen.Clear();
			_seenCycle = cycle;
			_seenSince = NowMs;
		}
		for (int i = 0; i < n; i++)
		{
			ulong id = r.ReadUInt64();
			ushort code = r.ReadUInt16();
			float x = Dequant(r.ReadUInt16());
			float y = Dequant(r.ReadUInt16());
			byte flags = r.ReadByte();
			bool dead = (flags & 1) != 0;
			int life = ((flags & 2) != 0) ? r.ReadInt32() : FullLife;
			_seen.Add(id);
			DXEntity e = g.GetEntityByID(id);
			if (e == null || e.Disposed)
			{
				if (!dead)
				{
					Type t = Resolve(code);
					if (t != null)
					{
						CensusMissing++;
						_missingTypes.TryGetValue(t.Name, out var mc);
						_missingTypes[t.Name] = mc + 1;
						Spawned(g, id, t, x, y, life, -1, 1f, dead: false);
					}
				}
				continue;
			}
			Confirm(id);
			Correct(e, x, y, CensusTolerance, extrapolate: true);
			if (dead)
			{
				Kill(e);
			}
			else
			{
				SetLife(e, life);
			}
		}
		if (last)
		{
			if (_missingTypes.Count > 0)
			{
				Log.Info("Hint sync: census - units the host has that weren't here, made: " + string.Join(", ", _missingTypes.OrderByDescending((KeyValuePair<string, int> kv) => kv.Value).Take(8).Select((KeyValuePair<string, int> kv) => kv.Key + " " + kv.Value)));
				_missingTypes.Clear();
			}
			CensusSweep(g);
		}
	}

	private static readonly Dictionary<string, int> _missingTypes = new Dictionary<string, int>();

	/// <summary>The end of a census cycle: shared units here the host didn't show (made before the cycle began) go.</summary>
	private static void CensusSweep(DXGame g)
	{
		// units that became the host's after the host began this cycle may not be in it: a margin for the network's delay
		double cycleStart = _seenSince - 2000.0;
		HashSet<DXEntity> provisional = new HashSet<DXEntity>(_prov.Select((Prov p) => p.E));
		List<DXEntity> extra = new List<DXEntity>();
		foreach (DXEntity e in Engine.Entities(g))
		{
			if (e == null || e.Disposed || Engine.FreeingToPool(e) || !InfoOf(e.GetType()).Synced)
			{
				continue;
			}
			ulong id = e.ID;
			if (_seen.Contains(id) || SimContext.IsPrivate(id) || provisional.Contains(e))
			{
				continue;
			}
			if (_hostMade.TryGetValue(id, out var at) && at >= cycleStart)
			{
				continue;
			}
			// made here after the host's cycle began: the host's census couldn't list it
			if (_bornAt.TryGetValue(id, out var born) && born >= cycleStart)
			{
				continue;
			}
			extra.Add(e);
		}
		foreach (DXEntity e in extra)
		{
			Remove(e);
		}
		CensusExtra += extra.Count;
		if (extra.Count > 0)
		{
			Log.Info($"Hint sync: census - {extra.Count} unit(s) here the host doesn't have, taken away: " + string.Join(", ", from e in extra
				group e by e.GetType().Name into k
				orderby k.Count() descending
				select k.Key + " " + k.Count()));
		}
	}
}
