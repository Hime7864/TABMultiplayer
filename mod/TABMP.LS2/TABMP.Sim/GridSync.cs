using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Net;

namespace TABMP.Sim;

/// <summary>
/// The world grid: per-cell bit masks (what is in each cell: walls, buildings, blockers) that path finding and
/// placement read, plus the terrain resource map (which resource each cell gives a building next to it). A loaded save
/// can rebuild them slightly differently from the running game (the order things were added), so the host sends its
/// grids with the start state and the client takes them (grid.bin). The resource map is also frozen once the game runs,
/// because the game's own visuals write to it.
/// </summary>
public static class GridSync
{
	/// <summary>"TRC1": marks the resource map section at the end of grid.bin (older files don't have it).</summary>
	private const int ResourceMagic = 826495572;

	private static Type _cls53;

	/// <summary>While frozen, CTerrainResource's writes to the resource map are blocked (they come from drawing).</summary>
	public static volatile bool ResourcesFrozen;

	public static long ResourceWritesBlocked;

	/// <summary>Class53 (the resource system)'s TerrainResourceCells.</summary>
	private static Array ResourceCells()
	{
		if (_cls53 == null)
		{
			_cls53 = G.T("Class53");
		}
		object obj = G.M("Class53::smethod_1").Invoke(null, null);
		if (obj != null)
		{
			return _cls53.GetProperty("TerrainResourceCells").GetValue(obj) as Array;
		}
		return null;
	}

	public static void Patch(Harmony h)
	{
		h.Patch(G.M("ZX.Components.CTerrainResource::method_2"), new HarmonyMethod(typeof(GridSync), "ResourceWrite_Prefix"));
		h.Patch(G.M("Class53::method_0"), null, new HarmonyMethod(typeof(GridSync), "ResourceInit_Postfix"));
	}

	private static bool ResourceWrite_Prefix()
	{
		if (!ResourcesFrozen)
		{
			return true;
		}
		Interlocked.Increment(ref ResourceWritesBlocked);
		return false;
	}

	/// <summary>A new level made its resource map: unfrozen until the start state is captured.</summary>
	private static void ResourceInit_Postfix()
	{
		if (ResourcesFrozen || ResourceWritesBlocked > 0)
		{
			Log.Info($"Terrain resource map: a new level - unfrozen ({ResourceWritesBlocked} writes from the visuals blocked while frozen)");
		}
		ResourcesFrozen = false;
		ResourceWritesBlocked = 0L;
	}

	public static void FreezeResources(string why)
	{
		ResourcesFrozen = true;
		Log.Info("Terrain resource map frozen (" + why + ")");
	}

	/// <summary>A hash of the resource map (for the log).</summary>
	public static ulong ResourceHash()
	{
		Array array = ResourceCells();
		return array == null ? 0uL : ResourceHash(array, 1469598103934665603uL);
	}

	private static ulong ResourceHash(Array array, ulong num)
	{
		foreach (object item in array)
		{
			num = (num ^ (ulong)Convert.ToInt32(item)) * 1099511628211L;
		}
		return num;
	}

