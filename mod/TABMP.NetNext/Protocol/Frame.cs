using System;
using System.IO;

namespace TABMP.NetNext.Protocol
{
    /// <summary>
    /// One framed message: [u32 length][u8 version][u8 channel][u16 type][u32 sequence][payload].
    /// The length counts the 8-byte header plus the payload, so a frame is 4 + length bytes on the wire.
    /// Payload is a slice of an array so a reader can hand out sub-messages without copying.
    /// </summary>
    public sealed class Frame
    {
        public const int HeaderSize = 8;
        public const int PrefixSize = 4;

        public readonly byte Version;
        public readonly Channel Channel;
        public readonly ushort Type;
        public readonly uint Sequence;
        public readonly byte[] Payload;
        public readonly int PayloadOffset;
        public readonly int PayloadCount;

        public Frame(Channel channel, ushort type, byte[] payload)
            : this(channel, type, 0, payload, 0, payload == null ? 0 : payload.Length)
        {
        }

        public Frame(Channel channel, ushort type, uint sequence, byte[] payload)
            : this(channel, type, sequence, payload, 0, payload == null ? 0 : payload.Length)
        {
        }

        public Frame(Channel channel, ushort type, uint sequence, byte[] payload, int offset, int count)
        {
            Version = ProtocolLimits.Version;
            Channel = channel;
            Type = type;
            Sequence = sequence;
            Payload = payload ?? Array.Empty<byte>();
            PayloadOffset = offset;
            PayloadCount = count;
        }

        internal Frame(byte version, Channel channel, ushort type, uint sequence, byte[] payload, int offset, int count)
        {
            Version = version;
            Channel = channel;
            Type = type;
            Sequence = sequence;
            Payload = payload;
            PayloadOffset = offset;
            PayloadCount = count;
        }

        public int WireSize
        {
            get { return PrefixSize + HeaderSize + PayloadCount; }
        }

        public WireReader Reader()
        {
            return new WireReader(Payload, PayloadOffset, PayloadCount);
        }

        public ArraySegment<byte> PayloadSegment
        {
            get { return new ArraySegment<byte>(Payload, PayloadOffset, PayloadCount); }
        }

        public override string ToString()
        {
            return Channel + "/" + (MessageType)Type + " seq " + Sequence + " (" + PayloadCount + " B)";
        }
    }

    /// <summary>Frame codec. Every length is validated before anything is allocated or read.</summary>
    public static class FrameCodec
    {
        /// <summary>Writes one frame to a stream (used by tests and by the handshake's status reply).</summary>
        public static void Write(Stream stream, Frame frame)
        {
            int total = frame.WireSize;
            byte[] buf = new byte[total];
            int pos = Encode(frame, buf, 0);
            stream.Write(buf, 0, pos);
        }

        /// <summary>Encodes a frame at <paramref name="offset"/>; the buffer must have room for <see cref="Frame.WireSize"/> bytes.</summary>
        public static int Encode(Frame frame, byte[] dst, int offset)
        {
            int length = Frame.HeaderSize + frame.PayloadCount;
            int p = offset;
            dst[p++] = (byte)length;
            dst[p++] = (byte)(length >> 8);
            dst[p++] = (byte)(length >> 16);
            dst[p++] = (byte)(length >> 24);
            dst[p++] = frame.Version;
            dst[p++] = (byte)frame.Channel;
            dst[p++] = (byte)frame.Type;
            dst[p++] = (byte)(frame.Type >> 8);
            dst[p++] = (byte)frame.Sequence;
            dst[p++] = (byte)(frame.Sequence >> 8);
            dst[p++] = (byte)(frame.Sequence >> 16);
            dst[p++] = (byte)(frame.Sequence >> 24);
            if (frame.PayloadCount > 0)
            {
                Buffer.BlockCopy(frame.Payload, frame.PayloadOffset, dst, p, frame.PayloadCount);
                p += frame.PayloadCount;
            }
            return p - offset;
        }

        /// <summary>Reads one frame, or returns null at a clean end of stream.</summary>
        public static Frame Read(Stream stream, int maxFrame = ProtocolLimits.MaxFrame)
        {
            byte[] prefix = new byte[4];
            int got = ReadAtLeast(stream, prefix, 0, 4);
            if (got == 0)
            {
                return null;
            }
            if (got != 4)
            {
                throw new EndOfStreamException();
            }
            int length = prefix[0] | (prefix[1] << 8) | (prefix[2] << 16) | (prefix[3] << 24);
            if (length < Frame.HeaderSize || length > maxFrame - Frame.PrefixSize)
            {
                throw new ProtocolException("bad frame length " + length);
            }
            byte[] header = new byte[Frame.HeaderSize];
            if (ReadAtLeast(stream, header, 0, header.Length) != header.Length)
            {
                throw new EndOfStreamException();
            }
            byte version = header[0];
            if (version != ProtocolLimits.Version)
            {
                throw new ProtocolException("protocol version " + version + " (this build speaks " + ProtocolLimits.Version + ")");
            }
            Channel channel = (Channel)header[1];
            ushort type = (ushort)(header[2] | (header[3] << 8));
            uint sequence = (uint)(header[4] | (header[5] << 8) | (header[6] << 16) | (header[7] << 24));
            int payloadCount = length - Frame.HeaderSize;
            byte[] payload = new byte[payloadCount];
            if (ReadAtLeast(stream, payload, 0, payloadCount) != payloadCount)
            {
                throw new EndOfStreamException();
            }
            return new Frame(version, channel, type, sequence, payload, 0, payloadCount);
        }

        private static int ReadAtLeast(Stream stream, byte[] buf, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = stream.Read(buf, offset + total, count - total);
                if (n <= 0)
                {
                    break;
                }
                total += n;
            }
            return total;
        }
    }
}
