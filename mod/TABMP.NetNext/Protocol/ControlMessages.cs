using System;

namespace TABMP.NetNext.Protocol
{
    public sealed class HelloMessage
    {
        public int Protocol;
        public string ModVersion;
        public string Engine;
        public string Name;
        public int Color;
        public uint SessionToken;
        /// <summary>0 control/input, 1 bulk. A client opens two connections and pairs them by session token.</summary>
        public byte Role;

        public static byte[] Encode(int protocol, string modVersion, string engine, string name, int color, uint sessionToken, byte role)
        {
            WireWriter w = new WireWriter(96);
            w.WriteVarInt(protocol);
            w.WriteString(modVersion ?? "", 64);
            w.WriteString(engine ?? "", 128);
            w.WriteString(name ?? "", 128);
            w.WriteVarInt(color);
            w.WriteVarUInt(sessionToken);
            w.WriteByte(role);
            return w.ToArray();
        }

        public static HelloMessage Decode(WireReader r)
        {
            HelloMessage m = new HelloMessage();
            m.Protocol = (int)r.ReadVarInt();
            m.ModVersion = r.ReadString(64);
            m.Engine = r.ReadString(128);
            m.Name = r.ReadString(128);
            m.Color = (int)r.ReadVarInt();
            m.SessionToken = r.ReadVarUInt();
            m.Role = r.ReadByte();
            r.RequireEnd();
            return m;
        }
    }

    public sealed class WelcomeMessage
    {
        public bool Accepted;
        public string Reason;
        public string HostName;
        public int Slot;

        public static byte[] Encode(bool accepted, string reason, string hostName, int slot)
        {
            WireWriter w = new WireWriter(96);
            w.WriteBoolean(accepted);
            w.WriteString(reason ?? "", 256);
            w.WriteString(hostName ?? "", 128);
            w.WriteVarInt(slot);
            return w.ToArray();
        }

        public static WelcomeMessage Decode(WireReader r)
        {
            WelcomeMessage m = new WelcomeMessage();
            m.Accepted = r.ReadBoolean();
            m.Reason = r.ReadString(256);
            m.HostName = r.ReadString(128);
            m.Slot = (int)r.ReadVarInt();
            r.RequireEnd();
            return m;
        }
    }

    public struct RosterEntry
    {
        public byte Slot;
        public string Name;
        public int Color;
        /// <summary>0 connecting, 1 loading, 2 in game, 3 dropped.</summary>
        public byte State;
    }

    public sealed class RosterMessage
    {
        public RosterEntry[] Entries = Array.Empty<RosterEntry>();

        public static byte[] Encode(RosterEntry[] entries)
        {
            int count = entries == null ? 0 : entries.Length;
            if (count > ProtocolLimits.MaxPlayers)
            {
                throw new ProtocolException("roster too large");
            }
            WireWriter w = new WireWriter(32 + count * 32);
            w.WriteVarUInt((uint)count);
            for (int i = 0; i < count; i++)
            {
                w.WriteByte(entries[i].Slot);
                w.WriteString(entries[i].Name ?? "", 128);
                w.WriteVarInt(entries[i].Color);
                w.WriteByte(entries[i].State);
            }
            return w.ToArray();
        }

        public static RosterMessage Decode(WireReader r)
        {
            RosterMessage m = new RosterMessage();
            uint count = r.ReadVarUInt();
            if (count > ProtocolLimits.MaxPlayers)
            {
                throw new ProtocolException("roster too large");
            }
            m.Entries = new RosterEntry[count];
            for (int i = 0; i < m.Entries.Length; i++)
            {
                RosterEntry e;
                e.Slot = r.ReadByte();
                e.Name = r.ReadString(128);
                e.Color = (int)r.ReadVarInt();
                e.State = r.ReadByte();
                m.Entries[i] = e;
            }
            r.RequireEnd();
            return m;
        }
    }

    public sealed class BeginMessage
    {
        public ulong Seed;
        public long NextId;
        public int InputDelay;
        public long StartTick;
        public byte[] Slots = Array.Empty<byte>();

