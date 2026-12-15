using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace TABMP.Net;

/// <summary>
/// One TCP connection to the other player (or, for the host in the 2-player mode, the listening socket that accepts
/// it). Messages are framed as [int32 length][byte type][payload]; a background thread reads them into a queue that the
/// session drains on the main thread (<see cref="TryReceive"/>). Every connection first passes the
/// <see cref="Secure"/> handshake (game password).
/// </summary>
public sealed class Peer : IDisposable
{
	public const int DefaultPort = 27077;

	/// <summary>The largest frame (type byte + payload) either side accepts: 64 MB (a start state is a few MB); anything bigger means the stream is out of step.</summary>
	public const int MaxFrame = 67108864;

	private PeerListener _listener;
	private Socket _connecting;
	private bool _everAttached;

	private TcpClient _tcp;

	// Protects the attachment, held batch and outbound FIFO. Never held during socket I/O.
	private readonly object _send = new object();

	private Thread _writer;

	// Include the held batch and in-flight write. The host can enqueue all five start files in one
	// frame of the game; give large files their own budget without raising the normal traffic limit.
	private const int MaxPendingBytes = MaxFrame + 4 + 8 * 1024 * 1024;
	private const int MaxPendingFileBytes = 5 * (MaxFrame + 4);
	private const int MaxPendingWrites = 1024;
	private const int DrainMs = 100;

	private readonly Queue<(byte[] Bytes, long Due)> _out = new Queue<(byte[], long)>();
	private int _pendingBytes, _pendingFileBytes;

	// One reader, one consumer. A full queue puts backpressure on TCP, not on the game's send path.
	private const int MaxReceivedBytes = MaxFrame + 4;
	private const int MaxReceivedMessages = 4096;
	private readonly Queue<(MsgType Type, byte[] Data, long Due)> _in = new Queue<(MsgType, byte[], long)>();
	private int _receivedBytes, _waitingBytes;
	private bool _readClosed;

	/// <summary>
	/// Test (--net-lag MS, --net-jitter MS): this process's connections act as a slow link. Every message received is
	/// held for the lag plus a random part of the jitter before the session sees it, and every write waits the same
	/// before it goes out, so the round trip grows by twice the lag. The order is kept both ways (a later message never
	/// overtakes an earlier one, as on TCP). 0 = off.
	/// </summary>
	public static int LagMs, JitterMs;

	private static readonly System.Diagnostics.Stopwatch _lagClock = System.Diagnostics.Stopwatch.StartNew();

	[System.Runtime.InteropServices.DllImport("winmm.dll")]
	private static extern uint timeBeginPeriod(uint ms);

	private static int _fineTimer;

	/// <summary>Test options (simulated lag, the frame cap): the Windows timer at 1 ms for the process, so their 1 ms waits aren't 15.6 ms.</summary>
	public static void FineTimer()
	{
		if (Interlocked.Exchange(ref _fineTimer, 1) == 0)
		{
			timeBeginPeriod(1);
		}
	}

	private long _lastOutDue;

	private readonly Random _rxRandom = new Random(Environment.TickCount * 31 + 1);

	private readonly Random _txRandom = new Random(Environment.TickCount * 17 + 2);

	/// <summary>When a message sent or received now is due, after the simulated lag, never before the previous one.</summary>
	private static long LagDue(Random r, ref long last)
	{
		int jitter = JitterMs;
		long due = _lagClock.ElapsedMilliseconds + LagMs + (jitter > 0 ? r.Next(jitter == int.MaxValue ? jitter : jitter + 1) : 0);
		if (due < last)
		{
			due = last;
		}
		last = due;
		return due;
	}

	/// <summary>Transfers ownership of a complete batch to the writer. Called under _send.</summary>
	private void QueueWrite(byte[] bytes)
	{
		long due = (LagMs > 0 || JitterMs > 0) ? LagDue(_txRandom, ref _lastOutDue) : 0;
		_out.Enqueue((bytes, due));
		if (_out.Count == 1)
		{
			Monitor.Pulse(_send);
		}
	}

