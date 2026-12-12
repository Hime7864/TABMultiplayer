using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// lockstep tick. Each prediction owns an absolute drawn position: Lead walks it to the unit's distributed-position
/// slot, easing from the pace it had at the click to full pace over the learned time the real unit needs to set off;
/// after the order runs, Run keeps walking along the real unit's route, and once the real unit moves the drawn position
/// is a fixed distance ahead along that route, keeping its own pace while the real one gets up to speed, so the gap
/// closes by itself. Gaps close at <see cref="CloseFactor"/> of the pace, never in a sprint, and the lock never pulls
/// the drawn unit back to its cap. Return walks it back at its own pace when the order never ran or the real unit
/// stopped short. Movement is forward-only: the drawn unit walks along the facing the angle code produces, at full pace
/// within <see cref="FullPaceDeg"/> of the way to go, slower beyond that, not at all past <see cref="NoPaceDeg"/>, and
/// the last <see cref="ArriveDist"/> cell goes straight in. The facing code itself is unchanged. The drawn offset is
/// Pred minus the position the engine draws the unit at this frame.
/// <para>Only the drawing moves: once a frame, after the scene's pre-compute pass and before it draws, the offset is
/// added to the pixel corners of the predicted units' own objects and their external circles/shadows/life bars
/// (<see cref="DXScene.EventPreDraw"/>), so the simulation's position, cell, scene-object area and the renderer's own
/// culling area are never touched. The angle is set for the frame and restored by <see cref="Smooth"/>. A CSprite whose drawn facing no
/// longer matches its scene object's FlipX has its cached atlas image dropped, so the game's own refresh sets FlipX,
/// size and the mirrored Area together; the drawn pose uses the atlas lookup only. The unit's selection circles,
/// shadow, life meter, attack range and linked objects are separate scene objects and get the same offset.</para>
/// <para>The drawn facing waits while the real unit turns toward it, then follows at <see cref="AngleRate"/> in the
/// game's own direction. While paused the drawn positions and facing are held. Off without <see cref="Smooth"/>, in a
/// replay, outside a running lockstep, and with <c>--no-predict-moves</c>.</para>
/// </summary>
public static class Predict
{
	private enum Phase
	{
		Lead,
		Run,
		Return,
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

		public float Nominal;

		public float V;

		public float StartV;

		public double ExpectMs;

		public double LockedMs;

		public float Cap;

		public PointF Pred;

		public bool HasPred;

		public bool Locked;

		public float L;

		public float Lat;

		public PointF RouteDir;

		public readonly PointF[] Route = new PointF[8];

		public int RouteCount;

		public float Dt;

		public int StepFrame;

		public PointF Scene;

		public int SceneFrame;

		public float Gap;

		public bool PredMoving;

		public bool AtGoal;

		/// <summary>The new order has reached the unit's movable (its target changed).</summary>
		public bool Applied;

		public PointF LastCarrot;

		public bool HasCarrot;

		public PointF LastSim;

		public double StillMs;

		public double RunMs;

		public double UnseenMs;

		public bool CalOn;

		public long CalTick;

		public PointF CalPos;

		public DXObject[] Aux;

		public int AuxFrame;

		public long RunTick;

		/// <summary>The movable's target at the click: a change means an order (this one or another) ran.</summary>
		public bool OldHasTarget;

		public PointF OldTarget;

		public Phase Phase;

		/// <summary>Wall time at the last frame, and the unpaused time in the current phase.</summary>
		public double LastWall;

		public double LeadMs;

		/// <summary>The angle drawn for the frame, turned toward the target/real angle at <see cref="AngleRate"/>.</summary>
		public float DrawnAngle;

		/// <summary>The gap at the previous handover frame, the not-closing time, and whether the drawn angle has merged.</summary>
		public float LastGap = float.MaxValue;

		public double NotClosingMs;

		public bool AngleMerged;

		public PointF LastDrawnAt;

		public bool HasDrawnAt;

		public PointF LastDrawnReal;

		public bool HasDrawnReal;

		public float RealMove;

		public bool UndrawnTraced;

		public string Why = "";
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

	private const double StallMs = 300.0;

	/// <summary>The drawn unit may lead by the input delay plus this.</summary>
	private const double CapExtraMs = 200.0;

	/// <summary>The real unit has reached the drawn one.</summary>
	private const float MergeGap = 0.03f;

	private const float FullPaceDeg = 45f;     // facing within this of the way to go: full pace

	private const float NoPaceDeg = 135f;      // beyond this: turn on the spot

	private const float ArriveDist = 0.15f;    // cells: the last step goes straight in

	private const float CloseFactor = 0.15f;   // a gap to the real unit's route closes at this share of the speed: no visible sprint

	private const double SettleMs = 400.0;     // after the lock the drawn unit keeps its own pace this long while the real one gets up to speed

	/// <summary>Order run -> a standing/moving unit starts moving; learned from the lock times.</summary>
	private static double _startStandingMs = 250.0;

	private static double _startMovingMs = 30.0;

	/// <summary>Measured real speed / the game's speed value, and the samples behind it.</summary>
	private static float _speedRatio = 1f;

	private static int _ratioSamples;

	/// <summary>How long a prediction may wait for its order (and then catch up) before it fades.</summary>
	private const double TimeoutMs = 1500.0;

	/// <summary>One tick in ms: the input delay's lead is speed x factor x delay x this.</summary>
	private const double TickMs = 33.333333333333336;

	/// <summary>The isometric world-to-scene scale (a world offset's scene delta).</summary>
	private const float SceneScale = 0.70710677f;

	private static readonly List<Prediction> _all = new List<Prediction>();

