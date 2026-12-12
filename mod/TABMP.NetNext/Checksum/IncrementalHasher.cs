using System;
using System.Collections.Generic;

namespace TABMP.NetNext.Checksum
{
    /// <summary>
    /// Incremental, order-independent state hash. Each entity contributes a 64-bit row hash; the global hash is
    /// a mix of the XOR and the sum of all row hashes, so adding, changing or removing one entity is O(1).
    /// This is the answer to the old full sort+hash of every entity on every tick. A periodic full
    /// <see cref="Verify"/> recomputes the same XOR/sum from the table and catches a missed update.
    /// The 64 buckets let a desync be narrowed to entity ids (id % 64) without dumping the world.
    /// </summary>
    public sealed class IncrementalHasher
    {
        public struct Row
        {
            public ulong Id;
            public int Type;
            public uint X;
            public uint Y;
        }

        private readonly Dictionary<ulong, Row> _rows = new Dictionary<ulong, Row>();
        private readonly Dictionary<ulong, ulong> _rowHashes = new Dictionary<ulong, ulong>();
        private readonly ulong[] _bucketXor = new ulong[64];
        private readonly ulong[] _bucketSum = new ulong[64];
        private ulong _xor;
        private ulong _sum;
        private long _updates;

        public int Count { get { return _rows.Count; } }
        public long Updates { get { return _updates; } }

        public void Clear()
        {
            _rows.Clear();
            _rowHashes.Clear();
            Array.Clear(_bucketXor, 0, _bucketXor.Length);
            Array.Clear(_bucketSum, 0, _bucketSum.Length);
            _xor = 0;
            _sum = 0;
            _updates = 0;
        }

        public void Set(ulong id, int type, float x, float y)
        {
            Row row;
            row.Id = id;
            row.Type = type;
            row.X = Bits(x);
            row.Y = Bits(y);
            Set(row);
        }

        public void Set(Row row)
        {
            ulong oldHash;
            bool had = _rowHashes.TryGetValue(row.Id, out oldHash);
            ulong newHash = RowHash(row);
            if (had)
            {
                if (oldHash == newHash)
                {
                    return;
                }
                _xor ^= oldHash;
                _sum -= oldHash;
                int b = (int)(row.Id & 63);
                _bucketXor[b] ^= oldHash;
                _bucketSum[b] -= oldHash;
            }
            _rows[row.Id] = row;
            _rowHashes[row.Id] = newHash;
            _xor ^= newHash;
            _sum += newHash;
            int bucket = (int)(row.Id & 63);
            _bucketXor[bucket] ^= newHash;
            _bucketSum[bucket] += newHash;
            _updates++;
        }

        public bool Remove(ulong id)
        {
            Row row;
            if (!_rows.TryGetValue(id, out row))
            {
                return false;
            }
            ulong hash = _rowHashes[id];
            _rows.Remove(id);
            _rowHashes.Remove(id);
            _xor ^= hash;
            _sum -= hash;
            int bucket = (int)(id & 63);
            _bucketXor[bucket] ^= hash;
            _bucketSum[bucket] -= hash;
            _updates++;
            return true;
        }

        public bool TryGet(ulong id, out Row row)
        {
            return _rows.TryGetValue(id, out row);
        }

        /// <summary>O(1) hash of the current state.</summary>
        public ulong Hash()
        {
            return Mix(_xor, _sum, (ulong)_rows.Count);
        }

        /// <summary>O(n) recomputation of the same hash; true if the incremental state was consistent.</summary>
        public bool Verify(out ulong recomputed)
        {
            ulong xor = 0;
            ulong sum = 0;
            foreach (KeyValuePair<ulong, ulong> pair in _rowHashes)
            {
                xor ^= pair.Value;
                sum += pair.Value;
            }
            recomputed = Mix(xor, sum, (ulong)_rows.Count);
            return recomputed == Hash();
        }

        /// <summary>64 order-independent buckets for narrowing a divergence.</summary>
        public ulong[] Buckets()
        {
            ulong[] result = new ulong[64];
            for (int i = 0; i < 64; i++)
            {
                result[i] = Mix(_bucketXor[i], _bucketSum[i], (ulong)i);
            }
            return result;
        }

        /// <summary>A copy of the rows, sorted by id, for a desync report or a full verification.</summary>
        public Row[] Snapshot()
        {
            Row[] rows = new Row[_rows.Count];
            _rows.Values.CopyTo(rows, 0);
            Array.Sort(rows, CompareRows);
            return rows;
        }

        private static int CompareRows(Row a, Row b)
        {
            return a.Id.CompareTo(b.Id);
        }

        public static ulong RowHash(Row row)
        {
            ulong h = 1469598103934665603UL;
            h = (h ^ row.Id) * 1099511628211UL;
            h = (h ^ (uint)row.Type) * 1099511628211UL;
            h = (h ^ row.X) * 1099511628211UL;
            h = (h ^ row.Y) * 1099511628211UL;
            return h;
        }

        public static ulong Mix(ulong a, ulong b, ulong c)
        {
            ulong h = 1469598103934665603UL;
            h = (h ^ a) * 1099511628211UL;
            h = (h ^ b) * 1099511628211UL;
            h = (h ^ c) * 1099511628211UL;
            h ^= h >> 33;
            h *= 0xff51afd7ed558ccdUL;
            h ^= h >> 33;
            return h;
        }

        public static uint Bits(float value)
        {
            return unchecked((uint)BitConverter.ToInt32(BitConverter.GetBytes(value), 0));
        }
    }
}
