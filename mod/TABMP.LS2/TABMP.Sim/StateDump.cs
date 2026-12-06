using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// A readable dump of every shared unit's fields (one text per unit: "field=value" lines, objects followed a few levels
/// deep). Two PCs' dumps compared line by line show exactly which fields of which units differ - the core of the desync
/// report and of the repair, which uses it to find the units to send.
/// </summary>
public static class StateDump
{
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo[]> _fields = new System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo[]>();

	internal static FieldInfo[] FieldsOf(Type t)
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
			// 0.20.1: a farm's crop list holds this PC's own objects (see Crops) - not compared or copied
			value = list.Where((FieldInfo x) => !typeof(Delegate).IsAssignableFrom(x.FieldType) && !typeof(DXObject).IsAssignableFrom(x.FieldType) && !Crops.IsCropList(x)).ToArray();
			return _fields.GetOrAdd(t, value);
		}
	}

	private static string Name(Type t)
	{
		return G.ReadableTypeName(t) ?? t.Name;   // the same on both builds for mapped types
	}

	/// <summary>A value as text: floats with "R" (round-trip, exact), references as "ref#id", collections and objects a few levels deep.</summary>
	internal static string Fmt(object v, int depth = 0)
	{
		if (v == null)
		{
			return "null";
		}
		if (!(v is float))
		{
			if (!(v is double))
			{
				if (!(v is string text))
				{
					if (v is PointF)
					{
						PointF pointF = (PointF)v;
						return Fmt(pointF.X) + "," + Fmt(pointF.Y);
					}
					if (v is SizeF)
					{
						SizeF sizeF = (SizeF)v;
						return Fmt(sizeF.Width) + "x" + Fmt(sizeF.Height);
					}
					if (v is RectangleF)
					{
						RectangleF rectangleF = (RectangleF)v;
						return Fmt(rectangleF.X) + "," + Fmt(rectangleF.Y) + "," + Fmt(rectangleF.Width) + "," + Fmt(rectangleF.Height);
					}
					if (!(v is DXEntity dXEntity))
					{
						if (!(v is DXComponent))
						{
							if (v is Type t)
							{
								return Name(t);
							}
							Type type = v.GetType();
							if (type.IsPrimitive || type.IsEnum)
							{
								return Convert.ToString(v, CultureInfo.InvariantCulture);
							}
							if (type == typeof(Point) || type == typeof(Size) || type == typeof(Rectangle) || type == typeof(Color))
							{
								return v.ToString();
							}
							if (type.IsGenericType && type.GetGenericTypeDefinition().Name.StartsWith("Nullable"))
							{
								return v.ToString();
							}
							if (type.Name.StartsWith("DXEntityRef"))
							{
								PropertyInfo property = type.GetProperty("IDEntity");
								if (!(property != null))
								{
									return "ref";
								}
								return "ref#" + ((ulong)property.GetValue(v)).ToString("X");
							}
							if (v is ICollection collection)
							{
								return Name(type) + "[" + collection.Count + "]";
							}
							if (type.IsValueType && depth < 1)
							{
								return "{" + string.Join(" ", from f in FieldsOf(type).Take(12)
									select G.FieldLabel(f) + "=" + Fmt(f.GetValue(v), depth + 1)) + "}";
							}
							if (type.IsValueType)
							{
								return v.ToString();
							}
							return Name(type);
						}
						return "comp";
					}
					return "#" + dXEntity.ID.ToString("X");
				}
				return "\"" + ((text.Length > 40) ? text.Substring(0, 40) : text) + "\"";
			}
			return ((double)v).ToString("R", CultureInfo.InvariantCulture);
		}
		return ((float)v).ToString("R", CultureInfo.InvariantCulture);
	}

	/// <summary>Every shared unit's dump, by id (about 0.5 s for 9k units). The game logic must be stopped.</summary>
	public static Dictionary<ulong, string> Take()
	{
		Dictionary<ulong, string> dictionary = new Dictionary<ulong, string>();
		DXGame current = DXGame.Current;
		foreach (DXEntity item in Engine.Entities(current).ToList())
		{
			if (item == null || item.Disposed || SimContext.IsPrivate(item.ID) || !Hud.ZXEntityType.IsInstanceOfType(item))
			{
				continue;
			}
			StringBuilder stringBuilder = new StringBuilder();
			stringBuilder.Append(Name(item.GetType())).Append(" pos=").Append(Fmt(item.Position))
				.Append('\n');
			FieldInfo[] array = FieldsOf(item.GetType());
			foreach (FieldInfo fieldInfo in array)
			{
				string value;
				try
				{
					value = Fmt(fieldInfo.GetValue(item));
				}
				catch (Exception ex)
				{
					value = "!" + ex.GetType().Name;
				}
				stringBuilder.Append("  ").Append(G.FieldLabel(fieldInfo)).Append('=')
					.Append(value)
					.Append('\n');
			}
			List<DXComponent> components = item.Components;
			if (components != null)
			{
				foreach (DXComponent item2 in components)
				{
					if (item2 == null)
					{
						continue;
					}
					string value2 = Name(item2.GetType());
					array = FieldsOf(item2.GetType());
					foreach (FieldInfo fieldInfo2 in array)
					{
						if (!(fieldInfo2.Name == "_Entity"))
						{
							string value3;
							try
							{
								value3 = Fmt(fieldInfo2.GetValue(item2));
							}
							catch (Exception ex2)
							{
								value3 = "!" + ex2.GetType().Name;
							}
							stringBuilder.Append("  [").Append(value2).Append("] ")
								.Append(G.FieldLabel(fieldInfo2))
								.Append('=')
								.Append(value3)
								.Append('\n');
						}
					}
				}
			}
			dictionary[item.ID] = stringBuilder.ToString();
		}
		return dictionary;
	}

	/// <summary>A dump compressed for sending (about 1-2 MB for 9k units).</summary>
	public static byte[] Pack(Dictionary<ulong, string> d)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using (GZipStream output = new GZipStream(memoryStream, CompressionLevel.Optimal, leaveOpen: true))
		{
			using BinaryWriter binaryWriter = new BinaryWriter(output, Encoding.UTF8);
			binaryWriter.Write(d.Count);
			foreach (KeyValuePair<ulong, string> item in d)
			{
				binaryWriter.Write(item.Key);
				binaryWriter.Write(item.Value);
			}
		}
		return memoryStream.ToArray();
	}

	public static Dictionary<ulong, string> Unpack(byte[] b)
	{
		Dictionary<ulong, string> dictionary = new Dictionary<ulong, string>();
		using GZipStream input = new GZipStream(new MemoryStream(b), CompressionMode.Decompress);
		using BinaryReader binaryReader = new BinaryReader(input, Encoding.UTF8);
		int num = binaryReader.ReadInt32();
		for (int i = 0; i < num; i++)
		{
			dictionary[binaryReader.ReadUInt64()] = binaryReader.ReadString();
		}
		return dictionary;
	}

	/// <summary>Lines that differ between any two PCs without meaning a desync: list indexes, selection, sprites, and references to either PC's local objects.</summary>
	private static bool Noise(string l)
	{
		if (!l.Contains("_Index=") && !l.Contains("[ZX.Components.CSelectable]") && !l.Contains("[ZX.Components.CSprite]") && !l.Contains("ref#7FFFFFFD"))
		{
			return l.Contains("ref#7FFFFFFC");
		}
		return true;
	}

	/// <summary>The report of two dumps: how many units differ, the fields that differ most often, then each differing unit's differing lines (mine / theirs).</summary>
	public static string Diff(Dictionary<ulong, string> mine, Dictionary<ulong, string> theirs, int maxEntities = 25)
	{
		StringBuilder stringBuilder = new StringBuilder();
		int num = 0;
		int num2 = 0;
		Dictionary<string, int> dictionary = new Dictionary<string, int>();
		foreach (KeyValuePair<ulong, string> item in from k in mine
			orderby (!Moved(k)) ? 1 : 0, k.Key
			select k)
		{
			if (!theirs.TryGetValue(item.Key, out var value))
			{
				num2++;
				if (num++ < maxEntities)
				{
					stringBuilder.Append("only mine #").Append(item.Key.ToString("X")).Append(' ')
						.Append(item.Value.Split('\n')[0])
						.Append('\n');
				}
			}
			else
			{
				if (value == item.Value)
				{
					continue;
				}
				string[] array = (from l in item.Value.Split('\n')
					where !Noise(l)
					select l).ToArray();
				string[] array2 = (from l in value.Split('\n')
					where !Noise(l)
					select l).ToArray();
				if (array.SequenceEqual(array2))
				{
					continue;
				}
				num2++;
				HashSet<string> setB = new HashSet<string>(array2);
				HashSet<string> setA = new HashSet<string>(array);
				List<string> list = array.Where((string l) => !setB.Contains(l)).ToList();
				List<string> list2 = array2.Where((string l) => !setA.Contains(l)).ToList();
				foreach (string item2 in list)
				{
					string key = array[0].Split(' ')[0] + " :: " + item2.Split('=')[0].Trim();
					dictionary.TryGetValue(key, out var value2);
					dictionary[key] = value2 + 1;
				}
				if (num++ < maxEntities)
				{
					stringBuilder.Append("#").Append(item.Key.ToString("X")).Append(' ')
						.Append(array[0])
						.Append('\n');
					for (int i = 0; i < Math.Max(list.Count, list2.Count) && i < 40; i++)
					{
						stringBuilder.Append("    mine:   ").Append((i < list.Count) ? list[i].Trim() : "").Append('\n')
							.Append("    theirs: ")
							.Append((i < list2.Count) ? list2[i].Trim() : "")
							.Append('\n');
					}
				}
			}
		}
		foreach (KeyValuePair<ulong, string> their in theirs)
		{
			if (!mine.ContainsKey(their.Key))
			{
				num2++;
				if (num++ < maxEntities)
				{
					stringBuilder.Append("only theirs #").Append(their.Key.ToString("X")).Append(' ')
						.Append(their.Value.Split('\n')[0])
						.Append('\n');
				}
			}
		}
		stringBuilder.Insert(0, $"Deep state diff: {num2} of {mine.Count}/{theirs.Count} entities differ\nmost common differing fields: " + string.Join("; ", from k in dictionary.OrderByDescending((KeyValuePair<string, int> k) => k.Value).Take(20)
			select k.Key + " x" + k.Value) + "\n");
		return stringBuilder.ToString();
		bool Moved(KeyValuePair<ulong, string> k)
		{
			if (theirs.TryGetValue(k.Key, out var value3))
			{
				return value3.Split('\n')[0] != k.Value.Split('\n')[0];
			}
			return false;
		}
	}

	/// <summary>A count of every unit type plus a hash of all types and positions - a quick "is this the same map" check after a load.</summary>
	public static (ulong hash, string summary) Census()
	{
		List<(string, uint, uint)> list = new List<(string, uint, uint)>();
		foreach (DXEntity item3 in Engine.Entities(DXGame.Current))
		{
			if (item3 != null && !item3.Disposed && Hud.ZXEntityType.IsInstanceOfType(item3))
			{
				PointF position = item3.Position;
				list.Add((Name(item3.GetType()), BitConverter.ToUInt32(BitConverter.GetBytes(position.X), 0), BitConverter.ToUInt32(BitConverter.GetBytes(position.Y), 0)));
			}
		}
		list.Sort(delegate((string t, uint x, uint y) a, (string t, uint x, uint y) b)
		{
			int num2 = string.CompareOrdinal(a.t, b.t);
			if (num2 != 0)
			{
				return num2;
			}
			num2 = a.x.CompareTo(b.x);
			return (num2 == 0) ? a.y.CompareTo(b.y) : num2;
		});
		ulong num = 1469598103934665603uL;
		foreach (var item4 in list)
		{
			string item = item4.Item1;
			foreach (char c in item)
			{
				num = (num ^ c) * 1099511628211L;
			}
			num = (num ^ item4.Item2) * 1099511628211L;
			num = (num ^ item4.Item3) * 1099511628211L;
		}
		string item2 = string.Join(",", from r in list
			group r by r.Item1 into gr
			select gr.Key.Replace("ZX.Entities.", "") + "=" + gr.Count());
		return (hash: num, summary: item2);
	}
}
