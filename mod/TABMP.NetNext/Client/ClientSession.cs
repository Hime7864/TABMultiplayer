using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using TABMP.NetNext.Checksum;
using TABMP.NetNext.Lockstep;
using TABMP.NetNext.Protocol;
using TABMP.NetNext.Transport;

namespace TABMP.NetNext.Client
{
    /// <summary>
    /// The client side: two connections (control/input and bulk), a lockstep buffer, a block checksum
    /// coordinator and a snapshot downloader. It sends commands only when it has them, sends a watermark when
    /// idle, and fast-forwards from a snapshot without pausing the host or the other players.
    /// </summary>
    public sealed class ClientSession : IDisposable
    {
        private sealed class Inbound
        {
            public TcpTransport Transport;
            public Frame Frame;
        }

        private readonly ClientOptions _options;
        private readonly string _password;
        private readonly string _name;
        private readonly int _color;
        private readonly uint _token;
        private readonly ConcurrentQueue<Inbound> _inbound = new ConcurrentQueue<Inbound>();
        private readonly object _lock = new object();

        private TcpTransport _control;
        private TcpTransport _bulk;
        private SnapshotDownloader _downloader;
        private LockstepBuffer _lockstep;
        private ChecksumCoordinator _checksums;
        private Func<ulong[]> _bucketSource;
        private RosterEntry[] _roster = Array.Empty<RosterEntry>();
        private byte _slot;
        private bool _accepted;
        private bool _running;
        private bool _disposed;
        private uint _wireSeq;
        private long _lastCommittedTick = -1;
        private long _lastWatermarkTick = -1;
        private long _lastWatermarkMs;
        private long _lastPresentationMs;
        private long _lastPingMs;
        private long _nowMs;
        private PresentationState _presentation;
        private bool _presentationDirty;
        private uint _presentationVersion;
        private uint _snapshotTransfer;
        private bool _autoLoaded;
        private bool _clockStarted;
        private bool _disconnectReported;
        private bool _waitingForCaughtUp;

        public event Action<WelcomeMessage> Welcome;
        public event Action<RosterEntry[]> Roster;
        public event Action<BeginMessage> Began;
        public event Action<PresentationFrameMessage> Presentation;
        public event Action<PauseMessage> PauseChanged;
        public event Action<ChatMessage> Chat;
        public event Action<MapPingMessage> MapPing;
        public event Action<MayorVoteMessage> MayorVote;
        public event Action<GameOverMessage> GameOver;
        public event Action<string> Disconnected;
        public event Action<SnapshotManifestMessage> SnapshotReady;
        public event Action<byte, long> Diverged;

        public ClientSession(ClientOptions options, string password, string name, int color)
        {
            _options = options ?? new ClientOptions();
            _password = password ?? "";
            _name = name ?? "player";
            _color = color;
            _token = (uint)Environment.TickCount ^ (uint)Guid.NewGuid().GetHashCode();
            if (_token == 0)
            {
                _token = 1;
            }
            _downloader = new SnapshotDownloader(_options.SnapshotDirectory);
            _downloader.Ready += OnSnapshotReady;
        }

        public byte Me { get { return _slot; } }
        public bool Connected { get { return _control != null && _control.Connected; } }
        public bool Running { get { return _running; } }
        public long NextTick { get { return _lockstep == null ? 0 : _lockstep.NextTick; } }
        public int Delay { get { return _lockstep == null ? 0 : _lockstep.Delay; } }
        public RosterEntry[] RosterEntries { get { return _roster; } }
        public TcpTransport Control { get { return _control; } }
        public TcpTransport Bulk { get { return _bulk; } }
        public SnapshotDownloader Downloader { get { return _downloader; } }
        public ChecksumCoordinator Checksums { get { return _checksums; } }
        public LockstepBuffer Lockstep { get { return _lockstep; } }

        public string DebugState()
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("me=").Append(_slot).Append(" next=").Append(NextTick).Append(" run=").Append(_running)
                .Append(" committedMe=").Append(_lastCommittedTick)
                .Append(" batches=").Append(DebugInputBatches).Append(" hostWm=").Append(DebugHostWatermark)
                .Append(" err=").Append(LastError);
            if (_lockstep != null)
            {
                for (int i = 0; i < ProtocolLimits.MaxPlayers; i++)
                {
                    if (_lockstep.IsIn(i) || _lockstep.Committed(i) > 0)
                    {
                        sb.Append(" c").Append(i).Append('=').Append(_lockstep.Committed(i));
                    }
                }
            }
            return sb.ToString();
        }

