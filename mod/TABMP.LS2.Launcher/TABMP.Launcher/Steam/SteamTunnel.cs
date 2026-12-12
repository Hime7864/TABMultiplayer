using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using Steamworks;

namespace TABMP.Launcher.Steam;

/// <summary>
/// Carries the mod's own co-op connection (plain TCP: handshake, lockstep, resyncs - unchanged) over Steam's relayed
/// peer-to-peer packets, so a Steam party needs no port forwarding, UPnP or public address.
/// <list type="bullet">
/// <item>Host: <see cref="StartHost"/> - each connection a party member opens through Steam becomes a TCP connection to
/// the hosting game on 127.0.0.1:port.</item>
/// <item>Member: <see cref="StartClient"/> - a TCP listener on 127.0.0.1; the joining game connects to it (it reconnects
/// there too), and each connection is carried to the host through Steam.</item>
/// </list>
/// The tunnel lives for the rest of the process (the game runs in this process after the launcher window closes).
/// </summary>
public static class SteamTunnel
{
	public static bool Running { get; internal set; }

	/// <summary>Host: bridges party members' connections to the hosting game on 127.0.0.1:<paramref name="hostPort"/>.</summary>
	public static void StartHost(int hostPort)
	{
		if (!SteamService.Available)
		{
			throw new InvalidOperationException("Steam isn't available");
		}
		SteamTunnelNative.StartHost(hostPort);
		Running = true;
	}

	/// <summary>Member: returns the local port (127.0.0.1) the joining game connects to; it reaches <paramref name="hostId"/>.</summary>
	public static int StartClient(ulong hostId)
	{
		if (!SteamService.Available)
		{
			throw new InvalidOperationException("Steam isn't available");
		}
		int port = SteamTunnelNative.StartClient(hostId);
		Running = true;
		return port;
	}
}

/// <summary>
/// The Steamworks side of <see cref="SteamTunnel"/>. Packets on P2P channel 3, reliable and in order:
/// [kind: 1 open, 2 data, 3 close][connection id: uint32][data]. The member numbers its connections; the host keys them
/// by (member, id). Every Steam networking call is made under one lock (a poll thread reads, the connections' threads send).
/// </summary>
internal static class SteamTunnelNative
{
	private const int Channel = 3;

	private const byte KOpen = 1;

	private const byte KData = 2;

	private const byte KClose = 3;

	private const int Chunk = 64 * 1024;

	private sealed class Conn
	{
		public ulong Peer;

		public uint Id;

		public TcpClient Tcp;

		public NetworkStream Stream;

		/// <summary>Data from Steam waiting to be written to the TCP side (the host's side connects first).</summary>
		public readonly BlockingCollection<byte[]> ToTcp = new BlockingCollection<byte[]>();

		public volatile bool Closed;
	}

	private static readonly object _api = new object();

	private static readonly ConcurrentDictionary<(ulong, uint), Conn> _conns = new ConcurrentDictionary<(ulong, uint), Conn>();

	private static bool _host;

	private static int _hostPort;

	private static ulong _hostId;

	private static TcpListener _local;

	private static int _nextId;

	private static Thread _poll;

	private static HashSet<ulong> _members = new HashSet<ulong>();

	private static long _sent;

	private static long _received;

	public static void Install(List<IDisposable> keep)
	{
		// runs on whichever thread pumps Steam (the launcher, then the game): accept right here
		keep.Add(Callback<P2PSessionRequest_t>.Create(delegate(P2PSessionRequest_t p)
		{
			ulong who = p.m_steamIDRemote.m_SteamID;
			if (Allowed(who))
			{
				lock (_api)
				{
					SteamNetworking.AcceptP2PSessionWithUser(new CSteamID(who));
				}
				LauncherLog.Info($"Steam tunnel: connection from {who} accepted");
			}
			else
			{
				LauncherLog.Info($"Steam tunnel: connection from {who} refused (not in the party)");
			}
		}));
	}

	private static bool Allowed(ulong who)
	{
		if (_poll == null)
		{
			return false;
		}
		if (!_host)
		{
			return who == _hostId;
		}
		lock (_members)
		{
			return _members.Contains(who);
		}
	}

	public static void StartHost(int hostPort)
	{
		if (_poll != null)
		{
			return;
		}
		_host = true;
		_hostPort = hostPort;
		lock (_api)
		{
			SteamNetworking.AllowP2PPacketRelay(true);
		}
		RefreshMembers();
		StartPoll();
		LauncherLog.Info($"Steam tunnel: hosting - party members reach the game on 127.0.0.1:{hostPort}");
	}

