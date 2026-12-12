using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using TABMP.NetNext.Protocol;

namespace TABMP.NetNext.Host
{
    /// <summary>What the game must provide to snapshot a running simulation: the tick, seed, id cursor and files.</summary>
    public interface ISnapshotSource
    {
        long CaptureTick { get; }
        ulong Seed { get; }
        long NextId { get; }
        int InputDelay { get; }
        SnapshotPlayer[] Roster { get; }
        SnapshotFile[] Files { get; }
        Stream OpenRead(byte fileId);
    }

    /// <summary>One in-progress unicast snapshot transfer. Only the joining/repairing player pays for it.</summary>
    public sealed class SnapshotTransfer
    {
        public uint Id;
        public PlayerConnection Player;
        public SnapshotManifestMessage Manifest;
        public int FileIndex;
        public long Offset;
        public long Acked;
        public long InFlight;
        public Stream Current;
        public bool Complete;
        public bool SentComplete;
        public long StartedAtMs;
        public ISnapshotSource Source;

        public long Remaining
        {
            get
            {
                long total = 0;
                for (int i = FileIndex; i < Manifest.Files.Length; i++)
                {
                    total += Manifest.Files[i].Length - (i == FileIndex ? Offset : 0);
                }
                return total;
            }
        }

        public void Close()
        {
            if (Current != null)
            {
                try { Current.Dispose(); } catch { }
                Current = null;
            }
        }
    }

    /// <summary>
    /// Sends a snapshot over the Bulk channel, chunked, deflated when useful, CRC-checked and flow-controlled by
    /// the receiver's acks. A reconnect starts a new transfer. Nothing here touches other players.
    /// </summary>
    public sealed class SnapshotService
    {
        private readonly HostOptions _options;
        private readonly Dictionary<uint, SnapshotTransfer> _transfers = new Dictionary<uint, SnapshotTransfer>();
        private uint _nextId = 1;

        public event Action<PlayerConnection, SnapshotLoadedMessage> Loaded;

        public SnapshotService(HostOptions options)
        {
            _options = options;
        }

        public int ActiveCount { get { return _transfers.Count; } }

        public SnapshotTransfer Begin(PlayerConnection player, ISnapshotSource source, bool repair)
        {
            Cancel(player);
            SnapshotTransfer transfer = new SnapshotTransfer();
            transfer.Id = _nextId++;
            if (_nextId == 0) _nextId = 1;
            transfer.Player = player;
            transfer.StartedAtMs = Environment.TickCount;
            SnapshotManifestMessage manifest = new SnapshotManifestMessage();
            manifest.TransferId = transfer.Id;
            manifest.Tick = source.CaptureTick;
            manifest.Seed = source.Seed;
            manifest.NextId = source.NextId;
            manifest.InputDelay = source.InputDelay;
            manifest.Roster = source.Roster ?? Array.Empty<SnapshotPlayer>();
            manifest.Files = source.Files ?? Array.Empty<SnapshotFile>();
            manifest.Repair = repair;
            transfer.Manifest = manifest;
            transfer.Source = source;
            _transfers[transfer.Id] = transfer;
            player.Transfer = transfer;
            player.Loading = true;
            player.StartTick = manifest.Tick;
            player.Send(Channel.Control, (ushort)MessageType.SnapshotManifest,
                SnapshotManifestMessage.Encode(manifest.TransferId, manifest.Tick, manifest.Seed, manifest.NextId,
                    manifest.InputDelay, manifest.Roster, manifest.Files, manifest.Repair));
            OpenCurrent(transfer);
            return transfer;
        }

        private void OpenCurrent(SnapshotTransfer transfer)
        {
            transfer.Close();
            if (transfer.FileIndex >= transfer.Manifest.Files.Length)
            {
                return;
            }
            SnapshotFile file = transfer.Manifest.Files[transfer.FileIndex];
            transfer.Current = transfer.Source == null ? null : transfer.Source.OpenRead(file.FileId);
        }

        /// <summary>Pumps every active transfer. Call once per host frame.</summary>
        public void Pump(long nowMs)
        {
            if (_transfers.Count == 0)
            {
                return;
            }
            foreach (SnapshotTransfer transfer in _transfers.Values)
            {
                if (transfer.Complete)
                {
                    continue;
                }
                while (transfer.InFlight < _options.BulkWindowBytes && !transfer.Complete)
                {
                    if (!SendNext(transfer))
                    {
                        break;
                    }
                }
                if (transfer.Complete && !transfer.SentComplete)
                {
                    transfer.SentComplete = true;
                    transfer.Player.Send(Channel.Bulk, (ushort)MessageType.SnapshotComplete,
                        SnapshotCompleteMessage.Encode(transfer.Id));
                }
            }
        }