        public long DebugInputBatches;
        public long DebugHostWatermark;
        public long HostCommitted;
        public string LastError = "";

        /// <summary>True while a late joiner is replaying history to reach the host's live tick.</summary>
        public bool IsCatchingUp
        {
            get { return _running && _lockstep != null && (_waitingForCaughtUp || NextTick < HostCommitted); }
        }

        public Func<ulong[]> BucketSource
        {
            get { return _bucketSource; }
            set { _bucketSource = value; }
        }

        /// <summary>Connects the control connection, then the separate bulk connection. Returns false with the reason.</summary>
        public bool Connect(string host, int port, out string error)
        {
            _control = TcpTransport.Connect(host, port, _password, 8000, out error, false);
            if (_control == null)
            {
                return false;
            }
            _control.FrameReceived += delegate(Frame frame) { Enqueue(_control, frame); };
            _control.Failed += delegate(Exception ex) { RaiseDisconnected("control: " + ex.Message); };
            _control.Start();
            _control.Send(new Frame(Channel.Control, (ushort)MessageType.Hello,
                HelloMessage.Encode(ProtocolLimits.Version, "netnext", "harness", _name, _color, _token, 0)));

            string bulkError;
            _bulk = TcpTransport.Connect(host, port, _password, 8000, out bulkError, false);
            if (_bulk != null)
            {
                _bulk.FrameReceived += delegate(Frame frame) { Enqueue(_bulk, frame); };
                _bulk.Failed += delegate(Exception ex) { };
                _bulk.Start();
                _bulk.Send(new Frame(Channel.Control, (ushort)MessageType.Hello,
                    HelloMessage.Encode(ProtocolLimits.Version, "netnext", "harness", _name, _color, _token, 1)));
            }
            _clockStarted = false;
            _disconnectReported = false;
            return true;
        }

        private void Enqueue(TcpTransport transport, Frame frame)
        {
            Inbound item = new Inbound();
            item.Transport = transport;
            item.Frame = frame;
            _inbound.Enqueue(item);
        }

        /// <summary>Call once per client frame.</summary>
        public void Pump(long nowMs)
        {
            _nowMs = nowMs;
            if (!_clockStarted)
            {
                _clockStarted = true;
                _lastWatermarkMs = nowMs;
                _lastPresentationMs = nowMs;
                _lastPingMs = nowMs;
            }
            Inbound inbound;
            while (_inbound.TryDequeue(out inbound))
            {
                try
                {
                    Dispatch(inbound.Frame);
                }
                catch (ProtocolException ex)
                {
                    RaiseDisconnected("protocol: " + ex.Message);
                    Stop();
                    return;
                }
            }
            if (!Connected && !_disposed)
            {
                if (!_disconnectReported)
                {
                    _disconnectReported = true;
                    RaiseDisconnected("connection lost");
                }
                return;
            }
            TrySignalCaughtUp();
            if (!_running || _lockstep == null)
            {
                return;
            }
            if (_lastCommittedTick > _lastWatermarkTick && nowMs - _lastWatermarkMs >= _options.WatermarkIntervalMs)
            {
                _lastWatermarkMs = nowMs;
                _lastWatermarkTick = _lastCommittedTick;
                _wireSeq++;
                _control.Send(new Frame(Channel.Input, (ushort)MessageType.InputWatermark,
                    InputWatermarkMessage.Encode(_lastCommittedTick, _wireSeq)));
            }
            if (_presentationDirty && nowMs - _lastPresentationMs >= _options.PresentationIntervalMs)
            {
                _lastPresentationMs = nowMs;
                _presentationDirty = false;
                _presentation.Version = ++_presentationVersion;
                _control.Send(new Frame(Channel.Presentation, (ushort)MessageType.PresentationState,
                    PresentationStateMessage.Encode(_presentation)));
            }
            if (nowMs - _lastPingMs >= _options.PingIntervalMs)
            {
                _lastPingMs = nowMs;
                _control.Send(new Frame(Channel.Control, (ushort)MessageType.Ping, PingMessage.Encode(nowMs)));
            }
        }

