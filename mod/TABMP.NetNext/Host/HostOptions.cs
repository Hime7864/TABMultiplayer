using System;

namespace TABMP.NetNext.Host
{
    public sealed class HostOptions
    {
        /// <summary>How often the input aggregator may emit a batch. 2 ms coalesces a frame's commits.</summary>
        public int InputFlushMs = 2;

        /// <summary>How often an idle player sends a watermark. 100 ms is 3 ticks at 30 Hz.</summary>
        public int WatermarkIntervalMs = 33;

        /// <summary>How often the host sends one presentation frame. 100 ms is plenty for cursors and ghosts.</summary>
        public int PresentationIntervalMs = 100;

        /// <summary>Per-tick hashes are grouped into one message per this many ticks.</summary>
        public int ChecksumBlockTicks = 15;

        /// <summary>How many ticks of input history the host keeps for late joiners and repairs (30 Hz x 120 s).</summary>
        public int HistoryTicks = 30 * 120;

        /// <summary>Bulk transfer window: unacknowledged bytes per joining client.</summary>
        public int BulkWindowBytes = 1024 * 1024;

        /// <summary>Raw bytes per bulk chunk before compression.</summary>
        public int BulkChunkBytes = 32 * 1024;

        /// <summary>Per-peer outbound queue limit.</summary>
        public int MaxQueuedBytes = 8 * 1024 * 1024;

        /// <summary>Ping period.</summary>
        public int PingIntervalMs = 2000;

        /// <summary>Disconnect a peer whose outbound queue stays over the limit for this long.</summary>
        public int SlowPeerGraceMs = 5000;

        /// <summary>Send presentation at all. Clients can still disable their own cursor with a subscription flag.</summary>
        public bool Presentation = true;

        /// <summary>Maximum players, 2..8.</summary>
        public int MaxPlayers = 8;

        /// <summary>Protocol version accepted.</summary>
        public int Protocol = 2;
    }
}
