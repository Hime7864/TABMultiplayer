using System;
using System.Collections.Generic;
using System.IO;
using TABMP.NetNext.Host;
using TABMP.NetNext.Protocol;

namespace TABMP.NetNext.Client
{
    /// <summary>
    /// Receives a unicast snapshot over the Bulk channel: chunks, CRC, deflate, resume, acks. Files are written
    /// to a temp directory and only handed to the game after every file's CRC matches. The transfer is separate
    /// from the control/input connection, so a multi-megabyte save cannot head-of-line block a tick.
    /// </summary>
    public sealed class SnapshotDownloader
    {
        private sealed class FileState
        {
            public SnapshotFile File;
            public FileStream Stream;
            public long Received;
            public bool Done;
        }

        private readonly string _directory;
        private readonly Dictionary<byte, FileState> _files = new Dictionary<byte, FileState>();
        private string _transferDir;
        private bool _complete;

        public SnapshotManifestMessage Manifest { get; private set; }
        public bool Complete { get { return _complete; } }
        public string Directory { get { return _transferDir; } }

        public event Action<SnapshotManifestMessage> Ready;

        public SnapshotDownloader(string directory)
        {
            _directory = string.IsNullOrEmpty(directory)
                ? Path.Combine(Path.GetTempPath(), "tabmp-netnext-snapshot")
                : directory;
        }

        public void OnManifest(SnapshotManifestMessage manifest)
        {
            Close();
            Manifest = manifest;
            _complete = false;
            _transferDir = Path.Combine(_directory, "t" + manifest.TransferId);
            System.IO.Directory.CreateDirectory(_transferDir);
            _files.Clear();
            for (int i = 0; i < manifest.Files.Length; i++)
            {
                SnapshotFile file = manifest.Files[i];
                FileState state = new FileState();
                state.File = file;
                string path = Path.Combine(_transferDir, Sanitize(file.Name));
                state.Stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                _files[file.FileId] = state;
            }
        }

        /// <summary>Handles one chunk and returns the ack to send, or null for a duplicate.</summary>
        public BulkAckMessage OnChunk(BulkChunkMessage chunk)
        {
            if (Manifest == null || chunk.TransferId != Manifest.TransferId)
            {
                return null;
            }
            FileState state;
            if (!_files.TryGetValue(chunk.FileId, out state) || state.Done)
            {
                return null;
            }
            if (chunk.Offset < state.Received)
            {
                // Duplicate after a reconnect: acknowledge what we already have.
                return BulkAckMessage.Decode(new WireReader(BulkAckMessage.Encode(chunk.TransferId, chunk.FileId, state.Received, false)));
            }
            if (chunk.Offset != state.Received)
            {
                throw new ProtocolException("bulk chunk at " + chunk.Offset + ", expected " + state.Received);
            }
            byte[] raw = chunk.Data;
            if (chunk.CompressedLength != chunk.RawLength)
            {
                raw = SnapshotService.Inflate(chunk.Data, chunk.RawLength);
            }
            if (raw.Length != chunk.RawLength)
            {
                throw new ProtocolException("bulk chunk inflated to " + raw.Length + ", expected " + chunk.RawLength);
            }
            uint crc = Crc32.Compute(raw, 0, raw.Length);
            if (crc != chunk.Crc32)
            {
                throw new ProtocolException("bulk chunk CRC mismatch");
            }
            state.Stream.Write(raw, 0, raw.Length);
            state.Received += raw.Length;
            bool done = state.Received >= state.File.Length;
            if (done)
            {
                state.Stream.Flush();
                state.Stream.Dispose();
                state.Stream = null;
                state.Done = true;
            }
            return BulkAckMessage.Decode(new WireReader(BulkAckMessage.Encode(chunk.TransferId, chunk.FileId, state.Received, done)));
        }

        /// <summary>All chunks arrived: verifies every file's CRC and raises <see cref="Ready"/>.</summary>
        public bool OnComplete(uint transferId)
        {
            if (Manifest == null || transferId != Manifest.TransferId)
            {
                return false;
            }
            foreach (KeyValuePair<byte, FileState> pair in _files)
            {
                FileState state = pair.Value;
                if (!state.Done)
                {
                    return false;
                }
                byte[] data = System.IO.File.ReadAllBytes(Path.Combine(_transferDir, Sanitize(state.File.Name)));
                if ((uint)data.Length != state.File.Length)
                {
                    throw new ProtocolException("snapshot file length mismatch: " + state.File.Name);
                }
                if (Crc32.Compute(data, 0, data.Length) != state.File.Crc32)
                {
                    throw new ProtocolException("snapshot file CRC mismatch: " + state.File.Name);
                }
            }
            _complete = true;
            Action<SnapshotManifestMessage> handler = Ready;
            if (handler != null)
            {
                handler(Manifest);
            }
            return true;
        }

        public ulong LoadHash()
        {
            ulong h = 1469598103934665603UL;
            if (Manifest == null)
            {
                return h;
            }
            for (int i = 0; i < Manifest.Files.Length; i++)
            {
                SnapshotFile file = Manifest.Files[i];
                byte[] data = System.IO.File.ReadAllBytes(Path.Combine(_transferDir, Sanitize(file.Name)));
                for (int j = 0; j < data.Length; j++)
                {
                    h = (h ^ data[j]) * 1099511628211UL;
                }
                h = (h ^ (ulong)file.FileId) * 1099511628211UL;
            }
            return h;
        }

        public string FilePath(string name)
        {
            return Path.Combine(_transferDir, Sanitize(name));
        }

        public void Close()
        {
            foreach (KeyValuePair<byte, FileState> pair in _files)
            {
                if (pair.Value.Stream != null)
                {
                    try { pair.Value.Stream.Dispose(); } catch { }
                    pair.Value.Stream = null;
                }
            }
            _files.Clear();
        }

        private static string Sanitize(string name)
        {
            string result = Path.GetFileName(name ?? "");
            if (string.IsNullOrEmpty(result))
            {
                result = "file";
            }
            return result;
        }
    }
}
