using System;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP;

public static class SeamlessReload
{
	public static bool Armed;

	public static int Used;

	private static PropertyInfo _system;

	public static bool Available { get; private set; }

	public static void Patch(Harmony h)
	{
		MethodInfo methodInfo = G.M("Class39::method_23");
		int metadataToken = methodInfo.MetadataToken;
		Type type = G.T("Class39");
		MethodInfo methodInfo2 = null;
		int num = 0;
		Type[] nestedTypes = type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic);
		for (int i = 0; i < nestedTypes.Length; i++)
		{
			MethodInfo[] methods = nestedTypes[i].GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			foreach (MethodInfo methodInfo3 in methods)
			{
				byte[] array;
				try
				{
					array = methodInfo3.GetMethodBody()?.GetILAsByteArray();
				}
				catch
				{
					continue;
				}
				if (array == null)
				{
					continue;
				}
				for (int k = 0; k + 4 < array.Length; k++)
				{
					if ((array[k] == 40 || array[k] == 111) && BitConverter.ToInt32(array, k + 1) == metadataToken && methodInfo3.Module == methodInfo.Module)
					{
						methodInfo2 = methodInfo3;
						num++;
						break;
					}
				}
			}
		}
		if (num != 1)
		{
			Log.Warn($"Seamless reload: the load step wasn't found ({num} candidates) - the host reloads through the main menu");
			return;
		}
		h.Patch(methodInfo2, new HarmonyMethod(typeof(SeamlessReload).GetMethod("LoadStep_Prefix", BindingFlags.Static | BindingFlags.NonPublic)));
		Available = true;
		Log.Info("Seamless reload: load step patched (" + methodInfo2.DeclaringType?.Name + "::" + methodInfo2.Name + ")");
	}

	private static void LoadStep_Prefix()
	{
		if (!Armed)
		{
			return;
		}
		Armed = false;
		try
		{
			DXGame current = DXGame.Current;
			if (_system == null)
			{
				_system = G.T("Class39").GetProperty("CurrentGameSystem", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			}
			object value = _system.GetValue(current);
			if (value == null || value.GetType() != G.T("Class54"))
			{
				Log.Info("Seamless reload: no level system to dispose");
				return;
			}
			value.GetType().GetMethod("Dispose", Type.EmptyTypes)?.Invoke(value, null);
			_system.SetValue(current, null);
			G.M("Class39::method_27").Invoke(current, null);
			Used++;
			Log.Info("Seamless reload: the level's game system was disposed; the load makes a fresh one (as from the main menu)");
		}
		catch (Exception ex)
		{
			Log.Error("Seamless reload: disposing the level's system failed", ex.InnerException ?? ex);
		}
	}
}
