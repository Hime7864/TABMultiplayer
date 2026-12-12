using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using TABMP.NetNext.Checksum;
using TABMP.NetNext.Protocol;
using TABMP.NetNext.Transport;

namespace TABMP.NetNext.Host
{
    /// <summary>
    /// The host side of the star. It accepts control and bulk connections, aggregates every player's input into
    /// one batch per flush, aggregates presentation into one frame per interval, compares checksum blocks, and
    /// sends snapshots only to the player who needs one. Existing players are never paused or resent a save when
    /// someone joins.
    /// </summary>
    public sealed class HostRelay : IDisposable
    {
        private sealed class Inbound
        {
            public TcpTransport Transport;
            public Frame Frame;
        }

        private sealed class PlayerInput
        {
            public long CommittedThrough = -1;
            public uint CommitSeq;
            public long SentThrough = -1;
            public long LastWatermarkSent = -1;
            public readonly SortedDictionary<long, Command[]> Commands = new SortedDictionary<long, Command[]>();
        }

        private readonly HostOptions _options;
        private readonly string _password;
        private readonly Func<string> _statusText;
        private ISnapshotSource _snapshotSource;
        private readonly TcpPeerListener _listener;
        private readonly ConcurrentQueue<Inbound> _inbound = new ConcurrentQueue<Inbound>();
        private readonly List<PlayerConnection> _players = new List<PlayerConnection>();
        private readonly Dictionary<TcpTransport, PlayerConnection> _byTransport = new Dictionary<TcpTransport, PlayerConnection>();
        private readonly HashSet<TcpTransport> _unattached = new HashSet<TcpTransport>();
        private readonly Dictionary<uint, TcpTransport> _orphanBulk = new Dictionary<uint, TcpTransport>();
        private readonly Dictionary<byte, PlayerInput> _inputs = new Dictionary<byte, PlayerInput>();
        private readonly Dictionary<byte, PresentationState> _presentationLatest = new Dictionary<byte, PresentationState>();
        private readonly HashSet<byte> _presentationDirty = new HashSet<byte>();
        private readonly SortedDictionary<long, List<InputEntry>> _historyEntries = new SortedDictionary<long, List<InputEntry>>();
        private readonly SortedDictionary<long, List<WatermarkEntry>> _historyWatermarks = new SortedDictionary<long, List<WatermarkEntry>>();
        private readonly ChecksumCoordinator _checksums;
        private readonly SnapshotService _snapshots;
        private readonly object _lock = new object();
        private readonly string _hostName;
        private Func<ulong[]> _bucketSource;
        private Lockstep.LockstepBuffer _lockstep;

        private long _lastInputFlushMs;
        private long _lastPresentationFlushMs;
        private long _lastHistoryTrimMs;
        private long _lastWatermarkFlushMs = long.MinValue;
        private bool _clockStarted;
        private uint _batchSeq;
        private bool _running;
        private bool _gameRunning;
        private bool _disposed;

        public event Action<PlayerConnection> PlayerJoined;
        public event Action<PlayerConnection, string> PlayerLeft;
        public event Action<PlayerConnection, SnapshotLoadedMessage> SnapshotLoaded;
        public event Action<byte, long> Diverged;
        public event Action<byte, string> Chat;
        public event Action<byte, bool, long> PauseChanged;
        public event Action<byte, float, float> MapPing;
        public event Action<byte, MayorVoteMessage> MayorVote;
        public event Action<GameOverMessage> GameOver;

        public HostRelay(HostOptions options, string password, string hostName, Func<string> statusText, ISnapshotSource snapshotSource)
        {
            _options = options ?? new HostOptions();
            _password = password ?? "";
            _hostName = hostName ?? "host";
            _statusText = statusText;
            _snapshotSource = snapshotSource;
            _listener = new TcpPeerListener(_password, statusText);
            _snapshots = new SnapshotService(_options);
            _snapshots.Loaded += OnSnapshotLoaded;
            _checksums = new ChecksumCoordinator(true, 0, _options.ChecksumBlockTicks,
                delegate(byte player, ushort type, byte[] payload)
                {
                    PlayerConnection p = Find(player);
                    if (p != null) p.Send(Channel.Control, type, payload);
                },
                delegate(ushort type, byte[] payload)
                {
                    SendToAll(Channel.Control, type, payload, -1);
                },
                delegate()
                {
                    Func<ulong[]> source = _bucketSource;
                    return source == null ? Array.Empty<ulong>() : source();
                });
            _checksums.Diverged += delegate(byte player, long tick)
            {
                Action<byte, long> h = Diverged;
                if (h != null) h(player, tick);
                PlayerConnection p = Find(player);
                if (p != null && _snapshotSource != null)
                {
                    RequestSnapshot(p, "checksum divergence at tick " + tick, true);
                }
            };
        }

