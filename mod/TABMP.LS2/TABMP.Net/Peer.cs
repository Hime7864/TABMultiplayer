using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace TABMP.Net;

public sealed class Peer : IDisposable
{
	public const int DefaultPort = 27077;

	private TcpListener _listener;

	private TcpClient _tcp;

	private NetworkStream _stream;

	private readonly object _send = new object();

	private readonly ConcurrentQueue<(MsgType, byte[])> _in = new ConcurrentQueue<(MsgType, byte[])>();

	private volatile bool _disposed;

	public volatile bool Connected;

	public volatile bool Lost;

	public volatile string Error;

	public int AttachedAt;

	private int _lastRx;

	public volatile bool ReplaceRequested;

	public volatile string ReplacedBy;

	public volatile string AuthError;

	public volatile bool WrongPassword;

	public long BytesSent;

	public long BytesReceived;

	public long MessagesSent;

	public long MessagesReceived;

	private volatile string _dropWhy;

	public string Remote { get; private set; } = "";


	public string RemoteIp { get; private set; } = "";


	public int SilentMs => Environment.TickCount - Volatile.Read(ref _lastRx);

	private Peer()
	{
	}

	public static Peer Listen(int port)
	{
		Peer p = new Peer();
		p._listener = new TcpListener(IPAddress.Any, port);
		p._listener.Start();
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
			try
			{
				while (!p._disposed)
				{
					TcpClient c = p._listener.AcceptTcpClient();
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
						if (why != "status")
						{
							Log.Warn("Co-op: connection refused: " + why);
						}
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
			}
			catch (Exception ex)
			{
				if (!p._disposed && !p.Connected)
				{
					p.Error = "listen: " + ex.Message;
				}
			}
		});
		thread.IsBackground = true;
		thread.Name = "TABMP net accept";
		thread.Start();
		return p;
	}

	public static Peer FromAccepted(TcpClient c)
	{
		Peer peer = new Peer();
		peer.Attach(c);
		return peer;
	}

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
		Thread thread = new Thread(ReadLoop);
		thread.IsBackground = true;
		thread.Name = "TABMP net read";
		thread.Start();
	}

	private void ReadLoop()
	{
		try
		{
			BinaryReader binaryReader = new BinaryReader(_stream);
			while (!_disposed)
			{
				int num = binaryReader.ReadInt32();
				if (num < 1 || num > 67108864)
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
				Volatile.Write(ref _lastRx, Environment.TickCount);
				_in.Enqueue((item, array));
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
		}
	}

	public bool TryReceive(out MsgType type, out byte[] data)
	{
		if (_in.TryDequeue(out var result))
		{
			(type, data) = result;
			return true;
		}
		type = (MsgType)0;
		data = null;
		return false;
	}

	public void Send(MsgType type, byte[] payload)
	{
		if (!Connected)
		{
			return;
		}
		payload = payload ?? new byte[0];
		byte[] array = new byte[5 + payload.Length];
		BitConverter.GetBytes(payload.Length + 1).CopyTo(array, 0);
		array[4] = (byte)type;
		Buffer.BlockCopy(payload, 0, array, 5, payload.Length);
		try
		{
			lock (_send)
			{
				_stream.Write(array, 0, array.Length);
			}
			Interlocked.Add(ref BytesSent, array.Length);
			Interlocked.Increment(ref MessagesSent);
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
	}

	public void Send(MsgType type, Action<BinaryWriter> write)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
		write(binaryWriter);
		binaryWriter.Flush();
		Send(type, memoryStream.ToArray());
	}

	public void Drop(string why)
	{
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
