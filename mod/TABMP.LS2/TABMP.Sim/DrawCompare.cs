using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace TABMP.Sim;

/// <summary>Compares two runs' draws.bin: the first tick whose draws differ, and which keys (units, commands, systems) drew differently there.</summary>
public static class DrawCompare
{
	/// <summary>Names a draw key (a unit by its recorded name, or a system / command / deferred key by its range).</summary>
	private static string Ctx(ulong k, DrawReader a, DrawReader b)
	{
		if (a.Names.TryGetValue(k, out var value) || b.Names.TryGetValue(k, out value))
		{
			return $"{value}#{k:X}";
		}
		uint num = (uint)(k >> 32);
		uint num2 = (uint)k;
		if (num == 0 && (num2 & 0xFFFF0000u) == 1515192320)
		{
			return $"system OnStartUpdate #{num2 & 0xFFFFu}";
		}
		if (num == 0 && (num2 & 0xFFFF0000u) == 1515257856)
		{
			return $"system OnFinishUpdate #{num2 & 0xFFFFu}";
		}
		if (num == 0 && num2 == 85262336)
		{
			return "physics step";
		}
		if (num == 0 && (num2 & 0xFFFF0000u) == 3235774464u)
		{
			return $"command seq {num2 & 0xFFFFu}";
		}
		return $"ctx {k:X}";
	}

	/// <summary>The first tick whose draw hashes differ, or -1.</summary>
	public static long FirstDiff(string dirA, string dirB)
	{
		using DrawReader drawReader = new DrawReader(dirA);
		using DrawReader drawReader2 = new DrawReader(dirB);
		if (!drawReader.Ok || !drawReader2.Ok)
		{
			return -1L;
		}
		DrawReader.TickRec tickRec = drawReader.Next();
		DrawReader.TickRec tickRec2 = drawReader2.Next();
		while (tickRec != null && tickRec2 != null)
		{
			if (tickRec.Tick < tickRec2.Tick)
			{
				tickRec = drawReader.Next();
				continue;
			}
			if (tickRec2.Tick < tickRec.Tick)
			{
				tickRec2 = drawReader2.Next();
				continue;
			}
			if (tickRec.DrawHash != tickRec2.DrawHash)
			{
				return tickRec.Tick;
			}
			tickRec = drawReader.Next();
			tickRec2 = drawReader2.Next();
		}
		return -1L;
	}

