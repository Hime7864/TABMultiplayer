using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TABMP.Net;

/// <summary>
/// The connection handshake: a challenge-response on the game password, so only players who know it get in and a
/// joiner only connects to a host that knows it too. The password itself never goes over the network.
/// <para>Host: sends "TABMP-NET1", a random 16-byte challenge and a has-password flag. Joiner: answers with the magic,
/// its own challenge and HMAC(key, "C", host challenge, joiner challenge). Host: checks it and replies 0 with
/// HMAC(key, "S", joiner challenge, host challenge), or 1 (wrong password) / 2 (full). The key is SHA-256 of the
/// password, so with no password both sides still use the same (empty) key.</para>
/// <para>The game traffic after the handshake isn't encrypted. An address that fails 5 times within a minute is
/// refused for a minute, and at most 16 handshakes run at once.</para>
/// </summary>
public static class Secure
{
	private static readonly byte[] Magic = Encoding.ASCII.GetBytes("TABMP-NET1");

	/// <summary>Sent instead of the joiner's answer by a lobby status query: the host replies with its status text.</summary>
	private static readonly byte[] StatusMagic = Encoding.ASCII.GetBytes("TABMP-STAT");

	public const int HandshakeMs = 5000;

	private static int _active;

	private static readonly Dictionary<string, (int fails, DateTime since, DateTime bannedUntil)> _ips = new Dictionary<string, (int, DateTime, DateTime)>();

	public static string Password = "";

	/// <summary>Set by the host's peer: true if the game is full for this address.</summary>
	public static Func<string, bool> Full = (string ip) => false;

	public static bool PasswordSet => !string.IsNullOrEmpty(Password);

	private static byte[] Key(string pw)
	{
		using SHA256 sHA = SHA256.Create();
		return sHA.ComputeHash(Encoding.UTF8.GetBytes("TABMP game key|" + pw));
	}

	private static byte[] Mac(string pw, string tag, byte[] a, byte[] b)
	{
		using HMACSHA256 hMACSHA = new HMACSHA256(Key(pw));
		return hMACSHA.ComputeHash(Encoding.ASCII.GetBytes(tag).Concat(a).Concat(b)
			.ToArray());
	}

	/// <summary>Constant-time comparison (doesn't leak how many bytes matched).</summary>
	private static bool Same(byte[] a, byte[] b)
	{
		if (a == null || b == null || a.Length != b.Length)
		{
			return false;
		}
		int num = 0;
		for (int i = 0; i < a.Length; i++)
		{
			num |= a[i] ^ b[i];
		}
		return num == 0;
	}

	private static byte[] Random16()
	{
		byte[] array = new byte[16];
		using RandomNumberGenerator randomNumberGenerator = RandomNumberGenerator.Create();
		randomNumberGenerator.GetBytes(array);
		return array;
	}

	private static byte[] ReadExactly(Stream s, int n)
	{
		byte[] array = new byte[n];
		int num;
		for (int i = 0; i < n; i += num)
		{
			num = s.Read(array, i, n - i);
			if (num <= 0)
			{
				throw new EndOfStreamException();
			}
		}
		return array;
	}

	private static string Ip(TcpClient c)
	{
		try
		{
			return ((IPEndPoint)c.Client.RemoteEndPoint).Address.ToString();
		}
		catch
		{
			return "?";
		}
	}

	public static bool ServerHandshake(TcpClient c, out string why)
	{
		return ServerHandshake(c, Password, out why);
	}

	/// <summary>The host's side of the handshake. False with the reason (or "status" after answering a status query).</summary>
	public static bool ServerHandshake(TcpClient c, string pw, out string why)
	{
		string text = Ip(c);
		lock (_ips)
		{
			if (_ips.TryGetValue(text, out (int, DateTime, DateTime) value) && value.Item3 > DateTime.UtcNow)
			{
				why = text + " refused (too many failed attempts)";
				return false;
			}
			if (_active >= 16)
			{
				why = text + " refused (too many connections at once)";
				return false;
			}
			_active++;
		}
		try
		{
			c.ReceiveTimeout = 5000;
			c.SendTimeout = 5000;
			c.NoDelay = true;
			NetworkStream stream = c.GetStream();
			byte[] array = Random16();
			stream.Write(Magic.Concat(array).Concat(new byte[1] { (!string.IsNullOrEmpty(pw)) ? ((byte)1) : ((byte)0) }).ToArray(), 0, Magic.Length + 17);
			byte[] array2 = ReadExactly(stream, Magic.Length);
			if (Same(array2, StatusMagic))
			{
				byte[] bytes = Encoding.UTF8.GetBytes(StatusServer.Text ?? "");
				stream.Write(BitConverter.GetBytes(bytes.Length), 0, 4);
				stream.Write(bytes, 0, bytes.Length);
				why = "status";
				return false;
			}
			byte[] source = array2.Concat(ReadExactly(stream, 48)).ToArray();
			if (!Same(source.Take(Magic.Length).ToArray(), Magic))
			{
				Fail(text);
				why = text + " isn't a TABMP player (wrong greeting)";
				return false;
			}
			byte[] array3 = source.Skip(Magic.Length).Take(16).ToArray();
			if (!Same(source.Skip(Magic.Length + 16).ToArray(), Mac(pw, "C", array, array3)))
			{
				try
				{
					stream.WriteByte(1);
				}
				catch
				{
				}
				Fail(text);
				why = text + ": wrong game password (or a different TABMP version)";
				return false;
			}
			if (Full(text))
			{
				try
				{
					stream.WriteByte(2);
				}
				catch
				{
				}
				why = text + ": the game is full";
				return false;
			}
			byte[] array4 = new byte[33];
			array4[0] = 0;
			Mac(pw, "S", array3, array).CopyTo(array4, 1);
			stream.Write(array4, 0, array4.Length);
			c.ReceiveTimeout = 0;
			c.SendTimeout = 15000;
			why = null;
			return true;
		}
		catch (Exception ex)
		{
			Fail(text);
			why = text + ": handshake failed (" + ex.Message + ")";
			return false;
		}
		finally
		{
			lock (_ips)
			{
				_active--;
			}
		}
	}

