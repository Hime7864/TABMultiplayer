using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using TABMP.Game;

namespace TABMP.Sim;

public static class Cheat
{
	private sealed class RefEq : IEqualityComparer<object>
	{
		public new bool Equals(object a, object b)
		{
			return a == b;
		}

		public int GetHashCode(object o)
		{
			return RuntimeHelpers.GetHashCode(o);
		}
	}

	public const int Amount = 999;

	public const int Gold = 20000;

	public static bool Active;

	private static FieldInfo _storage;

	public static readonly int[] WaveHours = new int[3] { 24, 72, 144 };

	public const float BuildTimeFactor = 0.2f;

	private static string _waveName;

	private static object _wave;

	private static readonly Dictionary<object, float> _factorSet = new Dictionary<object, float>(new RefEq());

	private static MethodInfo _allParams;

	private static Type _entityParams;

	private static PropertyInfo _btf;

	private static int _waveErrors;

	private static int _btErrors;

	public static string WaveName
	{
		get
		{
			return _waveName;
		}
		set
		{
			if (!string.IsNullOrEmpty(value))
			{
				_waveName = value;
			}
		}
	}

	private static FieldInfo F(string n)
	{
		return G.F("ZX.ZXLevelState::" + n);
	}

	public static void ApplyAtStart()
	{
		object obj = Hud.LevelState();
		if (obj == null)
		{
			Log.Warn("Quick start: no level state");
			return;
		}
		try
		{
			_storage = _storage ?? F("int_8");
			if ((int)_storage.GetValue(obj) < 999)
			{
				_storage.SetValue(obj, 999);
			}
			string[] array = new string[4] { "int_2", "int_3", "int_4", "int_5" };
			for (int i = 0; i < array.Length; i++)
			{
				F(array[i]).SetValue(obj, 999);
			}
			F("int_6").SetValue(obj, 20000);
			array = new string[2] { "CommandCenterExtraFood", "CommandCenterExtraWorkers" };
			foreach (string n in array)
			{
				if ((int)P(obj, n) < 999)
				{
					S(obj, n, 999);
				}
			}
			// 0.13.6: the command center's supply (food, workers) is worked out when it changes - the game does this after
			// a pickup adds to the extras (Building.method_47); without it the extras only counted after a reload
			string cc = "";
			try
			{
				object center = P(obj, "CurrentCommandCenter");
				if (center != null)
				{
					G.M("ZX.Entities.Building::method_47").Invoke(center, null);
					cc = "; command center supply updated";
				}
				else
				{
					cc = "; no command center to update";
				}
			}
			catch (Exception e3)
			{
				cc = "; command center supply not updated (" + (e3.InnerException ?? e3).Message + ")";
			}
			Log.Info($"Quick start: {20000} gold, {999} of the other resources, {999} extra food and workers" + cc);
			if (20000 > (int)_storage.GetValue(obj) * 40)
			{
				Log.Warn($"Quick start: the gold cap (40 x storage {_storage.GetValue(obj)}) is below {20000}");
			}
		}
		catch (Exception e)
		{
			Log.Error("Quick start resources", e);
		}
		try
		{
			MoveFirstWave(obj);
		}
		catch (Exception e2)
		{
			Log.Error("Quick start wave", e2);
		}
		try
		{
			GrantAllTechnologies(obj);
		}
		catch (Exception e3)
		{
			Log.Error("Quick start technologies", e3);
		}
	}