        public int Port { get { return _listener.Port; } }
        public bool Running { get { return _running; } }
        public IReadOnlyList<PlayerConnection> Players { get { return _players; } }
        public ChecksumCoordinator Checksums { get { return _checksums; } }
        public SnapshotService Snapshots { get { return _snapshots; } }
        public Lockstep.LockstepBuffer Lockstep { get { return _lockstep; } }

        public string DebugState()
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("host tick=").Append(_lockstep == null ? -1 : _lockstep.NextTick)
                .Append(" batches=").Append(DebugBatches).Append(" wm=").Append(DebugWatermarks)
                .Append(" lastRemoved=").Append(LastRemoved);
            for (int i = 0; i < _players.Count; i++)
            {
                PlayerConnection p = _players[i];
                sb.Append(" P").Append(p.Slot).Append("[conn=").Append(p.Connected)
                    .Append(",game=").Append(p.InGame).Append(",in=").Append(p.CommittedThrough).Append(']');
            }
            if (_lockstep != null)
            {
                for (int i = 0; i < ProtocolLimits.MaxPlayers; i++)
                {
                    if (_lockstep.IsIn(i) || _lockstep.Committed(i) > 0)
                    {
                        sb.Append(" ls").Append(i).Append('=').Append(_lockstep.Committed(i));
                    }
                }
            }
            return sb.ToString();
        }

        public ISnapshotSource SnapshotSource
        {
            get { return _snapshotSource; }
            set { _snapshotSource = value; }
        }

        /// <summary>The game's 64-bucket state hash, used only to answer a checksum probe.</summary>
        public Func<ulong[]> BucketSource
        {
            get { return _bucketSource; }
            set { _bucketSource = value; }
        }

        public void Start(int port)
        {
            if (_running)
            {
                return;
            }
            _listener.Start(port);
            _running = true;
            _clockStarted = false;
        }

        public void SetGameRunning(bool running)
        {
            _gameRunning = running;
        }

        public PlayerConnection Find(byte slot)
        {
            lock (_lock)
            {
                for (int i = 0; i < _players.Count; i++)
                {
                    if (_players[i].Slot == slot)
                    {
                        return _players[i];
                    }
                }
                return null;
            }
        }

        /// <summary>Call once per host frame.</summary>
        public void Pump(long nowMs)
        {
            if (!_running)
            {
                return;
            }
            if (!_clockStarted)
            {
                _clockStarted = true;
                _lastInputFlushMs = nowMs;
                _lastPresentationFlushMs = nowMs;
                _lastHistoryTrimMs = nowMs;
            }
            TcpTransport accepted;
            while (_listener.Accepted.TryDequeue(out accepted))
            {
                Attach(accepted);
            }
            Inbound inbound;
            while (_inbound.TryDequeue(out inbound))
            {
                try
                {
                    Dispatch(inbound.Transport, inbound.Frame);
                }
                catch (ProtocolException ex)
                {
                    DropByTransport(inbound.Transport, "protocol: " + ex.Message);
                }
                catch (Exception ex)
                {
                    DropByTransport(inbound.Transport, "message failed: " + ex.Message);
                }
            }
            CheckConnections(nowMs);
            FlushInput(nowMs);
            FlushPresentation(nowMs);
            _snapshots.Pump(nowMs);
            PingPlayers(nowMs);
            TrimHistory(nowMs);
        }

        private void Attach(TcpTransport transport)
        {
            transport.FrameReceived += delegate(Frame frame)
            {
                Inbound item = new Inbound();
                item.Transport = transport;
                item.Frame = frame;
                _inbound.Enqueue(item);
            };
            transport.Failed += delegate(Exception ex)
            {
                // Pump notices the closed connection; this only records the reason.
            };
            lock (_lock)
            {
                _unattached.Add(transport);
            }
            transport.Start();
        }

        private void Dispatch(TcpTransport transport, Frame frame)
        {
            PlayerConnection player;
            lock (_lock)
            {
                _byTransport.TryGetValue(transport, out player);
            }
            if (player == null)
            {
                if (frame.Type == (ushort)MessageType.Hello)
                {
                    HandleHello(transport, frame);
                    return;
                }
                throw new ProtocolException("expected Hello");
            }
            HandlePlayer(player, frame);
        }

