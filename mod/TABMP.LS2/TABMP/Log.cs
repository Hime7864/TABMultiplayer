using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace TABMP;

/// <summary>
/// The mod's log (logs\TABMP_&lt;role&gt;_&lt;engine&gt;.log). Thread-safe; each line has the time, level and thread id.
/// The previous run's log is kept as .prev.log.
/// </summary>
public static class Log
{
	private static readonly object _lock = new object();

	private static StreamWriter _w;

	/// <summary>The last few messages, shown by the diagnostics when something goes wrong.</summary>
	private static readonly LinkedList<string> _tail = new LinkedList<string>();

	public static string FilePath { get; private set; }

	/// <summary>A copy of the log for the current game (<see cref="SetCopy"/>), or null.</summary>
	private static StreamWriter _copy;

	/// <summary>The current game's copy of this log (logs\&lt;game&gt;\&lt;role&gt;\TABMP.log), or null.</summary>
	public static string CopyPath { get; private set; }

	/// <summary>
	/// 0.20.0: from now on every line is also written to <paramref name="path"/> (the current game's log folder, see
	/// TABMP.MP.GameLogs), which starts with this run's log so far (its first and last 2 MB if it is longer). Null stops
	/// the copy.
	/// </summary>
	public static void SetCopy(string path)
	{
		lock (_lock)
		{
			try
			{
				_copy?.Dispose();
			}
			catch
			{
			}
			_copy = null;
			CopyPath = null;
			if (path == null)
			{
				return;
			}
			try
			{
				using (FileStream fileStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
				{
					if (FilePath != null && File.Exists(FilePath))
					{
						using FileStream fileStream2 = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
						long length = fileStream2.Length;
						if (length <= 4194304)
						{
							fileStream2.CopyTo(fileStream);
						}
						else
						{
							CopyPart(fileStream2, fileStream, 0L, 2097152L);
							byte[] bytes = Encoding.UTF8.GetBytes($"\r\n... ({(length - 4194304) / 1048576} MB of this run's log left out here - the whole log is in logs\\{Path.GetFileName(FilePath)}) ...\r\n");
							fileStream.Write(bytes, 0, bytes.Length);
							CopyPart(fileStream2, fileStream, length - 2097152, 2097152L);
						}
					}
				}
				_copy = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
				_copy.AutoFlush = true;
				CopyPath = path;
			}
			catch
			{
				_copy = null;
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
		string value = DateTime.Now.ToString("HH:mm:ss.fff") + " [" + level + "] [T" + Thread.CurrentThread.ManagedThreadId + "] " + msg;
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
			_tail.AddLast(msg);
			while (_tail.Count > 8)
			{
				_tail.RemoveFirst();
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

	/// <summary>The last 8 messages.</summary>
	public static string[] Tail()
	{
		lock (_lock)
		{
			string[] array = new string[_tail.Count];
			_tail.CopyTo(array, 0);
			return array;
		}
	}
}
