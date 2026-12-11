using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace TABMP.Launcher;

/// <summary>
/// Packs logs into zips: the bug report (classic launcher) and "Copy the last game's logs" (Tools page), which zips the
/// last game's logs - every player's logs of the newest game folder, this PC's game and launcher logs, its black box
/// (the last log lines and player actions, kept even when the game froze or died) and the network dumps and freeze
/// reports written since - into %TEMP%\TABMP for pasting into a chat or an email.
/// </summary>
internal static class LogPack
{
	/// <summary>The file types that are text (anonymized when asked).</summary>
	public static readonly string[] TextTypes = new string[5] { ".log", ".txt", ".ini", ".csv", ".json" };

	/// <summary>
	/// Zips the last game's logs into %TEMP%\TABMP (older such zips there are removed) and returns the zip's path, or
	/// null if there are no game logs yet. Text files are anonymized when <paramref name="scrub"/> is set.
	/// </summary>
	public static string LastGame(string modDir, bool scrub)
	{
		DirectoryInfo logs = new DirectoryInfo(LogDir.Of(modDir));
		// the last game's folder (the one written to last): every player's logs (the players' games send them to each
		// other while they play)
		DirectoryInfo game = (from d in logs.GetDirectories()
			where File.Exists(Path.Combine(d.FullName, "game.txt"))
			orderby d.EnumerateFiles("*", SearchOption.AllDirectories).Select((FileInfo f) => f.LastWriteTimeUtc).DefaultIfEmpty(d.LastWriteTimeUtc).Max() descending
			select d).FirstOrDefault();
		// this PC's newest game log (a host, join, solo or menu run) and the game engine's log of the same run
		FileInfo log = (from f in logs.GetFiles("TABMP_*.log")
			where !f.Name.EndsWith(".prev.log", StringComparison.OrdinalIgnoreCase)
			where f.Name.StartsWith("TABMP_host_") || f.Name.StartsWith("TABMP_join_") || f.Name.StartsWith("TABMP_record_") || f.Name.StartsWith("TABMP_menu")
			orderby f.LastWriteTimeUtc descending
			select f).FirstOrDefault();
		if (game == null && log == null)
		{
			return null;
		}
		// the last game began when its folder was made (or, without one, a few hours before its log's last line)
		DateTime since = game?.CreationTimeUtc.AddMinutes(-1.0) ?? log.LastWriteTimeUtc.AddHours(-6.0);
		string name = (game != null) ? game.Name : Path.GetFileNameWithoutExtension(log.Name);
		string dir = Path.Combine(Path.GetTempPath(), "TABMP");
		Directory.CreateDirectory(dir);
		foreach (FileInfo old in new DirectoryInfo(dir).GetFiles("TABMP logs *.zip"))
		{
			try
			{
				old.Delete();
			}
			catch
			{
			}
		}
		string zip = Path.Combine(dir, $"TABMP logs {Clean(name)} {DateTime.Now:yyyy-MM-dd HHmm}.zip");
		using (ZipArchive z = ZipFile.Open(zip, ZipArchiveMode.Create))
		{
			if (game != null)
			{
				foreach (string file in Directory.GetFiles(game.FullName, "*", SearchOption.AllDirectories))
				{
					Add(z, file, "logs/" + game.Name + "/" + file.Substring(game.FullName.Length + 1).Replace('\\', '/'), scrub);
				}
			}
			List<string> files = new List<string>();
			string box = null;
			if (log != null)
			{
				files.Add(log.FullName);
				// TABMP_host_<name>.log goes with ZXLog_host_<name>.txt and blackbox_host_<name>.txt
				string tag = log.Name.Substring("TABMP_".Length, log.Name.Length - "TABMP_".Length - ".log".Length);
				files.Add(Path.Combine(logs.FullName, "ZXLog_" + tag + ".txt"));
				box = Path.Combine(logs.FullName, "blackbox_" + tag + ".txt");
			}
			files.Add(Path.Combine(logs.FullName, "TABMP_launcher.log"));
			// rpc-dump_*: the network dumps, the freeze reports (_freeze) and the reports of runs that died (_lastrun)
			files.AddRange(from f in logs.GetFiles("rpc-dump_*.txt").Concat(logs.GetFiles("rpc_*.log"))
				where f.LastWriteTimeUtc >= since
				select f.FullName);
			foreach (string file2 in files.Where(File.Exists))
			{
				Add(z, file2, "logs/" + Path.GetFileName(file2), scrub);
			}
			if (box != null && File.Exists(box))
			{
				AddBlackbox(z, box, "logs/" + Path.GetFileName(box), scrub);
			}
			using StreamWriter about = new StreamWriter(z.CreateEntry("about.txt").Open());
			about.Write($"TABMP {ModInfo.Version}\r\nThe last game's logs: {name}\r\nCreated {DateTime.Now}\r\n" + (scrub ? "Privacy: user name, PC name, user folder and public addresses hidden\r\n" : ""));
		}
		return zip;
	}