	private static void GrantAllTechnologies(object ls)
	{
		Type type = G.T("ZX.Commands.Technology");
		Type type2 = G.T("ZX.Commands.TechUnavailable");
		object obj = G.M("Class39::smethod_2").Invoke(null, null);
		if (obj == null || !(G.F("Class39::list_0").GetValue(obj) is IEnumerable enumerable))
		{
			Log.Warn("Quick start: the command list isn't there");
			return;
		}
		MethodInfo methodInfo = G.M("ZX.Commands.ZXCommand::method_15");
		MethodInfo methodInfo2 = G.M("ZX.ZXLevelState::method_80");
		IDictionary dictionary = P(ls, "OnlyOneExecutedCommandsFinished") as IDictionary;
		PropertyInfo propertyInfo = null;
		PropertyInfo propertyInfo2 = null;
		int num = 0;
		int num2 = 0;
		int num3 = 0;
		foreach (object item in enumerable)
		{
			if (item == null || !type.IsInstanceOfType(item) || type2.IsInstanceOfType(item))
			{
				continue;
			}
			object obj2 = methodInfo.Invoke(item, null);
			if (obj2 == null)
			{
				num3++;
				continue;
			}
			propertyInfo = propertyInfo ?? obj2.GetType().GetProperty("OnlyOneExecution");
			propertyInfo2 = propertyInfo2 ?? obj2.GetType().GetProperty("CommandRequisite");
			if (propertyInfo2?.GetValue(obj2) as Type == type2 || !(bool)propertyInfo.GetValue(obj2))
			{
				num3++;
				continue;
			}
			int num4 = (int)item.GetType().GetProperty("ID").GetValue(item);
			if (dictionary != null && dictionary.Contains(num4))
			{
				num2++;
				continue;
			}
			methodInfo2.Invoke(ls, new object[2] { item, true });
			num++;
		}
		Log.Info($"Quick start: {num} technologies researched ({num2} already were, {num3} not researchable)");
	}

	private static object P(object o, string n)
	{
		return o.GetType().GetProperty(n).GetValue(o);
	}

	private static void S(object o, string n, object v)
	{
		o.GetType().GetProperty(n).SetValue(o, v);
	}

	private static void MoveFirstWave(object ls)
	{
		int num = (int)P(ls, "ColonyHours");
		int num2 = Math.Max(num + 1, 24);
		if (!(P(ls, "LevelEvents") is IList list))
		{
			Log.Warn("Quick start: no level events");
			return;
		}
		object obj = null;
		int num3 = int.MaxValue;
		foreach (object item in list)
		{
			if (item != null)
			{
				int num4 = (int)P(item, "StartTimeH");
				int num5 = (int)P(item, "RepeatTimeH");
				int num6 = (int)P(item, "NTimesTriggered");
				int num7 = (int)P(item, "MaxRepetitions");
				bool flag = (bool)P(item, "AutoNotifyPlayer") && !(bool)P(item, "FinalSwarm");
				bool flag2 = (bool)P(item, "GameOver") || (bool)P(item, "GameWon");
				bool flag3 = num6 > 0 && (num5 <= 0 || (num7 > 0 && num6 >= num7));
				int num8 = num4 + num6 * Math.Max(0, num5);
				Log.Info(string.Format("  level event '{0}': start {1}h, repeat {2}h x{3}, triggered {4}, notify {5}h, swarm={6}, over={7}, done={8}", P(item, "Name"), num4, num5, num7, num6, P(item, "StartNotifyTimeH"), flag, flag2, flag3));
				if (!(!flag || flag2 || flag3) && num8 > num && num8 < num3)
				{
					obj = item;
					num3 = num8;
				}
			}
		}
		if (obj == null)
		{
			Log.Warn("Quick start: no upcoming wave found");
			return;
		}
		_waveName = P(obj, "Name") as string;
		int num9 = num3 - num2;
		if (num9 <= 0)
		{
			Log.Info($"Quick start: the first wave is already due within a minute (at {num3}h, now {num}h)");
			return;
		}
		S(obj, "StartTimeH", (int)P(obj, "StartTimeH") - num9);
		S(obj, "GameTimeH", Math.Max(0, (int)P(obj, "GameTimeH") - num9));
		if ((bool)P(obj, "AutoNotifyPlayer"))
		{
			S(obj, "StartNotifyTimeH", Math.Max(num, (int)P(obj, "StartTimeH") - (int)P(obj, "TimeToNotifyInAdvanceH")));
		}
		Log.Info(string.Format("Quick start: wave '{0}' moved from {1}h to {2}h (now {3}h)", P(obj, "Name"), num3, num2, num));
	}

	public static void ResetSession()
	{
		_wave = null;
	}