	private static readonly HashSet<string> _refusedIps = new HashSet<string>();

	private static int _refusedQuiet;

	private static readonly HashSet<string> _refusedQuietIps = new HashSet<string>();

	private static DateTime _refusedSummaryAt = DateTime.MinValue;

	/// <summary>
	/// 0.17.1: logs a refused connection without flooding the log. A wrong password or a full game (a real player) is
	/// always logged. The rest (wrong greeting, a ban for failed attempts, a failed handshake: internet port scanners,
	/// with the port open by UPnP) are logged once per address; later ones are counted and summed up every 10 minutes.
	/// </summary>
	public static void LogRefused(string why)
	{
		if (why == null || why == "status")
		{
			return;
		}
		if (why.Contains("wrong game password") || why.Contains("the game is full"))
		{
			Log.Warn("Co-op: connection refused: " + why);
			return;
		}
		int n = why.IndexOfAny(new char[2] { ' ', ':' });
		string ip = ((n > 0) ? why.Substring(0, n) : why);
		string summary = null;
		bool first;
		lock (_refusedIps)
		{
			if (_refusedIps.Count > 5000)
			{
				_refusedIps.Clear();
			}
			first = _refusedIps.Add(ip);
			if (!first)
			{
				_refusedQuiet++;
				_refusedQuietIps.Add(ip);
			}
			DateTime utcNow = DateTime.UtcNow;
			if (_refusedSummaryAt == DateTime.MinValue)
			{
				_refusedSummaryAt = utcNow;
			}
			else if (utcNow - _refusedSummaryAt >= TimeSpan.FromMinutes(10.0))
			{
				if (_refusedQuiet > 0)
				{
					summary = $"Co-op: {_refusedQuiet} more refused connection(s) from {_refusedQuietIps.Count} address(es) in the last {(int)Math.Round((utcNow - _refusedSummaryAt).TotalMinutes)} min (not TABMP players - most likely internet port scanners; harmless)";
				}
				_refusedQuiet = 0;
				_refusedQuietIps.Clear();
				_refusedSummaryAt = utcNow;
			}
		}
		if (first)
		{
			Log.Warn("Co-op: connection refused: " + why + " (more from this address are counted, not logged)");
		}
		if (summary != null)
		{
			Log.Info(summary);
		}
	}

	/// <summary>Counts a failed handshake; the 5th within a minute bans the address for a minute.</summary>
	private static void Fail(string ip)
	{
		lock (_ips)
		{
			DateTime utcNow = DateTime.UtcNow;
			_ips.TryGetValue(ip, out (int, DateTime, DateTime) value);
			if (utcNow - value.Item2 > TimeSpan.FromMinutes(1.0))
			{
				value = (0, utcNow, value.Item3);
			}
			value.Item1++;
			if (value.Item1 >= 5)
			{
				value.Item3 = utcNow.AddMinutes(1.0);
				value.Item1 = 0;
				value.Item2 = utcNow;
			}
			_ips[ip] = value;
			// Port scanners come from ever new addresses: forget the ones no longer banned or counting.
			if (_ips.Count > 5000)
			{
				foreach (string key in _ips.Where((KeyValuePair<string, (int fails, DateTime since, DateTime bannedUntil)> kv) => kv.Value.bannedUntil <= utcNow && utcNow - kv.Value.since > TimeSpan.FromMinutes(1.0)).Select((KeyValuePair<string, (int fails, DateTime since, DateTime bannedUntil)> kv) => kv.Key).ToList())
				{
					_ips.Remove(key);
				}
			}
		}
	}

	public static bool ClientHandshake(TcpClient c, out string why, out bool wrongPassword)
	{
		return ClientHandshake(c, Password, out why, out wrongPassword);
	}

