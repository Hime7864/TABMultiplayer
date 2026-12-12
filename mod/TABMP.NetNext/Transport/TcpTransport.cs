using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using TABMP.NetNext.Protocol;

namespace TABMP.NetNext.Transport
{
    /// <summary>
    /// One reliable, ordered TCP connection with a dedicated reader and a dedicated writer. Sends never block
    /// the caller and never touch the socket: they enqueue. The writer batches many frames into one write,
    /// prioritizes control/input over bulk, and replaces pending presentation frames instead of queueing them.
    /// This is the part the old Peer lacked: every send was a synchronous socket write under a lock, on the
    /// read thread when relaying.
    /// </summary>
    public sealed class TcpTransport : ITransport
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly OutboundQueue _out = new OutboundQueue();
        private readonly int _maxFrame;
        private readonly int _maxQueueBytes;
        private readonly TransportStats _stats = new TransportStats();
        private Thread _reader;
        private Thread _writer;
        private volatile bool _running;
        private volatile bool _connected;
        private string _remote = "";

        public event Action<Frame> FrameReceived;
        public event Action<Exception> Failed;

        public TcpTransport(TcpClient client, bool ownsClient, int maxFrame = ProtocolLimits.MaxFrame, int maxQueueBytes = 8 * 1024 * 1024)
        {
            if (client == null)
            {
                throw new ArgumentNullException("client");
            }
            _client = client;
            _client.NoDelay = true;
            _stream = client.GetStream();
            _maxFrame = maxFrame;
            _maxQueueBytes = maxQueueBytes;
            try
            {
                _remote = client.Client.RemoteEndPoint == null ? "?" : client.Client.RemoteEndPoint.ToString();
            }
            catch
            {
                _remote = "?";
            }
            try
            {
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                byte[] keepAlive = new byte[12];
                BitConverter.GetBytes(1u).CopyTo(keepAlive, 0);
                BitConverter.GetBytes(10000u).CopyTo(keepAlive, 4);
                BitConverter.GetBytes(2000u).CopyTo(keepAlive, 8);
                client.Client.IOControl(IOControlCode.KeepAliveValues, keepAlive, null);
            }
            catch
            {
                // Keep-alive tuning is best effort; the connection still works without it.
            }
        }

        public bool Connected { get { return _connected; } }
        public string Remote { get { return _remote; } }
        public TransportStats Stats { get { return _stats; } }
        public OutboundQueue Queue { get { return _out; } }