        public static byte[] Encode(ulong seed, long nextId, int inputDelay, long startTick, byte[] slots)
        {
            int count = slots == null ? 0 : slots.Length;
            WireWriter w = new WireWriter(48);
            w.WriteUInt64(seed);
            w.WriteVarInt(nextId);
            w.WriteVarInt(inputDelay);
            w.WriteVarInt(startTick);
            w.WriteVarUInt((uint)count);
            for (int i = 0; i < count; i++)
            {
                w.WriteByte(slots[i]);
            }
            return w.ToArray();
        }

        public static BeginMessage Decode(WireReader r)
        {
            BeginMessage m = new BeginMessage();
            m.Seed = r.ReadUInt64();
            m.NextId = r.ReadVarInt();
            m.InputDelay = (int)r.ReadVarInt();
            m.StartTick = r.ReadVarInt();
            uint count = r.ReadVarUInt();
            if (count > ProtocolLimits.MaxPlayers)
            {
                throw new ProtocolException("too many slots");
            }
            m.Slots = new byte[count];
            for (int i = 0; i < m.Slots.Length; i++)
            {
                m.Slots[i] = r.ReadByte();
            }
            r.RequireEnd();
            return m;
        }
    }

    public sealed class PingMessage
    {
        public long SentAt;

        public static byte[] Encode(long sentAt)
        {
            WireWriter w = new WireWriter(8);
            w.WriteVarInt(sentAt);
            return w.ToArray();
        }

        public static PingMessage Decode(WireReader r)
        {
            PingMessage m = new PingMessage();
            m.SentAt = r.ReadVarInt();
            r.RequireEnd();
            return m;
        }
    }

    public sealed class PongMessage
    {
        public long Echo;

        public static byte[] Encode(long echo)
        {
            WireWriter w = new WireWriter(8);
            w.WriteVarInt(echo);
            return w.ToArray();
        }

        public static PongMessage Decode(WireReader r)
        {
            PongMessage m = new PongMessage();
            m.Echo = r.ReadVarInt();
            r.RequireEnd();
            return m;
        }
    }

    public sealed class PauseMessage
    {
        public bool Paused;
        public long Tick;

        public static byte[] Encode(bool paused, long tick)
        {
            WireWriter w = new WireWriter(12);
            w.WriteBoolean(paused);
            w.WriteVarInt(tick);
            return w.ToArray();
        }

        public static PauseMessage Decode(WireReader r)
        {
            PauseMessage m = new PauseMessage();
            m.Paused = r.ReadBoolean();
            m.Tick = r.ReadVarInt();
            r.RequireEnd();
            return m;
        }
    }

    public sealed class ChatMessage
    {
        public string Text;

        public static byte[] Encode(string text)
        {
            WireWriter w = new WireWriter(64);
            w.WriteString(text ?? "", 1024);
            return w.ToArray();
        }

        public static ChatMessage Decode(WireReader r)
        {
            ChatMessage m = new ChatMessage();
            m.Text = r.ReadString(1024);
            r.RequireEnd();
            return m;
        }
    }

    public sealed class ByeMessage
    {
        public string Reason;

        public static byte[] Encode(string reason)
        {
            WireWriter w = new WireWriter(64);
            w.WriteString(reason ?? "", 512);
            return w.ToArray();
        }

        public static ByeMessage Decode(WireReader r)
        {
            ByeMessage m = new ByeMessage();
            m.Reason = r.ReadString(512);
            r.RequireEnd();
            return m;
        }
    }

    public sealed class GameOverMessage
    {
        public long Tick;
        public byte Reason;
        public sbyte Colony;

        public static byte[] Encode(long tick, byte reason, sbyte colony)
        {
            WireWriter w = new WireWriter(12);
            w.WriteVarInt(tick);
            w.WriteByte(reason);
            w.WriteByte((byte)colony);
            return w.ToArray();
        }

        public static GameOverMessage Decode(WireReader r)
        {
            GameOverMessage m = new GameOverMessage();
            m.Tick = r.ReadVarInt();
            m.Reason = r.ReadByte();
            m.Colony = unchecked((sbyte)r.ReadByte());
            r.RequireEnd();
            return m;
        }
    }

    public sealed class ResyncRequestMessage
    {
        public string Reason;

        public static byte[] Encode(string reason)
        {
            WireWriter w = new WireWriter(64);
            w.WriteString(reason ?? "", 512);
            return w.ToArray();
        }

