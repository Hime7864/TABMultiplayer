using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// Writes and reads the object graph behind a unit's fields - lists, dictionaries, sets, AI behaviour state, orders,
/// paths, references to other units - in a form that can be applied to the same unit on another PC. References are
/// written by identity, not copied: another entity by its id, a behaviour-tree node by its id, a command by its command
/// id. Things that aren't the unit's own state (engine objects, templates, images, sounds, scene objects) are skipped.
/// <para>Each value starts with a tag: 0 null, 1 plain value, 2 string, 3 entity (id), 4 entity reference (id),
/// 5 list, 6 dictionary, 7 data object (type, then its fields), 8 behaviour data, 9 skipped ("keep what is there"),
/// 10 node (id), 11 array, 12 set, 13 command (id). Dictionaries and sets are written sorted by their bytes, so their
/// hash order doesn't matter. Deeper than 4 levels is skipped.</para>
/// <para>Reading applies onto the existing value where it can (same type: fields are set in place; lists are refilled),
/// so references held elsewhere stay valid.</para>
/// </summary>
public static class DeepState
{
	private const byte TNull = 0;

	private const byte TPlain = 1;

	private const byte TString = 2;

	private const byte TEntity = 3;

	private const byte TEntityRef = 4;

	private const byte TList = 5;

	private const byte TDict = 6;

	private const byte TObject = 7;

	private const byte TBehaviour = 8;

	private const byte TSkip = 9;

	private const byte TNode = 10;

	private const byte TArray = 11;

	private const byte TSet = 12;

	private const int MaxDepth = 4;

	/// <summary>Read's result for "skipped / can't apply": the caller keeps the current value.</summary>
	private static readonly object Keep = new object();

	/// <summary>0.12.4: the entity being written or read (a command reference is resolved among its own commands).</summary>
	[ThreadStatic]
	public static DXEntity Owner;

	private static readonly Assembly GameAsm = Hud.ZXEntityType.Assembly;

	private static readonly Assembly EngineAsm = typeof(DXGame).Assembly;

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo[]> _fields = new System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo[]>();