        private void HandleHello(TcpTransport transport, Frame frame)
        {
            HelloMessage hello = HelloMessage.Decode(frame.Reader());
            if (hello.Protocol != _options.Protocol)
            {
                transport.Send(new Frame(Channel.Control, (ushort)MessageType.Welcome,
                    WelcomeMessage.Encode(false, "protocol " + hello.Protocol + " (host " + _options.Protocol + ")", _hostName, -1)));
                transport.Stop();
                return;
            }
            if (hello.Role == 1)
            {
                PlayerConnection owner = FindByToken(hello.SessionToken);
                if (owner != null)
                {
                    owner.Bulk = transport;
                    lock (_lock)
                    {
                        _byTransport[transport] = owner;
                        _unattached.Remove(transport);
                    }
                }
                else
                {
                    lock (_lock)
                    {
                        _orphanBulk[hello.SessionToken] = transport;
                    }
                }
                return;
            }
            PlayerConnection existing = FindByToken(hello.SessionToken);
            if (existing != null && existing.Control != null && existing.Control != transport)
            {
                existing.Close();
                RemovePlayer(existing, "reconnected");
            }
            int slot = AllocateSlot();
            if (slot < 0)
            {
                transport.Send(new Frame(Channel.Control, (ushort)MessageType.Welcome,
                    WelcomeMessage.Encode(false, "the game is full", _hostName, -1)));
                transport.Stop();
                return;
            }
            PlayerConnection player = new PlayerConnection();
            player.Slot = (byte)slot;
            player.Name = hello.Name ?? "?";
            player.Color = hello.Color;
            player.SessionToken = hello.SessionToken;
            player.Control = transport;
            player.Welcomed = true;
            player.AttachedAtMs = Environment.TickCount;
            player.CommittedThrough = -1;
            lock (_lock)
            {
                _players.Add(player);
                _byTransport[transport] = player;
                _unattached.Remove(transport);
                _inputs[player.Slot] = new PlayerInput();
                TcpTransport bulk;
                if (_orphanBulk.TryGetValue(hello.SessionToken, out bulk))
                {
                    _orphanBulk.Remove(hello.SessionToken);
                    player.Bulk = bulk;
                    _byTransport[bulk] = player;
                    _unattached.Remove(bulk);
                }
            }
            player.Send(Channel.Control, (ushort)MessageType.Welcome,
                WelcomeMessage.Encode(true, "", _hostName, player.Slot));
            BroadcastRoster();
            Action<PlayerConnection> joined = PlayerJoined;
            if (joined != null) joined(player);
            if (_gameRunning && _snapshotSource != null)
            {
                _snapshots.Begin(player, _snapshotSource, false);
            }
        }

        private PlayerConnection FindByToken(uint token)
        {
            lock (_lock)
            {
                for (int i = 0; i < _players.Count; i++)
                {
                    if (_players[i].SessionToken == token)
                    {
                        return _players[i];
                    }
                }
                return null;
            }
        }

        private int AllocateSlot()
        {
            for (int slot = 1; slot < _options.MaxPlayers; slot++)
            {
                bool used = false;
                lock (_lock)
                {
                    for (int i = 0; i < _players.Count; i++)
                    {
                        if (_players[i].Slot == slot && _players[i].Connected)
                        {
                            used = true;
                            break;
                        }
                    }
                }
                if (!used)
                {
                    return slot;
                }
            }
            return -1;
        }

