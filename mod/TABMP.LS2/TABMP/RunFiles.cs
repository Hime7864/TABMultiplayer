using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace TABMP;

/// <summary>
/// Reads a run folder (a recording, a replay or a co-op game: header.txt, hashes.bin, traces.bin, snaps.bin, ...) and
/// compares two of them tick by tick - how a determinism test finds the first tick two runs went apart, and which
/// entities differed then. <see cref="RunWriter"/> writes these files.
/// </summary>
public static class RunFiles
{
	/// <summary>One tick's checksum and its 64 bucket hashes (entities are spread over the buckets by id).</summary>
	public struct HashRow
	{
		public long Tick;

		public ulong Hash;

		public ulong[] Buckets;
	}

	/// <summary>One entity in a snapshot: id, type hash and position (as the float's raw bits, so equality is exact).</summary>
	public struct SnapRow
	{
		public ulong Id;

		public int Type;

		public uint X;

		public uint Y;

		/// <summary>0.25.18: the entity's life (Checksum.NoLife: none, or a snapshot from before).</summary>
		public int Life;
	}

	/// <summary>A snapshot of every shared entity at one tick, with the tick's checksum and global values.</summary>
	public sealed class Snap
	{
		public long Tick;

		public ulong Hash;

		public long[] Globals;

		public SnapRow[] Rows;

		/// <summary>The rows have their lives (a snapshot made by 0.25.18 or later).</summary>
		public bool HasLife;
	}

	public const int Buckets = 64;

	/// <summary>A snapshot is taken every 30 ticks (1 s of game time).</summary>
	public const int SnapEvery = 30;

	/// <summary>The save slot the start state goes through (the game's save folder\TABMP_Rec.zxsav).</summary>
	public const string SaveName = "TABMP_Rec";

