using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using System.Threading;

namespace TABMP;

/// <summary>
/// The black box: logs\blackbox_&lt;role&gt;.txt, a small text file mapped into memory that always holds this run's last
/// <see cref="LogLines"/> log lines, the last <see cref="CrumbLines"/> player actions (clicks, keys, selections, HUD
/// buttons and commands, commands replayed, windows), when the main thread last ran a frame and when the watchdog last
/// ran. Writing to it is a memory copy - no lock shared with anything, no file call, no allocation - so it can't stall
/// the game. Windows keeps a mapped file's contents when the process dies, so it survives what no report written from
/// inside the process can: a freeze ended in the Task Manager, a stack overflow, a crash that skips every handler, or a
/// stall of the whole runtime. The next start of the same role turns an unclean previous run into a report
/// (logs\rpc-dump_&lt;role&gt;_&lt;time&gt;_lastrun.txt). The lines of each ring are in slot order; the number at the
/// start of a line gives their order (the reports and the launcher's log pack sort them).
/// </summary>
public static unsafe class Blackbox
{
	/// <summary>Bytes per line, "\r\n" included (longer lines are cut).</summary>
	private const int Width = 320;

	public const int LogLines = 256;

	public const int CrumbLines = 64;

	private const int LineState = 1, LineFrame = 2, LineWatch = 3, LineHang = 4, LineHelp = 5;

	private const int LogTitle = 6, LogFirst = 7;

	private const int CrumbTitle = LogFirst + LogLines, CrumbFirst = CrumbTitle + 1;

	private const int Lines = CrumbFirst + CrumbLines;

	private const long Size = (long)Lines * Width;

	private const string FramePrefix = "main thread's last frame: ";

	private const string WatchPrefix = "watchdog's last check:    ";

	private const string TimeFormat = "yyyy-MM-dd HH:mm:ss.fff";

	/// <summary>The mapped file; null: off (not opened, or it couldn't be).</summary>
	private static byte* _p;

	private static MemoryMappedFile _map;

	private static MemoryMappedViewAccessor _view;

	private static long _logSeq;

	private static long _crumbSeq;

	private static long _frameWritten;

	private static long _watchWritten;

	private static readonly object _crumbLock = new object();

	private static string _crumbKey;

	private static long _crumbKeySeq;

	private static long _crumbAt;

	private static int _repeat;

	/// <summary>What the previous run of this role left (it didn't exit cleanly), for the log; null: nothing.</summary>
	private static string _lastRun;

	public static string FilePath { get; private set; }

	/// <summary>
	/// Opens logs\blackbox_&lt;tag&gt;.txt for this run (before the log, so every line goes into it). If the previous run
	/// of this role didn't exit cleanly, its report is written first (see <see cref="LogLastRun"/>).
	/// </summary>
	public static void Open(string logDir, string tag)
	{
		try
		{
			string path = Path.Combine(logDir, "blackbox_" + tag + ".txt");
			FileStream fs;
			bool shared = false;
			try
			{
				fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
			}
			catch (IOException)
			{
				// another game of this role runs on this PC (a test): it has the file
				path = Path.Combine(logDir, $"blackbox_{tag}_{Process.GetCurrentProcess().Id}.txt");
				fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
				shared = true;
			}
			string previous = null;
			if (!shared && fs.Length > 0 && fs.Length <= 4 * Size)
			{
				byte[] old = new byte[fs.Length];
				int got = 0;
				while (got < old.Length)
				{
					int n = fs.Read(old, got, old.Length - got);
					if (n <= 0)
					{
						break;
					}
					got += n;
				}
				previous = Encoding.UTF8.GetString(old, 0, got);
			}
			fs.SetLength(Size);
			_map = MemoryMappedFile.CreateFromFile(fs, null, Size, MemoryMappedFileAccess.ReadWrite, null, HandleInheritability.None, leaveOpen: false);
			_view = _map.CreateViewAccessor(0L, Size);
			byte* p = null;
			_view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
			for (int i = 0; i < Lines; i++)
			{
				new W(p + (long)i * Width).End();
			}
			W w = new W(p);
			w.S("TABMP blackbox ");
			w.S(ModInfo.Version);
			w.S(" (" + tag + "), process ");
			w.D(Process.GetCurrentProcess().Id, 0);
			w.S(", started ");
			w.Time(DateTime.Now, date: true);
			w.End();
			Set(p, LineState, "state: running (a clean exit writes \"exited\" here)");
			Set(p, LineHang, "hang: none");
			Set(p, LineHelp, "The lines of each part below are in slot order: the number at the start of a line orders them.");
			Set(p, LogTitle, $"--- log (the last {LogLines} lines)");
			Set(p, CrumbTitle, $"--- input and commands (the last {CrumbLines})");
			FilePath = path;
			if (previous != null)
			{
				_lastRun = LastRun(previous, logDir, tag);
			}
			_p = p;
		}
		catch (Exception ex)
		{
			_p = null;
			_lastRun = "Blackbox: off (" + ex.Message + ")";
		}
	}

