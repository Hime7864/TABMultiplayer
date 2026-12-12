using System;

namespace TABMP.NetNext.Protocol
{
    /// <summary>
    /// A block of per-tick checksums. A PC sends one block every <c>ChecksumBlockTicks</c> (15 by default)
    /// instead of one message per tick. On a block mismatch the host probes the exact tick, which is the only
    /// time the full 64-bucket reply is sent.
    /// </summary>
    public sealed class ChecksumBlockMessage
    {
        public long StartTick;
        public uint[] Hashes = Array.Empty<uint>();
        public ulong BlockHash;

        public static byte[] Encode(long startTick, uint[] hashes, ulong blockHash)
        {
            int count = hashes == null ? 0 : hashes.Length;
            if (count > 60)
            {
                throw new ProtocolException("checksum block too long: " + count);
            }
            WireWriter w = new WireWriter(16 + count * 5);
            w.WriteVarInt(startTick);
            w.WriteVarUInt((uint)count);
            for (int i = 0; i < count; i++)
            {
                w.WriteVarUInt(hashes[i]);
            }
            w.WriteUInt64(blockHash);
            return w.ToArray();
        }

        public static ChecksumBlockMessage Decode(WireReader r)
        {
            ChecksumBlockMessage m = new ChecksumBlockMessage();
            m.StartTick = r.ReadVarInt();
            uint count = r.ReadVarUInt();
            if (count > 60)
            {
                throw new ProtocolException("checksum block too long: " + count);
            }
            m.Hashes = new uint[count];
            for (int i = 0; i < m.Hashes.Length; i++)
            {
                m.Hashes[i] = r.ReadVarUInt();
            }
            m.BlockHash = r.ReadUInt64();
            r.RequireEnd();
            return m;
        }

        /// <summary>FNV-1a over (tick, hash), so two blocks with the same ticks and hashes always match.</summary>
        public static ulong Combine(long startTick, uint[] hashes)
        {
            ulong h = 1469598103934665603UL;
            for (int i = 0; i < hashes.Length; i++)
            {
                ulong t = (ulong)(startTick + i);
                h = (h ^ t) * 1099511628211UL;
                h = (h ^ hashes[i]) * 1099511628211UL;
            }
            return h;
        }

        /// <summary>The first tick index whose hash differs, or -1.</summary>
        public int FirstDifference(ChecksumBlockMessage other)
        {
            if (other == null || other.StartTick != StartTick)
            {
                return 0;
            }
            int n = Math.Min(Hashes.Length, other.Hashes.Length);
            for (int i = 0; i < n; i++)
            {
                if (Hashes[i] != other.Hashes[i])
                {
                    return i;
                }
            }
            return Hashes.Length == other.Hashes.Length ? -1 : n;
        }
    }

    public sealed class ChecksumProbeMessage
    {
        public long Tick;

        public static byte[] Encode(long tick)
        {
            WireWriter w = new WireWriter(8);
            w.WriteVarInt(tick);
            return w.ToArray();
        }

        public static ChecksumProbeMessage Decode(WireReader r)
        {
            ChecksumProbeMessage m = new ChecksumProbeMessage();
            m.Tick = r.ReadVarInt();
            r.RequireEnd();
            return m;
        }
    }

    /// <summary>The exact tick's full hash and its 64 id buckets, sent only after a probe.</summary>
    public sealed class ChecksumReplyMessage
    {
        public long Tick;
        public ulong Hash;
        public ulong[] Buckets = Array.Empty<ulong>();

        public static byte[] Encode(long tick, ulong hash, ulong[] buckets)
        {
            int count = buckets == null ? 0 : buckets.Length;
            if (count > ProtocolLimits.ChecksumBuckets)
            {
                throw new ProtocolException("too many buckets");
            }
            WireWriter w = new WireWriter(16 + count * 8);
            w.WriteVarInt(tick);
            w.WriteUInt64(hash);
            w.WriteVarUInt((uint)count);
            for (int i = 0; i < count; i++)
            {
                w.WriteUInt64(buckets[i]);
            }
            return w.ToArray();
        }

        public static ChecksumReplyMessage Decode(WireReader r)
        {
            ChecksumReplyMessage m = new ChecksumReplyMessage();
            m.Tick = r.ReadVarInt();
            m.Hash = r.ReadUInt64();
            uint count = r.ReadVarUInt();
            if (count > ProtocolLimits.ChecksumBuckets)
            {
                throw new ProtocolException("too many buckets");
            }
            m.Buckets = new ulong[count];
            for (int i = 0; i < m.Buckets.Length; i++)
            {
                m.Buckets[i] = r.ReadUInt64();
            }
            r.RequireEnd();
            return m;
        }
    }
}