	public static void AfterRecompute(object ls)
	{
		if (!Active || ls == null)
		{
			return;
		}
		_storage = _storage ?? F("int_8");
		if ((int)_storage.GetValue(ls) < 999)
		{
			_storage.SetValue(ls, 999);
		}
		try
		{
			HoldWaveSchedule(ls);
		}
		catch (Exception ex)
		{
			if (_waveErrors++ < 3)
			{
				Log.Warn("Quick start wave schedule: " + ex.Message);
			}
		}
		try
		{
			HoldBuildTimes();
		}
		catch (Exception ex2)
		{
			if (_btErrors++ < 3)
			{
				Log.Warn("Quick start build times: " + ex2.Message);
			}
		}
	}

	private static void HoldWaveSchedule(object ls)
	{
		if (_wave == null)
		{
			if (_waveName == null)
			{
				_waveName = FirstAnnouncedName(ls);
			}
			if (_waveName == null || !(P(ls, "LevelEvents") is IList list))
			{
				return;
			}
			foreach (object item in list)
			{
				if (item != null && P(item, "Name") as string == _waveName)
				{
					_wave = item;
					break;
				}
			}
			if (_wave == null)
			{
				return;
			}
			Log.Info("Quick start: wave '" + _waveName + "' held to the schedule " + string.Join(", ", WaveHours) + " colony hours");
		}
		int num = (int)P(_wave, "RepeatTimeH");
		int num2 = (int)P(_wave, "NTimesTriggered");
		if (num2 < WaveHours.Length)
		{
			int num3 = WaveHours[num2] - num2 * num;
			if ((int)P(_wave, "StartTimeH") != num3)
			{
				S(_wave, "StartTimeH", num3);
				S(_wave, "GameTimeH", Math.Max(0, num3));
				Log.Info($"Quick start: wave {num2 + 1} of '{_waveName}' due at {WaveHours[num2]}h");
			}
		}
		if (!(bool)P(_wave, "AutoNotifyPlayer"))
		{
			return;
		}
		int num4 = (int)P(_wave, "NTimesNotified");
		if (num4 < WaveHours.Length)
		{
			int num5 = WaveHours[num4] - (int)P(_wave, "TimeToNotifyInAdvanceH") - num4 * num;
			if ((int)P(_wave, "StartNotifyTimeH") != num5)
			{
				S(_wave, "StartNotifyTimeH", num5);
			}
		}
	}

	private static string FirstAnnouncedName(object ls)
	{
		if (!(P(ls, "LevelEvents") is IList list))
		{
			return null;
		}
		object obj = null;
		int num = int.MaxValue;
		foreach (object item in list)
		{
			if (item != null && (bool)P(item, "AutoNotifyPlayer") && !(bool)P(item, "FinalSwarm") && !(bool)P(item, "GameOver") && !(bool)P(item, "GameWon"))
			{
				int num2 = (int)P(item, "StartTimeH");
				if (num2 < num)
				{
					obj = item;
					num = num2;
				}
			}
		}
		if (obj != null)
		{
			return P(obj, "Name") as string;
		}
		return null;
	}

	private static void HoldBuildTimes()
	{
		if (_allParams == null)
		{
			_allParams = G.M("ZX.ZXDefaultParams::smethod_0");
			_entityParams = G.T("ZX.ZXEntityDefaultParams");
			_btf = _entityParams.GetProperty("BuildingTimeFactor");
		}
		if (!(_allParams.Invoke(null, null) is IEnumerable enumerable))
		{
			return;
		}
		int num = 0;
		foreach (object item in enumerable)
		{
			if (item != null && _entityParams.IsInstanceOfType(item))
			{
				float num2 = (float)_btf.GetValue(item);
				if (!_factorSet.TryGetValue(item, out var value) || value != num2)
				{
					float num3 = ((num2 <= 0f) ? num2 : Math.Max(num2 * 0.2f, 0.02f));
					_btf.SetValue(item, num3);
					_factorSet[item] = num3;
					num++;
				}
			}
		}
		if (num > 0)
		{
			Log.Info($"Quick start: building/training 5x faster (time factor x{0.2f}) applied to {num} unit/building types");
		}
	}
}
