using System;
using System.Collections.Generic;
using System.IO;
using TABMP.Net;

namespace TABMP;

/// <summary>
/// Writes a run folder's per-tick files while a game runs: checksums (hashes.bin), trace hashes, entity snapshots,
/// global values and - when recording - the players' commands and the camera. A replay reads them back to compare
/// every tick (see <see cref="RunFiles"/>); a co-op game writes them too so a desync can be looked at afterwards.
/// </summary>
public sealed class RunWriter : IDisposable
{
	public readonly string Dir;

	private readonly BinaryWriter _hashes;

	private readonly BinaryWriter _traces;

	private readonly BinaryWriter _snaps;

	private readonly BinaryWriter _cmds;

	private readonly BinaryWriter _camera;

	private readonly BinaryWriter _globals;

	private int _sinceFlush;

	/// <param name="commands">True when recording: also write commands.bin and camera.bin (a replay doesn't).</param>
	public RunWriter(string dir, bool commands)
	{
		Dir = dir;
		Directory.CreateDirectory(dir);
		_hashes = Open("hashes.bin");
		_traces = Open("traces.bin");
		_snaps = Open("snaps.bin");
		_globals = Open("globals.bin");
		if (commands)
		{
			_cmds = Open("commands.bin");
			_camera = Open("camera.bin");
		}
		BinaryWriter Open(string n)
		{
			return new BinaryWriter(new FileStream(Path.Combine(dir, n), FileMode.Create, FileAccess.Write, FileShare.Read));
		}
	}

	/// <summary>Records the camera area for a tick, so a replay can show the same view.</summary>
	public void Camera(long tick, float x, float y, float w, float h)
	{
		if (_camera != null)
		{
			_camera.Write(tick);
			_camera.Write(x);
			_camera.Write(y);
			_camera.Write(w);
			_camera.Write(h);
		}
	}

	public static Dictionary<long, float[]> ReadCamera(string dir)
	{
		Dictionary<long, float[]> dictionary = new Dictionary<long, float[]>();
		string path = Path.Combine(dir, "camera.bin");
		if (!File.Exists(path))
		{
			return dictionary;
		}
		using BinaryReader binaryReader = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
		while (binaryReader.BaseStream.Position + 24 <= binaryReader.BaseStream.Length)
		{
			dictionary[binaryReader.ReadInt64()] = new float[4]
			{
				binaryReader.ReadSingle(),
				binaryReader.ReadSingle(),
				binaryReader.ReadSingle(),
				binaryReader.ReadSingle()
			};
		}
		return dictionary;
	}

	/// <summary>Records a tick's checksum and its 64 bucket hashes (they narrow a mismatch down to a group of entities).</summary>
	public void Hash(long tick, ulong hash, ulong[] buckets)
	{
		_hashes.Write(tick);
		_hashes.Write(hash);
		for (int i = 0; i < 64; i++)
		{
			_hashes.Write(buckets[i]);
		}
		if (++_sinceFlush >= 30)
		{
			Flush();
		}
	}

	/// <summary>Records a tick's trace hash (random draws and other traced events, with --verbose).</summary>
	public void Trace(long tick, ulong hash)
	{
		_traces.Write(tick);
		_traces.Write(hash);
	}

	/// <summary>Records a tick's global values (colony resources and counters, see <see cref="Checksum"/>).</summary>
	public void Globals(long tick, long[] g)
	{
		if (g != null)
		{
			_globals.Write(tick);
			_globals.Write(g.Length);
			foreach (long value in g)
			{
				_globals.Write(value);
			}
		}
	}

