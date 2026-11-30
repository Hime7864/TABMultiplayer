using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// Hashes of every field of every shared unit for the last 30 ticks (--verbose), so that after a desync each player
/// can send the other the field hashes of the differing units and the report can name the fields that differ.
/// Fields only the drawing writes are left out.
/// </summary>
public static class FieldTrace
{
	/// <summary>Ticks kept.</summary>
	private const int Keep = 30;

	private static readonly object _lock = new object();

	/// <summary>For each kept tick: each unit's field hashes, in <see cref="Layout"/> order; <see cref="_order"/> drops the oldest.</summary>
	private static readonly Dictionary<long, Dictionary<ulong, ulong[]>> _ticks = new Dictionary<long, Dictionary<ulong, ulong[]>>();

	private static readonly Queue<long> _order = new Queue<long>();

	/// <summary>The IDEntity property of each DXEntityRef type (an entity reference is hashed as the id it points to).</summary>
	private static readonly Dictionary<Type, PropertyInfo> _refId = new Dictionary<Type, PropertyInfo>();

	/// <summary>Stops recording (after a desync, so the ticks around it are kept).</summary>
	public static volatile bool Frozen;

	/// <summary>CSprite fields that only the drawing writes (see <see cref="RenderOnly"/>).</summary>
	private static HashSet<FieldInfo> _renderOnly;

	/// <summary>Forgets every tick and unfreezes.</summary>
	public static void Clear()
	{
		lock (_lock)
		{
			_ticks.Clear();
			_order.Clear();
			Frozen = false;
		}
	}

	/// <summary>
	/// A hash of a field value that is the same on every PC: numbers by their bits, entities and entity references by
	/// id, enums by value, other objects by their <see cref="DeepState"/> bytes (or, nested, their fields up to depth 3).
	/// Delegates and engine objects are not followed.
	/// </summary>
	internal static ulong H(object v, int depth = 0)
	{
		if (v == null)
		{
			return 40503uL;
		}
		if (!(v is float value))
		{
			if (!(v is double value2))
			{
				if (!(v is int num))
				{
					if (!(v is uint num2))
					{
						if (v is long)
						{
							return (ulong)(long)v;
						}
						if (v is ulong)
						{
							return (ulong)v;
						}
						if (!(v is bool))
						{
							if (!(v is byte b))
							{
								if (!(v is short num3))
								{
									if (!(v is PointF pointF))
									{
										if (!(v is Point point))
										{
											if (!(v is string s))
											{
												if (!(v is DXEntity dXEntity))
												{
													if (!(v is DXComponent))
													{
														if (v is Delegate)
														{
															return 222uL;
														}
														Type type = v.GetType();
														if (type.IsEnum)
														{
															return Convert.ToUInt64(Convert.ToInt64(v));
														}
														if (type.Name.StartsWith("DXEntityRef"))
														{
															PropertyInfo value3;
															lock (_refId)
															{
																if (!_refId.TryGetValue(type, out value3))
																{
																	value3 = (_refId[type] = type.GetProperty("IDEntity"));
																}
															}
															if (!(value3 != null))
															{
																return 239uL;
															}
															return (ulong)value3.GetValue(v);
														}
														if (depth == 0 && !(v is DXObject) && !(v is DXComponent) && !(v is Delegate))
														{
															try
															{
																byte[] array = DeepState.Bytes(v);
																if (array.Length != 1 || array[0] != 9)
																{
																	ulong num4 = 14695981039346656037uL;
																	byte[] array2 = array;
																	foreach (byte b2 in array2)
																	{
																		num4 = (num4 ^ b2) * 1099511628211L;
																	}
																	return num4;
																}
															}
															catch
															{
															}
														}
														if (v is ICollection collection)
														{
															return 49169uL + (ulong)collection.Count;
														}
														if (type.IsValueType)
														{
															if (depth > 3)
															{
																return 5uL;
															}
															ulong num5 = 14695981039346656037uL;
															FieldInfo[] array3 = StateSync.StructFields(type);
															foreach (FieldInfo fieldInfo in array3)
															{
																num5 = (num5 ^ H(fieldInfo.GetValue(v), depth + 1)) * 1099511628211L;
															}
															return num5;
														}
														return 11uL;
													}
													return 192uL;
												}
												return dXEntity.ID;
											}
											return (ulong)Checksum.StableHash(s);
										}
										return ((ulong)(uint)point.X << 32) ^ (uint)point.Y;
									}
									return ((ulong)(uint)BitConverter.ToInt32(BitConverter.GetBytes(pointF.X), 0) << 32) ^ (uint)BitConverter.ToInt32(BitConverter.GetBytes(pointF.Y), 0);
								}
								return (ushort)num3;
							}
							return b;
						}
						if (!(bool)v)
						{
							return 2uL;
						}
						return 1uL;
					}
					return num2;
				}
				return (uint)num;
			}
			return (ulong)BitConverter.DoubleToInt64Bits(value2);
		}
		return (uint)BitConverter.ToInt32(BitConverter.GetBytes(value), 0);
	}

