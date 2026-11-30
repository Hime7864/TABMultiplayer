using System;
using System.Collections;
using System.Drawing;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// Instant order feedback: with lockstep, an order runs a few ticks after the click (the input delay), so the game's
/// marker and voice would come late. With <c>InstantFeedback</c> on, the marker and voice play at the click instead,
/// the command carries the <see cref="Played"/> flag, and when it is replayed its own marker and voice are skipped
/// (<see cref="Quiet"/>).
/// </summary>
public static class Feedback
{
	/// <summary>HudSnapshot.Extra bit: the feedback for this command was already played at the click.</summary>
	public const int Played = 256;

	[ThreadStatic]
	/// <summary>True while replaying this player's own command whose feedback was already played (set by <see cref="Replay"/>).</summary>
	public static bool Quiet;

	/// <summary>Orders that got instant feedback this session (for the session report).</summary>
	public static int Count;

	/// <summary>Class54::method_63(PointF, colour, scale): draws the order marker.</summary>
	private static MethodInfo _marker;

	/// <summary>Class51::method_14 and method_12: the sound player's voice methods (generic and unit-style).</summary>
	private static MethodInfo _voice;

	private static MethodInfo _unitVoice;

	/// <summary>CSelectable::smethod_2 / smethod_3: the first selected entity / any selected entity that can speak.</summary>
	private static MethodInfo _first;

	private static MethodInfo _any;

	/// <summary>ZXEntity::method_27(other): true if the entity is an enemy of <c>other</c>.</summary>
	private static MethodInfo _enemy;

	private static MethodInfo _params;

	/// <summary>ZXEntity::method_0: the movable component (null for buildings).</summary>
	private static MethodInfo _movable;

	private static Type _unit;

	/// <summary>The game's sound player instance (Class51.class51_0).</summary>
	private static object _sounds;

	/// <summary>Instant feedback is enabled and the session isn't replaying a resync.</summary>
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

	/// <summary>Resolves the game's members on first use.</summary>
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

	/// <summary>A value of the marker's colour enum by name (Red, Green, ...).</summary>
	private static object Colour(string name)
	{
		return Enum.Parse(_marker.GetParameters()[1].ParameterType, name);
	}

	private static void Marker(object hud, PointF p, object colour, float scale)
	{
		_marker.Invoke(hud, new object[3] { p, colour, scale });
	}

	/// <summary>Plays one of the entity's voice lists (e.g. SoundsOnCommandGeneric), as the game would for the order.</summary>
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

	/// <summary>
	/// Feedback for a right-click order of the player's own movable units: a red marker on an enemy (attack) or a green
	/// marker and voice on the ground (move). Returns false when the game's own right-click would do something else
	/// (a building's default command, a non-enemy target), so no feedback is played.
	/// </summary>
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

	/// <summary>
	/// Feedback for a command given with a target (attack-move, grenade, ...), matching the game's marker for the
	/// command's target type. Placements are left to the game's own preview. Returns true if feedback was played.
	/// </summary>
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