	/// <summary>Only this peer's writer touches its send stream.</summary>
	private void WriteLoop(TcpClient client, NetworkStream stream)
	{
		while (true)
		{
			byte[] bytes;
			lock (_send)
			{
				if (_tcp != client)
				{
					return;
				}
				if (_out.Count == 0)
				{
					if (_disposed)
					{
						return;
					}
					Monitor.Wait(_send);
					continue;
				}
				var head = _out.Peek();
				if (!_disposed && head.Due != 0)
				{
					long wait = head.Due - _lagClock.ElapsedMilliseconds;
					if (wait > 0)
					{
						Monitor.Wait(_send, (int)Math.Min(wait, int.MaxValue));
						continue;
					}
				}
				bytes = head.Bytes;
			}
			try
			{
				stream.Write(bytes, 0, bytes.Length);
				Interlocked.Increment(ref TotalWrites);
			}
			catch (Exception ex) when (ex is IOException || ex is InvalidOperationException || ex is SocketException)
			{
				if (Fail(client, "send failed: " + ex.Message))
				{
					NetLog.SendFailed(this, bytes.Length > HoldMax ? (MsgType)bytes[4] : (MsgType)0, bytes.Length, ex.Message);
				}
				return;
			}
			lock (_send)
			{
				if (_tcp != client)
				{
					return;
				}
				_out.Dequeue();
				if (bytes.Length > HoldMax && (MsgType)bytes[4] == MsgType.File)
				{
					_pendingFileBytes -= bytes.Length;
				}
				else
				{
					_pendingBytes -= bytes.Length;
				}
			}
		}
	}

	private volatile bool _disposed;

	public volatile bool Connected;

	/// <summary>The connection was up and then dropped (as opposed to never connecting).</summary>
	public volatile bool Lost;

	public volatile string Error;

	/// <summary>Environment.TickCount when the connection was made.</summary>
	public int AttachedAt;

	private int _lastRx;

	/// <summary>A new connection came while this one is up and looks stale (same address, or silent for 5 s): the session replaces it (a player reconnecting).</summary>
	public volatile bool ReplaceRequested;

	public volatile string ReplacedBy;

	public volatile string AuthError;

	/// <summary>The last failed handshake was a password mismatch (the joiner waits longer before trying again).</summary>
	public volatile bool WrongPassword;

	public long BytesSent;

	public long BytesReceived;

	public long MessagesSent;

	public long MessagesReceived;

	/// <summary>
	/// Sends go out at the tick rate, not the frame rate: small messages are batched for the writer of each peer
	/// (normally one TCP write per peer, one packet on the Steam tunnel) when a tick has run
	/// (<see cref="FlushAll"/>, so a tick's commands leave at once: 30 writes a second per peer whatever the frame rate),
	/// or by the send clock when no tick has run for <see cref="IdleFlushMs"/> (paused, menus, waiting for a player).
	/// Ticks start on frames, so two of them are up to a frame more than 33 ms apart: the clock waits two tick lengths so
	/// it never flushes between two running ticks. Full batches and large messages (a start state file) are queued
	/// at once, after what is held, so the order never changes.
	/// </summary>
	public const double IdleFlushMs = 2000.0 / 30.0;

	private const int HoldMax = 64 * 1024;

	/// <summary>When the held messages were last written (Stopwatch ms).</summary>
	private static long _lastFlush;

	private static readonly System.Diagnostics.Stopwatch _sendClock = System.Diagnostics.Stopwatch.StartNew();

	private static Thread _sendThread;

	private static readonly object _heldLock = new object();

	private static readonly HashSet<Peer> _heldPeers = new HashSet<Peer>();

	/// <summary>This peer's held messages (under <see cref="_send"/>).</summary>
	private readonly MemoryStream _held = new MemoryStream();

	/// <summary>Every connection of this process together (the network load in the stats log): messages and bytes each
	/// way, socket writes (one per batch: the packets sent, before TCP splits large ones) and connections up now.</summary>
	public static long TotalMessagesSent, TotalBytesSent, TotalWrites, TotalMessagesReceived, TotalBytesReceived;

	public static int LiveConnections;

	/// <summary>The send clock: writes what is held when nothing was written for <see cref="IdleFlushMs"/> (no tick ran).</summary>
	private static void SendLoop()
	{
		while (true)
		{
			Flush(waitForIdle: true);
		}
	}

	/// <summary>Hands each held batch to its peer's writer without waiting for socket I/O.</summary>
	public static void FlushAll() => Flush(waitForIdle: false);