	/// <summary>Reads header.txt ("key=value" lines: version, seed, engine, options...) - empty if there is none.</summary>
	public static Dictionary<string, string> ReadHeader(string dir)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		string path = Path.Combine(dir, "header.txt");
		if (!File.Exists(path))
		{
			return dictionary;
		}
		string[] array = File.ReadAllLines(path);
		foreach (string text in array)
		{
			int num = text.IndexOf('=');
			if (num > 0)
			{
				dictionary[text.Substring(0, num).Trim()] = text.Substring(num + 1).Trim();
			}
		}
		return dictionary;
	}

	public static void WriteHeader(string dir, IEnumerable<KeyValuePair<string, string>> kv)
	{
		File.WriteAllLines(Path.Combine(dir, "header.txt"), kv.Select((KeyValuePair<string, string> k) => k.Key + "=" + k.Value));
	}

	public static Dictionary<long, HashRow> ReadHashes(string dir, bool requireComplete = false)
	{
		Dictionary<long, HashRow> dictionary = new Dictionary<long, HashRow>();
		string path = Path.Combine(dir, "hashes.bin");
		if (!File.Exists(path))
		{
			return dictionary;
		}
		using BinaryReader binaryReader = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
		long length = binaryReader.BaseStream.Length;
		// Inspectors may read a live recording. A replay must not certify a partial final row.
		const long num = 8 + 8 + 64 * 8;
		if (requireComplete && length % num != 0) throw new InvalidDataException("Incomplete final checksum in hashes.bin");
		while (binaryReader.BaseStream.Position + num <= length)
		{
			HashRow hashRow = default(HashRow);
			hashRow.Tick = binaryReader.ReadInt64();
			hashRow.Hash = binaryReader.ReadUInt64();
			hashRow.Buckets = new ulong[64];
			HashRow value = hashRow;
			for (int i = 0; i < 64; i++)
			{
				value.Buckets[i] = binaryReader.ReadUInt64();
			}
			dictionary[value.Tick] = value;
		}
		return dictionary;
	}

	public static Dictionary<long, ulong> ReadTraces(string dir)
	{
		Dictionary<long, ulong> dictionary = new Dictionary<long, ulong>();
		string path = Path.Combine(dir, "traces.bin");
		if (!File.Exists(path))
		{
			return dictionary;
		}
		using BinaryReader binaryReader = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
		while (binaryReader.BaseStream.Position + 16 <= binaryReader.BaseStream.Length)
		{
			dictionary[binaryReader.ReadInt64()] = binaryReader.ReadUInt64();
		}
		return dictionary;
	}

	public static byte[] Deflate(byte[] b)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using (DeflateStream deflateStream = new DeflateStream(memoryStream, CompressionLevel.Fastest, leaveOpen: true))
		{
			deflateStream.Write(b, 0, b.Length);
		}
		return memoryStream.ToArray();
	}

	public static byte[] Inflate(byte[] b)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using DeflateStream deflateStream = new DeflateStream(new MemoryStream(b), CompressionMode.Decompress);
		deflateStream.CopyTo(memoryStream);
		return memoryStream.ToArray();
	}

	public static Snap ParseSnap(byte[] raw)
	{
		BinaryReader binaryReader = new BinaryReader(new MemoryStream(raw));
		Snap snap = new Snap
		{
			Tick = binaryReader.ReadInt64(),
			Hash = binaryReader.ReadUInt64()
		};
		snap.Globals = new long[binaryReader.ReadInt32()];
		for (int i = 0; i < snap.Globals.Length; i++)
		{
			snap.Globals[i] = binaryReader.ReadInt64();
		}
		snap.Rows = new SnapRow[binaryReader.ReadInt32()];
		for (int j = 0; j < snap.Rows.Length; j++)
		{
			snap.Rows[j] = new SnapRow
			{
				Id = binaryReader.ReadUInt64(),
				Type = binaryReader.ReadInt32(),
				X = binaryReader.ReadUInt32(),
				Y = binaryReader.ReadUInt32(),
				Life = TABMP.Sim.Checksum.NoLife
			};
		}
		// 0.25.18: the lives follow the rows (Checksum.Serialize)
		Stream stream = binaryReader.BaseStream;
		if (stream.Length - stream.Position >= 4 + 4L * snap.Rows.Length && binaryReader.ReadInt32() == TABMP.Sim.Checksum.LifeMarker)
		{
			snap.HasLife = true;
			for (int k = 0; k < snap.Rows.Length; k++)
			{
				snap.Rows[k].Life = binaryReader.ReadInt32();
			}
		}
		return snap;
	}

	public static Dictionary<long, byte[]> ReadSnaps(string dir)
	{
		Dictionary<long, byte[]> dictionary = new Dictionary<long, byte[]>();
		string path = Path.Combine(dir, "snaps.bin");
		if (!File.Exists(path))
		{
			return dictionary;
		}
		using (BinaryReader binaryReader = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
		{
			while (binaryReader.BaseStream.Position + 12 <= binaryReader.BaseStream.Length)
			{
				long key = binaryReader.ReadInt64();
				int num = binaryReader.ReadInt32();
				if (binaryReader.BaseStream.Position + num > binaryReader.BaseStream.Length)
				{
					break;
				}
				dictionary[key] = binaryReader.ReadBytes(num);
			}
		}
		return dictionary;
	}

	/// <summary>Reads types.txt: the entity type names behind the type hashes in snapshots.</summary>
	public static Dictionary<int, string> ReadTypes(string dir)
	{
		Dictionary<int, string> dictionary = new Dictionary<int, string>();
		string path = Path.Combine(dir, "types.txt");
		if (!File.Exists(path))
		{
			return dictionary;
		}
		string[] array = File.ReadAllLines(path);
		for (int i = 0; i < array.Length; i++)
		{
			string[] array2 = array[i].Split('\t');
			if (array2.Length == 2 && int.TryParse(array2[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var result))
			{
				dictionary[result] = array2[1];
			}
		}
		return dictionary;
	}

	private static float F(uint bits)
	{
		return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
	}

	/// <summary>
	/// Describes how two snapshots of the same tick differ: the globals, then entities only in one of them and entities
	/// in a different place (up to <paramref name="max"/> lines), with a count per kind of difference.
	/// </summary>
	public static string DiffSnaps(Snap a, Snap b, Dictionary<int, string> types, string nameA, string nameB, int max = 40, string[] globalNames = null)
	{
		StringBuilder stringBuilder = new StringBuilder();
		stringBuilder.AppendLine($"Snapshot at tick {a.Tick}: {nameA} {a.Rows.Length} entities (hash {a.Hash:X16}), {nameB} {b.Rows.Length} entities (hash {b.Hash:X16})");
		string text = string.Join(",", a.Globals);
		string text2 = string.Join(",", b.Globals);
		if (text == text2)
		{
			stringBuilder.AppendLine((a.Globals.Length > 12) ? $"  globals equal ({a.Globals.Length} values)" : ("  globals (next id, resources) equal: " + text));
		}
		else
		{
			List<string> list = new List<string>();
			for (int i = 0; i < Math.Max(a.Globals.Length, b.Globals.Length); i++)
			{
				long num = ((i < a.Globals.Length) ? a.Globals[i] : long.MinValue);
				long num2 = ((i < b.Globals.Length) ? b.Globals[i] : long.MinValue);
				if (num != num2)
				{
					list.Add(string.Format("{0}: {1} {2}, {3} {4}", (globalNames != null && i < globalNames.Length) ? globalNames[i] : ("#" + i), nameA, num, nameB, num2));
				}
			}
			stringBuilder.AppendLine("  globals differ: " + string.Join("; ", list));
		}
		Dictionary<string, int> counts = new Dictionary<string, int>();
		int num3 = 0;
		Dictionary<ulong, SnapRow> dictionary = new Dictionary<ulong, SnapRow>();
		Dictionary<ulong, SnapRow> dictionary2 = new Dictionary<ulong, SnapRow>();
		Index(a.Rows, dictionary, nameA);
		Index(b.Rows, dictionary2, nameB);
		SnapRow[] rows = a.Rows;
		for (int j = 0; j < rows.Length; j++)
		{
			SnapRow snapRow = rows[j];
			if (!dictionary2.TryGetValue(snapRow.Id, out var value))
			{
				C("only in " + nameA + ": " + T(snapRow.Type));
				if (num3++ < max)
				{
					stringBuilder.AppendLine($"  only in {nameA}: {snapRow.Id:X16} {T(snapRow.Type)} ({F(snapRow.X):0.###}, {F(snapRow.Y):0.###})");
				}
			}
			else if (value.X != snapRow.X || value.Y != snapRow.Y || value.Type != snapRow.Type)
			{
				C("position differs: " + T(snapRow.Type));
				if (num3++ < max)
				{
					double num4 = F(value.X) - F(snapRow.X);
					double num5 = F(value.Y) - F(snapRow.Y);
					stringBuilder.AppendLine($"  differs: {snapRow.Id:X16} {T(snapRow.Type)} {nameA} ({F(snapRow.X):0.###}, {F(snapRow.Y):0.###}) {nameB} ({F(value.X):0.###}, {F(value.Y):0.###}) dist {Math.Sqrt(num4 * num4 + num5 * num5):0.####}");
				}
			}
			else if (a.HasLife && b.HasLife && value.Life != snapRow.Life)
			{
				C("life differs: " + T(snapRow.Type));
				if (num3++ < max)
				{
					stringBuilder.AppendLine($"  life differs: {snapRow.Id:X16} {T(snapRow.Type)} at ({F(snapRow.X):0.###}, {F(snapRow.Y):0.###}) {nameA} {TABMP.Sim.Checksum.LifeText(snapRow.Life)} {nameB} {TABMP.Sim.Checksum.LifeText(value.Life)}");
				}
			}
		}
		rows = b.Rows;
		for (int j = 0; j < rows.Length; j++)
		{
			SnapRow snapRow2 = rows[j];
			if (!dictionary.ContainsKey(snapRow2.Id))
			{
				C("only in " + nameB + ": " + T(snapRow2.Type));
				if (num3++ < max)
				{
					stringBuilder.AppendLine($"  only in {nameB}: {snapRow2.Id:X16} {T(snapRow2.Type)} ({F(snapRow2.X):0.###}, {F(snapRow2.Y):0.###})");
				}
			}
		}
		stringBuilder.AppendLine((counts.Count == 0) ? "  no entity differences (only globals or state other than position and life differ)" : ("  summary: " + string.Join("; ", from k in counts
			orderby k.Value descending
			select k.Key + " x" + k.Value)));
		return stringBuilder.ToString();
		void C(string k)
		{
			counts.TryGetValue(k, out var value2);
			counts[k] = value2 + 1;
		}
		// Keeps the first row per id; a repeated id is itself a divergence, so it is reported.
		void Index(SnapRow[] src, Dictionary<ulong, SnapRow> into, string name)
		{
			foreach (SnapRow r in src)
			{
				if (into.ContainsKey(r.Id))
				{
					C("duplicate id in " + name + ": " + T(r.Type));
					if (num3++ < max)
					{
						stringBuilder.AppendLine($"  duplicate in {name}: {r.Id:X16} {T(r.Type)} ({F(r.X):0.###}, {F(r.Y):0.###})");
					}
				}
				else
				{
					into[r.Id] = r;
				}
			}
		}
		string T(int h)
		{
			if (types == null || !types.TryGetValue(h, out var value3))
			{
				return h.ToString("X8");
			}
			return value3;
		}
	}

	/// <summary>
	/// Compares two runs: the first tick their checksums differ (and the buckets that differ there), the first differing
	/// trace hash, the globals at that tick, the next two snapshots' differences and, if both have them, the detailed
	/// traces (<see cref="DetailCompare"/>).
	/// </summary>
	/// <param name="firstDiff">The first tick the checksums differ, or -1 if they agree on every common tick.</param>
	/// <param name="common">How many ticks both runs have.</param>
	public static string Compare(string dirA, string dirB, out long firstDiff, out long common)
	{
		string fileName = Path.GetFileName(dirA.TrimEnd('\\', '/'));
		string fileName2 = Path.GetFileName(dirB.TrimEnd('\\', '/'));
		Dictionary<long, HashRow> ha = ReadHashes(dirA);
		Dictionary<long, HashRow> hb = ReadHashes(dirB);
		StringBuilder stringBuilder = new StringBuilder();
		stringBuilder.AppendLine($"Compare {fileName} ({ha.Count} ticks) with {fileName2} ({hb.Count} ticks)");
		List<long> list = (from t in ha.Keys.Where(hb.ContainsKey)
			orderby t
			select t).ToList();
		common = list.Count;
		long fd = -1L;
		foreach (long item in list)
		{
			if (ha[item].Hash != hb[item].Hash)
			{
				fd = item;
				break;
			}
		}
		firstDiff = fd;
		Dictionary<long, ulong> dictionary = ReadTraces(dirA);
		Dictionary<long, ulong> dictionary2 = ReadTraces(dirB);
		long num = -1L;
		foreach (long item2 in from x in dictionary.Keys.Where(dictionary2.ContainsKey)
			orderby x
			select x)
		{
			if (dictionary[item2] != dictionary2[item2])
			{
				num = item2;
				break;
			}
		}
		if (num >= 0)
		{
			stringBuilder.AppendLine($"Trace hashes (positions, angles, animation, random draws) first differ at tick {num}");
		}
		else if (dictionary.Count > 0 && dictionary2.Count > 0)
		{
			stringBuilder.AppendLine("Trace hashes agree on every common tick");
		}
		if (firstDiff < 0)
		{
			stringBuilder.AppendLine((common == 0L) ? "No common ticks." : $"MATCH: the state checksums agree on all {common} common ticks ({list.First()}..{list.Last()}).");
			return stringBuilder.ToString();
		}
		List<int> values = (from i in Enumerable.Range(0, 64)
			where ha[fd].Buckets[i] != hb[fd].Buckets[i]
			select i).ToList();
		stringBuilder.AppendLine(string.Format("DIVERGED: first differing tick {0} (agreed on {1} ticks before it). Differing id buckets: {2} (globals only if none)", fd, list.Count((long t) => t < fd), string.Join(",", values)));
		Dictionary<long, long[]> dictionary3 = RunWriter.ReadGlobals(dirA);
		Dictionary<long, long[]> dictionary4 = RunWriter.ReadGlobals(dirB);
		string[] names = null;
		if (ReadHeader(dirA).TryGetValue("globals", out var value) || ReadHeader(dirB).TryGetValue("globals", out value))
		{
			names = value.Split(',');
		}
		if (dictionary3.TryGetValue(fd, out var value2) && dictionary4.TryGetValue(fd, out var value3))
		{
			stringBuilder.AppendLine("  at that tick: " + RunWriter.DiffGlobals(value2, value3, names, fileName, fileName2));
		}
		long num2 = (from t in dictionary3.Keys.Where(dictionary4.ContainsKey)
			where t > fd
			orderby t
			where ha.ContainsKey(t) && hb.ContainsKey(t) && ha[t].Hash == hb[t].Hash
			select t).DefaultIfEmpty(-1L).First();
		if (num2 > 0)
		{
			stringBuilder.AppendLine($"  (the checksums agree again from tick {num2}: a transient difference)");
		}
		Dictionary<long, byte[]> dictionary5 = ReadSnaps(dirA);
		Dictionary<long, byte[]> dictionary6 = ReadSnaps(dirB);
		Dictionary<int, string> dictionary7 = ReadTypes(dirA);
		foreach (KeyValuePair<int, string> item3 in ReadTypes(dirB))
		{
			dictionary7[item3.Key] = item3.Value;
		}
		int num3 = 0;
		string[] globalNames = null;
		if (ReadHeader(dirA).TryGetValue("globals", out var value4) || ReadHeader(dirB).TryGetValue("globals", out value4))
		{
			globalNames = value4.Split(',');
		}
		foreach (long item4 in from t in dictionary5.Keys.Where(dictionary6.ContainsKey)
			where t >= fd
			orderby t
			select t)
		{
			stringBuilder.Append(DiffSnaps(ParseSnap(Inflate(dictionary5[item4])), ParseSnap(Inflate(dictionary6[item4])), dictionary7, fileName, fileName2, 40, globalNames));
			if (++num3 >= 2)
			{
				break;
			}
		}
		if (num3 == 0)
		{
			stringBuilder.AppendLine("(no snapshot at or after the divergence in both runs)");
		}
		if (File.Exists(Path.Combine(dirA, "tracedetail.bin")) && File.Exists(Path.Combine(dirB, "tracedetail.bin")))
		{
			stringBuilder.Append(DetailCompare.Compare(dirA, dirB, fileName, fileName2));
		}
		return stringBuilder.ToString();
	}
}
