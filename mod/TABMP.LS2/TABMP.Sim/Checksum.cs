using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// The per-tick state checksum the players compare to detect a desync. It hashes (FNV-1a, 64-bit) every shared unit's
/// id, type, exact position (the float's bits) and life, in id order, plus the "globals": the next sim id and the
/// colony's public numbers (ZXLevelState properties: resources, production, counters). The colony's private fields and
/// the zombie noise grid are recorded with each snapshot for the desync report but not hashed.
/// The last 12 snapshots are kept, so a late-arriving checksum can still be compared and reported.
/// <para>0.25.18: life is hashed (<see cref="HashLife"/>). Before, damage that differed between two PCs was only found
/// when it moved or killed something: the unit then died on one PC first, and the repair moved it to its death on the
/// other.</para>
/// </summary>
public static class Checksum
{
	/// <summary>One entity in a snapshot: id, type hash, position bits and life (<see cref="NoLife"/>: it has none).</summary>
	public struct Row
	{
		public ulong Id;

		public int Type;

		public uint X;

		public uint Y;

		public int Life;
	}

	/// <summary>A row's life when the entity has no life component, or life isn't read (<see cref="HashLife"/> off).</summary>
	public const int NoLife = int.MinValue;

	/// <summary>Follows a snapshot's rows in its bytes (<see cref="Serialize"/>) when their lives do: "LIFE". A reader
	/// from before 0.25.18 stops at the rows; a snapshot from before has no such section (its lives read <see cref="NoLife"/>).</summary>
	public const int LifeMarker = 0x4546494C;

	/// <summary>
	/// 0.25.18: every shared unit's life is in the checksum. A game rule of the session: the host's start state header
	/// says so (checksumlife=1) and every player follows it; off while replaying a recording made before, whose
	/// checksums have no life in them.
	/// </summary>
	public static bool HashLife = true;

	private static Func<DXEntity, int> _lifeOf;

	private static bool _lifeFailed;

	/// <summary>This fill's life reader (null: life isn't read), for the worker threads' chunks.</summary>
	private static Func<DXEntity, int> _fillLife;

	/// <summary>The checksum's life reader: <see cref="LifeAccessor"/> while life is hashed, else null.</summary>
	private static Func<DXEntity, int> LifeReader()
	{
		return HashLife ? LifeAccessor() : null;
	}

