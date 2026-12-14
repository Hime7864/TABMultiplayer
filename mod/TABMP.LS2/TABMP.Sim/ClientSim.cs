using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;

namespace TABMP.Sim;

/// <summary>
/// 0.25.16: client simulation of the players' units. Each PC draws the players' units (soldiers, heroes, workers: every
/// Human of team Player) at its own frame rate instead of in tick steps, so their movement, turning and animation are
/// not capped by the tick rate (the host's game rule, 15 to 90 a second).
/// <para>Drawing only, from the lockstep's own state. At the end of every tick (<see cref="AfterTick"/>) each player
/// unit's drawn state is recorded: its place on its physics path (the path through the physics steps' positions at the
/// steps' own times, so the drawn speed is even - the tick's own position moves 0.25 to 0.5 of a physics step a tick at
/// 30 ticks a second), its facing and its sprite animation. Each frame (<see cref="Begin_Prefix"/>, just before the
/// engine's per-frame scene update) a unit on screen is put in the state between the last two ticks that the frame's
/// time reaches - one tick behind the simulation, as the engine itself draws projectiles and heights - so its sprite,
/// shadow, selection circle and range ring are drawn from it; after the update (<see cref="End"/>, before anything else
/// reads the units: ticks, saves) every value is put back exactly. A frame past the latest tick (the next one is late,
/// e.g. while its physics step runs on its own thread) continues the last tick's movement and animation for up to half
/// a tick or two frames (at most <see cref="MaxAheadMs"/>), as the engine's own drawing does; the facing doesn't turn
/// past the latest tick. This drawing between ticks predicts nothing: the only correction it makes is the few ms of
/// movement a late tick's frames ran on.</para>
/// <para>This player's move orders are also drawn at the click, before they run: the move prediction
/// (ClientSim.Predict.cs).</para>
/// <para>On or off is the host's game rule (<see cref="Config.ClientSim"/>: the launcher's Client simulation switch,
/// next to the tick rate; a joining player's game takes it from the start state's header). Off, or --no-client-sim on one
/// PC: the units are drawn on the ticks, as up to 0.25.15.</para>
/// </summary>
public static partial class ClientSim
{
	/// <summary>A copy of the game's SpriteAnimation (a struct), kept without boxing it at every tick.</summary>
	private sealed class Box<T>
	{
		public T V;
	}

	private sealed class RefEq : IEqualityComparer<DXEntity>
	{
		public static readonly RefEq Instance = new RefEq();

		public bool Equals(DXEntity a, DXEntity b)
		{
			return a == b;
		}

		public int GetHashCode(DXEntity o)
		{
			return RuntimeHelpers.GetHashCode(o);
		}
	}

	/// <summary>One player unit: its drawn state at the last two ticks, and its own state while a frame draws it.</summary>
	private sealed class Track
	{
		public DXEntity E;

		public ulong Id;

		/// <summary>Its CSprite (null without one).</summary>
		public object Sprite;

		/// <summary>The recording (<see cref="_gen"/>) of the "1" values; the "0" values are the one before when <see cref="HasPrev"/>.</summary>
		public long Gen = -1L;

		public bool HasPrev;

		public PointF P0, P1;

		public float A0, A1;

		public int Start0, Start1;

		public object Anim0, Anim1;

		/// <summary>From "0" to "1" the unit moved more than a cell (drawn at "1" at once) / turned more than
		/// <see cref="MaxTurn"/> (turned at once).</summary>
		public bool Jump, Snap;

		/// <summary>The unit's own values while the frame's drawing state is in (<see cref="Begin_Prefix"/> to <see cref="End"/>).</summary>
		public bool Dynamic;

		public PointF SavePos, SaveLast, SaveCur;

		public float SaveAngle, SaveH;

		public int SaveStart;

		public object SaveAnim;

		/// <summary>The unit's move prediction (null: none), and the last walk it was seen in (box), for its predictions.</summary>
		public Pred P;