        private void HandlePlayer(PlayerConnection player, Frame frame)
        {
            switch ((MessageType)frame.Type)
            {
                case MessageType.InputCommit:
                {
                    InputCommitMessage m = InputCommitMessage.Decode(frame.Reader());
                    OnCommit(player.Slot, m.Tick, m.Commands, m.CommitSeq);
                    if (m.Tick > player.CommittedThrough) player.CommittedThrough = m.Tick;
                    break;
                }
                case MessageType.InputWatermark:
                {
                    InputWatermarkMessage m = InputWatermarkMessage.Decode(frame.Reader());
                    OnWatermark(player.Slot, m.ThroughTick, m.CommitSeq);
                    if (m.ThroughTick > player.CommittedThrough) player.CommittedThrough = m.ThroughTick;
                    break;
                }
                case MessageType.ChecksumBlock:
                    _checksums.OnBlock(player.Slot, ChecksumBlockMessage.Decode(frame.Reader()));
                    break;
                case MessageType.ChecksumProbe:
                    _checksums.OnProbe(player.Slot, ChecksumProbeMessage.Decode(frame.Reader()));
                    break;
                case MessageType.ChecksumReply:
                    _checksums.OnReply(player.Slot, ChecksumReplyMessage.Decode(frame.Reader()));
                    break;
                case MessageType.BulkAck:
                    _snapshots.OnAck(player, BulkAckMessage.Decode(frame.Reader()));
                    break;
                case MessageType.SnapshotLoaded:
                    _snapshots.OnLoaded(player, SnapshotLoadedMessage.Decode(frame.Reader()));
                    break;
                case MessageType.CaughtUp:
                    OnCaughtUp(player, CaughtUpMessage.Decode(frame.Reader()));
                    break;
                case MessageType.PresentationState:
                {
                    PresentationState s = PresentationStateMessage.Decode(frame.Reader());
                    s.Player = player.Slot;
                    OnPresentation(player.Slot, s);
                    break;
                }
                case MessageType.Ping:
                {
                    PingMessage m = PingMessage.Decode(frame.Reader());
                    player.Send(Channel.Control, (ushort)MessageType.Pong, PongMessage.Encode(m.SentAt));
                    break;
                }
                case MessageType.Pong:
                {
                    PongMessage m = PongMessage.Decode(frame.Reader());
                    player.Rtt = Environment.TickCount - m.Echo;
                    break;
                }
                case MessageType.Chat:
                {
                    ChatMessage m = ChatMessage.Decode(frame.Reader());
                    Action<byte, string> h = Chat;
                    if (h != null) h(player.Slot, m.Text);
                    SendToAll(Channel.Control, (ushort)MessageType.Chat, ChatMessage.Encode(player.Name + ": " + m.Text), player.Slot);
                    break;
                }
                case MessageType.Pause:
                {
                    PauseMessage m = PauseMessage.Decode(frame.Reader());
                    Action<byte, bool, long> h = PauseChanged;
                    if (h != null) h(player.Slot, m.Paused, m.Tick);
                    SendToAll(Channel.Control, (ushort)MessageType.Pause, PauseMessage.Encode(m.Paused, m.Tick), player.Slot);
                    break;
                }
                case MessageType.ResyncRequest:
                {
                    ResyncRequestMessage m = ResyncRequestMessage.Decode(frame.Reader());
                    RequestSnapshot(player, m.Reason, true);
                    break;
                }
                case MessageType.MapPing:
                {
                    MapPingMessage m = MapPingMessage.Decode(frame.Reader());
                    m.Player = player.Slot;
                    Action<byte, float, float> h = MapPing;
                    if (h != null) h(m.Player, m.X, m.Y);
                    SendToAll(Channel.Control, (ushort)MessageType.MapPing, MapPingMessage.Encode(m.Player, m.X, m.Y), player.Slot);
                    break;
                }
                case MessageType.MayorVote:
                {
                    MayorVoteMessage m = MayorVoteMessage.Decode(frame.Reader());
                    m.Player = player.Slot;
                    Action<byte, MayorVoteMessage> h = MayorVote;
                    if (h != null) h(m.Player, m);
                    SendToAll(Channel.Control, (ushort)MessageType.MayorVote, MayorVoteMessage.Encode(m.Round, m.Player, m.Id, m.Name), player.Slot);
                    break;
                }
                case MessageType.GameOver:
                {
                    GameOverMessage m = GameOverMessage.Decode(frame.Reader());
                    Action<GameOverMessage> h = GameOver;
                    if (h != null) h(m);
                    SendToAll(Channel.Control, (ushort)MessageType.GameOver, GameOverMessage.Encode(m.Tick, m.Reason, m.Colony), -1);
                    break;
                }
                case MessageType.Bye:
                {
                    ByeMessage m = ByeMessage.Decode(frame.Reader());
                    RemovePlayer(player, m.Reason);
                    break;
                }
            }
        }

        // ---------------------------------------------------------------- input

        public void SubmitLocalCommit(long tick, Command[] commands, uint commitSeq)
        {
            OnCommit(0, tick, commands, commitSeq);
        }

        public void SubmitLocalWatermark(long throughTick, uint commitSeq)
        {
            OnWatermark(0, throughTick, commitSeq);
        }

        private void OnCommit(byte player, long tick, Command[] commands, uint commitSeq)
        {
            lock (_lock)
            {
                PlayerInput input;
                if (!_inputs.TryGetValue(player, out input))
                {
                    input = new PlayerInput();
                    _inputs[player] = input;
                }
                if (tick <= input.CommittedThrough)
                {
                    return;
                }
                if (commands != null && commands.Length > 0)
                {
                    for (int i = 0; i < commands.Length; i++)
                    {
                        commands[i].Player = player;
                    }
                    input.Commands[tick] = commands;
                }
                input.CommittedThrough = tick;
                if (commitSeq > input.CommitSeq)
                {
                    input.CommitSeq = commitSeq;
                }
                if (player != 0 && _lockstep != null)
                {
                    _lockstep.ReceiveCommit(player, tick, commands, commitSeq);
                }
                RecordHistory(player, tick, commands);
            }
        }