        /// <summary>Joiner: TCP connect, password handshake, then framed traffic.</summary>
        public static TcpTransport Connect(string host, int port, string password, int timeoutMs, out string error, bool start = true)
        {
            error = null;
            TcpClient client = new TcpClient();
            try
            {
                client.NoDelay = true;
                IAsyncResult ar = client.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(Math.Max(1, timeoutMs)))
                {
                    client.Close();
                    error = "connect timed out";
                    return null;
                }
                client.EndConnect(ar);
                client.ReceiveTimeout = Handshake.TimeoutMs;
                client.SendTimeout = Handshake.TimeoutMs;
                HandshakeResult hr = Handshake.Client(client.GetStream(), password);
                if (!hr.Ok)
                {
                    client.Close();
                    error = hr.Error;
                    return null;
                }
                client.ReceiveTimeout = 0;
                client.SendTimeout = 0;
                TcpTransport transport = new TcpTransport(client, true);
                if (start) transport.Start();
                return transport;
            }
            catch (Exception ex)
            {
                try { client.Close(); } catch { }
                error = "connect failed: " + ex.Message;
                return null;
            }
        }

        /// <summary>Host: accept one connection, run the server handshake, then framed traffic.</summary>
        public static TcpTransport Accept(TcpClient client, string password, string statusText, out string error, bool start = true)
        {
            error = null;
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = Handshake.TimeoutMs;
                client.SendTimeout = Handshake.TimeoutMs;
                HandshakeResult hr = Handshake.Server(client.GetStream(), password, statusText);
                if (!hr.Ok)
                {
                    try { client.Close(); } catch { }
                    error = hr.Error;
                    return null;
                }
                client.ReceiveTimeout = 0;
                client.SendTimeout = 0;
                TcpTransport transport = new TcpTransport(client, true);
                if (start) transport.Start();
                return transport;
            }
            catch (Exception ex)
            {
                try { client.Close(); } catch { }
                error = "accept failed: " + ex.Message;
                return null;
            }
        }

        public void Start()
        {
            if (_running)
            {
                return;
            }
            _running = true;
            _connected = true;
            _reader = new Thread(ReadLoop);
            _reader.IsBackground = true;
            _reader.Name = "TABMP net read " + _remote;
            _writer = new Thread(WriteLoop);
            _writer.IsBackground = true;
            _writer.Name = "TABMP net write " + _remote;
            _reader.Start();
            _writer.Start();
        }

        public bool Send(Frame frame)
        {
            if (!_running || frame == null)
            {
                return false;
            }
            bool ok = _out.Enqueue(frame, _maxQueueBytes);
            if (!ok)
            {
                _stats.OnSendRejected();
            }
            _stats.SetQueue(_out.Count, _out.Bytes);
            return ok;
        }

        private void ReadLoop()
        {
            try
            {
                while (_running)
                {
                    Frame frame = FrameCodec.Read(_stream, _maxFrame);
                    if (frame == null)
                    {
                        break;
                    }
                    _stats.OnReceived(frame.Channel, frame.WireSize);
                    Action<Frame> handler = FrameReceived;
                    if (handler != null)
                    {
                        try
                        {
                            handler(frame);
                        }
                        catch (Exception ex)
                        {
                            RaiseFailed(new InvalidOperationException("frame handler failed: " + ex.Message, ex));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_running)
                {
                    _stats.OnReadError();
                    RaiseFailed(ex);
                }
            }
            finally
            {
                _connected = false;
                _out.Close();
            }
        }

        private void WriteLoop()
        {
            byte[] batch = new byte[128 * 1024];
            Channel[] channels = new Channel[128];
            int[] sizes = new int[128];
            try
            {
                while (_running)
                {
                    Frame first;
                    if (!_out.TakeNext(250, out first))
                    {
                        if (!_running)
                        {
                            break;
                        }
                        continue;
                    }
                    if (first.WireSize > batch.Length)
                    {
                        WriteDirect(first);
                        continue;
                    }
                    int pos = 0;
                    int sent = 0;
                    Append(first, batch, ref pos, channels, sizes, ref sent);
                    for (int i = 0; i < 128 && pos < batch.Length - 64; i++)
                    {
                        Frame next;
                        if (!_out.TryTakeNext(out next))
                        {
                            break;
                        }
                        if (next.WireSize > batch.Length)
                        {
                            Flush(batch, pos, channels, sizes, sent);
                            pos = 0;
                            sent = 0;
                            WriteDirect(next);
                            continue;
                        }
                        if (pos + next.WireSize > batch.Length)
                        {
                            Flush(batch, pos, channels, sizes, sent);
                            pos = 0;
                            sent = 0;
                        }
                        Append(next, batch, ref pos, channels, sizes, ref sent);
                    }
                    Flush(batch, pos, channels, sizes, sent);
                }
            }
            catch (Exception ex)
            {
                if (_running)
                {
                    _stats.OnWriteError();
                    RaiseFailed(ex);
                }
            }
            finally
            {
                _connected = false;
                _out.Close();
            }
        }

        private static void Append(Frame frame, byte[] batch, ref int pos, Channel[] channels, int[] sizes, ref int sent)
        {
            int n = FrameCodec.Encode(frame, batch, pos);
            pos += n;
            if (sent < channels.Length)
            {
                channels[sent] = frame.Channel;
                sizes[sent] = n;
                sent++;
            }
        }

        private void Flush(byte[] batch, int pos, Channel[] channels, int[] sizes, int sent)
        {
            if (pos <= 0)
            {
                return;
            }
            _stream.Write(batch, 0, pos);
            for (int i = 0; i < sent; i++)
            {
                _stats.OnSent(channels[i], sizes[i]);
            }
            _stats.SetQueue(_out.Count, _out.Bytes);
        }

        private void WriteDirect(Frame frame)
        {
            byte[] buf = new byte[frame.WireSize];
            int n = FrameCodec.Encode(frame, buf, 0);
            _stream.Write(buf, 0, n);
            _stats.OnSent(frame.Channel, n);
        }

        private void RaiseFailed(Exception ex)
        {
            Action<Exception> handler = Failed;
            if (handler != null)
            {
                try
                {
                    handler(ex);
                }
                catch
                {
                }
            }
        }

        public void Stop()
        {
            if (!_running && !_connected)
            {
                return;
            }
            _running = false;
            _connected = false;
            _out.Close();
            try { _stream.Close(); } catch { }
            try { _client.Close(); } catch { }
            Thread reader = _reader;
            Thread writer = _writer;
            if (reader != null && reader != Thread.CurrentThread)
            {
                try { reader.Join(500); } catch { }
            }
            if (writer != null && writer != Thread.CurrentThread)
            {
                try { writer.Join(500); } catch { }
            }
        }

        public void Dispose()
        {
            Stop();
            try { _stream.Dispose(); } catch { }
            try { _client.Close(); } catch { }
        }
    }
}
