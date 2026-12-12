using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;

namespace TABMP.Sim;

/// <summary>
/// Draws this player's units starting to answer a move/attack right click at once, while the order itself waits for its
/// lockstep tick. At the click each selected unit gets the game's own distributed-position slot (the click plus the
/// near-point formation offset, assigned farthest-first to the nearest remaining unit, adjusted for the grid), and the
/// unit's speed and the tick the order will run at are recorded.
/// <para>Only the drawing moves: the offset is added to the renderer's per-object pixel corners
/// (<see cref="DXObject.PreComputeMatrixes"/>, called on the render thread) after the object's state has been
/// computed, so the simulation's position, cell, scene-object area and the renderer's own culling area are never
/// touched. The angle is set for the frame and restored by <see cref="Smooth"/>. A CSprite whose drawn facing no
/// longer matches its scene object's FlipX has its cached atlas image dropped, so the game's own refresh sets FlipX,
/// size and the mirrored Area together; a standing unit drawn ahead uses walk frames through the atlas lookup only.</para>
/// <para>While the order waits the unit leads at <see cref="PredictLeadFactor"/> of its speed, capped by the remaining
/// distance and the input delay's distance. After the order runs the offset keeps its world direction and shrinks at
/// <see cref="CatchUpFactor"/> of the speed from real forward movement banked across frames, so the drawn speed does
/// not depend on the frame rate and the drawn unit never moves backwards. The drawn facing waits while the real unit
/// turns toward it, then follows at <see cref="AngleRate"/> in the game's own direction. If the real unit stops moving
/// that way for <see cref="StallMs"/>, or after 1.5 s, the offset fades over <see cref="FadeMs"/>. While paused the
/// offsets and facing are held. Off without <see cref="Smooth"/>, in a replay, outside a running lockstep, and with
/// <c>--no-predict-moves</c>.</para>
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

		/// <summary>The angle drawn for the frame, turned toward the target/real angle at <see cref="AngleRate"/>.</summary>
		public float DrawnAngle;

		/// <summary>The gap at the previous handover frame, the not-closing time, and whether the drawn angle has merged.</summary>
		public float LastGap = float.MaxValue;

		public double NotClosingMs;

		public bool AngleMerged;

		/// <summary>Banked real forward movement for the frame-rate-independent catch-up.</summary>
		public float Bank;
	}

	/// <summary>
	/// How fast the drawn facing turns (degrees per second). The game's own CMovable turns at 18 degrees a tick
	/// (540 deg/s at 30 ticks/s); 720 is a little faster so the click reads at once without the angle snapping.
	/// </summary>
	private const float AngleRate = 720f;

	/// <summary>How long the real facing must not be closing the gap before the drawn angle turns on handover.</summary>
	private const double AngleWaitMs = 100.0;

	/// <summary>A walk cycle for the drawn-ahead pose; about the game's walk animation length, from wall time.</summary>
	private const double WalkCycleMs = 600.0;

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

	/// <summary>The game's Walk/Normal/None animation values (atlas action keys), or -1 if this build doesn't match.</summary>
	private static int _walkAction = -1;

	private static int _normalAction = -1;

	private static int _noneAction = -1;

	/// <summary>CSprite.CurrentAnimationType: only a standing unit is shown walking.</summary>
	private static Func<object, int> _currentAnimation;

	/// <summary>CSprite's cached atlas image (dxatlasImageInfo_0): cleared when the drawn facing no longer matches its FlipX.</summary>
	private static AccessTools.FieldRef<object, DXAtlasImageInfo> _cachedImage;

	/// <summary>True when the walk lookups and the atlas image patch all resolved.</summary>
	private static volatile bool _walkReady;

	[ThreadStatic]
	/// <summary>Set by the sprite's frame prefix: the atlas image lookup uses a walk frame for this unit.</summary>
	private static bool _walk;

	[ThreadStatic]
	private static float _walkProgress;

	/// <summary>The input runs while the previous tick's task may still be, so the list is locked.</summary>
	private static readonly object _lock = new object();

	/// <summary>True between <see cref="OpenFrame"/> and <see cref="CloseFrame"/>: the frame's scene offsets are applied.</summary>
	private static volatile bool _frame;

	private static MethodInfo _movable;

	private static MethodInfo _speed;

	private static MethodInfo _life;

	private static MethodInfo _alive;

	private static Func<DXEntity, object> _movableDelegate;

	private static Func<object, PointF?> _targetPositionDelegate;

	private static Func<DXEntity, object> _lifeDelegate;

	private static Func<object, bool> _aliveDelegate;

	private static bool _initTried;

	private static bool _initOk;

	private static bool _setupTried;

	private static int _recorded, _matched, _unmatched, _shifted, _errors, _reported;

	private static double _lastReport;

	private static bool _offsetPatched;

	/// <summary>Game types and methods the formation assignment needs.</summary>
	private static Type _commandableType;

	private static MethodInfo _params;

	private static MethodInfo _canTravel;

	/// <summary>The frame's scene-to-pixel map, computed once at the first predicted object (two atlas calls, not per object).</summary>
	private static volatile int _frameId;

	private static volatile int _mapFrame = -1;

	private static readonly object _mapLock = new object();

	private static float _ax;

	private static float _ay;

	private static float _bx;

	private static float _by;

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

	/// <summary>Patches the drawing-only hooks: the renderer's pixel corners and the sprite's frame pass.</summary>
	public static void Patch(Harmony h)
	{
		Setup();
		try
		{
			MethodInfo method = AccessTools.Method(typeof(DXObject), "PreComputeMatrixes");
			if (method == null)
			{
				Log.Warn("Predict moves: DXObject.PreComputeMatrixes not found - not patched");
			}
			else
			{
				h.Patch(method, null, new HarmonyMethod(typeof(Predict), nameof(Geometry_Postfix)));
				_offsetPatched = true;
				Log.Info("Predict moves: renderer offset patched (DXObject.PreComputeMatrixes)");
			}
		}
		catch (Exception e)
		{
			Log.Warn("Predict moves: renderer offset not patched (DXObject.PreComputeMatrixes): " + e.Message);
		}
		try
		{
			MethodInfo sprite = G.M("ZX.Components.CSprite::method_5");
			h.Patch(sprite, new HarmonyMethod(typeof(Predict), nameof(Sprite_Prefix)), null, null, new HarmonyMethod(typeof(Predict), nameof(Sprite_Finalizer)));
		}
		catch (Exception e)
		{
			Log.Warn("Predict moves: sprite frames not patched: " + e.Message);
		}
		bool walkPatched = false;
		try
		{
			MethodInfo getImage = FindGetImage();
			if (getImage == null)
			{
				Log.Warn("Predict moves: the atlas image lookup not found - walk frames off");
			}
			else
			{
				h.Patch(getImage, new HarmonyMethod(typeof(Predict), nameof(GetImage_Prefix)));
				walkPatched = true;
			}
		}
		catch (Exception e)
		{
			Log.Warn("Predict moves: walk frames not patched: " + e.Message);
		}
		_walkReady = walkPatched && _currentAnimation != null && _walkAction >= 0 && _normalAction >= 0 && _noneAction >= 0;
	}

	/// <summary>Resolves the sprite-side lookups at patch time, so the flip fix works before any right click.</summary>
	private static void Setup()
	{
		if (_setupTried)
		{
			return;
		}
		_setupTried = true;
		try
		{
			Type animationType = G.T("ZX.ZXAnimationType");
			_walkAction = Convert.ToInt32(Enum.Parse(animationType, "Walk"));
			_normalAction = Convert.ToInt32(Enum.Parse(animationType, "Normal"));
			_noneAction = Convert.ToInt32(Enum.Parse(animationType, "None"));
		}
		catch
		{
			_walkAction = -1;
			_normalAction = -1;
			_noneAction = -1;
		}
		try
		{
			Type spriteType = G.T("ZX.Components.CSprite");
			MethodInfo getter = G.P("ZX.Components.CSprite", "CurrentAnimationType").GetGetMethod();
			if (getter == null)
			{
				_currentAnimation = null;
			}
			else
			{
				ParameterExpression sprite = Expression.Parameter(typeof(object), "sprite");
				Expression call = Expression.Call(Expression.Convert(sprite, spriteType), getter);
				_currentAnimation = Expression.Lambda<Func<object, int>>(Expression.Convert(call, typeof(int)), sprite).Compile();
			}
		}
		catch
		{
			_currentAnimation = null;
		}
		try
		{
			_cachedImage = AccessTools.FieldRefAccess<object, DXAtlasImageInfo>(G.F("ZX.Components.CSprite::dxatlasImageInfo_0"));
		}
		catch
		{
			_cachedImage = null;
		}
		try
		{
			_commandableType = G.T("ZX.Components.CCommandable");
		}
		catch
		{
			_commandableType = null;
		}
		try
		{
			_params = G.M("ZX.Entities.ZXEntity::method_23");
			_canTravel = G.M("ZX.ZXEntityDefaultParams::get_CanTravel");
		}
		catch
		{
			_params = null;
			_canTravel = null;
		}
	}

	/// <summary>The 4-argument atlas image lookup CSprite uses: frames, action, angle, progress.</summary>
	private static MethodInfo FindGetImage()
	{
		Type atlasType = AccessTools.TypeByName("DXVision.DXAtlasWithActionsAndAngles");
		if (atlasType == null)
		{
			return null;
		}
		MethodInfo[] methods = atlasType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
		for (int i = 0; i < methods.Length; i++)
		{
			ParameterInfo[] parameters = methods[i].GetParameters();
			if (parameters.Length == 4 && parameters[0].ParameterType.IsGenericType && parameters[0].ParameterType.GetGenericTypeDefinition() == typeof(Dictionary<,>) && parameters[1].ParameterType == typeof(int) && parameters[2].ParameterType == typeof(int) && parameters[3].ParameterType == typeof(float))
			{
				return methods[i];
			}
		}
		return null;
	}

	/// <summary>Resolves the game's movable component, its speed, life and target on first use; false if this build doesn't match.</summary>
	private static bool InitSim()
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
			PropertyInfo targetProperty = movableType.GetProperty("TargetPosition", G.All);
			MethodInfo targetGetter = targetProperty?.GetGetMethod(true);
			try
			{
				if (targetGetter != null)
				{
					ParameterExpression movable = Expression.Parameter(typeof(object), "movable");
					Expression call = Expression.Call(Expression.Convert(movable, movableType), targetGetter);
					_targetPositionDelegate = Expression.Lambda<Func<object, PointF?>>(call, movable).Compile();
				}
				else
				{
					_targetPositionDelegate = null;
				}
			}
			catch
			{
				_targetPositionDelegate = null;
			}
			try
			{
				if (_movable != null)
				{
					ParameterExpression entity = Expression.Parameter(typeof(DXEntity), "entity");
					Expression call = Expression.Call(Expression.Convert(entity, _movable.DeclaringType), _movable);
					_movableDelegate = Expression.Lambda<Func<DXEntity, object>>(Expression.Convert(call, typeof(object)), entity).Compile();
				}
				else
				{
					_movableDelegate = null;
				}
			}
			catch
			{
				_movableDelegate = null;
			}
			try
			{
				if (_life != null && _alive != null)
				{
					ParameterExpression entity = Expression.Parameter(typeof(DXEntity), "entity");
					Expression lifeCall = Expression.Call(Expression.Convert(entity, _life.DeclaringType), _life);
					_lifeDelegate = Expression.Lambda<Func<DXEntity, object>>(Expression.Convert(lifeCall, typeof(object)), entity).Compile();
					ParameterExpression life = Expression.Parameter(typeof(object), "life");
					Expression aliveCall = Expression.Call(Expression.Convert(life, _alive.DeclaringType), _alive);
					_aliveDelegate = Expression.Lambda<Func<object, bool>>(aliveCall, life).Compile();
				}
				else
				{
					_lifeDelegate = null;
					_aliveDelegate = null;
				}
			}
			catch
			{
				_lifeDelegate = null;
				_aliveDelegate = null;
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
			if (game == null || !InitSim())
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
			if (Movable(first) == null)
			{
				return;
			}
			// the game's distributed-position pass: the same selected units, the same formation slots, the same
			// greedy nearest assignment (see FormationTargets)
			List<DXEntity> formation = new List<DXEntity>();
			for (int i = 0; i < s.Selection.Length; i++)
			{
				DXEntity e = game.GetEntityByID(s.Selection[i]);
				if (!Mine(e) || Movable(e) == null || !HasCommandable(e))
				{
					continue;
				}
				formation.Add(e);
			}
			PointF click = s.MousePoint;
			Dictionary<ulong, PointF> targets = FormationTargets(formation, click);
			List<(DXEntity e, PointF target, float speed, bool oldHas, PointF old)> units = new List<(DXEntity, PointF, float, bool, PointF)>();
			for (int i = 0; i < formation.Count; i++)
			{
				DXEntity e = formation[i];
				if (e.PhysicalType != DXBodyType.Dynamic || !targets.TryGetValue(e.ID, out var target))
				{
					continue;
				}
				object movable = Movable(e);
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
				PointF? oldValue = _targetPositionDelegate?.Invoke(movable);
				if (oldValue.HasValue)
				{
					oldHas = true;
					old = oldValue.Value;
				}
				units.Add((e, target, speed, oldHas, old));
			}
			if (units.Count == 0)
			{
				return;
			}
			long runTick = lockstep.NextTick + lockstep.Delay;
			double now = Driver.WallMs;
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
					// a new order on a unit already drawn turned starts from where it is drawn, not from the real angle
					float drawn = Normalize(u.e.Angle);
					for (int j = _all.Count - 1; j >= 0; j--)
					{
						Prediction old3 = _all[j];
						if (old3.Id == u.e.ID)
						{
							drawn = old3.DrawnAngle;
							break;
						}
					}
					Prediction p = new Prediction
					{
						Entity = u.e,
						Id = u.e.ID,
						ClickTarget = click,
						Target = u.target,
						Speed = u.speed,
						RunTick = runTick,
						OldHasTarget = u.oldHas,
						OldTarget = u.old,
						Phase = Phase.Lead,
						LastWall = now,
						DrawnAngle = drawn
					};
					_all.Add(p);
				}
			}
			_recorded += units.Count;
		}
		catch (Exception ex)
		{
			_errors++;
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
					_matched++;
					StartCatchUp(p, now);
				}
			}
		}
		catch (Exception ex)
		{
			_errors++;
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
						_all[i].LastWall = now;
					}
					return _all.Count > 0;
				}
			}
			int total = _recorded + _matched + _unmatched + _shifted + _errors;
			if (total != _reported && now - _lastReport >= 10000.0)
			{
				_lastReport = now;
				_reported = total;
				Log.Info($"Predict moves: {_recorded} unit orders predicted, {_matched} met their order, {_unmatched} faded without one, {_shifted} object draws shifted, {_errors} errors");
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
						if (p.Entity.SceneObject == null)
						{
							_all.RemoveAt(i);
						}
						else
						{
							HandOverAngle(p, dt);
							if (p.AngleMerged)
							{
								_all.RemoveAt(i);
							}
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
							float dx = p.Target.X - p.Entity.Position.X;
							float dy = p.Target.Y - p.Entity.Position.Y;
							if (dx * dx + dy * dy <= 0.0625f)
							{
								p.Offset = PointF.Empty;
							}
							else
							{
								float target = Normalize(p.Entity.AngleToLookAt(p.Target));
								p.DrawnAngle = TurnToward(p.DrawnAngle, target, AngleRate * (float)(dt / 1000.0));
								p.Offset = LeadOffset(p);
							}
						}
						break;
					case Phase.CatchUp:
						p.CatchUpMs += dt;
						HandOverAngle(p, dt);
						PointF real = p.Entity.Position;
						float forward = Dot(real.X - p.LastRealPos.X, real.Y - p.LastRealPos.Y, p.Dir);
						p.LastRealPos = real;
						if (forward > 0.0001f)
						{
							p.StallMs = 0.0;
							p.Bank = Math.Min(p.Bank + forward, 1.5f * forward);
						}
						else
						{
							p.StallMs += dt;
						}
						if (p.StallMs >= StallMs || p.CatchUpMs >= TimeoutMs || !Alive(p.Entity))
						{
							BeginFade(p, now);
						}
						else
						{
							float shrink = Math.Min((float)(CatchUpFactor * p.Speed * (dt / 1000.0)), Math.Min(p.Bank, p.OffsetLen));
							p.Bank -= shrink;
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
							HandOverAngle(p, dt);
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
			_errors++;
			Log.Warn("Predict moves: frame: " + e.Message);
			Stop();
			return false;
		}
	}

	/// <summary>
	/// Before the frame's scene update: sets the rate-limited drawn angle for every prediction. The sprite's atlas row
	/// and mirror flip follow it; the simulation's own angle is put back by <see cref="Smooth"/> after the frame.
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
					if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic)
					{
						continue;
					}
					e.Angle = p.DrawnAngle;
				}
			}
		}
		catch (Exception e2)
		{
			_errors++;
			Log.Warn("Predict moves: facing: " + e2.Message);
		}
	}

	/// <summary>
	/// After <see cref="DXObject.PreComputeMatrixes"/>: adds the predicted scene offset to the per-object pixel
	/// corners, on the render thread only. The object's stored position/area (which simulation components read) is
	/// never touched.
	/// </summary>
	private static void Geometry_Postfix(DXObject __instance)
	{
		if (_draw.Count == 0 || !__instance.PreComputedVisible)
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
			int frameId = _frameId;
			if (_mapFrame != frameId)
			{
				lock (_mapLock)
				{
					if (_mapFrame != frameId)
					{
						PointF origin = grid.ObjectPointToPixelPoint(PointF.Empty, true);
						PointF x = grid.ObjectPointToPixelPoint(new PointF(1f, 0f), true);
						PointF y = grid.ObjectPointToPixelPoint(new PointF(0f, 1f), true);
						_ax = x.X - origin.X;
						_ay = x.Y - origin.Y;
						_bx = y.X - origin.X;
						_by = y.Y - origin.Y;
						_mapFrame = frameId;
					}
				}
			}
			float dx = sceneOffset.X * _ax + sceneOffset.Y * _bx;
			float dy = sceneOffset.X * _ay + sceneOffset.Y * _by;
			for (int i = 0; i < points.Length; i++)
			{
				points[i].X += dx;
				points[i].Y += dy;
			}
			_shifted++;
		}
		catch
		{
		}
	}

	/// <summary>
	/// Before CSprite picks its image: invalidate its cached atlas image when the drawn facing no longer matches the
	/// scene object's FlipX, so the game's own refresh sets FlipX, size and the mirrored Area together; and mark a
	/// standing unit that is drawn ahead for the walk-frame override.
	/// </summary>
	private static void Sprite_Prefix(object __instance)
	{
		_walk = false;
		if (!(__instance is DXComponent component))
		{
			return;
		}
		DXEntity e = component.Entity;
		if (e == null)
		{
			return;
		}
		DXObject o = e.SceneObject;
		if (_cachedImage != null && o != null && o.FlipX != FlipFor((int)e.Angle))
		{
			_cachedImage(__instance) = null;
		}
		if (_walkReady && _draw.Count != 0 && _draw.ContainsKey(e.ID))
		{
			int action = _currentAnimation(__instance);
			if (action == _normalAction || action == _noneAction)
			{
				_walk = true;
				_walkProgress = (float)((Driver.WallMs % WalkCycleMs) / WalkCycleMs);
			}
		}
	}

	/// <summary>Clears the walk override even if CSprite's frame pass throws; pool threads are reused by tick workers.</summary>
	private static void Sprite_Finalizer()
	{
		_walk = false;
	}

	/// <summary>The atlas lookup: a unit drawn ahead uses the Walk action and a wall-time frame instead of its idle pose.</summary>
	private static void GetImage_Prefix(ref int __1, ref float __3)
	{
		if (_walk && _walkAction >= 0)
		{
			__1 = _walkAction;
			__3 = _walkProgress;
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
		if (!_offsetPatched)
		{
			_frameId++;
			_frame = true;
			return;
		}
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
		_frameId++;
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
	}

	/// <summary>Predictions are meaningless now (the lockstep stopped, Smooth is off): drop them and their draw offsets.</summary>
	internal static void Stop()
	{
		lock (_lock)
		{
			_all.Clear();
		}
		_draw.Clear();
		_frame = false;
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
		p.LastGap = float.MaxValue;
		p.NotClosingMs = 0.0;
		p.AngleMerged = false;
		p.Bank = 0f;
		p.Dir = new PointF(p.Offset.X / len, p.Offset.Y / len);
		p.OffsetLen = len;
		p.LastRealPos = p.Entity.Position;
	}

	/// <summary>Starts a prediction fading out over <see cref="FadeMs"/> from its current offset.</summary>
	private static void BeginFade(Prediction p, double now)
	{
		bool fromLead = p.Phase == Phase.Lead;
		if (fromLead)
		{
			_unmatched++;
		}
		if (p.Offset.X == 0f && p.Offset.Y == 0f)
		{
			End(p);
			return;
		}
		p.Phase = Phase.Fade;
		p.FadeFrom = p.Offset;
		p.FadeMs = 0.0;
		p.LastWall = now;
		if (fromLead)
		{
			p.LastGap = float.MaxValue;
			p.NotClosingMs = 0.0;
			p.AngleMerged = false;
		}
	}

	/// <summary>The prediction is done: its offset is zero; the angle handover continues in Removed.</summary>
	private static void End(Prediction p)
	{
		bool fromLead = p.Phase == Phase.Lead;
		p.Phase = Phase.Removed;
		p.Offset = PointF.Empty;
		if (fromLead)
		{
			p.LastGap = float.MaxValue;
			p.NotClosingMs = 0.0;
			p.AngleMerged = false;
		}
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
		if (_targetPositionDelegate == null)
		{
			return false;
		}
		object movable = Movable(p.Entity);
		if (movable == null)
		{
			return true;
		}
		PointF? current = _targetPositionDelegate(movable);
		if (!current.HasValue)
		{
			// the old order finished (null): the new one is still queued, so keep predicting it
			return false;
		}
		PointF value = current.Value;
		if (!p.OldHasTarget)
		{
			return true;
		}
		return Math.Abs(value.X - p.OldTarget.X) > 0.01f || Math.Abs(value.Y - p.OldTarget.Y) > 0.01f;
	}

	/// <summary>The game's exact flip rule for CSprite.int_0 (DXAtlasWithActionsAndAngles' flip test).</summary>
	private static bool FlipFor(int angle)
	{
		angle = (angle + 720) % 360;
		return angle > 45 && angle <= 225;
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

	/// <summary>Hands the drawn facing over: wait while the real unit is turning toward it, then follow at the rate.</summary>
	private static void HandOverAngle(Prediction p, double dt)
	{
		float real = Normalize(p.Entity.Angle);
		float maxStep = AngleRate * (float)(dt / 1000.0);
		float gap = Math.Abs(ShortestDelta(p.DrawnAngle, real));
		if (gap <= maxStep || gap <= 0.5f)
		{
			p.DrawnAngle = real;
			p.LastGap = 0f;
			p.AngleMerged = true;
			return;
		}
		bool wasMerged = p.AngleMerged;
		p.AngleMerged = false;
		if (wasMerged)
		{
			p.DrawnAngle = TurnToward(p.DrawnAngle, real, maxStep);
			p.LastGap = Math.Abs(ShortestDelta(p.DrawnAngle, real));
			return;
		}
		if (gap < p.LastGap - 0.01f)
		{
			p.NotClosingMs = 0.0;
		}
		else
		{
			p.NotClosingMs += dt;
			if (p.NotClosingMs > AngleWaitMs)
			{
				p.DrawnAngle = TurnToward(p.DrawnAngle, real, maxStep);
			}
		}
		p.LastGap = Math.Abs(ShortestDelta(p.DrawnAngle, real));
	}

	/// <summary>Turns toward an angle the way CMovable does: shortest arc, but nearly opposite uses the game's int direction.</summary>
	private static float TurnToward(float from, float to, float maxStep)
	{
		float delta = ShortestDelta(from, to);
		if (Math.Abs(delta) <= maxStep)
		{
			return Normalize(to);
		}
		float sign = Math.Sign(delta);
		if (Math.Abs(delta) > 170f)
		{
			sign = DXHelper_Angle.Distance((int)from, (int)to) > 0 ? 1f : -1f;
		}
		return Normalize(from + sign * maxStep);
	}

	/// <summary>The signed shortest angle from one to the other, in (-180, 180].</summary>
	private static float ShortestDelta(float from, float to)
	{
		float delta = (to - from) % 360f;
		if (delta > 180f)
		{
			delta -= 360f;
		}
		else if (delta < -180f)
		{
			delta += 360f;
		}
		return delta;
	}

	private static float Normalize(float angle)
	{
		angle %= 360f;
		if (angle < 0f)
		{
			angle += 360f;
		}
		return angle;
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
			if (_lifeDelegate != null && _aliveDelegate != null)
			{
				object life = _lifeDelegate(e);
				if (life != null)
				{
					return _aliveDelegate(life);
				}
			}
		}
		catch
		{
		}
		return true;
	}

	private static object Movable(DXEntity e)
	{
		if (_movableDelegate != null)
		{
			return _movableDelegate(e);
		}
		return _movable?.Invoke(e, null);
	}

	private static bool CanTravel(DXEntity e)
	{
		if (_params == null || _canTravel == null)
		{
			return true;
		}
		try
		{
			object parameters = _params.Invoke(e, null);
			return parameters == null || (bool)_canTravel.Invoke(parameters, null);
		}
		catch
		{
			return true;
		}
	}

	private static bool HasCommandable(DXEntity e)
	{
		if (_commandableType == null)
		{
			return true;
		}
		try
		{
			foreach (DXComponent component in e.GetComponents())
			{
				if (_commandableType.IsInstanceOfType(component))
				{
					return true;
				}
			}
		}
		catch
		{
		}
		return false;
	}

	/// <summary>
	/// The game's distributed-position slots: click + 0.5 x the near-point ring, assigned farthest-slot-first to the
	/// nearest remaining unit, with the same cell-availability and nearest-position adjustment as the game.
	/// </summary>
	private static Dictionary<ulong, PointF> FormationTargets(List<DXEntity> formation, PointF click)
	{
		Dictionary<ulong, PointF> targets = new Dictionary<ulong, PointF>();
		if (formation.Count == 0)
		{
			return targets;
		}
		List<KeyValuePair<PointF, float>> slots = new List<KeyValuePair<PointF, float>>(formation.Count);
		foreach (Point near in DXExtensions_Rectangle.NearPoints(new Point(0, 0), true))
		{
			if (slots.Count >= formation.Count)
			{
				break;
			}
			PointF slot = new PointF(click.X + 0.5f * near.X, click.Y + 0.5f * near.Y);
			float sum = 0f;
			for (int i = 0; i < formation.Count; i++)
			{
				PointF p = formation[i].Position;
				float dx = p.X - slot.X;
				float dy = p.Y - slot.Y;
				sum += dx * dx + dy * dy;
			}
			slots.Add(new KeyValuePair<PointF, float>(slot, sum));
		}
		slots = slots.OrderByDescending(s => s.Value).ToList();
		List<DXEntity> remaining = new List<DXEntity>(formation);
		for (int i = 0; i < slots.Count && remaining.Count > 0; i++)
		{
			PointF slot = slots[i].Key;
			DXEntity unit = null;
			float best = float.MaxValue;
			for (int j = 0; j < remaining.Count; j++)
			{
				DXEntity candidate = remaining[j];
				PointF p = candidate.Position;
				float dx = p.X - slot.X;
				float dy = p.Y - slot.Y;
				float d2 = dx * dx + dy * dy;
				if (d2 < best)
				{
					best = d2;
					unit = candidate;
				}
			}
			if (unit == null)
			{
				break;
			}
			remaining.Remove(unit);
			if (!CanTravel(unit))
			{
				continue;
			}
			PointF point = slot;
			if (!DXWorldGrid.IsCellAvailable(DXWorldGrid.CellFromPoint(point)))
			{
				point = click;
			}
			int cellSize = Math.Max(1, (int)Math.Ceiling(2f * unit.Radius));
			PointF? near = DXWorldGrid.GetNearestAvailablePositionNearToDestiny(cellSize, unit.Cell, point, 100, true);
			if (near.HasValue)
			{
				targets[unit.ID] = near.Value;
			}
		}
		return targets;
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
