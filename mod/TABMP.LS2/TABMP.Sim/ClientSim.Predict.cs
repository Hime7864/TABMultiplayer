using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Algorithms;
using DXVision;
using TABMP.Game;
using TABMP.MP;

namespace TABMP.Sim;

/// <summary>
/// 0.25.16: move prediction, the latency hiding of this player's move orders (docs/move-prediction.md).
/// <para>A right click's order runs in the lockstep a few ticks after the click (the input delay), and the unit is then
/// seen moving only after its movement update, its path and the drawing's own delays (the prediction measures this
/// latency and reports it). As in Factorio's latency state, each unit the order moves gets a drawn state of its own
/// that answers the order at once, and that state is placed every frame against the simulation's own state, so it
/// corrects itself instead of drifting:</para>
/// <list type="bullet">
/// <item>At the click the order is predicted the way the game will run it: the same right-click rules (ground, a
/// friendly entity: Travel), the same formation slots (Class54.method_62: the near-point ring around the click, slot by
/// slot to the nearest unit, the nearest free position for the unit's size), the same route (a straight line when the
/// unit's size grid is clear, else the game's own path finder, A* on the same grid with the unit's mask, in an instance
/// of its own), cut at every corner the unit can see past, as the unit does.</item>
/// <item>Until the order runs, the drawn unit walks that route from where it was drawn, at the unit's speed (the game's
/// own: 1.3 x CMovable.method_16, learned per unit type from the real units), facing its way at the game's turn rate,
/// with its own walk animation.</item>
/// <item>Once the order is in the simulation, the route is the real unit's own (its target and path, read every
/// frame), from where the real unit is drawn, and the drawn unit is a distance ahead along it: that lead grows while
/// the real unit has yet to set off. It is capped at the learned latency's worth of walking and a margin, easing to a
/// stop before the cap: a real unit held up is waited for, slowing down. Both routes end where the game will stop the
/// unit (<see cref="StopShort"/>): the drawn unit stops there, the real one walks into it, and the prediction hands
/// back to the drawing between ticks.</item>
/// <item>0.25.18: the lead is a head start, not a place to stay. Up to 0.25.17 the drawn unit kept its lead for the
/// whole walk: it could be drawn far enough ahead that a unit running from zombies looked clear
/// of them while the real one was being hit, then died and jumped back to where it died. Now, once the real unit
/// walks, the drawn one walks a little slower (<see cref="ConvergePace"/>) until the real one has caught up, and the
/// prediction ends there, mid-walk. A unit that is being hurt (its life fell in the last <see cref="CombatMs"/>) is
/// drawn at <see cref="CombatPace"/> while it leads to close the gap sooner.</item>
/// <item>Whatever moves the drawn point beyond the drawn unit's own walk (another slot, a detour, a push, another stop)
/// is taken as an offset that fades over 0.1 to 0.35 s (exponential), so a correction is a short glide, never a jump.
/// The facing never snaps either: it turns at the game's rate. The animation follows the drawn motion: the unit's walk
/// while it walks, standing while it waits for the real one.</item>
/// </list>
/// <para>Not predicted: Shift (queued) orders, attacks (the weapon range and the target's moves decide where the unit
/// stops), picking, entering buildings, interacting, a selection whose first unit has another right-click command.
/// Drawing only, like the rest of <see cref="ClientSim"/>: --no-predict-moves turns it off.</para>
/// </summary>
public static partial class ClientSim
{
	/// <summary>A right click captured on the input thread; the next frame turns it into predictions.</summary>
	private sealed class OrderIn
	{
		public uint Seq;

		public ulong[] Selection;

		public PointF Click;

		public ulong MouseEntity;

		public double Wall;

		/// <summary>Shared by every predicted unit. Only replay sets the actual execution tick.</summary>
		public long RanTick = -1L;

		public bool Predicted;

		public bool CanLearn;
	}

	/// <summary>A polyline with the length up to each of its points.</summary>
	private sealed class Route
	{
		public readonly List<PointF> P = new List<PointF>(8);

		public readonly List<float> L = new List<float>(8);

		public float Len;

		public void Clear()
		{
			P.Clear();
			L.Clear();
			Len = 0f;
		}

		public void Add(PointF q)
		{
			int n = P.Count;
			if (n > 0)
			{
				PointF last = P[n - 1];
				float dx = q.X - last.X;
				float dy = q.Y - last.Y;
				float d = (float)Math.Sqrt(dx * dx + dy * dy);
				if (d < 0.001f)
				{
					return;
				}
				Len += d;
			}
			P.Add(q);
			L.Add(Len);
		}

		/// <summary>The point at length <paramref name="s"/> (clamped to the ends) and its segment's unit direction.</summary>
		public PointF At(float s, out PointF dir)
		{
			dir = PointF.Empty;
			int n = P.Count;
			if (n == 0)
			{
				return PointF.Empty;
			}
			if (n == 1)
			{
				return P[0];
			}
			if (s <= 0f)
			{
				dir = Dir(0);
				return P[0];
			}
			if (s >= Len)
			{
				dir = Dir(n - 2);
				return P[n - 1];
			}
			int i = 1;
			while (i < n - 1 && L[i] < s)
			{
				i++;
			}
			float seg = L[i] - L[i - 1];
			float t = (seg > 0f) ? ((s - L[i - 1]) / seg) : 0f;
			PointF a = P[i - 1];
			PointF b = P[i];
			dir = Dir(i - 1);
			return new PointF(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
		}

		/// <summary>Takes <paramref name="by"/> off the end (the whole route: just its start).</summary>
		public void TrimEnd(float by)
		{
			if (by <= 0f || P.Count < 2)
			{
				return;
			}
			float keep = Math.Max(0f, Len - by);
			PointF end = At(keep, out _);
			int i = P.Count - 1;
			while (i > 0 && L[i - 1] >= keep)
			{
				P.RemoveAt(i);
				L.RemoveAt(i);
				i--;
			}
			if (i == 0)
			{
				Len = 0f;
				return;
			}
			P[i] = end;
			L[i] = keep;
			Len = keep;
		}

		private PointF Dir(int i)
		{
			PointF a = P[i];
			PointF b = P[i + 1];
			float l = L[i + 1] - L[i];
			return (l > 0f) ? new PointF((b.X - a.X) / l, (b.Y - a.Y) / l) : PointF.Empty;
		}

		/// <summary>The length along the route of its point nearest to <paramref name="q"/>.</summary>
		public float Project(PointF q)
		{
			int n = P.Count;
			if (n < 2)
			{
				return 0f;
			}
			float best = float.MaxValue;
			float at = 0f;
			for (int i = 0; i < n - 1; i++)
			{
				PointF a = P[i];
				PointF b = P[i + 1];
				float sx = b.X - a.X;
				float sy = b.Y - a.Y;
				float l2 = sx * sx + sy * sy;
				float t = (l2 > 0f) ? (((q.X - a.X) * sx + (q.Y - a.Y) * sy) / l2) : 0f;
				t = (t < 0f) ? 0f : ((t > 1f) ? 1f : t);
				float px = a.X + sx * t - q.X;
				float py = a.Y + sy * t - q.Y;
				float d2 = px * px + py * py;
				if (d2 < best)
				{
					best = d2;
					at = L[i] + (L[i + 1] - L[i]) * t;
				}
			}
			return at;
		}
	}

	/// <summary>One unit's prediction: its order, its drawn state, and where it stands with the real unit.</summary>
	private sealed class Pred
	{
		public OrderIn Order;

		public PointF Target;

		/// <summary>This unit survived the selection cut at execution, or another order overtook it.</summary>
		public bool Accepted, Superseded;

		/// <summary>Execution or the last real step since then. A blocked unit must not stay drawn ahead.</summary>
		public long LastProgress;

		/// <summary>Following the real unit's own route (the order is in the simulation).</summary>
		public bool Real;