        private void Dispatch(Frame frame)
        {
            switch ((MessageType)frame.Type)
            {
                case MessageType.Welcome:
                {
                    WelcomeMessage m = WelcomeMessage.Decode(frame.Reader());
                    _accepted = m.Accepted;
                    _slot = (byte)Math.Max(0, m.Slot);
                    Action<WelcomeMessage> h = Welcome;
                    if (h != null) h(m);
                    if (!m.Accepted)
                    {
                        RaiseDisconnected(m.Reason);
                        Stop();
                    }
                    break;
                }
                case MessageType.Roster:
                {
                    RosterMessage m = RosterMessage.Decode(frame.Reader());
                    _roster = m.Entries;
                    Action<RosterEntry[]> h = Roster;
                    if (h != null) h(m.Entries);
                    break;
                }
                case MessageType.Begin:
                {
                    BeginMessage m = BeginMessage.Decode(frame.Reader());
                    StartLockstep(m);
                    break;
                }
                case MessageType.PlayerJoin:
                {
                    PlayerJoinMessage m = PlayerJoinMessage.Decode(frame.Reader());
                    if (_lockstep != null) _lockstep.AddPlayer(m.Slot, m.StartTick);
                    break;
                }
                case MessageType.PlayerLeave:
                {
                    PlayerLeaveMessage m = PlayerLeaveMessage.Decode(frame.Reader());
                    if (_lockstep != null && m.Slot != _slot) _lockstep.Drop(m.Slot, m.AfterTick);
                    break;
                }
                case MessageType.InputBatch:
                case MessageType.InputHistory:
                {
                    InputBatchMessage m = InputBatchMessage.Decode(frame.Reader());
                    DebugInputBatches++;
                    if (_lockstep != null)
                    {
                        if ((MessageType)frame.Type == MessageType.InputHistory || m.History)
                        {
                            for (int i = 0; i < m.Watermarks.Length; i++)
                            {
                                WatermarkEntry w = m.Watermarks[i];
                                if (w.Player == 0 && w.ThroughTick > HostCommitted) HostCommitted = w.ThroughTick;
                            }
                            _lockstep.ReceiveHistory(m);
                        }
                        else
                        {
                            for (int i = 0; i < m.Entries.Length; i++)
                            {
                                InputEntry e = m.Entries[i];
                                _lockstep.ReceiveCommit(e.Player, e.Tick, e.Commands, 0);
                            }
                            for (int i = 0; i < m.Watermarks.Length; i++)
                            {
                                WatermarkEntry w = m.Watermarks[i];
                                if (w.Player == 0 && w.ThroughTick > DebugHostWatermark) DebugHostWatermark = w.ThroughTick;
                                if (w.Player == 0 && w.ThroughTick > HostCommitted) HostCommitted = w.ThroughTick;
                                _lockstep.ReceiveWatermark(w.Player, w.ThroughTick, 0);
                            }
                        }
                    }
                    break;
                }
                case MessageType.PresentationFrame:
                {
                    PresentationFrameMessage m = PresentationFrameMessage.Decode(frame.Reader());
                    Action<PresentationFrameMessage> h = Presentation;
                    if (h != null) h(m);
                    break;
                }
                case MessageType.ChecksumBlock:
                    if (_checksums != null)
                    {
                        _checksums.OnBlock(0, ChecksumBlockMessage.Decode(frame.Reader()));
                    }
                    break;
                case MessageType.ChecksumProbe:
                    if (_checksums != null)
                    {
                        _checksums.OnProbe(0, ChecksumProbeMessage.Decode(frame.Reader()));
                    }
                    break;
                case MessageType.ChecksumReply:
                    if (_checksums != null)
                    {
                        _checksums.OnReply(0, ChecksumReplyMessage.Decode(frame.Reader()));
                    }
                    break;
                case MessageType.SnapshotManifest:
                {
                    SnapshotManifestMessage m = SnapshotManifestMessage.Decode(frame.Reader());
                    _snapshotTransfer = m.TransferId;
                    
                    _downloader.OnManifest(m);
                    break;
                }
                case MessageType.BulkChunk:
                {
                    BulkChunkMessage m = BulkChunkMessage.Decode(frame.Reader());
                    BulkAckMessage ack = _downloader.OnChunk(m);
                    if (ack != null)
                    {
                        SendAck(ack);
                    }
                    break;
                }
                case MessageType.SnapshotComplete:
                {
                    SnapshotCompleteMessage m = SnapshotCompleteMessage.Decode(frame.Reader());
                    if (_downloader.OnComplete(m.TransferId))
                    {
                        if (_options.AutoLoadSnapshots)
                        {
                            ConfirmSnapshotLoaded(_downloader.LoadHash());
                        }
                    }
                    break;
                }
                case MessageType.Ping:
                {
                    PingMessage m = PingMessage.Decode(frame.Reader());
                    _control.Send(new Frame(Channel.Control, (ushort)MessageType.Pong, PongMessage.Encode(m.SentAt)));
                    break;
                }
                case MessageType.Pong:
                    break;
                case MessageType.Pause:
                {
                    PauseMessage m = PauseMessage.Decode(frame.Reader());
                    Action<PauseMessage> h = PauseChanged;
                    if (h != null) h(m);
                    break;
                }
                case MessageType.Chat:
                {
                    ChatMessage m = ChatMessage.Decode(frame.Reader());
                    Action<ChatMessage> h = Chat;
                    if (h != null) h(m);
                    break;
                }
                case MessageType.MapPing:
                {
                    MapPingMessage m = MapPingMessage.Decode(frame.Reader());
                    Action<MapPingMessage> h = MapPing;
                    if (h != null) h(m);
                    break;
                }
                case MessageType.MayorVote:
                {
                    MayorVoteMessage m = MayorVoteMessage.Decode(frame.Reader());
                    Action<MayorVoteMessage> h = MayorVote;
                    if (h != null) h(m);
                    break;
                }
                case MessageType.GameOver:
                {
                    GameOverMessage m = GameOverMessage.Decode(frame.Reader());
                    Action<GameOverMessage> h = GameOver;
                    if (h != null) h(m);
                    break;
                }
                case MessageType.Bye:
                {
                    ByeMessage m = ByeMessage.Decode(frame.Reader());
                    RaiseDisconnected("host left: " + m.Reason);
                    Stop();
                    break;
                }
            }
        }

