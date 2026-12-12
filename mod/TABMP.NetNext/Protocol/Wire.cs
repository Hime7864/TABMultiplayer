using System;
using System.Text;

namespace TABMP.NetNext.Protocol
{
    /// <summary>
    /// Little-endian writer with explicit lengths. It grows its own buffer; callers reuse one instance per
    /// message and call <see cref="ToArray"/> once. Variable-length integers keep ticks, ids and counts small
    /// without the fixed 8-byte fields of the old protocol.
    /// </summary>
    public sealed class WireWriter
    {
        private byte[] _buf;
        private int _pos;

        public WireWriter(int capacity = 256)
        {
            if (capacity < 16)
            {
                capacity = 16;
            }
            _buf = new byte[capacity];
        }

        public int Position
        {
            get { return _pos; }
        }

        public void Reset()
        {
            _pos = 0;
        }

        private void Ensure(int n)
        {
            if (_pos + n <= _buf.Length)
            {
                return;
            }
            int size = _buf.Length;
            while (size < _pos + n)
            {
                size *= 2;
            }
            Array.Resize(ref _buf, size);
        }

        public void WriteByte(byte value)
        {
            Ensure(1);
            _buf[_pos++] = value;
        }

        public void WriteBoolean(bool value)
        {
            WriteByte(value ? (byte)1 : (byte)0);
        }

        public void WriteUInt16(ushort value)
        {
            Ensure(2);
            _buf[_pos++] = (byte)value;
            _buf[_pos++] = (byte)(value >> 8);
        }

        public void WriteInt32(int value)
        {
            WriteUInt32((uint)value);
        }

        public void WriteUInt32(uint value)
        {
            Ensure(4);
            _buf[_pos++] = (byte)value;
            _buf[_pos++] = (byte)(value >> 8);
            _buf[_pos++] = (byte)(value >> 16);
            _buf[_pos++] = (byte)(value >> 24);
        }

        public void WriteInt64(long value)
        {
            WriteUInt64((ulong)value);
        }

        public void WriteUInt64(ulong value)
        {
            Ensure(8);
            _buf[_pos++] = (byte)value;
            _buf[_pos++] = (byte)(value >> 8);
            _buf[_pos++] = (byte)(value >> 16);
            _buf[_pos++] = (byte)(value >> 24);
            _buf[_pos++] = (byte)(value >> 32);
            _buf[_pos++] = (byte)(value >> 40);
            _buf[_pos++] = (byte)(value >> 48);
            _buf[_pos++] = (byte)(value >> 56);
        }

        public void WriteSingle(float value)
        {
            WriteUInt32(SingleBits(value));
        }

        /// <summary>LEB128, unsigned. A tick around 10^5 takes 3 bytes.</summary>
        public void WriteVarUInt(uint value)
        {
            WriteVarUInt64(value);
        }

        public void WriteVarUInt64(ulong value)
        {
            Ensure(10);
            while (value >= 0x80)
            {
                _buf[_pos++] = (byte)(value | 0x80);
                value >>= 7;
            }
            _buf[_pos++] = (byte)value;
        }

        /// <summary>Zig-zag signed varint.</summary>
        public void WriteVarInt(long value)
        {
            ulong zz = (ulong)((value << 1) ^ (value >> 63));
            WriteVarUInt64(zz);
        }

        public void WriteString(string value, int maxBytes = ProtocolLimits.MaxStringBytes)
        {
            value = value ?? "";
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length > maxBytes)
            {
                throw new ProtocolException("string is " + bytes.Length + " bytes, over " + maxBytes);
            }
            WriteVarUInt((uint)bytes.Length);
            WriteRaw(bytes, 0, bytes.Length);
        }

        public void WriteBytes(byte[] data, int maxBytes = ProtocolLimits.MaxCommandBytes)
        {
            data = data ?? Array.Empty<byte>();
            if (data.Length > maxBytes)
            {
                throw new ProtocolException("blob is " + data.Length + " bytes, over " + maxBytes);
            }
            WriteVarUInt((uint)data.Length);
            WriteRaw(data, 0, data.Length);
        }

        public void WriteRaw(byte[] data, int offset, int count)
        {
            Ensure(count);
            Buffer.BlockCopy(data, offset, _buf, _pos, count);
            _pos += count;
        }

        public byte[] ToArray()
        {
            byte[] result = new byte[_pos];
            Buffer.BlockCopy(_buf, 0, result, 0, _pos);
            return result;
        }

        public static uint SingleBits(float value)
        {
            return unchecked((uint)BitConverter.ToInt32(BitConverter.GetBytes(value), 0));
        }

