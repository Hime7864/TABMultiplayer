using System;
using System.Collections.Generic;
using TABMP.NetNext.Checksum;
using TABMP.NetNext.Protocol;
using TABMP.NetNext.Transport;

namespace TABMP.NetNext.Host
{
    /// <summary>One player's host-side state: two connections, start progress, input bookkeeping and checksum state.</summary>
    public sealed class PlayerConnection
    {
        public byte Slot;
        public string Name = "?";
        public int Color = -1;
        public uint SessionToken;

        public TcpTransport Control;
        public TcpTransport Bulk;

        public bool Welcomed;
        public bool Loading;
        public bool InGame;
        public long StartTick = -1;
        public long AttachedAtMs;

        public long CommittedThrough = -1;
        public uint CommitSeq;
        public long SentThrough = -1;
        public long LastWatermarkSent = -1;
        public readonly Dictionary<long, Command[]> Commands = new Dictionary<long, Command[]>();

        public readonly BlockChecksum RemoteChecksums = new BlockChecksum();
        public long LastPingSentMs;
        public double Rtt = -1;

        public SnapshotTransfer Transfer;
        public long SlowSinceMs = -1;

        public bool Connected
        {
            get { return Control != null && Control.Connected; }
        }

        public string Label
        {
            get { return "P" + Slot; }
        }

        public TcpTransport TransportFor(Channel channel)
        {
            if (channel == TABMP.NetNext.Protocol.Channel.Bulk && Bulk != null && Bulk.Connected)
            {
                return Bulk;
            }
            return Control;
        }

        public bool Send(Channel channel, ushort type, byte[] payload, uint sequence = 0)
        {
            TcpTransport transport = TransportFor(channel);
            if (transport == null)
            {
                return false;
            }
            return transport.Send(new Frame(channel, type, sequence, payload));
        }

        public void Close()
        {
            if (Control != null)
            {
                Control.Dispose();
                Control = null;
            }
            if (Bulk != null)
            {
                Bulk.Dispose();
                Bulk = null;
            }
        }
    }
}
