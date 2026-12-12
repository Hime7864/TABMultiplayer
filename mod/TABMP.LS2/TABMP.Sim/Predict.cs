using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;

namespace TABMP.Sim;

/// <summary>
/// Draws this player's units starting to answer a move/attack right click at once, while the order itself waits for its
/// lockstep tick. At the click, for each selected unit that is this player's and can move, the target point, the unit's
/// speed and the tick the order will run at are recorded. Each frame before that tick the unit is drawn along the
/// straight line to the target by the wall time since the click, capped by the distance the unit covers in the current
/// input delay; the game's drawing never sees the offset anywhere else. It is added to the position the frame already
/// draws (<see cref="Smooth"/> saves the simulation's position, cell and angle before the frame and puts them back
/// before any tick), so the tick never sees it. When the order runs, another order replaces it, the unit dies or 1.5 s
/// pass without the order running, the drawn offset is blended out over 150 ms instead of snapping.
/// <para>Presentation only: off without <see cref="Smooth"/>, in a replay, or outside a running lockstep, and off with
/// <c>--no-predict-moves</c>. The animation is left alone (its state is read by the simulation); only the drawn
/// position and facing change for the frame.</para>
/// </summary>
public static class Predict
{
	/// <summary>One unit's prediction: where it was clicked to, how fast it moves, and the tick the order will run at.</summary>
	private sealed class Move
	{
		public DXEntity Entity;

		public ulong Id;

		public PointF Target;

		public float Speed;

		public long RunTick;

		/// <summary>The movable's target at the click: a change means an order (this one or another) ran.</summary>
		public bool OldHasTarget;

		public PointF OldTarget;

		/// <summary>Wall time at the last frame, and how much of it passed unpaused since the click.</summary>
		public double LastWall;

		public double ActiveMs;

		/// <summary>This frame's distance cap (speed x elapsed, capped by the input delay's distance).</summary>
		public float Budget;
	}

	/// <summary>A prediction that stopped extrapolating: its offset at that moment, eased to zero over <see cref="BlendMs"/>.</summary>
	private sealed class Fade
	{
		public DXEntity Entity;

		public PointF Offset;

		public double LastWall;

		public double AgeMs;

		public float Blend = 1f;
	}

	/// <summary>How long a cancelled/reconciled offset takes to reach zero, and when a prediction that never ran is dropped.</summary>
	private const double BlendMs = 150.0;

	private const double TimeoutMs = 1500.0;

	/// <summary>One tick in ms: the input delay's distance is speed x delay x this.</summary>
	private const double TickMs = 33.333333333333336;

	/// <summary>The predictions are recorded by the input (which runs while the previous tick's task may still be), so the lists are locked.</summary>
	private static readonly object _lock = new object();

	/// <summary>The predictions still extrapolating, and the offsets blending out (at most a few of each).</summary>
	private static readonly List<Move> _main = new List<Move>();

	private static readonly List<Fade> _fade = new List<Fade>();

	private static readonly Move[] NoMoves = new Move[0];

	private static readonly Fade[] NoFades = new Fade[0];

	/// <summary>The arrays the drawing reads: built before the frame and never changed while it draws (the scene update is parallel).</summary>
	private static volatile Move[] _mainFrame = NoMoves;

	private static volatile Fade[] _fadeFrame = NoFades;

	/// <summary>True only between <see cref="OpenFrame"/> and <see cref="CloseFrame"/>: the frame's positions are saved and will be restored.</summary>
	private static volatile bool _frame;

	private static MethodInfo _movable;

	private static MethodInfo _speed;

	private static MethodInfo _life;

	private static MethodInfo _alive;

	private static PropertyInfo _targetPosition;

	private static bool _initTried;

	private static bool _initOk;

	/// <summary>On: the option is set and the between-ticks drawing (whose save/restore this borrows) is on.</summary>
	private static bool Enabled
	{
		get
		{
			if (Config.Current != null && Config.Current.PredictMoves)
			{
				return Smooth.On;
			}
			return false;
		}
	}

