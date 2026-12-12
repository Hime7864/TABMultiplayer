using System;
using System.Collections.Generic;
using System.Threading;
using TABMP.NetNext.Protocol;

namespace TABMP.NetNext.Transport
{
    /// <summary>
    /// Per-peer outbound scheduling. Control and Input are never dropped; Presentation is a single replaceable
    /// slot (last value wins) so a slow peer cannot build a backlog of stale cursors; Bulk yields to input.
    /// The queue is bounded: a peer that cannot drain it is a dead peer, not a reason to grow memory forever.
    /// </summary>
    public sealed class OutboundQueue
    {
        private readonly object _lock = new object();
        private readonly Queue<Frame> _control = new Queue<Frame>();
        private readonly Queue<Frame> _input = new Queue<Frame>();
        private readonly Queue<Frame> _checksum = new Queue<Frame>();
        private readonly Queue<Frame> _bulk = new Queue<Frame>();
        private readonly Queue<Frame> _diagnostics = new Queue<Frame>();
        private Frame _presentation;
        private bool _hasPresentation;
        private long _bytes;
        private long _count;
        private bool _closed;
        private int _bulkTurn;

        public long Bytes
        {
            get { lock (_lock) { return _bytes; } }
        }

        public long Count
        {
            get { lock (_lock) { return _count; } }
        }

        public bool Closed
        {
            get { lock (_lock) { return _closed; } }
        }

        /// <summary>Enqueues a frame. Returns false when the peer's byte budget is exhausted or the queue is closed.</summary>
        public bool Enqueue(Frame frame, long maxBytes)
        {
            lock (_lock)
            {
                if (_closed)
                {
                    return false;
                }
                if (frame.Channel == Channel.Presentation)
                {
                    if (_hasPresentation)
                    {
                        _bytes -= _presentation.WireSize;
                        _count--;
                    }
                    _presentation = frame;
                    _hasPresentation = true;
                    _bytes += frame.WireSize;
                    _count++;
                    Monitor.Pulse(_lock);
                    return true;
                }
                if (_bytes + frame.WireSize > maxBytes)
                {
                    return false;
                }
                switch (frame.Channel)
                {
                    case Channel.Control:
                        _control.Enqueue(frame);
                        break;
                    case Channel.Input:
                        _input.Enqueue(frame);
                        break;
                    case Channel.Checksum:
                        _checksum.Enqueue(frame);
                        break;
                    case Channel.Bulk:
                        _bulk.Enqueue(frame);
                        break;
                    default:
                        _diagnostics.Enqueue(frame);
                        break;
                }
                _bytes += frame.WireSize;
                _count++;
                Monitor.Pulse(_lock);
                return true;
            }
        }

        /// <summary>Waits up to <paramref name="timeoutMs"/> for work and takes the next frame by priority.</summary>
        public bool TakeNext(int timeoutMs, out Frame frame)
        {
            lock (_lock)
            {
                if (_count == 0 && !_closed)
                {
                    Monitor.Wait(_lock, timeoutMs);
                }
                return TakeLocked(out frame);
            }
        }

        /// <summary>Takes the next frame without waiting.</summary>
        public bool TryTakeNext(out Frame frame)
        {
            lock (_lock)
            {
                return TakeLocked(out frame);
            }
        }

        private bool TakeLocked(out Frame frame)
        {
            frame = null;
            if (_control.Count > 0)
            {
                frame = _control.Dequeue();
            }
            else if (_input.Count > 0)
            {
                frame = _input.Dequeue();
            }
            else if (_checksum.Count > 0)
            {
                frame = _checksum.Dequeue();
            }
            else if (_hasPresentation)
            {
                frame = _presentation;
                _presentation = null;
                _hasPresentation = false;
            }
            else if (_bulk.Count > 0)
            {
                // Give bulk a turn after a few high-priority frames so it still progresses on a busy link.
                if (_bulkTurn++ < 8 || _diagnostics.Count == 0)
                {
                    frame = _bulk.Dequeue();
                }
                else
                {
                    _bulkTurn = 0;
                    frame = _diagnostics.Dequeue();
                }
            }
            else if (_diagnostics.Count > 0)
            {
                frame = _diagnostics.Dequeue();
            }
            if (frame == null)
            {
                return false;
            }
            _bytes -= frame.WireSize;
            _count--;
            return true;
        }

        /// <summary>Drops all pending frames (presentation included) and wakes the writer.</summary>
        public void Clear()
        {
            lock (_lock)
            {
                _control.Clear();
                _input.Clear();
                _checksum.Clear();
                _bulk.Clear();
                _diagnostics.Clear();
                _presentation = null;
                _hasPresentation = false;
                _bytes = 0;
                _count = 0;
                Monitor.PulseAll(_lock);
            }
        }

        public void Close()
        {
            lock (_lock)
            {
                _closed = true;
                Monitor.PulseAll(_lock);
            }
        }

        public int PendingControl { get { lock (_lock) { return _control.Count; } } }
        public int PendingInput { get { lock (_lock) { return _input.Count; } } }
        public int PendingBulk { get { lock (_lock) { return _bulk.Count; } } }
        public bool HasPresentation { get { lock (_lock) { return _hasPresentation; } } }
    }
}