		public object MoveAnim;
	}

	/// <summary>The engine's physics step, 1/12 s of game time.</summary>
	private const double PhysicsMs = Driver.PhysicsMs;

	/// <summary>How far past the latest tick a frame may continue the last tick's movement and animation: half a tick, or
	/// two frames when frames come slower (a tick a frame late; at a tick rate above the frame rate the frame is drawn
	/// before its own ticks run), but never more than this many ms (the engine's own drawing runs up to half a physics
	/// step, 42 ms, past the newest positions).</summary>
	private const double MaxAheadMs = 35.0;

	/// <summary>A move of more than one cell in a tick is a jump (out of a building, a repair): drawn at once, not slid.</summary>
	private const float JumpSq = 1f;

	/// <summary>A turn of more than this in a tick is drawn at once (the game turns a walking unit 18 degrees a tick).</summary>
	private const float MaxTurn = 60f;

	/// <summary>Scene units around the camera in which units are drawn between ticks (sprites, shadows and selection
	/// circles reach past the unit's position).</summary>
	private const float CameraMargin = 6f;

	/// <summary>DXEntity._Position, and DXGame._EntitiesPerType (every entity by its type and each of its base types). Made
	/// by <see cref="Patch"/>, not by the type's initializer: End runs every frame and must never fail to load.</summary>
	private static AccessTools.FieldRef<DXEntity, PointF> _position;

	private static AccessTools.FieldRef<DXGame, Dictionary<Type, HashSet<DXEntity>>> _perType;

	private static Type _human;

	private static Func<DXEntity, object> _sprite;

	/// <summary>(sprite, box): the sprite's animation into the box / the box's into the sprite.</summary>
	private static Action<object, object> _animToBox;

	private static Action<object, object> _boxToAnim;

	private static Func<object, int> _getStart;

	private static Action<object, int> _setStart;

	private static Func<object> _newBox;

	private static bool _ready;

	private static bool _broken;

	/// <summary>Why it is off this session (for the log and the report; empty when on).</summary>
	private static string _offReason = "";

	/// <summary>On for this session (<see cref="Reset"/>): the game's rule (the host's), --no-client-sim not given here and nothing failed.</summary>
	private static bool _on;

	private static readonly Dictionary<DXEntity, Track> _map = new Dictionary<DXEntity, Track>(RefEq.Instance);

	private static readonly List<Track> _tracks = new List<Track>();

	/// <summary>The units in their drawing state now (restored by <see cref="End"/>).</summary>
	private static readonly List<Track> _applied = new List<Track>();

	/// <summary>Where each unit was drawn in the last frame: what reads a unit's position while the frame draws (its life
	/// bar) or before the next one's scene update (the camera that follows the selected unit) takes it from here.
	/// Written and read on the frame's thread only.</summary>
	private static readonly Dictionary<DXEntity, (ulong id, PointF at)> _drawn = new Dictionary<DXEntity, (ulong, PointF)>(RefEq.Instance);

	private static bool _open;

	/// <summary>The last recording: its number, the tick's game time and when the tick was due (wall ms, <see cref="Driver.WallMs"/>).</summary>
	private static long _gen;

	private static double _tickTime;

	private static double _dueMs;

	/// <summary>How far the last frame drew past the tick before the latest (in ticks), and that tick's recording.</summary>
	private static double _lastA;

	private static long _lastGen = -1L;

	/// <summary>The time between frames (ms, smoothed) and when the last one was drawn (<see cref="Driver.WallMs"/>).</summary>
	private static double _frameMs;

	private static double _lastFrameMs = -1.0;

	/// <summary>For the session report: frames that drew units between ticks, the units they drew, frames past the latest
	/// tick and frames that reached the limit.</summary>
	public static long Frames, UnitsDrawn, FramesAhead, FramesAtLimit;

	public static int MostUnits;

	/// <summary>Moves drawn at once (more than a cell in a tick) and turns drawn at once.</summary>
	public static long Jumps, Snaps;

