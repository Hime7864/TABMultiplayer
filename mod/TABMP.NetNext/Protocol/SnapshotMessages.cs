using System;
using System.Collections.Generic;

namespace TABMP.NetNext.Protocol
{
    public sealed class SnapshotFile
    {
        public byte FileId;
        public string Name;
        public long Length;
        public uint Crc32;
    }

    public struct SnapshotPlayer
    {
        public byte Slot;
        public string Name;
        public int Color;
    }

    /// <summary>
    /// What a joining or repairing client needs before it can run: the snapshot tick, the simulation seed,
    /// the next entity id and the roster, plus one entry per file. The files themselves travel as chunks on
    /// the Bulk channel, unicast to this client only.
    /// </summary>
    public sealed class SnapshotManifestMessage
    {
        public uint TransferId;
        public long Tick;
        public ulong Seed;
        public long NextId;
        public int InputDelay;
        public SnapshotPlayer[] Roster = Array.Empty<SnapshotPlayer>();
        public SnapshotFile[] Files = Array.Empty<SnapshotFile>();
        public bool Repair;

        public static byte[] Encode(uint transferId, long tick, ulong seed, long nextId, int inputDelay,
            SnapshotPlayer[] roster, SnapshotFile[] files, bool repair)
        {
            int rc = roster == null ? 0 : roster.Length;
            int fc = files == null ? 0 : files.Length;
            if (rc > ProtocolLimits.MaxPlayers || fc > ProtocolLimits.MaxSnapshotFiles)
            {
                throw new ProtocolException("snapshot manifest too large");
            }
            WireWriter w = new WireWriter(128 + fc * 64);
            w.WriteVarUInt(transferId);
            w.WriteVarInt(tick);
            w.WriteUInt64(seed);
            w.WriteVarInt(nextId);
            w.WriteVarInt(inputDelay);
            w.WriteBoolean(repair);
            w.WriteVarUInt((uint)rc);
            for (int i = 0; i < rc; i++)
            {
                w.WriteByte(roster[i].Slot);
                w.WriteString(roster[i].Name ?? "", 128);
                w.WriteVarInt(roster[i].Color);
            }
            w.WriteVarUInt((uint)fc);
            for (int i = 0; i < fc; i++)
            {
                w.WriteByte(files[i].FileId);
                w.WriteString(files[i].Name ?? "", ProtocolLimits.MaxFileNameBytes);
                w.WriteVarInt(files[i].Length);
                w.WriteUInt32(files[i].Crc32);
            }
            return w.ToArray();
        }

        public static SnapshotManifestMessage Decode(WireReader r)
        {
            SnapshotManifestMessage m = new SnapshotManifestMessage();
            m.TransferId = r.ReadVarUInt();
            m.Tick = r.ReadVarInt();
            m.Seed = r.ReadUInt64();
            m.NextId = r.ReadVarInt();
            m.InputDelay = (int)r.ReadVarInt();
            m.Repair = r.ReadBoolean();
            uint rc = r.ReadVarUInt();
            if (rc > ProtocolLimits.MaxPlayers)
            {
                throw new ProtocolException("snapshot roster too large");
            }
            m.Roster = new SnapshotPlayer[rc];
            for (int i = 0; i < m.Roster.Length; i++)
            {
                SnapshotPlayer p;
                p.Slot = r.ReadByte();
                p.Name = r.ReadString(128);
                p.Color = (int)r.ReadVarInt();
                m.Roster[i] = p;
            }
            uint fc = r.ReadVarUInt();
            if (fc > ProtocolLimits.MaxSnapshotFiles)
            {
                throw new ProtocolException("snapshot file count too large");
            }
            m.Files = new SnapshotFile[fc];
            for (int i = 0; i < m.Files.Length; i++)
            {
                SnapshotFile f = new SnapshotFile();
                f.FileId = r.ReadByte();
                f.Name = r.ReadString(ProtocolLimits.MaxFileNameBytes);
                f.Length = r.ReadVarInt();
                f.Crc32 = r.ReadUInt32();
                if (f.Length < 0)
                {
                    throw new ProtocolException("negative file length");
                }
                m.Files[i] = f;
            }
            r.RequireEnd();
            return m;
        }
    }

    /// <summary>
    /// One chunk of a snapshot file. Chunks are at most 64 KiB raw and may be deflated. The CRC is over the
    /// uncompressed bytes. A reconnect resumes at the receiver's acknowledged offset.
    /// </summary>
    public sealed class BulkChunkMessage
    {
        public uint TransferId;
        public byte FileId;
        public long Offset;
        public ushort RawLength;
        public ushort CompressedLength;
        public uint Crc32;
        public byte[] Data;