	/// <summary>DXWorldGrid's grids, one per cell size.</summary>
	private static Dictionary<int, uint[,]> Grids()
	{
		return (Dictionary<int, uint[,]>)typeof(DXWorldGrid).GetField("Grids", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
	}

	/// <summary>Every grid's cells, by cell size, then the resource map.</summary>
	public static byte[] Capture()
	{
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
		Dictionary<int, uint[,]> dictionary = Grids();
		binaryWriter.Write(dictionary.Count);
		foreach (KeyValuePair<int, uint[,]> item in dictionary.OrderBy((KeyValuePair<int, uint[,]> k) => k.Key))
		{
			uint[,] value = item.Value;
			int length = value.GetLength(0);
			int length2 = value.GetLength(1);
			binaryWriter.Write(item.Key);
			binaryWriter.Write(length);
			binaryWriter.Write(length2);
			for (int i = 0; i < length; i++)
			{
				for (int j = 0; j < length2; j++)
				{
					binaryWriter.Write(value[i, j]);
				}
			}
		}
		Array array = ResourceCells();
		if (array != null && array.Rank == 2)
		{
			int length3 = array.GetLength(0);
			int length4 = array.GetLength(1);
			binaryWriter.Write(ResourceMagic);
			binaryWriter.Write(length3);
			binaryWriter.Write(length4);
			for (int l = 0; l < length3; l++)
			{
				for (int m = 0; m < length4; m++)
				{
					binaryWriter.Write(Convert.ToByte(array.GetValue(l, m)));
				}
			}
		}
		binaryWriter.Flush();
		return RunFiles.Deflate(memoryStream.ToArray());
	}

	private static Dictionary<int, uint[,]> Parse(byte[] z)
	{
		byte[,] resources;
		return Parse(z, out resources);
	}

	/// <summary>A grid's declared size can't be negative and its cells must all be there (checked before it is allocated).</summary>
	private static void CheckGridSize(BinaryReader r, int rows, int cols, int unit)
	{
		long left = r.Remaining();
		if (rows < 0 || cols < 0 || (long)rows * cols > left / unit)
		{
			throw new InvalidDataException($"bad grid size {rows}x{cols} ({left} bytes left)");
		}
	}

	private static Dictionary<int, uint[,]> Parse(byte[] z, out byte[,] resources, bool required = false)
	{
		resources = null;
		BinaryReader binaryReader = new BinaryReader(new MemoryStream(RunFiles.Inflate(z)));
		Dictionary<int, uint[,]> dictionary = new Dictionary<int, uint[,]>();
		int num = binaryReader.CheckCount(binaryReader.ReadInt32(), 12);
		for (int i = 0; i < num; i++)
		{
			int key = binaryReader.ReadInt32();
			int num2 = binaryReader.ReadInt32();
			int num3 = binaryReader.ReadInt32();
			CheckGridSize(binaryReader, num2, num3, 4);
			if (required && (num2 == 0 || num3 == 0 || dictionary.ContainsKey(key)))
			{
				throw new InvalidDataException($"Empty or duplicate world grid {key}");
			}
			uint[,] array = new uint[num2, num3];
			for (int j = 0; j < num2; j++)
			{
				for (int k = 0; k < num3; k++)
				{
					array[j, k] = binaryReader.ReadUInt32();
				}
			}
			dictionary[key] = array;
		}
		if (binaryReader.Remaining() >= 12 && binaryReader.ReadInt32() == ResourceMagic)
		{
			int num4 = binaryReader.ReadInt32();
			int num5 = binaryReader.ReadInt32();
			CheckGridSize(binaryReader, num4, num5, 1);
			if (required && (num4 == 0 || num5 == 0)) throw new InvalidDataException("Empty terrain resource map");
			resources = new byte[num4, num5];
			for (int l = 0; l < num4; l++)
			{
				for (int m = 0; m < num5; m++)
				{
					resources[l, m] = binaryReader.ReadByte();
				}
			}
		}
		if (required && (num == 0 || resources == null || binaryReader.Remaining() != 0))
		{
			throw new InvalidDataException("Incomplete or malformed world grids or terrain resource map");
		}
		return dictionary;
	}

	/// <summary>The historical world-grid hash (for logs and run headers).</summary>
	public static ulong Hash() => HashGrids(1469598103934665603uL, false);

	/// <summary>Only at a live start or repair: include grid identities, dimensions and the entire terrain map.</summary>
	internal static ulong VerifiedDigest(ulong hash) => HashGrids(hash, true);

	private static ulong HashGrids(ulong num, bool required)
	{
		var grids = Grids();
		if (required)
		{
			if (grids.Count == 0) throw new InvalidDataException("No world grids");
			num = (num ^ (uint)grids.Count) * 1099511628211L;
		}
		foreach (var item in grids.OrderBy(k => k.Key))
		{
			num = (num ^ (ulong)item.Key) * 1099511628211L;
			uint[,] value = item.Value;
			if (required) Shape(value);
			foreach (uint num2 in value)
			{
				num = (num ^ num2) * 1099511628211L;
			}
		}
		if (!required) return num;
		Array resources = ResourceCells();
		Shape(resources);
		return ResourceHash(resources, num);

		void Shape(Array cells)
		{
			if (cells == null || cells.Rank != 2 || cells.Length == 0) throw new InvalidDataException("Missing or empty world grid or terrain resource map");
			num = (num ^ (uint)cells.GetLength(0)) * 1099511628211L;
			num = (num ^ (uint)cells.GetLength(1)) * 1099511628211L;
		}
	}

	internal static string ApplyRequired(byte[] data) => CompareAndApply(data, apply: true, required: true);

	/// <summary>Compares the grids with a capture and (when <paramref name="apply"/>) takes the capture's; returns what differed.</summary>
	public static string CompareAndApply(byte[] recorded, bool apply) => CompareAndApply(recorded, apply, required: false);

	private static string CompareAndApply(byte[] recorded, bool apply, bool required)
	{
		Dictionary<int, uint[,]> source = Parse(recorded, out var resources, required);
		Dictionary<int, uint[,]> dictionary = Grids();
		if (required && source.Count != dictionary.Count) throw new InvalidDataException($"World grids: expected {dictionary.Count}, got {source.Count}");
		StringBuilder stringBuilder = new StringBuilder();
		int num = 0;
		foreach (KeyValuePair<int, uint[,]> item in source.OrderBy((KeyValuePair<int, uint[,]> k) => k.Key))
		{
			if (!dictionary.TryGetValue(item.Key, out var value) || value.GetLength(0) != item.Value.GetLength(0) || value.GetLength(1) != item.Value.GetLength(1))
			{
				if (required) throw new InvalidDataException($"World grid {item.Key} missing or different size here");
				stringBuilder.Append($"grid {item.Key}: missing or different size here; ");
				continue;
			}
			uint[,] value2 = item.Value;
			int num2 = 0;
			uint num3 = 0u;
			uint num4 = 0u;
			List<string> list = new List<string>();
			for (int i = 0; i < value.GetLength(0); i++)
			{
				for (int j = 0; j < value.GetLength(1); j++)
				{
					if (value[i, j] != value2[i, j])
					{
						num2++;
						num3 |= value2[i, j] & ~value[i, j];
						num4 |= value[i, j] & ~value2[i, j];
						if (list.Count < 6)
						{
							list.Add($"({i},{j}) rec {value2[i, j]:X} here {value[i, j]:X}");
						}
					}
				}
			}
			num += num2;
			stringBuilder.Append($"grid {item.Key} ({value.GetLength(0)}x{value.GetLength(1)}): {num2} cells differ");
			if (num2 > 0)
			{
				stringBuilder.Append(string.Format(" [mask bits only in the recording {0:X}, only here {1:X}; e.g. {2}]", num3, num4, string.Join(", ", list)));
			}
			stringBuilder.Append("; ");
			if (apply && num2 > 0)
			{
				Array.Copy(value2, value, value2.Length);
			}
		}
		string text = "";
		if (resources != null)
		{
			Array array = ResourceCells();
			if (array == null || array.Rank != 2 || array.GetLength(0) != resources.GetLength(0) || array.GetLength(1) != resources.GetLength(1))
			{
				if (required) throw new InvalidDataException("Terrain resource map missing or different size here");
				text = "; terrain resource map: missing or a different size here";
			}
			else
			{
				Type elementType = array.GetType().GetElementType();
				int num5 = 0;
				List<string> list2 = new List<string>();
				for (int l = 0; l < resources.GetLength(0); l++)
				{
					for (int m = 0; m < resources.GetLength(1); m++)
					{
						int num6 = Convert.ToInt32(array.GetValue(l, m));
						if (num6 != resources[l, m])
						{
							num5++;
							if (list2.Count < 6)
							{
								list2.Add($"({l},{m}) rec {resources[l, m]} here {num6}");
							}
							if (apply)
							{
								array.SetValue(Enum.ToObject(elementType, (int)resources[l, m]), l, m);
							}
						}
					}
				}
				text = ((num5 == 0) ? "; terrain resource map identical" : string.Format("; terrain resource map: {0} cells differed{1} (e.g. {2})", num5, apply ? " - replaced with the recording's" : " (not fixed)", string.Join(", ", list2)));
				if (apply)
				{
					FreezeResources("copied from the recording");
					// 0.20.1: the farms' crops were made from this PC's own map - made again from the shared one (at a
					// session's start only: in a repair the host's crops may be mid-change, and the map isn't new)
					if (!SimContext.Active)
					{
						Crops.Rebuild((num5 == 0) ? "map identical" : $"{num5} map cells differed", required);
					}
				}
			}
		}
		else
		{
			text = "; the recording has no terrain resource map (TABMP before 0.10.3)";
		}
		return ((num == 0) ? "identical: " : (apply ? $"{num} cells differed - replaced with the recording's: " : $"{num} cells differ (not fixed): ")) + stringBuilder.ToString().TrimEnd(' ', ';') + text;
	}
}
