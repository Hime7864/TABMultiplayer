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
/// not capped by the tick rate (the host's game rule, 12 to 120 a second).
/// <para>Drawing only, from the lockstep's own state. At the end of every tick (<see cref="AfterTick"/>) each player
/// unit's drawn state is recorded in a short history: its place on its physics path (the path through the physics
/// steps' positions at the steps' own times, so the drawn speed is even - the tick's own position moves 0.25 to 0.5 of a
/// physics step a tick at 30 ticks a second), its facing and its sprite animation. Each frame (<see cref="Begin_Prefix"/>,
/// just before the engine's per-frame scene update) a unit on screen is put in the state the drawing clock reaches
/// between two recorded ticks, so its sprite, shadow, selection circle and range ring are drawn from it; after the
/// update (<see cref="End"/>, before anything else reads the units: ticks, saves) every value is put back exactly.</para>
/// <para>0.25.17: the drawing clock is a playout buffer, as a networked game draws other players from a jitter buffer.
/// It runs a little behind the latest tick - at least a tick, more when ticks come unevenly - and at the wall clock's
/// pace, eased by up to 10% faster or 25% slower to keep that lag (<see cref="UpdateClock"/>). A tick that comes later
/// than the lag allows (the lockstep waiting for another player, a physics step on its own thread, a slow tick) holds
/// the units where they are and lengthens the lag by that much; a lag with room to spare for a few seconds shortens. It
/// never draws past the latest tick and never goes back. Before, the frames drew one tick behind and continued past the
/// latest tick for up to 35 ms: at a high tick rate (11 ms a tick at 90) the lockstep's waits outlasted that, and the
/// units stopped and then jumped ahead - worse the higher the rate.</para>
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

	/// <summary>One player unit: its drawn state at the recent ticks, and its own state while a frame draws it.</summary>
	private sealed class Track
	{
		public DXEntity E;

		public ulong Id;

		/// <summary>Its CSprite (null without one).</summary>
		public object Sprite;

		/// <summary>Its latest recording (<see cref="_gen"/>) and the first of the unbroken run of recordings before it that
		/// the history still has (-1: none).</summary>
		public long Gen = -1L;

		public long First = -1L;

		/// <summary>The history: recording g in slot g % <see cref="_ring"/> - the drawn position, facing, sprite animation
		/// (boxes) and its start.</summary>
		public PointF[] Pos;

		public float[] Ang;

		public int[] Start;

		public object[] Anim;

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

	/// <summary>The playout buffer: how far behind the latest tick the units may be drawn at most (ms of game time; the
	/// history covers it), and the head room a late tick adds to it beyond its own lateness.</summary>
	private const double MaxBufferMs = 150.0;

	private const double LateStepMs = 4.0;

	/// <summary>The buffer shortens when it kept more than <see cref="SpareMs"/> of game time in hand for a whole window of
	/// this many ms of wall time (by half the excess).</summary>
	private const double ShrinkWindowMs = 3000.0;

	private const double SpareMs = 4.0;

	/// <summary>The drawing clock's pace: the wall clock's, plus the gap to its target lag over this many ms, within
	/// <see cref="MinRate"/> to <see cref="MaxRate"/>; a gap of more than <see cref="SnapMs"/> (a resync, a very long
	/// wait) is crossed at once.</summary>
	private const double CatchMs = 300.0;

	private const double MinRate = 0.75;

	private const double MaxRate = 1.1;

	private const double SnapMs = 1000.0;

	/// <summary>A move of more than one cell in a tick is a jump (out of a building, a repair): drawn at once, not slid.</summary>
	private const float JumpSq = 1f;

	/// <summary>A turn of more than this in a tick is drawn at once (the game turns a unit 540 degrees a second: 18 a tick
	/// at 30 ticks a second, 45 at 12).</summary>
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

	/// <summary>The last recording: its number and the tick's game time. The history keeps the last <see cref="_ring"/>
	/// recordings (enough for <see cref="MaxBufferMs"/> and two ticks at the session's tick rate).</summary>
	private static long _gen;

	private static double _tickTime;

	private static int _ring = 4;

	/// <summary>The drawing clock (game ms; <see cref="_clockOn"/>: started this session), its target lag behind the
	/// latest tick (ms) and the wall time of the last frame (<see cref="Driver.WallMs"/>; -1: none yet).</summary>
	private static double _draw;

	private static bool _clockOn;

	private static double _buffer;

	private static double _lastFrameMs = -1.0;

	/// <summary>The least game time the drawing clock had in hand in this shrink window, and when the window started.</summary>
	private static double _minMargin = double.MaxValue;

	private static double _windowStart;

	/// <summary>This frame's two recordings around the drawing clock (older, newer) and the way from one to the other.</summary>
	private static long _sa, _sb;

	private static float _sw;

	/// <summary>For the session report: frames that drew units between ticks, the units they drew, the frames held for a
	/// late tick, and the lag behind the latest tick (sum over the frames, most).</summary>
	public static long Frames, UnitsDrawn, FramesHeld;

	public static double LagSum, LagMost;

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
			return $"on: {Frames} frames drew {UnitsDrawn / Frames} of them on average (most {MostUnits}); drawn {LagSum / Frames:0} ms behind the latest tick on average (most {LagMost:0}); " + $"{100.0 * FramesHeld / Frames:0.#}% of the frames held them for a late tick; {Jumps} jumps and {Snaps} sharp turns drawn at once";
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
		// the history covers the longest buffer and two ticks, at this session's tick rate
		double tickMs = Driver.TickMs;
		_ring = Math.Max(4, (int)Math.Ceiling((MaxBufferMs + 2.0 * tickMs) / tickMs) + 2);
		_draw = 0.0;
		_clockOn = false;
		_buffer = tickMs + LateStepMs;
		_lastFrameMs = -1.0;
		_minMargin = double.MaxValue;
		_windowStart = 0.0;
		Frames = 0L;
		UnitsDrawn = 0L;
		FramesHeld = 0L;
		LagSum = 0.0;
		LagMost = 0.0;
		MostUnits = 0;
		Jumps = 0L;
		Snaps = 0L;
		// the game's rule (the host's, or the recording's), unless this PC was started with --no-client-sim
		Config cfg = Config.Current;
		bool rule = cfg?.ClientSim ?? true;
		bool here = !(cfg?.NoClientSim ?? false);
		_on = _ready && !_broken && rule && here;
		_offReason = _broken ? " (it failed, see the log)" : (!_ready ? " (not installed)" : (!here ? " (--no-client-sim on this PC)" : (!rule ? " (the host's choice for this game)" : "")));
		Log.Info(_on ? $"Client simulation: the players' units are drawn at the frame rate, from a buffer of {_ring} ticks" : ("Client simulation: off" + _offReason));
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
		if (tr.Pos == null || tr.Pos.Length != _ring)
		{
			tr.Pos = new PointF[_ring];
			tr.Ang = new float[_ring];
			tr.Start = new int[_ring];
			tr.Anim = null;
			tr.Gen = -1L;
		}
		bool next = tr.Gen == gen - 1;
		if (!next)
		{
			tr.First = gen;
		}
		else if (gen - tr.First >= _ring)
		{
			tr.First = gen - _ring + 1;
		}
		int slot = (int)(gen % _ring);
		DXPhysicBody body = e.Body;
		PointF at;
		if (e.PhysicalType == DXBodyType.Dynamic && body != null && body.Handle != IntPtr.Zero)
		{
			PointF p = body.LastPositionComputed;
			PointF q = body.PositionComputed;
			at = new PointF(p.X + (q.X - p.X) * u, p.Y + (q.Y - p.Y) * u);
		}
		else
		{
			at = e.Position;
		}
		tr.Pos[slot] = at;
		tr.Ang[slot] = e.Angle;
		if (next)
		{
			int prev = (int)((gen - 1) % _ring);
			float dx = at.X - tr.Pos[prev].X;
			float dy = at.Y - tr.Pos[prev].Y;
			if (dx * dx + dy * dy > JumpSq)
			{
				Jumps++;
			}
			float d = Turn(tr.Ang[prev], tr.Ang[slot]);
			if (d > MaxTurn || d < 0f - MaxTurn)
			{
				Snaps++;
			}
		}
		object sprite = tr.Sprite;
		if (sprite != null)
		{
			if (tr.Anim == null)
			{
				tr.Anim = new object[_ring];
				for (int i = 0; i < _ring; i++)
				{
					tr.Anim[i] = _newBox();
				}
				tr.SaveAnim = tr.SaveAnim ?? _newBox();
			}
			_animToBox(sprite, tr.Anim[slot]);
			tr.Start[slot] = _getStart(sprite);
			LearnMoveAnim(tr, e, tr.Anim[slot]);
		}
		tr.Gen = gen;
	}

	/// <summary>
	/// The frame's scene update is about to run (DXGame.SetCamera, under the logic lock, after the last tick finished):
	/// the players' units on screen take the state the drawing clock reaches between two recorded ticks.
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
		double now = Driver.WallMs;
		// the wall time since the last frame: the drawing clock and the predictions walk by it (none while paused; a
		// hitch counts as 100 ms)
		double frameDt = (_lastFrameMs < 0.0 || g.Paused) ? 0.0 : Math.Max(0.0, Math.Min(100.0, now - _lastFrameMs));
		_lastFrameMs = now;
		bool held = UpdateClock(now, frameDt);
		Locate(_draw);
		// the sprite's animation start moves by this, so its animation is at the drawing clock's time
		int shift = g.GameTimeInt - (int)Math.Floor(_draw);
		// this player's move orders: the predicted units' drawn state for this frame (ClientSim.Predict.cs)
		PredictFrame(g, now, frameDt);
		RectangleF cam = scene.CameraArea;
		cam.Inflate(CameraMargin, CameraMargin);
		for (int i = 0; i < _tracks.Count; i++)
		{
			Track tr = _tracks[i];
			if (tr.Gen != _gen)
			{
				continue;
			}
			DXEntity e = tr.E;
			if (e.Disposed || e.ID != tr.Id || !e.InScene)
			{
				continue;
			}
			Pred pred = tr.P;
			Pair(tr, out int sa, out int sb, out float w);
			PointF at = (pred != null) ? pred.Drawn : PosAt(tr, sa, sb, w);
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
			// the facing between the two ticks (a prediction's own)
			e.Angle = (pred != null) ? pred.Angle : AngleAt(tr, sa, sb, w);
			// the animation at the drawing clock's time: the older tick's, which runs until the newer one (a prediction's
			// walk or stance on its own clock)
			if (sprite != null && tr.Anim != null)
			{
				if (pred != null && pred.Pose != null)
				{
					_boxToAnim(sprite, pred.Pose);
					_setStart(sprite, g.GameTimeInt - pred.PoseElapsed);
				}
				else
				{
					int slot = (w >= 1f) ? sb : sa;
					_boxToAnim(sprite, tr.Anim[slot]);
					_setStart(sprite, tr.Start[slot] + shift);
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
			if (held)
			{
				FramesHeld++;
			}
			double lag = _tickTime - _draw;
			LagSum += lag;
			if (lag > LagMost)
			{
				LagMost = lag;
			}
		}
	}

	/// <summary>
	/// The drawing clock for this frame (<paramref name="dt"/>: the wall ms since the last frame, 0 while paused): on at
	/// the wall clock's pace, eased towards its target lag behind the latest tick (the buffer), never past the latest
	/// tick nor before the history. True: it caught up with the latest tick and holds there (a late tick; the buffer
	/// grows by the lateness).
	/// </summary>
	private static bool UpdateClock(double now, double dt)
	{
		double tickMs = Driver.TickMs;
		double latest = _tickTime;
		double oldest = latest - (Math.Min(_gen, _ring) - 1) * tickMs;
		double target = latest - _buffer;
		if (!_clockOn)
		{
			_clockOn = true;
			_draw = target;
			_windowStart = now;
		}
		else
		{
			double gap = target - _draw;
			if (gap > SnapMs || gap < 0.0 - SnapMs)
			{
				_draw = target;
			}
			else
			{
				_draw += dt * Math.Max(MinRate, Math.Min(MaxRate, 1.0 + gap / CatchMs));
			}
		}
		bool held = false;
		if (_draw > latest)
		{
			// the next tick is later than the buffer allowed: hold at the latest, and keep that much more in hand
			_buffer = Math.Min(MaxBufferMs, _buffer + (_draw - latest) + LateStepMs);
			_draw = latest;
			held = true;
		}
		if (_draw < oldest)
		{
			_draw = oldest;
		}
		// a buffer that kept more than it needed for a whole window shortens by half the excess (at least a tick)
		_minMargin = Math.Min(_minMargin, latest - _draw);
		if (now - _windowStart >= ShrinkWindowMs)
		{
			double spare = _minMargin - SpareMs;
			if (spare > 0.0)
			{
				_buffer = Math.Max(tickMs, _buffer - 0.5 * spare);
			}
			_minMargin = double.MaxValue;
			_windowStart = now;
		}
		return held;
	}

	/// <summary>The two recordings around game time <paramref name="t"/> (a tick apart: <see cref="_sa"/>,
	/// <see cref="_sb"/>) and the way from the older to the newer (<see cref="_sw"/>, 1 = at the newer).</summary>
	private static void Locate(double t)
	{
		double back = Math.Max(0.0, (_tickTime - t) / Driver.TickMs);
		long i = (long)Math.Floor(back);
		_sb = _gen - i;
		_sa = _sb - 1;
		_sw = (float)(1.0 - (back - i));
	}

	/// <summary>This frame's two recordings for a unit (slots in its history) and the way between them; a unit whose
	/// history starts later is drawn at its first recording.</summary>
	private static void Pair(Track tr, out int sa, out int sb, out float w)
	{
		long a = _sa;
		long b = _sb;
		w = _sw;
		if (b > tr.Gen)
		{
			b = tr.Gen;
			w = 1f;
		}
		if (b <= tr.First)
		{
			a = (b = tr.First);
			w = 1f;
		}
		else if (a < tr.First)
		{
			a = tr.First;
		}
		sa = (int)(a % _ring);
		sb = (int)(b % _ring);
	}

	/// <summary>The drawn position between two recordings (a move of more than a cell between them is drawn at once).</summary>
	private static PointF PosAt(Track tr, int sa, int sb, float w)
	{
		PointF p = tr.Pos[sa];
		PointF q = tr.Pos[sb];
		float dx = q.X - p.X;
		float dy = q.Y - p.Y;
		if (w >= 1f || dx * dx + dy * dy > JumpSq)
		{
			return q;
		}
		return new PointF(p.X + dx * w, p.Y + dy * w);
	}

	/// <summary>The drawn facing between two recordings (a turn of more than <see cref="MaxTurn"/> between them is drawn at once).</summary>
	private static float AngleAt(Track tr, int sa, int sb, float w)
	{
		float d = Turn(tr.Ang[sa], tr.Ang[sb]);
		if (w >= 1f || d > MaxTurn || d < 0f - MaxTurn)
		{
			return tr.Ang[sb];
		}
		return Wrap(tr.Ang[sa] + d * w);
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
