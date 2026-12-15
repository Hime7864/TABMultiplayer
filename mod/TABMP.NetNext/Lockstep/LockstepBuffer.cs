using System;
using System.Collections.Generic;
using TABMP.NetNext.Protocol;

namespace TABMP.NetNext.Lockstep
{
    /// <summary>
    /// The deterministic input buffer. It replaces Lockstep/LockstepN with one implementation that supports
    /// 2..8 players, sparse command commits, watermarks instead of empty commits, drops, and fast-forward from
    /// a snapshot. Invariant: a tick runs only when every active player has committed through it. Commands
    /// for a tick are always applied in (IssueTime, Player, Seq) order, so every PC runs the same list.
    /// </summary>
    public sealed class LockstepBuffer
    {
        private const long MaxGap = 100000L;

        private readonly object _lock = new object();
        private readonly int _me;
        private readonly bool[] _in = new bool[ProtocolLimits.MaxPlayers];
        private readonly long[] _committed = new long[ProtocolLimits.MaxPlayers];
        private readonly long[] _until = new long[ProtocolLimits.MaxPlayers];
        private readonly uint[] _lastCommitSeq = new uint[ProtocolLimits.MaxPlayers];
        private readonly Dictionary<long, Command[]>[] _inputs = new Dictionary<long, Command[]>[ProtocolLimits.MaxPlayers];
        private readonly List<Command> _pending = new List<Command>();
        private readonly List<Command> _scratch = new List<Command>();
        private long _nextTick;
        private int _delay;
        private uint _localSeq;
        private uint _localCommitSeq;
        private long _historyFrom;

        public LockstepBuffer(int me, IEnumerable<int> players, int delay, long startTick, bool precommit = true, int historyTicks = ProtocolLimits.HistoryTicks)
        {
            if (me < 0 || me >= ProtocolLimits.MaxPlayers)
            {
                throw new ArgumentOutOfRangeException("me");
            }
            _me = me;
            _delay = Math.Max(1, delay);
            _nextTick = startTick;
            _historyFrom = startTick - historyTicks;
            for (int i = 0; i < ProtocolLimits.MaxPlayers; i++)
            {
                _inputs[i] = new Dictionary<long, Command[]>();
                _until[i] = long.MaxValue;
            }
            foreach (int p in players)
            {
                if (p >= 0 && p < ProtocolLimits.MaxPlayers)
                {
                    _in[p] = true;
                    _committed[p] = precommit ? (startTick + _delay - 1) : (startTick - 1);
                }
            }
            _in[_me] = true;
            long local = precommit ? (startTick + _delay - 1) : startTick;
            if (_committed[_me] < local)
            {
                _committed[_me] = local;
            }
        }

        public int Me { get { return _me; } }
        public int Delay { get { lock (_lock) { return _delay; } } }
        public long NextTick { get { lock (_lock) { return _nextTick; } } }
        public int PendingCount { get { lock (_lock) { return _pending.Count; } } }
        public long HistoryFrom { get { lock (_lock) { return _historyFrom; } } }

        public void SetDelay(int delay)
        {
            lock (_lock)
            {
                _delay = Math.Max(1, delay);
            }
        }

        public bool IsIn(int player)
        {
            lock (_lock)
            {
                return player >= 0 && player < ProtocolLimits.MaxPlayers && _in[player] && _until[player] == long.MaxValue;
            }
        }

        public bool InAt(int player, long tick)
        {
            lock (_lock)
            {
                return player >= 0 && player < ProtocolLimits.MaxPlayers && _in[player] && tick <= _until[player];
            }
        }

        public long Committed(int player)
        {
            lock (_lock)
            {
                return player >= 0 && player < ProtocolLimits.MaxPlayers ? _committed[player] : 0L;
            }
        }

        public uint Queue(ushort kind, byte[] data, long issueTime)
        {
            lock (_lock)
            {
                Command c = new Command(kind, issueTime, _localSeq++, data);
                c.Player = (byte)_me;
                _pending.Add(c);
                return c.Seq;
            }
        }

        public void Queue(Command command)
        {
            lock (_lock)
            {
                Command c = command;
                c.Player = (byte)_me;
                c.Seq = _localSeq++;
                _pending.Add(c);
            }
        }

        /// <summary>
        /// Commits this player's pending commands for <paramref name="tick"/>. Returns false when the commit
        /// would move backwards or the tick is beyond the allowed gap.
        /// </summary>
        public bool CommitLocal(long tick, out Command[] commands, out uint commitSeq)
        {
            lock (_lock)
            {
                commands = Array.Empty<Command>();
                commitSeq = _lastCommitSeq[_me];
                if (tick <= _committed[_me])
                {
                    return false;
                }
                if (tick - _committed[_me] > MaxGap)
                {
                    return false;
                }
                commands = _pending.Count == 0 ? Array.Empty<Command>() : _pending.ToArray();
                _pending.Clear();
                for (int i = 0; i < commands.Length; i++)
                {
                    commands[i].Player = (byte)_me;
                }
                if (commands.Length > 0)
                {
                    _inputs[_me][tick] = commands;
                }
                _committed[_me] = tick;
                _lastCommitSeq[_me] = ++_localCommitSeq;
                commitSeq = _lastCommitSeq[_me];
                return true;
            }
        }