	/// <summary>
	/// Reads a unit's life (<see cref="NoLife"/> without a life component): ZXEntity's cached CLife (its one
	/// parameterless method that returns a CLife - found by its signature, the same on every game build) and CLife.Life.
	/// Null when the reader couldn't be made (logged once: this PC then hashes no life, and desyncs with one that does).
	/// </summary>
	public static Func<DXEntity, int> LifeAccessor()
	{
		if (_lifeFailed)
		{
			return null;
		}
		if (_lifeOf != null)
		{
			return _lifeOf;
		}
		try
		{
			Type zx = Hud.ZXEntityType;
			Type lifeType = G.T("ZX.Components.CLife");
			MethodInfo get = zx.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.ReturnType == lifeType && m.GetParameters().Length == 0) ?? throw new MissingMethodException("ZXEntity has no CLife getter");
			PropertyInfo life = lifeType.GetProperty("Life", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) ?? throw new MissingMemberException("CLife.Life");
			ParameterExpression e = Expression.Parameter(typeof(DXEntity), "e");
			ParameterExpression c = Expression.Variable(lifeType, "c");
			Expression body = Expression.Block(new ParameterExpression[1] { c }, Expression.Assign(c, Expression.Call(Expression.Convert(e, zx), get)), Expression.Condition(Expression.Equal(c, Expression.Constant(null, lifeType)), Expression.Constant(NoLife), Expression.Property(c, life)));
			_lifeOf = Expression.Lambda<Func<DXEntity, int>>(body, e).Compile();
			Log.Info("Checksum: units' life is read from ZXEntity's CLife" + (HashLife ? " and hashed" : ""));
		}
		catch (Exception ex)
		{
			_lifeFailed = true;
			Log.Error("Checksum: life can't be read on this game build - it is not hashed here (a desync with a PC that hashes it)", ex);
		}
		return _lifeOf;
	}

	/// <summary>One tick's checksum, its entity rows and its globals.</summary>
	public sealed class Snapshot
	{
		public long Tick;

		public ulong Hash;

		/// <summary>The rows, in a buffer that may be longer than <see cref="Count"/> (buffers are reused).</summary>
		public Row[] Buf;

		public int Count;

		private Row[] _rows;

		public long[] Globals;

		public Row[] Rows
		{
			get
			{
				if (_rows == null)
				{
					Row[] array = new Row[Count];
					if (Count > 0)
					{
						Array.Copy(Buf, array, Count);
					}
					_rows = array;
				}
				return _rows;
			}
			set
			{
				_rows = value;
				Buf = value;
				Count = ((value != null) ? value.Length : 0);
			}
		}

		/// <summary>Detaches the reusable buffer (the snapshot keeps an exact copy if <see cref="Rows"/> was read) and returns it for reuse.</summary>
		internal Row[] Release()
		{
			Row[] buf = Buf;
			if (buf == _rows)
			{
				return null;
			}
			Buf = _rows;
			Row[] rows = _rows;
			Count = ((rows != null) ? rows.Length : 0);
			return buf;
		}
	}

	private sealed class ById : IComparer<Row>
	{
		public int Compare(Row a, Row b)
		{
			return a.Id.CompareTo(b.Id);
		}
	}

	private static readonly ById _byId = new ById();

	/// <summary>Row buffers for reuse (a 9k-unit map makes a 300 KB buffer every tick otherwise).</summary>
	private static readonly Stack<Row[]> _free = new Stack<Row[]>();

	private static readonly Dictionary<long, Snapshot> _recent = new Dictionary<long, Snapshot>();

	private static readonly Queue<long> _order = new Queue<long>();

	private static readonly Dictionary<Type, int> _typeHash = new Dictionary<Type, int>();

	private static readonly Dictionary<int, string> _typeNames = new Dictionary<int, string>();

	private static PropertyInfo[] _resourceProps;

	private static FieldInfo[] _privateFields;

	/// <summary>How many of the globals go into the hash: the next id and the public numbers.</summary>
	public static int HashedGlobals = int.MaxValue;

	private static PropertyInfo _activity;

	/// <summary>The names of the globals, for reports ("Wood: host 1009, client 999").</summary>
	public static string[] GlobalNames = new string[0];

	private const int FillChunk = 4096;

	private static Row[][] _chunkRows = new Row[0][];

	private static int[] _chunkN = new int[0];

	private static List<DXEntity> _fillList;

	// The multi-core simulation fills the rows in 4096-entity chunks on worker threads.
	private static readonly Action<int> _fillChunk = delegate(int ci)
	{
		List<DXEntity> fillList = _fillList;
		int num = ci * 4096;
		int num2 = Math.Min(fillList.Count, num + 4096);
		Row[] array = _chunkRows[ci] ?? (_chunkRows[ci] = new Row[4096]);
		Func<DXEntity, int> lifeOf = _fillLife;
		int num3 = 0;
		Type type = null;
		int type2 = 0;
		for (int i = num; i < num2; i++)
		{
			DXEntity dXEntity = fillList[i];
			if (dXEntity != null && !dXEntity.Disposed && !IsLocal(dXEntity) && Hud.ZXEntityType.IsInstanceOfType(dXEntity))
			{
				PointF position = dXEntity.Position;
				Type type3 = dXEntity.GetType();
				if ((object)type3 != type)
				{
					type = type3;
					type2 = TypeHash(type3);
				}
				array[num3].Id = dXEntity.ID;
				array[num3].Type = type2;
				array[num3].X = Bits(position.X);
				array[num3].Y = Bits(position.Y);
				array[num3].Life = (lifeOf != null) ? lifeOf(dXEntity) : NoLife;
				num3++;
			}
		}
		_chunkN[ci] = num3;
	};

	/// <summary>A float's raw bits: positions are compared exactly, not rounded.</summary>
	private unsafe static uint Bits(float f)
	{
		return *(uint*)(&f);
	}

	/// <summary>ZXLevelState.LayerActivity: the noise grid (building, fighting) that draws zombies.</summary>
	public static int[,] Activity(object ls)
	{
		if (ls == null)
		{
			return null;
		}
		if (_activity == null)
		{
			_activity = ls.GetType().GetProperty("LayerActivity", BindingFlags.Instance | BindingFlags.Public);
		}
		try
		{
			return _activity?.GetValue(ls) as int[,];
		}
		catch
		{
			return null;
		}
	}

	private static ulong ActivityHash(object ls)
	{
		int[,] array = Activity(ls);
		if (array == null)
		{
			return 0uL;
		}
		ulong num = 1469598103934665603uL;
		int[,] array2 = array;
		foreach (int num2 in array2)
		{
			num = (num ^ (uint)num2) * 1099511628211L;
		}
		return num;
	}

	/// <summary>A type's hash from its decompiled name (the same on GOG and Steam); the names are kept for reports.</summary>
	private static int TypeHash(Type t)
	{
		lock (_typeHash)
		{
			if (_typeHash.TryGetValue(t, out var value))
			{
				return value;
			}
			value = StableHash(G.NeutralTypeName(t));   // 0.14.0: was t.FullName (differs between the builds for obfuscated types)
			_typeHash[t] = value;
			_typeNames[value] = ReadableName(t);
			return value;
		}
	}

	private static string ReadableName(Type t)
	{
		return G.ReadableTypeName(t) ?? t.FullName;
	}

	/// <summary>FNV-1a of a string: stable across runs and machines (string.GetHashCode isn't).</summary>
	public static int StableHash(string s)
	{
		int num = -2128831035;
		foreach (char c in s)
		{
			num ^= c;
			num *= 16777619;
		}
		return num;
	}

	/// <summary>An entity only this PC has (see <see cref="SimContext.IsPrivate"/>).</summary>
	private static bool IsLocal(DXEntity e)
	{
		return SimContext.IsPrivate(e.ID);
	}

	private static int FillParallel(List<DXEntity> list, ref Row[] buf)
	{
		int num = (list.Count + 4096 - 1) / 4096;
		if (_chunkRows.Length < num)
		{
			Array.Resize(ref _chunkRows, num);
			Array.Resize(ref _chunkN, num);
		}
		_fillList = list;
		try
		{
			TilePhase.ParallelFor(num, _fillChunk, TilePhase.Threads, TilePhase.Pass.Checksum);
		}
		finally
		{
			_fillList = null;
			_fillLife = null;
		}
		int num2 = 0;
		for (int i = 0; i < num; i++)
		{
			num2 += _chunkN[i];
		}
		if (buf.Length < num2)
		{
			buf = new Row[num2 + 1024];
		}
		int num3 = 0;
		for (int j = 0; j < num; j++)
		{
			Array.Copy(_chunkRows[j], 0, buf, num3, _chunkN[j]);
			num3 += _chunkN[j];
		}
		return num3;
	}

	/// <summary>Before Begin the agreed next id is known, but the roster and carried colonies aren't installed yet.</summary>
	internal static ulong StartDigest(long nextId) => BoundaryDigest(nextId);

	/// <summary>At a repair include the running session's owners, colonies, wave assignments and the
	/// canonical level values and noise grid, measured independently on each machine.</summary>
	internal static ulong RepairDigest(byte[] level)
	{
		ulong hash = BoundaryDigest(null);
		foreach (byte b in level) hash = (hash ^ b) * 1099511628211L;
		return hash;
	}

	// Do not replace a tick's diagnostic snapshot or consume a slot in the history at a sync boundary.
	private static ulong BoundaryDigest(long? startNextId)
	{
		Snapshot s = Measure(-1L, verify: true, startNextId);
		try
		{
			for (int i = 1; i < s.Count; i++)
			{
				if (s.Buf[i].Id == s.Buf[i - 1].Id) throw new InvalidDataException($"Duplicate shared entity #{s.Buf[i].Id:X}");
			}
			ulong hash = (s.Hash ^ (uint)s.Count) * 1099511628211L;
			hash = (hash ^ (uint)s.Globals.Length) * 1099511628211L;
			foreach (PropertyInfo p in _resourceProps) hash = (hash ^ (uint)StableHash(p.Name)) * 1099511628211L;
			return GridSync.VerifiedDigest(hash);
		}
		finally
		{
			lock (_recent)
			{
				if (_free.Count < 16) _free.Push(s.Buf);
			}
		}
	}

	private static Snapshot Measure(long tick, bool verify, long? startNextId)
	{
		DXGame current = DXGame.Current;
		List<DXEntity> list = Engine.Entities(current);
		Row[] array = null;
		lock (_recent)
		{
			if (_free.Count > 0)
			{
				array = _free.Pop();
			}
		}
		if (array == null)
		{
			array = new Row[Math.Max(4096, list.Count / 3)];
		}
		int num = 0;
		Type type = null;
		int type2 = 0;
		Func<DXEntity, int> lifeOf = LifeReader();
		if (verify && HashLife && lifeOf == null) throw new InvalidOperationException("This game build cannot read unit life");
		if (TilePhase.Threads > 0 && Driver.InTick && list.Count > 8192)
		{
			_fillLife = lifeOf;
			num = FillParallel(list, ref array);
		}
		else
		{
			for (int i = 0; i < list.Count; i++)
			{
				DXEntity dXEntity = list[i];
				if (dXEntity != null && !dXEntity.Disposed && !IsLocal(dXEntity) && Hud.ZXEntityType.IsInstanceOfType(dXEntity))
				{
					PointF position = dXEntity.Position;
					Type type3 = dXEntity.GetType();
					if ((object)type3 != type)
					{
						type = type3;
						type2 = TypeHash(type3);
					}
					if (num == array.Length)
					{
						Array.Resize(ref array, array.Length * 2);
					}
					array[num].Id = dXEntity.ID;
					array[num].Type = type2;
					array[num].X = Bits(position.X);
					array[num].Y = Bits(position.Y);
					array[num].Life = (lifeOf != null) ? lifeOf(dXEntity) : NoLife;
					num++;
				}
			}
		}
		Array.Sort(array, 0, num, _byId);
		long[] array2 = Globals(verify, startNextId ?? SimContext.NextId);
		ulong num2 = 1469598103934665603uL;
		for (int j = 0; j < num; j++)
		{
			num2 = (num2 ^ array[j].Id) * 1099511628211L;
			num2 = (num2 ^ (uint)array[j].Type) * 1099511628211L;
			num2 = (num2 ^ array[j].X) * 1099511628211L;
			num2 = (num2 ^ array[j].Y) * 1099511628211L;
			if (lifeOf != null)
			{
				num2 = (num2 ^ (uint)array[j].Life) * 1099511628211L;
			}
		}
		for (int k = 0; k < array2.Length && k < HashedGlobals; k++)
		{
			num2 = (num2 ^ (ulong)array2[k]) * 1099511628211L;
		}
		if (!startNextId.HasValue && TABMP.MP.Ownership.On)
		{
			// mc14: who owns what is game state too
			num2 = (num2 ^ TABMP.MP.Ownership.Hash) * 1099511628211L;
		}
		if (!startNextId.HasValue && TABMP.MP.Colonies.On)
		{
			num2 = (num2 ^ TABMP.MP.Colonies.ExtraHash()) * 1099511628211L;
			// which colony each wave zombie goes for
			num2 = (num2 ^ TABMP.MP.WaveSplit.Hash) * 1099511628211L;
		}
		return new Snapshot
		{
			Tick = tick,
			Hash = num2,
			Buf = array,
			Count = num,
			Globals = array2
		};
	}

	/// <summary>Takes the checksum of the current state as tick <paramref name="tick"/>'s and keeps it with the recent ones.</summary>
	public static Snapshot Take(long tick)
	{
		Snapshot snapshot = Measure(tick, verify: false, null);
		lock (_recent)
		{
			if (_recent.TryGetValue(tick, out var value))
			{
				Row[] array3 = value.Release();
				if (array3 != null && _free.Count < 16)
				{
					_free.Push(array3);
				}
			}
			_recent[tick] = snapshot;
			_order.Enqueue(tick);
			while (_order.Count > 12)
			{
				long num3 = _order.Dequeue();
				if (num3 != tick && _recent.TryGetValue(num3, out var value2))
				{
					_recent.Remove(num3);
					Row[] array4 = value2.Release();
					if (array4 != null && _free.Count < 16)
					{
						_free.Push(array4);
					}
				}
			}
			return snapshot;
		}
	}

	/// <summary>Words in the names of the level state's properties about the real clock or the platform (not hashed).</summary>
	private static readonly string[] WallClockWords = new string[5] { "Paused", "Steam", "Time", "Seconds", "GameSpeed" };

	private static HashSet<string> _wallClock;

	/// <summary>
	/// The level state's fields behind its wall-clock and platform properties (<see cref="WallClockWords"/>), found from
	/// each getter's IL (ldarg.0; ldfld). Not hashed - in no colony's state: TotalTimePausedSeconds is added to by the
	/// PC whose player pauses and unpauses, so in another colony's copy (Colonies.ExtraHash) every client's pause was a desync.
	/// </summary>
	public static HashSet<string> WallClockFields(Type levelState)
	{
		HashSet<string> set = _wallClock;
		if (set != null)
		{
			return set;
		}
		set = new HashSet<string>();
		foreach (PropertyInfo item in levelState.GetProperties(BindingFlags.Instance | BindingFlags.Public).Where((PropertyInfo p) => WallClockWords.Any((string k) => p.Name.Contains(k))))
		{
			try
			{
				byte[] array = item.GetGetMethod(nonPublic: true)?.GetMethodBody()?.GetILAsByteArray();
				if (array != null && array.Length >= 7 && array[0] == 2 && array[1] == 123)
				{
					FieldInfo fieldInfo = item.GetGetMethod(nonPublic: true).Module.ResolveField(BitConverter.ToInt32(array, 2));
					if (fieldInfo != null && set.Add(fieldInfo.Name))
					{
						Log.Info("Checksum: " + item.Name + " (field " + G.ReadableFieldName("ZX.ZXLevelState", fieldInfo.Name) + ") is wall-clock bookkeeping, not hashed");
					}
				}
			}
			catch
			{
			}
		}
		_wallClock = set;
		return set;
	}

	/// <summary>
	/// The globals, in a fixed order: next id, the level state's public numeric properties by name, its private numeric
	/// fields by name, then the noise grid's hash. Floats are taken as bits.
	/// </summary>
	private static long[] Globals(bool verify, long nextId)
	{
		List<long> list = new List<long> { nextId };
		// mc15: player 0's colony state, whichever PC this is (the others' are in Colonies.ExtraHash)
		int savedActing = TABMP.MP.Ownership.Enter(0);
		try
		{
			object obj = Hud.LevelState();
			if (verify && obj == null) throw new InvalidOperationException("No level state for synchronisation");
			if (obj != null)
			{
				if (_resourceProps == null)
				{
					// Properties about the real clock or the platform, not the game state; their backing fields are found from the
					// getter's IL (ldarg.0; ldfld) and left out of the private fields too. GameSpeed is the speed at this PC's
					// last save (the game copies it there when it saves - its own 20-minute backup, a player's Save - and reads
					// it only at a load): hashed, every save on one PC was a desync.
					_resourceProps = (from p in obj.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
						where p.GetIndexParameters().Length == 0 && p.CanRead && (p.PropertyType == typeof(int) || p.PropertyType == typeof(long) || p.PropertyType == typeof(float) || p.PropertyType == typeof(double) || p.PropertyType == typeof(bool)) && !WallClockWords.Any((string k) => p.Name.Contains(k)) && !p.Name.StartsWith("#")
						select p).OrderBy((PropertyInfo p) => p.Name, StringComparer.Ordinal).ToArray();
					HashSet<string> backing = new HashSet<string>(_resourceProps.Select((PropertyInfo p) => "<" + p.Name + ">k__BackingField"));
					backing.UnionWith(WallClockFields(obj.GetType()));
					_privateFields = (from f in obj.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
						where (f.FieldType == typeof(int) || f.FieldType == typeof(long) || f.FieldType == typeof(float) || f.FieldType == typeof(double) || f.FieldType == typeof(bool)) && !backing.Contains(f.Name)
						select f).OrderBy((FieldInfo f) => G.NeutralTypeName(f.DeclaringType) + "::" + G.NeutralFieldName(f), StringComparer.Ordinal).ToArray();   // 0.14.0: build-neutral order (was the obfuscated name)
					HashedGlobals = 1 + _resourceProps.Length;
					GlobalNames = new string[1] { "NextId" }.Concat(_resourceProps.Select((PropertyInfo p) => p.Name)).Concat(_privateFields.Select((FieldInfo f) => "field " + G.FieldLabel(f))).Concat(new string[1] { "LayerActivity (zombie-attracting noise grid, hash)" })
						.ToArray();
					Log.Info($"Checksum globals ({GlobalNames.Length}): " + string.Join(",", GlobalNames));
				}
				PropertyInfo[] resourceProps = _resourceProps;
				if (verify && resourceProps.Length == 0) throw new InvalidOperationException("No public level values for synchronisation");
				foreach (PropertyInfo propertyInfo in resourceProps)
				{
					try
					{
						object value = propertyInfo.GetValue(obj);
						list.Add((value is float value2) ? (int)Bits(value2) : ((value is double value3) ? BitConverter.DoubleToInt64Bits(value3) : ((value is bool flag) ? (flag ? 1 : 0) : Convert.ToInt64(value))));
					}
					catch when (!verify)
					{
						list.Add(-1L);
					}
				}
				// These diagnostics aren't comparable at load. A repair verifies the actual level payload separately.
				if (verify) return list.ToArray();
				FieldInfo[] privateFields = _privateFields;
				foreach (FieldInfo fieldInfo2 in privateFields)
				{
					try
					{
						object value4 = fieldInfo2.GetValue(obj);
						list.Add((value4 is float value5) ? BitConverter.ToInt32(BitConverter.GetBytes(value5), 0) : ((value4 is double value6) ? BitConverter.DoubleToInt64Bits(value6) : ((value4 is bool flag2) ? (flag2 ? 1 : 0) : Convert.ToInt64(value4))));
					}
					catch
					{
						list.Add(-1L);
					}
				}
				list.Add((long)ActivityHash(obj));
			}
		}
		catch when (!verify)
		{
		}
		finally
		{
			TABMP.MP.Ownership.Restore(savedActing);
		}
		return list.ToArray();
	}

	public static Dictionary<int, string> TypeNames()
	{
		lock (_typeHash)
		{
			return new Dictionary<int, string>(_typeNames);
		}
	}

	/// <summary>A recent snapshot, or null if it is no longer kept.</summary>
	public static Snapshot Get(long tick)
	{
		lock (_recent)
		{
			Snapshot value;
			return _recent.TryGetValue(tick, out value) ? value : null;
		}
	}

	public static void Clear()
	{
		lock (_recent)
		{
			_recent.Clear();
			_order.Clear();
			_free.Clear();
		}
	}

	/// <summary>A snapshot as bytes (sent with a desync report, kept in snaps.bin).</summary>
	public static byte[] Serialize(Snapshot s)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
		binaryWriter.Write(s.Tick);
		binaryWriter.Write(s.Hash);
		binaryWriter.Write(s.Globals.Length);
		long[] globals = s.Globals;
		foreach (long value in globals)
		{
			binaryWriter.Write(value);
		}
		binaryWriter.Write(s.Count);
		for (int j = 0; j < s.Count; j++)
		{
			Row row = s.Buf[j];
			binaryWriter.Write(row.Id);
			binaryWriter.Write(row.Type);
			binaryWriter.Write(row.X);
			binaryWriter.Write(row.Y);
		}
		// 0.25.18: the lives follow the rows, so a reader from before still reads the rows
		binaryWriter.Write(LifeMarker);
		for (int k = 0; k < s.Count; k++)
		{
			binaryWriter.Write(s.Buf[k].Life);
		}
		binaryWriter.Flush();
		return memoryStream.ToArray();
	}

	public static Snapshot Deserialize(byte[] b)
	{
		BinaryReader binaryReader = new BinaryReader(new MemoryStream(b));
		Snapshot snapshot = new Snapshot
		{
			Tick = binaryReader.ReadInt64(),
			Hash = binaryReader.ReadUInt64()
		};
		snapshot.Globals = new long[binaryReader.ReadInt32()];
		for (int i = 0; i < snapshot.Globals.Length; i++)
		{
			snapshot.Globals[i] = binaryReader.ReadInt64();
		}
		Row[] array2 = (snapshot.Rows = new Row[binaryReader.ReadInt32()]);
		for (int j = 0; j < array2.Length; j++)
		{
			array2[j] = new Row
			{
				Id = binaryReader.ReadUInt64(),
				Type = binaryReader.ReadInt32(),
				X = binaryReader.ReadUInt32(),
				Y = binaryReader.ReadUInt32(),
				Life = NoLife
			};
		}
		Stream stream = binaryReader.BaseStream;
		if (stream.Length - stream.Position >= 4 + 4L * array2.Length && binaryReader.ReadInt32() == LifeMarker)
		{
			for (int k = 0; k < array2.Length; k++)
			{
				array2[k].Life = binaryReader.ReadInt32();
			}
		}
		return snapshot;
	}

	/// <summary>A row's life for a report: the number, or "-" without a life component.</summary>
	public static string LifeText(int life)
	{
		return (life == NoLife) ? "-" : life.ToString();
	}

	private static string TName(int h)
	{
		lock (_typeHash)
		{
			string value;
			return _typeNames.TryGetValue(h, out value) ? value : h.ToString("X8");
		}
	}

	private static float F(uint bits)
	{
		return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
	}

	/// <summary>How two snapshots of the same tick differ (for logs; see also RunFiles.DiffSnaps).</summary>
	public static string Diff(Snapshot mine, Snapshot theirs, int max = 60)
	{
		StringBuilder stringBuilder = new StringBuilder();
		stringBuilder.AppendLine($"DESYNC at tick {mine.Tick}: mine {mine.Rows.Length} entities hash {mine.Hash:X16}, theirs {theirs.Rows.Length} hash {theirs.Hash:X16}");
		stringBuilder.AppendLine("globals mine:   " + string.Join(",", mine.Globals));
		stringBuilder.AppendLine("globals theirs: " + string.Join(",", theirs.Globals));
		Dictionary<ulong, Row> dictionary = mine.Rows.ToDictionary((Row r) => r.Id);
		Dictionary<ulong, Row> dictionary2 = theirs.Rows.ToDictionary((Row r) => r.Id);
		int num = 0;
		Dictionary<string, int> dictionary3 = new Dictionary<string, int>();
		Row[] rows = mine.Rows;
		for (int i = 0; i < rows.Length; i++)
		{
			Row row = rows[i];
			if (!dictionary2.TryGetValue(row.Id, out var value))
			{
				Count(dictionary3, "only-mine " + TName(row.Type));
				if (num++ < max)
				{
					stringBuilder.AppendLine($"  only mine:   {row.Id:X16} {TName(row.Type)} ({F(row.X):0.###},{F(row.Y):0.###})");
				}
			}
			else if (value.X != row.X || value.Y != row.Y || value.Type != row.Type)
			{
				Count(dictionary3, "moved " + TName(row.Type));
				if (num++ < max)
				{
					stringBuilder.AppendLine($"  differs:     {row.Id:X16} {TName(row.Type)} mine ({F(row.X):0.###},{F(row.Y):0.###}) theirs ({F(value.X):0.###},{F(value.Y):0.###})");
				}
			}
			else if (value.Life != row.Life)
			{
				Count(dictionary3, "life " + TName(row.Type));
				if (num++ < max)
				{
					stringBuilder.AppendLine($"  life:        {row.Id:X16} {TName(row.Type)} at ({F(row.X):0.###},{F(row.Y):0.###}) mine {LifeText(row.Life)} theirs {LifeText(value.Life)}");
				}
			}
		}
		rows = theirs.Rows;
		for (int i = 0; i < rows.Length; i++)
		{
			Row row2 = rows[i];
			if (!dictionary.ContainsKey(row2.Id))
			{
				Count(dictionary3, "only-theirs " + TName(row2.Type));
				if (num++ < max)
				{
					stringBuilder.AppendLine($"  only theirs: {row2.Id:X16} {TName(row2.Type)} ({F(row2.X):0.###},{F(row2.Y):0.###})");
				}
			}
		}
		stringBuilder.AppendLine("summary: " + string.Join("; ", from k in dictionary3
			orderby k.Value descending
			select k.Key + " x" + k.Value));
		return stringBuilder.ToString();
	}

	/// <summary>The ids of the entities that differ between two snapshots (or are only in one).</summary>
	public static HashSet<ulong> DiffIds(Snapshot mine, Snapshot theirs)
	{
		Dictionary<ulong, Row> dictionary = mine.Rows.ToDictionary((Row r) => r.Id);
		Dictionary<ulong, Row> dictionary2 = theirs.Rows.ToDictionary((Row r) => r.Id);
		HashSet<ulong> hashSet = new HashSet<ulong>();
		Row[] rows = mine.Rows;
		for (int i = 0; i < rows.Length; i++)
		{
			Row row = rows[i];
			if (!dictionary2.TryGetValue(row.Id, out var value) || value.X != row.X || value.Y != row.Y || value.Type != row.Type || value.Life != row.Life)
			{
				hashSet.Add(row.Id);
			}
		}
		rows = theirs.Rows;
		for (int i = 0; i < rows.Length; i++)
		{
			Row row2 = rows[i];
			if (!dictionary.ContainsKey(row2.Id))
			{
				hashSet.Add(row2.Id);
			}
		}
		return hashSet;
	}

	private static void Count(Dictionary<string, int> d, string k)
	{
		d.TryGetValue(k, out var value);
		d[k] = value + 1;
	}
}
