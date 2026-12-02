using System;
using System.Reflection;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// 0.19.5: test - no fog of war (--no-fog): the whole map is shown, to look at a new map's terrain. It switches the fog
/// system's own FogEnabled / ShadowEnabled off every frame (what the game's developer Ctrl+F toggle does). The game also
/// treats every cell as seen while the fog is off, so this is for looking at a map alone, not for a co-op game.
/// </summary>
public static class NoFog
{
	private static object _fog;

	private static PropertyInfo _fogEnabled;

	private static PropertyInfo _shadowEnabled;

	private static bool _logged;

	private static bool _failed;

	public static void Frame()
	{
		if (_failed)
		{
			return;
		}
		try
		{
			if (_fogEnabled == null)
			{
				Type type = G.T("Class52");
				_fogEnabled = type.GetProperty("FogEnabled", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				_shadowEnabled = type.GetProperty("ShadowEnabled", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				foreach (FieldInfo field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
				{
					if (field.FieldType == type)
					{
						_instField = field;
						break;
					}
				}
			}
			_fog = _instField?.GetValue(null);
			if (_fog == null)
			{
				return;
			}
			if ((bool)_fogEnabled.GetValue(_fog))
			{
				_fogEnabled.SetValue(_fog, false);
				if (!_logged)
				{
					_logged = true;
					Log.Info("No fog (--no-fog): the whole map is shown (for looking at a map; not for co-op play)");
				}
			}
			if (_shadowEnabled != null && (bool)_shadowEnabled.GetValue(_fog))
			{
				_shadowEnabled.SetValue(_fog, false);
			}
		}
		catch (Exception e)
		{
			_failed = true;
			Log.Error("No fog: switching the fog off failed", e);
		}
	}

	private static FieldInfo _instField;

	private static bool _fullLogged;

	private static bool _fullFailed;

	/// <summary>
	/// 0.19.6: test - the level's "show the full map" flag (--show-full-map; the Great Telescope's effect): everything is
	/// shown, the zombies included. It is part of the game's state: for looking at a map alone, not for co-op.
	/// </summary>
	public static void FullMapFrame()
	{
		if (_fullFailed)
		{
			return;
		}
		try
		{
			object obj = G.M("ZX.ZXLevelState::smethod_0").Invoke(null, null);
			if (obj == null)
			{
				return;
			}
			PropertyInfo property = obj.GetType().GetProperty("ShowFullMap", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (!(bool)property.GetValue(obj))
			{
				property.SetValue(obj, true);
				if (!_fullLogged)
				{
					_fullLogged = true;
					Log.Info("Show full map (--show-full-map): the whole map and every zombie are shown (for looking at a map; not for co-op play)");
				}
			}
		}
		catch (Exception e)
		{
			_fullFailed = true;
			Log.Error("Show full map: setting the flag failed", e);
		}
	}
}
