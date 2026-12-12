using System;

namespace TABMP.NetNext.Protocol
{
    /// <summary>
    /// One deterministic input command. It is the new wire shape of the old NetCommand: kind, issue time,
    /// per-player sequence and opaque data. Commands are applied in (IssueTime, Player, Seq) order on every PC.
    /// </summary>
    public struct Command
    {
        public byte Player;
        public ushort Kind;
        public long IssueTime;
        public uint Seq;
        public byte[] Data;

        public Command(ushort kind, long issueTime, uint seq, byte[] data)
        {
            Player = 0;
            Kind = kind;
            IssueTime = issueTime;
            Seq = seq;
            Data = data ?? Array.Empty<byte>();
        }

        public void Write(WireWriter w)
        {
            w.WriteVarUInt(Kind);
            w.WriteVarInt(IssueTime);
            w.WriteVarUInt(Seq);
            w.WriteBytes(Data);
        }

        public static Command Read(WireReader r)
        {
            ushort kind = (ushort)r.ReadVarUInt();
            long issueTime = r.ReadVarInt();
            uint seq = r.ReadVarUInt();
            byte[] data = r.ReadBytes(ProtocolLimits.MaxCommandBytes);
            return new Command(kind, issueTime, seq, data);
        }
    }

    /// <summary>A list of commands for one tick, as a client commits it.</summary>
    public sealed class InputCommitMessage
    {
        public long Tick;
        public uint CommitSeq;
        public Command[] Commands;

        public static byte[] Encode(long tick, uint commitSeq, Command[] commands)
        {
            WireWriter w = new WireWriter(64 + (commands == null ? 0 : commands.Length * 16));
            w.WriteVarInt(tick);
            w.WriteVarUInt(commitSeq);
            WriteCommands(w, commands);
            return w.ToArray();
        }

        public static InputCommitMessage Decode(WireReader r)
        {
            InputCommitMessage m = new InputCommitMessage();
            m.Tick = r.ReadVarInt();
            m.CommitSeq = r.ReadVarUInt();
            m.Commands = ReadCommands(r);
            r.RequireEnd();
            return m;
        }

        internal static void WriteCommands(WireWriter w, Command[] commands)
        {
            int count = commands == null ? 0 : commands.Length;
            if (count > ProtocolLimits.MaxCommands)
            {
                throw new ProtocolException("too many commands: " + count);
            }
            w.WriteVarUInt((uint)count);
            for (int i = 0; i < count; i++)
            {
                commands[i].Write(w);
            }
        }

        internal static Command[] ReadCommands(WireReader r)
        {
            uint count = r.ReadVarUInt();
            if (count > ProtocolLimits.MaxCommands)
            {
                throw new ProtocolException("too many commands: " + count);
            }
            if (count == 0)
            {
                return Array.Empty<Command>();
            }
            Command[] commands = new Command[count];
            for (int i = 0; i < commands.Length; i++)
            {
                commands[i] = Command.Read(r);
            }
            return commands;
        }
    }

    /// <summary>
    /// "I have committed every tick through <see cref="ThroughTick"/>, and <see cref="CommitSeq"/> is the
    /// last command message I sent." Sent instead of an empty per-tick input. This is the message that makes
    /// an idle player cost almost nothing.
    /// </summary>
    public sealed class InputWatermarkMessage
    {
        public long ThroughTick;
        public uint CommitSeq;

        public static byte[] Encode(long throughTick, uint commitSeq)
        {
            WireWriter w = new WireWriter(16);
            w.WriteVarInt(throughTick);
            w.WriteVarUInt(commitSeq);
            return w.ToArray();
        }

        public static InputWatermarkMessage Decode(WireReader r)
        {
            InputWatermarkMessage m = new InputWatermarkMessage();
            m.ThroughTick = r.ReadVarInt();
            m.CommitSeq = r.ReadVarUInt();
            r.RequireEnd();
            return m;
        }
    }

    public struct InputEntry
    {
        public byte Player;
        public long Tick;
        public Command[] Commands;
    }

    public struct WatermarkEntry
    {
        public byte Player;
        public long ThroughTick;
    }

    /// <summary>
    /// The host's single fan-out message: every player's new commands plus every player's watermark. One
    /// payload is serialized per flush and shared by every recipient; the sender's own commands are included
    /// and ignored by it. This is what turns N x (N-1) relays into N-1 frames.
    /// </summary>
    public sealed class InputBatchMessage
    {
        public uint BatchSeq;
        public InputEntry[] Entries = Array.Empty<InputEntry>();
        public WatermarkEntry[] Watermarks = Array.Empty<WatermarkEntry>();

        public static byte[] Encode(uint batchSeq, InputEntry[] entries, WatermarkEntry[] watermarks, bool history)
        {
            int size = 32;
            if (entries != null)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    size += 24 + (entries[i].Commands == null ? 0 : entries[i].Commands.Length * 12);
                }
            }
            WireWriter w = new WireWriter(size);
            w.WriteVarUInt(batchSeq);
            w.WriteBoolean(history);
            int ec = entries == null ? 0 : entries.Length;
            if (ec > ProtocolLimits.MaxPlayers * ProtocolLimits.MaxCommands)
            {
                throw new ProtocolException("too many input entries");
            }
            w.WriteVarUInt((uint)ec);
            for (int i = 0; i < ec; i++)
            {
                w.WriteByte(entries[i].Player);
                w.WriteVarInt(entries[i].Tick);
                InputCommitMessage.WriteCommands(w, entries[i].Commands);
            }
            int wc = watermarks == null ? 0 : watermarks.Length;
            if (wc > ProtocolLimits.MaxPlayers)
            {
                throw new ProtocolException("too many watermarks");
            }
            w.WriteVarUInt((uint)wc);
            for (int i = 0; i < wc; i++)
            {
                w.WriteByte(watermarks[i].Player);
                w.WriteVarInt(watermarks[i].ThroughTick);
            }
            return w.ToArray();
        }

        public static InputBatchMessage Decode(WireReader r)
        {
            InputBatchMessage m = new InputBatchMessage();
            m.BatchSeq = r.ReadVarUInt();
            m.History = r.ReadBoolean();
            uint ec = r.ReadVarUInt();
            if (ec > ProtocolLimits.MaxPlayers * ProtocolLimits.MaxCommands)
            {
                throw new ProtocolException("too many input entries");
            }
            m.Entries = new InputEntry[ec];
            for (int i = 0; i < m.Entries.Length; i++)
            {
                InputEntry e;
                e.Player = r.ReadByte();
                if (e.Player >= ProtocolLimits.MaxPlayers)
                {
                    throw new ProtocolException("player " + e.Player);
                }
                e.Tick = r.ReadVarInt();
                e.Commands = InputCommitMessage.ReadCommands(r);
                for (int c = 0; c < e.Commands.Length; c++)
                {
                    e.Commands[c].Player = e.Player;
                }
                m.Entries[i] = e;
            }
            uint wc = r.ReadVarUInt();
            if (wc > ProtocolLimits.MaxPlayers)
            {
                throw new ProtocolException("too many watermarks");
            }
            m.Watermarks = new WatermarkEntry[wc];
            for (int i = 0; i < m.Watermarks.Length; i++)
            {
                WatermarkEntry e;
                e.Player = r.ReadByte();
                if (e.Player >= ProtocolLimits.MaxPlayers)
                {
                    throw new ProtocolException("player " + e.Player);
                }
                e.ThroughTick = r.ReadVarInt();
                m.Watermarks[i] = e;
            }
            r.RequireEnd();
            return m;
        }

        public bool History;
    }
}