	private static void Flush(bool waitForIdle)
	{
		Peer[] peers;
		lock (_heldLock)
		{
			while (waitForIdle)
			{
				if (_heldPeers.Count == 0)
				{
					Monitor.Wait(_heldLock);
					continue;
				}
				long remaining = (long)IdleFlushMs - (_sendClock.ElapsedMilliseconds - _lastFlush);
				if (remaining <= 0)
				{
					break;
				}
				Monitor.Wait(_heldLock, (int)remaining);
			}
			_lastFlush = _sendClock.ElapsedMilliseconds;
			if (_heldPeers.Count == 0)
			{
				return;
			}
			peers = new Peer[_heldPeers.Count];
			_heldPeers.CopyTo(peers);
			_heldPeers.Clear();
		}
		foreach (Peer p in peers)
		{
			lock (p._send)
			{
				p.QueueHeld();
			}
		}
	}

	private void ScheduleFlush()
	{
		lock (_heldLock)
		{
			if (_sendThread == null)
			{
				_sendThread = new Thread(SendLoop)
				{
					IsBackground = true,
					Name = "TABMP net send clock"
				};
				_sendThread.Start();
			}
			if (_heldPeers.Add(this) && _heldPeers.Count == 1)
			{
				Monitor.Pulse(_heldLock);
			}
		}
	}

	/// <summary>The writer owns the snapshot; the next tick can immediately reuse the staging buffer.</summary>
	private void QueueHeld()
	{
		if (_held.Length != 0)
		{
			QueueWrite(_held.ToArray());
			_held.SetLength(0);
		}
	}

	public string Remote { get; private set; } = "";

	/// <summary>Who this connection is in the RPC log (e.g. "P1"; set by the session), or null for the address.</summary>
	public volatile string Label;


	public string RemoteIp { get; private set; } = "";


	/// <summary>Milliseconds since anything was received.</summary>
	public int SilentMs => Environment.TickCount - Volatile.Read(ref _lastRx);

	private Peer()
	{
	}

	/// <summary>
	/// Binds the game port (not inheritable: processes this one starts don't keep it open). If it's taken, a listener
	/// left over by TABMP (an old game or launcher process, or a socket this process inherited) is closed and the port
	/// bound again (<see cref="PortFree"/>); another program's listener is refused with its name. The previous game's
	/// tunnel connections leave the port in TIME_WAIT for a minute or two: then it is bound again with SO_REUSEADDR
	/// (TIME_WAIT sockets can't accept connections).
	/// </summary>
	internal static TcpListener Bind(int port)
	{
		TcpListener first = new TcpListener(IPAddress.Any, port);
		try
		{
			first.Start();
			PortFree.NoInherit(first.Server);
			return first;
		}
		catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
		{
			first.Stop();
			if (PortFree.Free(port))
			{
				TcpListener again = new TcpListener(IPAddress.Any, port);
				try
				{
					again.Start();
					PortFree.NoInherit(again.Server);
					Log.Warn($"Co-op: port {port} freed from the old listener and bound again");
					return again;
				}
				catch (SocketException)
				{
					// its connections are in TIME_WAIT now: bound below
					again.Stop();
				}
			}
			if (LiveListener(port))
			{
				throw new InvalidOperationException($"port {port} is already used by another running game - close it (or host on another port)", ex);
			}
			// TIME_WAIT from the previous session (the Steam tunnel connects to 127.0.0.1:<port>): Windows allows the
			// bind with SO_REUSEADDR. The probe above made sure no live listener is there to be stolen.
			TcpListener second = new TcpListener(IPAddress.Any, port);
			second.ExclusiveAddressUse = false;
			second.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
			try
			{
				second.Start();
				PortFree.NoInherit(second.Server);
			}
			catch
			{
				second.Stop();
				throw;
			}
			Log.Warn($"Co-op: port {port} was still in TIME_WAIT from the previous game - bound it again");
			return second;
		}
	}