        private void OnWatermark(byte player, long throughTick, uint commitSeq)
        {
            lock (_lock)
            {
                PlayerInput input;
                if (!_inputs.TryGetValue(player, out input))
                {
                    input = new PlayerInput();
                    _inputs[player] = input;
                }
                if (throughTick <= input.CommittedThrough)
                {
                    return;
                }
                input.CommittedThrough = throughTick;
                if (commitSeq > input.CommitSeq)
                {
                    input.CommitSeq = commitSeq;
                }
                if (player != 0 && _lockstep != null)
                {
                    _lockstep.ReceiveWatermark(player, throughTick, commitSeq);
                }
                RecordWatermark(player, throughTick);
            }
        }

        private void RecordHistory(byte player, long tick, Command[] commands)
        {
            if (commands == null || commands.Length == 0)
            {
                return;
            }
            List<InputEntry> list;
            if (!_historyEntries.TryGetValue(tick, out list))
            {
                list = new List<InputEntry>(1);
                _historyEntries[tick] = list;
            }
            InputEntry entry;
            entry.Player = player;
            entry.Tick = tick;
            entry.Commands = commands;
            list.Add(entry);
        }

        private void RecordWatermark(byte player, long tick)
        {
            List<WatermarkEntry> list;
            if (!_historyWatermarks.TryGetValue(tick, out list))
            {
                list = new List<WatermarkEntry>(1);
                _historyWatermarks[tick] = list;
            }
            WatermarkEntry entry;
            entry.Player = player;
            entry.ThroughTick = tick;
            list.Add(entry);
        }

        private void FlushInput(long nowMs)
        {
            long sinceLast = nowMs - _lastInputFlushMs;
            if (sinceLast < _options.InputFlushMs)
            {
                return;
            }
            _lastInputFlushMs = nowMs;
            bool globalWatermarkDue = _lastWatermarkFlushMs == long.MinValue
                || nowMs - _lastWatermarkFlushMs >= _options.WatermarkIntervalMs;
            if (globalWatermarkDue)
            {
                _lastWatermarkFlushMs = nowMs;
            }
            List<InputEntry> entries = new List<InputEntry>();
            List<WatermarkEntry> watermarks = new List<WatermarkEntry>();
            lock (_lock)
            {
                foreach (KeyValuePair<byte, PlayerInput> pair in _inputs)
                {
                    byte player = pair.Key;
                    PlayerInput input = pair.Value;
                    if (input.CommittedThrough < 0)
                    {
                        continue;
                    }
                    bool playerHasEntries = false;
                    foreach (KeyValuePair<long, Command[]> command in input.Commands)
                    {
                        if (command.Key > input.SentThrough && command.Key <= input.CommittedThrough)
                        {
                            InputEntry e;
                            e.Player = player;
                            e.Tick = command.Key;
                            e.Commands = command.Value;
                            entries.Add(e);
                            playerHasEntries = true;
                        }
                    }
                    bool needWatermark = input.CommittedThrough > input.LastWatermarkSent
                        && (globalWatermarkDue || playerHasEntries);
                    if (needWatermark)
                    {
                        WatermarkEntry w;
                        w.Player = player;
                        w.ThroughTick = input.CommittedThrough;
                        watermarks.Add(w);
                        input.LastWatermarkSent = input.CommittedThrough;
                    }
                    input.SentThrough = input.CommittedThrough;
                    List<long> remove = null;
                    foreach (long tick in input.Commands.Keys)
                    {
                        if (tick <= input.SentThrough)
                        {
                            if (remove == null) remove = new List<long>();
                            remove.Add(tick);
                        }
                        else
                        {
                            break;
                        }
                    }
                    if (remove != null)
                    {
                        for (int i = 0; i < remove.Count; i++)
                        {
                            input.Commands.Remove(remove[i]);
                        }
                    }
                }
            }
            if (entries.Count == 0 && watermarks.Count == 0)
            {
                return;
            }
            _batchSeq++;
            DebugBatches++;
            DebugWatermarks += watermarks.Count;
            byte[] payload = InputBatchMessage.Encode(_batchSeq, entries.ToArray(), watermarks.ToArray(), false);
            SendToAll(Channel.Input, (ushort)MessageType.InputBatch, payload, -1);
        }

        public long DebugBatches;
        public long DebugWatermarks;
        public string LastRemoved = "";

        // ---------------------------------------------------------------- presentation

        public void SubmitPresentation(PresentationState state)
        {
            state.Player = 0;
            OnPresentation(0, state);
        }

        private void OnPresentation(byte player, PresentationState state)
        {
            lock (_lock)
            {
                PresentationState old;
                if (_presentationLatest.TryGetValue(player, out old) && old.Version >= state.Version)
                {
                    return;
                }
                _presentationLatest[player] = state;
                _presentationDirty.Add(player);
            }
        }