	/// <summary>Patches the physics body's drawn position: the one place the frame's position is computed.</summary>
	public static void Patch(Harmony h)
	{
		try
		{
			MethodInfo getter = AccessTools.PropertyGetter(typeof(DXPhysicBody), "InterpolatedPosition");
			if (getter == null)
			{
				Log.Warn("Predict moves: DXPhysicBody.InterpolatedPosition not found - not patched");
				return;
			}
			h.Patch(getter, null, new HarmonyMethod(typeof(Predict), nameof(Interpolated_Postfix)));
		}
		catch (Exception e)
		{
			Log.Warn("Predict moves: not patched: " + e.Message);
		}
	}

	/// <summary>Resolves the game's movable component, its speed and life on first use; false if this build doesn't match.</summary>
	private static bool Init()
	{
		if (_initTried)
		{
			return _initOk;
		}
		_initTried = true;
		try
		{
			Type movableType = G.T("ZX.Components.CMovable");
			_movable = G.M("ZX.Entities.ZXEntity::method_0");
			if (_movable == null || _movable.ReturnType != movableType)
			{
				MethodInfo alt = G.M("ZX.Entities.ZXEntity::method_1");
				_movable = ((alt != null && alt.ReturnType == movableType) ? alt : null);
			}
			_targetPosition = movableType.GetProperty("TargetPosition", G.All);
			// method_16 is the speed getter (the walk/run/jump speed of the current mode); if a build's map gives it
			// another meaning, the only public float no-argument method of the component is the same getter.
			try
			{
				_speed = G.M("ZX.Components.CMovable::method_16");
			}
			catch
			{
				_speed = null;
			}
			if (_speed == null || _speed.ReturnType != typeof(float) || _speed.GetParameters().Length != 0)
			{
				_speed = null;
				MethodInfo[] methods = movableType.GetMethods(G.All);
				for (int i = 0; i < methods.Length; i++)
				{
					MethodInfo m = methods[i];
					if (m.IsPublic && !m.IsSpecialName && m.ReturnType == typeof(float) && m.GetParameters().Length == 0)
					{
						_speed = m;
						break;
					}
				}
			}
			try
			{
				_life = G.M("ZX.Entities.ZXEntity::method_11");
			}
			catch
			{
				_life = null;
			}
			try
			{
				_alive = G.M("ZX.Components.CLife::get_IsAlive");
			}
			catch
			{
				_alive = null;
			}
			_initOk = _movable != null && _speed != null;
			if (!_initOk)
			{
				Log.Warn("Predict moves: the game's movable component/speed not found - off");
			}
		}
		catch (Exception e)
		{
			_initOk = false;
			Log.Warn("Predict moves: " + e.Message + " - off");
		}
		return _initOk;
	}