	/// <summary>The report of the first differing tick's draws, key by key (optionally only the <paramref name="focus"/> units).</summary>
	public static string Compare(string dirA, string dirB, string nameA, string nameB, long stateDiv, ICollection<ulong> focus)
	{
		StringBuilder stringBuilder = new StringBuilder();
		DrawReader a = new DrawReader(dirA);
		try
		{
			DrawReader b = new DrawReader(dirB);
			try
			{
				if (!a.Ok || !b.Ok)
				{
					return "  draw trace missing in " + (a.Ok ? nameB : nameA) + "\n";
				}
				DrawReader.TickRec ta = a.Next();
				DrawReader.TickRec tb = b.Next();
				long num = -1L;
				long num2 = -1L;
				long num3 = -1L;
				long num4 = 0L;
				int num5 = 0;
				int num6 = 0;
				long num7 = ((stateDiv >= 0) ? (stateDiv - 90) : (-1));
				long num8 = ((stateDiv >= 0) ? (stateDiv + 10) : (-1));
				Dictionary<ulong, List<string>> dictionary = new Dictionary<ulong, List<string>>();
				if (focus != null)
				{
					foreach (ulong item in focus)
					{
						dictionary[item] = new List<string>();
					}
				}
				StringBuilder stringBuilder2 = new StringBuilder();
				while (ta != null && tb != null)
				{
					if (ta.Tick < tb.Tick)
					{
						ta = a.Next();
						continue;
					}
					if (tb.Tick < ta.Tick)
					{
						tb = b.Next();
						continue;
					}
					long tick = ta.Tick;
					num4++;
					if (num2 < 0 && ta.GridHash != tb.GridHash)
					{
						num2 = tick;
					}
					if (num3 < 0 && ta.ActHash != tb.ActHash)
					{
						num3 = tick;
						Dictionary<(int x, int y), int> ma2 = ta.Act.ToDictionary(((int x, int y, int v) x) => (x: x.x, y: x.y), ((int x, int y, int v) x) => x.v);
						Dictionary<(int x, int y), int> mb2 = tb.Act.ToDictionary(((int x, int y, int v) x) => (x: x.x, y: x.y), ((int x, int y, int v) x) => x.v);
						int value15;
						int value16;
						int value13;
						int value14;
						IEnumerable<string> values = from k in (from k in ma2.Keys.Union(mb2.Keys)
								where (!ma2.TryGetValue(k, out value15) | !mb2.TryGetValue(k, out value16)) || value15 != value16
								select k).Take(12)
							select string.Format("({0},{1}) {2}/{3}", k.x, k.y, ma2.TryGetValue(k, out value13) ? value13.ToString() : "-", mb2.TryGetValue(k, out value14) ? value14.ToString() : "-");
						stringBuilder.AppendLine(string.Format("  noise (activity) layer first differs at tick {0}; cells changed that tick {1}/{2}: {3}", tick, nameA, nameB, string.Join(" ", values)));
					}
					if (ta.DrawHash != tb.DrawHash)
					{
						Dictionary<ulong, (int count, uint hash)> ma = ta.Map;
						Dictionary<ulong, (int count, uint hash)> mb = tb.Map;
						List<ulong> list = ma.Keys.Union(mb.Keys).Where(delegate(ulong k)
						{
							if (!(!ma.TryGetValue(k, out (int, uint) value11) | !mb.TryGetValue(k, out (int, uint) value12)))
							{
								(int, uint) tuple3 = value11;
								(int, uint) tuple4 = value12;
								if (tuple3.Item1 == tuple4.Item1)
								{
									return tuple3.Item2 != tuple4.Item2;
								}
								return true;
							}
							return true;
						}).ToList();
						int value9;
						int value10;
						List<ulong> list2 = (from k in ta.Native.Keys.Union(tb.Native.Keys)
							where (!ta.Native.TryGetValue(k, out value9) | !tb.Native.TryGetValue(k, out value10)) || value9 != value10
							select k).ToList();
						if (num < 0)
						{
							num = tick;
							stringBuilder.AppendLine(string.Format("  random draws first differ at tick {0}{1}: {2} contexts, {3} native", tick, (stateDiv < 0) ? "" : ((tick < stateDiv) ? $" ({stateDiv - tick} ticks BEFORE the state divergence)" : ((tick == stateDiv) ? " (the state divergence tick)" : $" ({tick - stateDiv} ticks after the state divergence)")), list.Count, list2.Count));
							foreach (ulong item2 in list.Take(30))
							{
								(int, uint) value;
								string text = (ma.TryGetValue(item2, out value) ? $"{value.Item1} draws {value.Item2:X8}" : "none");
								(int, uint) value2;
								string text2 = (mb.TryGetValue(item2, out value2) ? $"{value2.Item1} draws {value2.Item2:X8}" : "none");
								stringBuilder.AppendLine("    " + Ctx(item2, a, b) + ": " + nameA + " " + text + ", " + nameB + " " + text2);
							}
							foreach (ulong item3 in list2.Take(10))
							{
								ta.Native.TryGetValue(item3, out var value3);
								tb.Native.TryGetValue(item3, out var value4);
								stringBuilder.AppendLine($"    native {Ctx(item3, a, b)}: {nameA} {value3}, {nameB} {value4}");
							}
							num5++;
						}
						else if (num6 < 6)
						{
							num6++;
							stringBuilder2.AppendLine($"    tick {tick}: {list.Count} contexts differ: " + string.Join(", ", list.Take(6).Select(delegate(ulong k)
							{
								string arg = Ctx(k, a, b);
								int num9;
								if (ma.TryGetValue(k, out (int, uint) value7))
								{
									(num9, _) = value7;
								}
								else
								{
									num9 = 0;
								}
								object arg2 = num9;
								int num10;
								if (mb.TryGetValue(k, out (int, uint) value8))
								{
									(num10, _) = value8;
								}
								else
								{
									num10 = 0;
								}
								return $"{arg} {arg2}/{num10}";
							})));
						}
					}
					if (num7 >= 0 && tick >= num7 && tick <= num8)
					{
						foreach (KeyValuePair<ulong, List<string>> item4 in dictionary)
						{
							(int, uint) value5;
							bool flag = ta.Map.TryGetValue(item4.Key, out value5);
							(int, uint) value6;
							bool flag2 = tb.Map.TryGetValue(item4.Key, out value6);
							if (flag || flag2)
							{
								item4.Value.Add(string.Format("{0}:{1}/{2}{3}", tick, flag ? value5.Item1.ToString() : "-", flag2 ? value6.Item1.ToString() : "-", (flag && flag2 && value5.Item2 == value6.Item2) ? "" : "*"));
							}
						}
					}
					ta = a.Next();
					tb = b.Next();
				}
				if (num < 0)
				{
					stringBuilder.AppendLine($"  random draws agree on all {num4} common ticks");
				}
				if (stringBuilder2.Length > 0)
				{
					stringBuilder.AppendLine("  later ticks with different draws:").Append(stringBuilder2);
				}
				if (num2 >= 0)
				{
					stringBuilder.AppendLine($"  world grid occupancy first differs at tick {num2}");
				}
				else
				{
					stringBuilder.AppendLine("  world grid occupancy agrees on every tick");
				}
				if (num3 < 0)
				{
					stringBuilder.AppendLine("  noise (activity) layer agrees on every tick");
				}
				foreach (KeyValuePair<ulong, List<string>> item5 in dictionary)
				{
					stringBuilder.AppendLine($"  draws of {Ctx(item5.Key, a, b)} ticks {num7}..{num8} ({nameA}/{nameB}, * = different): " + ((item5.Value.Count == 0) ? "none" : string.Join(" ", item5.Value)));
				}
			}
			finally
			{
				if (b != null)
				{
					((IDisposable)b).Dispose();
				}
			}
		}
		finally
		{
			if (a != null)
			{
				((IDisposable)a).Dispose();
			}
		}
		return stringBuilder.ToString();
	}
}