        private void FlushPresentation(long nowMs)
        {
            if (!_options.Presentation)
            {
                return;
            }
            if (nowMs - _lastPresentationFlushMs < _options.PresentationIntervalMs)
            {
                return;
            }
            _lastPresentationFlushMs = nowMs;
            PresentationState[] states;
            lock (_lock)
            {
                if (_presentationDirty.Count == 0)
                {
                    return;
                }
                states = new PresentationState[_presentationDirty.Count];
                int i = 0;
                foreach (byte player in _presentationDirty)
                {
                    states[i++] = _presentationLatest[player];
                }
                _presentationDirty.Clear();
            }
            byte[] payload = PresentationFrameMessage.Encode(states);
            SendToAll(Channel.Presentation, (ushort)MessageType.PresentationFrame, payload, -1);
        }

        // ---------------------------------------------------------------- checksums

        public void AddLocalChecksum(long tick, ulong hash)
        {
            _checksums.AddLocal(tick, hash);
        }

        // ---------------------------------------------------------------- snapshot

        public void RequestSnapshot(PlayerConnection player, string reason, bool repair)
        {
            if (player == null || _snapshotSource == null)
            {
                return;
            }
            if (repair && player.InGame)
            {
                long last = _lockstep == null ? 0 : _lockstep.Committed(player.Slot);
                if (_lockstep != null)
                {
                    _lockstep.Drop(player.Slot, last);
                }
                SendToAll(Channel.Control, (ushort)MessageType.PlayerLeave,
                    PlayerLeaveMessage.Encode(player.Slot, last), player.Slot);
                player.InGame = false;
                player.Loading = true;
            }
            _snapshots.Begin(player, _snapshotSource, repair);
        }

        private void OnSnapshotLoaded(PlayerConnection player, SnapshotLoadedMessage loaded)
        {
            player.Loading = true;
            player.InGame = false;
            player.StartTick = loaded.Tick;
            lock (_lock)
            {
                PlayerInput input;
                if (!_inputs.TryGetValue(player.Slot, out input))
                {
                    input = new PlayerInput();
                    _inputs[player.Slot] = input;
                }
                if (input.CommittedThrough < loaded.Tick)
                {
                    input.CommittedThrough = loaded.Tick;
                }
            }
            // Begin the lockstep at the snapshot tick, then give the client every command since then so it can
            // fast-forward to the live tick without pausing anyone.
            player.Send(Channel.Control, (ushort)MessageType.Begin,
                BeginMessage.Encode(_snapshotSource.Seed, _snapshotSource.NextId, _snapshotSource.InputDelay,
                    loaded.Tick, Slots()));
            SendHistory(player, loaded.Tick);
            SendPresentationFull(player);
            BroadcastRoster();
            Action<PlayerConnection, SnapshotLoadedMessage> h = SnapshotLoaded;
            if (h != null) h(player, loaded);
        }

        /// <summary>
        /// A late joiner has fast-forwarded to the host's tick. Add it to every lockstep at the committed tick so
        /// existing players do not wait for it during the catch-up, then mark it in game.
        /// </summary>
        private void OnCaughtUp(PlayerConnection player, CaughtUpMessage caughtUp)
        {
            long committed;
            lock (_lock)
            {
                PlayerInput input;
                committed = _inputs.TryGetValue(player.Slot, out input) ? input.CommittedThrough : caughtUp.Tick;
                if (committed < caughtUp.Tick)
                {
                    committed = caughtUp.Tick;
                }
            }
            player.Loading = false;
            player.InGame = true;
            player.StartTick = caughtUp.Tick;
            if (_lockstep != null)
            {
                _lockstep.AddPlayer(player.Slot, committed);
            }
            SendToAll(Channel.Control, (ushort)MessageType.PlayerJoin,
                PlayerJoinMessage.Encode(player.Slot, committed), -1);
            BroadcastRoster();
            SendPresentationFull(player);
        }

        private byte[] Slots()
        {
            lock (_lock)
            {
                List<byte> slots = new List<byte>();
                slots.Add(0);
                for (int i = 0; i < _players.Count; i++)
                {
                    if (_players[i].InGame)
                    {
                        slots.Add(_players[i].Slot);
                    }
                }
                return slots.ToArray();
            }
        }