	/// <summary>The joiner's side. Also checks the host's proof, so a fake host without the password is refused.</summary>
	public static bool ClientHandshake(TcpClient c, string pw, out string why, out bool wrongPassword)
	{
		wrongPassword = false;
		try
		{
			c.ReceiveTimeout = 5000;
			c.SendTimeout = 5000;
			c.NoDelay = true;
			NetworkStream stream = c.GetStream();
			byte[] array = ReadExactly(stream, Magic.Length + 17);
			if (!Same(array.Take(Magic.Length).ToArray(), Magic))
			{
				why = "that address isn't a TABMP host (or runs an older TABMP)";
				return false;
			}
			byte[] array2 = array.Skip(Magic.Length).Take(16).ToArray();
			bool flag = (array[Magic.Length + 16] & 1) != 0;
			byte[] array3 = Random16();
			stream.Write(Magic.Concat(array3).Concat(Mac(pw, "C", array2, array3)).ToArray(), 0, Magic.Length + 48);
			switch (stream.ReadByte())
			{
			case 2:
				why = "the host's game is full";
				return false;
			default:
				wrongPassword = true;
				why = ((!flag) ? ((!string.IsNullOrEmpty(pw)) ? "the host has no game password - clear the password field" : "the host refused the connection (different TABMP version?)") : ((!string.IsNullOrEmpty(pw)) ? "the host refused the game password" : "the host needs a game password"));
				return false;
			case 0:
				if (!Same(ReadExactly(stream, 32), Mac(pw, "S", array3, array2)))
				{
					why = "the host couldn't prove it knows the game password - not connecting";
					return false;
				}
				c.ReceiveTimeout = 0;
				c.SendTimeout = 15000;
				why = null;
				return true;
			}
		}
		catch (Exception ex)
		{
			// The Steam tunnel accepts the TCP connection even when the host's game isn't listening; the read then times
			// out after 5 s. Say so, instead of a bare "handshake failed".
			why = TimedOut(ex)
				? "the host's game didn't answer (its port may be in use by another game, or it isn't in a game yet)"
				: "handshake failed: " + ex.Message;
			return false;
		}
	}

	/// <summary>The exception (or an inner one) is a socket timeout.</summary>
	private static bool TimedOut(Exception e)
	{
		for (Exception x = e; x != null; x = x.InnerException)
		{
			if (x is SocketException s && s.SocketErrorCode == SocketError.TimedOut)
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>Asks a host for its lobby status text (no password needed).</summary>
	public static string QueryStatus(string host, int port, int timeoutMs, out string error)
	{
		error = null;
		try
		{
			using TcpClient tcpClient = new TcpClient();
			IAsyncResult asyncResult = tcpClient.BeginConnect(host, port, null, null);
			if (!asyncResult.AsyncWaitHandle.WaitOne(timeoutMs))
			{
				error = "no answer (is the host's game running? is its port open?)";
				return null;
			}
			tcpClient.EndConnect(asyncResult);
			tcpClient.ReceiveTimeout = timeoutMs;
			tcpClient.SendTimeout = timeoutMs;
			NetworkStream stream = tcpClient.GetStream();
			if (!Same(ReadExactly(stream, Magic.Length + 17).Take(Magic.Length).ToArray(), Magic))
			{
				error = "not a TABMP host (or an older TABMP)";
				return null;
			}
			stream.Write(StatusMagic, 0, StatusMagic.Length);
			int num = BitConverter.ToInt32(ReadExactly(stream, 4), 0);
			if (num < 0 || num > 65536)
			{
				error = "a bad answer";
				return null;
			}
			return Encoding.UTF8.GetString(ReadExactly(stream, num));
		}
		catch (Exception ex)
		{
			error = (ex.InnerException ?? ex).Message;
			return null;
		}
	}

	/// <summary>Reads a string from the other player, cut to <paramref name="max"/> characters and without control characters.</summary>
	public static string Str(BinaryReader r, int max = 200)
	{
		// At most 4 bytes per character of the 4 x max kept below: a longer declared length is skipped, not allocated.
		string text = r.ReadStringBounded(16 * max) ?? "";
		if (text.Length > 4 * max)
		{
			text = text.Substring(0, 4 * max);
		}
		text = new string(text.Where((char ch) => !char.IsControl(ch)).ToArray());
		if (text.Length <= max)
		{
			return text;
		}
		return text.Substring(0, max);
	}

	/// <summary>Makes text from the other player safe as part of a file or folder name (letters, digits, - _ . only).</summary>
	public static string NamePart(string s, int max = 64)
	{
		string text = new string((s ?? "").Where((char ch) => (char.IsLetterOrDigit(ch) && ch < '\u0080') || ch == '-' || ch == '_' || ch == '.').ToArray()).Replace("..", "_");
		if (text.Length > max)
		{
			text = text.Substring(0, max);
		}
		if (!string.IsNullOrEmpty(text) && !(text == "."))
		{
			return text;
		}
		return "x";
	}
}
