using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using DXVision;
using HarmonyLib;
using TABMP.Sim;

namespace TABMP.Game;

/// <summary>
/// Fast access to DXVision internals the lockstep driver needs (the entity and system lists, the logic task, per-entity
/// update), and the per-entity update itself as the driver runs it: each entity's OnUpdate and each of its update
/// event handlers runs with the random stream reseeded from (entity id, handler), so a unit's random numbers don't
/// depend on which entities updated before it.
/// </summary>
public static class Engine
{
	/// <summary>Per entity type: is it a game unit (ZXEntity), and is its update "plain" (DXEntity's own, which does nothing but keep LastH)?</summary>
	private sealed class TInfo
	{
		public bool IsZX;

		public bool Plain;
	}

	/// <summary>Compares entities by reference (DXEntity overrides GetHashCode with its id, which can change).</summary>
	private sealed class RefEq : IEqualityComparer<DXEntity>
	{
		public bool Equals(DXEntity a, DXEntity b)
		{
			return a == b;
		}

		public int GetHashCode(DXEntity o)
		{
			return RuntimeHelpers.GetHashCode(o);
		}
	}

	/// <summary>An entity's update event split into its handlers, each with a stable key (method token and occurrence) for reseeding.</summary>
	private sealed class HEntry
	{
		public Action Ev;

		public Action[] List;

		public ulong[] Keys;
	}

	/// <summary>DXGame._Entities: every entity of the level.</summary>
	public static AccessTools.FieldRef<DXGame, List<DXEntity>> Entities = AccessTools.FieldRefAccess<DXGame, List<DXEntity>>("_Entities");

	public static AccessTools.FieldRef<DXGame, List<DXSystem>> Systems = AccessTools.FieldRefAccess<DXGame, List<DXSystem>>("_Systems");

	/// <summary>The engine's game-logic task of the current frame (waited for before the state is read).</summary>
	public static AccessTools.FieldRef<DXGame, Task> TaskLogic = AccessTools.FieldRefAccess<DXGame, Task>("_TaskLogic");

	public static AccessTools.FieldRef<DXGame, double> TotalTimeInLogic = AccessTools.FieldRefAccess<DXGame, double>("_TotalTimeInLogic");

	private static readonly FieldInfo _eventOnUpdate = AccessTools.Field(typeof(DXGame), "EventOnUpdate");

	private static readonly FieldInfo _updatingGameLogic = AccessTools.Field(typeof(DXGame), "UpdatingGameLogic");

	private static readonly MethodInfo _setLastTimeIA = AccessTools.PropertySetter(typeof(DXGame), "LastTimeIAUpdate");

	private static readonly Action<DXEntity> _onUpdate = AccessTools.MethodDelegate<Action<DXEntity>>(AccessTools.Method(typeof(DXEntity), "OnUpdate"));

	private static readonly AccessTools.FieldRef<DXEntity, Action> _eventOnUpdateEnt = AccessTools.FieldRefAccess<DXEntity, Action>("EventOnUpdate");

	private static readonly AccessTools.FieldRef<DXEntity, float> _h = AccessTools.FieldRefAccess<DXEntity, float>("_H");

	private static MethodInfo _getSprite;

	private static MethodInfo _animProgress;

	private static MethodInfo _timeStart;

	private static FieldInfo _spriteAnim;

	private static FieldInfo _spriteProgress;

	private static bool _progressBroken;

	private static readonly object _spriteInit = new object();

	private static Action<DXEntity, int> _fastSprite;

	/// <summary>Use the compiled fast paths (--no-fast-paths = reflection, for A/B profiling).</summary>
	public static bool Fast = true;

	private static readonly ConcurrentDictionary<Type, TInfo> _tinfo = new ConcurrentDictionary<Type, TInfo>();

	[ThreadStatic]
	private static Type _lastT;

	[ThreadStatic]
	private static TInfo _lastI;

	/// <summary>This thread's copy of the type cache (types are immutable, so each worker can read its own).</summary>
	[ThreadStatic]
	private static Dictionary<Type, TInfo> _tinfoLocal;

