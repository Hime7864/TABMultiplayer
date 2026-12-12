using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace TABMP.NetNext.Transport
{
    /// <summary>
    /// Accepts any number of connections, handshakes each on its own thread, and queues the good ones. The
    /// session decides who joins; the listener never refuses for capacity. Both the control connection and the
    /// separate bulk connection of a client arrive here and are paired by the session token in Hello.
    /// </summary>
    public sealed class TcpPeerListener : IDisposable
    {
        private TcpListener _listener;
        private Thread _accept;
        private volatile bool _running;
        private readonly string _password;
        private readonly Func<string> _statusText;

        public readonly ConcurrentQueue<TcpTransport> Accepted = new ConcurrentQueue<TcpTransport>();
        public volatile string Error;

        public TcpPeerListener(string password, Func<string> statusText)
        {
            _password = password ?? "";
            _statusText = statusText;
        }

        public int Port
        {
            get
            {
                TcpListener l = _listener;
                return l == null ? 0 : ((IPEndPoint)l.LocalEndpoint).Port;
            }
        }

        public void Start(int port)
        {
            if (_running)
            {
                return;
            }
            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Server.ExclusiveAddressUse = false;
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start(64);
            _running = true;
            _accept = new Thread(AcceptLoop);
            _accept.IsBackground = true;
            _accept.Name = "TABMP net accept";
            _accept.Start();
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (Exception ex)
                {
                    if (!_running)
                    {
                        break;
                    }
                    Error = "accept: " + ex.Message;
                    Thread.Sleep(100);
                    continue;
                }
                Thread thread = new Thread(delegate()
                {
                    string error;
                    TcpTransport transport = TcpTransport.Accept(client, _password, _statusText == null ? "" : _statusText(), out error, false);
                    if (transport != null)
                    {
                        Accepted.Enqueue(transport);
                    }
                });
                thread.IsBackground = true;
                thread.Name = "TABMP net handshake";
                thread.Start();
            }
        }

        public void Stop()
        {
            _running = false;
            try
            {
                if (_listener != null)
                {
                    _listener.Stop();
                }
            }
            catch
            {
            }
            _listener = null;
        }

        public void Dispose()
        {
            Stop();
            TcpTransport transport;
            while (Accepted.TryDequeue(out transport))
            {
                transport.Dispose();
            }
        }
    }
}