	/// <summary>True for the sprite's animation fields, which change as frames are drawn and so differ between PCs.</summary>
	private static bool RenderOnly(FieldInfo f)
	{
		if (_renderOnly == null)
		{
			HashSet<FieldInfo> hashSet = new HashSet<FieldInfo>();
			string[] array = new string[8] { "float_0", "int_0", "dxatlasImageInfo_0", "rectangle_0", "pointF_1", "float_4", "float_1", "float_2" };
			foreach (string text in array)
			{
				try
				{
					FieldInfo fieldInfo = G.F("ZX.Components.CSprite::" + text);
					if (fieldInfo != null)
					{
						hashSet.Add(fieldInfo);
					}
				}
				catch
				{
				}
			}
			_renderOnly = hashSet;
		}
		return _renderOnly.Contains(f);
	}

	/// <summary>Every field of a unit and of its components, in a fixed order (the same layout on every PC).</summary>
	internal static IEnumerable<(object owner, FieldInfo f, string name)> Layout(DXEntity e)
	{
		FieldInfo[] array = StateDump.FieldsOf(e.GetType());
		foreach (FieldInfo fieldInfo in array)
		{
			yield return (owner: e, f: fieldInfo, name: fieldInfo.Name);
		}
		List<DXComponent> components = e.Components;
		if (components == null)
		{
			yield break;
		}
		foreach (DXComponent c in components)
		{
			if (c == null)
			{
				continue;
			}
			string cn = G.ReadableTypeName(c.GetType()) ?? c.GetType().Name;
			if (cn == "ZX.Components.CTransparentIfNearUnits")
			{
				continue;
			}
			array = StateDump.FieldsOf(c.GetType());
			foreach (FieldInfo fieldInfo2 in array)
			{
				if (fieldInfo2.Name != "_Entity" && !RenderOnly(fieldInfo2))
				{
					yield return (owner: c, f: fieldInfo2, name: "[" + cn + "] " + fieldInfo2.Name);
				}
			}
		}
	}

	/// <summary>Records a tick's field hashes.</summary>
	public static void Record(long tick, List<DXEntity> shared)
	{
		if (Frozen)
		{
			return;
		}
		Dictionary<ulong, ulong[]> dictionary = new Dictionary<ulong, ulong[]>(shared.Count);
		List<ulong> list = new List<ulong>(256);
		foreach (DXEntity item2 in shared)
		{
			if (item2.Disposed)
			{
				continue;
			}
			list.Clear();
			foreach (var (obj, fieldInfo, _) in Layout(item2))
			{
				ulong item;
				try
				{
					item = H(fieldInfo.GetValue(obj));
				}
				catch
				{
					item = 2989uL;
				}
				list.Add(item);
			}
			DXPhysicBody body = item2.Body;
			bool flag = body != null && body.Handle != IntPtr.Zero;
			list.Add(flag ? H(body.PhysicPosition) : 0);
			list.Add(flag ? H(body.PhysicVelocity) : 0);
			dictionary[item2.ID] = list.ToArray();
		}
		lock (_lock)
		{
			_ticks[tick] = dictionary;
			_order.Enqueue(tick);
			while (_order.Count > 30)
			{
				_ticks.Remove(_order.Dequeue());
			}
		}
	}