        private void SendHistory(PlayerConnection player, long fromTick)
        {
            List<InputEntry> all = new List<InputEntry>();
            List<WatermarkEntry> marks = new List<WatermarkEntry>();
            lock (_lock)
            {
                foreach (KeyValuePair<long, List<InputEntry>> pair in _historyEntries)
                {
                    if (pair.Key < fromTick)
                    {
                        continue;
                    }
                    all.AddRange(pair.Value);
                }
                foreach (KeyValuePair<byte, PlayerInput> pair in _inputs)
                {
                    if (pair.Value.CommittedThrough < 0)
                    {
                        continue;
                    }
                    WatermarkEntry w;
                    w.Player = pair.Key;
                    w.ThroughTick = pair.Value.CommittedThrough;
                    marks.Add(w);
                }
            }
            int index = 0;
            while (index < all.Count)
            {
                int count = Math.Min(512, all.Count - index);
                InputEntry[] chunk = new InputEntry[count];
                all.CopyTo(index, chunk, 0, count);
                bool last = index + count >= all.Count;
                WatermarkEntry[] wm = last ? marks.ToArray() : Array.Empty<WatermarkEntry>();
                player.Send(Channel.Input, (ushort)MessageType.InputHistory,
                    InputBatchMessage.Encode(0, chunk, wm, true));
                index += count;
            }
            if (all.Count == 0)
            {
                player.Send(Channel.Input, (ushort)MessageType.InputHistory,
                    InputBatchMessage.Encode(0, Array.Empty<InputEntry>(), marks.ToArray(), true));
            }
        }

        private void SendPresentationFull(PlayerConnection player)
        {
            lock (_lock)
            {
                if (_presentationLatest.Count == 0)
                {
                    return;
                }
                PresentationState[] states = new PresentationState[_presentationLatest.Count];
                _presentationLatest.Values.CopyTo(states, 0);
                player.Send(Channel.Presentation, (ushort)MessageType.PresentationFrame,
                    PresentationFrameMessage.Encode(states));
            }
        }

        // ---------------------------------------------------------------- roster / broadcast

        public void BeginGame(ulong seed, long nextId, int inputDelay, byte[] slots)
        {
            _gameRunning = true;
            byte[] rosterSlots = slots ?? Slots();
            List<int> others = new List<int>();
            for (int i = 0; i < rosterSlots.Length; i++)
            {
                if (rosterSlots[i] != 0)
                {
                    others.Add(rosterSlots[i]);
                }
            }
            _lockstep = new Lockstep.LockstepBuffer(0, others, inputDelay, 0, true);
            lock (_lock)
            {
                for (int i = 0; i < _players.Count; i++)
                {
                    _players[i].InGame = true;
                    _players[i].Loading = false;
                }
            }
            BroadcastRoster();
            byte[] begin = BeginMessage.Encode(seed, nextId, inputDelay, 0, rosterSlots);
            SendToAll(Channel.Control, (ushort)MessageType.Begin, begin, -1);
        }

        /// <summary>Host: commits this PC's commands and sends them. Uses the relay's own host lockstep.</summary>
        public bool CommitHostLocal(long tick, Command[] commands)
        {
            if (_lockstep == null)
            {
                return false;
            }
            if (commands != null)
            {
                for (int i = 0; i < commands.Length; i++)
                {
                    _lockstep.Queue(commands[i]);
                }
            }
            Command[] committed;
            uint seq;
            if (!_lockstep.CommitLocal(tick, out committed, out seq))
            {
                return false;
            }
            SubmitLocalCommit(tick, committed, seq);
            return true;
        }

        /// <summary>Host: runs one tick if every player's commands are here.</summary>
        public bool TryRunHostTick(Func<long, Command[], bool> execute)
        {
            if (_lockstep == null)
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
            return true;
        }

        public void BroadcastRoster()
        {
            RosterEntry[] entries;
            lock (_lock)
            {
                entries = new RosterEntry[_players.Count + 1];
                RosterEntry host;
                host.Slot = 0;
                host.Name = _hostName;
                host.Color = -1;
                host.State = (byte)(_gameRunning ? 2 : 0);
                entries[0] = host;
                for (int i = 0; i < _players.Count; i++)
                {
                    PlayerConnection p = _players[i];
                    RosterEntry e;
                    e.Slot = p.Slot;
                    e.Name = p.Name;
                    e.Color = p.Color;
                    e.State = (byte)(p.InGame ? 2 : (p.Loading ? 1 : 0));
                    entries[i + 1] = e;
                }
            }
            byte[] payload = RosterMessage.Encode(entries);
            SendToAll(Channel.Control, (ushort)MessageType.Roster, payload, -1);
        }

        public void SendToAll(Channel channel, ushort type, byte[] payload, int exceptSlot)
        {
            Frame frame = new Frame(channel, type, 0, payload);
            lock (_lock)
            {
                for (int i = 0; i < _players.Count; i++)
                {
                    PlayerConnection p = _players[i];
                    if (p.Slot == exceptSlot || !p.Connected)
                    {
                        continue;
                    }
                    if (channel == Channel.Input && !p.InGame && !p.Loading)
                    {
                        continue;
                    }
                    if (channel == Channel.Presentation && !p.InGame)
                    {
                        continue;
                    }
                    p.Control.Send(frame);
                }
            }
        }