	/// <summary>All instance fields of a type and its base types (cached; read from several threads).</summary>
	private static FieldInfo[] FieldsOf(Type t)
	{
		{
			if (_fields.TryGetValue(t, out var value))
			{
				return value;
			}
			List<FieldInfo> list = new List<FieldInfo>();
			Type type = t;
			while (type != null && type != typeof(object))
			{
				list.AddRange(type.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
				type = type.BaseType;
			}
			return _fields.GetOrAdd(t, list.ToArray());
		}
	}

	/// <summary>A behaviour's fields minus DXBehaviourData's own tree bookkeeping, which InternalData already covers.</summary>
	private static FieldInfo[] BehaviourFields(Type t)
	{
		string[] covered = new string[10] { "OpenNodes", "RunningNodes", "FixedNodes", "CurrentFixedNode", "CurrentNode", "NodeStates", "MemCompositorCurrentChild", "StartingTimeNodes", "CurrentThreadID", "_TempList" };
		return (from f in FieldsOf(t)
			where f.DeclaringType != typeof(DXBehaviourData) || !covered.Any((string c) => f.Name == c || f.Name == "<" + c + ">k__BackingField")
			select f).ToArray();
	}

	/// <summary>DXEntityRef structs: a reference to an entity by id.</summary>
	private static bool IsEntityRef(Type t)
	{
		if (t.IsValueType)
		{
			return t.Name.StartsWith("DXEntityRef");
		}
		return false;
	}

	/// <summary>
	/// A class whose fields are copied (tag 7): a non-abstract class from the game or the engine that isn't an engine
	/// object (entity, component, system, physics body, template, scene object), a delegate, disposable, a parameters /
	/// configuration / project type, or a presentation type (image, atlas, sound, animation, scene).
	/// </summary>
	private static bool IsDataClass(Type t)
	{
		if (!t.IsClass || t.IsAbstract || t == typeof(string))
		{
			return false;
		}
		if (t.Assembly != GameAsm && t.Assembly != EngineAsm)
		{
			return false;
		}
		if (typeof(Delegate).IsAssignableFrom(t) || typeof(DXObject).IsAssignableFrom(t) || typeof(DXComponent).IsAssignableFrom(t) || typeof(DXEntity).IsAssignableFrom(t) || typeof(DXEntityTemplate).IsAssignableFrom(t) || typeof(DXPhysicBody).IsAssignableFrom(t) || typeof(DXSystem).IsAssignableFrom(t) || typeof(IDisposable).IsAssignableFrom(t))
		{
			return false;
		}
		string name = t.Name;
		if (name.EndsWith("Params") || name.Contains("Template") || name.Contains("Configuration") || name.Contains("Project"))
		{
			return false;
		}
		if (name.Contains("DXObject") || name.Contains("Scene") || name.Contains("Image") || name.Contains("Atlas") || name.Contains("Sound") || name.Contains("Animation"))
		{
			return false;
		}
		if (t.IsGenericType && t.GetGenericTypeDefinition().Name.StartsWith("DXNode"))
		{
			return false;
		}
		return true;
	}

	private static bool IsNode(object v)
	{
		if (v == null || !v.GetType().IsGenericType || !v.GetType().GetGenericTypeDefinition().Name.StartsWith("DXNode"))
		{
			return v is DXNode;
		}
		return true;
	}

	/// <summary>True for field types DeepState handles (StateSync's plain fields are written apart).</summary>
	public static bool Wanted(Type declared)
	{
		if (!(declared == typeof(string)) && !IsEntityRef(declared) && !typeof(DXEntity).IsAssignableFrom(declared) && !typeof(IList).IsAssignableFrom(declared) && !typeof(IDictionary).IsAssignableFrom(declared) && !IsSet(declared) && !typeof(DXBehaviourData).IsAssignableFrom(declared) && !IsDataClass(declared) && !(declared == typeof(object)))
		{
			if (declared.IsClass && declared.Assembly == GameAsm && !typeof(DXComponent).IsAssignableFrom(declared))
			{
				return !typeof(DXEntity).IsAssignableFrom(declared);
			}
			return false;
		}
		return true;
	}

	private static bool IsSet(Type t)
	{
		if (t.IsGenericType)
		{
			return t.GetGenericTypeDefinition() == typeof(HashSet<>);
		}
		return false;
	}

	/// <summary>Writes a value (see the tags in the class summary). A collection with a skipped element is skipped whole.</summary>
	public static void Write(BinaryWriter w, object v, int depth = 0)
	{
		if (v == null)
		{
			w.Write((byte)0);
			return;
		}
		Type type = v.GetType();
		if (depth > 4)
		{
			w.Write((byte)9);
		}
		else if (v is string value)
		{
			w.Write((byte)2);
			w.Write(value);
		}
		else if (v is DXEntity dXEntity)
		{
			w.Write((byte)3);
			w.Write(dXEntity.ID);
		}
		else if (IsEntityRef(type))
		{
			w.Write((byte)4);
			w.Write((ulong)type.GetProperty("IDEntity").GetValue(v));
		}
		else if (Hud.CommandType != null && Hud.CommandType.IsInstanceOfType(v))
		{
			// 0.12.4: a command (Travel, Attack, ...) is one of the game's shared command objects: by its id, not its fields
			w.Write((byte)13);
			w.Write(Hud.CommandId(v));
		}
		else if (IsNode(v))
		{
			w.Write((byte)10);
			w.Write((uint)v.GetType().GetProperty("ID").GetValue(v));
		}
		else if ((type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr)) || type.IsEnum || (type.IsValueType && StateSync.IsPlain(type)))
		{
			w.Write((byte)1);
			WriteType(w, type);
			StateSync.WriteValue(w, type, v);
		}
		else if (v is Array { Rank: 1 } array)
		{
			List<byte[]> list = (from object x in array
				select Bytes(x, depth + 1)).ToList();
			if (!list.Any((byte[] b) => b[0] == 9))
			{
				w.Write((byte)11);
				WriteType(w, type.GetElementType());
				w.Write(array.Length);
				{
					foreach (byte[] item in list)
					{
						w.Write(item);
					}
					return;
				}
			}
			w.Write((byte)9);
		}
		else if (v is IDictionary dictionary)
		{
			List<(byte[], byte[])> list2 = new List<(byte[], byte[])>();
			foreach (DictionaryEntry item2 in dictionary)
			{
				list2.Add((Bytes(item2.Key, depth + 1), Bytes(item2.Value, depth + 1)));
			}
			if (!list2.Any<(byte[], byte[])>(((byte[] k, byte[] val) x) => x.k[0] == 9 || x.val[0] == 9))
			{
				w.Write((byte)6);
				w.Write(list2.Count);
				{
					foreach (var item3 in list2.OrderBy<(byte[], byte[]), string>(((byte[] k, byte[] val) x) => Convert.ToBase64String(x.k), StringComparer.Ordinal))
					{
						w.Write(item3.Item1.Length);
						w.Write(item3.Item1);
						w.Write(item3.Item2);
					}
					return;
				}
			}
			w.Write((byte)9);
		}
		else if (IsSet(type))
		{
			List<byte[]> list3 = (from object x in (IEnumerable)v
				select Bytes(x, depth + 1)).OrderBy((byte[] b) => Convert.ToBase64String(b), StringComparer.Ordinal).ToList();
			if (!list3.Any((byte[] b) => b[0] == 9))
			{
				w.Write((byte)12);
				w.Write(list3.Count);
				{
					foreach (byte[] item4 in list3)
					{
						w.Write(item4.Length);
						w.Write(item4);
					}
					return;
				}
			}
			w.Write((byte)9);
		}
		else if (v is IList list4 && type.IsGenericType)
		{
			List<byte[]> list5 = (from object x in list4
				select Bytes(x, depth + 1)).ToList();
			if (!list5.Any((byte[] b) => b[0] == 9))
			{
				w.Write((byte)5);
				w.Write(list4.Count);
				{
					foreach (byte[] item5 in list5)
					{
						w.Write(item5);
					}
					return;
				}
			}
			w.Write((byte)9);
		}
		else if (v is DXBehaviourData dXBehaviourData)
		{
			w.Write((byte)8);
			Write(w, dXBehaviourData.InternalData, depth + 1);
			WriteFields(w, v, BehaviourFields(type), depth);
		}
		else if (IsDataClass(type) || (type.IsValueType && !type.IsPrimitive))
		{
			w.Write((byte)7);
			WriteType(w, type);
			WriteFields(w, v, FieldsOf(type), depth);
		}
		else
		{
			w.Write((byte)9);
		}
	}