	private static int _meterSites, _followSites;

	/// <summary>The session report's line.</summary>
	public static string Summary
	{
		get
		{
			if (!_on)
			{
				return "off" + _offReason;
			}
			if (Frames == 0)
			{
				return "on (no frame drew them)";
			}
			return $"on: {Frames} frames drew {UnitsDrawn / Frames} of them on average (most {MostUnits}); " + $"{100.0 * FramesAhead / Frames:0.#}% of the frames continued past the latest tick, {100.0 * FramesAtLimit / Frames:0.#}% reached the limit; " + $"{Jumps} jumps and {Snaps} sharp turns drawn at once";
		}
	}

	/// <summary>Builds the accessors and hooks the frame's scene update, the life bars and the camera that follows a unit.</summary>
	public static void Patch(Harmony h)
	{
		Type spriteType = G.T("ZX.Components.CSprite");
		FieldInfo anim = G.F("ZX.Components.CSprite::spriteAnimation_0");
		FieldInfo start = G.F("ZX.Components.CSprite::int_1");
		MethodInfo getSprite = G.M("ZX.Entities.ZXEntity::method_4");
		_human = G.T("ZX.Entities.Human");
		_position = AccessTools.FieldRefAccess<DXEntity, PointF>("_Position");
		_perType = AccessTools.FieldRefAccess<DXGame, Dictionary<Type, HashSet<DXEntity>>>("_EntitiesPerType");
		Type boxType = typeof(Box<>).MakeGenericType(anim.FieldType);
		FieldInfo boxValue = boxType.GetField("V");
		ParameterExpression e = Expression.Parameter(typeof(DXEntity), "e");
		_sprite = Expression.Lambda<Func<DXEntity, object>>(Expression.Convert(Expression.Call(Expression.Convert(e, getSprite.DeclaringType), getSprite), typeof(object)), e).Compile();
		ParameterExpression s = Expression.Parameter(typeof(object), "s");
		ParameterExpression b = Expression.Parameter(typeof(object), "b");
		ParameterExpression v = Expression.Parameter(typeof(int), "v");
		Expression sprite = Expression.Convert(s, spriteType);
		Expression box = Expression.Convert(b, boxType);
		_animToBox = Expression.Lambda<Action<object, object>>(Expression.Assign(Expression.Field(box, boxValue), Expression.Field(sprite, anim)), s, b).Compile();
		_boxToAnim = Expression.Lambda<Action<object, object>>(Expression.Assign(Expression.Field(sprite, anim), Expression.Field(box, boxValue)), s, b).Compile();
		_getStart = Expression.Lambda<Func<object, int>>(Expression.Field(sprite, start), s).Compile();
		_setStart = Expression.Lambda<Action<object, int>>(Expression.Assign(Expression.Field(sprite, start), v), s, v).Compile();
		_newBox = Expression.Lambda<Func<object>>(Expression.New(boxType)).Compile();
		h.Patch(AccessTools.Method(typeof(DXWorldGrid), "UpdateVisibleCells"), new HarmonyMethod(typeof(ClientSim), "Begin_Prefix"));
		_ready = true;
		PatchPredict(spriteType, anim, boxType, boxValue);
		// The life bar finds its unit's position as the frame draws, after End: it takes the drawn one.
		try
		{
			h.Patch(G.M("ZX.GUI.OEntityMeter::OnRender"), null, null, new HarmonyMethod(typeof(ClientSim), "Meter_Transpiler"));
		}
		catch (Exception ex)
		{
			Log.Warn("Client simulation: the life bars stay on the ticks: " + ex.Message);
		}
		// The HUD's camera that follows the selected unit (a key held) centres on where the unit is drawn.
		try
		{
			h.Patch(G.M("Class54::OnSetCamera"), null, null, new HarmonyMethod(typeof(ClientSim), "Follow_Transpiler"));
		}
		catch (Exception ex)
		{
			Log.Warn("Client simulation: the camera that follows a unit stays on the ticks: " + ex.Message);
		}
		Log.Info($"Client simulation: the players' units are drawn between ticks (life bar sites {_meterSites}, camera follow sites {_followSites})");
	}