        /// <summary>
        /// A watermark for ticks this player has committed with no commands. The caller sends it instead of an
        /// empty commit. It never advances past a tick that has pending commands.
        /// </summary>
        public bool CommitWatermark(long throughTick, out uint commitSeq)
        {
            lock (_lock)
            {
                commitSeq = _lastCommitSeq[_me];
                if (_pending.Count != 0 || throughTick <= _committed[_me])
                {
                    return false;
                }
                if (throughTick - _committed[_me] > MaxGap)
                {
                    return false;
                }
                _committed[_me] = throughTick;
                _lastCommitSeq[_me] = ++_localCommitSeq;
                commitSeq = _lastCommitSeq[_me];
                return true;
            }
        }

        public void ReceiveCommit(int player, long tick, Command[] commands, uint commitSeq)
        {
            TryReceiveCommit(player, tick, commands, commitSeq, out _);
        }

        public void ReceiveWatermark(int player, long throughTick, uint commitSeq)
        {
            TryReceiveCommit(player, throughTick, null, commitSeq, out _);
        }

        /// <summary>Accepts a commit or empty watermark. A relay must only forward advances accepted here.</summary>
        public bool TryReceiveCommit(int player, long tick, Command[] commands, uint commitSeq, out bool gap)
        {
            lock (_lock)
            {
                gap = false;
                if (!Valid(player) || player == _me || tick > _until[player] ||
                    (commitSeq != 0 && commitSeq < _lastCommitSeq[player]) || tick <= _committed[player])
                {
                    return false;
                }
                long advance = tick - _committed[player];
                if (advance > MaxGap)
                {
                    return false;
                }
                gap = advance > 1;
                if (commands != null && commands.Length > 0)
                {
                    for (int i = 0; i < commands.Length; i++)
                    {
                        commands[i].Player = (byte)player;
                    }
                    _inputs[player][tick] = commands;
                }
                _committed[player] = tick;
                if (commitSeq > _lastCommitSeq[player])
                {
                    _lastCommitSeq[player] = commitSeq;
                }
                return true;
            }
        }

        /// <summary>Fast-forward/join: applies a history batch, then sets the committed watermark.</summary>
        public void ReceiveHistory(InputBatchMessage history)
        {
            if (history == null)
            {
                return;
            }
            for (int i = 0; i < history.Entries.Length; i++)
            {
                InputEntry e = history.Entries[i];
                ReceiveCommit(e.Player, e.Tick, e.Commands, 0);
            }
            for (int i = 0; i < history.Watermarks.Length; i++)
            {
                WatermarkEntry w = history.Watermarks[i];
                ReceiveWatermark(w.Player, w.ThroughTick, 0);
            }
            lock (_lock)
            {
                Trim();
            }
        }

        public bool CanRun(long tick)
        {
            lock (_lock)
            {
                for (int p = 0; p < ProtocolLimits.MaxPlayers; p++)
                {
                    if (!Ready(p, tick))
                    {
                        return false;
                    }
                }
                return true;
            }
        }

        private bool Ready(int player, long tick)
        {
            if (!_in[player])
            {
                return true;
            }
            if (tick > _until[player])
            {
                return true;
            }
            return _committed[player] >= tick;
        }

        public int[] WaitingFor(long tick)
        {
            lock (_lock)
            {
                List<int> waiting = null;
                for (int p = 0; p < ProtocolLimits.MaxPlayers; p++)
                {
                    if (p != _me && !Ready(p, tick))
                    {
                        if (waiting == null) waiting = new List<int>();
                        waiting.Add(p);
                    }
                }
                return waiting == null ? Array.Empty<int>() : waiting.ToArray();
            }
        }

        public bool WaitingForPartner(long tick)
        {
            lock (_lock)
            {
                for (int p = 0; p < ProtocolLimits.MaxPlayers; p++)
                {
                    if (p != _me && !Ready(p, tick)) return true;
                }
                return false;
            }
        }