	private static void WriteFields(BinaryWriter w, object v, FieldInfo[] fs, int depth)
	{
		w.Write(fs.Length);
		foreach (FieldInfo fieldInfo in fs)
		{
			object v2;
			try
			{
				v2 = fieldInfo.GetValue(v);
			}
			catch
			{
				v2 = null;
			}
			if (typeof(Delegate).IsAssignableFrom(fieldInfo.FieldType))
			{
				w.Write((byte)9);
			}
			else
			{
				Write(w, v2, depth + 1);
			}
		}
	}

	/// <summary>A value's bytes (also used to compare values: equal bytes = equal state).</summary>
	public static byte[] Bytes(object v, int depth = 0)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
		Write(binaryWriter, v, depth);
		binaryWriter.Flush();
		return memoryStream.ToArray();
	}

	/// <summary>A type as its assembly (1 game, 2 engine, 0 framework) and full name.
	/// <para>0.14.0: a plain game type goes by its decompiled name (kind 3), which is the same on GOG and Steam; generic
	/// and array game types still go by their runtime name (kind 1).</para></summary>
	private static void WriteType(BinaryWriter w, Type t)
	{
		if (t.Assembly == GameAsm && !t.IsGenericType && !t.IsArray && G.ReadableTypeName(t) != null)
		{
			w.Write((byte)3);
			w.Write(G.ReadableTypeName(t));
			return;
		}
		w.Write((byte)((t.Assembly == GameAsm) ? 1 : ((t.Assembly == EngineAsm) ? 2 : 0)));
		w.Write(t.FullName);
	}

	private static Type ReadType(BinaryReader r)
	{
		byte b = r.ReadByte();
		string text = r.ReadString();
		if (b == 3)
		{
			return G.TypeByNeutralName(text);
		}
		return (b switch
		{
			2 => EngineAsm, 
			1 => GameAsm, 
			_ => typeof(object).Assembly, 
		}).GetType(text) ?? Type.GetType(text) ?? typeof(Point).Assembly.GetType(text);
	}

	/// <summary>
	/// Reads a value for a field of type <paramref name="declared"/> whose current value is <paramref name="existing"/>.
	/// Returns the value to set, or <see cref="Keep"/> to leave the field as it is.
	/// </summary>
	public static object Read(BinaryReader r, Type declared, object existing)
	{
		byte b = r.ReadByte();
		Type type;
		int num;
		int num2;
		bool flag;
		object obj4;
		switch (b)
		{
		case 0:
			return null;
		case 9:
			return Keep;
		case 13:
		{
			int id = r.ReadInt32();
			object cmd = null;
			try
			{
				cmd = Hud.CommandFromId(id, (Owner != null) ? new DXEntity[1] { Owner } : null);
			}
			catch
			{
			}
			return cmd ?? Keep;
		}
		case 2:
			return r.ReadString();
		case 3:
		{
			ulong num4 = r.ReadUInt64();
			if (num4 == 0L)
			{
				return null;
			}
			return DXGame.Current.GetEntityByID(num4) ?? Keep;
		}
		case 4:
		{
			ulong num3 = r.ReadUInt64();
			Type obj2 = existing?.GetType() ?? declared;
			object obj3 = Activator.CreateInstance(obj2);
			obj2.GetProperty("IDEntity").SetValue(obj3, num3);
			return obj3;
		}
		case 10:
		{
			uint key = r.ReadUInt32();
			if (!DXNode.DicNodeByID.TryGetValue(key, out var value))
			{
				return Keep;
			}
			return value;
		}
		case 1:
		{
			Type t = ReadType(r);
			return StateSync.ReadValue(r, t);
		}
		case 11:
		{
			Type type3 = ReadType(r);
			int num7 = r.ReadInt32();
			Array array = Array.CreateInstance(type3, num7);
			for (int m = 0; m < num7; m++)
			{
				object obj8 = Read(r, type3, null);
				if (obj8 != Keep)
				{
					array.SetValue(obj8, m);
				}
			}
			return array;
		}
		case 5:
		{
			int num5 = r.ReadInt32();
			IList list = existing as IList;
			// No list here and none can be made: read past the elements and keep the field.
			if (list == null && !Creatable(declared, typeof(IList)))
			{
				for (int i = 0; i < num5; i++)
				{
					Read(r, typeof(object), null);
				}
				return Keep;
			}
			if (list == null)
			{
				list = (IList)Activator.CreateInstance(declared);
			}
			Type declared2 = (list.GetType().IsGenericType ? list.GetType().GetGenericArguments()[0] : typeof(object));
			List<object> list2 = list.Cast<object>().ToList();
			List<object> list3 = new List<object>(num5);
			bool flag2 = true;
			for (int j = 0; j < num5; j++)
			{
				object obj5 = Read(r, declared2, (j < list2.Count) ? list2[j] : null);
				if (obj5 == Keep)
				{
					if (j < list2.Count)
					{
						obj5 = list2[j];
					}
					else
					{
						flag2 = false;
					}
				}
				list3.Add(obj5);
			}
			if (!flag2)
			{
				return Keep;
			}
			list.Clear();
			{
				foreach (object item3 in list3)
				{
					list.Add(item3);
				}
				return list;
			}
		}
		case 12:
		{
			int num6 = r.ReadInt32();
			Type type2 = existing?.GetType() ?? declared;
			if (!IsSet(type2))
			{
				for (int k = 0; k < num6; k++)
				{
					r.ReadBytes(r.ReadInt32());
				}
				return Keep;
			}
			object obj6 = existing ?? Activator.CreateInstance(type2);
			Type declared3 = type2.GetGenericArguments()[0];
			MethodInfo method = type2.GetMethod("Add");
			List<object> list4 = new List<object>(num6);
			bool flag3 = true;
			for (int l = 0; l < num6; l++)
			{
				object obj7 = Read(new BinaryReader(new MemoryStream(r.ReadBytes(r.ReadInt32()))), declared3, null);
				if (obj7 == Keep || obj7 == null)
				{
					flag3 = false;
				}
				else
				{
					list4.Add(obj7);
				}
			}
			if (!flag3)
			{
				return Keep;
			}
			type2.GetMethod("Clear").Invoke(obj6, null);
			{
				foreach (object item4 in list4)
				{
					method.Invoke(obj6, new object[1] { item4 });
				}
				return obj6;
			}
		}
		case 6:
		{
			int num8 = r.ReadInt32();
			Type type4 = existing?.GetType() ?? declared;
			IDictionary dictionary = (existing as IDictionary) ?? (Creatable(type4, typeof(IDictionary)) ? ((IDictionary)Activator.CreateInstance(type4)) : null);
			Type[] array2 = ((dictionary?.GetType() ?? type4).IsGenericType ? (dictionary?.GetType() ?? type4).GetGenericArguments() : new Type[2]
			{
				typeof(object),
				typeof(object)
			});
			Dictionary<object, object> dictionary2 = new Dictionary<object, object>();
			if (dictionary != null)
			{
				foreach (DictionaryEntry item5 in dictionary)
				{
					if (item5.Key != null)
					{
						dictionary2[item5.Key] = item5.Value;
					}
				}
			}
			List<(object, object)> list5 = new List<(object, object)>(num8);
			bool flag4 = dictionary != null;
			for (int n = 0; n < num8; n++)
			{
				object obj9 = Read(new BinaryReader(new MemoryStream(r.ReadBytes(r.ReadInt32()))), array2[0], null);
				object value2 = null;
				bool flag5 = obj9 != null && obj9 != Keep && dictionary2.TryGetValue(obj9, out value2);
				object obj10 = Read(r, array2[1], value2);
				if (obj9 == null || obj9 == Keep)
				{
					flag4 = false;
					continue;
				}
				if (obj10 == Keep)
				{
					if (!flag5)
					{
						flag4 = false;
						continue;
					}
					obj10 = value2;
				}
				list5.Add((obj9, obj10));
			}
			if (!flag4)
			{
				return Keep;
			}
			dictionary.Clear();
			{
				foreach (var item6 in list5)
				{
					object item = item6.Item1;
					object item2 = item6.Item2;
					dictionary[item] = item2;
				}
				return dictionary;
			}
		}
		case 8:
		{
			object obj = Read(r, typeof(DXBehaviourData.SerializableData), null);
			DXBehaviourData dXBehaviourData = existing as DXBehaviourData;
			if (dXBehaviourData != null && obj is DXBehaviourData.SerializableData internalData)
			{
				dXBehaviourData.InternalData = internalData;
			}
			FieldInfo[] fs = ((dXBehaviourData != null) ? BehaviourFields(dXBehaviourData.GetType()) : null);
			ReadFields(r, dXBehaviourData, fs);
			return dXBehaviourData ?? Keep;
		}
		case 7:
			type = ReadType(r);
			if (existing != null)
			{
				num = ((existing.GetType() == type) ? 1 : 0);
				if (num != 0)
				{
					goto IL_0644;
				}
			}
			else
			{
				num = 0;
			}
			if (!(type != null))
			{
				goto IL_0644;
			}
			num2 = (type.IsValueType ? 1 : 0);
			goto IL_0645;
		default:
			{
				throw new InvalidDataException("bad deep-state tag " + b);
			}
			IL_0644:
			num2 = 0;
			goto IL_0645;
			IL_0645:
			flag = (byte)num2 != 0;
			obj4 = ((num != 0) ? existing : (flag ? Activator.CreateInstance(type) : null));
			ReadFields(r, obj4, (obj4 != null) ? FieldsOf(type) : null);
			return obj4 ?? Keep;
		}
	}

	/// <summary>Reads a data object's fields onto <paramref name="obj"/> (fields are matched by position).</summary>
	private static void ReadFields(BinaryReader r, object obj, FieldInfo[] fs)
	{
		int num = r.ReadInt32();
		for (int i = 0; i < num; i++)
		{
			FieldInfo fieldInfo = ((fs != null && i < fs.Length) ? fs[i] : null);
			object obj2 = null;
			if (fieldInfo != null && obj != null)
			{
				try
				{
					obj2 = fieldInfo.GetValue(obj);
				}
				catch
				{
				}
			}
			object obj4 = Read(r, fieldInfo?.FieldType ?? typeof(object), obj2);
			if (fieldInfo == null || obj == null || obj4 == Keep || (fieldInfo.IsInitOnly && obj.GetType().IsValueType))
			{
				continue;
			}
			try
			{
				if (obj4 != obj2)
				{
					fieldInfo.SetValue(obj, obj4);
				}
			}
			catch
			{
			}
		}
	}

	/// <summary>True if <see cref="Read"/> said "keep the current value".</summary>
	public static bool IsKeep(object v)
	{
		return v == Keep;
	}

	/// <summary>A concrete type with a parameterless constructor that implements <paramref name="iface"/>.</summary>
	private static bool Creatable(Type t, Type iface)
	{
		if (t != null && !t.IsAbstract && !t.IsInterface && iface.IsAssignableFrom(t))
		{
			return t.GetConstructor(Type.EmptyTypes) != null;
		}
		return false;
	}
}