        public static float BitsSingle(uint bits)
        {
            return BitConverter.ToSingle(BitConverter.GetBytes(unchecked((int)bits)), 0);
        }
    }

    /// <summary>
    /// Bounds-checked reader over a payload slice. Every length is checked against what is left before it is
    /// used, so a hostile or out-of-step peer cannot make the receiver allocate or loop.
    /// </summary>
    public sealed class WireReader
    {
        private readonly byte[] _buf;
        private readonly int _end;
        private int _pos;

        public WireReader(byte[] buf) : this(buf, 0, buf == null ? 0 : buf.Length)
        {
        }

        public WireReader(byte[] buf, int offset, int count)
        {
            if (buf == null)
            {
                buf = Array.Empty<byte>();
            }
            if (offset < 0 || count < 0 || offset + count > buf.Length)
            {
                throw new ProtocolException("bad slice");
            }
            _buf = buf;
            _pos = offset;
            _end = offset + count;
        }

        public int Remaining
        {
            get { return _end - _pos; }
        }

        public bool End
        {
            get { return _pos >= _end; }
        }

        private void Need(int n)
        {
            if (n < 0 || _pos + n > _end)
            {
                throw new ProtocolException("message ends early (need " + n + ", have " + (_end - _pos) + ")");
            }
        }

        public byte ReadByte()
        {
            Need(1);
            return _buf[_pos++];
        }

        public bool ReadBoolean()
        {
            return ReadByte() != 0;
        }

        public ushort ReadUInt16()
        {
            Need(2);
            ushort v = (ushort)(_buf[_pos] | (_buf[_pos + 1] << 8));
            _pos += 2;
            return v;
        }

        public int ReadInt32()
        {
            return unchecked((int)ReadUInt32());
        }

        public uint ReadUInt32()
        {
            Need(4);
            uint v = (uint)(_buf[_pos] | (_buf[_pos + 1] << 8) | (_buf[_pos + 2] << 16) | (_buf[_pos + 3] << 24));
            _pos += 4;
            return v;
        }

        public long ReadInt64()
        {
            return unchecked((long)ReadUInt64());
        }

        public ulong ReadUInt64()
        {
            Need(8);
            ulong v = 0;
            for (int i = 0; i < 8; i++)
            {
                v |= (ulong)_buf[_pos + i] << (i * 8);
            }
            _pos += 8;
            return v;
        }

        public float ReadSingle()
        {
            return WireWriter.BitsSingle(ReadUInt32());
        }

        public uint ReadVarUInt()
        {
            ulong value = ReadVarUInt64();
            if (value > uint.MaxValue)
            {
                throw new ProtocolException("varint overflows uint");
            }
            return (uint)value;
        }

        public ulong ReadVarUInt64()
        {
            ulong value = 0;
            int shift = 0;
            while (shift < 64)
            {
                byte b = ReadByte();
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return value;
                }
                shift += 7;
            }
            throw new ProtocolException("bad varint");
        }

        public long ReadVarInt()
        {
            ulong zz = ReadVarUInt64();
            return (long)(zz >> 1) ^ -(long)(zz & 1);
        }

        public string ReadString(int maxBytes = ProtocolLimits.MaxStringBytes)
        {
            uint len = ReadVarUInt();
            if (len > (uint)maxBytes)
            {
                throw new ProtocolException("string is " + len + " bytes, over " + maxBytes);
            }
            Need((int)len);
            string s = Encoding.UTF8.GetString(_buf, _pos, (int)len);
            _pos += (int)len;
            return s;
        }

        public byte[] ReadBytes(int maxBytes = ProtocolLimits.MaxCommandBytes)
        {
            uint len = ReadVarUInt();
            if (len > (uint)maxBytes)
            {
                throw new ProtocolException("blob is " + len + " bytes, over " + maxBytes);
            }
            Need((int)len);
            byte[] data = new byte[len];
            Buffer.BlockCopy(_buf, _pos, data, 0, (int)len);
            _pos += (int)len;
            return data;
        }

        public ArraySegment<byte> ReadSegment(int maxBytes)
        {
            uint len = ReadVarUInt();
            if (len > (uint)maxBytes)
            {
                throw new ProtocolException("blob is " + len + " bytes, over " + maxBytes);
            }
            Need((int)len);
            ArraySegment<byte> segment = new ArraySegment<byte>(_buf, _pos, (int)len);
            _pos += (int)len;
            return segment;
        }

        public void Skip(int n)
        {
            Need(n);
            _pos += n;
        }

        public void RequireEnd()
        {
            if (_pos != _end)
            {
                throw new ProtocolException("trailing " + (_end - _pos) + " bytes");
            }
        }
    }
}