	/// <summary>
	/// The player queued a right-click order: records a prediction for each selected unit that is this player's and can
	/// move. Never throws: it is called in the order capture, where a throw would let the order run on this PC only.
	/// </summary>
	public static void Record(HudSnapshot s)
	{
		try
		{
			if (s == null || !Enabled)
			{
				return;
			}
			// Shift queues the order behind the unit's current one: it doesn't run at the input delay's tick
			if ((s.Extra & Replay.ModShift) != 0)
			{
				return;
			}
			Session session = Session.Instance;
			if (session == null || !Session.LockstepRunning || session.Replaying || Replay.Active || SimContext.InSim)
			{
				return;
			}
			ILockstep lockstep = session.Lock;
			if (lockstep == null || s.Selection == null || s.Selection.Length == 0)
			{
				return;
			}
			DXGame game = DXGame.Current;
			if (game == null || !Init())
			{
				return;
			}
			// the game runs the order from the first selected unit: a builder's default command (on a building), or
			// no movable at all, moves nothing - there is nothing to predict
			DXEntity first = null;
			for (int i = 0; i < s.Selection.Length; i++)
			{
				DXEntity candidate = game.GetEntityByID(s.Selection[i]);
				if (Mine(candidate))
				{
					first = candidate;
					break;
				}
			}
			if (first == null)
			{
				return;
			}
			PropertyInfo defaultCommand = first.GetType().GetProperty("DefaultCommandWithRightClick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (defaultCommand != null && defaultCommand.GetValue(first) != null)
			{
				return;
			}
			if (_movable.Invoke(first, null) == null)
			{
				return;
			}
			long runTick = lockstep.NextTick + lockstep.Delay;
			double now = Driver.WallMs;
			PointF target = s.MousePoint;
			lock (_lock)
			for (int i = 0; i < s.Selection.Length; i++)
			{
				DXEntity e = game.GetEntityByID(s.Selection[i]);
				if (!Mine(e) || e.PhysicalType != DXBodyType.Dynamic)
				{
					continue;
				}
				object movable = _movable.Invoke(e, null);
				if (movable == null)
				{
					continue;
				}
				float speed;
				try
				{
					speed = Convert.ToSingle(_speed.Invoke(movable, null));
				}
				catch
				{
					continue;
				}
				if (!(speed > 0.01f))
				{
					continue;
				}
				// another order from this player: the old offset blends out while the new one starts
				for (int j = _main.Count - 1; j >= 0; j--)
				{
					if (_main[j].Id == e.ID)
					{
						BeginFade(_main[j], now);
						_main.RemoveAt(j);
					}
				}
				Move m = new Move
				{
					Entity = e,
					Id = e.ID,
					Target = target,
					Speed = speed,
					RunTick = runTick,
					LastWall = now
				};
				if (_targetPosition != null)
				{
					object old = _targetPosition.GetValue(movable);
					if (old is PointF p)
					{
						m.OldHasTarget = true;
						m.OldTarget = p;
					}
				}
				_main.Add(m);
			}
		}
		catch (Exception ex)
		{
			Log.Debug("Predict moves: record: " + ex.Message);
		}
	}

	/// <summary>
	/// This player's right-click command ran at <paramref name="tick"/>: the predictions it answers stop extrapolating
	/// and blend their drawn offset to zero.
	/// </summary>
	public static void OnOrderRun(HudSnapshot s, long tick)
	{
		try
		{
			if (s == null)
			{
				return;
			}
			double now = Driver.WallMs;
			lock (_lock)
			for (int i = _main.Count - 1; i >= 0; i--)
			{
				Move m = _main[i];
				// the prediction was for a later order (a newer click replaced it): leave it for its own tick
				if (tick < m.RunTick - 1)
				{
					continue;
				}
				if (!Selected(s, m.Id) || !SamePoint(m.Target, s.MousePoint))
				{
					continue;
				}
				BeginFade(m, now);
				_main.RemoveAt(i);
			}
		}
		catch (Exception ex)
		{
			Log.Debug("Predict moves: reconcile: " + ex.Message);
		}
	}

	/// <summary>Before the frame: ages the predictions, drops dead/expired ones, and says whether any is to be drawn.</summary>
	internal static bool OnFrameStart(bool paused)
	{
		try
		{
			if (!Enabled)
			{
				Stop();
				return false;
			}
			Session session = Session.Instance;
			if (session == null || !Session.LockstepRunning || session.Replaying)
			{
				Stop();
				return false;
			}
			double now = Driver.WallMs;
			if (paused)
			{
				// no game time passes: hold the offsets, and don't count the pause against the timeout
				lock (_lock)
				for (int i = 0; i < _main.Count; i++)
				{
					_main[i].LastWall = now;
				}
				lock (_lock)
				for (int j = 0; j < _fade.Count; j++)
				{
					_fade[j].LastWall = now;
				}
				return false;
			}
			lock (_lock)
			for (int i = _main.Count - 1; i >= 0; i--)
			{
				Move m = _main[i];
				if (m.Entity == null || m.Entity.Disposed)
				{
					_main.RemoveAt(i);
					continue;
				}
				double dt = now - m.LastWall;
				m.LastWall = now;
				m.ActiveMs += Clamp(dt);
				if (!Alive(m.Entity) || m.ActiveMs > TimeoutMs || TargetChanged(m))
				{
					BeginFade(m, now);
					_main.RemoveAt(i);
					continue;
				}
				m.Budget = Budget(m);
			}
			lock (_lock)
			for (int j = _fade.Count - 1; j >= 0; j--)
			{
				Fade f = _fade[j];
				if (f.Entity == null || f.Entity.Disposed)
				{
					_fade.RemoveAt(j);
					continue;
				}
				double dt = now - f.LastWall;
				f.LastWall = now;
				f.AgeMs += Clamp(dt);
				if (f.AgeMs >= BlendMs)
				{
					_fade.RemoveAt(j);
					continue;
				}
				double t = f.AgeMs / BlendMs;
				f.Blend = (float)(1.0 - t * t * (3.0 - 2.0 * t));
			}
			lock (_lock)
			return _main.Count > 0 || _fade.Count > 0;
		}
		catch (Exception e)
		{
			Log.Warn("Predict moves: frame: " + e.Message);
			Stop();
			return false;
		}
	}

	/// <summary>After the frame's positions are saved: takes the arrays the parallel scene update reads.</summary>
	internal static void OpenFrame()
	{
		lock (_lock)
		{
			_mainFrame = ((_main.Count == 0) ? NoMoves : _main.ToArray());
			_fadeFrame = ((_fade.Count == 0) ? NoFades : _fade.ToArray());
		}
		_frame = true;
	}

	/// <summary>After the frame (Smooth has restored the simulation's positions): no more offsets are applied.</summary>
	internal static void CloseFrame()
	{
		_frame = false;
		_mainFrame = NoMoves;
		_fadeFrame = NoFades;
	}

	/// <summary>The frame doesn't draw (a tick, a replay, Smooth off): no offsets are applied, but the predictions are kept.</summary>
	internal static void Suspend()
	{
		_frame = false;
		_mainFrame = NoMoves;
		_fadeFrame = NoFades;
	}

	/// <summary>Predictions are meaningless now (the lockstep stopped, Smooth is off): drop them.</summary>
	internal static void Stop()
	{
		lock (_lock)
		{
			_main.Clear();
			_fade.Clear();
		}
		Suspend();
	}

	/// <summary>Before the frame's scene update: turns a predicted unit toward its target (the angle is saved/restored by Smooth).</summary>
	internal static void ApplyFacing()
	{
		if (!_frame)
		{
			return;
		}
		Move[] moves = _mainFrame;
		for (int i = 0; i < moves.Length; i++)
		{
			Move m = moves[i];
			DXEntity e = m.Entity;
			if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic)
			{
				// Smooth saved the angle of the frame's dynamic entities only
				continue;
			}
			PointF p = e.Position;
			float dx = m.Target.X - p.X;
			float dy = m.Target.Y - p.Y;
			if (dx * dx + dy * dy > 0.0001f)
			{
				e.Angle = e.AngleToLookAt(m.Target);
			}
		}
	}