        private void StartLockstep(BeginMessage begin)
        {
            List<int> slots = new List<int>();
            for (int i = 0; i < begin.Slots.Length; i++)
            {
                if (begin.Slots[i] != _slot)
                {
                    slots.Add(begin.Slots[i]);
                }
            }
            bool precommit = begin.StartTick == 0;
            _lockstep = new LockstepBuffer(_slot, slots, begin.InputDelay, begin.StartTick, precommit, 30 * 120);
            _lastCommittedTick = begin.StartTick - 1;
            _lastWatermarkTick = -1;
            _checksums = new ChecksumCoordinator(false, _slot, _options.ChecksumBlockTicks,
                delegate(byte player, ushort type, byte[] payload)
                {
                    _control.Send(new Frame(Channel.Control, type, payload));
                },
                delegate(ushort type, byte[] payload) { },
                delegate()
                {
                    Func<ulong[]> source = _bucketSource;
                    return source == null ? Array.Empty<ulong>() : source();
                });
            _checksums.Diverged += delegate(byte player, long tick)
            {
                Action<byte, long> h = Diverged;
                if (h != null) h(player, tick);
                RequestResync("checksum divergence at tick " + tick);
            };
            _running = true;
            _waitingForCaughtUp = begin.StartTick > 0;
            HostCommitted = begin.StartTick;
            _autoLoaded = false;
            Action<BeginMessage> handler = Began;
            if (handler != null) handler(begin);
        }

        /// <summary>Runs one tick if every player's commands are here. Returns false when the client must wait.</summary>
        public bool TryRunTick(Func<long, Command[], bool> execute)
        {
            if (!_running || _lockstep == null)
            {
                return false;
            }
            long tick = _lockstep.NextTick;
            if (!_lockstep.CanRun(tick))
            {
                return false;
            }
            Command[] commands = _lockstep.Take(tick);
            if (execute != null)
            {
                execute(tick, commands);
            }
            long commitTick = tick + _lockstep.Delay;
            Command[] local;
            uint seq;
            if (_lockstep.CommitLocal(commitTick, out local, out seq))
            {
                _lastCommittedTick = commitTick;
                _wireSeq = seq;
                if (local.Length > 0)
                {
                    _control.Send(new Frame(Channel.Input, (ushort)MessageType.InputCommit,
                        InputCommitMessage.Encode(commitTick, seq, local)));
                }
            }
            TrySignalCaughtUp();
            return true;
        }

