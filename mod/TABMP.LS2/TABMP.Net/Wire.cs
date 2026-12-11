using System.IO;
using System.Text;

namespace TABMP.Net;

/// <summary>
/// Reads of length-prefixed data from another player (or a file another player wrote): the length is checked against
/// what is left in the stream before anything is allocated (BinaryReader allocates the declared length first).
/// </summary>
public static class Wire
{
	/// <summary>The bytes left to read, or -1 if the stream can't tell.</summary>
	public static long Remaining(this BinaryReader r)
	{
		Stream s = r.BaseStream;
		if (!s.CanSeek)
		{
			return -1L;
		}
		return s.Length - s.Position;
	}

	/// <summary>Checks a declared length (or element count of <paramref name="unit"/> bytes) against the bytes left; throws <see cref="InvalidDataException"/> if it can't be there.</summary>
	public static int CheckCount(this BinaryReader r, int count, int unit = 1)
	{
		long left = r.Remaining();
		if (count < 0 || (left >= 0 && (long)count * unit > left))
		{
			throw new InvalidDataException($"bad length {count} (x{unit} bytes; {left} bytes left)");
		}
		return count;
	}

	/// <summary><see cref="BinaryReader.ReadBytes"/> of a declared length, checked first.</summary>
	public static byte[] ReadBlock(this BinaryReader r, int count)
	{
		return r.ReadBytes(r.CheckCount(count));
	}

	/// <summary>An Int32 length, then that many bytes (checked).</summary>
	public static byte[] ReadBlock(this BinaryReader r)
	{
		return r.ReadBlock(r.ReadInt32());
	}

	/// <summary>
	/// <see cref="BinaryReader.ReadString"/> (7-bit length, UTF-8) without allocating more than <paramref name="maxBytes"/>
	/// for a longer declared length: the rest is skipped.
	/// </summary>
	public static string ReadStringBounded(this BinaryReader r, int maxBytes)
	{
		int len = Read7BitLength(r);
		r.CheckCount(len);
		int take = (len < maxBytes) ? len : maxBytes;
		byte[] bytes = r.ReadBytes(take);
		if (bytes.Length < take)
		{
			throw new EndOfStreamException();
		}
		int skip = len - take;
		if (skip > 0 && r.BaseStream.CanSeek)
		{
			r.BaseStream.Seek(skip, SeekOrigin.Current);
			skip = 0;
		}
		while (skip > 0)
		{
			int n = r.ReadBytes((skip < 4096) ? skip : 4096).Length;
			if (n == 0)
			{
				throw new EndOfStreamException();
			}
			skip -= n;
		}
		return Encoding.UTF8.GetString(bytes);
	}

	private static int Read7BitLength(BinaryReader r)
	{
		int value = 0;
		for (int shift = 0; shift < 35; shift += 7)
		{
			byte b = r.ReadByte();
			value |= (b & 0x7F) << shift;
			if ((b & 0x80) == 0)
			{
				return value;
			}
		}
		throw new InvalidDataException("bad string length");
	}
}