	/// <summary>Cache of the handler lists, rebuilt when an entity's event changes; cleared now and then (<see cref="FastTick"/>).</summary>
	private static readonly ConcurrentDictionary<DXEntity, HEntry> _handlers = new ConcurrentDictionary<DXEntity, HEntry>(new RefEq());

	public static long HandlerListsBuilt;

	public static long PlainSkipped;

	private static readonly Func<DXEntity, bool> _freeing = AccessTools.MethodDelegate<Func<DXEntity, bool>>(AccessTools.PropertyGetter(typeof(DXEntity), "FreeingToPool"));

	/// <summary>DXGame.WaitForGameLogic: blocks until the frame's logic task is done.</summary>
	public static readonly MethodInfo WaitForGameLogic = AccessTools.Method(typeof(DXGame), "WaitForGameLogic");

	/// <summary>
	/// Sets a unit's sprite animation progress (CSprite.float_0) for this tick when the lazy reads aren't available
	/// (see <see cref="SpriteAnim.SkipTickWrite"/>). The game did this when drawing a frame, but game logic reads it
	/// (e.g. "has the attack animation reached the hit"), so it must come from game time:
	/// progress = SpriteAnimation.method_0(GameTimeInt - TimeAnimationStart).
	/// </summary>
	private static void SpriteProgress(DXEntity e)
	{
		if (!_progressBroken && Hud.ZXEntityType.IsInstanceOfType(e))
		{
			SpriteProgressZX(e);
		}
	}

	private static void SpriteProgressZX(DXEntity e)
	{
		if (_progressBroken)
		{
			return;
		}
		// SpriteAnim replaces every game read of the field with the same computation at read time: while the lockstep
		// runs, setting it here as well is redundant.
		if (SpriteAnim.SkipTickWrite)
		{
			return;
		}
		try
		{
			if (_getSprite == null || (Config.Current.FastPaths && _fastSprite == null))
			{
				lock (_spriteInit)
				{
					if (_getSprite == null || (Config.Current.FastPaths && _fastSprite == null))
					{
						MethodInfo getSprite = G.M("ZX.Entities.ZXEntity::method_4");
						_spriteAnim = G.F("ZX.Components.CSprite::spriteAnimation_0");
						_spriteProgress = G.F("ZX.Components.CSprite::float_0");
						_animProgress = G.M("ZX.Components.SpriteAnimation::method_0");
						_timeStart = G.T("ZX.Components.CSprite").GetProperty("TimeAnimationStart", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).GetGetMethod(nonPublic: true);
						_getSprite = getSprite;
						if (Config.Current.FastPaths)
						{
							_fastSprite = BuildFastSprite();
						}
					}
				}
			}
			if (Config.Current.FastPaths)
			{
				if (_fastSprite == null)
				{
					_fastSprite = BuildFastSprite();
				}
				_fastSprite(e, DXGame.Current.GameTimeInt);
				return;
			}
			object obj = _getSprite.Invoke(e, null);
			if (obj != null)
			{
				object value = _spriteAnim.GetValue(obj);
				int num = (int)_timeStart.Invoke(obj, null);
				object value2 = _animProgress.Invoke(value, new object[1] { DXGame.Current.GameTimeInt - num });
				_spriteProgress.SetValue(obj, value2);
			}
		}
		catch (Exception ex)
		{
			_progressBroken = true;
			Log.Error("Sprite progress in tick disabled", ex.InnerException ?? ex);
		}
	}

	/// <summary>The float's bits: a plain entity's LastH is refreshed only when it differs, exactly (no +0 / -0 or NaN rewrite).</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static unsafe bool SameBits(float a, float b)
	{
		return *(int*)&a == *(int*)&b;
	}