	/// <summary>Per entity, the prediction whose drawn position the renderer uses this frame (built in OpenFrame).</summary>
	private static readonly Dictionary<ulong, Prediction> _draw = new Dictionary<ulong, Prediction>();

	private static AccessTools.FieldRef<DXObject, PointF[]> _points;

	private static AccessTools.FieldRef<DXObject, List<DXObject>> _visibleChildren;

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

	private static bool _flipFix;

	private static long _spriteCalls;

	public static long SpriteCalls => _spriteCalls;

	/// <summary>The last frame's pre-draw shift time.</summary>
	public static double PreDrawMs;

	[ThreadStatic]
	private static bool _poseOn;

	[ThreadStatic]
	private static int _poseAction;

	[ThreadStatic]
	private static float _poseProgress;

	/// <summary>The input runs while the previous tick's task may still be, so the list is locked.</summary>
	private static readonly object _lock = new object();

	/// <summary>True between <see cref="OpenFrame"/> and <see cref="CloseFrame"/>: the frame's scene offsets are applied.</summary>
	private static volatile bool _frame;

	/// <summary>True between OpenFrame and the scene's pre-draw; false when a frame is not drawn with the offsets.</summary>
	private static volatile bool _frameOpenForDraw;

	private static DXScene _scene;

	private static int _subscribedFrame;

	private static MethodInfo _movable;

	private static MethodInfo _speed;

	private static MethodInfo _life;

	private static MethodInfo _alive;

	private static Func<DXEntity, object> _movableDelegate;

	private static Func<object, PointF?> _targetPositionDelegate;

	private static Func<object, List<Point>> _pathDelegate;

	private static Func<object, float> _runSpeed;

	private static Func<object, bool> _waitingForPath;

	private static readonly Dictionary<object, float> _typeSpeed = new Dictionary<object, float>();

	private static Func<DXEntity, object> _lifeDelegate;

	private static Func<object, bool> _aliveDelegate;

	private static bool _initTried;

	private static bool _initOk;

	private static bool _setupTried;

	private static int _recorded, _matched, _unmatched, _shifted, _errors, _reported;

	private static double _lastReport;

	private static bool _offsetPatched;

	private static int _traceLines;

	private static void Trace(string text)
	{
		if (_traceLines >= 400)
		{
			return;
		}
		_traceLines++;
		Log.Info("Predict trace: " + text);
	}

	/// <summary>Game types and methods the formation assignment needs.</summary>
	private static Type _commandableType;

	private static MethodInfo _params;

	private static MethodInfo _canTravel;

	/// <summary>Per-unit objects outside the unit's scene object (selection circles, shadow, life meter, range, links).</summary>
	private static Type _selectableType;

	private static Type _shadowType;

	private static Type _shadowClipType;

	private static Type _lifeType;

	private static Type _rangeType;

	private static Type _linkedType;

	private static AccessTools.FieldRef<object, object> _selectableObj0;

	private static AccessTools.FieldRef<object, object> _selectableObj1;

	private static AccessTools.FieldRef<object, object> _shadowObj;

	private static AccessTools.FieldRef<object, object> _shadowClipList;

	private static AccessTools.FieldRef<object, object> _lifeMeter;

	private static AccessTools.FieldRef<object, object> _rangeObj;

	private static AccessTools.FieldRef<object, object> _linkedList;

	/// <summary>The frame counter: bumped in OpenFrame before the Step and the pre-draw shift.</summary>
	private static volatile int _frameId;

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