	/// <summary>The frame's physics body position: adds the predicted offset (drawing only; Smooth restores the position).</summary>
	private static void Interpolated_Postfix(DXPhysicBody __instance, ref PointF __result)
	{
		if (!_frame)
		{
			return;
		}
		DXEntity e = __instance.GameEntity;
		if (e != null)
		{
			Adjust(e, ref __result);
		}
	}

	private static void Adjust(DXEntity e, ref PointF p)
	{
		Move[] moves = _mainFrame;
		for (int i = 0; i < moves.Length; i++)
		{
			Move m = moves[i];
			if (!ReferenceEquals(m.Entity, e))
			{
				continue;
			}
			float dx = m.Target.X - p.X;
			float dy = m.Target.Y - p.Y;
			float d2 = dx * dx + dy * dy;
			if (d2 > 0.000001f)
			{
				float d = (float)Math.Sqrt(d2);
				float dist = Math.Min(m.Budget, d);
				if (dist > 0f)
				{
					p.X += dx / d * dist;
					p.Y += dy / d * dist;
				}
			}
			break;
		}
		Fade[] fades = _fadeFrame;
		for (int j = 0; j < fades.Length; j++)
		{
			Fade f = fades[j];
			if (ReferenceEquals(f.Entity, e))
			{
				p.X += f.Offset.X * f.Blend;
				p.Y += f.Offset.Y * f.Blend;
			}
		}
	}

