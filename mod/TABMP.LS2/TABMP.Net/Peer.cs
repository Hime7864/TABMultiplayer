using System;
using System.Collections.Concurrent;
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

	private TcpListener _listener;

	private TcpClient _tcp;

	private NetworkStream _stream;

	private readonly object _send = new object();

	/// <summary>Received messages for the main thread, each with when it may be taken (lag clock ms; 0 without simulated lag).</summary>
	private readonly ConcurrentQueue<(MsgType, byte[], long)> _in = new ConcurrentQueue<(MsgType, byte[], long)>();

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

	/// <summary>Simulated lag: writes waiting for their time, the thread writing them, and the latest due times each way.</summary>
	private readonly ConcurrentQueue<(byte[], long)> _lagOut = new ConcurrentQueue<(byte[], long)>();

	private long _lastInDue, _lastOutDue;

	private readonly Random _rxRandom = new Random(Environment.TickCount * 31 + 1);

	private readonly Random _txRandom = new Random(Environment.TickCount * 17 + 2);

	/// <summary>When a message sent or received now is due, after the simulated lag, never before the previous one.</summary>
	private static long LagDue(Random r, ref long last)
	{
		long due = _lagClock.ElapsedMilliseconds + LagMs + ((JitterMs > 0) ? r.Next(JitterMs + 1) : 0);
		if (due < last)
		{
			due = last;
		}
		last = due;
		return due;
	}

	/// <summary>Writes bytes to the connection (under <see cref="_send"/>), or with simulated lag queues a copy for the lag writer.</summary>
	private void WriteRaw(byte[] buf, int len)
	{
		if (LagMs > 0 || JitterMs > 0)
		{
			byte[] copy = new byte[len];
			Buffer.BlockCopy(buf, 0, copy, 0, len);
			_lagOut.Enqueue((copy, LagDue(_txRandom, ref _lastOutDue)));
			return;
		}
		_stream.Write(buf, 0, len);
	}

	/// <summary>Simulated lag: writes the queued bytes when they are due, in order.</summary>
	private void LagWriter()
	{
		while (!_disposed && Connected)
		{
			if (_lagOut.TryPeek(out var next) && next.Item2 <= _lagClock.ElapsedMilliseconds)
			{
				_lagOut.TryDequeue(out next);
				try
				{
					_stream.Write(next.Item1, 0, next.Item1.Length);
				}
				catch (Exception ex)
				{
					Error = "send failed: " + ex.Message;
					if (Connected)
					{
						Lost = true;
					}
					Connected = false;
				}
				continue;
			}
			Thread.Sleep(1);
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

	private volatile string _dropWhy;

	/// <summary>
	/// Sends go out at the tick rate, not the frame rate: every message is held and the held messages of all peers are
	/// written together, one TCP write per peer (one packet on the Steam tunnel), when a tick has run
	/// (<see cref="FlushAll"/>, so a tick's commands leave at once: 30 writes a second per peer whatever the frame rate),
	/// or by the send clock when no tick has run for <see cref="IdleFlushMs"/> (paused, menus, waiting for a player).
	/// Ticks start on frames, so two of them are up to a frame more than 33 ms apart: the clock waits two tick lengths so
	/// it never writes between two running ticks. A message over <see cref="HoldMax"/> (a start state file) is written
	/// at once, after what is held, so the order never changes.
	/// </summary>
	public const double IdleFlushMs = 2000.0 / 30.0;

	private const int HoldMax = 64 * 1024;

	/// <summary>When the held messages were last written (Stopwatch ms).</summary>
	private static long _lastFlush;

	private static readonly System.Diagnostics.Stopwatch _sendClock = System.Diagnostics.Stopwatch.StartNew();

	private static Thread _sendThread;

	private static readonly object _heldLock = new object();

	private static readonly List<Peer> _heldPeers = new List<Peer>();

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
			Thread.Sleep(2);
			if (_sendClock.ElapsedMilliseconds - Interlocked.Read(ref _lastFlush) >= (long)IdleFlushMs)
			{
				FlushAll();
			}
		}
	}

	/// <summary>Writes every peer's held messages now, one write each (a tick has run, or the send clock).</summary>
	public static void FlushAll()
	{
		Interlocked.Exchange(ref _lastFlush, _sendClock.ElapsedMilliseconds);
		Peer[] peers;
		lock (_heldLock)
		{
			if (_heldPeers.Count == 0)
			{
				return;
			}
			peers = _heldPeers.ToArray();
			_heldPeers.Clear();
		}
		foreach (Peer p in peers)
		{
			lock (p._send)
			{
				p.WriteHeld();
			}
		}
	}

	/// <summary>Writes the held messages (under <see cref="_send"/>). A failed write marks the connection lost.</summary>
	private void WriteHeld()
	{
		if (_held.Length == 0)
		{
			return;
		}
		int len = (int)_held.Length;
		try
		{
			if (Connected)
			{
				WriteRaw(_held.GetBuffer(), len);
				Interlocked.Increment(ref TotalWrites);
			}
		}
		catch (Exception ex)
		{
			NetLog.SendFailed(this, (MsgType)0, len, ex.Message);
			Error = "send failed: " + ex.Message;
			if (Connected)
			{
				Lost = true;
			}
			Connected = false;
		}
		_held.SetLength(0);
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
		p._listener = Bind(port);
		// Tells the handshake whether the game is full - and flags a reconnect of the same player (or one replacing a silent connection).
		Secure.Full = delegate(string ip)
		{
			if (!p.Connected)
			{
				return false;
			}
			if ((ip == p.RemoteIp || p.SilentMs > 5000) && !p.ReplaceRequested)
			{
				p.ReplacedBy = ip;
				p.ReplaceRequested = true;
			}
			return true;
		};
		Thread thread = new Thread((ThreadStart)delegate
		{
			while (!p._disposed)
			{
				TcpClient c;
				try
				{
					c = p._listener.AcceptTcpClient();
				}
				catch (Exception ex)
				{
					if (p._disposed)
					{
						break;
					}
					// The listener itself is gone: nothing more to accept.
					if (ex is ObjectDisposedException || ex is InvalidOperationException)
					{
						if (!p.Connected)
						{
							p.Error = "listen: " + ex.Message;
						}
						break;
					}
					// A transient failure (e.g. a connection reset before it was accepted) must not stop accepting.
					Log.Warn("Co-op: accept failed: " + ex.Message);
					Thread.Sleep(100);
					continue;
				}
				Thread thread2 = new Thread((ThreadStart)delegate
				{
					if (Secure.ServerHandshake(c, out var why))
					{
						lock (p._send)
						{
							if (p.Connected || p._disposed)
							{
								c.Close();
							}
							else
							{
								p.Attach(c);
							}
							return;
						}
					}
					Secure.LogRefused(why);
					try
					{
						c.Close();
					}
					catch
					{
					}
				});
				thread2.IsBackground = true;
				thread2.Name = "TABMP net handshake";
				thread2.Start();
			}
		});
		thread.IsBackground = true;
		thread.Name = "TABMP net accept";
		thread.Start();
		return p;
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
		Thread thread = new Thread((ThreadStart)delegate
		{
			while (!p._disposed && !p.Connected)
			{
				try
				{
					TcpClient tcpClient = new TcpClient();
					tcpClient.Connect(host, port);
					if (Secure.ClientHandshake(tcpClient, out var why, out var wrongPassword))
					{
						p.AuthError = null;
						p.WrongPassword = false;
						p.Attach(tcpClient);
						break;
					}
					try
					{
						tcpClient.Close();
					}
					catch
					{
					}
					p.AuthError = why;
					p.WrongPassword = wrongPassword;
					p.Error = why;
					Log.Warn("Co-op: " + why);
					Thread.Sleep(wrongPassword ? 5000 : 2000);
				}
				catch (Exception ex)
				{
					p.Error = "connect: " + ex.Message;
					Thread.Sleep(1000);
				}
			}
		});
		thread.IsBackground = true;
		thread.Name = "TABMP net connect";
		thread.Start();
		return p;
	}

	/// <summary>Takes a handshaken connection into use: no Nagle delay, TCP keep-alive (10 s idle, 2 s interval), and starts the read thread.</summary>
	private void Attach(TcpClient c)
	{
		c.NoDelay = true;
		_tcp = c;
		_stream = c.GetStream();
		Remote = c.Client.RemoteEndPoint?.ToString() ?? "?";
		try
		{
			RemoteIp = ((IPEndPoint)c.Client.RemoteEndPoint).Address.ToString();
		}
		catch
		{
			RemoteIp = "?";
		}
		AttachedAt = Environment.TickCount;
		Volatile.Write(ref _lastRx, AttachedAt);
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
		Error = null;
		Connected = true;
		Interlocked.Increment(ref LiveConnections);
		if (LagMs > 0 || JitterMs > 0)
		{
			new Thread(LagWriter)
			{
				IsBackground = true,
				Name = "TABMP net lag writer"
			}.Start();
		}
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
		}
		Thread thread = new Thread(ReadLoop);
		thread.IsBackground = true;
		thread.Name = "TABMP net read";
		thread.Start();
	}

	/// <summary>The read thread: reads whole frames into the queue until the connection ends.</summary>
	private void ReadLoop()
	{
		try
		{
			BinaryReader binaryReader = new BinaryReader(_stream);
			while (!_disposed)
			{
				int num = binaryReader.ReadInt32();
				if (num < 1 || num > MaxFrame)
				{
					throw new IOException("bad frame length " + num);
				}
				MsgType item = (MsgType)binaryReader.ReadByte();
				byte[] array = binaryReader.ReadBytes(num - 1);
				if (array.Length != num - 1)
				{
					throw new EndOfStreamException();
				}
				Interlocked.Add(ref BytesReceived, num + 4);
				Interlocked.Increment(ref MessagesReceived);
				Interlocked.Add(ref TotalBytesReceived, num + 4);
				Interlocked.Increment(ref TotalMessagesReceived);
				Volatile.Write(ref _lastRx, Environment.TickCount);
				NetLog.Received(this, item, array, num + 4);
				_in.Enqueue((item, array, (LagMs > 0 || JitterMs > 0) ? LagDue(_rxRandom, ref _lastInDue) : 0L));
			}
		}
		catch (Exception ex)
		{
			if (!_disposed)
			{
				Error = _dropWhy ?? ("connection lost: " + ex.Message);
			}
		}
		finally
		{
			if (Connected)
			{
				Lost = true;
			}
			Connected = false;
			Interlocked.Decrement(ref LiveConnections);
		}
	}

	/// <summary>The next received message, if any (main thread).</summary>
	public bool TryReceive(out MsgType type, out byte[] data)
	{
		// simulated lag: a message waits until it is due (the ones after it wait behind it)
		if (_in.TryPeek(out var head) && (head.Item3 == 0L || head.Item3 <= _lagClock.ElapsedMilliseconds) && _in.TryDequeue(out var result))
		{
			(type, data, _) = result;
			return true;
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
		payload = payload ?? new byte[0];
		// The other side drops the connection on a frame over its cap: don't send one.
		if (payload.Length > MaxFrame - 1)
		{
			Log.Error("Co-op: not sending " + type + ": " + payload.Length + " bytes is over the " + MaxFrame + " byte frame limit");
			return;
		}
		byte[] array = new byte[5 + payload.Length];
		BitConverter.GetBytes(payload.Length + 1).CopyTo(array, 0);
		array[4] = (byte)type;
		Buffer.BlockCopy(payload, 0, array, 5, payload.Length);
		// logged before the write, so an answer can't appear before it
		NetLog.Sent(this, type, payload, array.Length);
		try
		{
			lock (_send)
			{
				if (array.Length <= HoldMax)
				{
					if (_held.Length == 0)
					{
						lock (_heldLock)
						{
							_heldPeers.Add(this);
						}
					}
					_held.Write(array, 0, array.Length);
				}
				else
				{
					WriteHeld();
					WriteRaw(array, array.Length);
					Interlocked.Increment(ref TotalWrites);
				}
			}
			Interlocked.Add(ref BytesSent, array.Length);
			Interlocked.Increment(ref MessagesSent);
			Interlocked.Add(ref TotalBytesSent, array.Length);
			Interlocked.Increment(ref TotalMessagesSent);
		}
		catch (Exception ex)
		{
			NetLog.SendFailed(this, type, array.Length, ex.Message);
			Error = "send failed: " + ex.Message;
			if (Connected)
			{
				Lost = true;
			}
			Connected = false;
		}
	}

	/// <summary>Sends a message whose payload is written by <paramref name="write"/>.</summary>
	public void Send(MsgType type, Action<BinaryWriter> write)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
		write(binaryWriter);
		binaryWriter.Flush();
		Send(type, memoryStream.ToArray());
	}

	/// <summary>
	/// Stops accepting new connections and closes the listening socket now, leaving the current connection alone. The
	/// process is closing: this frees the port before the rest of the shutdown (which may block) runs.
	/// </summary>
	public void StopListening()
	{
		try
		{
			_listener?.Stop();
		}
		catch
		{
		}
		_listener = null;
	}

	/// <summary>Closes the connection on purpose; the reason shows as its error.</summary>
	public void Drop(string why)
	{
		lock (_send)
		{
			WriteHeld();
		}
		_dropWhy = why;
		try
		{
			_stream?.Dispose();
		}
		catch
		{
		}
		try
		{
			_tcp?.Close();
		}
		catch
		{
		}
	}

	public void Dispose()
	{
		if (_stream != null)
		{
			lock (_send)
			{
				WriteHeld();
			}
		}
		_disposed = true;
		try
		{
			_listener?.Stop();
		}
		catch
		{
		}
		try
		{
			_stream?.Dispose();
		}
		catch
		{
		}
		try
		{
			_tcp?.Close();
		}
		catch
		{
		}
		Connected = false;
	}
}