        private void PingPlayers(long nowMs)
        {
            lock (_lock)
            {
                for (int i = 0; i < _players.Count; i++)
                {
                    PlayerConnection p = _players[i];
                    if (!p.Connected || nowMs - p.LastPingSentMs < _options.PingIntervalMs)
                    {
                        continue;
                    }
                    p.LastPingSentMs = nowMs;
                    p.Send(Channel.Control, (ushort)MessageType.Ping, PingMessage.Encode(nowMs));
                }
            }
        }

        private void CheckConnections(long nowMs)
        {
            List<PlayerConnection> lost = null;
            lock (_lock)
            {
                for (int i = 0; i < _players.Count; i++)
                {
                    PlayerConnection p = _players[i];
                    if (!p.Connected)
                    {
                        if (lost == null) lost = new List<PlayerConnection>();
                        lost.Add(p);
                        continue;
                    }
                    long queued = p.Control.Stats.QueueBytes;
                    if (queued > _options.MaxQueuedBytes)
                    {
                        if (p.SlowSinceMs < 0)
                        {
                            p.SlowSinceMs = nowMs;
                        }
                        else if (nowMs - p.SlowSinceMs > _options.SlowPeerGraceMs)
                        {
                            if (lost == null) lost = new List<PlayerConnection>();
                            lost.Add(p);
                        }
                    }
                    else
                    {
                        p.SlowSinceMs = -1;
                    }
                }
            }
            if (lost != null)
            {
                for (int i = 0; i < lost.Count; i++)
                {
                    RemovePlayer(lost[i], "connection lost");
                }
            }
        }

        private void DropByTransport(TcpTransport transport, string reason)
        {
            PlayerConnection player;
            lock (_lock)
            {
                _byTransport.TryGetValue(transport, out player);
                _unattached.Remove(transport);
            }
            if (player != null)
            {
                RemovePlayer(player, reason);
            }
            else
            {
                transport.Stop();
            }
        }

        private void RemovePlayer(PlayerConnection player, string reason)
        {
            bool removed;
            lock (_lock)
            {
                removed = _players.Remove(player);
                _inputs.Remove(player.Slot);
                _presentationLatest.Remove(player.Slot);
                _presentationDirty.Remove(player.Slot);
                if (player.Control != null) _byTransport.Remove(player.Control);
                if (player.Bulk != null) _byTransport.Remove(player.Bulk);
            }
            if (!removed)
            {
                return;
            }
            LastRemoved = player.Label + ": " + reason;
            long last = player.CommittedThrough < 0 ? 0 : player.CommittedThrough;
            if (_lockstep != null)
            {
                _lockstep.Drop(player.Slot, last);
            }
            SendToAll(Channel.Control, (ushort)MessageType.PlayerLeave,
                PlayerLeaveMessage.Encode(player.Slot, last), -1);
            _snapshots.Cancel(player);
            player.Close();
            Action<PlayerConnection, string> left = PlayerLeft;
            if (left != null) left(player, reason);
            BroadcastRoster();
        }

        private void TrimHistory(long nowMs)
        {
            if (nowMs - _lastHistoryTrimMs < 5000)
            {
                return;
            }
            _lastHistoryTrimMs = nowMs;
            long oldest = long.MaxValue;
            lock (_lock)
            {
                foreach (KeyValuePair<byte, PlayerInput> pair in _inputs)
                {
                    if (pair.Value.CommittedThrough < oldest) oldest = pair.Value.CommittedThrough;
                }
                if (oldest == long.MaxValue)
                {
                    return;
                }
                long current = _lockstep == null ? oldest : _lockstep.NextTick;
                long cutoff = current - _options.HistoryTicks;
                List<long> remove = new List<long>();
                foreach (long tick in _historyEntries.Keys)
                {
                    if (tick < cutoff) remove.Add(tick); else break;
                }
                for (int i = 0; i < remove.Count; i++) _historyEntries.Remove(remove[i]);
                remove.Clear();
                foreach (long tick in _historyWatermarks.Keys)
                {
                    if (tick < cutoff) remove.Add(tick); else break;
                }
                for (int i = 0; i < remove.Count; i++) _historyWatermarks.Remove(remove[i]);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _running = false;
            _listener.Dispose();
            _snapshots.Dispose();
            lock (_lock)
            {
                for (int i = 0; i < _players.Count; i++)
                {
                    _players[i].Close();
                }
                _players.Clear();
                _byTransport.Clear();
                _unattached.Clear();
                _orphanBulk.Clear();
            }
        }
    }
}
