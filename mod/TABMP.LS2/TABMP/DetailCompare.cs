using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace TABMP;

/// <summary>
/// The deep part of comparing two runs (see <see cref="RunFiles.Compare"/>), for runs made with the trace options
/// (--verbose, --fields). It finds the first tick and the first thing that differs: entity fields (fields.bin), random
/// draws per call site and per entity (tracedetail.bin), the zombie noise grid (activity) and the world grid.
/// This is the tool the determinism fixes were found with.
/// </summary>
public static class DetailCompare
{
	/// <summary>
	/// One tick of tracedetail.bin: the trace hash, then per traced key (an entity, a system or a deferred action, see
	/// <see cref="Ctx"/>) the hash and count of its random draws, its draws from the engine's own (native) randoms with
	/// their call site, and the hash of its position/angle/animation state.
	/// </summary>
	private sealed class TT
	{
		public long Tick;

		public ulong Hash;

		public Dictionary<ulong, (ulong h, int n)> Draws = new Dictionary<ulong, (ulong, int)>();

		public Dictionary<ulong, (int n, string site)> Native = new Dictionary<ulong, (int, string)>();

		public Dictionary<ulong, ulong> States = new Dictionary<ulong, ulong>();

		public Dictionary<ulong, string> Sites = new Dictionary<ulong, string>();
	}

	/// <summary>
	/// Reads fields.bin tick by tick and keeps every entity's current field values (the file only holds what changed):
	/// record 1 defines a field layout (type and field names), record 2 is a tick with the changed fields per entity.
	/// </summary>
	private sealed class FieldState
	{
		public readonly Dictionary<int, (string type, string[] names)> Layouts = new Dictionary<int, (string, string[])>();

		public readonly Dictionary<ulong, (int layout, ulong[] v)> Ents = new Dictionary<ulong, (int, ulong[])>();

		/// <summary>The entities whose fields changed in the current tick.</summary>
		public HashSet<ulong> Touched = new HashSet<ulong>();

		public long Tick = -1L;

		private BinaryReader _r;

		public bool Ok => _r != null;

		public FieldState(string dir)
		{
			string path = Path.Combine(dir, "fields.bin");
			if (File.Exists(path))
			{
				_r = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
			}
		}

		/// <summary>Reads up to the next tick record; false at the end of the file.</summary>
		public bool Next()
		{
			if (_r == null)
			{
				return false;
			}
			Touched = new HashSet<ulong>();
			try
			{
				while (_r.BaseStream.Position < _r.BaseStream.Length)
				{
					int key;
					string item;
					string[] array;
					switch (_r.ReadByte())
					{
					case 1:
					{
						key = _r.ReadInt32();
						item = _r.ReadString();
						int num8 = _r.ReadInt32();
						array = new string[num8];
						for (int k = 0; k < num8; k++)
						{
							array[k] = _r.ReadString();
						}
						break;
					}
					case 2:
					{
						Tick = _r.ReadInt64();
						int num = _r.ReadInt32();
						for (int i = 0; i < num; i++)
						{
							ulong num2 = _r.ReadUInt64();
							int num3 = _r.ReadInt32();
							int num4 = _r.ReadInt32();
							(string, string[]) value;
							int num5 = (Layouts.TryGetValue(num3, out value) ? value.Item2.Length : 0);
							if (!Ents.TryGetValue(num2, out (int, ulong[]) value2) || value2.Item1 != num3 || value2.Item2.Length != num5)
							{
								value2 = (num3, new ulong[num5]);
							}
							for (int j = 0; j < num4; j++)
							{
								int num6 = _r.ReadInt32();
								ulong num7 = _r.ReadUInt64();
								if (num6 < value2.Item2.Length)
								{
									value2.Item2[num6] = num7;
								}
							}
							Ents[num2] = value2;
							Touched.Add(num2);
						}
						return true;
					}
					default:
						return false;
					}
					Layouts[key] = (item, array);
				}
			}
			catch (EndOfStreamException)
			{
			}
			return false;
		}

		public string TypeOf(ulong id)
		{
			if (!Ents.TryGetValue(id, out (int, ulong[]) value) || !Layouts.TryGetValue(value.Item1, out (string, string[]) value2))
			{
				return null;
			}
			return value2.Item1.Split('|')[0];
		}

		public void Dispose()
		{
			try
			{
				_r?.Dispose();
			}
			catch
			{
			}
		}
	}

