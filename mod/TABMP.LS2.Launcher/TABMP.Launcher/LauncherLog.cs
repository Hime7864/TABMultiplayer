using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace TABMP.Launcher;

/// <summary>
/// 0.19.7: the launcher's own log (logs\TABMP_launcher.log, or %TEMP%\TABMP_launcher.log when the mod folder can't be
/// written): the environment, the folders, every step of starting the game and any error on the way. Until now a
/// failure before the game's own log opened (creating the game's AppDomain, loading the mod into it) left no trace.
/// Each run is appended; the file is cut back when it passes 1 MB. Also: files of the mod marked as downloaded from the
/// internet (the "Zone.Identifier" Windows adds when a ZIP is extracted with Explorer) are unblocked, since .NET refuses
/// to load such a file into the game's AppDomain.
/// </summary>
internal static class LauncherLog
{
	private static readonly object _sync = new object();

	public static string FilePath { get; private set; }

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern uint GetFileAttributes(string lpFileName);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool DeleteFile(string lpFileName);

	/// <summary>Opens the log (first call in Main) and writes the environment.</summary>
	public static void Init(string modDir, string[] args)
	{
		string text = null;
		try
		{
			string text2 = Path.Combine(modDir, "logs");
			Directory.CreateDirectory(text2);
			text = Path.Combine(text2, "TABMP_launcher.log");
			File.AppendAllText(text, "");
		}
		catch (Exception ex)
		{
			string fallback = Path.Combine(Path.GetTempPath(), "TABMP_launcher.log");
			try
			{
				File.AppendAllText(fallback, "");
				text = fallback;
				FilePath = text;
				Write("WRN", "The mod folder's logs folder can't be written (" + ex.GetType().Name + ": " + ex.Message + ") - logging to " + fallback);
			}
			catch
			{
				text = null;
			}
		}
		FilePath = text;
		try
		{
			if (text != null && new FileInfo(text).Length > 1048576)
			{
				string[] array = File.ReadAllLines(text);
				File.WriteAllLines(text, array.Skip(array.Length / 2));
			}
		}
		catch
		{
		}
		Info("");
		Info("==== TABMP " + TABMP.ModInfo.Version + " launcher started " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ====");
		Info("Command line: " + ((args.Length == 0) ? "(none)" : string.Join(" ", args.Select((string a) => a.Contains(" ") ? ("\"" + a + "\"") : a))));
		Info("Launcher: " + Assembly.GetExecutingAssembly().Location);
		Info("Mod folder: " + modDir);
		Info("Windows: " + WindowsName() + " (" + Environment.OSVersion.VersionString + "), " + (Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit") + ", process " + (Environment.Is64BitProcess ? "64-bit" : "32-bit"));
		Info(".NET: CLR " + Environment.Version + ", " + NetFrameworkName());
		Info("Culture: " + System.Globalization.CultureInfo.CurrentCulture.Name + ", user is " + (IsAdmin() ? "an administrator (elevated)" : "not elevated"));
		CheckWritable(modDir);
		Unblock(modDir);
	}

	public static void Info(string msg)
	{
		Write("INF", msg);
	}

	public static void Warn(string msg)
	{
		Write("WRN", msg);
	}

	public static void Error(string msg, Exception ex = null)
	{
		Write("ERR", msg + ((ex != null) ? (": " + Describe(ex)) : ""));
	}

	/// <summary>An exception with its inner exceptions and stack (as much as helps).</summary>
	public static string Describe(Exception ex)
	{
		StringBuilder stringBuilder = new StringBuilder();
		int num = 0;
		for (Exception ex2 = ex; ex2 != null; ex2 = ex2.InnerException)
		{
			if (num++ > 0)
			{
				stringBuilder.Append(" ---> ");
			}
			stringBuilder.Append(ex2.GetType().FullName + ": " + ex2.Message);
			if (ex2 is FileNotFoundException ex3 && !string.IsNullOrEmpty(ex3.FusionLog))
			{
				stringBuilder.Append(" [fusion log: " + ex3.FusionLog.Replace("\r\n", " | ") + "]");
			}
			if (ex2 is FileLoadException ex4 && !string.IsNullOrEmpty(ex4.FusionLog))
			{
				stringBuilder.Append(" [fusion log: " + ex4.FusionLog.Replace("\r\n", " | ") + "]");
			}
			if (ex2 is ReflectionTypeLoadException ex5 && ex5.LoaderExceptions != null)
			{
				stringBuilder.Append(" [loader: " + string.Join("; ", from e in ex5.LoaderExceptions.Take(5)
					where e != null
					select e.Message) + "]");
			}
		}
		stringBuilder.Append("\r\n    " + (ex.ToString().Replace("\r\n", "\r\n    ")));
		return stringBuilder.ToString();
	}

	private static void Write(string level, string msg)
	{
		string filePath = FilePath;
		if (filePath == null)
		{
			return;
		}
		lock (_sync)
		{
			try
			{
				File.AppendAllText(filePath, DateTime.Now.ToString("HH:mm:ss.fff") + " [" + level + "] " + msg + "\r\n");
			}
			catch
			{
			}
		}
	}

	/// <summary>Logs the game folder's key files (whether they're there, their size and version).</summary>
	public static void GameFolderInfo(string gameDir, string source)
	{
		Info("Game folder: " + (gameDir ?? "(not found)") + ((source != null) ? (" (from " + source + ")") : ""));
		if (gameDir == null)
		{
			return;
		}
		string[] array = new string[6] { "TheyAreBillions.exe", "TheyAreBillions.exe.config", "DXVision.dll", "DXPhysicsNative.dll", "SlimDX.dll", "D3DX9_43.dll" };
		foreach (string text in array)
		{
			string text2 = Path.Combine(gameDir, text);
			try
			{
				if (!File.Exists(text2))
				{
					Warn("  " + text + ": MISSING");
					continue;
				}
				FileInfo fileInfo = new FileInfo(text2);
				string text3 = "";
				try
				{
					System.Diagnostics.FileVersionInfo versionInfo = System.Diagnostics.FileVersionInfo.GetVersionInfo(text2);
					if (!string.IsNullOrEmpty(versionInfo.FileVersion))
					{
						text3 = ", version " + versionInfo.FileVersion;
					}
				}
				catch
				{
				}
				Info($"  {text}: {fileInfo.Length:N0} bytes{text3}{(IsBlocked(text2) ? ", marked as downloaded from the internet" : "")}");
			}
			catch (Exception ex)
			{
				Warn("  " + text + ": " + ex.Message);
			}
		}
		CheckWritable(gameDir, "game folder");
	}

	private static void CheckWritable(string dir, string what = "mod folder")
	{
		string path = Path.Combine(dir, "TABMP_write_test_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
		try
		{
			File.WriteAllText(path, "test");
			File.Delete(path);
			Info("The " + what + " can be written");
		}
		catch (Exception ex)
		{
			Warn("The " + what + " CAN'T be written (" + ex.GetType().Name + ": " + ex.Message + ")" + ((what == "mod folder") ? " - the mod keeps its logs, settings, recordings and start saves there; move the folder somewhere you own, e.g. C:\\Games\\TABMP" : ""));
		}
	}

	private static bool IsBlocked(string path)
	{
		try
		{
			return GetFileAttributes(path + ":Zone.Identifier") != uint.MaxValue;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// Removes the "downloaded from the internet" mark (the Zone.Identifier stream, what Properties > Unblock does) from
	/// the mod's own exe, dll and config files: .NET won't load a marked assembly into the game's AppDomain.
	/// </summary>
	private static void Unblock(string modDir)
	{
		try
		{
			List<string> list = new List<string>();
			List<string> list2 = new List<string>();
			string[] array = new string[3] { "*.dll", "*.exe", "*.config" };
			foreach (string searchPattern in array)
			{
				foreach (string item in Directory.EnumerateFiles(modDir, searchPattern, SearchOption.TopDirectoryOnly))
				{
					if (!IsBlocked(item))
					{
						continue;
					}
					if (DeleteFile(item + ":Zone.Identifier"))
					{
						list.Add(Path.GetFileName(item));
					}
					else
					{
						list2.Add(Path.GetFileName(item) + " (error " + Marshal.GetLastWin32Error() + ")");
					}
				}
			}
			if (list.Count > 0)
			{
				Info("Unblocked " + list.Count + " file(s) marked as downloaded from the internet: " + string.Join(", ", list));
			}
			if (list2.Count > 0)
			{
				Warn("Couldn't unblock: " + string.Join(", ", list2) + " - right-click the ZIP, Properties, tick Unblock, then extract it again");
			}
			if (list.Count == 0 && list2.Count == 0)
			{
				Info("No mod files are marked as downloaded from the internet");
			}
		}
		catch (Exception ex)
		{
			Warn("Checking for blocked files failed: " + ex.Message);
		}
	}

	private static string WindowsName()
	{
		try
		{
			using RegistryKey registryKey = Registry.LocalMachine.OpenSubKey("SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion");
			string text = registryKey?.GetValue("ProductName") as string;
			string text2 = (registryKey?.GetValue("DisplayVersion") as string) ?? (registryKey?.GetValue("ReleaseId") as string);
			string text3 = registryKey?.GetValue("CurrentBuild") as string;
			return (text ?? "Windows") + ((text2 != null) ? (" " + text2) : "") + ((text3 != null) ? (" build " + text3) : "");
		}
		catch
		{
			return "Windows";
		}
	}

	private static string NetFrameworkName()
	{
		try
		{
			using RegistryKey registryKey = Registry.LocalMachine.OpenSubKey("SOFTWARE\\Microsoft\\NET Framework Setup\\NDP\\v4\\Full");
			object obj = registryKey?.GetValue("Release");
			if (obj == null)
			{
				return ".NET Framework 4.5+ not found in the registry";
			}
			int num = Convert.ToInt32(obj);
			string text = ((num >= 533320) ? "4.8.1" : ((num >= 528040) ? "4.8" : ((num >= 461808) ? "4.7.2" : ((num >= 461308) ? "4.7.1" : ((num >= 460798) ? "4.7" : ((num >= 394802) ? "4.6.2" : "older than 4.6.2"))))));
			return $".NET Framework {text} (release {num})";
		}
		catch
		{
			return ".NET Framework version unknown";
		}
	}

	private static bool IsAdmin()
	{
		try
		{
			return new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
		}
		catch
		{
			return false;
		}
	}
}