	/// <summary>Patches the drawing-only hooks: the sprite's frame pass.</summary>
	public static void Patch(Harmony h)
	{
		Setup();
		_flipFix = _cachedImage != null;
		try
		{
			MethodInfo sprite = G.M("ZX.Components.CSprite::method_5");
			h.Patch(sprite, new HarmonyMethod(typeof(Predict), nameof(Sprite_Prefix)));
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
			_points = AccessTools.FieldRefAccess<DXObject, PointF[]>("_InternalPointsObjectAreaToPixelArea4");
			_visibleChildren = AccessTools.FieldRefAccess<DXObject, List<DXObject>>("_VisibleChildren");
		}
		catch
		{
			_points = null;
			_visibleChildren = null;
		}
		_offsetPatched = _points != null && _visibleChildren != null;
		if (_offsetPatched)
		{
			Log.Info("Predict moves: drawing at DXScene.EventPreDraw");
		}
		else if (_points == null)
		{
			Log.Warn("Predict moves: DXObject._InternalPointsObjectAreaToPixelArea4 not found - drawing offset off");
		}
		else
		{
			Log.Warn("Predict moves: DXObject._VisibleChildren not found - drawing offset off");
		}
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
		try
		{
			_selectableType = G.T("ZX.Components.CSelectable");
			_selectableObj0 = AccessTools.FieldRefAccess<object, object>(G.F("ZX.Components.CSelectable::dxobject_0"));
			_selectableObj1 = AccessTools.FieldRefAccess<object, object>(G.F("ZX.Components.CSelectable::dxobject_1"));
		}
		catch
		{
			_selectableType = null;
			_selectableObj0 = null;
			_selectableObj1 = null;
		}
		try
		{
			_shadowType = G.T("ZX.Components.CShadow");
			_shadowObj = AccessTools.FieldRefAccess<object, object>(G.F("ZX.Components.CShadow::dxobject_0"));
		}
		catch
		{
			_shadowType = null;
			_shadowObj = null;
		}
		try
		{
			_shadowClipType = G.T("ZX.Components.CShadowOnClip");
			_shadowClipList = AccessTools.FieldRefAccess<object, object>(G.F("ZX.Components.CShadowOnClip::list_0"));
		}
		catch
		{
			_shadowClipType = null;
			_shadowClipList = null;
		}
		try
		{
			_lifeType = G.T("ZX.Components.CLife");
			_lifeMeter = AccessTools.FieldRefAccess<object, object>(G.F("ZX.Components.CLife::oentityMeter_0"));
		}
		catch
		{
			_lifeType = null;
			_lifeMeter = null;
		}
		try
		{
			_rangeType = G.T("ZX.Components.CVisualAttackRange");
			_rangeObj = AccessTools.FieldRefAccess<object, object>(G.F("ZX.Components.CVisualAttackRange::dxobject_0"));
		}
		catch
		{
			_rangeType = null;
			_rangeObj = null;
		}
		try
		{
			_linkedType = G.T("ZX.Components.CLinkedObject");
			_linkedList = AccessTools.FieldRefAccess<object, object>(G.F("ZX.Components.CLinkedObject::list_0"));
		}
		catch
		{
			_linkedType = null;
			_linkedList = null;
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
				MethodInfo pathGetter = movableType.GetProperty("Path", G.All)?.GetGetMethod(true);
				if (pathGetter != null)
				{
					ParameterExpression movable = Expression.Parameter(typeof(object), "movable");
					Expression call = Expression.Call(Expression.Convert(movable, movableType), pathGetter);
					_pathDelegate = Expression.Lambda<Func<object, List<Point>>>(call, movable).Compile();
				}
				else
				{
					_pathDelegate = null;
				}
			}
			catch
			{
				_pathDelegate = null;
			}
			try
			{
				PropertyInfo paramsProperty = movableType.GetProperty("Params", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				PropertyInfo runSpeedProperty = G.P("ZX.ZXEntityDefaultParams", "RunSpeed");
				if (paramsProperty != null && runSpeedProperty != null)
				{
					ParameterExpression movable = Expression.Parameter(typeof(object), "movable");
					Expression parameters = Expression.Property(Expression.Convert(movable, movableType), paramsProperty);
					Expression call = Expression.Property(parameters, runSpeedProperty);
					_runSpeed = Expression.Lambda<Func<object, float>>(call, movable).Compile();
				}
				else
				{
					_runSpeed = null;
				}
			}
			catch
			{
				_runSpeed = null;
			}
			try
			{
				PropertyInfo waitingProperty = G.P("ZX.Components.CMovable", "WaitingForPathfinding");
				if (waitingProperty != null)
				{
					ParameterExpression movable = Expression.Parameter(typeof(object), "movable");
					Expression call = Expression.Property(Expression.Convert(movable, movableType), waitingProperty);
					_waitingForPath = Expression.Lambda<Func<object, bool>>(call, movable).Compile();
				}
				else
				{
					_waitingForPath = null;
				}
			}
			catch
			{
				_waitingForPath = null;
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
				speed = Math.Max(speed, _runSpeed != null ? _runSpeed(movable) : 0f);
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
				float ddx = target.X - e.Position.X;
				float ddy = target.Y - e.Position.Y;
				if (ddx * ddx + ddy * ddy <= 0.0625f)
				{
					continue;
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
					float drawnAngle = Normalize(u.e.Angle);
					PointF pred = default(PointF);
					bool hasPred = false;
					PointF lastDrawnAt = default(PointF);
					bool hasDrawnAt = false;
					bool wasMoving = false;
					for (int j = _all.Count - 1; j >= 0; j--)
					{
						Prediction old = _all[j];
						if (old.Id != u.e.ID)
						{
							continue;
						}
						drawnAngle = old.DrawnAngle;
						if (old.Phase != Phase.Removed && old.HasPred)
						{
							pred = old.Pred;
							hasPred = true;
						}
						if (old.HasDrawnAt)
						{
							lastDrawnAt = old.LastDrawnAt;
							hasDrawnAt = true;
						}
						if (old.Phase != Phase.Removed && old.PredMoving)
						{
							wasMoving = true;
						}
						if (old.Phase == Phase.Lead)
						{
							_unmatched++;
						}
						Trace($"record {u.e.ID:X}: old phase {old.Phase} locked {old.Locked} applied {old.Applied} hasPred {old.HasPred} gap {old.Gap:0.00} L {old.L:0.00} stepFrame {old.StepFrame} frame {_frameId}");
						_all.RemoveAt(j);
					}
					float v = u.e.Template != null && _typeSpeed.TryGetValue(u.e.Template, out float learned) ? learned : u.speed * _speedRatio;
					bool moving = u.oldHas || wasMoving;
					double expectMs = lockstep.Delay * TickMs + (moving ? _startMovingMs : _startStandingMs);
					float startV = moving ? v : 0f;
					float cap = (startV + v) * 0.5f * (float)(expectMs / 1000.0) + v * 0.3f;
					if (hasPred)
					{
						cap = Math.Max(cap, Dist(pred, u.e.Position));
					}
					_all.Add(new Prediction
					{
						Entity = u.e,
						Id = u.e.ID,
						ClickTarget = click,
						Target = u.target,
						Nominal = u.speed,
						V = v,
						StartV = startV,
						ExpectMs = expectMs,
						Cap = cap,
						RunTick = runTick,
						OldHasTarget = u.oldHas,
						OldTarget = u.old,
						Phase = Phase.Lead,
						LastWall = now,
						DrawnAngle = drawnAngle,
						Pred = pred,
						HasPred = hasPred,
						StepFrame = hasPred ? _frameId : 0,
						LastSim = u.e.Position,
						LastDrawnAt = lastDrawnAt,
						HasDrawnAt = hasDrawnAt
					});
					Trace($"record {u.e.ID:X}: new lead, inherit {hasPred}, pred {pred.X:0.00},{pred.Y:0.00}, real {u.e.Position.X:0.00},{u.e.Position.Y:0.00}, target {u.target.X:0.00},{u.target.Y:0.00}, cap {cap:0.00}, v {v:0.00}, startV {startV:0.00}, expect {expectMs:0} ms");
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
					StartRun(p, false);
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
						_all[i].Dt = 0f;
					}
					return _all.Count > 0;
				}
			}
			int total = _recorded + _matched + _unmatched + _shifted + _errors;
			if (total != _reported && now - _lastReport >= 10000.0)
			{
				_lastReport = now;
				_reported = total;
				Log.Info($"Predict moves: {_recorded} unit orders predicted, {_matched} met their order, {_unmatched} faded without one, {_shifted} object draws shifted, {_errors} errors, real speed x{_speedRatio:0.00} ({_ratioSamples} samples), start {_startStandingMs:0}/{_startMovingMs:0} ms");
			}
			long tick = session.Lock != null ? session.Lock.NextTick : 0;
			lock (_lock)
			{
				for (int i = _all.Count - 1; i >= 0; i--)
				{
					Prediction p = _all[i];
					if (p.Entity == null || p.Entity.Disposed || !Alive(p.Entity))
					{
						if (p.Phase != Phase.Removed && p.Gap > 0.1f)
						{
							Trace($"drop {p.Id:X}: dead, phase {p.Phase}, gap {p.Gap:0.00}");
						}
						_all.RemoveAt(i);
						continue;
					}
					double dt = Clamp(now - p.LastWall);
					p.LastWall = now;
					p.Dt = (float)(dt / 1000.0);
					PointF sim = p.Entity.Position;
					bool simMoved = Dist(sim, p.LastSim) > 0.0005f;
					p.LastSim = sim;
					if (p.Phase != Phase.Removed)
					{
						// not drawn (off screen) for half a second: there is nothing to keep continuous
						if (p.StepFrame == _frameId)
						{
							p.UnseenMs = 0.0;
						}
						else
						{
							p.UnseenMs += dt;
						}
						if (p.UnseenMs > 500.0)
						{
							if (p.Phase != Phase.Removed && p.Gap > 0.1f)
							{
								Trace($"drop {p.Id:X}: unseen {p.UnseenMs:0} ms, phase {p.Phase}, gap {p.Gap:0.00}, stepFrame {p.StepFrame}, frame {_frameId}");
							}
							_all.RemoveAt(i);
							continue;
						}
					}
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
						if (p.LeadMs > TimeoutMs)
						{
							_unmatched++;
							ToReturn(p);
						}
						else if (TargetChanged(p))
						{
							_unmatched++;
							StartRun(p, true);
						}
						else
						{
							PointF from = p.HasPred ? p.Pred : sim;
							float dx = p.Target.X - from.X;
							float dy = p.Target.Y - from.Y;
							if (dx * dx + dy * dy > 0.01f)
							{
								float target = Normalize(DXHelper_Point.AngleToLookAt(from, p.Target));
								p.DrawnAngle = TurnToward(p.DrawnAngle, target, AngleRate * p.Dt);
							}
						}
						break;
					case Phase.Run:
						p.RunMs += dt;
						if (!p.Applied && TargetChanged(p))
						{
							p.Applied = true;
							Trace($"applied {p.Id:X}: runMs {p.RunMs:0}");
						}
						if (p.Applied)
						{
							FillRoute(p);
						}
						else
						{
							p.RouteCount = 0;
						}
						if (p.Locked)
						{
							HandOverAngle(p, dt);           // the real unit moves: hand the facing over to it
						}
						else
						{
							// the real unit hasn't set off: keep facing where the drawn unit is walking (as in Lead)
							PointF from = p.HasPred ? p.Pred : sim;
							PointF to = p.Applied && p.RouteCount > 0 ? Along(sim, p.Route, p.RouteCount, p.Cap) : p.Target;
							float fx = to.X - from.X, fy = to.Y - from.Y;
							if (fx * fx + fy * fy > 0.01f)
							{
								float target = Normalize(DXHelper_Point.AngleToLookAt(from, to));
								p.DrawnAngle = TurnToward(p.DrawnAngle, target, AngleRate * p.Dt);
							}
						}
						if (simMoved)
						{
							p.StillMs = 0.0;
						}
						else
						{
							p.StillMs += dt;
						}
						if (!p.Locked)
						{
							if (p.Applied && simMoved && p.HasPred)
							{
								// learn how long a unit takes to set off after its order runs
								if (p.RunMs >= 0.0 && p.RunMs <= 1000.0)
								{
									if (p.StartV <= 0f)
									{
										_startStandingMs = _startStandingMs * 0.7 + p.RunMs * 0.3;
									}
									else
									{
										_startMovingMs = _startMovingMs * 0.7 + p.RunMs * 0.3;
									}
								}
								p.LockedMs = 0.0;
								// the real unit set off: from here the drawn one keeps this distance along the route
								p.Locked = true;
								ResetAngleHandover(p);
								// where the drawn unit is in the route's frame: ahead along it (negative: behind), and beside it
								float ahead = 0f, lat = 0f;
								p.RouteDir = PointF.Empty;
								if (p.RouteCount > 0)
								{
									float rx = p.Route[0].X - sim.X, ry = p.Route[0].Y - sim.Y;
									float rl = (float)Math.Sqrt(rx * rx + ry * ry);
									if (rl > 0.001f)
									{
										rx /= rl;
										ry /= rl;
										float px = p.Pred.X - sim.X, py = p.Pred.Y - sim.Y;
										ahead = px * rx + py * ry;
										lat = -px * ry + py * rx;
										p.RouteDir = new PointF(rx, ry);
									}
								}
								p.L = ahead;
								p.Lat = lat;
								p.HasCarrot = false;
								p.CalOn = false;
								Trace($"lock {p.Id:X}: L {p.L:0.00}, gap {p.Gap:0.00}, cap {p.Cap:0.00}, v {p.V:0.00}, ahead {ahead:0.00}, lat {lat:0.00}, route {p.RouteCount}, first {(p.RouteCount > 0 ? p.Route[0].X : 0f):0.00},{(p.RouteCount > 0 ? p.Route[0].Y : 0f):0.00}, pred {p.Pred.X:0.00},{p.Pred.Y:0.00}, real {sim.X:0.00},{sim.Y:0.00}");
							}
							else if (p.RunMs > TimeoutMs)
							{
								ToReturn(p);
							}
						}
						else
						{
							p.LockedMs += dt;
							if (p.Gap <= MergeGap)
							{
								End(p);
							}
							else if (p.StillMs >= StallMs)
							{
								ToReturn(p);
							}
							else
							{
								Calibrate(p, sim, tick);
							}
						}
						break;
					case Phase.Return:
						HandOverAngle(p, dt);
						if (!p.HasPred || p.Gap <= MergeGap)
						{
							End(p);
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

	/// <summary>The unit's own objects that live outside its scene object: re-read every 10 frames (a circle appears on select).</summary>
	private static void RefreshAux(Prediction p)
	{
		if (p.Aux == null || _frameId - p.AuxFrame >= 10)
		{
			p.AuxFrame = _frameId;
			p.Aux = CollectAux(p.Entity);
		}
	}

	private static DXObject[] CollectAux(DXEntity e)
	{
		List<DXObject> list = new List<DXObject>();
		foreach (DXComponent component in e.GetComponents())
		{
			if (_selectableType != null && _selectableType.IsInstanceOfType(component))
			{
				AddAuxObject(list, _selectableObj0(component));
				AddAuxObject(list, _selectableObj1(component));
			}
			else if (_shadowType != null && _shadowType.IsInstanceOfType(component))
			{
				AddAuxObject(list, _shadowObj(component));
			}
			else if (_shadowClipType != null && _shadowClipType.IsInstanceOfType(component))
			{
				AddAuxList(list, _shadowClipList(component));
			}
			else if (_lifeType != null && _lifeType.IsInstanceOfType(component))
			{
				AddAuxObject(list, _lifeMeter(component));
			}
			else if (_rangeType != null && _rangeType.IsInstanceOfType(component))
			{
				AddAuxObject(list, _rangeObj(component));
			}
			else if (_linkedType != null && _linkedType.IsInstanceOfType(component))
			{
				AddAuxList(list, _linkedList(component));
			}
		}
		return list.ToArray();
	}

	private static void AddAuxObject(List<DXObject> list, object value)
	{
		DXObject o = value as DXObject;
		if (o != null)
		{
			list.Add(o);
		}
	}

	private static void AddAuxList(List<DXObject> list, object value)
	{
		List<DXObject> objects = value as List<DXObject>;
		if (objects == null)
		{
			return;
		}
		for (int i = 0; i < objects.Count; i++)
		{
			if (objects[i] != null)
			{
				list.Add(objects[i]);
			}
		}
	}

	/// <summary>
	/// Once a frame, after the scene's pre-compute pass and before it draws: shifts the pixel corners of the
	/// predicted units' own objects (scene object, its children, selection circles, shadow, life bar).
	/// </summary>
	private static void PreDraw()
	{
		long start = Stopwatch.GetTimestamp();
		try
		{
			PreDrawBody();
		}
		finally
		{
			PreDrawMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
		}
	}

	private static void PreDrawBody()
	{
		if (_draw.Count == 0 || !_frameOpenForDraw)
		{
			return;
		}
		try
		{
			int frame = _frameId;
			bool haveMap = false;
			float ax = 0f, ay = 0f, bx = 0f, by = 0f;
			foreach (KeyValuePair<ulong, Prediction> pair in _draw)
			{
				Prediction p = pair.Value;
				if (p.SceneFrame != frame)
				{
					if (p.Gap > 0.1f && !p.UndrawnTraced)
					{
						Trace($"undrawn {p.Id:X}: not stepped this frame, phase {p.Phase}, gap {p.Gap:0.00}, sceneFrame {p.SceneFrame}, frame {frame}");
						p.UndrawnTraced = true;
					}
					continue;                 // not stepped this frame (off screen)
				}
				PointF s = p.Scene;
				if (s.X == 0f && s.Y == 0f)
				{
					continue;
				}
				DXEntity e = p.Entity;
				DXObject root = e == null || e.Disposed ? null : e.SceneObject;
				if (root == null)
				{
					continue;
				}
				if (!haveMap)
				{
					DXObject grid = root.Parent;
					if (grid == null)
					{
						continue;
					}
					PointF origin = grid.ObjectPointToPixelPoint(PointF.Empty, true);
					PointF x = grid.ObjectPointToPixelPoint(new PointF(1f, 0f), true);
					PointF y = grid.ObjectPointToPixelPoint(new PointF(0f, 1f), true);
					ax = x.X - origin.X;
					ay = x.Y - origin.Y;
					bx = y.X - origin.X;
					by = y.Y - origin.Y;
					haveMap = true;
				}
				float dx = s.X * ax + s.Y * bx;
				float dy = s.X * ay + s.Y * by;
				Shift(root, dx, dy, 0);
				DXObject[] aux = p.Aux;
				if (aux != null)
				{
					for (int i = 0; i < aux.Length; i++)
					{
						Shift(aux[i], dx, dy, 0);
					}
				}
			}
		}
		catch
		{
			// the tick may be changing a child list right now: this frame draws those objects unshifted
		}
	}

	private static void Shift(DXObject o, float dx, float dy, int depth)
	{
		if (o == null || depth > 6 || !o.PreComputedVisible)
		{
			return;
		}
		PointF[] points = _points(o);
		if (points != null)
		{
			for (int i = 0; i < points.Length; i++)
			{
				points[i].X += dx;
				points[i].Y += dy;
			}
			_shifted++;
		}
		List<DXObject> children = _visibleChildren(o);
		if (children != null)
		{
			for (int i = 0; i < children.Count; i++)
			{
				Shift(children[i], dx, dy, depth + 1);
			}
		}
	}

	/// <summary>
	/// Before CSprite picks its image: invalidate its cached atlas image when the drawn facing no longer matches the
	/// scene object's FlipX, so the game's own refresh sets FlipX, size and the mirrored Area together; and mark a
	/// standing unit that is drawn ahead for the walk-frame override.
	/// </summary>
	private static void Sprite_Prefix(object __instance)
	{
		_poseOn = false;
		if (_draw.Count == 0 && !_flipFix)
		{
			return;
		}
		_spriteCalls++;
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
		if (_draw.Count == 0 || !_draw.TryGetValue(e.ID, out Prediction p))
		{
			return;
		}
		Step(p, e.Position);
		if (!_walkReady)
		{
			return;
		}
		int action = _currentAnimation(__instance);
		if (p.PredMoving && (action == _normalAction || action == _noneAction))
		{
			// drawn walking while the real unit still stands
			_poseOn = true;
			_poseAction = _walkAction;
			_poseProgress = (float)((Driver.WallMs % WalkCycleMs) / WalkCycleMs);
		}
		else if (p.AtGoal && !p.PredMoving && action == _walkAction && p.Gap > MergeGap)
		{
			// drawn arrived and standing while the real unit still walks in
			_poseOn = true;
			_poseAction = _normalAction;
			_poseProgress = 0f;
		}
	}

	/// <summary>The atlas lookup: the drawn pose while the drawn unit moves or has arrived early.</summary>
	private static void GetImage_Prefix(ref int __1, ref float __3)
	{
		if (_poseOn)
		{
			__1 = _poseAction;
			__3 = _poseProgress;
		}
	}

	/// <summary>Before a frame: forgets the last frame's draw offsets (a new frame builds them in OpenFrame).</summary>
	internal static void ClearRender()
	{
		_draw.Clear();
		_frameOpenForDraw = false;
	}

	/// <summary>After the frame's positions are saved: takes the predictions the renderer will draw this frame.</summary>
	internal static void OpenFrame()
	{
		_poseOn = false;
		_spriteCalls = 0;
		_draw.Clear();
		_frameId++;
		if (_offsetPatched)
		{
			lock (_lock)
			{
				for (int i = 0; i < _all.Count; i++)
				{
					Prediction p = _all[i];
					if (p.Phase == Phase.Removed)
					{
						continue;
					}
					_draw[p.Id] = p;
					RefreshAux(p);
				}
			}
		}
		if (_draw.Count > 0)
		{
			DXScene scene = DXScene.Current;
			if (scene != null && (!ReferenceEquals(scene, _scene) || _frameId - _subscribedFrame >= 60))
			{
				// the scene drops its subscribers when it is cleared: subscribe again now and then (never twice)
				if (_scene != null)
				{
					_scene.EventPreDraw -= PreDraw;
				}
				scene.EventPreDraw -= PreDraw;
				scene.EventPreDraw += PreDraw;
				_scene = scene;
				_subscribedFrame = _frameId;
			}
		}
		_frameOpenForDraw = true;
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
		if (_draw.Count > 0)
		{
			Trace($"suspend: {_draw.Count} drawn predictions not drawn this frame");
		}
		_frame = false;
		_draw.Clear();
		_frameOpenForDraw = false;
	}

	/// <summary>Predictions are meaningless now (the lockstep stopped, Smooth is off): drop them and their draw offsets.</summary>
	internal static void Stop()
	{
		lock (_lock)
		{
			if (_all.Count > 0)
			{
				Trace($"stop: {_all.Count} predictions dropped");
			}
			_all.Clear();
		}
		_draw.Clear();
		_frameOpenForDraw = false;
		_frame = false;
		if (_scene != null)
		{
			_scene.EventPreDraw -= PreDraw;
			_scene = null;
		}
	}

	private static float Dist(PointF a, PointF b)
	{
		float dx = a.X - b.X;
		float dy = a.Y - b.Y;
		return (float)Math.Sqrt(dx * dx + dy * dy);
	}

	private static PointF MoveToward(PointF from, PointF to, float max)
	{
		float dx = to.X - from.X;
		float dy = to.Y - from.Y;
		float d = (float)Math.Sqrt(dx * dx + dy * dy);
		if (d <= max || d <= 0.00001f)
		{
			return to;
		}
		float k = max / d;
		return new PointF(from.X + dx * k, from.Y + dy * k);
	}

	/// <summary>The point dist along the polyline from -> route[0] -> route[1] ... (its end when the polyline is shorter).</summary>
	private static PointF Along(PointF from, PointF[] route, int count, float dist)
	{
		PointF at = from;
		for (int i = 0; i < count && dist > 0f; i++)
		{
			float dx = route[i].X - at.X;
			float dy = route[i].Y - at.Y;
			float len = (float)Math.Sqrt(dx * dx + dy * dy);
			if (len >= dist)
			{
				float k = dist / len;
				return new PointF(at.X + dx * k, at.Y + dy * k);
			}
			dist -= len;
			at = route[i];
		}
		return at;
	}

	/// <summary>Like Along, and also gives the direction of the route at that point (kept in dir when the route has none).</summary>
	private static PointF AlongDir(PointF from, PointF[] route, int count, float dist, ref PointF dir)
	{
		PointF at = from;
		for (int i = 0; i < count; i++)
		{
			float dx = route[i].X - at.X, dy = route[i].Y - at.Y;
			float len = (float)Math.Sqrt(dx * dx + dy * dy);
			if (len > 0.001f)
			{
				dir = new PointF(dx / len, dy / len);
			}
			if (len >= dist)
			{
				float k = len > 0f ? dist / len : 0f;
				return new PointF(at.X + dx * k, at.Y + dy * k);
			}
			dist -= len;
			at = route[i];
		}
		return at;
	}

	private static void ResetAngleHandover(Prediction p)
	{
		p.LastGap = float.MaxValue;
		p.NotClosingMs = 0.0;
		p.AngleMerged = false;
	}

	private static void StartRun(Prediction p, bool applied)
	{
		Trace($"run {p.Id:X}: applied {applied}, gap {p.Gap:0.00}");
		if (p.Phase == Phase.Lead)
		{
			ResetAngleHandover(p);
		}
		p.Phase = Phase.Run;
		p.Applied = applied;
		p.RunMs = 0.0;
		p.StillMs = 0.0;
		p.Locked = false;
		p.HasCarrot = false;
		p.CalOn = false;
		p.LastSim = p.Entity.Position;
	}

	private static void ToReturn(Prediction p)
	{
		Trace($"return {p.Id:X}: from {p.Phase}, locked {p.Locked}, gap {p.Gap:0.00}, stillMs {p.StillMs:0}, runMs {p.RunMs:0}, leadMs {p.LeadMs:0}");
		if (p.Phase == Phase.Lead)
		{
			ResetAngleHandover(p);
		}
		p.Phase = Phase.Return;
	}

	private static void End(Prediction p)
	{
		if (p.Phase != Phase.Removed && p.Gap > 0.1f)
		{
			Trace($"end {p.Id:X}: from {p.Phase}, locked {p.Locked}, gap {p.Gap:0.00}");
		}
		if (p.Phase == Phase.Lead)
		{
			ResetAngleHandover(p);
		}
		p.Phase = Phase.Removed;
	}

	private static void FillRoute(Prediction p)
	{
		p.RouteCount = 0;
		object movable = Movable(p.Entity);
		if (movable == null || _targetPositionDelegate == null)
		{
			return;
		}
		PointF? target = _targetPositionDelegate(movable);
		if (!target.HasValue)
		{
			return;
		}
		List<Point> path = _pathDelegate?.Invoke(movable);
		bool waiting = _waitingForPath != null && _waitingForPath(movable);
		int n = path == null || waiting ? 0 : path.Count;
		for (int i = 0; i < n && p.RouteCount < p.Route.Length - 1; i++)
		{
			p.Route[p.RouteCount++] = DXWorldGrid.PointFromCell_Center(path[i]);
		}
		p.Route[p.RouteCount++] = target.Value;
	}

	private static void Calibrate(Prediction p, PointF sim, long tick)
	{
		if (!p.CalOn)
		{
			if (p.RunMs >= 300.0)
			{
				p.CalOn = true;
				p.CalTick = tick;
				p.CalPos = sim;
			}
			return;
		}
		long ticks = tick - p.CalTick;
		if (ticks < 15)
		{
			return;
		}
		float measured = Dist(sim, p.CalPos) * 30f / ticks;
		p.CalTick = tick;
		p.CalPos = sim;
		// only a straight run that is still well short of its target measures the speed
		if (p.RouteCount != 1 || p.Nominal <= 0.01f || Dist(sim, p.Route[0]) < 0.5f)
		{
			return;
		}
		float ratio = measured / p.Nominal;
		if (ratio < 0.5f || ratio > 1.6f)
		{
			return;
		}
		_speedRatio = _ratioSamples == 0 ? ratio : _speedRatio * 0.7f + ratio * 0.3f;
		_ratioSamples++;
		object key = p.Entity.Template;
		if (key != null)
		{
			_typeSpeed[key] = _typeSpeed.TryGetValue(key, out float known) ? known * 0.7f + measured * 0.3f : measured;
		}
	}

	/// <summary>How much of its pace a unit walks at when it faces off degrees away from the way to go.</summary>
	private static float Forward(float off)
	{
		if (off <= FullPaceDeg)
		{
			return 1f;
		}
		if (off >= NoPaceDeg)
		{
			return 0f;
		}
		return (NoPaceDeg - off) / (NoPaceDeg - FullPaceDeg);
	}

	/// <summary>
	/// Forward-only walking: moves the drawn position along the drawn FACING (which the angle code owns), up to
	/// budget cells, slower the further the facing is from the way to go, not at all when it faces well away.
	/// </summary>
	private static void Walk(Prediction p, PointF goal, float budget)
	{
		float dx = goal.X - p.Pred.X;
		float dy = goal.Y - p.Pred.Y;
		float dist = (float)Math.Sqrt(dx * dx + dy * dy);
		if (dist <= 0.0005f || p.Dt <= 0f)
		{
			return;
		}
		float want = Normalize(DXHelper_Point.AngleToLookAt(p.Pred, goal));
		float pace = budget * Forward(Math.Abs(ShortestDelta(p.DrawnAngle, want)));
		if (pace <= 0f)
		{
			return;
		}
		if (dist <= ArriveDist)
		{
			p.Pred = MoveToward(p.Pred, goal, pace);         // the last step goes straight in
			return;
		}
		float move = Math.Min(pace, dist);
		double rad = p.DrawnAngle / 57.29578;
		p.Pred = new PointF(p.Pred.X + (float)Math.Cos(rad) * move, p.Pred.Y + (float)Math.Sin(rad) * move);
	}

	private static void Step(Prediction p, PointF drawn)
	{
		int frame = _frameId;
		if (p.StepFrame == frame && p.SceneFrame == frame)
		{
			return;
		}
		p.StepFrame = frame;
		p.RealMove = p.HasDrawnReal ? Dist(drawn, p.LastDrawnReal) : 0f;
		p.LastDrawnReal = drawn;
		p.HasDrawnReal = true;
		if (!p.HasPred)
		{
			p.Pred = drawn;
			p.HasPred = true;
		}
		PointF before = p.Pred;
		// eased in: from the pace it had at the click to full pace over the time the real unit needs to set off
		float ramp = p.ExpectMs > 1.0 ? (float)Math.Min(1.0, (p.LeadMs + p.RunMs) / p.ExpectMs) : 1f;
		float speed = p.Locked ? p.V : p.StartV + (p.V - p.StartV) * ramp;
		float step = speed * p.Dt;
		p.AtGoal = false;
		PointF goal;
		float budget;
		switch (p.Phase)
		{
		case Phase.Lead:
			p.Why = "lead";
			goal = p.Target;
			budget = step;
			break;
		case Phase.Run:
			if (p.Locked)
			{
				p.Why = "locked";
				float close = CloseFactor * step;
				// while the real unit gets up to speed the drawn one keeps its own pace: the lead grows instead of the pace dropping
				if (p.LockedMs < SettleMs && p.L >= 0f && p.L < p.Cap)
				{
					p.L = Math.Min(p.Cap, p.L + Math.Max(0f, step - p.RealMove));
				}
				// the lead ahead stays; what is beside the route, or behind the real unit, closes slowly
				p.Lat = p.Lat > 0f ? Math.Max(0f, p.Lat - close) : Math.Min(0f, p.Lat + close);
				if (p.L < 0f)
				{
					p.L = Math.Min(0f, p.L + close);
				}
				PointF dir = p.RouteDir;
				PointF on = AlongDir(drawn, p.Route, p.RouteCount, Math.Max(0f, p.L), ref dir);
				p.RouteDir = dir;
				p.AtGoal = p.RouteCount > 0 && Dist(on, p.Route[p.RouteCount - 1]) < 0.001f;
				if (p.L < 0f)
				{
					on = new PointF(on.X + dir.X * p.L, on.Y + dir.Y * p.L);
				}
				goal = new PointF(on.X - dir.Y * p.Lat, on.Y + dir.X * p.Lat);
				float carrotMove = p.HasCarrot ? Math.Min(Dist(goal, p.LastCarrot), 2f * step) : 0f;
				p.LastCarrot = goal;
				p.HasCarrot = true;
				budget = carrotMove + close;
			}
			else if (p.Applied)
			{
				p.Why = "applied";
				goal = Along(drawn, p.Route, p.RouteCount, p.Cap);
				budget = step;
			}
			else
			{
				p.Why = "unapplied";
				goal = p.Target;
				budget = step;
			}
			break;
		case Phase.Return:
			p.Why = "return";
			goal = drawn;
			budget = step;
			break;
		default:
			p.Why = "removed";
			goal = drawn;
			budget = 0f;
			break;
		}
		if (p.Phase == Phase.Lead || (p.Phase == Phase.Run && !p.Locked))
		{
			Walk(p, goal, budget);                       // forward-only, along the drawn facing
		}
		else
		{
			p.Pred = MoveToward(p.Pred, goal, budget);   // locked to the real unit's route, or returning to it
		}
		float dx = p.Pred.X - drawn.X;
		float dy = p.Pred.Y - drawn.Y;
		float gap = (float)Math.Sqrt(dx * dx + dy * dy);
		if (gap > p.Cap && p.Phase != Phase.Return && !p.Locked && gap > 0f)
		{
			// far enough ahead: stop walking further out; follow gently if the real unit walks away
			p.Pred = before;
			dx = p.Pred.X - drawn.X;
			dy = p.Pred.Y - drawn.Y;
			gap = (float)Math.Sqrt(dx * dx + dy * dy);
			if (gap > p.Cap && gap > 0f)
			{
				float k = p.Cap / gap;
				PointF onCap = new PointF(drawn.X + dx * k, drawn.Y + dy * k);
				p.Pred = MoveToward(p.Pred, onCap, p.RealMove + CloseFactor * step);
				dx = p.Pred.X - drawn.X;
				dy = p.Pred.Y - drawn.Y;
				gap = (float)Math.Sqrt(dx * dx + dy * dy);
			}
			p.Why += "+cap";
		}
		p.PredMoving = step > 0f && Dist(before, p.Pred) > 0.25f * step;
		p.Gap = gap;
		p.Scene = WorldToScene(new PointF(dx, dy));
		p.SceneFrame = frame;
		// a drawn jump: more than three frames' walk (and more than a tenth of a cell) in one frame
		if (p.HasDrawnAt)
		{
			float jump = Dist(p.Pred, p.LastDrawnAt);
			if (jump > 0.1f && jump > 3f * Math.Max(step, p.RealMove) + 0.02f)
			{
				Trace($"JUMP {p.Id:X}: {jump:0.00} cells in one frame, {p.Why}, phase {p.Phase}, locked {p.Locked}, gap {p.Gap:0.00}, L {p.L:0.00}, dt {p.Dt * 1000f:0} ms, route {p.RouteCount}, drawn real {drawn.X:0.00},{drawn.Y:0.00}, pred {p.Pred.X:0.00},{p.Pred.Y:0.00}, was {p.LastDrawnAt.X:0.00},{p.LastDrawnAt.Y:0.00}");
			}
		}
		p.LastDrawnAt = p.Pred;
		p.HasDrawnAt = true;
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
