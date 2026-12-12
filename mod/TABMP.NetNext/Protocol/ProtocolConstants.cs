using System;

namespace TABMP.NetNext.Protocol
{
    /// <summary>
    /// Logical channels multiplexed over one reliable, ordered transport (TCP, or the Steam tunnel's
    /// reliable/ordered channel). Channels are scheduling classes, not separate sockets: the writer always
    /// drains Control and Input first, so a bulk snapshot can never sit in front of a tick's commands.
    /// </summary>
    public enum Channel : byte
    {
        Control = 0,
        Input = 1,
        Checksum = 2,
        Presentation = 3,
        Bulk = 4,
        Diagnostics = 5
    }

    /// <summary>
    /// Wire message types. The values are the protocol: never renumber them. They are deliberately not the
    /// old TABMP values; this is protocol version 2 and the old enum stays untouched in the old mod.
    /// </summary>
    public enum MessageType : ushort
    {
        Hello = 1,
        Welcome = 2,
        Ping = 3,
        Pong = 4,

        Roster = 10,
        Begin = 11,
        /// <summary>A player was added to the lockstep roster at this committed tick (late join).</summary>
        PlayerJoin = 12,
        /// <summary>A player left the lockstep roster after this tick.</summary>
        PlayerLeave = 13,
        /// <summary>Client to host: the snapshot was loaded and the client has fast-forwarded to the host's tick.</summary>
        CaughtUp = 14,

        InputCommit = 20,
        InputWatermark = 21,
        InputBatch = 22,
        InputHistory = 23,

        ChecksumBlock = 30,
        ChecksumProbe = 31,
        ChecksumReply = 32,

        PresentationState = 40,
        PresentationFrame = 41,

        SnapshotManifest = 50,
        BulkChunk = 51,
        BulkAck = 52,
        SnapshotComplete = 53,
        SnapshotLoaded = 54,

        ResyncRequest = 60,
        ResyncBegin = 61,

        Pause = 70,
        Chat = 71,
        GameOver = 72,
        Bye = 73,
        MapPing = 74,
        MayorVote = 75,

        ServerStats = 80
    }

    /// <summary>Hard limits. Every one of them is checked before an allocation.</summary>
    public static class ProtocolLimits
    {
        /// <summary>Protocol version carried in every frame.</summary>
        public const byte Version = 2;

        /// <summary>The largest control/input/checksum/presentation frame. A snapshot never uses one frame.</summary>
        public const int MaxFrame = 1024 * 1024;

        /// <summary>The largest bulk chunk payload (compressed bytes).</summary>
        public const int MaxBulkChunk = 64 * 1024 - 1;

        /// <summary>The largest command list in one input message.</summary>
        public const int MaxCommands = 4096;

        /// <summary>The largest command payload.</summary>
        public const int MaxCommandBytes = 256 * 1024;

        /// <summary>The largest string (name, reason, chat).</summary>
        public const int MaxStringBytes = 4096;

        /// <summary>The most players in a session.</summary>
        public const int MaxPlayers = 8;

        /// <summary>The most snapshot files in one manifest.</summary>
        public const int MaxSnapshotFiles = 16;

        /// <summary>The largest snapshot file name.</summary>
        public const int MaxFileNameBytes = 128;

        /// <summary>How many ticks of input history the host keeps for late joiners and fast-forward.</summary>
        public const int HistoryTicks = 30 * 120;

        /// <summary>Checksum buckets used to narrow a divergence.</summary>
        public const int ChecksumBuckets = 64;
    }

    /// <summary>Thrown when a frame or message violates the protocol. The connection is closed on this.</summary>
    public sealed class ProtocolException : Exception
    {
        public ProtocolException(string message) : base(message)
        {
        }
    }
}
