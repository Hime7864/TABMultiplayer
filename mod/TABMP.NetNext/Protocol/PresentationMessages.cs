using System;

namespace TABMP.NetNext.Protocol
{
    [Flags]
    public enum PresentationFlags : byte
    {
        None = 0,
        CursorOn = 1,
        GhostOn = 2,
        GhostValid = 4
    }

    /// <summary>
    /// A player's presentation state: cursor and building-ghost. Coordinates are fixed point at 1/64 cell
    /// (a ushort covers 1024 cells, the engine's maximum is 512). The host keeps the latest state per player
    /// and broadcasts one frame per interval; this message is only sent by a client when its state changed.
    /// </summary>
    public struct PresentationState
    {
        public byte Player;
        public uint Version;
        public PresentationFlags Flags;
        public ushort CursorX;
        public ushort CursorY;
        public ushort GhostX;
        public ushort GhostY;
        public ushort GhostW;
        public ushort GhostH;
        public string GhostType;

        public const float Scale = 64f;

        public static ushort Quantize(float cells)
        {
            float v = cells * Scale;
            if (v <= 0f)
            {
                return 0;
            }
            if (v >= 65535f)
            {
                return 65535;
            }
            return (ushort)Math.Round(v);
        }

        public static float Dequantize(ushort value)
        {
            return value / Scale;
        }
    }

    public sealed class PresentationStateMessage
    {
        public PresentationState State;

        public static byte[] Encode(PresentationState s)
        {
            WireWriter w = new WireWriter(32);
            w.WriteVarUInt(s.Version);
            w.WriteByte((byte)s.Flags);
            w.WriteUInt16(s.CursorX);
            w.WriteUInt16(s.CursorY);
            w.WriteUInt16(s.GhostX);
            w.WriteUInt16(s.GhostY);
            w.WriteUInt16(s.GhostW);
            w.WriteUInt16(s.GhostH);
            w.WriteString(s.GhostType ?? "", 64);
            return w.ToArray();
        }

        public static PresentationState Decode(WireReader r)
        {
            PresentationState s;
            s.Player = 0;
            s.Version = r.ReadVarUInt();
            s.Flags = (PresentationFlags)r.ReadByte();
            s.CursorX = r.ReadUInt16();
            s.CursorY = r.ReadUInt16();
            s.GhostX = r.ReadUInt16();
            s.GhostY = r.ReadUInt16();
            s.GhostW = r.ReadUInt16();
            s.GhostH = r.ReadUInt16();
            s.GhostType = r.ReadString(64);
            r.RequireEnd();
            return s;
        }
    }

    /// <summary>One host frame with the changed presentation states of every player. One payload per interval, shared by all clients.</summary>
    public sealed class PresentationFrameMessage
    {
        public PresentationState[] States = Array.Empty<PresentationState>();

        public static byte[] Encode(PresentationState[] states)
        {
            int count = states == null ? 0 : states.Length;
            if (count > ProtocolLimits.MaxPlayers)
            {
                throw new ProtocolException("too many presentation states");
            }
            WireWriter w = new WireWriter(16 + count * 20);
            w.WriteVarUInt((uint)count);
            for (int i = 0; i < count; i++)
            {
                PresentationState s = states[i];
                w.WriteByte(s.Player);
                w.WriteVarUInt(s.Version);
                w.WriteByte((byte)s.Flags);
                w.WriteUInt16(s.CursorX);
                w.WriteUInt16(s.CursorY);
                w.WriteUInt16(s.GhostX);
                w.WriteUInt16(s.GhostY);
                w.WriteUInt16(s.GhostW);
                w.WriteUInt16(s.GhostH);
                w.WriteString(s.GhostType ?? "", 64);
            }
            return w.ToArray();
        }

        public static PresentationFrameMessage Decode(WireReader r)
        {
            PresentationFrameMessage m = new PresentationFrameMessage();
            uint count = r.ReadVarUInt();
            if (count > ProtocolLimits.MaxPlayers)
            {
                throw new ProtocolException("too many presentation states");
            }
            m.States = new PresentationState[count];
            for (int i = 0; i < m.States.Length; i++)
            {
                PresentationState s;
                s.Player = r.ReadByte();
                if (s.Player >= ProtocolLimits.MaxPlayers)
                {
                    throw new ProtocolException("player " + s.Player);
                }
                s.Version = r.ReadVarUInt();
                s.Flags = (PresentationFlags)r.ReadByte();
                s.CursorX = r.ReadUInt16();
                s.CursorY = r.ReadUInt16();
                s.GhostX = r.ReadUInt16();
                s.GhostY = r.ReadUInt16();
                s.GhostW = r.ReadUInt16();
                s.GhostH = r.ReadUInt16();
                s.GhostType = r.ReadString(64);
                m.States[i] = s;
            }
            r.RequireEnd();
            return m;
        }
    }
}