	private static Dictionary<long, ulong> ReadPairs(string p)
	{
		Dictionary<long, ulong> dictionary = new Dictionary<long, ulong>();
		if (!File.Exists(p))
		{
			return dictionary;
		}
		using BinaryReader binaryReader = new BinaryReader(new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
		while (binaryReader.BaseStream.Position + 16 <= binaryReader.BaseStream.Length)
		{
			dictionary[binaryReader.ReadInt64()] = binaryReader.ReadUInt64();
		}
		return dictionary;
	}

	private static IEnumerable<TT> ReadDetail(string dir)
	{
		string path = Path.Combine(dir, "tracedetail.bin");
		if (!File.Exists(path))
		{
			yield break;
		}
		using BinaryReader r = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
		while (r.BaseStream.Position + 12 <= r.BaseStream.Length)
		{
			r.ReadInt64();
			int num = r.ReadInt32();
			if (r.BaseStream.Position + num > r.BaseStream.Length)
			{
				yield break;
			}
			BinaryReader binaryReader = new BinaryReader(new MemoryStream(r.ReadBytes(num)));
			TT tT = new TT
			{
				Tick = binaryReader.ReadInt64(),
				Hash = binaryReader.ReadUInt64()
			};
			int num2 = binaryReader.ReadInt32();
			for (int i = 0; i < num2; i++)
			{
				ulong key = binaryReader.ReadUInt64();
				ulong item = binaryReader.ReadUInt64();
				tT.Draws[key] = (item, binaryReader.ReadInt32());
			}
			num2 = binaryReader.ReadInt32();
			for (int j = 0; j < num2; j++)
			{
				ulong key2 = binaryReader.ReadUInt64();
				int item2 = binaryReader.ReadInt32();
				tT.Native[key2] = (item2, binaryReader.ReadString());
			}
			num2 = binaryReader.ReadInt32();
			for (int k = 0; k < num2; k++)
			{
				tT.States[binaryReader.ReadUInt64()] = binaryReader.ReadUInt64();
			}
			if (binaryReader.BaseStream.Position < binaryReader.BaseStream.Length)
			{
				num2 = binaryReader.ReadInt32();
				for (int l = 0; l < num2; l++)
				{
					ulong key3 = binaryReader.ReadUInt64();
					tT.Sites[key3] = binaryReader.ReadString();
				}
			}
			yield return tT;
		}
	}

	/// <summary>Reads the zombie noise grid dumps (the game's LayerActivity: noise that attracts zombies).</summary>
	private static IEnumerable<(long tick, List<(int x, int y, int v)> cells)> ReadActivity(string dir)
	{
		string path = Path.Combine(dir, "activity.bin");
		if (!File.Exists(path))
		{
			yield break;
		}
		using BinaryReader r = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
		while (r.BaseStream.Position + 12 <= r.BaseStream.Length)
		{
			long item = r.ReadInt64();
			int num = r.ReadInt32();
			if (r.BaseStream.Position + 8L * (long)num <= r.BaseStream.Length)
			{
				List<(int, int, int)> list = new List<(int, int, int)>(num);
				for (int i = 0; i < num; i++)
				{
					list.Add((r.ReadUInt16(), r.ReadUInt16(), r.ReadInt32()));
				}
				yield return (tick: item, cells: list);
				continue;
			}
			yield break;
		}
	}

	private static string CompareActivity(string dirA, string dirB, string nameA, string nameB)
	{
		Dictionary<(int, int), int> ga = new Dictionary<(int, int), int>();
		Dictionary<(int, int), int> gb = new Dictionary<(int, int), int>();
		using (IEnumerator<(long, List<(int, int, int)>)> enumerator = ReadActivity(dirA).GetEnumerator())
		{
			using IEnumerator<(long, List<(int, int, int)>)> enumerator2 = ReadActivity(dirB).GetEnumerator();
			bool flag = enumerator.MoveNext();
			bool flag2 = enumerator2.MoveNext();
			if (!flag || !flag2)
			{
				return "";
			}
			bool flag3 = false;
			bool flag4 = false;
			while (flag && flag2)
			{
				long num = Math.Min(enumerator.Current.Item1, enumerator2.Current.Item1);
				if (enumerator.Current.Item1 == num)
				{
					foreach (var item in enumerator.Current.Item2)
					{
						ga[(item.Item1, item.Item2)] = item.Item3;
					}
					flag3 = true;
					flag = enumerator.MoveNext();
				}
				if (enumerator2.Current.Item1 == num)
				{
					foreach (var item2 in enumerator2.Current.Item2)
					{
						gb[(item2.Item1, item2.Item2)] = item2.Item3;
					}
					flag4 = true;
					flag2 = enumerator2.MoveNext();
				}
				if (!flag3 || !flag4)
				{
					continue;
				}
				int value3;
				int value4;
				List<(int, int)> list = (from k in ga.Keys.Union(gb.Keys)
					where (ga.TryGetValue(k, out value3) ? value3 : 0) != (gb.TryGetValue(k, out value4) ? value4 : 0)
					select k).Take(8).ToList();
				int value;
				int value2;
				if (list.Count > 0)
				{
					return $"ZOMBIE NOISE GRID (LayerActivity) first differs at tick {num}: " + string.Join(", ", list.Select(((int, int) k) => $"cell ({k.Item1 * 4},{k.Item2 * 4}) {nameA} {(ga.TryGetValue(k, out value) ? value : 0)} {nameB} {(gb.TryGetValue(k, out value2) ? value2 : 0)}")) + "\n";
				}
			}
		}
		return "Zombie noise grid (LayerActivity) agrees on every dumped tick\n";
	}

	/// <summary>Advances the field reader that is behind until both are at the same tick; false if one runs out.</summary>
	private static bool Align(FieldState fa, FieldState fb)
	{
		while (fa.Tick != fb.Tick)
		{
			if (fa.Tick < fb.Tick)
			{
				if (!fa.Next())
				{
					return false;
				}
			}
			else if (!fb.Next())
			{
				return false;
			}
		}
		return true;
	}

	/// <summary>
	/// Names a trace key for the report. Keys are entity ids, or made from fixed bases: a system's update start/finish,
	/// a command, or a deferred action (top bits 3567).
	/// </summary>
	private static string Ctx(ulong k, FieldState names)
	{
		string text = names?.TypeOf(k);
		if (text != null)
		{
			return string.Format("{0}#{1:X}", text.Replace("ZX.Entities.", ""), k);
		}
		if (k >= 1515192320 && k < 1515257856)
		{
			return $"system {k - 1515192320} OnStartUpdate";
		}
		if (k >= 1515257856 && k < 1515323392)
		{
			return $"system {k - 1515257856} OnFinishUpdate";
		}
		if (k >= 3235774464u && k < 3235840000u)
		{
			return $"command #{k - 3235774464u}";
		}
		if (k >> 40 == 3567)
		{
			return $"deferred action {k & 0xFFFFFFFFFFuL:X}";
		}
		if (k >= 10122240 && k < 10126336)
		{
			return "pathfinding";
		}
		if (k == 85262336)
		{
			return "physics step";
		}
		if (k == 3890675712u)
		{
			return "EventOnUpdate";
		}
		if (k >= 199688192 && k < 199753728)
		{
			return "between-ticks event";
		}
		return $"ctx {k:X}";
	}

	/// <summary>
	/// The detailed comparison, in order: the first differing entity fields (and how the difference spread), the noise
	/// grid, the world grid, then the first tick whose trace differs - which random draws, native draws and entity states
	/// went apart there.
	/// </summary>
	public static string Compare(string dirA, string dirB, string nameA, string nameB)
	{
		StringBuilder stringBuilder = new StringBuilder();
		FieldState fieldState = new FieldState(dirA);
		FieldState fieldState2 = new FieldState(dirB);
		long num = -1L;
		HashSet<(ulong, int)> hashSet = new HashSet<(ulong, int)>();
		bool flag = true;
		if (fieldState.Ok && fieldState2.Ok)
		{
			while (fieldState.Next() && fieldState2.Next())
			{
				if (!Align(fieldState, fieldState2))
				{
					stringBuilder.AppendLine($"(field dumps have no tick in common after tick {Math.Min(fieldState.Tick, fieldState2.Tick)})");
					break;
				}
				HashSet<ulong> hashSet2 = new HashSet<ulong>(fieldState.Touched);
				hashSet2.UnionWith(fieldState2.Touched);
				List<string> list = new List<string>();
				Dictionary<string, int> dictionary = new Dictionary<string, int>();
				foreach (ulong item3 in hashSet2.OrderBy((ulong x) => x))
				{
					(int, ulong[]) value;
					bool flag2 = fieldState.Ents.TryGetValue(item3, out value);
					(int, ulong[]) value2;
					bool flag3 = fieldState2.Ents.TryGetValue(item3, out value2);
					if (!flag2 || !flag3)
					{
						list.Add($"  {fieldState.TypeOf(item3) ?? fieldState2.TypeOf(item3)}#{item3:X} only in {(flag2 ? nameA : nameB)}");
						continue;
					}
					if (value.Item1 != value2.Item1 && fieldState.Layouts[value.Item1].type != fieldState2.Layouts[value2.Item1].type)
					{
						list.Add($"  #{item3:X}: different component layout");
						continue;
					}
					string[] item = fieldState.Layouts[value.Item1].names;
					List<string> list2 = new List<string>();
					for (int i = 0; i < Math.Min(value.Item2.Length, value2.Item2.Length); i++)
					{
						if (value.Item2[i] != value2.Item2[i])
						{
							if (flag)
							{
								hashSet.Add((item3, i));
							}
							else if (!hashSet.Contains((item3, i)))
							{
								list2.Add(item[i]);
								dictionary.TryGetValue(item[i], out var value3);
								dictionary[item[i]] = value3 + 1;
							}
						}
					}
					if (list2.Count > 0)
					{
						list.Add(string.Format("  {0}#{1:X}: {2}{3}", fieldState.TypeOf(item3)?.Replace("ZX.Entities.", ""), item3, string.Join(", ", list2.Take(10)), (list2.Count > 10) ? $" (+{list2.Count - 10})" : ""));
					}
				}
				if (flag)
				{
					flag = false;
					if (hashSet.Count > 0)
					{
						stringBuilder.AppendLine($"(ignoring {hashSet.Count} field(s) that already differ on the first tick: identity-like references)");
					}
					if (list.Count == 0)
					{
						continue;
					}
				}
				if (list.Count <= 0)
				{
					continue;
				}
				num = fieldState.Tick;
				stringBuilder.AppendLine($"FIELDS first differ at tick {fieldState.Tick}, on {list.Count} entities:");
				foreach (string item4 in list.Take(30))
				{
					stringBuilder.AppendLine(item4);
				}
				if (list.Count > 30)
				{
					stringBuilder.AppendLine($"  ... and {list.Count - 30} more");
				}
				stringBuilder.AppendLine("  fields most often different: " + string.Join("; ", from k in dictionary.OrderByDescending((KeyValuePair<string, int> k) => k.Value).Take(12)
					select k.Key + " x" + k.Value));
				HashSet<(ulong, int)> hashSet3 = new HashSet<(ulong, int)>(hashSet);
				int num2 = 0;
				long num3 = fieldState.Tick + 300;
				stringBuilder.AppendLine("  spread (each entity field the first time it differs, raw values):");
				while (Align(fieldState, fieldState2) && fieldState.Tick <= num3)
				{
					foreach (ulong item5 in from x in fieldState.Touched.Union(fieldState2.Touched)
						orderby x
						select x)
					{
						if (!fieldState.Ents.TryGetValue(item5, out (int, ulong[]) value4) || !fieldState2.Ents.TryGetValue(item5, out (int, ulong[]) value5) || value4.Item1 != value5.Item1)
						{
							continue;
						}
						string[] item2 = fieldState.Layouts[value4.Item1].names;
						for (int j = 0; j < Math.Min(value4.Item2.Length, value5.Item2.Length); j++)
						{
							if (num2 >= 40)
							{
								break;
							}
							if (value4.Item2[j] != value5.Item2[j] && hashSet3.Add((item5, j)))
							{
								num2++;
								stringBuilder.AppendLine(string.Format("    tick {0} {1}#{2:X} {3}: {4} {5:X} {6} {7:X}", fieldState.Tick, fieldState.TypeOf(item5)?.Replace("ZX.Entities.", ""), item5, item2[j], nameA, value4.Item2[j], nameB, value5.Item2[j]));
							}
						}
					}
					if (num2 >= 40 || !fieldState.Next() || !fieldState2.Next())
					{
						break;
					}
				}
				break;
			}
			if (num < 0)
			{
				stringBuilder.AppendLine($"Fields agree on every dumped tick (up to {Math.Min(fieldState.Tick, fieldState2.Tick)})");
			}
		}
		else
		{
			stringBuilder.AppendLine("(no field dump in one of the runs: only --fields runs have one)");
		}
		stringBuilder.Append(CompareActivity(dirA, dirB, nameA, nameB));
		Dictionary<long, ulong> ga = ReadPairs(Path.Combine(dirA, "gridhashes.bin"));
		Dictionary<long, ulong> gb = ReadPairs(Path.Combine(dirB, "gridhashes.bin"));
		if (ga.Count > 0 && gb.Count > 0)
		{
			long num4 = (from t in ga.Keys.Where(gb.ContainsKey)
				orderby t
				where ga[t] != gb[t]
				select t).DefaultIfEmpty(-1L).First();
			stringBuilder.AppendLine((num4 < 0) ? "World grid hashes agree on every dumped tick" : $"WORLD GRID first differs after tick {num4}");
		}
		Dictionary<string, string> dictionary2 = RunFiles.ReadHeader(dirA);
		Dictionary<string, string> dictionary3 = RunFiles.ReadHeader(dirB);
		if (dictionary2.TryGetValue("gridhash_loaded", out var value6) && dictionary3.TryGetValue("gridhash_loaded", out var value7))
		{
			stringBuilder.AppendLine((value6 == value7) ? ("World grid after loading: the same (" + value6 + ")") : ("WORLD GRID AFTER LOADING DIFFERS: " + nameA + " " + value6 + ", " + nameB + " " + value7 + ((!dictionary2.TryGetValue("gridhash", out var value8) || !dictionary3.TryGetValue("gridhash", out var value9)) ? "" : ((value8 == value9) ? " (equal after the grid fix)" : " (still different after the grid fix step)"))));
		}
		long num5 = -1L;
		using (IEnumerator<TT> enumerator3 = ReadDetail(dirA).GetEnumerator())
		{
			using IEnumerator<TT> enumerator4 = ReadDetail(dirB).GetEnumerator();
			bool flag4 = enumerator3.MoveNext();
			bool flag5 = enumerator4.MoveNext();
			while (flag4 && flag5)
			{
				if (enumerator3.Current.Tick < enumerator4.Current.Tick)
				{
					flag4 = enumerator3.MoveNext();
					continue;
				}
				if (enumerator4.Current.Tick < enumerator3.Current.Tick)
				{
					flag5 = enumerator4.MoveNext();
					continue;
				}
				TT current4 = enumerator3.Current;
				TT current5 = enumerator4.Current;
				flag4 = enumerator3.MoveNext();
				flag5 = enumerator4.MoveNext();
				if (current4.Hash == current5.Hash)
				{
					continue;
				}
				num5 = current4.Tick;
				stringBuilder.AppendLine($"TRACE first differs at tick {current4.Tick}:");
				int num6 = 0;
				foreach (ulong item6 in from x in current4.Draws.Keys.Union(current5.Draws.Keys)
					orderby x
					select x)
				{
					current4.Draws.TryGetValue(item6, out (ulong, int) value10);
					current5.Draws.TryGetValue(item6, out (ulong, int) value11);
					if (value10.Item1 != value11.Item1 && num6++ < 25)
					{
						stringBuilder.AppendLine(string.Format("  random draws differ for {0}: {1} {2}, {3} {4}{5}", Ctx(item6, fieldState), nameA, value10.Item2, nameB, value11.Item2, (value10.Item2 == value11.Item2) ? " (same count, different values)" : ""));
						if (current4.Sites.TryGetValue(item6, out var value12))
						{
							stringBuilder.AppendLine("      " + nameA + " drew from: " + value12);
						}
						if (current5.Sites.TryGetValue(item6, out var value13))
						{
							stringBuilder.AppendLine("      " + nameB + " drew from: " + value13);
						}
					}
				}
				if (num6 > 25)
				{
					stringBuilder.AppendLine($"  ... {num6} contexts in all");
				}
				foreach (ulong item7 in from x in current4.Native.Keys.Union(current5.Native.Keys)
					orderby x
					select x)
				{
					current4.Native.TryGetValue(item7, out (int, string) value14);
					current5.Native.TryGetValue(item7, out (int, string) value15);
					if (value14.Item1 != value15.Item1)
					{
						stringBuilder.AppendLine($"  draws on a generator the sim created differ for {Ctx(item7, fieldState)}: {value14.Item1} vs {value15.Item1}\n      {nameA}: {value14.Item2}\n      {nameB}: {value15.Item2}");
					}
				}
				num6 = 0;
				foreach (ulong item8 in from x in current4.States.Keys.Union(current5.States.Keys)
					orderby x
					select x)
				{
					ulong value16;
					bool flag6 = current4.States.TryGetValue(item8, out value16);
					ulong value17;
					bool flag7 = current5.States.TryGetValue(item8, out value17);
					if ((!(flag6 && flag7) || value16 != value17) && num6++ < 25)
					{
						stringBuilder.AppendLine("  position/angle/animation differs for " + Ctx(item8, fieldState) + (flag6 ? "" : (" (not in " + nameA + ")")) + (flag7 ? "" : (" (not in " + nameB + ")")));
					}
				}
				break;
			}
		}
		if (num5 < 0)
		{
			stringBuilder.AppendLine("Trace detail agrees on every dumped tick (or there is none)");
		}
		fieldState.Dispose();
		fieldState2.Dispose();
		return stringBuilder.ToString();
	}
}
