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
/// lockstep tick. At the click, for each selected unit that is this player's and can move, the target, the unit's
/// speed and the tick the order will run at are recorded. The group's shape is kept: every unit's drawn target is the
/// click point shifted by its position relative to the selection's centroid, so the group moves in parallel instead of
/// bunching into one spot.
/// <para>Only the drawing moves: the offset is added to the renderer's per-object pixel corners
/// (<see cref="DXObject.PreComputeGeometryMatrixes"/>, called on the render thread) after the object's state has been
/// computed, so the simulation's position, cell, scene-object area and the renderer's own culling area are never
/// touched. The angle is set for the frame and restored by <see cref="Smooth"/>; the sprite's flip is set too, because
/// the game only updates it when the atlas row changes.</para>
/// <para>While the order waits the unit leads at <see cref="PredictLeadFactor"/> of its speed, capped by the remaining
/// distance and the input delay's distance. After the order runs the offset keeps its world direction and shrinks at
/// <see cref="CatchUpFactor"/> of the speed, no faster than the real unit's forward movement, so the drawn unit never
/// moves backwards. If the real unit stops moving that way for <see cref="StallMs"/>, or after 1.5 s, the offset fades
/// over <see cref="FadeMs"/>. Cancels use the same fade. Off without <see cref="Smooth"/>, in a replay, outside a
/// running lockstep, and with <c>--no-predict-moves</c>.</para>
/// </summary>
public static class Predict
{
	private enum Phase
	{
		Lead,
		CatchUp,
		Fade,
		Removed
	}

	/// <summary>One unit's prediction: its target, speed, the tick its order runs at, and the drawing offset.</summary>
	private sealed class Prediction
	{
		public DXEntity Entity;

		public ulong Id;

		/// <summary>The click point (for matching the command) and this unit's shifted target (for drawing/facing).</summary>
		public PointF ClickTarget;

		public PointF Target;

		public float Speed;

		public long RunTick;

		/// <summary>The movable's target at the click: a change means an order (this one or another) ran.</summary>
		public bool OldHasTarget;

		public PointF OldTarget;

		public Phase Phase;

		/// <summary>Wall time at the last frame, and the unpaused time in the current phase.</summary>
		public double LastWall;

		public double LeadMs;

		public double CatchUpMs;

		public double StallMs;

		public double FadeMs;

		/// <summary>The world-space offset drawn now, its fixed catch-up direction and length.</summary>
		public PointF Offset;

		public PointF Dir;

		public float OffsetLen;

		public PointF FadeFrom;

		/// <summary>The real position at the last frame (for the forward movement during the catch-up).</summary>
		public PointF LastRealPos;

		/// <summary>The angle set for the frame (the scene object's flip is set from it).</summary>
		public float PredAngle;

		/// <summary>Set when the first frame after the prediction ended has fixed the real flip.</summary>
		public bool RemovedApplied;
	}

	/// <summary>How much of its speed a unit is drawn leading at while its order waits.</summary>
	private const float PredictLeadFactor = 0.6f;

	/// <summary>How fast the offset shrinks after the order runs, as a fraction of the unit's speed.</summary>
	private const float CatchUpFactor = 0.5f;

	/// <summary>The smooth fade of a cancelled/expired offset, and how long a unit may not move forward before it fades.</summary>
	private const double FadeMs = 400.0;

	private const double StallMs = 200.0;

	/// <summary>How long a prediction may wait for its order (and then catch up) before it fades.</summary>
	private const double TimeoutMs = 1500.0;

	/// <summary>One tick in ms: the input delay's lead is speed x factor x delay x this.</summary>
	private const double TickMs = 33.333333333333336;

	/// <summary>The isometric world-to-scene scale (a world offset's scene delta).</summary>
	private const float SceneScale = 0.70710677f;

	private static readonly List<Prediction> _all = new List<Prediction>();

	/// <summary>Per entity, the scene-space offset the renderer adds for this frame (built in OpenFrame, read by the render thread).</summary>
	private static readonly Dictionary<ulong, PointF> _draw = new Dictionary<ulong, PointF>();

	private static readonly AccessTools.FieldRef<DXObject, PointF[]> _points = AccessTools.FieldRefAccess<DXObject, PointF[]>("_InternalPointsObjectAreaToPixelArea4");