	/// <summary>Logs what <see cref="Open"/> found of the previous run (once; the log is open by now).</summary>
	public static void LogLastRun()
	{
		string text = _lastRun;
		_lastRun = null;
		if (text != null)
		{
			Log.Warn(text);
		}
	}

	/// <summary>A log line (<see cref="Log"/>, any thread).</summary>
	public static void Line(DateTime now, string level, int thread, string msg)
	{
		byte* p = _p;
		if (p == null)
		{
			return;
		}
		long seq = Interlocked.Increment(ref _logSeq);
		W w = new W(p + (long)(LogFirst + (int)((seq - 1) % LogLines)) * Width);
		w.D(seq % 100000000, 8);
		w.C(' ');
		w.Time(now, date: false);
		w.S(" [");
		w.S(level);
		w.S("] [T");
		w.D(thread, 0);
		w.S("] ");
		w.S(msg);
		w.End();
	}

	/// <summary>
	/// A player action or command (one line). The same <paramref name="key"/> again within 2 s (a box selection, a held
	/// button) updates the last line with a count instead of taking a new one.
	/// </summary>
	public static void Crumb(string key, string text)
	{
		if (_p == null || text == null)
		{
			return;
		}
		DateTime now = DateTime.Now;
		long t = Stopwatch.GetTimestamp();
		lock (_crumbLock)
		{
			long seq;
			if (key != null && key == _crumbKey && t - _crumbAt < 2 * Stopwatch.Frequency)
			{
				seq = _crumbKeySeq;
				_repeat++;
			}
			else
			{
				seq = ++_crumbSeq;
				_crumbKey = key;
				_crumbKeySeq = seq;
				_repeat = 1;
			}
			_crumbAt = t;
			W w = new W(_p + (long)(CrumbFirst + (int)((seq - 1) % CrumbLines)) * Width);
			w.D(seq % 100000000, 8);
			w.C(' ');
			w.Time(now, date: false);
			w.C(' ');
			if (_repeat > 1)
			{
				w.S("(x");
				w.D(_repeat, 0);
				w.S(") ");
			}
			w.S(text);
			w.End();
		}
	}

	public static void Crumb(string text)
	{
		Crumb(text, text);
	}

	/// <summary>The main thread ran a frame (written at most every 100 ms).</summary>
	public static void Frame()
	{
		byte* p = _p;
		long t = Stopwatch.GetTimestamp();
		if (p == null || t - _frameWritten < Stopwatch.Frequency / 10)
		{
			return;
		}
		_frameWritten = t;
		W w = new W(p + (long)LineFrame * Width);
		w.S(FramePrefix);
		w.Time(DateTime.Now, date: true);
		w.End();
	}

	/// <summary>The watchdog ran (written at most every 250 ms).</summary>
	public static void Watch()
	{
		byte* p = _p;
		long t = Stopwatch.GetTimestamp();
		if (p == null || t - _watchWritten < Stopwatch.Frequency / 4)
		{
			return;
		}
		_watchWritten = t;
		W w = new W(p + (long)LineWatch * Width);
		w.S(WatchPrefix);
		w.Time(DateTime.Now, date: true);
		w.End();
	}

	/// <summary>The watchdog's first word on a hang: no allocation, no lock, no file call.</summary>
	public static void Hang(DateTime lastFrame, DateTime noticed)
	{
		byte* p = _p;
		if (p == null)
		{
			return;
		}
		W w = new W(p + (long)LineHang * Width);
		w.S("hang: the main thread has run no frame since ");
		w.Time(lastFrame, date: false);
		w.S(" (noticed ");
		w.Time(noticed, date: false);
		w.S(")");
		w.End();
	}