	public static Dictionary<long, long[]> ReadGlobals(string dir)
	{
		Dictionary<long, long[]> dictionary = new Dictionary<long, long[]>();
		string path = Path.Combine(dir, "globals.bin");
		if (!File.Exists(path))
		{
			return dictionary;
		}
		using (BinaryReader binaryReader = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
		{
			try
			{
				while (binaryReader.BaseStream.Position + 12 <= binaryReader.BaseStream.Length)
				{
					long key = binaryReader.ReadInt64();
					int num = binaryReader.ReadInt32();
					long[] array = new long[num];
					for (int i = 0; i < num; i++)
					{
						array[i] = binaryReader.ReadInt64();
					}
					dictionary[key] = array;
				}
			}
			catch (EndOfStreamException)
			{
			}
		}
		return dictionary;
	}

	/// <summary>Lists the globals that differ between two ticks' values, e.g. "Wood: host 1009, client 999".</summary>
	public static string DiffGlobals(long[] a, long[] b, string[] names, string nameA, string nameB)
	{
		if (a == null || b == null)
		{
			return null;
		}
		List<string> list = new List<string>();
		for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
		{
			long num = ((i < a.Length) ? a[i] : long.MinValue);
			long num2 = ((i < b.Length) ? b[i] : long.MinValue);
			if (num != num2)
			{
				list.Add(string.Format("{0}: {1} {2}, {3} {4}", (names != null && i < names.Length) ? names[i] : ("#" + i), nameA, num, nameB, num2));
			}
		}
		if (list.Count != 0)
		{
			return "globals differ: " + string.Join("; ", list);
		}
		return "globals equal";
	}

	/// <summary>Records an entity snapshot (positions of every entity, compressed), taken every few ticks.</summary>
	public void Snap(long tick, byte[] raw)
	{
		byte[] array = RunFiles.Deflate(raw);
		_snaps.Write(tick);
		_snaps.Write(array.Length);
		_snaps.Write(array);
	}

	/// <summary>Records the commands that run at a tick; phase is the point in the tick they run at (0-2).</summary>
	public void Commands(long tick, byte phase, List<NetCommand> cmds)
	{
		if (_cmds != null && cmds != null && cmds.Count != 0)
		{
			_cmds.Write(tick);
			_cmds.Write(phase);
			NetCommand.WriteList(_cmds, cmds);
			_cmds.Flush();
		}
	}

	public void Flush()
	{
		_sinceFlush = 0;
		try
		{
			_hashes.Flush();
			_traces.Flush();
			_snaps.Flush();
			_globals.Flush();
			_cmds?.Flush();
			_camera?.Flush();
		}
		catch
		{
		}
	}

	public void Dispose()
	{
		Flush();
		BinaryWriter[] array = new BinaryWriter[6] { _hashes, _traces, _snaps, _globals, _cmds, _camera };
		foreach (BinaryWriter binaryWriter in array)
		{
			try
			{
				binaryWriter?.Dispose();
			}
			catch
			{
			}
		}
	}

	/// <summary>Reads commands.bin: for each tick, the commands of each phase. Stops at a damaged or cut-off record.</summary>
	public static Dictionary<long, List<NetCommand>[]> ReadCommands(string dir)
	{
		Dictionary<long, List<NetCommand>[]> dictionary = new Dictionary<long, List<NetCommand>[]>();
		string path = Path.Combine(dir, "commands.bin");
		if (!File.Exists(path))
		{
			return dictionary;
		}
		using (BinaryReader binaryReader = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
		{
			while (binaryReader.BaseStream.Position < binaryReader.BaseStream.Length)
			{
				long key;
				byte b;
				List<NetCommand> collection;
				try
				{
					key = binaryReader.ReadInt64();
					b = binaryReader.ReadByte();
					collection = NetCommand.ReadList(binaryReader);
				}
				catch (EndOfStreamException)
				{
					break;
				}
				if (b > 2)
				{
					break;
				}
				if (!dictionary.TryGetValue(key, out var value))
				{
					List<NetCommand>[] obj = new List<NetCommand>[3]
					{
						new List<NetCommand>(),
						new List<NetCommand>(),
						new List<NetCommand>()
					};
					value = obj;
					dictionary[key] = obj;
				}
				value[b].AddRange(collection);
			}
		}
		return dictionary;
	}
}
