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

	private static FieldInfo _engineField;

	private static PropertyInfo _engineName;

	private static MethodInfo _engineRestart;

	private static PropertyInfo _showFullMap;

	/// <summary>
	/// mc27: the game turns the Beholder on - the whole map revealed (ShowFullMap) and the command center's rotating part
	/// switched to the telescope - in the command center's scene update, which runs only while it is on this PC's screen.
	/// So the host revealed the map when its own Beholder was finished and the client, looking at its own colony, didn't
	/// (a desync). Done here in the simulation, after every tick on both PCs: each command center's rotating part follows
	/// its telescope, and a finished Beholder reveals the map (a world value: every colony state gets it).
	/// </summary>
	public static void AfterTick()
	{
		try
		{
			DXGame current = DXGame.Current;
			if (current == null)
			{
				return;
			}
			Type type = G.T("ZX.Entities.CommandCenter");
			if (type == null)
			{
				return;
			}
			bool flag = false;
			foreach (DXEntity item in current.EntitiesOfType(type))
			{
				if (item == null || item.Disposed)
				{
					continue;
				}
				_enabled = _enabled ?? item.GetType().GetProperty("TelescopeEnabled");
				_building = _building ?? G.P("ZX.Entities.Structure", "IsBeingBuilt");
				_engineField = _engineField ?? G.F("ZX.Entities.CommandCenter::crotatingEngine_0");
				_engineRestart = _engineRestart ?? G.M("ZX.Components.CRotatingEngine::method_1");
				bool flag2 = (bool)_enabled.GetValue(item);
				object obj = _engineField?.GetValue(item);
				if (obj != null)
				{
					_engineName = _engineName ?? obj.GetType().GetProperty("EngineName");
					string text = (flag2 ? "@Telescope" : "@Engine");
					if ((string)_engineName.GetValue(obj) != text)
					{
						_engineName.SetValue(obj, text);
						_engineRestart.Invoke(obj, null);
					}
				}
				if (flag2 && !(bool)_building.GetValue(item))
				{
					flag = true;
				}
			}
			if (!flag)
			{
				return;
			}
			int saved = Ownership.Enter(0);
			try
			{
				object obj2 = Hud.LevelState();
				if (obj2 != null)
				{
					_showFullMap = _showFullMap ?? obj2.GetType().GetProperty("ShowFullMap");
					if (!(bool)_showFullMap.GetValue(obj2))
					{
						_showFullMap.SetValue(obj2, true);
						Log.Info("Telescope: a Silent Beholder is finished - the map is revealed (in the simulation, on every PC)");
					}
				}
			}
			finally
			{
				Ownership.Restore(saved);
			}
		}
		catch (Exception ex)
		{
			if (_errors++ < 3)
			{
				Log.Warn("Telescope tick: " + (ex.InnerException ?? ex).Message);
			}
		}
	}

	private static int _errors;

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
