using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// --draw-trace: writes every tick's random draws per key (and the noise grid's changes) to draws.bin, compressed in
/// blocks on a background thread. Cheap enough for normal play; --hunt compares two runs' draws to find the first
/// differing draw (<see cref="DrawCompare"/>).
/// </summary>
public static class DrawTrace
{
	/// <summary>draws.bin, and the block being filled (ticks are written into it, then compressed as a whole).</summary>
	private static FileStream _fs;

	private static MemoryStream _block;

	private static BinaryWriter _bw;

	/// <summary>Ticks in the current block.</summary>
	private static int _inBlock;

	/// <summary>Ids whose type name has already been written (each name is written once).</summary>
	private static readonly HashSet<ulong> _named = new HashSet<ulong>();

	/// <summary>The noise grid as last written (only changes are written).</summary>
	private static int[,] _lastAct;

	/// <summary>Full blocks waiting to be compressed and written by the background thread.</summary>
	private static BlockingCollection<byte[]> _q;

	private static Thread _worker;

	private static readonly object _lock = new object();

	/// <summary>Statistics: ticks, key entries and bytes before compression.</summary>
	public static long Ticks;

	public static long Entries;

	public static long BytesRaw;

	/// <summary>The trace is open.</summary>
	public static bool On => _bw != null;

	/// <summary>Creates draws.bin in the run folder and starts the background writer.</summary>
	public static void Open(string dir)
	{
		Close();
		lock (_lock)
		{
			_fs = new FileStream(Path.Combine(dir, "draws.bin"), FileMode.Create, FileAccess.Write, FileShare.Read);
			byte[] bytes = Encoding.ASCII.GetBytes("LS2DRAW1");
			_fs.Write(bytes, 0, bytes.Length);
			_block = new MemoryStream(1048576);
			_bw = new BinaryWriter(_block);
			_inBlock = 0;
			_named.Clear();
			_lastAct = null;
			Ticks = (Entries = (BytesRaw = 0L));
			BlockingCollection<byte[]> q = (_q = new BlockingCollection<byte[]>(64));
			FileStream fs = _fs;
			_worker = new Thread((ThreadStart)delegate
			{
				foreach (byte[] item in q.GetConsumingEnumerable())
				{
					try
					{
						byte[] array;
						using (MemoryStream memoryStream = new MemoryStream())
						{
							using (DeflateStream deflateStream = new DeflateStream(memoryStream, CompressionLevel.Fastest, leaveOpen: true))
							{
								deflateStream.Write(item, 0, item.Length);
							}
							array = memoryStream.ToArray();
						}
						fs.Write(BitConverter.GetBytes(item.Length), 0, 4);
						fs.Write(BitConverter.GetBytes(array.Length), 0, 4);
						fs.Write(array, 0, array.Length);
						fs.Flush();
					}
					catch (Exception ex)
					{
						Log.Warn("Draw trace write: " + ex.Message);
					}
				}
			})
			{
				IsBackground = true,
				Name = "TABMP draw trace"
			};
			_worker.Start();
		}
		Log.Info("Draw trace on: every random-number context per tick to draws.bin");
	}

	/// <summary>Writes the last block, waits for the writer (up to 15 s) and closes the file.</summary>
	public static void Close()
	{
		BlockingCollection<byte[]> q;
		Thread worker;
		FileStream fs;
		lock (_lock)
		{
			if (_bw == null)
			{
				return;
			}
			FlushBlock();
			q = _q;
			worker = _worker;
			fs = _fs;
			_bw = null;
			_block = null;
			_q = null;
			_worker = null;
			_fs = null;
		}
		try
		{
			q.CompleteAdding();
			worker.Join(15000);
		}
		catch
		{
		}
		try
		{
			fs.Flush();
			fs.Dispose();
		}
		catch
		{
		}
		Log.Info($"Draw trace closed: {Ticks} ticks, {Entries} context entries, {BytesRaw / 1024} KB before compression");
	}

	/// <summary>Hands the current block to the writer and starts a new one.</summary>
	private static void FlushBlock()
	{
		if (_inBlock == 0)
		{
			return;
		}
		_bw.Flush();
		byte[] array = _block.ToArray();
		BytesRaw += array.Length;
		_block.SetLength(0L);
		_inBlock = 0;
		try
		{
			_q.Add(array);
		}
		catch
		{
		}
	}

	/// <summary>Writes a variable-length unsigned number (7 bits a byte, high bit = more).</summary>
	private static void V(BinaryWriter w, ulong v)
	{
		while (v >= 128)
		{
			w.Write((byte)(v | 0x80));
			v >>= 7;
		}
		w.Write((byte)v);
	}