	/// <summary>The same as a compiled expression (no reflection per call).</summary>
	private static Action<DXEntity, int> BuildFastSprite()
	{
		ParameterExpression parameterExpression = Expression.Parameter(typeof(DXEntity), "e");
		ParameterExpression parameterExpression2 = Expression.Parameter(typeof(int), "t");
		ParameterExpression parameterExpression3 = Expression.Variable(_getSprite.ReturnType, "sp");
		UnaryExpression expression = Expression.Convert(parameterExpression3, _spriteProgress.DeclaringType);
		UnaryExpression instance = Expression.Convert(Expression.Field(Expression.Convert(parameterExpression3, _spriteAnim.DeclaringType), _spriteAnim), _animProgress.DeclaringType);
		UnaryExpression right = Expression.Convert(Expression.Call(Expression.Convert(parameterExpression3, _timeStart.DeclaringType), _timeStart), typeof(int));
		UnaryExpression unaryExpression = Expression.Convert(Expression.Subtract(parameterExpression2, right), _animProgress.GetParameters()[0].ParameterType);
		UnaryExpression right2 = Expression.Convert(Expression.Call(instance, _animProgress, unaryExpression), _spriteProgress.FieldType);
		BlockExpression body = Expression.Block(new ParameterExpression[1] { parameterExpression3 }, Expression.Assign(parameterExpression3, Expression.Call(Expression.Convert(parameterExpression, _getSprite.DeclaringType), _getSprite)), Expression.IfThen(Expression.NotEqual(parameterExpression3, Expression.Constant(null, parameterExpression3.Type)), Expression.Assign(Expression.Field(expression, _spriteProgress), right2)));
		Log.Info("Sprite progress: compiled accessor");
		return Expression.Lambda<Action<DXEntity, int>>(body, new ParameterExpression[2] { parameterExpression, parameterExpression2 }).Compile();
	}

	private static TInfo Info(Type t)
	{
		if ((object)t == _lastT)
		{
			return _lastI;
		}
		TInfo value = Lookup(LocalTypes(), t);
		_lastT = t;
		_lastI = value;
		return value;
	}

	/// <summary>This thread's copy of the type cache.</summary>
	private static Dictionary<Type, TInfo> LocalTypes()
	{
		return _tinfoLocal ?? (_tinfoLocal = new Dictionary<Type, TInfo>());
	}

