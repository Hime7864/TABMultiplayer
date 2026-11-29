using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

public static class StateSync
{
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> _supported = new System.Collections.Concurrent.ConcurrentDictionary<Type, bool>();

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo[]> _structFields = new System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo[]>();

	private static readonly Type _native = typeof(DXGame).Assembly.GetType("DXVision.DXPhysicsNative");

	private static readonly Func<IntPtr, PointF> _getForce = (Func<IntPtr, PointF>)Delegate.CreateDelegate(typeof(Func<IntPtr, PointF>), _native.GetMethod("Body_GetForce", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic));

	private static readonly Action<IntPtr, float, float> _setForce = (Action<IntPtr, float, float>)Delegate.CreateDelegate(typeof(Action<IntPtr, float, float>), _native.GetMethod("Body_SetForce", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic));

	private static int _deepErrors;

	private static readonly HashSet<string> _bigLogged = new HashSet<string>();

	internal static FieldInfo[] StructFields(Type t)
	{
		if (!_structFields.TryGetValue(t, out var value))
		{
			value = _structFields.GetOrAdd(t, t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
		}
		return value;
	}

	public static bool IsPlain(Type t)
	{
		return Supported(t);
	}

	public static void WriteValue(BinaryWriter w, Type t, object v)
	{
		Write(w, t, v);
	}

	public static object ReadValue(BinaryReader r, Type t)
	{
		return Read(r, t);
	}

	private static bool Supported(Type t, int depth = 0)
	{
		if (_supported.TryGetValue(t, out var value))
		{
			return value;
		}
		bool flag;
		if (t == typeof(IntPtr) || t == typeof(UIntPtr))
		{
			flag = false;
		}
		else if (t.IsPrimitive || t.IsEnum)
		{
			flag = true;
		}
		else
		{
			Type underlyingType = Nullable.GetUnderlyingType(t);
			flag = (((object)underlyingType != null) ? Supported(underlyingType, depth + 1) : (t.IsValueType && depth < 3 && StructFields(t).All((FieldInfo f) => Supported(f.FieldType, depth + 1))));
		}
		return _supported.GetOrAdd(t, flag);
	}

	private static void Write(BinaryWriter w, Type t, object v)
	{
		if (t.IsEnum)
		{
			w.Write(Convert.ToInt64(v));
			return;
		}
		switch (Type.GetTypeCode(t))
		{
		case TypeCode.Boolean:
			w.Write((bool)v);
			return;
		case TypeCode.Byte:
			w.Write((byte)v);
			return;
		case TypeCode.SByte:
			w.Write((sbyte)v);
			return;
		case TypeCode.Int16:
			w.Write((short)v);
			return;
		case TypeCode.UInt16:
			w.Write((ushort)v);
			return;
		case TypeCode.Int32:
			w.Write((int)v);
			return;
		case TypeCode.UInt32:
			w.Write((uint)v);
			return;
		case TypeCode.Int64:
			w.Write((long)v);
			return;
		case TypeCode.UInt64:
			w.Write((ulong)v);
			return;
		case TypeCode.Single:
			w.Write((float)v);
			return;
		case TypeCode.Double:
			w.Write((double)v);
			return;
		case TypeCode.Char:
			w.Write((char)v);
			return;
		}
		Type underlyingType = Nullable.GetUnderlyingType(t);
		if (underlyingType != null)
		{
			w.Write(v != null);
			if (v != null)
			{
				Write(w, underlyingType, v);
			}
			return;
		}
		FieldInfo[] array = StructFields(t);
		foreach (FieldInfo fieldInfo in array)
		{
			Write(w, fieldInfo.FieldType, fieldInfo.GetValue(v));
		}
	}

	private static object Read(BinaryReader r, Type t)
	{
		if (t.IsEnum)
		{
			return Enum.ToObject(t, r.ReadInt64());
		}
		switch (Type.GetTypeCode(t))
		{
		case TypeCode.Boolean:
			return r.ReadBoolean();
		case TypeCode.Byte:
			return r.ReadByte();
		case TypeCode.SByte:
			return r.ReadSByte();
		case TypeCode.Int16:
			return r.ReadInt16();
		case TypeCode.UInt16:
			return r.ReadUInt16();
		case TypeCode.Int32:
			return r.ReadInt32();
		case TypeCode.UInt32:
			return r.ReadUInt32();
		case TypeCode.Int64:
			return r.ReadInt64();
		case TypeCode.UInt64:
			return r.ReadUInt64();
		case TypeCode.Single:
			return r.ReadSingle();
		case TypeCode.Double:
			return r.ReadDouble();
		case TypeCode.Char:
			return r.ReadChar();
		default:
		{
			Type underlyingType = Nullable.GetUnderlyingType(t);
			if (underlyingType != null)
			{
				if (!r.ReadBoolean())
				{
					return null;
				}
				return Read(r, underlyingType);
			}
			object obj = Activator.CreateInstance(t);
			FieldInfo[] array = StructFields(t);
			foreach (FieldInfo fieldInfo in array)
			{
				fieldInfo.SetValue(obj, Read(r, fieldInfo.FieldType));
			}
			return obj;
		}
		}
	}

	private static bool Skip(string name)
	{
		if (!(name == "_Index") && !(name == "_ID") && !name.Contains("HashCode"))
		{
			return name.StartsWith("[ZX.Components.CSelectable]");
		}
		return true;
	}

	private static List<(object owner, FieldInfo f, string name)> Fields(DXEntity e)
	{
		List<(object, FieldInfo, string)> list = new List<(object, FieldInfo, string)>();
		FieldInfo[] array = StateDump.FieldsOf(e.GetType());
		foreach (FieldInfo fieldInfo in array)
		{
			list.Add((e, fieldInfo, fieldInfo.Name));
		}
		List<DXComponent> components = e.Components;
		if (components != null)
		{
			foreach (DXComponent item in components)
			{
				if (item == null)
				{
					continue;
				}
				string text = G.ReadableTypeName(item.GetType()) ?? item.GetType().Name;
				array = StateDump.FieldsOf(item.GetType());
				foreach (FieldInfo fieldInfo2 in array)
				{
					if (fieldInfo2.Name != "_Entity")
					{
						list.Add((item, fieldInfo2, "[" + text + "] " + fieldInfo2.Name));
					}
				}
			}
		}
		return list;
	}

	private static int LayoutHash(List<(object owner, FieldInfo f, string name)> l)
	{
		int num = 17;
		foreach (var item in l)
		{
			num = num * 31 + Checksum.StableHash(item.name);
		}
		return num;
	}

	private static List<DXEntity> Shared()
	{
		List<DXEntity> list = new List<DXEntity>();
		foreach (DXEntity item in Engine.Entities(DXGame.Current))
		{
			if (item != null && !item.Disposed && !SimContext.IsPrivate(item.ID) && Hud.ZXEntityType.IsInstanceOfType(item))
			{
				list.Add(item);
			}
		}
		list.Sort((DXEntity a, DXEntity b) => a.ID.CompareTo(b.ID));
		return list;
	}

	private static void WriteDeep(BinaryWriter w, List<(object owner, FieldInfo f, string name)> fl)
	{
		List<(int, byte[])> list = new List<(int, byte[])>();
		for (int i = 0; i < fl.Count; i++)
		{
			var (obj, fieldInfo, text) = fl[i];
			if (Skip(text) || Supported(fieldInfo.FieldType) || typeof(Delegate).IsAssignableFrom(fieldInfo.FieldType))
			{
				continue;
			}
			byte[] array;
			try
			{
				array = DeepState.Bytes(fieldInfo.GetValue(obj));
			}
			catch
			{
				continue;
			}
			if (array.Length == 1 && array[0] == 9)
			{
				continue;
			}
			if (array.Length > 65536)
			{
				bool first; lock (_bigLogged) first = _bigLogged.Add(text);
				if (first)
				{
					Log.Warn($"Deep state: {text} is {array.Length / 1024} KB, not copied");
				}
			}
			else
			{
				list.Add((i, array));
			}
		}
		w.Write(list.Count);
		foreach (var (value, array2) in list)
		{
			w.Write(value);
			w.Write(array2.Length);
			w.Write(array2);
		}
	}

	private static List<(int, byte[])> ReadDeepBlobs(BinaryReader r)
	{
		int num = r.ReadInt32();
		List<(int, byte[])> list = new List<(int, byte[])>(num);
		for (int i = 0; i < num; i++)
		{
			int item = r.ReadInt32();
			int count = r.ReadInt32();
			list.Add((item, r.ReadBytes(count)));
		}
		return list;
	}

	private static void WriteBody(BinaryWriter w, DXEntity e)
	{
		DXPhysicBody body = e.Body;
		bool flag = body != null && body.Handle != IntPtr.Zero;
		w.Write(flag);
		if (flag)
		{
			P(body.PhysicPosition);
			P(body.PhysicVelocity);
			P(body.Velocity);
			P(body.PositionComputed);
			P(body.LastPositionComputed);
			P(_getForce(body.Handle));
		}
		void P(PointF p)
		{
			w.Write(p.X);
			w.Write(p.Y);
		}
	}

	private static PointF[] ReadBody(BinaryReader r)
	{
		if (!r.ReadBoolean())
		{
			return null;
		}
		PointF[] array = new PointF[6];
		for (int i = 0; i < 6; i++)
		{
			array[i] = new PointF(r.ReadSingle(), r.ReadSingle());
		}
		return array;
	}

	private static bool ApplyBody(DXEntity e, PointF[] a)
	{
		DXPhysicBody body = e.Body;
		if (a == null || body == null || body.Handle == IntPtr.Zero)
		{
			return false;
		}
		bool result = false;
		if (body.PhysicPosition != a[0])
		{
			body.PhysicPosition = a[0];
			result = true;
		}
		if (body.PhysicVelocity != a[1])
		{
			body.PhysicVelocity = a[1];
			result = true;
		}
		if (body.Velocity != a[2])
		{
			body.Velocity = a[2];
			result = true;
		}
		if (body.PositionComputed != a[3])
		{
			body.PositionComputed = a[3];
			result = true;
		}
		if (body.LastPositionComputed != a[4])
		{
			body.LastPositionComputed = a[4];
			result = true;
		}
		if (_getForce(body.Handle) != a[5])
		{
			_setForce(body.Handle, a[5].X, a[5].Y);
			result = true;
		}
		return result;
	}

	public static byte[] Capture()
	{
		return Capture(null);
	}

	public static byte[] Capture(ICollection<ulong> only)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using (GZipStream output = new GZipStream(memoryStream, CompressionLevel.Fastest, leaveOpen: true))
		{
			using BinaryWriter binaryWriter = new BinaryWriter(output);
			List<DXEntity> list = Shared();
			if (only != null)
			{
				list = list.Where((DXEntity e) => only.Contains(e.ID)).ToList();
			}
			binaryWriter.Write(list.Count);
			// 0.11.2: each entity's fields and deep state are read in parallel (read-only; the game logic is stopped and
			// this thread waits), then written in order; the physics body is read here, on this thread. Same format.
			var parts = new (byte[] head, byte[] deep)[list.Count];
			Action<int> one = delegate(int k)
			{
				DXEntity item = list[k];
				DeepState.Owner = item;
				List<(object, FieldInfo, string)> list2 = Fields(item);
				using MemoryStream ms = new MemoryStream();
				using BinaryWriter bw = new BinaryWriter(ms);
				bw.Write(item.ID);
				bw.Write(LayoutHash(list2));
				using MemoryStream memoryStream2 = new MemoryStream();
				using BinaryWriter binaryWriter2 = new BinaryWriter(memoryStream2);
				int num = 0;
				for (int i = 0; i < list2.Count; i++)
				{
					(object, FieldInfo, string) tuple = list2[i];
					var (obj, fieldInfo, _) = tuple;
					if (!Skip(tuple.Item3) && Supported(fieldInfo.FieldType))
					{
						object value;
						try
						{
							value = fieldInfo.GetValue(obj);
						}
						catch
						{
							continue;
						}
						binaryWriter2.Write(i);
						Write(binaryWriter2, fieldInfo.FieldType, value);
						num++;
					}
				}
				binaryWriter2.Flush();
				bw.Write(num);
				bw.Write((int)memoryStream2.Length);
				bw.Write(memoryStream2.ToArray());
				bw.Flush();
				using MemoryStream ms3 = new MemoryStream();
				using BinaryWriter bw3 = new BinaryWriter(ms3);
				WriteDeep(bw3, list2);
				bw3.Flush();
				parts[k] = (ms.ToArray(), ms3.ToArray());
			};
			if (Config.Current == null || Config.Current.ParallelCapture)
			{
				System.Threading.Tasks.Parallel.For(0, list.Count, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) }, one);
			}
			else
			{
				for (int k = 0; k < list.Count; k++) one(k);
			}
			for (int k = 0; k < list.Count; k++)
			{
				binaryWriter.Write(parts[k].head);
				WriteBody(binaryWriter, list[k]);
				binaryWriter.Write(parts[k].deep);
			}
		}
		byte[] array = memoryStream.ToArray();
		Log.Debug($"State capture: {array.Length / 1024} KB compressed");
		return array;
	}

	public static string Apply(byte[] data)
	{
		int missing;
		int extra;
		return Apply(data, out missing, out extra);
	}

	public static string Apply(byte[] data, out int missing, out int extra)
	{
		return Apply(data, complete: true, out missing, out extra);
	}

	public static string Apply(byte[] data, bool complete, out int missing, out int extra)
	{
		int num = 0;
		int num2 = 0;
		int num3 = 0;
		missing = 0;
		extra = 0;
		HashSet<ulong> hashSet = new HashSet<ulong>();
		Dictionary<string, int> dictionary = new Dictionary<string, int>();
		using (GZipStream input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress))
		{
			using BinaryReader binaryReader = new BinaryReader(input);
			int num4 = binaryReader.ReadInt32();
			DXGame current = DXGame.Current;
			for (int i = 0; i < num4; i++)
			{
				ulong num5 = binaryReader.ReadUInt64();
				int num6 = binaryReader.ReadInt32();
				int num7 = binaryReader.ReadInt32();
				int count = binaryReader.ReadInt32();
				hashSet.Add(num5);
				byte[] buffer = binaryReader.ReadBytes(count);
				PointF[] a = ReadBody(binaryReader);
				List<(int, byte[])> list = ReadDeepBlobs(binaryReader);
				DXEntity entityByID = current.GetEntityByID(num5);
				DeepState.Owner = entityByID;
				if (entityByID == null || entityByID.Disposed)
				{
					missing++;
					continue;
				}
				if (ApplyBody(entityByID, a))
				{
					num3++;
					dictionary.TryGetValue("(physics body)", out var value);
					dictionary["(physics body)"] = value + 1;
				}
				List<(object, FieldInfo, string)> list2 = Fields(entityByID);
				if (LayoutHash(list2) != num6)
				{
					num2++;
					continue;
				}
				num++;
				foreach (var (num8, array) in list)
				{
					if (num8 >= list2.Count)
					{
						continue;
					}
					var (obj, fieldInfo, text) = list2[num8];
					try
					{
						object value2 = fieldInfo.GetValue(obj);
						byte[] array2 = DeepState.Bytes(value2);
						if (array2.Length == array.Length && array2.SequenceEqual(array))
						{
							continue;
						}
						object obj2 = DeepState.Read(new BinaryReader(new MemoryStream(array)), fieldInfo.FieldType, value2);
						if (!DeepState.IsKeep(obj2))
						{
							if (obj2 != value2)
							{
								fieldInfo.SetValue(obj, obj2);
							}
							num3++;
							dictionary.TryGetValue(text, out var value3);
							dictionary[text] = value3 + 1;
						}
					}
					catch (Exception ex)
					{
						if (_deepErrors++ < 10)
						{
							Log.Warn("Deep state " + text + ": " + (ex.InnerException ?? ex).Message);
						}
					}
				}
				BinaryReader binaryReader2 = new BinaryReader(new MemoryStream(buffer));
				for (int j = 0; j < num7; j++)
				{
					int index = binaryReader2.ReadInt32();
					(object, FieldInfo, string) tuple3 = list2[index];
					object item = tuple3.Item1;
					FieldInfo item2 = tuple3.Item2;
					string item3 = tuple3.Item3;
					object obj3 = Read(binaryReader2, item2.FieldType);
					object value4;
					try
					{
						value4 = item2.GetValue(item);
					}
					catch
					{
						continue;
					}
					if (object.Equals(value4, obj3))
					{
						continue;
					}
					try
					{
						if (item == entityByID && item3 == "_Size")
						{
							entityByID.Size = (SizeF)obj3;
						}
						else if (item == entityByID && item3 == "_Position")
						{
							entityByID.Position = (PointF)obj3;
						}
						else
						{
							item2.SetValue(item, obj3);
						}
						num3++;
						dictionary.TryGetValue(item3, out var value5);
						dictionary[item3] = value5 + 1;
					}
					catch
					{
					}
				}
			}
		}
		if (complete)
		{
			foreach (DXEntity item4 in Shared())
			{
				if (!hashSet.Contains(item4.ID))
				{
					extra++;
				}
			}
		}
		return $"{num3} values corrected on {num} entities ({missing} missing here, {extra} only here, {num2} with a different component layout); " + string.Join(", ", from x in dictionary.OrderByDescending((KeyValuePair<string, int> x) => x.Value).Take(15)
			select x.Key + " x" + x.Value);
	}
}
