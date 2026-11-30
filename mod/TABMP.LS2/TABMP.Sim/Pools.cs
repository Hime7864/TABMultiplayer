using System;
using System.Reflection;
using DXVision;

namespace TABMP.Sim;

/// <summary>
/// Empties the engine's object pools at a session start. Pooled entities and objects keep state from their last use,
/// and which ones are in the pool depends on what this PC did before (menus, earlier games), so reusing them would make
/// the PCs differ (--keep-pools to compare).
/// </summary>
public static class Pools
{
	private static readonly FieldInfo _pool = typeof(DXEntityTemplate).GetField("_Pool", BindingFlags.Instance | BindingFlags.NonPublic);

	public static void Clear()
	{
		int num = 0;
		int num2 = 0;
		try
		{
			foreach (DXEntityTemplate value in DXProject.Current.EntityTemplates.Values)
			{
				object obj = _pool?.GetValue(value);
				int num3 = ((obj != null) ? ((int)obj.GetType().GetProperty("Count").GetValue(obj)) : 0);
				if (num3 > 0)
				{
					num += num3;
					num2++;
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Counting pooled entities: " + ex.Message);
		}
		try
		{
			DXEntityPool.Clear();
		}
		catch (Exception e)
		{
			Log.Error("DXEntityPool.Clear", e);
		}
		try
		{
			DXPool.Clear();
		}
		catch (Exception e2)
		{
			Log.Error("DXPool.Clear", e2);
		}
		try
		{
			DXGenericPool.Clear();
		}
		catch (Exception e3)
		{
			Log.Error("DXGenericPool.Clear", e3);
		}
		Log.Info($"Object pools emptied at the session start: {num} pooled entities of {num2} templates dropped (and the generic object pools)");
	}
}