        private void TrySignalCaughtUp()
        {
            if (!_waitingForCaughtUp || _lockstep == null || _control == null)
            {
                return;
            }
            if (NextTick < HostCommitted)
            {
                return;
            }
            _waitingForCaughtUp = false;
            _control.Send(new Frame(Channel.Control, (ushort)MessageType.CaughtUp,
                CaughtUpMessage.Encode(NextTick)));
        }

        /// <summary>Fast-forwards up to <paramref name="maxTicks"/> while the input is available. Returns ticks run.</summary>
        public int CatchUp(int maxTicks, Func<long, Command[], bool> execute)
        {
            int n = 0;
            while (n < maxTicks && TryRunTick(execute))
            {
                n++;
            }
            return n;
        }

        public void SubmitCommand(ushort kind, byte[] data)
        {
            if (_lockstep != null)
            {
                _lockstep.Queue(kind, data, _nowMs);
            }
        }

        public void SubmitPresentation(PresentationState state)
        {
            state.Player = _slot;
            _presentation = state;
            _presentationDirty = true;
        }

        public void AddLocalChecksum(long tick, ulong hash)
        {
            if (_checksums != null)
            {
                _checksums.AddLocal(tick, hash);
            }
        }

        public void ConfirmSnapshotLoaded(ulong loadHash)
        {
            if (_downloader.Manifest == null)
            {
                return;
            }
            _autoLoaded = true;
            _control.Send(new Frame(Channel.Control, (ushort)MessageType.SnapshotLoaded,
                SnapshotLoadedMessage.Encode(_downloader.Manifest.TransferId, _downloader.Manifest.Tick, loadHash)));
        }

        private void SendAck(BulkAckMessage ack)
        {
            TcpTransport transport = _bulk != null && _bulk.Connected ? _bulk : _control;
            if (transport != null)
            {
                transport.Send(new Frame(Channel.Bulk, (ushort)MessageType.BulkAck,
                    BulkAckMessage.Encode(ack.TransferId, ack.FileId, ack.ReceivedThrough, ack.Complete)));
            }
        }

        private void OnSnapshotReady(SnapshotManifestMessage manifest)
        {
            Action<SnapshotManifestMessage> h = SnapshotReady;
            if (h != null) h(manifest);
            if (_options.AutoLoadSnapshots && !_autoLoaded)
            {
                ConfirmSnapshotLoaded(_downloader.LoadHash());
            }
        }

        public void SendChat(string text)
        {
            _control.Send(new Frame(Channel.Control, (ushort)MessageType.Chat, ChatMessage.Encode(text)));
        }

        public void SendPause(bool paused, long tick)
        {
            _control.Send(new Frame(Channel.Control, (ushort)MessageType.Pause, PauseMessage.Encode(paused, tick)));
        }

        public void SendMapPing(float x, float y)
        {
            _control.Send(new Frame(Channel.Control, (ushort)MessageType.MapPing, MapPingMessage.Encode(_slot, x, y)));
        }

        public void SendMayorVote(int round, string id, string name)
        {
            _control.Send(new Frame(Channel.Control, (ushort)MessageType.MayorVote, MayorVoteMessage.Encode(round, _slot, id, name)));
        }

        public void SendGameOver(long tick, byte reason, sbyte colony)
        {
            _control.Send(new Frame(Channel.Control, (ushort)MessageType.GameOver, GameOverMessage.Encode(tick, reason, colony)));
        }

        public void RequestResync(string reason)
        {
            _control.Send(new Frame(Channel.Control, (ushort)MessageType.ResyncRequest, ResyncRequestMessage.Encode(reason)));
        }

        private void RaiseDisconnected(string reason)
        {
            LastError = reason ?? "";
            Action<string> h = Disconnected;
            if (h != null) h(reason);
        }

        public void Stop()
        {
            _running = false;
            if (_control != null)
            {
                try { _control.Send(new Frame(Channel.Control, (ushort)MessageType.Bye, ByeMessage.Encode("left"))); } catch { }
                _control.Dispose();
                _control = null;
            }
            if (_bulk != null)
            {
                _bulk.Dispose();
                _bulk = null;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            Stop();
            _downloader.Close();
        }
    }
}