        public static ResyncRequestMessage Decode(WireReader r)
        {
            ResyncRequestMessage m = new ResyncRequestMessage();
            m.Reason = r.ReadString(512);
            r.RequireEnd();
            return m;
        }
    }

    public sealed class ResyncBeginMessage
    {
        public long Tick;
        public uint TransferId;

        public static byte[] Encode(long tick, uint transferId)
        {
            WireWriter w = new WireWriter(12);
            w.WriteVarInt(tick);
            w.WriteVarUInt(transferId);
            return w.ToArray();
        }

        public static ResyncBeginMessage Decode(WireReader r)
        {
            ResyncBeginMessage m = new ResyncBeginMessage();
            m.Tick = r.ReadVarInt();
            m.TransferId = r.ReadVarUInt();
            r.RequireEnd();
            return m;
        }
    }

    public sealed class MapPingMessage
    {
        public byte Player;
        public float X;
        public float Y;

        public static byte[] Encode(byte player, float x, float y)
        {
            WireWriter w = new WireWriter(12);
            w.WriteByte(player);
            w.WriteSingle(x);
            w.WriteSingle(y);
            return w.ToArray();
        }

        public static MapPingMessage Decode(WireReader r)
        {
            MapPingMessage m = new MapPingMessage();
            m.Player = r.ReadByte();
            m.X = r.ReadSingle();
            m.Y = r.ReadSingle();
            r.RequireEnd();
            return m;
        }
    }

    public sealed class MayorVoteMessage
    {
        public int Round;
        public byte Player;
        public string Id;
        public string Name;

        public static byte[] Encode(int round, byte player, string id, string name)
        {
            WireWriter w = new WireWriter(64);
            w.WriteVarInt(round);
            w.WriteByte(player);
            w.WriteString(id ?? "", 128);
            w.WriteString(name ?? "", 128);
            return w.ToArray();
        }

        public static MayorVoteMessage Decode(WireReader r)
        {
            MayorVoteMessage m = new MayorVoteMessage();
            m.Round = (int)r.ReadVarInt();
            m.Player = r.ReadByte();
            m.Id = r.ReadString(128);
            m.Name = r.ReadString(128);
            r.RequireEnd();
            return m;
        }
    }

    /// <summary>Host to every player: add this slot to the lockstep at this committed tick (a late joiner).</summary>
    public sealed class PlayerJoinMessage
    {
        public byte Slot;
        public long StartTick;

        public static byte[] Encode(byte slot, long startTick)
        {
            WireWriter w = new WireWriter(12);
            w.WriteByte(slot);
            w.WriteVarInt(startTick);
            return w.ToArray();
        }

        public static PlayerJoinMessage Decode(WireReader r)
        {
            PlayerJoinMessage m = new PlayerJoinMessage();
            m.Slot = r.ReadByte();
            m.StartTick = r.ReadVarInt();
            r.RequireEnd();
            return m;
        }
    }

    /// <summary>Host to every player: this slot is no longer needed after this tick.</summary>
    public sealed class PlayerLeaveMessage
    {
        public byte Slot;
        public long AfterTick;

        public static byte[] Encode(byte slot, long afterTick)
        {
            WireWriter w = new WireWriter(12);
            w.WriteByte(slot);
            w.WriteVarInt(afterTick);
            return w.ToArray();
        }

        public static PlayerLeaveMessage Decode(WireReader r)
        {
            PlayerLeaveMessage m = new PlayerLeaveMessage();
            m.Slot = r.ReadByte();
            m.AfterTick = r.ReadVarInt();
            r.RequireEnd();
            return m;
        }
    }

    /// <summary>Client to host: the snapshot is loaded and the client's next tick has reached the host's committed tick.</summary>
    public sealed class CaughtUpMessage
    {
        public long Tick;

        public static byte[] Encode(long tick)
        {
            WireWriter w = new WireWriter(8);
            w.WriteVarInt(tick);
            return w.ToArray();
        }

        public static CaughtUpMessage Decode(WireReader r)
        {
            CaughtUpMessage m = new CaughtUpMessage();
            m.Tick = r.ReadVarInt();
            r.RequireEnd();
            return m;
        }
    }
}