	/// <summary>The input runs while the previous tick's task may still be, so the list is locked.</summary>
	private static readonly object _lock = new object();

	/// <summary>True between <see cref="OpenFrame"/> and <see cref="CloseFrame"/>: the frame's scene offsets are applied.</summary>
	private static volatile bool _frame;

	private static MethodInfo _movable;

	private static MethodInfo _speed;

	private static MethodInfo _life;

	private static MethodInfo _alive;

	private static PropertyInfo _targetPosition;

	private static bool _initTried;

	private static bool _initOk;

	/// <summary>On: the option is set and the between-ticks drawing (which saves the angle this borrows) is on.</summary>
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

	/// <summary>Patches the renderer's per-object pixel corners: the drawing offset is added there, never to the object's state.</summary>
	public static void Patch(Harmony h)
	{
		try
		{
			MethodInfo method = AccessTools.Method(typeof(DXObject), "PreComputeGeometryMatrixes");
			if (method == null)
			{
				Log.Warn("Predict moves: DXObject.PreComputeGeometryMatrixes not found - not patched");
				return;
			}
			h.Patch(method, null, new HarmonyMethod(typeof(Predict), nameof(Geometry_Postfix)));
		}
		catch (Exception e)
		{
			Log.Warn("Predict moves: not patched: " + e.Message);
		}
	}