	/// <summary>The hang line, as the watchdog learns more (the report's name, the main thread's return).</summary>
	public static void HangNote(string text)
	{
		byte* p = _p;
		if (p != null)
		{
			Set(p, LineHang, "hang: " + text);
		}
	}

	/// <summary>A clean exit (Diag.Shutdown): the next start doesn't report this run.</summary>
	public static void Close(string why)
	{
		byte* p = _p;
		if (p == null)
		{
			return;
		}
		try
		{
			W w = new W(p + (long)LineState * Width);
			w.S("state: exited (");
			w.S(why);
			w.S(") at ");
			w.Time(DateTime.Now, date: true);
			w.End();
			_view.Flush();
		}
		catch
		{
		}
	}

	/// <summary>The log ring's lines (<paramref name="crumbs"/>: the input ring's), oldest first.</summary>
	public static string Recent(bool crumbs)
	{
		byte* p = _p;
		if (p == null)
		{
			return "(the black box is off)";
		}
		int first = crumbs ? CrumbFirst : LogFirst;
		int count = crumbs ? CrumbLines : LogLines;
		string[] lines = new string[count];
		for (int i = 0; i < count; i++)
		{
			lines[i] = Encoding.UTF8.GetString(p + (long)(first + i) * Width, Width - 2);
		}
		return string.Join("\r\n", Ordered(lines));
	}

	/// <summary>A ring's lines in their order (by the number they start with), empty slots left out.</summary>
	public static IEnumerable<string> Ordered(IEnumerable<string> lines)
	{
		return from l in lines
			let t = l.TrimEnd()
			where t.Length > 9 && char.IsDigit(t[0])
			orderby t.Substring(0, 8)
			select t;
	}

	/// <summary>
	/// The previous run's file: if it didn't exit cleanly, a report of it (logs\rpc-dump_&lt;tag&gt;_&lt;time&gt;_lastrun.txt)
	/// and a note for the log; null if it exited cleanly or never ran a game frame (a menu, a map preview).
	/// </summary>
	private static string LastRun(string previous, string logDir, string tag)
	{
		string[] lines = previous.Split(new string[1] { "\r\n" }, StringSplitOptions.None);
		if (lines.Length < Lines || !lines[LineState].StartsWith("state: running", StringComparison.Ordinal))
		{
			return null;
		}
		DateTime? frame = TimeAfter(lines[LineFrame], FramePrefix);
		if (!frame.HasValue)
		{
			return null;
		}
		DateTime? watch = TimeAfter(lines[LineWatch], WatchPrefix);
		string hang = lines[LineHang].TrimEnd();
		string verdict;
		if (watch.HasValue && (watch.Value - frame.Value).TotalSeconds > 4.0)
		{
			verdict = $"its main thread stopped at {frame.Value:HH:mm:ss.fff} while the process kept running until about {watch.Value:HH:mm:ss.fff} ({(watch.Value - frame.Value).TotalSeconds:0} s later): a freeze, ended from outside (the Task Manager, a restart). The watchdog's freeze report (rpc-dump_*_freeze.txt) has the threads' stacks.";
		}
		else
		{
			verdict = $"the whole process stopped at about {frame.Value:HH:mm:ss.fff}: the main thread and the watchdog (which runs 4 times a second on its own thread) stopped together{(watch.HasValue ? " (watchdog's last check " + watch.Value.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + ")" : "")}. That is a crash no handler saw (e.g. a stack overflow - endless recursion), a stall of the whole .NET runtime (every managed thread blocked, e.g. a garbage collection that couldn't stop a thread), the PC itself stopping, or the process ended at that moment.";
		}
		string head = "The previous run of this role (" + lines[0].Trim() + ") did not exit cleanly: " + verdict;
		StringBuilder sb = new StringBuilder();
		sb.Append("TABMP ").Append(ModInfo.Version).Append(" report of the previous run (from its black box)\r\n\r\n");
		sb.Append(head).Append("\r\n").Append(hang).Append("\r\n\r\n");
		sb.Append(lines[LineFrame].TrimEnd()).Append("\r\n").Append(lines[LineWatch].TrimEnd()).Append("\r\n\r\n");
		sb.Append($"--- input and commands (the last {CrumbLines}, newest last)\r\n");
		foreach (string l in Ordered(lines.Skip(CrumbFirst).Take(CrumbLines)))
		{
			sb.Append(l).Append("\r\n");
		}
		sb.Append($"\r\n--- log (the last {LogLines} lines, newest last)\r\n");
		foreach (string l in Ordered(lines.Skip(LogFirst).Take(LogLines)))
		{
			sb.Append(l).Append("\r\n");
		}
		string path = Path.Combine(logDir, $"rpc-dump_{tag}_{frame.Value:yyyyMMdd-HHmmss}_lastrun.txt");
		try
		{
			File.WriteAllText(path, sb.ToString());
			return head + " Report: " + path;
		}
		catch (Exception ex)
		{
			return head + " (its report couldn't be written: " + ex.Message + ")";
		}
	}

