using System;
using System.Runtime.InteropServices;

namespace TABMP.Sim;

/// <summary>
/// 0.19.8: tells whether native memory can be read, without reading it (VirtualQuery).
/// <para>Some physics bodies keep the handle of a native body that no longer exists (Raven x8 on most maps). On Windows,
/// reading one throws an AccessViolationException that <see cref="PhysicsRebuild"/> catches. Under Wine/Proton the
/// fault never reaches the .NET catch: the whole frame is abandoned silently, the rebuild at tick 0 starts again the next
/// frame and faults again, and the game never gets past tick 0 (unpausing does nothing). So the rebuild now checks the
/// memory first and never touches a body whose memory isn't there.</para>
/// </summary>
internal static class NativeMem
{
	[StructLayout(LayoutKind.Sequential)]
	private struct MemoryBasicInformation
	{
		public IntPtr BaseAddress;

		public IntPtr AllocationBase;

		public uint AllocationProtect;

		public UIntPtr RegionSize;

		public uint State;

		public uint Protect;

		public uint Type;
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern UIntPtr VirtualQuery(IntPtr address, out MemoryBasicInformation info, UIntPtr length);

	private const uint MemCommit = 0x1000;

	/// <summary>PAGE_READONLY, READWRITE, WRITECOPY, EXECUTE_READ, EXECUTE_READWRITE, EXECUTE_WRITECOPY.</summary>
	private const uint Readable = 0x02 | 0x04 | 0x08 | 0x20 | 0x40 | 0x80;

	/// <summary>PAGE_NOACCESS, PAGE_GUARD.</summary>
	private const uint Blocked = 0x01 | 0x100;

	/// <summary>The last readable region seen (most bodies share a few heap regions, so most checks need no system call).</summary>
	[ThreadStatic]
	private static ulong _okFrom;

	[ThreadStatic]
	private static ulong _okTo;

	/// <summary>True if every byte of [p, p + length) is committed, readable memory. Never reads it.</summary>
	public static bool CanRead(IntPtr p, int length)
	{
		if (p == IntPtr.Zero || length <= 0)
		{
			return false;
		}
		ulong from = (ulong)p.ToInt64();
		ulong to = from + (ulong)length;
		if (to < from)
		{
			return false;
		}
		ulong at = from;
		while (at < to)
		{
			if (at >= _okFrom && at < _okTo)
			{
				at = _okTo;
				continue;
			}
			try
			{
				if (VirtualQuery(new IntPtr((long)at), out var info, (UIntPtr)(ulong)Marshal.SizeOf(typeof(MemoryBasicInformation))) == UIntPtr.Zero)
				{
					return false;
				}
				if (info.State != MemCommit || (info.Protect & Blocked) != 0 || (info.Protect & Readable) == 0)
				{
					return false;
				}
				ulong b = (ulong)info.BaseAddress.ToInt64();
				ulong e = b + info.RegionSize.ToUInt64();
				if (e <= at)
				{
					return false;
				}
				_okFrom = b;
				_okTo = e;
				at = e;
			}
			catch
			{
				return false;
			}
		}
		return true;
	}

	/// <summary>Forgets the cached region (call before a pass: memory may have been freed since).</summary>
	public static void Reset()
	{
		_okFrom = 0;
		_okTo = 0;
	}
}