	/// <summary>Starts a prediction blending out: its offset now, eased to zero over <see cref="BlendMs"/>.</summary>
	private static void BeginFade(Move m, double now)
	{
		if (m == null || m.Entity == null || m.Entity.Disposed)
		{
			return;
		}
		PointF offset = Offset(m, m.Entity.Position);
		if (offset.X == 0f && offset.Y == 0f)
		{
			return;
		}
		_fade.Add(new Fade
		{
			Entity = m.Entity,
			Offset = offset,
			LastWall = now
		});
	}

	/// <summary>The distance this prediction may have drawn so far: speed x unpaused time, capped by the input delay's distance.</summary>
	private static float Budget(Move m)
	{
		ILockstep lockstep = Session.Instance?.Lock;
		if (lockstep == null)
		{
			return 0f;
		}
		float byDelay = (float)(m.Speed * lockstep.Delay * TickMs / 1000.0);
		float byTime = (float)(m.Speed * m.ActiveMs / 1000.0);
		return Math.Min(byDelay, byTime);
	}

	/// <summary>The offset along the straight line to the target, capped by the remaining distance and the budget.</summary>
	private static PointF Offset(Move m, PointF p)
	{
		float dx = m.Target.X - p.X;
		float dy = m.Target.Y - p.Y;
		float d2 = dx * dx + dy * dy;
		if (d2 <= 0.000001f)
		{
			return PointF.Empty;
		}
		float d = (float)Math.Sqrt(d2);
		float dist = Math.Min(Budget(m), d);
		if (dist <= 0f)
		{
			return PointF.Empty;
		}
		return new PointF(dx / d * dist, dy / d * dist);
	}

	/// <summary>The unit's movable got a new target (an order, this one or another, has run): stop predicting.</summary>
	private static bool TargetChanged(Move m)
	{
		if (_targetPosition == null)
		{
			return false;
		}
		object movable = _movable.Invoke(m.Entity, null);
		if (movable == null)
		{
			return true;
		}
		object current = _targetPosition.GetValue(movable);
		if (!(current is PointF p))
		{
			// the old order finished (null): the new one is still queued, so keep predicting it
			return false;
		}
		if (!m.OldHasTarget)
		{
			return true;
		}
		return Math.Abs(p.X - m.OldTarget.X) > 0.01f || Math.Abs(p.Y - m.OldTarget.Y) > 0.01f;
	}

	/// <summary>This player's own unit (its colony's, when colonies are on).</summary>
	private static bool Mine(DXEntity e)
	{
		if (e == null || e.Disposed || !Ownership.IsPlayers(e))
		{
			return false;
		}
		if (!Ownership.On)
		{
			return true;
		}
		Session session = Session.Instance;
		return session != null && Ownership.Of(e) == session.MyColony;
	}

	private static bool Alive(DXEntity e)
	{
		if (e == null || e.Disposed)
		{
			return false;
		}
		try
		{
			object life = _life?.Invoke(e, null);
			if (life != null && _alive != null)
			{
				return (bool)_alive.Invoke(life, null);
			}
		}
		catch
		{
		}
		return true;
	}

	private static bool Selected(HudSnapshot s, ulong id)
	{
		for (int i = 0; i < s.Selection.Length; i++)
		{
			if (s.Selection[i] == id)
			{
				return true;
			}
		}
		return false;
	}

	private static bool SamePoint(PointF a, PointF b)
	{
		return Math.Abs(a.X - b.X) <= 0.01f && Math.Abs(a.Y - b.Y) <= 0.01f;
	}

	/// <summary>An unpaused frame's elapsed time, clamped so a stalled or hidden window doesn't jump the drawing.</summary>
	private static double Clamp(double dt)
	{
		if (dt < 0.0)
		{
			return 0.0;
		}
		return Math.Min(dt, 100.0);
	}
}
