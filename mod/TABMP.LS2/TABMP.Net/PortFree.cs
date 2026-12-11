using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace TABMP.Net;

/// <summary>
/// Frees the game port when something still listens on it. Before 0.24.8 the game started the next launcher with
/// handle inheritance, so the new launcher (and the next game in it) inherited the old game's listening socket and
/// kept the port open after the game had closed; a game that hangs while exiting holds it too.
/// <list type="bullet">
/// <item>Another TABMP launcher or They Are Billions process listening on the port is killed.</item>
/// <item>A socket on the port inherited by this very process is closed.</item>
/// <item>Any other program is left alone (the caller reports it).</item>
/// </list>
/// The listener itself is made non-inheritable (<see cref="NoInherit"/>).
/// </summary>
internal static class PortFree
{
	private const int AF_INET = 2;

	private const int TCP_TABLE_OWNER_PID_LISTENER = 3;

	[DllImport("iphlpapi.dll", SetLastError = true)]
	private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int ipVersion, int tableClass, uint reserved);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GetHandleInformation(IntPtr handle, out uint flags);

	[DllImport("ntdll.dll")]
	private static extern int NtQueryObject(IntPtr handle, int infoClass, IntPtr info, int length, out int returned);

	[DllImport("ws2_32.dll", SetLastError = true)]
	private static extern int getsockname(IntPtr s, byte[] name, ref int nameLength);

	[DllImport("ws2_32.dll", SetLastError = true)]
	private static extern int closesocket(IntPtr s);

	/// <summary>The socket's handle isn't passed on to processes this one starts.</summary>
	public static void NoInherit(Socket s)
	{
		try
		{
			SetHandleInformation(s.Handle, 1u, 0u);
		}
		catch
		{
		}
	}

	/// <summary>The processes with an IPv4 TCP listener on <paramref name="port"/>.</summary>
	public static List<int> ListenerPids(int port)
	{
		List<int> pids = new List<int>();
		int size = 0;
		GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0u);
		for (int attempt = 0; attempt < 3 && size > 0; attempt++)
		{
			IntPtr buf = Marshal.AllocHGlobal(size);
			try
			{
				uint err = GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0u);
				if (err == 122u)
				{
					// ERROR_INSUFFICIENT_BUFFER: the table grew, size has the new length
					continue;
				}
				if (err != 0)
				{
					return pids;
				}
				int n = Marshal.ReadInt32(buf);
				// MIB_TCPROW_OWNER_PID: state, local address, local port, remote address, remote port, owning pid (6 DWORDs)
				for (int i = 0; i < n; i++)
				{
					IntPtr row = buf + 4 + i * 24;
					int p = Marshal.ReadInt32(row, 8);
					int local = ((p & 0xFF) << 8) | ((p >> 8) & 0xFF);
					int pid = Marshal.ReadInt32(row, 20);
					if (local == port && !pids.Contains(pid))
					{
						pids.Add(pid);
					}
				}
				return pids;
			}
			finally
			{
				Marshal.FreeHGlobal(buf);
			}
		}
		return pids;
	}

	/// <summary>A process of ours: a TABMP launcher (any name it had) or They Are Billions.</summary>
	private static bool IsOurs(Process p)
	{
		string name = p.ProcessName;
		return name.Equals(System.IO.Path.GetFileNameWithoutExtension(TABMP.ModInfo.LauncherExe), StringComparison.OrdinalIgnoreCase)
			|| name.Equals(System.IO.Path.GetFileNameWithoutExtension(TABMP.ModInfo.OldLauncherExe), StringComparison.OrdinalIgnoreCase)
			|| name.StartsWith("TheyAreBillions", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Frees <paramref name="port"/> from listeners left over by TABMP: kills our other processes listening on it and
	/// closes sockets on it this process inherited. True if anything was freed; throws (with the program's name) when
	/// another program listens on it.
	/// </summary>
	public static bool Free(int port)
	{
		bool freed = false;
		int me = Process.GetCurrentProcess().Id;
		foreach (int pid in ListenerPids(port))
		{
			if (pid == me)
			{
				int closed = CloseOwnSockets(port);
				Log.Warn($"Co-op: port {port} was held by this process (a socket inherited from the previous game): {closed} closed");
				freed |= closed > 0;
				continue;
			}
			Process p;
			try
			{
				p = Process.GetProcessById(pid);
			}
			catch
			{
				// gone already
				freed = true;
				continue;
			}
			using (p)
			{
				if (!IsOurs(p))
				{
					throw new InvalidOperationException($"port {port} is used by another program ({p.ProcessName}, process {pid}) - close it or host on another port");
				}
				Log.Warn($"Co-op: port {port} is still held by an old TABMP / They Are Billions process ({p.ProcessName}, process {pid}) - closing it");
				try
				{
					p.Kill();
					p.WaitForExit(5000);
					freed = true;
				}
				catch (Exception ex)
				{
					Log.Warn($"Co-op: closing process {pid} failed: {ex.Message}");
				}
			}
		}
		return freed;
	}

	/// <summary>
	/// Closes this process's sockets bound to <paramref name="port"/> (inherited ones nobody here knows about). Only
	/// "File" handles are asked for their address, on a worker thread with a time limit: asking a synchronous pipe can
	/// block, and such a thread is left behind rather than the game.
	/// </summary>
	private static int CloseOwnSockets(int port)
	{
		int closed = 0;
		Thread worker = new Thread((ThreadStart)delegate
		{
			IntPtr info = Marshal.AllocHGlobal(1024);
			try
			{
				byte[] addr = new byte[128];
				for (long h = 4; h < 0x100000; h += 4)
				{
					IntPtr handle = new IntPtr(h);
					if (!GetHandleInformation(handle, out _) || !IsFile(handle, info))
					{
						continue;
					}
					int len = addr.Length;
					if (getsockname(handle, addr, ref len) != 0 || len < 4 || addr[0] != AF_INET || ((addr[2] << 8) | addr[3]) != port)
					{
						continue;
					}
					if (closesocket(handle) == 0)
					{
						Interlocked.Increment(ref closed);
					}
				}
			}
			catch
			{
			}
			finally
			{
				Marshal.FreeHGlobal(info);
			}
		})
		{
			IsBackground = true,
			Name = "TABMP port free"
		};
		worker.Start();
		if (!worker.Join(3000))
		{
			Log.Warn("Co-op: looking for inherited sockets took too long - given up");
		}
		return Volatile.Read(ref closed);
	}

	/// <summary>The handle's object type is "File" (sockets are; NtQueryObject's type query never blocks).</summary>
	private static bool IsFile(IntPtr handle, IntPtr info)
	{
		// ObjectTypeInformation (2): OBJECT_TYPE_INFORMATION starts with the type name (a UNICODE_STRING)
		if (NtQueryObject(handle, 2, info, 1024, out _) != 0)
		{
			return false;
		}
		int bytes = Marshal.ReadInt16(info);
		IntPtr text = Marshal.ReadIntPtr(info, IntPtr.Size);
		return bytes == 8 && text != IntPtr.Zero && Marshal.PtrToStringUni(text, 4) == "File";
	}
}