	/// <summary>A new lockstep session (Driver.Begin): nothing recorded, the counters at zero, on unless --no-client-sim.</summary>
	public static void Reset()
	{
		End();
		_map.Clear();
		_tracks.Clear();
		_drawn.Clear();
		_gen = 0L;
		_tickTime = 0.0;
		_dueMs = 0.0;
		_lastA = 0.0;
		_lastGen = -1L;
		_frameMs = 0.0;
		_lastFrameMs = -1.0;
		Frames = 0L;
		UnitsDrawn = 0L;
		FramesAhead = 0L;
		FramesAtLimit = 0L;
		MostUnits = 0;
		Jumps = 0L;
		Snaps = 0L;
		// the game's rule (the host's, or the recording's), unless this PC was started with --no-client-sim
		Config cfg = Config.Current;
		bool rule = cfg?.ClientSim ?? true;
		bool here = !(cfg?.NoClientSim ?? false);
		_on = _ready && !_broken && rule && here;
		_offReason = _broken ? " (it failed, see the log)" : (!_ready ? " (not installed)" : (!here ? " (--no-client-sim on this PC)" : (!rule ? " (the host's choice for this game)" : "")));
		Log.Info(_on ? "Client simulation: the players' units are drawn at the frame rate, between the last two ticks" : ("Client simulation: off" + _offReason));
		ResetPredict();
	}

	/// <summary>
	/// End of tick <paramref name="n"/> (the tick's thread, under the logic lock, after the positions pass): every player
	/// unit's drawn state at this tick. Reads only.
	/// </summary>
	public static void AfterTick(DXGame g, long n)
	{
		if (!_on)
		{
			return;
		}
		try
		{
			long gen = ++_gen;
			_tickN = n;
			double t = g.GameTime;
			// the latest physics step's positions belong to its own time: the even path through them at this tick
			float u = (float)Math.Max(0.0, Math.Min(1.0, (t - DXPhysicWorld.LastGameTimeUpdatePhysics) / PhysicsMs));
			Dictionary<Type, HashSet<DXEntity>> perType = _perType(g);
			if (perType != null && perType.TryGetValue(_human, out HashSet<DXEntity> humans))
			{
				foreach (DXEntity e in humans)
				{
					Record(e, gen, u);
				}
			}
			// units not recorded this tick (dead, gone, no longer a player's) are forgotten
			for (int i = _tracks.Count - 1; i >= 0; i--)
			{
				Track tr = _tracks[i];
				if (tr.Gen != gen)
				{
					_map.Remove(tr.E);
					int last = _tracks.Count - 1;
					_tracks[i] = _tracks[last];
					_tracks.RemoveAt(last);
				}
			}
			_tickTime = t;
			_dueMs = Driver.LastTickDueMs;
		}
		catch (Exception ex)
		{
			Fail("recording tick " + n, ex);
		}
	}

