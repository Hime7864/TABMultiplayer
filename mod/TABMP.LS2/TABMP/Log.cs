using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace TABMP;

/// <summary>
/// The mod's log (logs\TABMP_&lt;role&gt;_&lt;engine&gt;.log). Thread-safe; each line has the time, level and thread id.
/// The previous run's log is kept as .prev.log. Every line also goes to the <see cref="Blackbox"/> first (a memory copy,
/// before the lock), so the last lines survive even when a file write or the lock never comes back; the lock covers
/// only the writes of the line itself.
/// </summary>
public static class Log
{
	private static readonly object _lock = new object();

	private static StreamWriter _w;

	public static string FilePath { get; private set; }

	/// <summary>A copy of the log for the current game (<see cref="SetCopy"/>), or null.</summary>
	private static StreamWriter _copy;

	/// <summary>The current game's copy of this log (logs\&lt;game&gt;\&lt;role&gt;\TABMP.log), or null.</summary>
	public static string CopyPath { get; private set; }

	/// <summary>
	/// 0.20.0: from now on every line is also written to <paramref name="path"/> (the current game's log folder, see
	/// TABMP.MP.GameLogs), which starts with this run's log so far (its first and last 2 MB if it is longer). Null stops
	/// the copy. The run's log is copied without the lock (other threads keep logging meanwhile); only the lines written
	/// during that copy are added under it.
	/// </summary>
	public static void SetCopy(string path)
	{
		StreamWriter old;
		lock (_lock)
		{
			old = _copy;
			_copy = null;
			CopyPath = null;
		}
		try
		{
			old?.Dispose();
		}
		catch
		{
		}
		if (path == null)
		{
			return;
		}
		StreamWriter copy = null;
		FileStream to = null;
		try
		{
			to = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
			long upto = 0L;
			if (FilePath != null && File.Exists(FilePath))
			{
				using FileStream from = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				upto = from.Length;
				if (upto <= 4194304)
				{
					CopyPart(from, to, 0L, upto);
				}
				else
				{
					CopyPart(from, to, 0L, 2097152L);
					byte[] bytes = Encoding.UTF8.GetBytes($"\r\n... ({(upto - 4194304) / 1048576} MB of this run's log left out here - the whole log is in logs\\{Path.GetFileName(FilePath)}) ...\r\n");
					to.Write(bytes, 0, bytes.Length);
					CopyPart(from, to, upto - 2097152, 2097152L);
				}
			}
			copy = new StreamWriter(to, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			copy.AutoFlush = true;
			lock (_lock)
			{
				// the lines written while the log was copied (a few at most)
				if (FilePath != null && upto > 0)
				{
					using FileStream from2 = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
					if (from2.Length > upto)
					{
						CopyPart(from2, to, upto, from2.Length - upto);
					}
				}
				_copy = copy;
				CopyPath = path;
			}
		}
		catch
		{
			try
			{
				if (copy != null)
				{
					copy.Dispose();
				}
				else
				{
					to?.Dispose();
				}
			}
			catch
			{
			}
		}
	}

	private static void CopyPart(Stream from, Stream to, long start, long count)
	{
		from.Position = start;
		byte[] array = new byte[65536];
		while (count > 0)
		{
			int num = from.Read(array, 0, (int)Math.Min(array.Length, count));
			if (num <= 0)
			{
				break;
			}
			to.Write(array, 0, num);
			count -= num;
		}
	}

	/// <summary>Opens the log file (shared for reading, so it can be viewed while the game runs).</summary>
	public static void Init(string path)
	{
		lock (_lock)
		{
			FilePath = path;
			try
			{
				if (File.Exists(path))
				{
					File.Copy(path, Path.ChangeExtension(path, ".prev.log"), overwrite: true);
				}
			}
			catch
			{
			}
			try
			{
				_w = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
				_w.AutoFlush = true;
			}
			catch
			{
				_w = null;
			}
		}
		Info("TABMP log started " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
	}

	private static void Write(string level, string msg)
	{
		DateTime now = DateTime.Now;
		int thread = Thread.CurrentThread.ManagedThreadId;
		Blackbox.Line(now, level, thread, msg);
		string value = now.ToString("HH:mm:ss.fff") + " [" + level + "] [T" + thread + "] " + msg;
		lock (_lock)
		{
			try
			{
				_w?.WriteLine(value);
			}
			catch
			{
			}
			try
			{
				_copy?.WriteLine(value);
			}
			catch
			{
			}
		}
		try
		{
			Listener?.Invoke(level, msg);
		}
		catch
		{
		}
	}

	/// <summary>Called with each line's level ("INF", "WRN", "ERR") and message, on the writing thread (e.g. the join
	/// screen's step list); null: nobody listens.</summary>
	public static Action<string, string> Listener;

	public static void Info(string msg)
	{
		Write("INF", msg);
	}

	public static void Warn(string msg)
	{
		Write("WRN", msg);
	}

	public static void Error(string msg)
	{
		Write("ERR", msg);
	}

	public static void Error(string msg, Exception e)
	{
		Write("ERR", msg + ": " + e);
	}

	/// <summary>Only written with --verbose.</summary>
	public static void Debug(string msg)
	{
		if (Config.Current != null && Config.Current.Verbose)
		{
			Write("DBG", msg);
		}
	}
}