        private bool SendNext(SnapshotTransfer transfer)
        {
            if (transfer.FileIndex >= transfer.Manifest.Files.Length)
            {
                transfer.Complete = true;
                transfer.Close();
                return false;
            }
            SnapshotFile file = transfer.Manifest.Files[transfer.FileIndex];
            if (transfer.Offset >= file.Length)
            {
                transfer.FileIndex++;
                transfer.Offset = 0;
                transfer.Acked = 0;
                transfer.InFlight = 0;
                if (transfer.FileIndex >= transfer.Manifest.Files.Length)
                {
                    transfer.Complete = true;
                    transfer.Close();
                    return false;
                }
                OpenCurrent(transfer);
                return true;
            }
            if (transfer.Current == null)
            {
                transfer.Complete = true;
                return false;
            }
            int want = (int)Math.Min(_options.BulkChunkBytes, file.Length - transfer.Offset);
            byte[] raw = new byte[want];
            int got = 0;
            while (got < want)
            {
                int n = transfer.Current.Read(raw, got, want - got);
                if (n <= 0)
                {
                    break;
                }
                got += n;
            }
            if (got == 0)
            {
                transfer.Complete = true;
                transfer.Close();
                return false;
            }
            if (got != raw.Length)
            {
                Array.Resize(ref raw, got);
            }
            byte[] payload = raw;
            ushort rawLength = (ushort)raw.Length;
            ushort compressedLength = (ushort)raw.Length;
            if (raw.Length > 256)
            {
                byte[] compressed = Deflate(raw);
                if (compressed.Length < raw.Length)
                {
                    payload = compressed;
                    compressedLength = (ushort)compressed.Length;
                }
            }
            uint crc = Crc32.Compute(raw, 0, raw.Length);
            byte[] message = BulkChunkMessage.Encode(transfer.Id, file.FileId, transfer.Offset,
                rawLength, compressedLength, crc, payload);
            if (!transfer.Player.Send(Channel.Bulk, (ushort)MessageType.BulkChunk, message))
            {
                return false;
            }
            transfer.Offset += raw.Length;
            transfer.InFlight = transfer.Offset - transfer.Acked;
            return true;
        }

        public void OnAck(PlayerConnection player, BulkAckMessage ack)
        {
            SnapshotTransfer transfer;
            if (!_transfers.TryGetValue(ack.TransferId, out transfer) || transfer.Player != player)
            {
                return;
            }
            if (transfer.Complete || transfer.FileIndex >= transfer.Manifest.Files.Length)
            {
                return;
            }
            SnapshotFile file = transfer.Manifest.Files[transfer.FileIndex];
            if (ack.FileId != file.FileId)
            {
                return;
            }
            if (ack.ReceivedThrough > transfer.Acked)
            {
                transfer.Acked = ack.ReceivedThrough;
            }
            transfer.InFlight = Math.Max(0, transfer.Offset - transfer.Acked);
        }

        public void OnLoaded(PlayerConnection player, SnapshotLoadedMessage loaded)
        {
            SnapshotTransfer transfer;
            if (_transfers.TryGetValue(loaded.TransferId, out transfer) && transfer.Player == player)
            {
                _transfers.Remove(loaded.TransferId);
                transfer.Close();
                player.Transfer = null;
            }
            Action<PlayerConnection, SnapshotLoadedMessage> handler = Loaded;
            if (handler != null)
            {
                handler(player, loaded);
            }
        }

        public void Cancel(PlayerConnection player)
        {
            if (player == null)
            {
                return;
            }
            SnapshotTransfer transfer = player.Transfer;
            if (transfer == null)
            {
                return;
            }
            _transfers.Remove(transfer.Id);
            transfer.Close();
            player.Transfer = null;
            player.Loading = false;
        }

        public void Dispose()
        {
            foreach (SnapshotTransfer transfer in _transfers.Values)
            {
                transfer.Close();
            }
            _transfers.Clear();
        }

        private static byte[] Deflate(byte[] raw)
        {
            using (MemoryStream output = new MemoryStream())
            {
                using (DeflateStream deflate = new DeflateStream(output, CompressionMode.Compress, true))
                {
                    deflate.Write(raw, 0, raw.Length);
                }
                return output.ToArray();
            }
        }

        public static byte[] Inflate(byte[] data, int rawLength)
        {
            using (MemoryStream input = new MemoryStream(data))
            using (DeflateStream deflate = new DeflateStream(input, CompressionMode.Decompress))
            using (MemoryStream output = new MemoryStream(rawLength))
            {
                byte[] buffer = new byte[8192];
                int n;
                while ((n = deflate.Read(buffer, 0, buffer.Length)) > 0)
                {
                    output.Write(buffer, 0, n);
                }
                return output.ToArray();
            }
        }
    }

    /// <summary>A snapshot source over in-memory byte arrays, used by tests and by the harness.</summary>
    public sealed class MemorySnapshotSource : ISnapshotSource
    {
        private readonly Dictionary<byte, byte[]> _files = new Dictionary<byte, byte[]>();
        public long CaptureTick { get; set; }
        public ulong Seed { get; set; }
        public long NextId { get; set; }
        public int InputDelay { get; set; }
        public SnapshotPlayer[] Roster { get; set; }
        public SnapshotFile[] Files { get; set; }

        public void Add(byte fileId, string name, byte[] data)
        {
            _files[fileId] = data;
            List<SnapshotFile> files = new List<SnapshotFile>(Files ?? Array.Empty<SnapshotFile>());
            files.RemoveAll(delegate(SnapshotFile f) { return f.FileId == fileId; });
            SnapshotFile file = new SnapshotFile();
            file.FileId = fileId;
            file.Name = name;
            file.Length = data.Length;
            file.Crc32 = Crc32.Compute(data, 0, data.Length);
            files.Add(file);
            Files = files.ToArray();
        }

        public Stream OpenRead(byte fileId)
        {
            byte[] data;
            if (!_files.TryGetValue(fileId, out data))
            {
                throw new InvalidOperationException("no snapshot file " + fileId);
            }
            return new MemoryStream(data, false);
        }
    }
}