	/// <summary>A listener on the loopback port answers (another game is running), as opposed to TIME_WAIT sockets.</summary>
	private static bool LiveListener(int port)
	{
		try
		{
			using TcpClient probe = new TcpClient();
			IAsyncResult result = probe.BeginConnect(IPAddress.Loopback, port, null, null);
			if (!result.AsyncWaitHandle.WaitOne(400))
			{
				// No answer: a TIME_WAIT port drops the SYN, or the listener is too busy to accept. Not a working host.
				return false;
			}
			probe.EndConnect(result);
			return true;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// Host: listens on the port; each incoming connection is handshaken on its own thread and the first good one is
	/// attached. Status queries (the lobby) are answered by the handshake and closed.
	/// </summary>
	public static Peer Listen(int port)
	{
		Peer p = new Peer();
		p._listener = PeerListener.Start(port, p);
		return p;
	}

	/// <summary>Signal a reconnect to the session, which replaces the entire Peer after a loss.</summary>
	internal bool Full(string ip)
	{
		lock (_send)
		{
			if (Connected && (ip == RemoteIp || SilentMs > 5000) && !ReplaceRequested)
			{
				ReplacedBy = ip;
				ReplaceRequested = true;
			}
			// Lost is a notification the game clears, not permission to reuse this peer.
			return _everAttached || _disposed;
		}
	}

	/// <summary>A peer for a connection accepted (and handshaken) elsewhere - the 3+ player listener.</summary>
	public static Peer FromAccepted(TcpClient c)
	{
		Peer peer = new Peer();
		peer.Attach(c);
		return peer;
	}

	/// <summary>Joiner: connects in the background, retrying until it is connected or disposed.</summary>
	public static Peer Connect(string host, int port)
	{
		Peer p = new Peer();
		new Thread(() => p.ConnectLoop(host, port))
		{
			IsBackground = true,
			Name = "TABMP net connect"
		}.Start();
		return p;
	}

	private void ConnectLoop(string host, int port)
	{
		while (!_disposed)
		{
			int retryMs = 1000;
			TcpClient client = null;
			try
			{
				client = new TcpClient();
				lock (_send)
				{
					if (_disposed) return;
					// Dispose can interrupt Connect or the handshake. The worker owns the wrapper
					// until Attach atomically transfers it to the reader and writer.
					_connecting = client.Client;
				}
				client.Connect(host, port);
				if (_disposed) return;
				if (Secure.ClientHandshake(client, out string why, out bool wrongPassword))
				{
					if (Attach(client)) client = null;
					return;
				}
				if (_disposed) return;
				WrongPassword = wrongPassword;
				AuthError = why;
				Error = why;
				Log.Warn("Co-op: " + why);
				retryMs = wrongPassword ? 5000 : 2000;
			}
			catch (Exception ex) when (ex is SocketException || ex is IOException || ex is InvalidOperationException || ex is ArgumentException)
			{
				if (_disposed) return;
				Error = "connect: " + ex.Message;
			}
			finally
			{
				if (client != null)
				{
					lock (_send) _connecting = null;
					client.Close();
				}
			}
			lock (_send)
			{
				if (!_disposed) Monitor.Wait(_send, retryMs);
			}
		}
	}

	/// <summary>Takes ownership only on success. A concurrent handshake cannot replace this connection or its queue.</summary>
	internal bool Attach(TcpClient c)
	{
		c.NoDelay = true;
		NetworkStream stream = c.GetStream();
		EndPoint remote = c.Client.RemoteEndPoint;
		try
		{
			c.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, optionValue: true);
			byte[] array = new byte[12];
			BitConverter.GetBytes(1u).CopyTo(array, 0);
			BitConverter.GetBytes(10000u).CopyTo(array, 4);
			BitConverter.GetBytes(2000u).CopyTo(array, 8);
			c.Client.IOControl(IOControlCode.KeepAliveValues, array, null);
		}
		catch
		{
		}
		lock (_send)
		{
			if (_disposed || _everAttached)
			{
				return false;
			}
			Remote = remote?.ToString() ?? "?";
			RemoteIp = (remote as IPEndPoint)?.Address.ToString() ?? "?";
			AttachedAt = Environment.TickCount;
			Volatile.Write(ref _lastRx, AttachedAt);
			AuthError = null;
			WrongPassword = false;
			Error = null;
			Thread writer = new Thread(() => WriteLoop(c, stream))
			{
				IsBackground = true,
				Name = "TABMP net write"
			};
			writer.Start();
			new Thread(() => ReadLoop(c, stream))
			{
				IsBackground = true,
				Name = "TABMP net read"
			}.Start();
			_connecting = null;
			_tcp = c;
			_writer = writer;
			_everAttached = true;
			Interlocked.Increment(ref LiveConnections);
			Connected = true;
			return true;
		}
	}

	/// <summary>The read thread: reads whole frames into the queue until the connection ends.</summary>
	private void ReadLoop(TcpClient client, NetworkStream stream)
	{
		// Like the writer, wait for Attach to publish the connection before publishing any data.
		lock (_send)
		{
			if (_tcp != client || _disposed) return;
		}
		long lastInDue = 0;
		try
		{
			BinaryReader binaryReader = new BinaryReader(stream);
			while (!_disposed)
			{
				int num = binaryReader.ReadInt32();
				if (num < 1 || num > MaxFrame)
				{
					throw new IOException("bad frame length " + num);
				}
				// Wait before allocating the payload. Only this reader adds bytes, so the available
				// space can only grow while it reads, including across a multi-file start transfer.
				lock (_in)
				{
					while (!_readClosed && (_in.Count >= MaxReceivedMessages || _receivedBytes + num + 4 > MaxReceivedBytes))
					{
						_waitingBytes = num + 4;
						Monitor.Wait(_in);
					}
					if (_readClosed) return;
				}
				MsgType item = (MsgType)binaryReader.ReadByte();
				byte[] array = num == 1 ? Array.Empty<byte>() : new byte[num - 1];
				for (int offset = 0; offset < array.Length;)
				{
					int n = stream.Read(array, offset, array.Length - offset);
					if (n == 0) throw new EndOfStreamException();
					offset += n;
				}
				lock (_in)
				{
					if (_readClosed) return;
					Interlocked.Add(ref BytesReceived, num + 4);
					Interlocked.Increment(ref MessagesReceived);
					Interlocked.Add(ref TotalBytesReceived, num + 4);
					Interlocked.Increment(ref TotalMessagesReceived);
					Volatile.Write(ref _lastRx, Environment.TickCount);
					NetLog.Received(this, item, array, num + 4);
					_in.Enqueue((item, array, (LagMs > 0 || JitterMs > 0) ? LagDue(_rxRandom, ref lastInDue) : 0L));
					_receivedBytes += num + 4;
				}
			}
		}
		catch (Exception ex)
		{
			Fail(client, "connection lost: " + ex.Message);
		}
	}

	/// <summary>The next received message, if any (main thread).</summary>
	public bool TryReceive(out MsgType type, out byte[] data)
	{
		lock (_in)
		{
			if (_in.Count != 0)
			{
				// At EOF the session drains once before replacing this peer. Don't strand a
				// final goodbye (or anything ordered before it) behind simulated lag.
				long due = _in.Peek().Due;
				if (_readClosed || due == 0 || due <= _lagClock.ElapsedMilliseconds)
				{
					(type, data, _) = _in.Dequeue();
					_receivedBytes -= data.Length + 5;
					if (_waitingBytes != 0 && _receivedBytes + _waitingBytes <= MaxReceivedBytes)
					{
						_waitingBytes = 0;
						Monitor.Pulse(_in);
					}
					return true;
				}
			}
		}
		type = (MsgType)0;
		data = null;
		return false;
	}

	/// <summary>Sends a message (thread-safe). A failed send marks the connection lost.</summary>
	public void Send(MsgType type, byte[] payload)
	{
		if (!Connected)
		{
			return;
		}
		payload = payload ?? Array.Empty<byte>();
		int length = payload.Length + 5;
		TcpClient failed;
		string failure;
		lock (_send)
		{
			if (!Connected)
			{
				return;
			}
			bool split = _held.Length != 0 && _held.Length + length > HoldMax;
			bool file = type == MsgType.File && length > HoldMax;
			if (payload.Length > MaxFrame - 1)
			{
				failure = type + " exceeds the " + MaxFrame + " byte frame limit";
			}
			else if ((file ? _pendingFileBytes + length > MaxPendingFileBytes : _pendingBytes + length > MaxPendingBytes)
				|| _out.Count + (split ? 2 : 1) > MaxPendingWrites)
			{
				failure = "send queue limit exceeded";
			}
			else
			{
				NetLog.Sent(this, type, payload, length);
				if (split)
				{
					QueueHeld();
				}
				if (length <= HoldMax)
				{
					int offset = (int)_held.Length;
					if (offset == 0) ScheduleFlush();
					_held.SetLength(offset + length);
					Frame(_held.GetBuffer(), offset, type, payload);
				}
				else
				{
					byte[] bytes = new byte[length];
					Frame(bytes, 0, type, payload);
					QueueWrite(bytes);
				}
				if (file) _pendingFileBytes += length;
				else _pendingBytes += length;
				Interlocked.Add(ref BytesSent, length);
				Interlocked.Increment(ref MessagesSent);
				Interlocked.Add(ref TotalBytesSent, length);
				Interlocked.Increment(ref TotalMessagesSent);
				return;
			}
			failed = Detach("send failed: " + failure);
		}
		failed.Close();
		NetLog.SendFailed(this, type, length, failure);
	}

	/// <summary>Write the little-endian frame directly into the batch or the large message's own buffer.</summary>
	private static void Frame(byte[] bytes, int offset, MsgType type, byte[] payload)
	{
		int size = payload.Length + 1;
		bytes[offset] = (byte)size;
		bytes[offset + 1] = (byte)(size >> 8);
		bytes[offset + 2] = (byte)(size >> 16);
		bytes[offset + 3] = (byte)(size >> 24);
		bytes[offset + 4] = (byte)type;
		Buffer.BlockCopy(payload, 0, bytes, offset + 5, payload.Length);
	}

	/// <summary>Sends a message whose payload is written by <paramref name="write"/>.</summary>
	public void Send(MsgType type, Action<BinaryWriter> write)
	{
		if (!Connected) return;
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
		write(binaryWriter);
		binaryWriter.Flush();
		// A large file write normally grew the stream to exactly its final size. Framing
		// already takes a snapshot; don't make another full copy for the call to Send.
		Send(type, memoryStream.Length == memoryStream.Capacity ? memoryStream.GetBuffer() : memoryStream.ToArray());
	}

	/// <summary>
	/// Stops accepting new connections and closes the listening socket now, leaving the current connection alone. The
	/// process is closing: this frees the port before the rest of the shutdown (which may block) runs.
	/// </summary>
	public void StopListening()
	{
		_listener?.StopListening();
	}

	private void CloseInput(bool discard)
	{
		lock (_in)
		{
			_readClosed = true;
			if (discard)
			{
				_in.Clear();
				_receivedBytes = 0;
			}
			Monitor.Pulse(_in);
		}
	}

	/// <summary>Retires the attachment under _send. The caller closes its socket outside the lock.</summary>
	private TcpClient Detach(string error)
	{
		TcpClient client = _tcp;
		_tcp = null;
		_writer = null;
		_out.Clear();
		_held.SetLength(0);
		_pendingBytes = _pendingFileBytes = 0;
		lock (_heldLock)
		{
			_heldPeers.Remove(this);
		}
		Monitor.PulseAll(_send);
		Interlocked.Decrement(ref LiveConnections);
		if (!_disposed)
		{
			CloseInput(discard: false);
			Error = error;
			Lost = true;
		}
		Connected = false;
		return client;
	}

	/// <summary>The first failure wins. During orderly shutdown the writer still gets its bounded drain.</summary>
	private bool Fail(TcpClient client, string error)
	{
		lock (_send)
		{
			if (_tcp != client || _disposed)
			{
				return false;
			}
			Detach(error);
		}
		client.Close();
		return true;
	}

	/// <summary>Closes the connection on purpose; the reason shows as its error.</summary>
	public void Drop(string why)
	{
		TcpClient client;
		lock (_send)
		{
			if (_tcp == null || _disposed)
			{
				return;
			}
			client = Detach(why);
		}
		client.Close();
	}

	public void Dispose()
	{
		Thread writer;
		Socket connecting;
		lock (_send)
		{
			if (_disposed)
			{
				return;
			}
			_disposed = true;
			Connected = false;
			connecting = _connecting;
			_connecting = null;
			writer = _writer;
			CloseInput(discard: true);
			QueueHeld();
			// Drain final messages in order without waiting out simulated lag.
			Monitor.PulseAll(_send);
		}
		StopListening();
		connecting?.Close();
		if (writer != null)
		{
			writer.Join(DrainMs);
			TcpClient client;
			lock (_send)
			{
				client = Detach(null);
			}
			// Also interrupts a blocked write if the bounded drain timed out.
			client.Close();
		}
	}
}