	private static void Record(DXEntity e, long gen, float u)
	{
		if (e.Disposed || !e.InScene || !Ownership.IsPlayers(e))
		{
			return;
		}
		if (!_map.TryGetValue(e, out Track tr))
		{
			tr = new Track
			{
				E = e
			};
			_map.Add(e, tr);
			_tracks.Add(tr);
		}
		ulong id = e.ID;
		if (tr.Gen < 0 || tr.Id != id)
		{
			// new, or the pooled entity is another unit now
			tr.Id = id;
			tr.Gen = -1L;
			tr.Sprite = _sprite(e);
		}
		bool next = tr.Gen == gen - 1;
		if (next)
		{
			tr.P0 = tr.P1;
			tr.A0 = tr.A1;
			tr.Start0 = tr.Start1;
			object a = tr.Anim0;
			tr.Anim0 = tr.Anim1;
			tr.Anim1 = a;
		}
		tr.HasPrev = next;
		DXPhysicBody body = e.Body;
		if (e.PhysicalType == DXBodyType.Dynamic && body != null && body.Handle != IntPtr.Zero)
		{
			PointF p = body.LastPositionComputed;
			PointF q = body.PositionComputed;
			tr.P1 = new PointF(p.X + (q.X - p.X) * u, p.Y + (q.Y - p.Y) * u);
		}
		else
		{
			tr.P1 = e.Position;
		}
		tr.A1 = e.Angle;
		if (next)
		{
			float dx = tr.P1.X - tr.P0.X;
			float dy = tr.P1.Y - tr.P0.Y;
			tr.Jump = dx * dx + dy * dy > JumpSq;
			float d = Turn(tr.A0, tr.A1);
			tr.Snap = d > MaxTurn || d < 0f - MaxTurn;
			if (tr.Jump)
			{
				Jumps++;
			}
			if (tr.Snap)
			{
				Snaps++;
			}
		}
		object sprite = tr.Sprite;
		if (sprite != null)
		{
			if (tr.Anim1 == null)
			{
				tr.Anim1 = _newBox();
				tr.Anim0 = _newBox();
				tr.SaveAnim = _newBox();
			}
			_animToBox(sprite, tr.Anim1);
			tr.Start1 = _getStart(sprite);
			LearnMoveAnim(tr, e);
		}
		tr.Gen = gen;
	}

	/// <summary>
	/// The frame's scene update is about to run (DXGame.SetCamera, under the logic lock, after the last tick finished):
	/// the players' units on screen take the state the frame's time reaches between the last two ticks.
	/// </summary>
	private static void Begin_Prefix()
	{
		if (_open)
		{
			End();
		}
		if (_drawn.Count != 0)
		{
			_drawn.Clear();
		}
		if (!_on || _tracks.Count == 0 || !Session.LockstepRunning || Driver.InTick)
		{
			return;
		}
		long t0 = Perf.T;
		try
		{
			Apply();
		}
		catch (Exception ex)
		{
			Fail("drawing", ex);
		}
		Perf.Add(Perf.F.ClientSimDraw, t0);
	}