	private static DateTime? TimeAfter(string line, string prefix)
	{
		if (line == null || !line.StartsWith(prefix, StringComparison.Ordinal))
		{
			return null;
		}
		if (DateTime.TryParseExact(line.Substring(prefix.Length).Trim(), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t))
		{
			return t;
		}
		return null;
	}

	private static void Set(byte* p, int line, string text)
	{
		W w = new W(p + (long)line * Width);
		w.S(text);
		w.End();
	}

	/// <summary>Writes one fixed-width line of UTF-8 text in place, without allocating.</summary>
	private struct W
	{
		private readonly byte* _p;

		private int _n;

		private const int Cap = Width - 2;

		public W(byte* p)
		{
			_p = p;
			_n = 0;
		}

		public void C(char c)
		{
			if (c == '\r')
			{
				return;
			}
			if (c == '\n')
			{
				S(" | ");
				return;
			}
			if (c < ' ')
			{
				c = ' ';
			}
			if (c < '\u0080')
			{
				if (_n < Cap)
				{
					_p[_n++] = (byte)c;
				}
			}
			else if (c < '\u0800')
			{
				if (_n + 2 <= Cap)
				{
					_p[_n++] = (byte)(0xC0 | (c >> 6));
					_p[_n++] = (byte)(0x80 | (c & 0x3F));
				}
				else
				{
					_n = Cap;
				}
			}
			else if (char.IsSurrogate(c))
			{
				C('?');
			}
			else if (_n + 3 <= Cap)
			{
				_p[_n++] = (byte)(0xE0 | (c >> 12));
				_p[_n++] = (byte)(0x80 | ((c >> 6) & 0x3F));
				_p[_n++] = (byte)(0x80 | (c & 0x3F));
			}
			else
			{
				_n = Cap;
			}
		}

		public void S(string s)
		{
			if (s == null)
			{
				return;
			}
			for (int i = 0; i < s.Length && _n < Cap; i++)
			{
				C(s[i]);
			}
		}

		/// <summary>A number, zero-padded to <paramref name="digits"/> (0: as long as it is).</summary>
		public void D(long v, int digits)
		{
			if (v < 0)
			{
				C('-');
				v = -v;
			}
			int len = 1;
			for (long x = v; x >= 10; x /= 10)
			{
				len++;
			}
			for (int i = len; i < digits; i++)
			{
				C('0');
			}
			if (_n + len > Cap)
			{
				_n = Cap;
				return;
			}
			for (int i = len - 1; i >= 0; i--)
			{
				_p[_n + i] = (byte)('0' + (int)(v % 10));
				v /= 10;
			}
			_n += len;
		}

		/// <summary>HH:mm:ss.fff, with "yyyy-MM-dd " before it if <paramref name="date"/> (<see cref="TimeFormat"/>).</summary>
		public void Time(DateTime t, bool date)
		{
			if (date)
			{
				D(t.Year, 4);
				C('-');
				D(t.Month, 2);
				C('-');
				D(t.Day, 2);
				C(' ');
			}
			D(t.Hour, 2);
			C(':');
			D(t.Minute, 2);
			C(':');
			D(t.Second, 2);
			C('.');
			D(t.Millisecond, 3);
		}

		/// <summary>Pads the line with spaces and ends it.</summary>
		public void End()
		{
			while (_n < Cap)
			{
				_p[_n++] = (byte)' ';
			}
			_p[Cap] = (byte)'\r';
			_p[Cap + 1] = (byte)'\n';
		}
	}
}
