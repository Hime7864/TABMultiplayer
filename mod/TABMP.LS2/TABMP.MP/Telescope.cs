using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// mc25: the Silent Beholder (TheGreatTelescope) is built onto a command center: the game swaps in a new CBuildable,
/// which tints the command center green while it builds and gives back the colour it saw when it was added. In co-op
/// it picks up the green itself, so the command center stayed green after the Beholder was finished. The colour,
/// contrast and opacity from before the build are recorded here and put back once the build is over (presentation only,
/// on this PC).
/// </summary>
public static class Telescope
{
	private static readonly Dictionary<ulong, (Color hue, float contrast)> _before = new Dictionary<ulong, (Color, float)>();

	private static PropertyInfo _enabled;

	private static PropertyInfo _building;

	private static Type _buildable;

	private static int _frame;

	public static void Patch(Harmony h)
	{
		try
		{
			h.Patch(G.M("ZX.Commands.Build::smethod_6"), new HarmonyMethod(typeof(Telescope), "Build_Prefix"));
			Log.Info("Telescope: command center colour kept over the Silent Beholder's build");
		}
		catch (Exception e)
		{
			Log.Error("Telescope: patching the build failed", e);
		}
	}

	/// <summary>Build.smethod_6(builder, target, type, ...): before the Beholder goes on a command center, its look.</summary>
	private static void Build_Prefix(object __0, Type __2)
	{
		try
		{
			if (__2 == null || __2.Name != "TheGreatTelescope" || !(__0 is DXEntity dXEntity) || dXEntity.SceneObject == null)
			{
				return;
			}
			lock (_before)
			{
				if (!_before.ContainsKey(dXEntity.ID))
				{
					DXObject sceneObject = dXEntity.SceneObject;
					_before[dXEntity.ID] = (sceneObject.ColorHue, sceneObject.Contrast);
				}
			}
		}
		catch
		{
		}
	}

	/// <summary>Every 30 frames: a command center whose Beholder is finished gets its colour back.</summary>
	public static void Frame()
	{
		if (_before.Count == 0 || ++_frame % 30 != 0)
		{
			return;
		}
		try
		{
			List<ulong> list;
			lock (_before)
			{
				list = _before.Keys.ToList();
			}
			foreach (ulong item in list)
			{
				DXEntity entityByID = DXGame.Current?.GetEntityByID(item);
				if (entityByID == null || entityByID.Disposed)
				{
					lock (_before)
					{
						_before.Remove(item);
					}
					continue;
				}
				_enabled = _enabled ?? entityByID.GetType().GetProperty("TelescopeEnabled");
				_building = _building ?? G.P("ZX.Entities.Structure", "IsBeingBuilt");
				_buildable = _buildable ?? G.T("ZX.Components.CBuildable");
				if (_enabled == null || _building == null || !(bool)_enabled.GetValue(entityByID) || (bool)_building.GetValue(entityByID))
				{
					continue;
				}
				List<DXComponent> components = entityByID.Components;
				if (components != null && components.Any((DXComponent c) => c != null && _buildable.IsInstanceOfType(c)))
				{
					continue;
				}
				DXObject sceneObject = entityByID.SceneObject;
				if (sceneObject != null)
				{
					(Color, float) tuple;
					lock (_before)
					{
						tuple = _before[item];
						_before.Remove(item);
					}
					sceneObject.ColorHue = tuple.Item1;
					sceneObject.Contrast = tuple.Item2;
					sceneObject.Opacity = 1f;
					Log.Info($"Telescope: command center #{item:X} finished its Silent Beholder - colour restored");
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Telescope colour: " + ex.Message);
		}
	}
}
