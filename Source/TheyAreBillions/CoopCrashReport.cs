using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// This is installed before graphics, Steam and the game workers start. No frame
// polling, dependencies on a live renderer or network access on the crash path.
internal static class CoopCrashReport
{
	// DbgHelp's structures use four-byte packing even in 64-bit processes.
	[StructLayout(LayoutKind.Sequential, Pack = 4)]
	private struct ExceptionInfo
	{
		internal uint ThreadId;
		internal IntPtr Pointers;
		internal int ClientPointers;
	}

	private delegate int ExceptionFilter(IntPtr pointers);
	[DllImport("kernel32.dll")] private static extern IntPtr SetUnhandledExceptionFilter(ExceptionFilter filter);
	[DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
	[DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
	[DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
	[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	[DllImport("dbghelp.dll", SetLastError = true)]
	private static extern unsafe bool MiniDumpWriteDump(IntPtr process, uint processId, SafeFileHandle file,
		uint type, ExceptionInfo* exception, IntPtr userStreams, IntPtr callback);

	private static readonly ExceptionFilter nativeFilter = NativeFailure;
	private static ExceptionFilter previousFilter;
	private static readonly ManualResetEvent requested = new(false), finished = new(false);
	private static readonly Thread writer = new(WriteOnce) { IsBackground = true, Name = "TAB crash writer" };
	private static int claimed;
	private static ExceptionInfo fault;
	private static Exception error;
	private static string stage, profile;

	internal static void Install()
	{
		profile = Environment.GetEnvironmentVariable("TAB_PROFILE_DIRECTORY") ??
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "My Games", "They Are Billions");
		writer.Start();
		AppDomain.CurrentDomain.UnhandledException += Unhandled;
		var previous = SetUnhandledExceptionFilter(nativeFilter);
		if (previous != IntPtr.Zero) previousFilter = Marshal.GetDelegateForFunctionPointer<ExceptionFilter>(previous);
	}

	[HandleProcessCorruptedStateExceptions, SecurityCritical]
	private static void Unhandled(object sender, UnhandledExceptionEventArgs args)
	{
		if (args.IsTerminating) Capture(args.ExceptionObject as Exception, "Unhandled exception");
	}

	private static int NativeFailure(IntPtr pointers)
	{
		// CLR exceptions can cross this filter before AppDomain.UnhandledException.
		// Give the CLR the first chance to supply the actual managed exception
		// instead of claiming the report with only the generic 0xE0434352 code.
		const uint ClrException = 0xE0434352;
		if ((uint)Marshal.ReadInt32(Marshal.ReadIntPtr(pointers)) == ClrException)
		{
			int disposition = previousFilter?.Invoke(pointers) ?? 0;
			if (disposition != -1 && Volatile.Read(ref claimed) == 0)
				Capture(null, "CLR exception", pointers);
			return disposition;
		}
		Capture(null, "Native exception", pointers);
		return previousFilter?.Invoke(pointers) ?? 0;
	}

	internal static void Capture(Exception exception, string phase) =>
		Capture(exception, phase, Marshal.GetExceptionPointers());

	private static void Capture(Exception exception, string phase, IntPtr pointers)
	{
		if (Thread.CurrentThread == writer) return;
		if (Interlocked.CompareExchange(ref claimed, 1, 0) == 0)
		{
			fault = new ExceptionInfo { ThreadId = GetCurrentThreadId(), Pointers = pointers };
			error = exception;
			stage = phase;
			requested.Set();
		}
		// Keep the faulting thread and EXCEPTION_POINTERS alive until DbgHelp
		// finishes. A blocked loader must not trap the game indefinitely.
		finished.WaitOne(15000);
	}

	private static void WriteOnce()
	{
		requested.WaitOne();
		try
		{
			var time = DateTime.UtcNow;
			uint pid = GetCurrentProcessId();
			string directory;
			try { directory = Directory.CreateDirectory(Path.Combine(profile, "Crashes")).FullName; }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "They Are Billions Co-op", "Crashes")).FullName;
			}
			string stem = Path.Combine(directory, $"TAB-{time:yyyyMMdd-HHmmss-fff}-p{pid}-t{fault.ThreadId}");
			string dump = WriteDump(stem, pid);
			using var report = new StreamWriter(new FileStream(stem + ".txt", FileMode.CreateNew, FileAccess.Write, FileShare.Read), Encoding.UTF8);
			report.WriteLine($"They Are Billions Co-op | {time:O} | {stage}");
			report.WriteLine($"Build: {typeof(CoopCrashReport).Module.ModuleVersionId:N} | CLR {Environment.Version} | {Environment.OSVersion}");
			report.WriteLine($"PID: {pid} | Faulting thread: {fault.ThreadId} | Dump: {dump}");
			if (fault.Pointers != IntPtr.Zero)
				report.WriteLine($"Exception code: 0x{Marshal.ReadInt32(Marshal.ReadIntPtr(fault.Pointers)):X8}");
			report.Flush();
			if (error != null)
			{
				report.WriteLine(error);
				// Release installs don't ship PDBs. These offsets resolve against
				// the archived symbols even when the game only has method names.
				for (var e = error; e != null; e = e.InnerException)
				{
					var trace = new StackTrace(e, false);
					for (int i = 0; i < trace.FrameCount; i++)
					{
						var frame = trace.GetFrame(i);
						var method = frame.GetMethod();
						if (method?.DeclaringType != null)
							report.WriteLine($"  {method.DeclaringType.FullName}.{method.Name} IL={frame.GetILOffset():X4} native={frame.GetNativeOffset():X}");
					}
				}
			}
			report.Flush();
			ZXCoop.WriteCrashContext(report);
			// ZXLog.txt is replaced at the next launch. Don't acquire the game's
			// logging lock, which may belong to the faulting thread.
			string log = Path.Combine(profile, "ZXLog.txt");
			if (File.Exists(log))
			{
				using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				var tail = new byte[Math.Min(16384L, stream.Length)];
				stream.Seek(-tail.Length, SeekOrigin.End);
				report.WriteLine("\nLast 16 KiB of ZXLog.txt:");
				report.Write(Encoding.UTF8.GetString(tail, 0, stream.Read(tail, 0, tail.Length)));
			}
		}
		catch (Exception ex)
		{
			// Last-chance boundary: never replace the original fault with a
			// secondary exception from a damaged runtime or unavailable disk.
			Debug.WriteLine(ex);
		}
		finally { finished.Set(); }
	}

	private static unsafe string WriteDump(string stem, uint pid)
	{
		const uint WithUnloadedModules = 0x20, WithThreadInfo = 0x1000;
		var info = fault;
		string final = stem + ".dmp", temporary = final + ".part";
		try
		{
			using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			{
				// Normal stack/module dump, not full process memory or heap data.
				if (!MiniDumpWriteDump(GetCurrentProcess(), pid, file.SafeFileHandle, WithUnloadedModules | WithThreadInfo,
					info.Pointers == IntPtr.Zero ? null : &info, IntPtr.Zero, IntPtr.Zero))
					throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
			}
			File.Move(temporary, final);
			return Path.GetFileName(final);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
		{
			try { File.Delete(temporary); }
			catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
			return "Unavailable: " + ex.Message;
		}
	}
}