	private static void Apply()
	{
		Session s = Session.Instance;
		DXGame g = DXGame.Current;
		DXScene scene = DXScene.Current;
		if (s == null || s.Unpaced || g == null || scene == null)
		{
			return;
		}
		double tickMs = Driver.TickMs;
		double now = Driver.WallMs;
		// the wall time since the last frame: the predictions walk by it (none while paused; a hitch counts as 100 ms)
		double frameDt = 0.0;
		if (_lastFrameMs >= 0.0)
		{
			double dt = now - _lastFrameMs;
			if (dt > 0.0 && dt < 250.0)
			{
				_frameMs = (_frameMs <= 0.0) ? dt : (_frameMs * 0.9 + dt * 0.1);
			}
			frameDt = g.Paused ? 0.0 : Math.Max(0.0, Math.Min(100.0, dt));
		}
		_lastFrameMs = now;
		// ticks since the latest tick was due: the frame shows the tick before it and this much of the way on (1 = the
		// latest tick, more = past it)
		double a = (now - _dueMs) / tickMs;
		double maxA = 1.0 + Math.Min(MaxAheadMs, Math.Max(0.5 * tickMs, 2.0 * _frameMs)) / tickMs;
		bool atLimit = false;
		if (a < 0.0)
		{
			a = 0.0;
		}
		else if (a >= maxA)
		{
			a = maxA;
			atLimit = true;
		}
		if (g.Paused || Driver.Stalled)
		{
			// no tick is coming: the units stop at the latest tick, or where the last frame already drew them past it
			// (never pulled back)
			double hold = (_lastGen == _gen) ? Math.Max(1.0, _lastA) : 1.0;
			if (a > hold)
			{
				a = hold;
				atLimit = false;
			}
		}
		_lastA = a;
		_lastGen = _gen;
		float f = (float)a;
		// before the latest tick: the facing and the animation are still the tick before's
		bool before = a < 1.0;
		// the sprite's animation start moves by this, so its animation is at the frame's time
		int shift = g.GameTimeInt - (int)Math.Floor(_tickTime + (a - 1.0) * tickMs);
		// this player's move orders: the predicted units' drawn state for this frame (ClientSim.Predict.cs)
		PredictFrame(g, now, frameDt, f, before);
		RectangleF cam = scene.CameraArea;
		cam.Inflate(CameraMargin, CameraMargin);
		for (int i = 0; i < _tracks.Count; i++)
		{
			Track tr = _tracks[i];
			if (tr.Gen != _gen || !tr.HasPrev)
			{
				continue;
			}
			DXEntity e = tr.E;
			if (e.Disposed || e.ID != tr.Id || !e.InScene)
			{
				continue;
			}
			Pred pred = tr.P;
			PointF p0 = tr.P0;
			PointF p1 = tr.P1;
			PointF at = (pred != null) ? pred.Drawn : (tr.Jump ? p1 : new PointF(p0.X + (p1.X - p0.X) * f, p0.Y + (p1.Y - p0.Y) * f));
			if (!cam.Contains(DXWorldGrid.ScenePointFromWorldPoint(at)))
			{
				continue;
			}
			// the unit's own values first, so End can put them back whatever happens below
			DXPhysicBody body = e.Body;
			tr.Dynamic = e.PhysicalType == DXBodyType.Dynamic && body != null && body.Handle != IntPtr.Zero;
			tr.SavePos = _position(e);
			tr.SaveAngle = e.Angle;
			tr.SaveH = e.H;
			if (tr.Dynamic)
			{
				tr.SaveLast = body.LastPositionComputed;
				tr.SaveCur = body.PositionComputed;
			}
			object sprite = tr.Sprite;
			if (sprite != null)
			{
				_animToBox(sprite, tr.SaveAnim);
				tr.SaveStart = _getStart(sprite);
			}
			_applied.Add(tr);
			_open = true;
			// the position: the scene update sets it from the body's interpolation, which gives it back unchanged when
			// both ends are the drawn position (the setter then returns at once: the world grid is not touched)
			_position(e) = at;
			if (tr.Dynamic)
			{
				body.LastPositionComputed = at;
				body.PositionComputed = at;
			}
			// the facing: turned between the two ticks, never past the latest (a prediction's own)
			float angle = tr.A1;
			if (pred != null)
			{
				angle = pred.Angle;
			}
			else if (before && !tr.Snap)
			{
				angle = Wrap(tr.A0 + Turn(tr.A0, tr.A1) * f);
			}
			e.Angle = angle;
			// the animation at the frame's time: the tick before's when the latest tick started another one (a
			// prediction's walk or stance on its own clock)
			if (sprite != null)
			{
				if (pred != null && pred.Pose != null)
				{
					_boxToAnim(sprite, pred.Pose);
					_setStart(sprite, g.GameTimeInt - pred.PoseElapsed);
				}
				else
				{
					int start = tr.SaveStart;
					if (before && tr.Start0 != tr.Start1)
					{
						_boxToAnim(sprite, tr.Anim0);
						start = tr.Start0;
					}
					_setStart(sprite, start + shift);
				}
			}
			_drawn[e] = (tr.Id, at);
		}
		int n = _applied.Count;
		if (n > 0)
		{
			Frames++;
			UnitsDrawn += n;
			if (n > MostUnits)
			{
				MostUnits = n;
			}
			if (a > 1.0)
			{
				FramesAhead++;
			}
			if (atLimit)
			{
				FramesAtLimit++;
			}
		}
	}