	public static int StartClient(ulong hostId)
	{
		if (_poll != null)
		{
			return ((IPEndPoint)_local.LocalEndpoint).Port;
		}
		_host = false;
		_hostId = hostId;
		lock (_api)
		{
			SteamNetworking.AllowP2PPacketRelay(true);
			SteamNetworking.AcceptP2PSessionWithUser(new CSteamID(hostId));
		}
		_local = new TcpListener(IPAddress.Loopback, 0);
		_local.Start();
		int port = ((IPEndPoint)_local.LocalEndpoint).Port;
		Thread accept = new Thread(AcceptLoop)
		{
			IsBackground = true,
			Name = "TABMP steam tunnel accept"
		};
		accept.Start();
		StartPoll();
		LauncherLog.Info($"Steam tunnel: joining {hostId} - the game connects to 127.0.0.1:{port}");
		return port;
	}

	/// <summary>Sets the Windows timer to 1 ms for the process (the default is 15.6 ms).</summary>
	[DllImport("winmm.dll")]
	private static extern uint timeBeginPeriod(uint ms);

	/// <summary>
	/// Starts the poll thread. Steam's P2P API has nothing to block on, so the poll sleeps 1 ms when nothing came - but at
	/// Windows' default timer a 1 ms sleep lasts up to 15.6 ms, which every packet waited for on every hop (a commit
	/// between two joining players crosses the host's tunnel and the receiver's). The timer is set to 1 ms for the rest
	/// of the process, which the tunnel lives for.
	/// </summary>
	private static void StartPoll()
	{
		timeBeginPeriod(1);
		_poll = new Thread(PollLoop)
		{
			IsBackground = true,
			Name = "TABMP steam tunnel"
		};
		_poll.Start();
	}

	/// <summary>Member: each local connection (the joining game) gets an id and is opened at the host.</summary>
	private static void AcceptLoop()
	{
		while (true)
		{
			TcpClient tcp;
			try
			{
				tcp = _local.AcceptTcpClient();
			}
			catch (Exception ex)
			{
				LauncherLog.Warn("Steam tunnel: the local listener stopped: " + ex.Message);
				return;
			}
			tcp.NoDelay = true;
			Conn c = new Conn
			{
				Peer = _hostId,
				Id = (uint)Interlocked.Increment(ref _nextId),
				Tcp = tcp,
				Stream = tcp.GetStream()
			};
			_conns[(c.Peer, c.Id)] = c;
			Send(c.Peer, KOpen, c.Id, null, 0, 0);
			StartThreads(c);
			LauncherLog.Info($"Steam tunnel: connection {c.Id} opened to the host");
		}
	}

	private static void PollLoop()
	{
		byte[] buf = new byte[Chunk + 64];
		int lastMembers = Environment.TickCount;
		while (true)
		{
			bool any = false;
			try
			{
				while (true)
				{
					uint size;
					uint got;
					CSteamID from;
					lock (_api)
					{
						if (!SteamNetworking.IsP2PPacketAvailable(out size, Channel))
						{
							break;
						}
						if (size > buf.Length)
						{
							buf = new byte[size];
						}
						if (!SteamNetworking.ReadP2PPacket(buf, size, out got, out from, Channel))
						{
							break;
						}
					}
					any = true;
					Handle(from.m_SteamID, buf, (int)got);
				}
				if (_host && Environment.TickCount - lastMembers > 2000)
				{
					lastMembers = Environment.TickCount;
					RefreshMembers();
				}
			}
			catch (Exception ex)
			{
				LauncherLog.Warn("Steam tunnel: " + ex.Message);
				Thread.Sleep(100);
			}
			if (!any)
			{
				Thread.Sleep(1);
			}
		}
	}

	/// <summary>Host: the party's members may connect; their sessions are accepted ahead (the request callback needs a pump).</summary>
	private static void RefreshMembers()
	{
		ulong lobbyId = SteamParty.LobbyId;
		if (lobbyId == 0)
		{
			return;
		}
		HashSet<ulong> set = new HashSet<ulong>();
		lock (_api)
		{
			CSteamID lobby = new CSteamID(lobbyId);
			int n = SteamMatchmaking.GetNumLobbyMembers(lobby);
			for (int i = 0; i < n; i++)
			{
				ulong m = SteamMatchmaking.GetLobbyMemberByIndex(lobby, i).m_SteamID;
				if (m != SteamService.MyId)
				{
					set.Add(m);
				}
			}
			foreach (ulong m in set)
			{
				bool fresh;
				lock (_members)
				{
					fresh = !_members.Contains(m);
				}
				if (fresh)
				{
					SteamNetworking.AcceptP2PSessionWithUser(new CSteamID(m));
				}
			}
		}
		if (set.Count == 0)
		{
			return;   // a failed read (or a lone host) keeps the last known members
		}
		lock (_members)
		{
			_members = set;
		}
	}