	/// <summary>Resolves the game's movable component, its speed, life and target on first use; false if this build doesn't match.</summary>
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
			// the units that get a prediction, with their positions at the click (for the group's centroid)
			List<(DXEntity e, PointF pos, float speed, bool oldHas, PointF old)> units = new List<(DXEntity, PointF, float, bool, PointF)>();
			PointF sum = PointF.Empty;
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
				bool oldHas = false;
				PointF old = PointF.Empty;
				if (_targetPosition != null)
				{
					object value = _targetPosition.GetValue(movable);
					if (value is PointF p)
					{
						oldHas = true;
						old = p;
					}
				}
				PointF pos = e.Position;
				units.Add((e, pos, speed, oldHas, old));
				sum = new PointF(sum.X + pos.X, sum.Y + pos.Y);
			}
			if (units.Count == 0)
			{
				return;
			}
			PointF centroid = new PointF(sum.X / units.Count, sum.Y / units.Count);
			long runTick = lockstep.NextTick + lockstep.Delay;
			double now = Driver.WallMs;
			PointF click = s.MousePoint;
			lock (_lock)
			{
				for (int i = 0; i < units.Count; i++)
				{
					var u = units[i];
					// another order from this player: the old offset fades while the new lead starts
					for (int j = _all.Count - 1; j >= 0; j--)
					{
						Prediction old2 = _all[j];
						if (old2.Id == u.e.ID && (old2.Phase == Phase.Lead || old2.Phase == Phase.CatchUp))
						{
							BeginFade(old2, now);
						}
					}
					Prediction p = new Prediction
					{
						Entity = u.e,
						Id = u.e.ID,
						ClickTarget = click,
						Target = new PointF(click.X + (u.pos.X - centroid.X), click.Y + (u.pos.Y - centroid.Y)),
						Speed = u.speed,
						RunTick = runTick,
						OldHasTarget = u.oldHas,
						OldTarget = u.old,
						Phase = Phase.Lead,
						LastWall = now,
						PredAngle = u.e.Angle
					};
					_all.Add(p);
				}
			}
		}
		catch (Exception ex)
		{
			Log.Debug("Predict moves: record: " + ex.Message);
		}
	}

	/// <summary>
	/// This player's right-click command ran at <paramref name="tick"/>: the predictions it answers stop leading and
	/// catch up to the real units.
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
			{
				for (int i = _all.Count - 1; i >= 0; i--)
				{
					Prediction p = _all[i];
					if (p.Phase != Phase.Lead || p.Entity == null || p.Entity.Disposed)
					{
						continue;
					}
					// the prediction was for a later order (a newer click replaced it): leave it for its own tick
					if (tick < p.RunTick - 1)
					{
						continue;
					}
					if (!Selected(s, p.Id) || !SamePoint(p.ClickTarget, s.MousePoint))
					{
						continue;
					}
					StartCatchUp(p, now);
				}
			}
		}
		catch (Exception ex)
		{
			Log.Debug("Predict moves: reconcile: " + ex.Message);
		}
	}

	/// <summary>Before the frame: ages the predictions, drops finished ones, and says whether any is to be drawn.</summary>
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
				{
					for (int i = 0; i < _all.Count; i++)
					{
						Prediction p = _all[i];
						p.LastWall = now;
						DXEntity e = p.Entity;
						if (e != null && !e.Disposed && e.SceneObject != null)
						{
							// no frame opens while paused: put the real facing back for the frames that still draw
							e.SceneObject.FlipX = FlipFor(e.Angle);
						}
					}
				}
				return false;
			}
			lock (_lock)
			{
				for (int i = _all.Count - 1; i >= 0; i--)
				{
					Prediction p = _all[i];
					if (p.Entity == null || p.Entity.Disposed)
					{
						_all.RemoveAt(i);
						continue;
					}
					double dt = Clamp(now - p.LastWall);
					p.LastWall = now;
					switch (p.Phase)
					{
					case Phase.Removed:
						if (p.RemovedApplied || p.Entity.SceneObject == null)
						{
							_all.RemoveAt(i);
						}
						break;
					case Phase.Lead:
						p.LeadMs += dt;
						if (p.LeadMs > TimeoutMs || !Alive(p.Entity) || TargetChanged(p))
						{
							BeginFade(p, now);
						}
						else
						{
							p.Offset = LeadOffset(p);
						}
						break;
					case Phase.CatchUp:
						p.CatchUpMs += dt;
						PointF real = p.Entity.Position;
						float forward = Dot(real.X - p.LastRealPos.X, real.Y - p.LastRealPos.Y, p.Dir);
						p.LastRealPos = real;
						if (forward <= 0.0001f)
						{
							p.StallMs += dt;
						}
						else
						{
							p.StallMs = 0.0;
						}
						if (p.StallMs >= StallMs || p.CatchUpMs >= TimeoutMs || !Alive(p.Entity))
						{
							BeginFade(p, now);
						}
						else
						{
							// shrink no faster than the real unit's forward movement this frame: the drawn position
							// (real + offset) can never go backwards along the move direction
							float shrink = (float)Math.Min(CatchUpFactor * p.Speed * (dt / 1000.0), Math.Max(0f, forward));
							p.OffsetLen -= shrink;
							if (p.OffsetLen <= 0.0001f)
							{
								End(p);
							}
							else
							{
								p.Offset = new PointF(p.Dir.X * p.OffsetLen, p.Dir.Y * p.OffsetLen);
							}
						}
						break;
					case Phase.Fade:
						p.FadeMs += dt;
						if (p.FadeMs >= FadeMs)
						{
							End(p);
						}
						else
						{
							double t = p.FadeMs / FadeMs;
							float k = (float)(1.0 - t * t * (3.0 - 2.0 * t));
							p.Offset = new PointF(p.FadeFrom.X * k, p.FadeFrom.Y * k);
						}
						break;
					}
				}
				return _all.Count > 0;
			}
		}
		catch (Exception e)
		{
			Log.Warn("Predict moves: frame: " + e.Message);
			Stop();
			return false;
		}
	}

	/// <summary>
	/// Before the frame's scene update: a leading unit is turned toward its target and its sprite's flip is forced (the
	/// game only updates the flip when the atlas row changes). After the order runs the game's real angle is used.
	/// </summary>
	internal static void ApplyFacing()
	{
		if (!_frame || Driver.InTick || SimContext.InSim)
		{
			return;
		}
		try
		{
			lock (_lock)
			{
				for (int i = 0; i < _all.Count; i++)
				{
					Prediction p = _all[i];
					DXEntity e = p.Entity;
					if (e == null || e.Disposed)
					{
						continue;
					}
					DXObject scene = e.SceneObject;
					if (p.Phase == Phase.Lead)
					{
						if (e.PhysicalType != DXBodyType.Dynamic)
						{
							continue;
						}
						PointF pos = e.Position;
						float dx = p.Target.X - pos.X;
						float dy = p.Target.Y - pos.Y;
						if (dx * dx + dy * dy <= 0.0001f)
						{
							continue;
						}
						float angle = e.AngleToLookAt(p.Target);
						e.Angle = angle;
						p.PredAngle = angle;
						if (scene != null)
						{
							scene.FlipX = FlipFor(angle);
						}
					}
					else if (p.Phase == Phase.CatchUp)
					{
						// the order has run: the game's real facing is the right one
						if (scene != null && !HasLead(p.Id))
						{
							scene.FlipX = FlipFor(e.Angle);
						}
					}
					else if (!HasActive(p.Id))
					{
						// the first frame after the prediction ended: the real angle is back, so the real flip is right
						if (scene != null)
						{
							scene.FlipX = FlipFor(e.Angle);
							if (p.Phase == Phase.Removed)
							{
								p.RemovedApplied = true;
							}
						}
					}
				}
			}
		}
		catch (Exception e2)
		{
			Log.Warn("Predict moves: facing: " + e2.Message);
		}
	}

	/// <summary>
	/// The renderer's per-object pixel corners: adds the predicted scene offset there, on the render thread only.
	/// The object's stored position/area (which simulation components read) is never touched.
	/// </summary>
	private static void Geometry_Postfix(DXObject __instance)
	{
		if (_draw.Count == 0)
		{
			return;
		}
		try
		{
			DXEntity e = __instance.EntityOwner;
			if (e == null || e.Disposed || !_draw.TryGetValue(e.ID, out var sceneOffset))
			{
				return;
			}
			DXObject root = e.SceneObject;
			DXObject grid = root?.Parent;
			PointF[] points = _points(__instance);
			if (grid == null || points == null)
			{
				return;
			}
			PointF origin = grid.ObjectPointToPixelPoint(PointF.Empty, true);
			PointF moved = grid.ObjectPointToPixelPoint(sceneOffset, true);
			float dx = moved.X - origin.X;
			float dy = moved.Y - origin.Y;
			for (int i = 0; i < points.Length; i++)
			{
				points[i].X += dx;
				points[i].Y += dy;
			}
		}
		catch
		{
		}
	}

	/// <summary>Before a frame: forgets the last frame's draw offsets (a new frame builds them in OpenFrame).</summary>
	internal static void ClearRender()
	{
		_draw.Clear();
	}

	/// <summary>After the frame's positions are saved: takes the draw offsets the renderer will add.</summary>
	internal static void OpenFrame()
	{
		_draw.Clear();
		lock (_lock)
		{
			for (int i = 0; i < _all.Count; i++)
			{
				Prediction p = _all[i];
				if (p.Offset.X == 0f && p.Offset.Y == 0f)
				{
					continue;
				}
				PointF s = WorldToScene(p.Offset);
				if (_draw.TryGetValue(p.Id, out var current))
				{
					_draw[p.Id] = new PointF(current.X + s.X, current.Y + s.Y);
				}
				else
				{
					_draw[p.Id] = s;
				}
			}
		}
		_frame = true;
	}

	/// <summary>After the frame (Smooth has restored the simulation's angle): no more facing is applied.</summary>
	internal static void CloseFrame()
	{
		_frame = false;
	}

	/// <summary>The frame doesn't draw (a tick, a replay, Smooth off): no offsets are applied, but the predictions are kept.</summary>
	internal static void Suspend()
	{
		_frame = false;
		_draw.Clear();
		ResetFlips();
	}

	/// <summary>Predictions are meaningless now (the lockstep stopped, Smooth is off): drop them and their draw offsets.</summary>
	internal static void Stop()
	{
		ResetFlips();
		lock (_lock)
		{
			_all.Clear();
		}
		_draw.Clear();
		_frame = false;
	}

	/// <summary>Puts the real sprite flip back when no prediction frame is drawn (drawing only).</summary>
	private static void ResetFlips()
	{
		try
		{
			lock (_lock)
			{
				for (int i = 0; i < _all.Count; i++)
				{
					DXEntity e = _all[i].Entity;
					if (e != null && !e.Disposed && e.SceneObject != null)
					{
						e.SceneObject.FlipX = FlipFor(e.Angle);
					}
				}
			}
		}
		catch
		{
		}
	}

	/// <summary>Starts a prediction catching up: the offset keeps its direction and shrinks at half speed.</summary>
	private static void StartCatchUp(Prediction p, double now)
	{
		if (p.Entity == null || p.Entity.Disposed)
		{
			End(p);
			return;
		}
		float len = (float)Math.Sqrt(p.Offset.X * p.Offset.X + p.Offset.Y * p.Offset.Y);
		if (len <= 0.0001f)
		{
			End(p);
			return;
		}
		p.Phase = Phase.CatchUp;
		p.CatchUpMs = 0.0;
		p.StallMs = 0.0;
		p.LastWall = now;
		p.Dir = new PointF(p.Offset.X / len, p.Offset.Y / len);
		p.OffsetLen = len;
		p.LastRealPos = p.Entity.Position;
	}

	/// <summary>Starts a prediction fading out over <see cref="FadeMs"/> from its current offset.</summary>
	private static void BeginFade(Prediction p, double now)
	{
		if (p.Offset.X == 0f && p.Offset.Y == 0f)
		{
			End(p);
			return;
		}
		p.Phase = Phase.Fade;
		p.FadeFrom = p.Offset;
		p.FadeMs = 0.0;
		p.LastWall = now;
	}

	/// <summary>The prediction is done: its offset is zero, and one frame later its real sprite flip is put back.</summary>
	private static void End(Prediction p)
	{
		p.Phase = Phase.Removed;
		p.Offset = PointF.Empty;
		p.RemovedApplied = false;
	}

	/// <summary>The lead offset: toward the shifted target, at <see cref="PredictLeadFactor"/> of the speed.</summary>
	private static PointF LeadOffset(Prediction p)
	{
		ILockstep lockstep = Session.Instance?.Lock;
		if (lockstep == null)
		{
			return PointF.Empty;
		}
		float byDelay = p.Speed * PredictLeadFactor * (float)(lockstep.Delay * TickMs / 1000.0);
		float byTime = p.Speed * PredictLeadFactor * (float)(p.LeadMs / 1000.0);
		float budget = Math.Min(byDelay, byTime);
		PointF pos = p.Entity.Position;
		float dx = p.Target.X - pos.X;
		float dy = p.Target.Y - pos.Y;
		float d2 = dx * dx + dy * dy;
		if (d2 <= 0.000001f || budget <= 0f)
		{
			return PointF.Empty;
		}
		float d = (float)Math.Sqrt(d2);
		float dist = Math.Min(budget, d);
		return new PointF(dx / d * dist, dy / d * dist);
	}

	/// <summary>The unit's movable got a new target (an order, this one or another, has run): stop leading.</summary>
	private static bool TargetChanged(Prediction p)
	{
		if (_targetPosition == null)
		{
			return false;
		}
		object movable = _movable.Invoke(p.Entity, null);
		if (movable == null)
		{
			return true;
		}
		object current = _targetPosition.GetValue(movable);
		if (!(current is PointF value))
		{
			// the old order finished (null): the new one is still queued, so keep predicting it
			return false;
		}
		if (!p.OldHasTarget)
		{
			return true;
		}
		return Math.Abs(value.X - p.OldTarget.X) > 0.01f || Math.Abs(value.Y - p.OldTarget.Y) > 0.01f;
	}

	/// <summary>The game's sprite flip for an angle (DXAtlasWithActionsAndAngles' flip test, which CSprite caches).</summary>
	private static bool FlipFor(float angle)
	{
		int a = (int)angle;
		a = (a + 720) % 360;
		return a > 45 && a <= 225;
	}

	/// <summary>A world-space offset as the scene-space delta the scene objects use (the isometric transform's linear part).</summary>
	private static PointF WorldToScene(PointF d)
	{
		return new PointF((d.X - d.Y) * SceneScale, (d.X + d.Y) * 0.5f);
	}

	private static float Dot(float x, float y, PointF d)
	{
		return x * d.X + y * d.Y;
	}

	private static bool HasActive(ulong id)
	{
		for (int i = 0; i < _all.Count; i++)
		{
			Prediction p = _all[i];
			if (p.Id == id && (p.Phase == Phase.Lead || p.Phase == Phase.CatchUp))
			{
				return true;
			}
		}
		return false;
	}

	private static bool HasLead(ulong id)
	{
		for (int i = 0; i < _all.Count; i++)
		{
			Prediction p = _all[i];
			if (p.Id == id && p.Phase == Phase.Lead)
			{
				return true;
			}
		}
		return false;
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
