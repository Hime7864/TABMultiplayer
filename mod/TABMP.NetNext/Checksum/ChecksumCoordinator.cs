using System;
using System.Collections.Generic;
using TABMP.NetNext.Protocol;

namespace TABMP.NetNext.Checksum
{
    /// <summary>
    /// Compares per-tick hashes in blocks. A block mismatch sends one probe for the exact tick; only a real
    /// divergence escalates to a repair. This replaces one checksum message per tick per player with one
    /// message per block, and keeps the exact-tick path for diagnosis.
    /// </summary>
    public sealed class ChecksumCoordinator
    {
        private readonly bool _host;
        private readonly byte _me;
        private readonly BlockChecksum _local;
        private readonly Dictionary<long, ChecksumBlockMessage> _localBlocks = new Dictionary<long, ChecksumBlockMessage>();
        private readonly Dictionary<long, ulong> _fullHashes = new Dictionary<long, ulong>();
        private readonly Dictionary<byte, ChecksumBlockMessage> _peerBlocks = new Dictionary<byte, ChecksumBlockMessage>();
        private readonly HashSet<long> _probed = new HashSet<long>();
        private readonly Action<byte, ushort, byte[]> _sendTo;
        private readonly Action<ushort, byte[]> _broadcast;
        private readonly Func<ulong[]> _buckets;

        public event Action<byte, long> Diverged;

        public ChecksumCoordinator(bool host, byte me, int blockTicks, Action<byte, ushort, byte[]> sendTo,
            Action<ushort, byte[]> broadcast, Func<ulong[]> buckets)
        {
            _host = host;
            _me = me;
            _local = new BlockChecksum(blockTicks);
            _sendTo = sendTo;
            _broadcast = broadcast;
            _buckets = buckets;
        }

        public BlockChecksum Local { get { return _local; } }

        /// <summary>Adds this PC's full hash for a tick. Emits a block every N ticks.</summary>
        public void AddLocal(long tick, ulong fullHash)
        {
            _fullHashes[tick] = fullHash;
            ChecksumBlockMessage block = _local.Add(tick, fullHash);
            if (block == null)
            {
                return;
            }
            _localBlocks[block.StartTick] = block;
            Trim();
            if (_host)
            {
                _broadcast((ushort)MessageType.ChecksumBlock,
                    ChecksumBlockMessage.Encode(block.StartTick, block.Hashes, block.BlockHash));
                foreach (KeyValuePair<byte, ChecksumBlockMessage> peer in _peerBlocks)
                {
                    Compare(peer.Key, block, peer.Value);
                }
            }
            else
            {
                _sendTo(0, (ushort)MessageType.ChecksumBlock,
                    ChecksumBlockMessage.Encode(block.StartTick, block.Hashes, block.BlockHash));
                ChecksumBlockMessage hostBlock;
                if (_peerBlocks.TryGetValue(0, out hostBlock))
                {
                    Compare(0, block, hostBlock);
                }
            }
        }

        public void OnBlock(byte from, ChecksumBlockMessage block)
        {
            _peerBlocks[from] = block;
            ChecksumBlockMessage local;
            if (_localBlocks.TryGetValue(block.StartTick, out local))
            {
                Compare(from, local, block);
            }
        }

        private void Compare(byte from, ChecksumBlockMessage mine, ChecksumBlockMessage theirs)
        {
            BlockComparison cmp = BlockCompare.Compare(mine, theirs);
            if (cmp.Match || cmp.FirstTick < 0)
            {
                return;
            }
            long key = ((long)from << 56) ^ cmp.FirstTick;
            if (!_probed.Add(key))
            {
                return;
            }
            if (_host)
            {
                _sendTo(from, (ushort)MessageType.ChecksumProbe, ChecksumProbeMessage.Encode(cmp.FirstTick));
            }
            else
            {
                _sendTo(0, (ushort)MessageType.ChecksumProbe, ChecksumProbeMessage.Encode(cmp.FirstTick));
            }
        }

        public void OnProbe(byte from, ChecksumProbeMessage probe)
        {
            ulong hash;
            if (!_fullHashes.TryGetValue(probe.Tick, out hash))
            {
                return;
            }
            ulong[] buckets = _buckets == null ? Array.Empty<ulong>() : _buckets();
            _sendTo(from, (ushort)MessageType.ChecksumReply,
                ChecksumReplyMessage.Encode(probe.Tick, hash, buckets));
        }

        public void OnReply(byte from, ChecksumReplyMessage reply)
        {
            ulong mine;
            if (!_fullHashes.TryGetValue(reply.Tick, out mine))
            {
                return;
            }
            if (mine == reply.Hash)
            {
                return;
            }
            byte repair = _host ? from : _me;
            Action<byte, long> handler = Diverged;
            if (handler != null)
            {
                handler(repair, reply.Tick);
            }
        }

        public void Reset()
        {
            _local.Reset();
            _localBlocks.Clear();
            _fullHashes.Clear();
            _peerBlocks.Clear();
            _probed.Clear();
        }

        private void Trim()
        {
            if (_localBlocks.Count <= 8)
            {
                return;
            }
            long oldest = long.MaxValue;
            foreach (long tick in _localBlocks.Keys)
            {
                if (tick < oldest)
                {
                    oldest = tick;
                }
            }
            _localBlocks.Remove(oldest);
            if (_fullHashes.Count > 4096)
            {
                List<long> remove = new List<long>();
                foreach (long tick in _fullHashes.Keys)
                {
                    if (tick < oldest - 600)
                    {
                        remove.Add(tick);
                    }
                }
                for (int i = 0; i < remove.Count; i++)
                {
                    _fullHashes.Remove(remove[i]);
                }
            }
        }
    }
}