        /// <summary>Takes the tick's commands in deterministic order. Missing entries are empty commits.</summary>
        public Command[] Take(long tick)
        {
            lock (_lock)
            {
                _scratch.Clear();
                for (int p = 0; p < ProtocolLimits.MaxPlayers; p++)
                {
                    if (!_in[p])
                    {
                        continue;
                    }
                    Command[] commands;
                    if (_inputs[p].TryGetValue(tick, out commands))
                    {
                        if (tick <= _until[p])
                        {
                            for (int i = 0; i < commands.Length; i++)
                            {
                                _scratch.Add(commands[i]);
                            }
                        }
                        _inputs[p].Remove(tick);
                    }
                }
                Command[] result = _scratch.Count == 0 ? Array.Empty<Command>() : _scratch.ToArray();
                if (result.Length > 1) Array.Sort(result, Compare);
                _nextTick = tick + 1;
                Trim();
                return result;
            }
        }

        private static int Compare(Command a, Command b)
        {
            int c = a.IssueTime.CompareTo(b.IssueTime);
            if (c != 0) return c;
            c = a.Player.CompareTo(b.Player);
            if (c != 0) return c;
            return a.Seq.CompareTo(b.Seq);
        }

        public bool Has(long tick, ushort kind)
        {
            lock (_lock)
            {
                for (int p = 0; p < ProtocolLimits.MaxPlayers; p++)
                {
                    Command[] commands;
                    if (_in[p] && tick <= _until[p] && _inputs[p].TryGetValue(tick, out commands))
                    {
                        for (int i = 0; i < commands.Length; i++)
                        {
                            if (commands[i].Kind == kind)
                            {
                                return true;
                            }
                        }
                    }
                }
                return false;
            }
        }

        public List<KeyValuePair<long, Command[]>> TakeRange(int player, long from, long to)
        {
            List<KeyValuePair<long, Command[]>> result = new List<KeyValuePair<long, Command[]>>();
            lock (_lock)
            {
                if (player < 0 || player >= ProtocolLimits.MaxPlayers)
                {
                    return result;
                }
                for (long tick = from; tick <= to; tick++)
                {
                    Command[] commands;
                    if (_inputs[player].TryGetValue(tick, out commands))
                    {
                        result.Add(new KeyValuePair<long, Command[]>(tick, commands));
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Adds a late joiner at its committed tick. The player is not waited for before this tick; its commands
        /// from the next tick onward are part of the shared stream. Existing players keep running.
        /// </summary>
        public void AddPlayer(int player, long committedThrough)
        {
            lock (_lock)
            {
                if (player < 0 || player >= ProtocolLimits.MaxPlayers)
                {
                    return;
                }
                if (_until[player] != long.MaxValue)
                {
                    _lastCommitSeq[player] = 0;
                }
                _in[player] = true;
                _until[player] = long.MaxValue;
                if (_committed[player] < committedThrough)
                {
                    _committed[player] = committedThrough;
                }
            }
        }

        /// <summary>A player left: their commands are needed only up to <paramref name="afterTick"/>.</summary>
        public void Drop(int player, long afterTick)
        {
            lock (_lock)
            {
                if (player >= 0 && player < ProtocolLimits.MaxPlayers && _in[player] && _until[player] == long.MaxValue)
                {
                    _until[player] = afterTick;
                    // Never resurrect discarded future inputs when this seat is reused.
                    if (_committed[player] > afterTick)
                    {
                        _committed[player] = afterTick;
                        Trim();
                    }
                }
            }
        }

        /// <summary>Host: all commits the player still needs from <paramref name="from"/> to the current tick.</summary>
        public InputEntry[] History(int player, long from, long through, int maxEntries)
        {
            List<InputEntry> entries = new List<InputEntry>();
            lock (_lock)
            {
                for (long tick = from; tick <= through && entries.Count < maxEntries; tick++)
                {
                    Command[] commands;
                    if (player >= 0 && player < ProtocolLimits.MaxPlayers && _inputs[player].TryGetValue(tick, out commands) && commands.Length > 0)
                    {
                        InputEntry e;
                        e.Player = (byte)player;
                        e.Tick = tick;
                        e.Commands = commands;
                        entries.Add(e);
                    }
                }
            }
            return entries.ToArray();
        }

        private bool Valid(int player)
        {
            return player >= 0 && player < ProtocolLimits.MaxPlayers && _in[player];
        }

        private void Trim()
        {
            // Keep only ticks near the next one. History for late joiners lives in the host's own ring,
            // not in every client's buffer.
            long cutoff = _nextTick - 600;
            for (int p = 0; p < ProtocolLimits.MaxPlayers; p++)
            {
                if (_inputs[p].Count == 0)
                {
                    continue;
                }
                List<long> remove = null;
                foreach (long tick in _inputs[p].Keys)
                {
                    if (tick < cutoff || tick > _until[p])
                    {
                        if (remove == null) remove = new List<long>();
                        remove.Add(tick);
                    }
                }
                if (remove != null)
                {
                    for (int i = 0; i < remove.Count; i++)
                    {
                        _inputs[p].Remove(remove[i]);
                    }
                }
            }
        }
    }
}