	private static TInfo Lookup(Dictionary<Type, TInfo> local, Type t)
	{
		if (!local.TryGetValue(t, out var value))
		{
			if (!_tinfo.TryGetValue(t, out value))
			{
				MethodInfo method = t.GetMethod("OnUpdate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
				value = new TInfo
				{
					IsZX = Hud.ZXEntityType.IsAssignableFrom(t)
				};
				value.Plain = !value.IsZX && method != null && method.DeclaringType == typeof(DXEntity);
				_tinfo.TryAdd(t, value);
			}
			local[t] = value;
		}
		return value;
	}

	/// <summary>
	/// The tick's classify pass over list[from, to) (a worker thread): the shared units (game units with a shared id) go
	/// to <paramref name="shared"/>, plain entities (no update of their own, no handlers) get their only bookkeeping now
	/// (LastH, as <see cref="EntityUpdateFast"/>), the others go to <paramref name="local"/>, each in list order. One type
	/// lookup per entity, the last type kept in locals (before 0.25.14: two lookups through thread-statics per entity,
	/// for some 77,000 entities a tick).
	/// </summary>
	public static void ClassifyChunk(List<DXEntity> list, int from, int to, DXEntity[] shared, DXEntity[] local, out int nShared, out int nLocal, out int nPlain)
	{
		Dictionary<Type, TInfo> types = LocalTypes();
		Type lastT = null;
		TInfo info = null;
		int ns = 0;
		int nl = 0;
		int np = 0;
		for (int j = from; j < to && j < list.Count; j++)
		{
			DXEntity e = list[j];
			if (e == null || e.Disposed || _freeing(e))
			{
				continue;
			}
			Type t = e.GetType();
			if ((object)t != lastT)
			{
				info = Lookup(types, t);
				lastT = t;
			}
			if (info.IsZX)
			{
				// a game unit: shared, or this PC's own (a plain type is never a game unit)
				if (SimContext.IsPrivate(e.ID))
				{
					local[nl++] = e;
				}
				else
				{
					shared[ns++] = e;
				}
			}
			else if (info.Plain && _eventOnUpdateEnt(e) == null)
			{
				float h = _h(e);
				if (!SameBits(e.LastH, h))
				{
					e.LastH = h;
				}
				np++;
			}
			else
			{
				local[nl++] = e;
			}
		}
		nShared = ns;
		nLocal = nl;
		nPlain = np;
	}

	/// <summary>Called every tick: drops the handler cache when it has grown well past the entity count, or every minute.</summary>
	public static void FastTick(long n, int entities)
	{
		if (_handlers.Count > 2 * entities + 4096 || n % 1800 == 0L)
		{
			_handlers.Clear();
		}
	}

	/// <summary>
	/// The random-stream key of an entity's i-th update handler: its method (by a key that is the same on GOG and Steam,
	/// G.NeutralMethodKey; before 0.14.1 its metadata token, which differs between the builds) and how many handlers
	/// with the same method come before it.
	/// </summary>
	private static ulong HandlerKey(Delegate[] list, int i)
	{
		MethodInfo m = list[i].Method;
		int dup = 0;
		for (int j = 0; j < i; j++)
		{
			if (list[j].Method == m)
			{
				dup++;
			}
		}
		return G.NeutralMethodKey(m) * 31uL + (ulong)dup + 1uL;
	}

	private static HEntry Handlers(DXEntity e, Action ev)
	{
		if (_handlers.TryGetValue(e, out var value) && (object)value.Ev == ev)
		{
			return value;
		}
		Delegate[] invocationList = ev.GetInvocationList();
		Action[] array = new Action[invocationList.Length];
		ulong[] array2 = new ulong[invocationList.Length];
		for (int i = 0; i < invocationList.Length; i++)
		{
			array2[i] = HandlerKey(invocationList, i);
			array[i] = (Action)invocationList[i];
		}
		value = new HEntry
		{
			Ev = ev,
			List = array,
			Keys = array2
		};
		_handlers[e] = value;
		HandlerListsBuilt++;
		return value;
	}

	/// <summary>The entity's runtime type is a game unit (ZXEntity), from the type cache.</summary>
	public static bool IsUnit(DXEntity e)
	{
		return Info(e.GetType()).IsZX;
	}

	/// <summary>One entity's update in a tick: sprite progress, then OnUpdate and each update handler, each with its own reseed.</summary>
	public static void EntityUpdateFast(DXEntity e)
	{
		TInfo tInfo = Info(e.GetType());
		Action action = _eventOnUpdateEnt(e);
		if (tInfo.Plain && action == null)
		{
			float h = _h(e);
			if (!SameBits(e.LastH, h))
			{
				e.LastH = h;
			}
			PlainSkipped++;
			return;
		}
		if (tInfo.IsZX)
		{
			SpriteProgressZX(e);
		}
		SimContext.Reseed(e.ID, 0uL);
		_onUpdate(e);
		if (action != null)
		{
			HEntry hEntry = Handlers(e, action);
			Action[] list = hEntry.List;
			ulong[] keys = hEntry.Keys;
			for (int i = 0; i < list.Length; i++)
			{
				SimContext.Reseed(e.ID, keys[i]);
				list[i]();
			}
		}
		e.LastH = _h(e);
	}

	/// <summary>
	/// 0.26.0, the free simulation (hint sync): one entity's update exactly as the engine's own logic task runs it
	/// (OnUpdate, then its update event in one call), with the tick's sprite progress; no handler split, no reseeds.
	/// False for a plain entity (nothing to update but its LastH). Thread-safe: any worker can run any entity.
	/// </summary>
	public static bool EntityUpdateFree(DXEntity e)
	{
		int kind = FreeKind(e);
		if (kind == 0)
		{
			return false;
		}
		EntityUpdateFreeBody(e, kind == 2);
		return true;
	}

	/// <summary>
	/// The free tick's first look at an entity: 0 = plain (no update of its own and no handlers; its only bookkeeping,
	/// LastH, is done here), 1 = a local entity with an update (effects, animated scenery), 2 = a game unit (ZXEntity).
	/// </summary>
	public static int FreeKind(DXEntity e)
	{
		TInfo tInfo = Info(e.GetType());
		if (tInfo.IsZX)
		{
			return 2;
		}
		if (tInfo.Plain && _eventOnUpdateEnt(e) == null)
		{
			float h = _h(e);
			if (!SameBits(e.LastH, h))
			{
				e.LastH = h;
			}
			return 0;
		}
		return 1;
	}

	/// <summary>The free tick's update of a non-plain entity (see <see cref="FreeKind"/>).</summary>
	public static void EntityUpdateFreeBody(DXEntity e, bool unit)
	{
		if (unit)
		{
			SpriteProgressZX(e);
		}
		_onUpdate(e);
		_eventOnUpdateEnt(e)?.Invoke();
		e.LastH = _h(e);
	}

	/// <summary>The same with timing for --profile.</summary>
	public static void EntityUpdateProfiled(DXEntity e, bool shared)
	{
		long t = Profiler.T;
		long num = 0L;
		long num2 = 0L;
		int nHandlers = 0;
		long onUpd;
		if (Fast)
		{
			TInfo tInfo = Info(e.GetType());
			Action action = _eventOnUpdateEnt(e);
			if (tInfo.Plain && action == null)
			{
				float h = _h(e);
				if (!SameBits(e.LastH, h))
				{
					e.LastH = h;
				}
				Profiler.Entity(e, shared, Profiler.T - t, 0L, 0L, 0L, 0);
				return;
			}
			if (tInfo.IsZX)
			{
				SpriteProgressZX(e);
			}
			num = Profiler.T - t;
			SimContext.Reseed(e.ID, 0uL);
			long t2 = Profiler.T;
			_onUpdate(e);
			onUpd = Profiler.T - t2;
			if (action != null)
			{
				HEntry hEntry = Handlers(e, action);
				nHandlers = hEntry.List.Length;
				for (int i = 0; i < hEntry.List.Length; i++)
				{
					SimContext.Reseed(e.ID, hEntry.Keys[i]);
					long t3 = Profiler.T;
					hEntry.List[i]();
					num2 += Profiler.T - t3;
				}
			}
		}
		else
		{
			SpriteProgress(e);
			num = Profiler.T - t;
			SimContext.Reseed(e.ID, 0uL);
			long t4 = Profiler.T;
			_onUpdate(e);
			onUpd = Profiler.T - t4;
			Action action2 = _eventOnUpdateEnt(e);
			if (action2 != null)
			{
				Delegate[] invocationList = action2.GetInvocationList();
				nHandlers = invocationList.Length;
				for (int j = 0; j < invocationList.Length; j++)
				{
					Delegate @delegate = invocationList[j];
					SimContext.Reseed(e.ID, HandlerKey(invocationList, j));
					long t5 = Profiler.T;
					((Action)@delegate)();
					num2 += Profiler.T - t5;
				}
			}
		}
		e.LastH = _h(e);
		Profiler.Entity(e, shared, Profiler.T - t, num, onUpd, num2, nHandlers);
	}

	/// <summary>The same through reflection (no fast paths).</summary>
	public static void EntityUpdate(DXEntity e)
	{
		if (Fast)
		{
			EntityUpdateFast(e);
			return;
		}
		SpriteProgress(e);
		SimContext.Reseed(e.ID, 0uL);
		_onUpdate(e);
		Action action = _eventOnUpdateEnt(e);
		if (action != null)
		{
			Delegate[] invocationList = action.GetInvocationList();
			for (int i = 0; i < invocationList.Length; i++)
			{
				Delegate @delegate = invocationList[i];
				SimContext.Reseed(e.ID, HandlerKey(invocationList, i));
				((Action)@delegate)();
			}
		}
		e.LastH = _h(e);
	}

	public static bool FreeingToPool(DXEntity e)
	{
		return _freeing(e);
	}

	public static void RaiseOnUpdate(DXGame g)
	{
		(_eventOnUpdate?.GetValue(g) as Delegate)?.DynamicInvoke();
	}

	public static void SetUpdatingGameLogic(bool v)
	{
		_updatingGameLogic?.SetValue(null, v);
	}

	public static void SetLastTimeIAUpdate(double v)
	{
		_setLastTimeIA?.Invoke(null, new object[1] { v });
	}

	public static DXPostMethodManager StartFrameQueue(DXGame g)
	{
		return g.PostMethods_OnStartFrame;
	}

	public static DXPostMethodManager FinishFrameQueue(DXGame g)
	{
		return g.PostMethods_OnFinishFrame;
	}

	public static DXPostMethodManager SafeQueue(DXGame g)
	{
		return g.PostMethods_OnSafeLogicAndDrawing;
	}
}