	/// <summary>Combines a key's draw hash and count into the tick's draw hash.</summary>
	public static ulong Mix(ulong ctx, ulong h, int n)
	{
		long num = ((long)ctx * -7046029254386353131L) ^ (long)h ^ ((long)n << 40);
		long num2 = (num ^ (num >>> 33)) * -49064778989728563L;
		long num3 = (num2 ^ (num2 >>> 33)) * -4265267296055464877L;
		return (ulong)num3 ^ ((ulong)num3 >> 33);
	}

	/// <summary>Queues one tick's draws for writing.</summary>
	public static void Tick(long tick, Trace.TickTrace t, List<DXEntity> shared)
	{
		lock (_lock)
		{
			if (_bw == null || t == null)
			{
				return;
			}
			try
			{
				BinaryWriter bw = _bw;
				ulong num = 0uL;
				foreach (KeyValuePair<ulong, ulong> draw in t.Draws)
				{
					t.DrawCounts.TryGetValue(draw.Key, out var value);
					num += Mix(draw.Key, draw.Value, value);
				}
				foreach (KeyValuePair<ulong, int> item in t.Native)
				{
					num += Mix(item.Key ^ 0xA5A5A5A5u, 0uL, item.Value);
				}
				ulong value2 = 0uL;
				try
				{
					value2 = GridSync.Hash();
				}
				catch
				{
				}
				ulong num2 = 1469598103934665603uL;
				List<(int, int, int)> list = new List<(int, int, int)>();
				try
				{
					int[,] array = Checksum.Activity(Hud.LevelState());
					if (array != null)
					{
						int length = array.GetLength(0);
						int length2 = array.GetLength(1);
						bool flag = _lastAct == null || _lastAct.GetLength(0) != length || _lastAct.GetLength(1) != length2;
						if (flag)
						{
							_lastAct = new int[length, length2];
						}
						for (int i = 0; i < length; i++)
						{
							for (int j = 0; j < length2; j++)
							{
								int num3 = array[i, j];
								num2 = (num2 ^ (uint)num3) * 1099511628211L;
								if (flag || num3 != _lastAct[i, j])
								{
									if (num3 != 0 || !flag)
									{
										list.Add((i, j, num3));
									}
									_lastAct[i, j] = num3;
								}
							}
						}
					}
				}
				catch
				{
				}
				List<ulong> list2 = null;
				foreach (ulong key in t.Draws.Keys)
				{
					if (!_named.Contains(key))
					{
						(list2 ?? (list2 = new List<ulong>())).Add(key);
					}
				}
				List<(ulong, string)> list3 = new List<(ulong, string)>();
				if (list2 != null)
				{
					HashSet<ulong> hashSet = new HashSet<ulong>(list2);
					foreach (DXEntity item2 in shared)
					{
						if (hashSet.Remove(item2.ID))
						{
							list3.Add((item2.ID, G.ReadableTypeName(item2.GetType()) ?? item2.GetType().Name));
							_named.Add(item2.ID);
						}
					}
					foreach (ulong item3 in hashSet)
					{
						uint num4 = (uint)(item3 >> 32);
						// An id in one of SimContext's special bands (0x7FFFFFFB-0x7FFFFFFE) can be reused by another object, so it is never marked as named.
						if (num4 < 2147483643 || num4 > 2147483646)
						{
							_named.Add(item3);
						}
					}
				}
				bw.Write(tick);
				bw.Write(num);
				bw.Write(value2);
				bw.Write(num2);
				V(bw, (ulong)list3.Count);
				foreach (var (value3, value4) in list3)
				{
					bw.Write(value3);
					bw.Write(value4);
				}
				V(bw, (ulong)t.Draws.Count);
				ulong num5 = 0uL;
				foreach (KeyValuePair<ulong, ulong> draw2 in t.Draws)
				{
					long num6 = (long)(draw2.Key - num5);
					num5 = draw2.Key;
					V(bw, (ulong)((num6 << 1) ^ (num6 >> 63)));
					t.DrawCounts.TryGetValue(draw2.Key, out var value5);
					V(bw, (ulong)value5);
					bw.Write((uint)(draw2.Value ^ (draw2.Value >> 32)));
				}
				V(bw, (ulong)t.Native.Count);
				foreach (KeyValuePair<ulong, int> item4 in t.Native)
				{
					bw.Write(item4.Key);
					V(bw, (ulong)item4.Value);
				}
				V(bw, (ulong)list.Count);
				foreach (var (num7, num8, value6) in list)
				{
					bw.Write((ushort)num7);
					bw.Write((ushort)num8);
					bw.Write(value6);
				}
				Ticks++;
				Entries += t.Draws.Count;
				if (++_inBlock >= 30)
				{
					FlushBlock();
				}
			}
			catch (Exception ex)
			{
				Log.Warn("Draw trace: " + ex.Message);
			}
		}
	}
}