	/// <summary>The kept field hashes of the given units (to send to the other player).</summary>
	public static byte[] Export(IList<ulong> ids)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
		lock (_lock)
		{
			binaryWriter.Write(_ticks.Count);
			foreach (KeyValuePair<long, Dictionary<ulong, ulong[]>> tick in _ticks)
			{
				binaryWriter.Write(tick.Key);
				List<ulong> list = ids.Where(tick.Value.ContainsKey).ToList();
				binaryWriter.Write(list.Count);
				foreach (ulong item in list)
				{
					ulong[] array = tick.Value[item];
					binaryWriter.Write(item);
					binaryWriter.Write(array.Length);
					ulong[] array2 = array;
					foreach (ulong value in array2)
					{
						binaryWriter.Write(value);
					}
				}
			}
		}
		binaryWriter.Flush();
		return memoryStream.ToArray();
	}

	/// <summary>Compares the other player's exported hashes with this PC's: the first tick and fields that differ.</summary>
	public static string Diff(byte[] theirsBytes)
	{
		BinaryReader binaryReader = new BinaryReader(new MemoryStream(theirsBytes));
		Dictionary<long, Dictionary<ulong, ulong[]>> dictionary = new Dictionary<long, Dictionary<ulong, ulong[]>>();
		int num = binaryReader.ReadInt32();
		for (int i = 0; i < num; i++)
		{
			long key = binaryReader.ReadInt64();
			int num2 = binaryReader.ReadInt32();
			Dictionary<ulong, ulong[]> dictionary2 = new Dictionary<ulong, ulong[]>();
			for (int j = 0; j < num2; j++)
			{
				ulong key2 = binaryReader.ReadUInt64();
				int num3 = binaryReader.ReadInt32();
				ulong[] array = new ulong[num3];
				for (int l = 0; l < num3; l++)
				{
					array[l] = binaryReader.ReadUInt64();
				}
				dictionary2[key2] = array;
			}
			dictionary[key] = dictionary2;
		}
		StringBuilder stringBuilder = new StringBuilder("Field trace (first tick each field diverged; 'at load' = already different before the first tick):\n");
		Dictionary<long, Dictionary<ulong, ulong[]>> dictionary3;
		lock (_lock)
		{
			dictionary3 = new Dictionary<long, Dictionary<ulong, ulong[]>>(_ticks);
		}
		List<long> ticks = (from t in dictionary.Keys.Where(dictionary3.ContainsKey)
			orderby t
			select t).ToList();
		if (ticks.Count == 0)
		{
			return stringBuilder.Append("  no overlapping ticks\n").ToString();
		}
		foreach (ulong item in (from x in dictionary.Values.SelectMany((Dictionary<ulong, ulong[]> d) => d.Keys).Distinct()
			orderby x
			select x).ToList())
		{
			DXEntity entityByID = DXGame.Current.GetEntityByID(item);
			List<string> names = ((entityByID != null) ? (from x in Layout(entityByID)
				select x.name).Concat(new string[2] { "(physics body position)", "(physics body velocity)" }).ToList() : null);
			string arg = ((entityByID != null) ? (G.ReadableTypeName(entityByID.GetType()) ?? entityByID.GetType().Name) : "?");
			Dictionary<int, long> dictionary4 = new Dictionary<int, long>();
			foreach (long item2 in ticks)
			{
				if (!dictionary3[item2].TryGetValue(item, out var value) || !dictionary[item2].TryGetValue(item, out var value2))
				{
					continue;
				}
				if (value.Length != value2.Length)
				{
					if (!dictionary4.ContainsKey(-1))
					{
						dictionary4[-1] = item2;
					}
					continue;
				}
				for (int m = 0; m < value.Length; m++)
				{
					if (value[m] != value2[m] && !dictionary4.ContainsKey(m))
					{
						dictionary4[m] = item2;
					}
				}
			}
			stringBuilder.Append($"  {arg}#{item:X}:\n");
			List<int> list = (from kv in dictionary4
				where kv.Value == ticks[0]
				select kv.Key).ToList();
			foreach (KeyValuePair<int, long> item3 in (from kv in dictionary4
				where kv.Value != ticks[0]
				orderby kv.Value
				select kv).Take(25))
			{
				stringBuilder.Append(string.Format("    tick {0}: {1}\n", item3.Value, (item3.Key < 0) ? "field layout" : ((names != null && item3.Key < names.Count) ? names[item3.Key] : ("field " + item3.Key))));
			}
			if (list.Count > 0)
			{
				stringBuilder.Append(((ticks[0] < 0) ? "    at load: " : ("    before tick " + ticks[0] + ": ")) + string.Join(", ", from k in list.Take(15)
					select (k >= 0) ? ((names == null || k >= names.Count) ? ("#" + k) : names[k]) : "layout") + "\n");
			}
		}
		return stringBuilder.ToString();
	}
}