	private static void Handle(ulong from, byte[] buf, int len)
	{
		if (len < 5)
		{
			return;
		}
		byte kind = buf[0];
		uint id = BitConverter.ToUInt32(buf, 1);
		(ulong, uint) key = (from, id);
		switch (kind)
		{
		case KOpen:
			if (_host && Allowed(from) && !_conns.ContainsKey(key))
			{
				Conn c = new Conn
				{
					Peer = from,
					Id = id
				};
				_conns[key] = c;
				StartThreads(c);
				LauncherLog.Info($"Steam tunnel: {from} opened connection {id}");
			}
			else if (_host && !Allowed(from))
			{
				Send(from, KClose, id, null, 0, 0);
			}
			break;
		case KData:
			if (_conns.TryGetValue(key, out var d) && !d.Closed)
			{
				byte[] data = new byte[len - 5];
				Buffer.BlockCopy(buf, 5, data, 0, data.Length);
				Interlocked.Add(ref _received, data.Length);
				try
				{
					d.ToTcp.Add(data);
				}
				catch (InvalidOperationException)
				{
					// Shut completed the queue on another thread: the connection is closing
				}
			}
			break;
		case KClose:
			if (_conns.TryGetValue(key, out var x))
			{
				Shut(x, tellOther: false);
			}
			break;
		}
	}

	private static void StartThreads(Conn c)
	{
		new Thread((ThreadStart)delegate
		{
			Writer(c);
		})
		{
			IsBackground = true,
			Name = "TABMP steam tunnel write"
		}.Start();
	}

	/// <summary>Steam to TCP. On the host it first connects to the game; then it starts the TCP-to-Steam reader.</summary>
	private static void Writer(Conn c)
	{
		try
		{
			if (c.Tcp == null)
			{
				TcpClient tcp = new TcpClient
				{
					NoDelay = true
				};
				tcp.Connect(IPAddress.Loopback, _hostPort);
				c.Tcp = tcp;
				c.Stream = tcp.GetStream();
			}
			new Thread((ThreadStart)delegate
			{
				Reader(c);
			})
			{
				IsBackground = true,
				Name = "TABMP steam tunnel read"
			}.Start();
			foreach (byte[] data in c.ToTcp.GetConsumingEnumerable())
			{
				c.Stream.Write(data, 0, data.Length);
			}
		}
		catch (Exception ex)
		{
			if (!c.Closed)
			{
				LauncherLog.Info($"Steam tunnel: connection {c.Id} ({c.Peer}) ended: {ex.Message}");
			}
		}
		Shut(c, tellOther: true);
	}

	/// <summary>TCP to Steam, in chunks.</summary>
	private static void Reader(Conn c)
	{
		byte[] buf = new byte[Chunk];
		try
		{
			while (!c.Closed)
			{
				int n = c.Stream.Read(buf, 0, buf.Length);
				if (n <= 0)
				{
					break;
				}
				if (!Send(c.Peer, KData, c.Id, buf, 0, n))
				{
					LauncherLog.Warn($"Steam tunnel: sending on connection {c.Id} failed - closing it");
					break;
				}
				Interlocked.Add(ref _sent, n);
			}
		}
		catch (Exception ex)
		{
			if (!c.Closed)
			{
				LauncherLog.Info($"Steam tunnel: connection {c.Id} ({c.Peer}) closed: {ex.Message}");
			}
		}
		Shut(c, tellOther: true);
	}

	private static void Shut(Conn c, bool tellOther)
	{
		lock (c)
		{
			if (c.Closed)
			{
				return;
			}
			c.Closed = true;
		}
		_conns.TryRemove((c.Peer, c.Id), out _);
		c.ToTcp.CompleteAdding();
		try
		{
			c.Tcp?.Close();
		}
		catch
		{
		}
		if (tellOther)
		{
			Send(c.Peer, KClose, c.Id, null, 0, 0);
		}
		LauncherLog.Info($"Steam tunnel: connection {c.Id} with {c.Peer} closed (so far {Interlocked.Read(ref _sent) / 1024} KB sent, {Interlocked.Read(ref _received) / 1024} KB received)");
	}

	/// <summary>One reliable packet; retried for up to 5 s if Steam's send buffer is full.</summary>
	private static bool Send(ulong to, byte kind, uint id, byte[] data, int off, int len)
	{
		byte[] packet = new byte[5 + len];
		packet[0] = kind;
		BitConverter.GetBytes(id).CopyTo(packet, 1);
		if (len > 0)
		{
			Buffer.BlockCopy(data, off, packet, 5, len);
		}
		CSteamID dest = new CSteamID(to);
		for (int attempt = 0; attempt < 1000; attempt++)
		{
			bool ok;
			lock (_api)
			{
				ok = SteamNetworking.SendP2PPacket(dest, packet, (uint)packet.Length, EP2PSend.k_EP2PSendReliable, Channel);
			}
			if (ok)
			{
				return true;
			}
			Thread.Sleep(5);
		}
		return false;
	}
}
