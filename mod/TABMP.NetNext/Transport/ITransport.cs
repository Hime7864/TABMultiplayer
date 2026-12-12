using System;
using TABMP.NetNext.Protocol;

namespace TABMP.NetNext.Transport
{
    /// <summary>A framed, reliable, ordered connection to one peer.</summary>
    public interface ITransport : IDisposable
    {
        event Action<Frame> FrameReceived;
        event Action<Exception> Failed;

        bool Connected { get; }
        string Remote { get; }
        TransportStats Stats { get; }

        void Start();
        bool Send(Frame frame);
        void Stop();
    }
}
