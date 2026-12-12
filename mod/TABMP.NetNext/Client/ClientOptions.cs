using System;

namespace TABMP.NetNext.Client
{
    public sealed class ClientOptions
    {
        /// <summary>How often an idle client sends a watermark (3 ticks at 30 Hz).</summary>
        public int WatermarkIntervalMs = 33;

        /// <summary>How often a client may send a presentation state.</summary>
        public int PresentationIntervalMs = 100;

        /// <summary>Per-tick hashes are grouped into one block per this many ticks.</summary>
        public int ChecksumBlockTicks = 15;

        /// <summary>Ping period.</summary>
        public int PingIntervalMs = 2000;

        /// <summary>How many ticks a late joiner may fast-forward in one PumpTick call.</summary>
        public int MaxCatchUpTicks = 120;

        /// <summary>Load a completed snapshot automatically (tests/harness); a game integration turns this off.</summary>
        public bool AutoLoadSnapshots = true;

        /// <summary>Where downloaded snapshot files are written. Empty means a temp directory.</summary>
        public string SnapshotDirectory = "";
    }
}
