using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace TABMP.Sim;

/// <summary>Reads draws.bin tick by tick (see <see cref="DrawTrace"/>).</summary>
public sealed class DrawReader : IDisposable
{
	/// <summary>One tick: hashes of the draws, grid and noise grid, the draws per key, native draws and noise changes.</summary>
	public sealed class TickRec
	{
		/// <summary>The tick, and the hashes of its random draws, world grid and noise grid.</summary>
		public long Tick;

		public ulong DrawHash;

		public ulong GridHash;

		public ulong ActHash;

		/// <summary>Each random-number key (context) drawn from this tick: how many draws, and their hash.</summary>
		public List<(ulong ctx, int count, uint hash)> Draws = new List<(ulong, int, uint)>();

		/// <summary>Draws from self-seeded randoms (see Trace.NativeDraw), counted by key.</summary>
		public Dictionary<ulong, int> Native = new Dictionary<ulong, int>();

		/// <summary>The noise grid cells that changed (cell and new value).</summary>
		public List<(int x, int y, int v)> Act = new List<(int, int, int)>();

		private Dictionary<ulong, (int, uint)> _map;

		/// <summary><see cref="Draws"/> by key (built on first use).</summary>
		public Dictionary<ulong, (int count, uint hash)> Map
		{
			get
			{
				if (_map == null)
				{
					_map = new Dictionary<ulong, (int, uint)>();
					foreach (var draw in Draws)
					{
						_map[draw.ctx] = (draw.count, draw.hash);
					}
				}
				return _map;
			}
		}
	}

	/// <summary>The file, and a reader over the current decompressed block.</summary>
	private readonly FileStream _fs;

	private BinaryReader _r;

	/// <summary>Entity type names by id, as the file introduced them.</summary>
	public readonly Dictionary<ulong, string> Names = new Dictionary<ulong, string>();

	/// <summary>The file exists and starts with the LS2DRAW1 magic.</summary>
	public bool Ok { get; }

	/// <summary>Opens the run folder's draws.bin (shared, so a running game can still write it).</summary>
	public DrawReader(string dir)
	{
		string path = Path.Combine(dir, "draws.bin");
		if (File.Exists(path))
		{
			_fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			byte[] array = new byte[8];
			Ok = _fs.Read(array, 0, 8) == 8 && Encoding.ASCII.GetString(array) == "LS2DRAW1";
		}
	}

	/// <summary>True if the run folder has a draw trace.</summary>
	public static bool Exists(string dir)
	{
		return File.Exists(Path.Combine(dir, "draws.bin"));
	}

	/// <summary>Reads the next block: its raw and compressed lengths, then the deflated bytes. False at the end of the file.</summary>
	private bool NextBlock()
	{
		byte[] array = new byte[8];
		if (_fs.Read(array, 0, 8) != 8)
		{
			return false;
		}
		int num = BitConverter.ToInt32(array, 0);
		int num2 = BitConverter.ToInt32(array, 4);
		byte[] buffer = new byte[num2];
		int num3;
		for (int i = 0; i < num2; i += num3)
		{
			num3 = _fs.Read(buffer, i, num2 - i);
			if (num3 <= 0)
			{
				return false;
			}
		}
		byte[] buffer2 = new byte[num];
		using (DeflateStream deflateStream = new DeflateStream(new MemoryStream(buffer), CompressionMode.Decompress))
		{
			int num4;
			for (int j = 0; j < num; j += num4)
			{
				num4 = deflateStream.Read(buffer2, j, num - j);
				if (num4 <= 0)
				{
					break;
				}
			}
		}
		_r = new BinaryReader(new MemoryStream(buffer2));
		return true;
	}

	/// <summary>Reads a variable-length unsigned number (7 bits a byte, high bit = more).</summary>
	private ulong V()
	{
		ulong num = 0uL;
		int num2 = 0;
		while (true)
		{
			byte b = _r.ReadByte();
			num |= (ulong)((long)(b & 0x7F) << num2);
			if (b < 128)
			{
				break;
			}
			num2 += 7;
		}
		return num;
	}

	/// <summary>The next tick's record, or null at the end (or on a damaged file).</summary>
	public TickRec Next()
	{
		if (!Ok)
		{
			return null;
		}
		try
		{
			if ((_r == null || _r.BaseStream.Position >= _r.BaseStream.Length) && !NextBlock())
			{
				return null;
			}
			TickRec tickRec = new TickRec
			{
				Tick = _r.ReadInt64(),
				DrawHash = _r.ReadUInt64(),
				GridHash = _r.ReadUInt64(),
				ActHash = _r.ReadUInt64()
			};
			int num = (int)V();
			for (int i = 0; i < num; i++)
			{
				ulong key = _r.ReadUInt64();
				Names[key] = _r.ReadString();
			}
			num = (int)V();
			ulong num2 = 0uL;
			for (int j = 0; j < num; j++)
			{
				ulong num3 = V();
				// Each key is written as the difference from the previous one, zig-zag encoded (the low bit is the sign).
				long num4 = (long)((num3 >> 1) ^ (0L - (num3 & 1)));
				ulong num5 = num2 + (ulong)num4;
				num2 = num5;
				int item = (int)V();
				uint item2 = _r.ReadUInt32();
				tickRec.Draws.Add((num5, item, item2));
			}
			num = (int)V();
			for (int k = 0; k < num; k++)
			{
				ulong key2 = _r.ReadUInt64();
				tickRec.Native[key2] = (int)V();
			}
			num = (int)V();
			for (int l = 0; l < num; l++)
			{
				tickRec.Act.Add((_r.ReadUInt16(), _r.ReadUInt16(), _r.ReadInt32()));
			}
			return tickRec;
		}
		catch (EndOfStreamException)
		{
			return null;
		}
	}

	/// <summary>Closes the file.</summary>
	public void Dispose()
	{
		try
		{
			_fs?.Dispose();
		}
		catch
		{
		}
	}
}
