using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// CSprite.method_1 ("pull": steps a pullable unit's sprite, which moves the unit) ran per drawn frame. It now runs once
/// per tick for every shared unit whose type can be pulled, in id order (or by tile), and only inside the tick.
/// </summary>
public static class SpritePull
{
	private static volatile MethodInfo _getSprite;

	private static MethodInfo _pull;

	private static MethodInfo _params;

	private static PropertyInfo _canBePulled;

	private static readonly ConcurrentDictionary<Type, bool> _pullable = new ConcurrentDictionary<Type, bool>();

	private static volatile bool _broken;

	private static volatile Func<DXEntity, object> _fastGet;

	private static Action<object> _fastPull;

	/// <summary>The pull of one unit, for the tile passes.</summary>
	public static readonly Action<DXEntity> OneAction = One;

	private static readonly object _init = new object();

	public static MethodInfo PullMethod => _pull ?? (_pull = G.M("ZX.Components.CSprite::method_1"));

	private static void Build()
	{
		ParameterExpression parameterExpression = Expression.Parameter(typeof(DXEntity), "e");
		var get = Expression.Lambda<Func<DXEntity, object>>(Expression.Convert(Expression.Call(Expression.Convert(parameterExpression, _getSprite.DeclaringType), _getSprite), typeof(object)), new ParameterExpression[1] { parameterExpression }).Compile();
		ParameterExpression parameterExpression2 = Expression.Parameter(typeof(object), "s");
		_fastPull = Expression.Lambda<Action<object>>(Expression.Call(Expression.Convert(parameterExpression2, PullMethod.DeclaringType), PullMethod), new ParameterExpression[1] { parameterExpression2 }).Compile();
		// Other tiles test _fastGet outside the lock. Publish it only when both delegates are ready.
		_fastGet = get;
	}

	/// <summary>Pulls one unit's sprite if its type can be pulled (compiled accessors with the fast paths).</summary>
	private static void One(DXEntity e)
	{
		if (_broken || e.Disposed || e.Body == null)
		{
			return;
		}
		object sprite;
		try
		{
			if (_getSprite == null || (Engine.Fast && _fastGet == null))
			{
				lock (_init)
				{
					if (_getSprite == null)
					{
						_params = G.M("ZX.Entities.ZXEntity::method_22");
						_canBePulled = G.T("ZX.ZXEntityDefaultParams").GetProperty("CanBePulled");
						_getSprite = G.M("ZX.Entities.ZXEntity::method_4");
					}
					if (Engine.Fast && _fastGet == null)
					{
						Build();
					}
				}
			}
			Type type = e.GetType();
			if (!_pullable.TryGetValue(type, out var value))
			{
				try
				{
					value = (bool)_canBePulled.GetValue(_params.Invoke(e, null));
				}
				catch
				{
					value = false;
				}
				_pullable[type] = value;
			}
			if (!value)
			{
				return;
			}
			sprite = Engine.Fast ? _fastGet(e) : _getSprite.Invoke(e, null);
		}
		catch (Exception error)
		{
			_broken = true;
			Log.Error("Sprite pull update disabled", error);
			return;
		}
		if (sprite == null)
		{
			return;
		}
		// Accessors are optional, but an actual pull moves a shared unit. Never continue a partial move.
		SimContext.Reseed(e.ID, 364926uL);
		try
		{
			if (Engine.Fast)
			{
				_fastPull(sprite);
			}
			else
			{
				PullMethod.Invoke(sprite, null);
			}
		}
		catch (Exception) when (e.Disposed || e.Body == null)
		{
			// A pull can be invalidated by the unit leaving the scene.
		}
	}

	/// <summary>Pulls every pullable shared unit, in the given (id) order.</summary>
	public static void Run(List<DXEntity> sharedSorted)
	{
		for (int i = 0; i < sharedSorted.Count && !_broken; i++)
		{
			One(sharedSorted[i]);
		}
	}
}