	/// <summary>
	/// The frame's scene update is done (the frame's game-logic hook, before the ticks; also before any next scene update
	/// and when a session starts): every unit's own values back, exactly.
	/// </summary>
	public static void End()
	{
		if (!_open)
		{
			return;
		}
		long t0 = Perf.T;
		for (int i = 0; i < _applied.Count; i++)
		{
			Track tr = _applied[i];
			try
			{
				DXEntity e = tr.E;
				_position(e) = tr.SavePos;
				e.Angle = tr.SaveAngle;
				e.H = tr.SaveH;
				if (tr.Dynamic)
				{
					DXPhysicBody body = e.Body;
					body.LastPositionComputed = tr.SaveLast;
					body.PositionComputed = tr.SaveCur;
				}
				if (tr.Sprite != null)
				{
					_boxToAnim(tr.Sprite, tr.SaveAnim);
					_setStart(tr.Sprite, tr.SaveStart);
				}
			}
			catch (Exception ex)
			{
				Fail("putting a unit back", ex);
			}
		}
		_applied.Clear();
		_open = false;
		Perf.Add(Perf.F.ClientSimRestore, t0);
	}

	/// <summary>The life bar's (OEntityMeter.OnRender) read of its unit's position: where the unit was drawn this frame.</summary>
	public static PointF DrawnPosition(DXEntity e)
	{
		if (_drawn.Count != 0 && e != null && _drawn.TryGetValue(e, out (ulong id, PointF at) d) && d.id == e.ID)
		{
			return d.at;
		}
		return e.Position;
	}

	/// <summary>The followed unit's interpolated position (Class54.OnSetCamera): where it was drawn in the last frame.</summary>
	public static PointF DrawnBodyPosition(DXPhysicBody body)
	{
		DXEntity e = body.GameEntity;
		if (_drawn.Count != 0 && e != null && _drawn.TryGetValue(e, out (ulong id, PointF at) d) && d.id == e.ID)
		{
			return d.at;
		}
		return body.InterpolatedPosition;
	}

	private static IEnumerable<CodeInstruction> Meter_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo get = AccessTools.PropertyGetter(typeof(DXEntity), "Position");
		MethodInfo repl = AccessTools.Method(typeof(ClientSim), "DrawnPosition");
		_meterSites = 0;
		foreach (CodeInstruction ci in instructions)
		{
			if (ci.Calls(get))
			{
				ci.opcode = OpCodes.Call;
				ci.operand = repl;
				_meterSites++;
			}
			yield return ci;
		}
	}

	private static IEnumerable<CodeInstruction> Follow_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo get = AccessTools.PropertyGetter(typeof(DXPhysicBody), "InterpolatedPosition");
		MethodInfo repl = AccessTools.Method(typeof(ClientSim), "DrawnBodyPosition");
		_followSites = 0;
		foreach (CodeInstruction ci in instructions)
		{
			if (ci.Calls(get))
			{
				ci.opcode = OpCodes.Call;
				ci.operand = repl;
				_followSites++;
			}
			yield return ci;
		}
	}

	/// <summary>The turn from <paramref name="from"/> to <paramref name="to"/> the short way round, in (-180, 180].</summary>
	private static float Turn(float from, float to)
	{
		float d = (to - from) % 360f;
		if (d > 180f)
		{
			d -= 360f;
		}
		else if (d <= -180f)
		{
			d += 360f;
		}
		return d;
	}

	/// <summary>An angle in [0, 360), as the game keeps a unit's facing.</summary>
	private static float Wrap(float a)
	{
		a %= 360f;
		if (a < 0f)
		{
			a += 360f;
		}
		return a;
	}

	/// <summary>Logs the failure once and turns the client simulation off for good (units already in their drawing state
	/// are still put back by <see cref="End"/>; the next frame clears the drawn positions).</summary>
	private static void Fail(string what, Exception ex)
	{
		if (!_broken)
		{
			Log.Error("Client simulation failed (" + what + "); the players' units are drawn on the ticks from now on", ex);
		}
		_broken = true;
		_on = false;
		_offReason = " (it failed, see the log)";
	}
}