	/// <summary>A name that is safe in a file name.</summary>
	private static string Clean(string name)
	{
		StringBuilder sb = new StringBuilder();
		foreach (char c in name)
		{
			sb.Append((char.IsLetterOrDigit(c) || " _()+-".IndexOf(c) >= 0) ? c : '_');
		}
		return sb.ToString();
	}

	/// <summary>
	/// Adds a game's black box (TABMP.Blackbox: fixed-width lines, each part a ring in slot order) with every part's
	/// lines put in their order (by the number each starts with) and the empty slots left out.
	/// </summary>
	private static void AddBlackbox(ZipArchive z, string path, string name, bool scrub)
	{
		try
		{
			string t;
			using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
			{
				using StreamReader reader = new StreamReader(stream);
				t = reader.ReadToEnd();
			}
			StringBuilder sb = new StringBuilder();
			List<string> part = new List<string>();
			void EndPart()
			{
				foreach (string l in part.OrderBy((string x) => x.Substring(0, 8), StringComparer.Ordinal))
				{
					sb.Append(l).Append("\r\n");
				}
				part.Clear();
			}
			foreach (string raw in t.Split(new string[1] { "\r\n" }, StringSplitOptions.None))
			{
				string line = raw.TrimEnd();
				if (line.Length > 9 && line.Take(8).All(char.IsDigit))
				{
					part.Add(line);
				}
				else if (line.Length > 0)
				{
					EndPart();
					sb.Append(line).Append("\r\n");
				}
			}
			EndPart();
			using StreamWriter writer = new StreamWriter(z.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			writer.Write(scrub ? Privacy.Scrub(sb.ToString()) : sb.ToString());
		}
		catch
		{
		}
	}

	/// <summary>Adds a file to a zip (text files anonymized when <paramref name="scrub"/> is set, settings always without
	/// passwords); files in use are read shared, unreadable ones are left out.</summary>
	public static void Add(ZipArchive z, string path, string name, bool scrub)
	{
		try
		{
			bool ini = Path.GetExtension(path).Equals(".ini", StringComparison.OrdinalIgnoreCase);
			if ((scrub && TextTypes.Contains(Path.GetExtension(path).ToLowerInvariant())) || ini)
			{
				string t;
				using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
				{
					using StreamReader reader = new StreamReader(stream);
					t = reader.ReadToEnd();
				}
				using StreamWriter writer = new StreamWriter(z.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
				// the settings' passwords never go into a report
				if (ini)
				{
					t = Privacy.HidePasswords(t);
				}
				writer.Write(scrub ? Privacy.Scrub(t) : t);
				return;
			}
			using FileStream fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using Stream destination = z.CreateEntry(name, CompressionLevel.Optimal).Open();
			fileStream.CopyTo(destination);
		}
		catch
		{
		}
	}
}
