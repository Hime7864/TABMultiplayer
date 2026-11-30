using System;
using System.Collections.Generic;
using System.Linq;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// A --verbose check that drawing doesn't change game state: every <see cref="Every"/> ticks the shared units' state is
/// hashed right after the tick and again right before the next one; anything that changed in between was changed by
/// frame code, and is reported (by type and field).
/// </summary>
public static class RenderCheck
{
	public static int Every = 15;

	private static Dictionary<ulong, (string type, ulong[] h, List<string> names)> _after;

	private static long _tick = -1L;

	private static readonly Dictionary<string, int> _counts = new Dictionary<string, int>();

	private static int _reports;

	private static Dictionary<ulong, (string, ulong[], List<string>)> Snap(IEnumerable<DXEntity> ents, bool names)
	{
		Dictionary<ulong, (string, ulong[], List<string>)> dictionary = new Dictionary<ulong, (string, ulong[], List<string>)>();
		foreach (DXEntity ent in ents)
		{
			if (ent == null || ent.Disposed || !Trace.InScope(ent))
			{
				continue;
			}
			List<ulong> list = new List<ulong>();
			List<string> list2 = (names ? new List<string>() : null);
			foreach (var (obj, fieldInfo, item) in FieldTrace.Layout(ent))
			{
				ulong item2;
				try
				{
					item2 = FieldTrace.H(fieldInfo.GetValue(obj));
				}
				catch
				{
					item2 = 2989uL;
				}
				list.Add(item2);
				list2?.Add(item);
			}
			dictionary[ent.ID] = (G.ReadableTypeName(ent.GetType()) ?? ent.GetType().Name, list.ToArray(), list2);
		}
		return dictionary;
	}

	/// <summary>After tick n: hashes the units' fields.</summary>
	public static void AfterTick(long n, List<DXEntity> shared)
	{
		if (Every <= 0 || n % Every != 0L)
		{
			return;
		}
		try
		{
			_after = Snap(shared, names: true);
			_tick = n;
		}
		catch (Exception ex)
		{
			Log.Warn("Render check: " + ex.Message);
			_after = null;
		}
	}

	/// <summary>Before tick n + 1: hashes them again and reports the differences.</summary>
	public static void BeforeTick(long n)
	{
		if (_after == null || n != _tick + 1)
		{
			return;
		}
		Dictionary<ulong, (string, ulong[], List<string>)> after = _after;
		_after = null;
		try
		{
			DXGame g = DXGame.Current;
			Dictionary<ulong, (string, ulong[], List<string>)> dictionary = Snap(from id in after.Keys
				select g.GetEntityByID(id) into e
				where e != null
				select e, names: false);
			List<string> list = new List<string>();
			foreach (KeyValuePair<ulong, (string, ulong[], List<string>)> item5 in after)
			{
				if (!dictionary.TryGetValue(item5.Key, out var value))
				{
					continue;
				}
				(string, ulong[], List<string>) value2 = item5.Value;
				string item = value2.Item1;
				ulong[] item2 = value2.Item2;
				List<string> item3 = value2.Item3;
				ulong[] item4 = value.Item2;
				if (item2.Length != item4.Length)
				{
					continue;
				}
				for (int i = 0; i < item2.Length; i++)
				{
					if (item2[i] != item4[i])
					{
						string key = item + " :: " + item3[i];
						_counts.TryGetValue(key, out var value3);
						_counts[key] = value3 + 1;
						if (list.Count < 12)
						{
							list.Add($"{item}#{item5.Key:X} {item3[i]}");
						}
					}
				}
			}
			if (list.Count > 0 && _reports++ < 40)
			{
				Log.Warn($"Render check: state changed between tick {n - 1} and {n} outside the simulation: " + string.Join("; ", list));
			}
			if (_reports % 10 == 0 && _counts.Count > 0)
			{
				Log.Info("Render check totals: " + string.Join("; ", from x in _counts.OrderByDescending((KeyValuePair<string, int> x) => x.Value).Take(15)
					select x.Key + " x" + x.Value));
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Render check: " + ex.Message);
		}
	}
}