		/// <summary>Before <see cref="Real"/>: the predicted route (none yet while its path waits for the frame's path budget).</summary>
		public readonly Route Route = new Route();

		public bool HasRoute;

		/// <summary>The real route, rebuilt each frame from the real unit's target and path.</summary>
		public readonly Route RealRoute = new Route();

		/// <summary>The unit's size class, its path mask and that size's grid (line of sight, path finding).</summary>
		public int CellSize;

		public uint Mask;

		/// <summary>Drawn and nominal speeds (cells a second), and the total room for prediction (cells).</summary>
		public float Speed;

		public float Nominal;

		public float MaxLead;

		/// <summary>Before <see cref="Real"/>: how far along its route the drawn unit is; after: how far ahead of the real one.</summary>
		public float D;

		/// <summary>The drawn point without the correction, the correction (fading) and their sum, which is drawn.</summary>
		public PointF Q;

		public PointF E;

		public PointF Drawn;

		public float Angle;

		/// <summary>The unit's type (speed, animations).</summary>
		public Kind Kind;

		/// <summary>The drawn unit walks (this frame, or a moment ago); its walk time (the walk cycle) and how long it has
		/// stood. Standing while the real unit still walks: <see cref="Stand"/> (the standing pose, not the real one's walk).</summary>
		public bool Moving;

		public bool Stand;

		public double MoveMs;

		public double StopMs;

		/// <summary>Where the real unit was drawn last frame (its progress along its route).</summary>
		public PointF LastReal;

		public bool HasLastReal;

		/// <summary>The real unit has been seen walking its order (the latency is learned once, from a unit that stood at the click).</summary>
		public bool Started;

		public bool WasStanding;

		/// <summary>The real unit is busy with something else (attacking, dying) while the drawn one walks.</summary>
		public double BusyMs;

		/// <summary>The frame's pose: an animation (box) at this elapsed time, or null for the unit's own.</summary>
		public object Pose;

		public int PoseElapsed;

		public object MoveAnim;

		public object IdleAnim;
	}

	/// <summary>What a unit type needs for its prediction (from its parameters and the units seen so far).</summary>
	private sealed class Kind
	{
		public bool CanTravel;

		public int AniRun, AniWalk, AniNormal;

		public bool ReverseNormal;

		public bool Worker;

		/// <summary>The real units' measured pace / the game's (1.3 x the speed value).</summary>
		public float Ratio = 1f;

		public int RatioSamples;

		/// <summary>Defaults made from the parameters when no unit of the type has been seen walking (boxes).</summary>
		public object RunAnim, WalkAnim, IdleAnim;
	}

	/// <summary>The game's animation actions (ZXAnimationType values).</summary>
	private const int AnimNormal = 1, AnimDie = 6, AnimNormalCarry = 7, AnimWalk = 14, AnimWalkFast = 15, AnimRun = 16, AnimWalkCarry = 17;

	/// <summary>A correction (ms) fades with this time constant, plus <see cref="SlowFadeMs"/> per cell of it (bigger
	/// corrections glide longer, never pop).</summary>
	private const double FadeMs = 100.0;

	private const double SlowFadeMs = 125.0;

	/// <summary>A correction this big (cells) is no correction: the unit was moved (the prediction ends, the unit is drawn where it is).</summary>
	private const float TeleportCells = 3f;

	/// <summary>The lead's room past the learned latency: at full pace, then easing to a stop (ms of walking).</summary>
	private const double LeadMarginMs = 150.0;

	private const double LeadEaseMs = 150.0;

	/// <summary>Path search budget per frame (ms) and per search (nodes).</summary>
	private const double PathBudgetMs = 3.0;

	private const int PathNodes = 30000;

	/// <summary>Even on a very slow connection, stay within this much walking of the buffered simulation.</summary>
	private const double MaxLeadMs = 650.0;

	/// <summary>0.25.18: the drawn unit's pace (a share of its own) while it leads a real unit that walks: the real one
	/// closes 15% of its pace, a second's lead in a few seconds. 1 keeps the lead for the whole walk, as up to 0.25.17.</summary>
	private const float ConvergePace = 0.85f;

	/// <summary>0.25.18: a unit whose life fell in the last <see cref="CombatMs"/> of game time is in a fight: its drawn
	/// self leads at this pace only, from the click on (half the head start, gone in half the time).</summary>
	private const float CombatPace = 0.5f;

	private const double CombatMs = 2000.0;

	private static readonly object _ordersLock = new object();

	/// <summary>Only local, unmodified right clicks. Replay retires each sequence, even if no frame drew it.</summary>
	private static readonly Dictionary<uint, OrderIn> _pending = new Dictionary<uint, OrderIn>();

	private static List<OrderIn> _orders = new List<OrderIn>(), _batch = new List<OrderIn>();

	private static readonly Dictionary<Type, Kind> _kinds = new Dictionary<Type, Kind>();

	/// <summary>The last moving animation of a unit type seen in the simulation (box), for units not yet seen walking.</summary>
	private static readonly Dictionary<Type, object> _typeMoveAnim = new Dictionary<Type, object>();

	/// <summary>The path finders of the prediction (one per size class, its own: the simulation's are never touched) and their grids.</summary>
	private static readonly Dictionary<int, (uint[,] grid, PathFinderFast pf)> _finders = new Dictionary<int, (uint[,], PathFinderFast)>();

	private static readonly List<PointF> _pts = new List<PointF>(32);

	/// <summary>The learned latency from a click to its unit seen walking (ms; 0 = not yet).</summary>
	private static double _latencyMs;

	private static long _latencySamples, _ranOrders, _earlyOrders, _earlyRejected, _supersededUnits, _rejectedUnits;

	private static long _errorSamples, _limited;

	private static double _errorSum, _errorMax;

	private static long _tickN;

	private static bool _predictReady;

	private static bool _predictOn;

	/// <summary>Why prediction is off this session (the log and the report; empty when on).</summary>
	private static string _predictOffReason = "";

	private static Func<Dictionary<int, uint[,]>> _grids;

	private static Func<DXEntity, object> _movable;

	private static Func<object, float> _speed;

	private static Func<object, int> _cellSize;

	private static Func<object, PointF?> _targetPos;

	private static Func<object, List<Point>> _path;

	private static Func<object, bool> _waiting;

	private static Func<DXEntity, uint> _mask;

	private static Func<DXEntity, object> _params;

	private static Func<DXEntity, bool> _hasMovable, _hasCommandable, _hasInteractive, _hasHolder;

	private static Func<DXEntity, object> _rightClickCommand;

	private static Func<DXEntity, DXEntity, bool> _isEnemy;

	private static Func<object, int, bool> _spriteHas;

	private static Func<object, int> _boxAction, _boxDuration;

	private static Action<object, object> _boxCopy, _boxFromBoxed;

	private static Type _workerType, _pickableType, _capsuleType;

	private static PropertyInfo _capsuleBroken;

	private static ConstructorInfo _animCtor;

	private static Type _animEnum;

	private static PropertyInfo _spriteActionProp;

	private static PropertyInfo _pCanTravel, _pAniRun, _pAniWalk, _pAniNormal, _pReverseNormal;

	/// <summary>For the session report (<see cref="PredCaught"/>: of the handed back, the real unit caught up mid-walk;
	/// <see cref="PredFaded"/>: predictions that ended away from the real unit and faded onto it).</summary>
	public static long PredOrders, PredUnits, PredMerged, PredDropped, PredCorrections, PredPaths, PredPathsDeferred, PredCaught, PredFaded;

	public static double PredCorrectionSum, PredLeadSum;

	public static long PredLeadSamples;

