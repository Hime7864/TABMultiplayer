using System;
using System.Runtime.InteropServices;

namespace TABMP.Game;

/// <summary>This PC's CPU for the logs: its physical cores next to the logical processors the simulation's threads follow.</summary>
public static class Hardware
{
	[StructLayout(LayoutKind.Sequential)]
	private struct Info
	{
		public UIntPtr Mask;
		public int Relationship;
		public UIntPtr A;
		public UIntPtr B;
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GetLogicalProcessorInformation(IntPtr buffer, ref uint length);

	private static int _cores;

	/// <summary>Physical cores, or the logical count when Windows won't say (1 at the least).</summary>
	public static int Cores
	{
		get
		{
			if (_cores > 0)
			{
				return _cores;
			}
			int count = Environment.ProcessorCount;
			try
			{
				uint length = 0;
				GetLogicalProcessorInformation(IntPtr.Zero, ref length);
				if (length > 0)
				{
					IntPtr buffer = Marshal.AllocHGlobal((int)length);
					try
					{
						if (GetLogicalProcessorInformation(buffer, ref length))
						{
							int stride = Marshal.SizeOf(typeof(Info));
							int physical = 0;
							for (int at = 0; at + stride <= (int)length; at += stride)
							{
								Info info = (Info)Marshal.PtrToStructure(buffer + at, typeof(Info));
								if (info.Relationship == 0)
								{
									physical++;
								}
							}
							if (physical > 0 && physical <= Environment.ProcessorCount)
							{
								count = physical;
							}
						}
					}
					finally
					{
						Marshal.FreeHGlobal(buffer);
					}
				}
			}
			catch
			{
			}
			_cores = Math.Max(1, count);
			return _cores;
		}
	}

	/// <summary>"6 cores / 12 threads" (the same number when there is no SMT), for the logs.</summary>
	public static string Text => Cores == Environment.ProcessorCount ? $"{Cores} cores" : $"{Cores} cores / {Environment.ProcessorCount} threads";
}