        public static byte[] Encode(uint transferId, byte fileId, long offset, ushort rawLength,
            ushort compressedLength, uint crc32, byte[] data)
        {
            if (data == null || data.Length > ProtocolLimits.MaxBulkChunk)
            {
                throw new ProtocolException("bad bulk chunk length");
            }
            WireWriter w = new WireWriter(24 + data.Length);
            w.WriteVarUInt(transferId);
            w.WriteByte(fileId);
            w.WriteVarInt(offset);
            w.WriteUInt16(rawLength);
            w.WriteUInt16(compressedLength);
            w.WriteUInt32(crc32);
            w.WriteBytes(data, ProtocolLimits.MaxBulkChunk);
            return w.ToArray();
        }

        public static BulkChunkMessage Decode(WireReader r)
        {
            BulkChunkMessage m = new BulkChunkMessage();
            m.TransferId = r.ReadVarUInt();
            m.FileId = r.ReadByte();
            m.Offset = r.ReadVarInt();
            m.RawLength = r.ReadUInt16();
            m.CompressedLength = r.ReadUInt16();
            m.Crc32 = r.ReadUInt32();
            if (m.RawLength > ProtocolLimits.MaxBulkChunk || m.CompressedLength > ProtocolLimits.MaxBulkChunk)
            {
                throw new ProtocolException("bulk chunk over the limit");
            }
            m.Data = r.ReadBytes(ProtocolLimits.MaxBulkChunk);
            if (m.Data.Length != m.CompressedLength)
            {
                throw new ProtocolException("bulk chunk length mismatch");
            }
            r.RequireEnd();
            return m;
        }
    }

    public sealed class BulkAckMessage
    {
        public uint TransferId;
        public byte FileId;
        public long ReceivedThrough;
        public bool Complete;

        public static byte[] Encode(uint transferId, byte fileId, long receivedThrough, bool complete)
        {
            WireWriter w = new WireWriter(24);
            w.WriteVarUInt(transferId);
            w.WriteByte(fileId);
            w.WriteVarInt(receivedThrough);
            w.WriteBoolean(complete);
            return w.ToArray();
        }

        public static BulkAckMessage Decode(WireReader r)
        {
            BulkAckMessage m = new BulkAckMessage();
            m.TransferId = r.ReadVarUInt();
            m.FileId = r.ReadByte();
            m.ReceivedThrough = r.ReadVarInt();
            m.Complete = r.ReadBoolean();
            r.RequireEnd();
            return m;
        }
    }

    public sealed class SnapshotCompleteMessage
    {
        public uint TransferId;

        public static byte[] Encode(uint transferId)
        {
            WireWriter w = new WireWriter(8);
            w.WriteVarUInt(transferId);
            return w.ToArray();
        }

        public static SnapshotCompleteMessage Decode(WireReader r)
        {
            SnapshotCompleteMessage m = new SnapshotCompleteMessage();
            m.TransferId = r.ReadVarUInt();
            r.RequireEnd();
            return m;
        }
    }

    public sealed class SnapshotLoadedMessage
    {
        public uint TransferId;
        public long Tick;
        public ulong LoadHash;

        public static byte[] Encode(uint transferId, long tick, ulong loadHash)
        {
            WireWriter w = new WireWriter(24);
            w.WriteVarUInt(transferId);
            w.WriteVarInt(tick);
            w.WriteUInt64(loadHash);
            return w.ToArray();
        }

        public static SnapshotLoadedMessage Decode(WireReader r)
        {
            SnapshotLoadedMessage m = new SnapshotLoadedMessage();
            m.TransferId = r.ReadVarUInt();
            m.Tick = r.ReadVarInt();
            m.LoadHash = r.ReadUInt64();
            r.RequireEnd();
            return m;
        }
    }

    /// <summary>CRC-32 (IEEE), used per bulk chunk. Small and allocation-free.</summary>
    public static class Crc32
    {
        private static readonly uint[] Table = BuildTable();

        private static uint[] BuildTable()
        {
            uint[] table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                {
                    c = ((c & 1) != 0) ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                }
                table[i] = c;
            }
            return table;
        }

        public static uint Compute(byte[] data, int offset, int count)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < count; i++)
            {
                crc = Table[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
            }
            return crc ^ 0xFFFFFFFFu;
        }
    }
}