	public static string PredictSummary
	{
		get
		{
			if (!_predictOn)
			{
				return "off" + _predictOffReason;
			}
			string lead = (PredLeadSamples > 0) ? $"{PredLeadSum / PredLeadSamples:0.00} cells of route lead at reconciliation" : "no route lead measured";
			string corr = (PredCorrections > 0) ? $", {PredCorrections} corrections of {PredCorrectionSum / PredCorrections:0.00} cells on average" : ", no correction";
			return $"on: {PredOrders} orders, {PredUnits} units predicted ({PredPaths} paths searched, {PredPathsDeferred} a frame later)"
				+ $"; {_ranOrders} orders ran, {PredDropped} rejected, {PredOrders - _ranOrders - PredDropped} pending; {_earlyOrders} right clicks resolved before drawing ({_earlyRejected} rejected)"
				+ $"; {lead}; latency learned {_latencyMs:0} ms from {_latencySamples} orders" + corr
				+ $"; draw error {_errorSum / Math.Max(1L, _errorSamples):0.00} cells on average, {_errorMax:0.00} peak, {_limited} limited"
				+ $"; {PredMerged} units handed back ({PredCaught} caught up mid-walk), {PredFaded} faded onto the real unit, {_supersededUnits} superseded, {_rejectedUnits} rejected";
		}
	}

