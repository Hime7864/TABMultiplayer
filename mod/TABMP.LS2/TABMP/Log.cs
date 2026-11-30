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
			_tail.AddLast(msg);
			while (_tail.Count > 8)
			{
				_tail.RemoveFirst();
			}
		}
	}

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
