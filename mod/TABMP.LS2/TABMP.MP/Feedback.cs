using System;
using System.Collections;
using System.Drawing;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

public static class Feedback
{
	public const int Played = 256;

	[ThreadStatic]
	public static bool Quiet;

	public static int Count;

	private static MethodInfo _marker;

	private static MethodInfo _voice;

	private static MethodInfo _unitVoice;

	private static MethodInfo _first;

	private static MethodInfo _any;

	private static MethodInfo _enemy;

	private static MethodInfo _params;

	private static MethodInfo _movable;

	private static Type _unit;

	private static object _sounds;

	public static bool On
	{
		get
		{
			if (Session.Instance != null && !Session.Instance.Replaying)
			{
				return Session.Instance.Cfg.InstantFeedback;
			}
			return false;
		}
	}

	private static bool Init()
	{
		if (_marker != null)
		{
			return true;
		}
		_marker = G.M("Class54::method_63");
		_voice = G.M("Class51::method_14");
		_unitVoice = G.M("Class51::method_12");
		_sounds = G.F("Class51::class51_0").GetValue(null);
		_first = G.M("ZX.Components.CSelectable::smethod_2");
		_any = G.M("ZX.Components.CSelectable::smethod_3");
		_enemy = G.M("ZX.Entities.ZXEntity::method_27");
		_params = G.M("ZX.Entities.ZXEntity::method_22");
		_movable = G.M("ZX.Entities.ZXEntity::method_0");
		_unit = G.T("ZX.Entities.Unit");
		return _marker != null;
	}

	private static object Colour(string name)
	{
		return Enum.Parse(_marker.GetParameters()[1].ParameterType, name);
	}

	private static void Marker(object hud, PointF p, object colour, float scale)
	{
		_marker.Invoke(hud, new object[3] { p, colour, scale });
	}

	private static void Voice(object who, string list, bool unitStyle)
	{
		if (who == null)
		{
			return;
		}
		object obj = _params.Invoke(who, null);
		if (obj?.GetType().GetProperty(list)?.GetValue(obj) is IList list2)
		{
			if (unitStyle && _unit.IsInstanceOfType(who))
			{
				_unitVoice.Invoke(_sounds, new object[1] { list2 });
				return;
			}
			ParameterInfo[] parameters = _voice.GetParameters();
			_voice.Invoke(_sounds, new object[3]
			{
				Enum.Parse(parameters[0].ParameterType, "UnitVoices"),
				Enum.Parse(parameters[1].ParameterType, "EntityVoice"),
				list2
			});
		}
	}

	public static bool OnRightClick(object hud, HudSnapshot s)
	{
		if (!On)
		{
			return false;
		}
		try
		{
			if (!Init())
			{
				return false;
			}
			if (!(_first.Invoke(null, null) is DXEntity dXEntity) || Convert.ToInt32(dXEntity.GetType().GetProperty("Team").GetValue(dXEntity)) != 0)
			{
				return false;
			}
			if (dXEntity.GetType().GetProperty("DefaultCommandWithRightClick", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(dXEntity) != null)
			{
				return false;
			}
			if (_movable.Invoke(dXEntity, null) == null)
			{
				return false;
			}
			DXEntity dXEntity2 = ((s.MouseEntity != 0L) ? DXGame.Current.GetEntityByID(s.MouseEntity) : null);
			if (dXEntity2 != null)
			{
				if (!(bool)_enemy.Invoke(dXEntity2, new object[1] { dXEntity }))
				{
					return false;
				}
				Marker(hud, dXEntity2.Position, Colour("Red"), 0.6f);
			}
			else
			{
				Marker(hud, s.MousePoint, Colour("Green"), 1f);
				Voice(_any.Invoke(null, null), "SoundsOnCommandGeneric", unitStyle: true);
			}
			Count++;
			return true;
		}
		catch (Exception ex)
		{
			Log.Debug("Instant feedback (right click): " + ex.Message);
			return false;
		}
	}

	public static bool OnCommand(object hud, object cmd, HudSnapshot s)
	{
		if (!On)
		{
			return false;
		}
		try
		{
			if (!Init() || Hud.IsPlacement(cmd))
			{
				return false;
			}
			Type type = cmd.GetType();
			string text = type.GetProperty("TargetType")?.GetValue(cmd)?.ToString() ?? "None";
			object obj = type.GetProperty("TargetIndicatorColor")?.GetValue(cmd);
			if (obj == null)
			{
				return false;
			}
			DXEntity dXEntity = ((s.Target.Entity != 0L) ? DXGame.Current.GetEntityByID(s.Target.Entity) : null);
			bool flag = type.Name == "UseItem_Grenade";
			if (flag || text == "DistributedPosition" || (text == "EntityOrPosition" && dXEntity == null))
			{
				Marker(hud, s.Target.Pos, obj, 1f);
				Voice(_any.Invoke(null, null), flag ? "SoundsOnCommandAttack" : "SoundsOnCommandGeneric", !flag);
			}
			else if (text == "EntityOrPosition")
			{
				Marker(hud, dXEntity.Position, obj, 0.6f);
			}
			else
			{
				if (!(text == "Position") || dXEntity != null)
				{
					return false;
				}
				Marker(hud, s.Target.Pos, obj, 1f);
			}
			Count++;
			return true;
		}
		catch (Exception ex)
		{
			Log.Debug("Instant feedback (command): " + ex.Message);
			return false;
		}
	}
}