	/// <summary>Builds the prediction's accessors; prediction stays off if any is missing (the drawing between ticks doesn't need them).</summary>
	private static void PatchPredict(Type spriteType, FieldInfo anim, Type boxType, FieldInfo boxValue)
	{
		try
		{
			Type zx = Hud.ZXEntityType;
			Type movableType = G.T("ZX.Components.CMovable");
			Type commandableType = G.T("ZX.Components.CCommandable");
			Type paramsType = G.T("ZX.ZXEntityDefaultParams");
			_workerType = G.T("ZX.Entities.WorkerRunner");
			_pickableType = G.T("ZX.Entities.PickableItem");
			_capsuleType = G.T("ZX.Entities.InfectedCapsule");
			_capsuleBroken = G.P("ZX.Entities.InfectedCapsule", "Broken");
			_animEnum = G.T("ZX.ZXAnimationType");
			FieldInfo grids = typeof(DXWorldGrid).GetField("Grids", BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException("DXWorldGrid.Grids");
			_grids = Expression.Lambda<Func<Dictionary<int, uint[,]>>>(Expression.Field(null, grids)).Compile();
			ParameterExpression e = Expression.Parameter(typeof(DXEntity), "e");
			ParameterExpression o = Expression.Parameter(typeof(object), "o");
			ParameterExpression i = Expression.Parameter(typeof(int), "i");
			ParameterExpression e2 = Expression.Parameter(typeof(DXEntity), "e2");
			Expression asZx = Expression.Convert(e, zx);
			Expression asMovable = Expression.Convert(o, movableType);
			_movable = Expression.Lambda<Func<DXEntity, object>>(Expression.Convert(Expression.Call(asZx, G.M("ZX.Entities.ZXEntity::method_0")), typeof(object)), e).Compile();
			_params = Expression.Lambda<Func<DXEntity, object>>(Expression.Convert(Expression.Call(asZx, G.M("ZX.Entities.ZXEntity::method_22")), typeof(object)), e).Compile();
			_rightClickCommand = Expression.Lambda<Func<DXEntity, object>>(Expression.Convert(Expression.Property(asZx, G.P("ZX.Entities.ZXEntity", "DefaultCommandWithRightClick")), typeof(object)), e).Compile();
			_mask = Expression.Lambda<Func<DXEntity, uint>>(Expression.Convert(Expression.Property(asZx, G.P("ZX.Entities.ZXEntity", "PathfindingMask")), typeof(uint)), e).Compile();
			_isEnemy = Expression.Lambda<Func<DXEntity, DXEntity, bool>>(Expression.Call(asZx, G.M("ZX.Entities.ZXEntity::method_27"), Expression.Convert(e2, zx)), e, e2).Compile();
			_speed = Expression.Lambda<Func<object, float>>(Expression.Call(asMovable, G.M("ZX.Components.CMovable::method_16")), o).Compile();
			_cellSize = Expression.Lambda<Func<object, int>>(Expression.Call(asMovable, G.M("ZX.Components.CMovable::method_17")), o).Compile();
			_targetPos = Expression.Lambda<Func<object, PointF?>>(Expression.Property(asMovable, G.P("ZX.Components.CMovable", "TargetPosition")), o).Compile();
			_path = Expression.Lambda<Func<object, List<Point>>>(Expression.Property(asMovable, G.P("ZX.Components.CMovable", "Path")), o).Compile();
			_waiting = Expression.Lambda<Func<object, bool>>(Expression.Property(asMovable, G.P("ZX.Components.CMovable", "WaitingForPathfinding")), o).Compile();
			MethodInfo has = typeof(DXEntity).GetMethod("HasComponent", Type.EmptyTypes);
			Func<DXEntity, bool> Has(Type component)
			{
				return Expression.Lambda<Func<DXEntity, bool>>(Expression.Call(e, has.MakeGenericMethod(component)), e).Compile();
			}
			_hasMovable = Has(movableType);
			_hasCommandable = Has(commandableType);
			_hasInteractive = Has(G.T("ZX.Components.CInteractiveObject"));
			_hasHolder = Has(G.T("ZX.Components.CUnitsHolder"));
			_spriteHas = Expression.Lambda<Func<object, int, bool>>(Expression.Call(Expression.Convert(o, spriteType), G.M("ZX.Components.CSprite::method_3"), Expression.Convert(i, _animEnum)), o, i).Compile();
			Expression boxed = Expression.Field(Expression.Convert(o, boxType), boxValue);
			_boxAction = Expression.Lambda<Func<object, int>>(Expression.Convert(Expression.Property(boxed, "Action"), typeof(int)), o).Compile();
			_boxDuration = Expression.Lambda<Func<object, int>>(Expression.Property(boxed, "Duration"), o).Compile();
			ParameterExpression to = Expression.Parameter(typeof(object), "to");
			_boxCopy = Expression.Lambda<Action<object, object>>(Expression.Assign(Expression.Field(Expression.Convert(to, boxType), boxValue), boxed), o, to).Compile();
			ParameterExpression value = Expression.Parameter(typeof(object), "value");
			_boxFromBoxed = Expression.Lambda<Action<object, object>>(Expression.Assign(Expression.Field(Expression.Convert(o, boxType), boxValue), Expression.Unbox(value, anim.FieldType)), o, value).Compile();
			_animCtor = anim.FieldType.GetConstructor(new Type[5] { _animEnum, typeof(int), typeof(bool), typeof(bool), typeof(bool) }) ?? throw new MissingMethodException("SpriteAnimation(ZXAnimationType, int, bool, bool, bool)");
			_spriteActionProp = anim.FieldType.GetProperty("SpriteAction") ?? throw new MissingMemberException("SpriteAnimation.SpriteAction");
			_pCanTravel = G.P("ZX.ZXEntityDefaultParams", "CanTravel");
			_pAniRun = G.P("ZX.ZXEntityDefaultParams", "TimeAniRun");
			_pAniWalk = G.P("ZX.ZXEntityDefaultParams", "TimeAniWalk");
			_pAniNormal = G.P("ZX.ZXEntityDefaultParams", "TimeAniNormal");
			_pReverseNormal = G.P("ZX.ZXEntityDefaultParams", "ReverseAniNormal");
			_predictReady = true;
		}
		catch (Exception ex)
		{
			_predictReady = false;
			Log.Warn("Move prediction: off, this game build doesn't match (" + ex.Message + ")");
		}
	}

	private static void ResetPredict()
	{
		lock (_ordersLock)
		{
			_orders.Clear();
			_batch.Clear();
			_pending.Clear();
		}
		_latencySamples = _ranOrders = _earlyOrders = _earlyRejected = _supersededUnits = _rejectedUnits = 0L;
		_errorSamples = _limited = 0L;
		_errorSum = _errorMax = 0.0;
		_finders.Clear();
		_typeMoveAnim.Clear();
		// another session, another connection: the latency is learned again (unit types keep their pace)
		_latencyMs = 0.0;
		_tickN = 0L;
		PredOrders = 0L;
		PredUnits = 0L;
		PredMerged = 0L;
		PredDropped = 0L;
		PredCorrections = 0L;
		PredPaths = 0L;
		PredPathsDeferred = 0L;
		PredCaught = 0L;
		PredFaded = 0L;
		PredCorrectionSum = 0.0;
		PredLeadSum = 0.0;
		PredLeadSamples = 0L;
		_predictOn = _on && _predictReady && (Config.Current?.PredictMoves ?? true);
		_predictOffReason = !_predictReady ? " (not installed)" : (!_on ? " (the client simulation is off)" : (_predictOn ? "" : " (--no-predict-moves)"));
		Log.Info(_predictOn ? "Move prediction: this player's move orders are drawn at the click" : ("Move prediction: off" + _predictOffReason));
	}

	/// <summary>Queue input and publish the assigned sequence under the same lock replay takes. A fast commit
	/// cannot deliver its result between the two. The snapshot's selection is private to this click.</summary>
	internal static bool QueueRightClick(Session session, HudSnapshot s)
	{
		byte[] data = s.Serialize();
		lock (_ordersLock)
		{
			uint? seq = session.QueueCommand(CmdKind.HudRightClick, data);
			if (!seq.HasValue)
			{
				return false;
			}
			if (_on && _predictOn && (s.Extra & 7) == 0 && s.Selection.Length != 0)
			{
				OrderIn order = new OrderIn
				{
					Seq = seq.Value,
					Selection = s.Selection,
					Click = s.MousePoint,
					MouseEntity = s.MouseEntity,
					Wall = Driver.WallMs,
					CanLearn = !Driver.Stalled && !session.RepairHolding && DXGame.Current?.Paused == false
				};
				_pending.Add(order.Seq, order);
				_orders.Add(order);
			}
			return true;
		}
	}

	/// <summary>Local right click only. Replay and drawing are serialized by the engine's logic lock; input is not.
	/// Only the units actually passed to the game may follow the real route. An earlier result at the same point
	/// must never confirm or cancel a newer click.</summary>
	internal static void OrderRan(uint seq, long tick, List<DXEntity> executed)
	{
		OrderIn order;
		lock (_ordersLock)
		{
			if (!_pending.TryGetValue(seq, out order))
			{
				return;
			}
			_pending.Remove(seq);
			if (_orders.Remove(order))
			{
				// Catch-up ticks beat the first draw: nothing speculative to start or count.
				_earlyOrders++;
				if (executed == null)
				{
					_earlyRejected++;
				}
			}
		}
		order.RanTick = tick;
		if (executed == null)
		{
			if (order.Predicted)
			{
				PredDropped++;
			}
			return;
		}
		if (order.Predicted)
		{
			_ranOrders++;
		}
		foreach (DXEntity e in executed)
		{
			if (!_map.TryGetValue(e, out Track tr) || tr.Id != e.ID || tr.P == null)
			{
				continue;
			}
			Pred p = tr.P;
			if (p.Order == order)
			{
				p.Accepted = true;
				p.LastProgress = tick;
			}
			else if (unchecked((int)(seq - p.Order.Seq)) > 0)
			{
				// For example, an attack or a move that ran before its first drawing frame.
				p.Superseded = true;
			}
		}
	}

	/// <summary>The frame's predictions: new orders become predictions, every prediction walks on and checks itself against its real unit.</summary>
	private static void PredictFrame(DXGame g, double now, double dt, bool disturbed)
	{
		if (!_predictOn)
		{
			return;
		}
		bool expired = _stallSince >= 0.0 && now - _stallSince >= MaxLeadMs;
		if (!expired)
		{
			lock (_ordersLock)
			{
				(_orders, _batch) = (_batch, _orders);
			}
		}
		// Newest first: two clicks between frames never start two predictions for the same unit.
		for (int i = _batch.Count - 1; i >= 0; i--)
		{
			OrderIn order = _batch[i];
			try
			{
				Predict(g, order);
			}
			catch (Exception ex)
			{
				Log.Debug("Move prediction: " + ex.Message);
			}
			order.Selection = null;
		}
		_batch.Clear();
		double pathStart = -1.0;
		try
		{
			for (int i = 0; i < _tracks.Count; i++)
			{
				Track tr = _tracks[i];
				Pred p = tr.P;
				if (p == null)
				{
					continue;
				}
				if (p.Superseded || (p.Order.RanTick >= 0 && !p.Accepted))
				{
					if (p.Superseded)
					{
						_supersededUnits++;
					}
					else
					{
						_rejectedUnits++;
					}
					HandBack(tr, p);
					tr.P = null;
					continue;
				}
				if (disturbed)
				{
					p.Order.CanLearn = false;
				}
				if (expired)
				{
					// No ticks can advance LastProgress in a stall. Fade a stale lead away without
					// declaring the order dropped: only replay can decide its outcome.
					HandBack(tr, p);
					tr.P = null;
					continue;
				}
				if (!p.HasRoute && !p.Real)
				{
					if (pathStart < 0.0)
					{
						pathStart = Driver.WallMs;
					}
					if (Driver.WallMs - pathStart <= PathBudgetMs)
					{
						FindRoute(p);
					}
					else
					{
						PredPathsDeferred++;
					}
				}
				if (!Step(tr, p, now, Math.Min(dt, Math.Max(0.0, now - p.Order.Wall)), !disturbed))
				{
					HandBack(tr, p);
					tr.P = null;
				}
			}
		}
		catch (Exception ex)
		{
			// a bug here must not take the drawing between ticks with it: the predictions end, the units are drawn as
			// they are
			lock (_ordersLock)
			{
				_predictOn = false;
				_pending.Clear();
				_orders.Clear();
			}
			_predictOffReason = " (it failed, see the log)";
			for (int i = 0; i < _tracks.Count; i++)
			{
				_tracks[i].P = null;
				_tracks[i].HasOff = false;
			}
			Log.Warn("Move prediction: off for this session after an error: " + ex);
		}
	}

	/// <summary>
	/// 0.25.18: a prediction is over. What is left between where it drew the unit and where the drawing between ticks
	/// has it (position and facing) becomes the track's offset, which fades out: the unit glides onto its real self
	/// instead of jumping (a unit that died while it was drawn ahead jumped to where it died). A unit that was really
	/// moved (<see cref="TeleportCells"/> or more) or is gone is drawn where it is.
	/// </summary>
	private static void HandBack(Track tr, Pred p)
	{
		tr.HasOff = false;
		DXEntity e = tr.E;
		if (e.Disposed || e.ID != tr.Id || tr.Gen != _gen)
		{
			return;
		}
		PointF real = RealAt(tr);
		float dx = p.Drawn.X - real.X;
		float dy = p.Drawn.Y - real.Y;
		float d2 = dx * dx + dy * dy;
		if (d2 >= TeleportCells * TeleportCells)
		{
			return;
		}
		float turn = Turn(RealAngle(tr), p.Angle);
		if (d2 < 1.6E-05f && Math.Abs(turn) < 0.5f)
		{
			return;
		}
		tr.Off = Limit(new PointF(dx, dy), p.MaxLead);
		tr.OffAng = turn;
		tr.HasOff = true;
		if (d2 > 0.0025f)
		{
			PredFaded++;
		}
	}

	/// <summary>The game's right-click decision (Class54.method_40) and formation slots (method_62) for this order; a prediction per unit it moves.</summary>
	private static void Predict(DXGame g, OrderIn order)
	{
		Session session = Session.Instance;
		if (session == null)
		{
			return;
		}
		// Match replay's ownership cut without incrementing its command-trimming statistics.
		int colony = session.MyColony;
		List<DXEntity> sel = new List<DXEntity>(order.Selection.Length);
		for (int i = 0; i < order.Selection.Length; i++)
		{
			DXEntity e = g.GetEntityByID(order.Selection[i]);
			if (e != null && !e.Disposed && (!Ownership.On || Ownership.Of(e) == colony))
			{
				sel.Add(e);
			}
		}
		if (sel.Count == 0)
		{
			return;
		}
		DXEntity first = sel[0];
		if (!Ownership.IsPlayers(first) || _rightClickCommand(first) != null || _movable(first) == null)
		{
			return;
		}
		DXEntity mouse = (order.MouseEntity != 0L) ? g.GetEntityByID(order.MouseEntity) : null;
		if (mouse != null && !mouse.Disposed && Hud.ZXEntityType.IsInstanceOfType(mouse))
		{
			// an enemy (or an unbroken infected capsule) is attacked; picking, interacting and entering are other orders
			bool capsule = _capsuleType.IsInstanceOfType(mouse) && !(bool)_capsuleBroken.GetValue(mouse);
			if (_isEnemy(mouse, first) || capsule || _pickableType.IsInstanceOfType(mouse) || _hasInteractive(mouse) || _hasHolder(mouse))
			{
				return;
			}
		}
		// Class54.method_64 / method_62: the selected units that can move, the near-point slots around the click (the
		// farthest from the group first), each to the nearest remaining unit, then the nearest free position for its size
		int count = 0;
		for (int i = 0; i < sel.Count; i++)
		{
			if (_hasMovable(sel[i]) && _hasCommandable(sel[i]))
			{
				sel[count++] = sel[i];
			}
		}
		if (count == 0)
		{
			return;
		}
		PointF click = order.Click;
		sel.RemoveRange(count, sel.Count - count);
		List<PointF> slots = new List<PointF>(count);
		foreach (Point near in new Point(0, 0).NearPoints(includeSelf: true))
		{
			if (slots.Count >= count)
			{
				break;
			}
			slots.Add(new PointF(click.X + 0.5f * near.X, click.Y + 0.5f * near.Y));
		}
		slots = slots.OrderByDescending(delegate(PointF s)
		{
			float sum = 0f;
			for (int j = 0; j < sel.Count; j++)
			{
				sum += sel[j].Distance2To(s);
			}
			return sum;
		}).ToList();
		for (int i = 0; i < slots.Count && sel.Count > 0; i++)
		{
			PointF slot = slots[i];
			int nearest = 0;
			float best = DXExtensions_Point.Distance2To(sel[0].Position, slot);
			for (int j = 1; j < sel.Count; j++)
			{
				float d2 = DXExtensions_Point.Distance2To(sel[j].Position, slot);
				if (d2 < best)
				{
					best = d2;
					nearest = j;
				}
			}
			DXEntity unit = sel[nearest];
			sel.RemoveAt(nearest);
			Kind kind = KindOf(unit);
			if (kind == null || !kind.CanTravel)
			{
				continue;
			}
			object movable = _movable(unit);
			if (movable == null || !_map.TryGetValue(unit, out Track tr) || tr.Gen != _gen || tr.Id != unit.ID)
			{
				continue;
			}
			if (tr.P != null && unchecked((int)(order.Seq - tr.P.Order.Seq)) <= 0)
			{
				continue;
			}
			int cellSize = Math.Max(1, _cellSize(movable));
			PointF aim = DXWorldGrid.IsCellAvailable(DXWorldGrid.CellFromPoint(slot)) ? slot : click;
			PointF? target = DXWorldGrid.GetNearestAvailablePositionNearToDestiny(cellSize, unit.Cell, aim, 100);
			if (!target.HasValue)
			{
				continue;
			}
			Start(tr, unit, movable, kind, order, target.Value, cellSize);
			if (!order.Predicted)
			{
				order.Predicted = true;
				PredOrders++;
			}
			PredUnits++;
		}
	}

	/// <summary>A unit's new prediction: from where it is drawn now (or where its last prediction drew it), with the walk cycle and facing it has.</summary>
	private static void Start(Track tr, DXEntity unit, object movable, Kind kind, OrderIn order, PointF target, int cellSize)
	{
		Pred old = tr.P;
		PointF from = (old != null) ? old.Drawn : RealAt(tr);
		float facing = (old != null) ? old.Angle : RealAngle(tr);
		if (old == null && tr.HasOff)
		{
			// an ended prediction's fade is still on: the new one starts from where the unit is drawn
			from = new PointF(from.X + tr.Off.X, from.Y + tr.Off.Y);
			facing = Wrap(facing + tr.OffAng);
		}
		float speed = SpeedOf(movable, kind);
		double latency = _latencyMs > 0.0 ? _latencyMs : MaxLeadMs;
		float limit = Math.Min(TeleportCells - 0.1f, speed * (float)(Math.Min(MaxLeadMs, latency + LeadMarginMs + LeadEaseMs) / 1000.0));
		Pred p = new Pred
		{
			Order = order,
			Target = target,
			CellSize = cellSize,
			Mask = _mask(unit),
			Q = from,
			Drawn = from,
			Angle = facing,
			MoveMs = (old != null) ? old.MoveMs : 0.0,
			WasStanding = old == null && !tr.HasOff && RealStanding(tr) && !_waiting(movable) && !_targetPos(movable).HasValue,
			Kind = kind,
			Nominal = 1.3f * _speed(movable),
			Speed = speed,
			MaxLead = limit
		};
		uint[,] grid = GridFor(cellSize);
		if (grid != null && Clear(grid, p.Mask, from, target))
		{
			p.Route.Add(from);
			p.Route.Add(target);
			p.Route.TrimEnd(StopShort(p.Nominal));
			p.HasRoute = true;
		}
		if (old != null)
		{
			_supersededUnits++;
		}
		tr.HasOff = false;
		tr.P = p;
	}

	/// <summary>A route around obstacles: the game's own A* (its path finder type, settings and grid, in an instance of the prediction's own), corners cut where the unit can see past them.</summary>
	private static void FindRoute(Pred p)
	{
		uint[,] grid = GridFor(p.CellSize);
		PathFinderFast pf = FinderFor(p.CellSize, grid);
		if (grid == null || pf == null)
		{
			p.HasRoute = true;
			p.Route.Add(p.Q);
			return;
		}
		PredPaths++;
		List<Point> path = DXWorldGrid.FindPath(p.CellSize, pf, DXWorldGrid.CellFromPoint(p.Q), DXWorldGrid.CellFromPoint(p.Target), p.Mask, true, PathNodes, false);
		_pts.Clear();
		_pts.Add(p.Q);
		if (path != null)
		{
			float off = (p.CellSize % 2 == 0) ? (-0.5f) : 0f;
			for (int i = 0; i < path.Count; i++)
			{
				_pts.Add(new PointF(path[i].X + 0.5f + off, path[i].Y + 0.5f + off));
			}
			_pts.Add(p.Target);
		}
		Pull(p.Route, _pts, grid, p.Mask, float.MaxValue);
		if (path != null)
		{
			p.Route.TrimEnd(StopShort(p.Nominal));
		}
		p.HasRoute = true;
	}

	/// <summary>What a frame sees of a predicted unit's real self (the drawing between ticks' state and its movement component).</summary>
	private struct Seen
	{
		public PointF Pos;

		public float Angle;

		/// <summary>Its animation action (ZXAnimationType).</summary>
		public int Action;

		public PointF? Target;

		public List<Point> Path;

		public bool Waiting;

		/// <summary>The game's pace for it now (cells a second: 1.3 x CMovable.method_16).</summary>
		public float Nominal;

		/// <summary>Its life fell in the last <see cref="CombatMs"/> of game time.</summary>
		public bool Hurt;
	}

	/// <summary>
	/// One frame of a prediction: what the real unit shows, the drawn state (<see cref="Advance"/>) and its pose. False:
	/// it's over (handed back to the drawing between ticks).
	/// </summary>
	private static bool Step(Track tr, Pred p, double now, double dt, bool learnPace)
	{
		DXEntity e = tr.E;
		if (e.Disposed || e.ID != tr.Id || tr.Gen != _gen)
		{
			return false;
		}
		object movable = _movable(e);
		if (movable == null)
		{
			return false;
		}
		Seen seen = new Seen
		{
			Pos = RealAt(tr),
			Angle = RealAngle(tr),
			Action = RealAction(tr),
			Target = _targetPos(movable),
			Path = _path(movable),
			Waiting = _waiting(movable),
			Nominal = 1.3f * _speed(movable),
			Hurt = _tickTime - tr.HurtAt < CombatMs
		};
		if (!Advance(p, seen, now, dt, learnPace))
		{
			return false;
		}
		// the pose: walking while the drawn unit walks; standing while it waits for the real one (still walking);
		// otherwise the real unit's own
		if (p.Moving)
		{
			object moveAnim = p.MoveAnim ?? (p.MoveAnim = MoveAnimOf(tr, e));
			p.Pose = moveAnim;
			p.PoseElapsed = (moveAnim == null) ? 0 : (int)(p.MoveMs + (double)(tr.Id % (ulong)Math.Max(1, _boxDuration(moveAnim))));
		}
		else if (p.Stand)
		{
			p.Pose = p.IdleAnim ?? (p.IdleAnim = IdleAnimOf(tr, e, p.MoveAnim));
			p.PoseElapsed = (int)p.StopMs;
		}
		else
		{
			p.Pose = null;
		}
		return true;
	}

	/// <summary>
	/// The drawn state's frame. Before the order is in the simulation the drawn unit walks the predicted route; after,
	/// it is a lead ahead of the real unit along the real unit's own route (see the class summary). False: it's over.
	/// </summary>
	private static bool Advance(Pred p, Seen seen, double now, double dt, bool learnPace)
	{
		if (seen.Action == AnimDie)
		{
			return false;
		}
		PointF real = seen.Pos;
		PointF? target = seen.Target;
		float sec = (float)(dt / 1000.0);
		float step = p.Speed * sec;
		if (!p.Started && (seen.Waiting || seen.Hurt))
		{
			p.WasStanding = false;
		}
		if (p.Accepted && (_tickN - p.LastProgress) * Driver.TickMs > MaxLeadMs)
		{
			// The command ran, but the real unit is stuck. This isn't a dropped order.
			return false;
		}
		bool routeBuilt = false;
		if (!p.Real && p.Accepted)
		{
			bool same = target.HasValue && DXExtensions_Point.Distance2To(target.Value, p.Target) < 2.25f;
			long since = _tickN - p.Order.RanTick;
			if ((same && ((seen.Path != null && seen.Path.Count > 0) || !seen.Waiting)) || since >= 6 || (!target.HasValue && since >= 3))
			{
				if (!same)
				{
					// No matching movement after the game's movement update: don't lead some other route.
					return false;
				}
				// the order is in the simulation: the real route from now on, the drawn unit where it is along it
				BuildReal(p, real, target, seen.Path, seen.Nominal);
				routeBuilt = true;
				float s = p.RealRoute.Project(p.Drawn);
				p.D = Math.Max(0f, Math.Min(s, Math.Min(p.MaxLead, p.RealRoute.Len)));
				PointF q = p.RealRoute.At(p.D, out _);
				p.E = new PointF(p.Drawn.X - q.X, p.Drawn.Y - q.Y);
				p.Q = q;
				p.Real = true;
				p.LastReal = real;
				p.HasLastReal = true;
				PredLeadSum += p.D;
				PredLeadSamples++;
				Absorbed(p.E);
			}
		}
		PointF dir = PointF.Empty;
		PointF next;
		// the drawn unit's pace: its own; slower while it leads a real unit that walks, or one that is being hurt
		float pace = Ease(p);
		if (seen.Hurt)
		{
			pace = Math.Min(pace, CombatPace);
		}
		else if (p.Real && p.Started)
		{
			pace = Math.Min(pace, ConvergePace);
		}
		// how far the drawn unit walked along its route this frame
		float progress = 0f;
		if (p.Real)
		{
			if (!routeBuilt)
			{
				BuildReal(p, real, target, seen.Path, seen.Nominal);
			}
			p.RealRoute.At(0f, out PointF dirReal);
			float advance = 0f;
			if (p.HasLastReal)
			{
				advance = Math.Max(0f, (real.X - p.LastReal.X) * dirReal.X + (real.Y - p.LastReal.Y) * dirReal.Y);
			}
			p.LastReal = real;
			p.HasLastReal = true;
			if (sec > 0f && advance > step * 0.3f)
			{
				p.LastProgress = _tickN;
			}
			if (!p.Started && sec > 0f && advance > step * 0.3f)
			{
				p.Started = true;
				// One clean departure per order, not a vote from every unit. A long wait after execution
				// measures an obstruction, not input latency.
				double latency = now - p.Order.Wall;
				double sinceRun = (_tickN - p.Order.RanTick) * Driver.TickMs;
				if (p.WasStanding && p.Order.CanLearn && latency > 0.0 && latency <= MaxLeadMs
					&& sinceRun <= MaxBufferMs + 2.0 * PhysicsMs + 2.0 * Driver.TickMs && advance <= step * 1.5f)
				{
					p.Order.CanLearn = false;
					_latencySamples++;
					_latencyMs = (_latencyMs <= 0.0) ? latency : (_latencyMs * 0.7 + latency * 0.3);
				}
			}
			if (learnPace && p.Started && sec > 0f)
			{
				Learn(p.Kind, seen.Nominal, advance / sec);
			}
			float lead = p.D;
			p.D = Math.Max(0f, Math.Min(p.D + step * pace - advance, Math.Min(p.MaxLead, p.RealRoute.Len)));
			progress = advance + (p.D - lead);
			next = p.RealRoute.At(p.D, out dir);
		}
		else if (p.HasRoute)
		{
			float done = p.D;
			p.D = Math.Min(p.D + step * pace, Math.Min(p.MaxLead, p.Route.Len));
			progress = p.D - done;
			next = p.Route.At(p.D, out dir);
		}
		else
		{
			next = p.Q;
		}
		// the drawn point moves by the drawn unit's own walk; anything more (another route, a push, where the real unit
		// stopped) is a correction, kept as an offset that fades (a jump across the map ends the prediction)
		float jx = next.X - p.Q.X;
		float jy = next.Y - p.Q.Y;
		float jl = (float)Math.Sqrt(jx * jx + jy * jy);
		float walk = Math.Max(0f, progress) * 1.02f + 0.001f;
		if (jl > walk)
		{
			if (jl > TeleportCells)
			{
				return false;
			}
			float k = 1f - walk / jl;
			p.E = new PointF(p.E.X - jx * k, p.E.Y - jy * k);
			Absorbed(new PointF(jx * k, jy * k));
		}
		p.Q = next;
		float err = (float)Math.Sqrt(p.E.X * p.E.X + p.E.Y * p.E.Y);
		if (err > 0f)
		{
			float keep = (float)Math.Exp((0.0 - dt) / (FadeMs + SlowFadeMs * Math.Min(2.0, err)));
			p.E = (err * keep < 0.002f) ? PointF.Empty : new PointF(p.E.X * keep, p.E.Y * keep);
		}
		// A fresh route starts at the last drawn point, not at zero error. Limit the *sum* of its walk,
		// any inherited lead and the fading correction against this frame's buffered position.
		PointF drawn = new PointF(p.Q.X + p.E.X, p.Q.Y + p.E.Y);
		PointF delta = new PointF(drawn.X - real.X, drawn.Y - real.Y);
		PointF bounded = Limit(delta, p.MaxLead);
		if (bounded != delta)
		{
			drawn = new PointF(real.X + bounded.X, real.Y + bounded.Y);
			p.E = new PointF(drawn.X - p.Q.X, drawn.Y - p.Q.Y);
			progress = Math.Min(progress, (float)Math.Sqrt(DXExtensions_Point.Distance2To(drawn, p.Drawn)));
		}
		p.Drawn = drawn;
		// walking: progress this frame, or a moment ago (a frame without progress never flickers to standing)
		if (progress > step * 0.25f && step > 0f)
		{
			p.StopMs = 0.0;
		}
		else
		{
			p.StopMs += dt;
		}
		p.Moving = p.StopMs < 80.0 && (p.MoveMs > 0.0 || progress > 0f);
		if (p.Moving && step > 0f)
		{
			// Walk cycle follows the ground covered, including the slowdown as the simulation catches up.
			p.MoveMs += dt * Math.Max(0f, Math.Min(1f, progress / step));
		}
		bool locomotion = seen.Action == AnimWalk || seen.Action == AnimWalkFast || seen.Action == AnimRun || seen.Action == AnimWalkCarry;
		p.Stand = !p.Moving && locomotion;
		// the facing: the way the drawn unit walks, or the real unit's once the order is done, at the game's turn rate
		float turn = TickScale.TurnDegreesPerSecond * sec;
		if (p.Moving && (dir.X != 0f || dir.Y != 0f))
		{
			p.Angle = TurnTo(p.Angle, Wrap(DXHelper_Point.AngleToLookAt(p.Q, new PointF(p.Q.X + dir.X, p.Q.Y + dir.Y))), turn);
		}
		else if (p.Real && !target.HasValue)
		{
			p.Angle = TurnTo(p.Angle, seen.Angle, turn);
		}
		else if (!p.HasRoute && !p.Real)
		{
			p.Angle = TurnTo(p.Angle, Wrap(DXHelper_Point.AngleToLookAt(p.Q, p.Target)), turn);
		}
		// Hand back the pose too: don't keep drawing a walk over an attack or hit.
		p.BusyMs = (!locomotion && seen.Action != AnimNormal && seen.Action != AnimNormalCarry && p.Real && target.HasValue) ? (p.BusyMs + dt) : 0.0;
		if (p.BusyMs > 200.0)
		{
			return false;
		}
		// done: the real unit stands where the drawn one is, facing the same way
		bool settled = p.E.X * p.E.X + p.E.Y * p.E.Y < 0.03f * 0.03f;
		if (p.Real && !target.HasValue && settled && Math.Abs(Turn(p.Angle, seen.Angle)) < 3f && DXExtensions_Point.Distance2To(p.Q, real) < 0.0009f)
		{
			PredMerged++;
			return false;
		}
		// done mid-walk: the real unit caught up with the drawn one (the hand-back fades what little is left)
		if (p.Real && p.Started && target.HasValue && p.D < 0.02f && settled)
		{
			PredMerged++;
			PredCaught++;
			return false;
		}
		return true;
	}

	/// <summary>The real unit's route this frame: from where it is drawn, through its path's points, to where it will
	/// stop by its target (<see cref="StopShort"/>), cut at every corner it can see past (as far as a lead can reach).
	/// Empty (just the real point) with no target.</summary>
	private static void BuildReal(Pred p, PointF real, PointF? target, List<Point> path, float nominal)
	{
		_pts.Clear();
		_pts.Add(real);
		bool toTarget = false;
		if (target.HasValue)
		{
			float off = (p.CellSize % 2 == 0) ? (-0.5f) : 0f;
			float reach = p.MaxLead + 3f;
			float len = 0f;
			PointF last = real;
			for (int i = 0; path != null && i < path.Count && len < reach; i++)
			{
				PointF q = new PointF(path[i].X + 0.5f + off, path[i].Y + 0.5f + off);
				len += (float)Math.Sqrt(DXExtensions_Point.Distance2To(last, q));
				_pts.Add(q);
				last = q;
			}
			if (len < reach)
			{
				_pts.Add(target.Value);
				toTarget = true;
			}
		}
		uint[,] grid = GridFor(p.CellSize);
		if (grid == null)
		{
			p.RealRoute.Clear();
			for (int i = 0; i < _pts.Count; i++)
			{
				p.RealRoute.Add(_pts[i]);
			}
		}
		else if (!Pull(p.RealRoute, _pts, grid, p.Mask, p.MaxLead + 3f))
		{
			toTarget = false;
		}
		if (toTarget)
		{
			p.RealRoute.TrimEnd(StopShort(nominal));
		}
	}

	/// <summary>
	/// How far short of its target a unit walking at <paramref name="nominal"/> stops. Within one physics step of its
	/// target (nominal / 12 cells) CMovable.method_34 sets the velocity to the distance left a second, a crawl, and the
	/// movement update stops the unit within 0.2 cells (it checks every other tick). It enters that step at a distance
	/// spread evenly below nominal / 12: it stops there (a crawl of up to a tick takes 4%), or at 0.2 crawling from
	/// further. The mean of that; the drawn unit stops there, so the real one stops on it give or take 0.1 cells.
	/// </summary>
	private static float StopShort(float nominal)
	{
		float s = Math.Max(0.01f, nominal / 12f);
		return (s <= 0.2f) ? (0.48f * s) : (0.2f / s * 0.096f + (1f - 0.2f / s) * 0.19f);
	}

	private static PointF Limit(PointF delta, float limit)
	{
		float d2 = delta.X * delta.X + delta.Y * delta.Y;
		if (d2 <= limit * limit)
		{
			return delta;
		}
		_limited++;
		float scale = limit / (float)Math.Sqrt(d2);
		return new PointF(delta.X * scale, delta.Y * scale);
	}

	/// <summary>Ease to a stop over the last <see cref="LeadEaseMs"/> of the allowed lead.</summary>
	private static float Ease(Pred p)
	{
		float room = p.MaxLead - p.D;
		float soft = p.Speed * (float)(LeadEaseMs / 1000.0);
		return (room >= soft) ? 1f : Math.Max(0f, room / soft);
	}

	private static void Absorbed(PointF jump)
	{
		float d = (float)Math.Sqrt(jump.X * jump.X + jump.Y * jump.Y);
		if (d > 0.05f)
		{
			PredCorrections++;
			PredCorrectionSum += d;
		}
	}

	/// <summary>The unit's pace: the game's (1.3 x CMovable.method_16, the speed of its movement mode on its cell's terrain), times what the real units of its type showed.</summary>
	private static float SpeedOf(object movable, Kind kind)
	{
		return Math.Max(0.3f, 1.3f * _speed(movable) * kind.Ratio);
	}

	/// <summary>A real unit walking its order at this pace (cells a second; the game's is <paramref name="nominal"/>): its
	/// type's measured / nominal ratio (slowly averaged).</summary>
	private static void Learn(Kind kind, float nominal, float pace)
	{
		if (kind == null || nominal <= 0.01f)
		{
			return;
		}
		float r = pace / nominal;
		if (r < 0.7f || r > 1.3f)
		{
			// getting up to pace, turning, pushed: not a steady walk
			return;
		}
		kind.RatioSamples++;
		kind.Ratio += (Math.Min(1.2f, r) - kind.Ratio) * ((kind.RatioSamples < 30) ? 0.1f : 0.02f);
	}

	private static Kind KindOf(DXEntity e)
	{
		Type t = e.GetType();
		if (_kinds.TryGetValue(t, out Kind k))
		{
			return k;
		}
		try
		{
			object prm = _params(e);
			k = new Kind
			{
				CanTravel = (bool)_pCanTravel.GetValue(prm),
				AniRun = Convert.ToInt32(_pAniRun.GetValue(prm)),
				AniWalk = Convert.ToInt32(_pAniWalk.GetValue(prm)),
				AniNormal = Convert.ToInt32(_pAniNormal.GetValue(prm)),
				ReverseNormal = (bool)_pReverseNormal.GetValue(prm),
				Worker = _workerType.IsInstanceOfType(e)
			};
		}
		catch (Exception ex)
		{
			Log.Debug("Move prediction: " + t.Name + ": " + ex.Message);
			k = null;
		}
		_kinds[t] = k;
		return k;
	}

	/// <summary>The walk the unit shows: its own last one, its type's, or one made from its parameters as the game makes it.</summary>
	private static object MoveAnimOf(Track tr, DXEntity e)
	{
		if (tr.MoveAnim != null)
		{
			return tr.MoveAnim;
		}
		if (_typeMoveAnim.TryGetValue(e.GetType(), out object seen))
		{
			return seen;
		}
		Kind kind = KindOf(e);
		if (kind == null || tr.Sprite == null)
		{
			return null;
		}
		// soldiers run (the behaviours' Run node), workers walk; the atlas may lack one of them (CSprite.method_7's swap)
		bool run = !kind.Worker && _spriteHas(tr.Sprite, AnimRun);
		if (run)
		{
			return kind.RunAnim ?? (kind.RunAnim = MakeAnim(AnimRun, AnimRun, kind.AniRun, loop: true, reverse: false));
		}
		return kind.WalkAnim ?? (kind.WalkAnim = MakeAnim(AnimWalk, _spriteHas(tr.Sprite, AnimWalk) ? AnimWalk : AnimRun, kind.AniWalk, loop: true, reverse: false));
	}

	/// <summary>The standing pose: Normal (NormalCarry after a carrying walk), as the game makes it.</summary>
	private static object IdleAnimOf(Track tr, DXEntity e, object moveAnim)
	{
		Kind kind = KindOf(e);
		if (kind == null)
		{
			return null;
		}
		if (moveAnim != null && _boxAction(moveAnim) == AnimWalkCarry && tr.Sprite != null && _spriteHas(tr.Sprite, AnimNormalCarry))
		{
			return MakeAnim(AnimNormalCarry, AnimNormalCarry, kind.AniNormal, loop: true, reverse: kind.ReverseNormal);
		}
		return kind.IdleAnim ?? (kind.IdleAnim = MakeAnim(AnimNormal, AnimNormal, kind.AniNormal, loop: true, reverse: kind.ReverseNormal));
	}

	private static object MakeAnim(int action, int spriteAction, int duration, bool loop, bool reverse)
	{
		object value = _animCtor.Invoke(new object[5]
		{
			Enum.ToObject(_animEnum, action),
			Math.Max(1, duration),
			loop,
			reverse,
			false
		});
		_spriteActionProp.SetValue(value, Enum.ToObject(_animEnum, spriteAction));
		object box = _newBox();
		_boxFromBoxed(box, value);
		return box;
	}

	/// <summary>At the end of a tick: a unit seen walking (<paramref name="anim"/>, the animation just recorded) keeps that
	/// walk (and its type too) for its predictions.</summary>
	private static void LearnMoveAnim(Track tr, DXEntity e, object anim)
	{
		if (!_predictOn)
		{
			return;
		}
		int action = _boxAction(anim);
		if (action != AnimWalk && action != AnimWalkFast && action != AnimRun && action != AnimWalkCarry)
		{
			return;
		}
		if (tr.MoveAnim == null)
		{
			tr.MoveAnim = _newBox();
		}
		_boxCopy(anim, tr.MoveAnim);
		_typeMoveAnim[e.GetType()] = tr.MoveAnim;
	}

	/// <summary>Where the drawing between ticks puts the unit this frame (the drawing clock's time), its facing and its
	/// animation's action; and whether it stands still there.</summary>
	private static PointF RealAt(Track tr)
	{
		Pair(tr, out int sa, out int sb, out float w);
		return PosAt(tr, sa, sb, w);
	}

	private static float RealAngle(Track tr)
	{
		Pair(tr, out int sa, out int sb, out float w);
		return AngleAt(tr, sa, sb, w);
	}

	private static int RealAction(Track tr)
	{
		if (tr.Anim == null)
		{
			return AnimNormal;
		}
		Pair(tr, out int sa, out int sb, out float w);
		return _boxAction(tr.Anim[(w >= 1f) ? sb : sa]);
	}

	private static bool RealStanding(Track tr)
	{
		Pair(tr, out int sa, out int sb, out float _);
		PointF p = tr.Pos[sa];
		PointF q = tr.Pos[sb];
		return DXExtensions_Point.Distance2To(p, q) < 1E-06f;
	}

	private static float TurnTo(float from, float to, float maxStep)
	{
		float d = Turn(from, to);
		if (d > maxStep)
		{
			d = maxStep;
		}
		else if (d < 0f - maxStep)
		{
			d = 0f - maxStep;
		}
		return Wrap(from + d);
	}

	/// <summary>The unit size's grid (DXWorldGrid.Grids; the level's, made anew with each level).</summary>
	private static uint[,] GridFor(int cellSize)
	{
		Dictionary<int, uint[,]> grids = _grids();
		if (grids == null)
		{
			return null;
		}
		if (grids.TryGetValue(cellSize, out uint[,] grid) || grids.TryGetValue(1, out grid))
		{
			return grid;
		}
		return null;
	}

	private static PathFinderFast FinderFor(int cellSize, uint[,] grid)
	{
		if (grid == null)
		{
			return null;
		}
		if (_finders.TryGetValue(cellSize, out (uint[,] grid, PathFinderFast pf) f) && f.grid == grid)
		{
			return f.pf;
		}
		PathFinderFast pf = DXWorldGrid.CreatePathFinder(grid);
		_finders[cellSize] = (grid, pf);
		return pf;
	}

	/// <summary>The straight line from a to b crosses no cell blocked for the unit (its size's grid under its mask).</summary>
	private static bool Clear(uint[,] grid, uint mask, PointF a, PointF b)
	{
		int w = grid.GetLength(0);
		int h = grid.GetLength(1);
		int x = (int)Math.Floor(a.X);
		int y = (int)Math.Floor(a.Y);
		int xe = (int)Math.Floor(b.X);
		int ye = (int)Math.Floor(b.Y);
		float dx = b.X - a.X;
		float dy = b.Y - a.Y;
		int sx = (dx > 0f) ? 1 : ((dx < 0f) ? (-1) : 0);
		int sy = (dy > 0f) ? 1 : ((dy < 0f) ? (-1) : 0);
		float tdx = (sx != 0) ? (1f / Math.Abs(dx)) : float.MaxValue;
		float tdy = (sy != 0) ? (1f / Math.Abs(dy)) : float.MaxValue;
		float tx = (sx > 0) ? (((float)(x + 1) - a.X) * tdx) : ((sx < 0) ? ((a.X - (float)x) * tdx) : float.MaxValue);
		float ty = (sy > 0) ? (((float)(y + 1) - a.Y) * tdy) : ((sy < 0) ? ((a.Y - (float)y) * tdy) : float.MaxValue);
		for (int guard = 0; guard < 4096; guard++)
		{
			// the start cell is the unit's own (a big unit's grid may mark it next to a wall): only the cells it walks into count
			if (x < 0 || y < 0 || x >= w || y >= h || (guard > 0 && (grid[x, y] & mask) != 0))
			{
				return false;
			}
			if (x == xe && y == ye)
			{
				return true;
			}
			if (tx < ty)
			{
				tx += tdx;
				x += sx;
			}
			else
			{
				ty += tdy;
				y += sy;
			}
		}
		return false;
	}

	/// <summary>The route through the points, cutting each corner the unit can see past (as the game's units skip path
	/// points they can walk to straight), up to a length. True: it reached the last point.</summary>
	private static bool Pull(Route route, List<PointF> pts, uint[,] grid, uint mask, float upTo)
	{
		route.Clear();
		int n = pts.Count;
		if (n == 0)
		{
			return false;
		}
		route.Add(pts[0]);
		int i = 0;
		while (i < n - 1 && route.Len < upTo)
		{
			int next = i + 1;
			for (int j = Math.Min(n - 1, i + 6); j > i + 1; j--)
			{
				if (Clear(grid, mask, pts[i], pts[j]))
				{
					next = j;
					break;
				}
			}
			route.Add(pts[next]);
			i = next;
		}
		return i == n - 1;
	}
}
