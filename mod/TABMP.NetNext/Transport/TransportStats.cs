using System;
using System.Threading;

namespace TABMP.NetNext.Transport
{
    /// <summary>Counters updated on the hot path with Interlocked only; no allocation, no locks.</summary>
    public sealed class TransportStats
    {
        private long _framesSent;
        private long _bytesSent;
        private long _framesReceived;
        private long _bytesReceived;
        private long _sendRejected;
        private long _queueDepth;
        private long _queueBytes;
        private long _readErrors;
        private long _writeErrors;
        private readonly long[] _channelFramesSent = new long[8];
        private readonly long[] _channelBytesSent = new long[8];
        private readonly long[] _channelFramesReceived = new long[8];
        private readonly long[] _channelBytesReceived = new long[8];

        public long FramesSent { get { return Interlocked.Read(ref _framesSent); } }
        public long BytesSent { get { return Interlocked.Read(ref _bytesSent); } }
        public long FramesReceived { get { return Interlocked.Read(ref _framesReceived); } }
        public long BytesReceived { get { return Interlocked.Read(ref _bytesReceived); } }
        public long SendRejected { get { return Interlocked.Read(ref _sendRejected); } }
        public long QueueDepth { get { return Interlocked.Read(ref _queueDepth); } }
        public long QueueBytes { get { return Interlocked.Read(ref _queueBytes); } }
        public long ReadErrors { get { return Interlocked.Read(ref _readErrors); } }
        public long WriteErrors { get { return Interlocked.Read(ref _writeErrors); } }

        public void OnSent(Protocol.Channel channel, int bytes)
        {
            Interlocked.Increment(ref _framesSent);
            Interlocked.Add(ref _bytesSent, bytes);
            int c = (int)channel;
            if (c >= 0 && c < _channelFramesSent.Length)
            {
                Interlocked.Increment(ref _channelFramesSent[c]);
                Interlocked.Add(ref _channelBytesSent[c], bytes);
            }
        }

        public void OnReceived(Protocol.Channel channel, int bytes)
        {
            Interlocked.Increment(ref _framesReceived);
            Interlocked.Add(ref _bytesReceived, bytes);
            int c = (int)channel;
            if (c >= 0 && c < _channelFramesReceived.Length)
            {
                Interlocked.Increment(ref _channelFramesReceived[c]);
                Interlocked.Add(ref _channelBytesReceived[c], bytes);
            }
        }

        public void OnSendRejected() { Interlocked.Increment(ref _sendRejected); }
        public void OnReadError() { Interlocked.Increment(ref _readErrors); }
        public void OnWriteError() { Interlocked.Increment(ref _writeErrors); }
        public void SetQueue(long depth, long bytes)
        {
            Interlocked.Exchange(ref _queueDepth, depth);
            Interlocked.Exchange(ref _queueBytes, bytes);
        }

        public ChannelStats Channel(Protocol.Channel channel)
        {
            int c = (int)channel;
            if (c < 0 || c >= _channelFramesSent.Length)
            {
                return default(ChannelStats);
            }
            ChannelStats s;
            s.FramesSent = Interlocked.Read(ref _channelFramesSent[c]);
            s.BytesSent = Interlocked.Read(ref _channelBytesSent[c]);
            s.FramesReceived = Interlocked.Read(ref _channelFramesReceived[c]);
            s.BytesReceived = Interlocked.Read(ref _channelBytesReceived[c]);
            return s;
        }

        public void Reset()
        {
            Interlocked.Exchange(ref _framesSent, 0);
            Interlocked.Exchange(ref _bytesSent, 0);
            Interlocked.Exchange(ref _framesReceived, 0);
            Interlocked.Exchange(ref _bytesReceived, 0);
            Interlocked.Exchange(ref _sendRejected, 0);
            Interlocked.Exchange(ref _readErrors, 0);
            Interlocked.Exchange(ref _writeErrors, 0);
            for (int i = 0; i < _channelFramesSent.Length; i++)
            {
                Interlocked.Exchange(ref _channelFramesSent[i], 0);
                Interlocked.Exchange(ref _channelBytesSent[i], 0);
                Interlocked.Exchange(ref _channelFramesReceived[i], 0);
                Interlocked.Exchange(ref _channelBytesReceived[i], 0);
            }
        }
    }

    public struct ChannelStats
    {
        public long FramesSent;
        public long BytesSent;
        public long FramesReceived;
        public long BytesReceived;
    }
}
