using System;
using System.Collections.Generic;
using TABMP.NetNext.Protocol;

namespace TABMP.NetNext.Checksum
{
    /// <summary>
    /// Builds one <see cref="ChecksumBlockMessage"/> per N ticks. Per-tick hashes stay in a ring so a probe for
    /// an exact tick can still be answered after the block was sent. A mismatch costs one probe/reply, not a
    /// stream of full snapshots.
    /// </summary>
    public sealed class BlockChecksum
    {
        private readonly int _blockTicks;
        private readonly int _ringTicks;
        private readonly long[] _ticks;
        private readonly uint[] _hashes;
        private int _head;
        private int _count;
        private long _blockStart = -1;
        private uint[] _blockHashes;
        private int _blockCount;

        public BlockChecksum(int blockTicks = 15, int ringTicks = 120)
        {
            if (blockTicks < 1 || blockTicks > 60)
            {
                throw new ArgumentOutOfRangeException("blockTicks");
            }
            _blockTicks = blockTicks;
            _ringTicks = Math.Max(blockTicks * 4, ringTicks);
            _ticks = new long[_ringTicks];
            _hashes = new uint[_ringTicks];
            _blockHashes = new uint[blockTicks];
            for (int i = 0; i < _ticks.Length; i++)
            {
                _ticks[i] = long.MinValue;
            }
        }

        public int BlockTicks { get { return _blockTicks; } }

        /// <summary>Adds this PC's hash for a tick. Returns a block when one is complete, else null.</summary>
        public ChecksumBlockMessage Add(long tick, ulong fullHash)
        {
            uint h = (uint)(fullHash ^ (fullHash >> 32));
            _ticks[_head] = tick;
            _hashes[_head] = h;
            _head = (_head + 1) % _ticks.Length;
            if (_count < _ticks.Length)
            {
                _count++;
            }
            if (_blockStart < 0)
            {
                _blockStart = tick;
            }
            _blockHashes[_blockCount++] = h;
            if (_blockCount < _blockTicks)
            {
                return null;
            }
            ChecksumBlockMessage block = new ChecksumBlockMessage();
            block.StartTick = _blockStart;
            block.Hashes = new uint[_blockCount];
            Array.Copy(_blockHashes, block.Hashes, _blockCount);
            block.BlockHash = ChecksumBlockMessage.Combine(block.StartTick, block.Hashes);
            _blockStart = -1;
            _blockCount = 0;
            return block;
        }

        /// <summary>The hash of an exact tick still in the ring, for a probe reply.</summary>
        public bool TryGet(long tick, out uint hash)
        {
            for (int i = 0; i < _count; i++)
            {
                int index = (_head - 1 - i + _ticks.Length * 2) % _ticks.Length;
                if (_ticks[index] == tick)
                {
                    hash = _hashes[index];
                    return true;
                }
            }
            hash = 0;
            return false;
        }

        /// <summary>Drops the partial block and the ring (a new game or a repair).</summary>
        public void Reset()
        {
            _head = 0;
            _count = 0;
            _blockStart = -1;
            _blockCount = 0;
            for (int i = 0; i < _ticks.Length; i++)
            {
                _ticks[i] = long.MinValue;
            }
        }
    }

    /// <summary>Result of comparing two blocks.</summary>
    public struct BlockComparison
    {
        public bool Match;
        public long FirstTick;
        public int Index;

        public static BlockComparison Ok()
        {
            BlockComparison c;
            c.Match = true;
            c.FirstTick = -1;
            c.Index = -1;
            return c;
        }
    }

    public static class BlockCompare
    {
        /// <summary>Compares this PC's block with a peer's. Blocks must start at the same tick.</summary>
        public static BlockComparison Compare(ChecksumBlockMessage mine, ChecksumBlockMessage theirs)
        {
            BlockComparison result;
            result.Match = false;
            result.Index = -1;
            result.FirstTick = -1;
            if (mine == null || theirs == null)
            {
                return result;
            }
            if (mine.StartTick != theirs.StartTick)
            {
                result.Index = 0;
                result.FirstTick = Math.Max(mine.StartTick, theirs.StartTick);
                return result;
            }
            int n = Math.Min(mine.Hashes.Length, theirs.Hashes.Length);
            for (int i = 0; i < n; i++)
            {
                if (mine.Hashes[i] != theirs.Hashes[i])
                {
                    result.Index = i;
                    result.FirstTick = mine.StartTick + i;
                    return result;
                }
            }
            if (mine.Hashes.Length != theirs.Hashes.Length)
            {
                result.Index = n;
                result.FirstTick = mine.StartTick + n;
                return result;
            }
            result.Match = true;
            result.FirstTick = -1;
            return result;
        }
    }
}
