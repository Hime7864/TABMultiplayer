using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace TABMP.Net;

/// <summary>
/// A host's listening socket and all handshakes it still owns. Hands successful connections to the
/// two-player host or queues them in <see cref="Accepted"/> for the party session.
/// </summary>
public sealed class PeerListener : IDisposable
{
	// Don't create an unbounded number of threads before the handshake's own concurrency limit.
	private const int MaxPending = 16;
	private readonly HashSet<TcpClient> _pending = new HashSet<TcpClient>();
	private TcpListener _l;
	private Peer _host;
	private volatile bool _stopped;

	// Secure.Full is process-wide, but a handshake belongs to the listener that accepted it.
	// In particular, an old handshake must never request replacement on a newly bound host.
	[ThreadStatic]
	private static PeerListener _handshaking;

	public readonly ConcurrentQueue<Peer> Accepted = new ConcurrentQueue<Peer>();

	public string Error;

	/// <summary>Starts a party listener. The session decides which players join.</summary>
	public static PeerListener Start(int port) => Start(port, null);

	internal static PeerListener Start(int port, Peer host)
	{
		PeerListener listener = new PeerListener { _l = Peer.Bind(port), _host = host };
		Secure.Full = Full;
		try
		{
			new Thread(listener.AcceptLoop)
			{
				IsBackground = true,
				Name = "TABMP net accept"
			}.Start();
			return listener;
		}
		catch
		{
			listener.StopListening();
			throw;
		}
	}

	private static bool Full(string ip)
	{
		PeerListener listener = _handshaking;
		if (listener == null) return false;
		lock (listener._pending)
		{
			// If the game is blocked, bound unclaimed party connections too. Up to one
			// more group of MaxPending handshakes may already be completing.
			return listener._stopped || (listener._host != null
				? listener._host.Full(ip)
				: listener.Accepted.Count >= MaxPending);
		}
	}

	private void AcceptLoop()
	{
		TcpListener listener = _l;
		while (!_stopped)
		{
			try
			{
				lock (_pending)
				{
					while (!_stopped && _pending.Count >= MaxPending) Monitor.Wait(_pending);
					if (_stopped) return;
				}
				TcpClient client = listener.AcceptTcpClient();
				lock (_pending)
				{
					if (_stopped)
					{
						client.Close();
						return;
					}
					_pending.Add(client);
					try
					{
						new Thread(() => Handshake(client))
						{
							IsBackground = true,
							Name = "TABMP net handshake"
						}.Start();
					}
					catch
					{
						_pending.Remove(client);
						client.Close();
						throw;
					}
				}
			}
			catch (Exception ex) when (_stopped || ex is SocketException || ex is InvalidOperationException)
			{
				if (_stopped) return;
				Error = "listen: " + ex.Message;
				if (ex is InvalidOperationException)
				{
					if (_host != null && !_host.Connected && !_host.Lost) _host.Error = Error;
					return;
				}
				Log.Warn("Co-op: accept failed: " + ex.Message);
				lock (_pending)
				{
					if (!_stopped) Monitor.Wait(_pending, 100);
				}
			}
		}
	}

	private void Handshake(TcpClient client)
	{
		_handshaking = this;
		try
		{
			if (_stopped) return;
			if (!Secure.ServerHandshake(client, out string why))
			{
				if (!_stopped) Secure.LogRefused(why);
				return;
			}
			// Stop and publication are mutually exclusive. Once removed, only the peer
			// (or the session after dequeue) owns this socket.
			lock (_pending)
			{
				if (_stopped) return;
				if (_host == null)
				{
					Accepted.Enqueue(Peer.FromAccepted(client));
				}
				else if (!_host.Attach(client))
				{
					return;
				}
				_pending.Remove(client);
				Monitor.Pulse(_pending);
				client = null;
			}
		}
		catch (Exception ex) when (ex is SocketException || ex is IOException || ex is InvalidOperationException)
		{
			if (!_stopped) Log.Warn("Co-op: accepting connection failed: " + ex.Message);
		}
		finally
		{
			_handshaking = null;
			if (client != null)
			{
				lock (_pending)
				{
					if (_stopped) client = null; // StopListening took ownership.
					else
					{
						_pending.Remove(client);
						Monitor.Pulse(_pending);
					}
				}
				client?.Close();
			}
		}
	}

	/// <summary>Releases the port and closes unclaimed sockets. Peers already taken by the session can still send goodbye.</summary>
	public void StopListening()
	{
		lock (_pending)
		{
			if (_stopped) return;
			_stopped = true;
			Monitor.PulseAll(_pending);
		}
		// Nobody can publish another peer or mutate _pending after the stop above.
		try
		{
			_l?.Stop();
		}
		catch (SocketException ex)
		{
			Log.Warn("Co-op: stopping listener failed: " + ex.Message);
		}
		_l = null;
		foreach (TcpClient client in _pending) client.Close();
		_pending.Clear();
		while (Accepted.TryDequeue(out Peer peer)) peer.Dispose();
	}

	public void Dispose()
	{
		StopListening();
	}
}
