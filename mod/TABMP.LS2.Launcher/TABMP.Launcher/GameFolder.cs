using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TABMP.Launcher;

internal static class GameFolder
{
	public const string FileName = "TABMP_gamedir.txt";

	public const string Exe = "TheyAreBillions.exe";

	private static readonly Dictionary<string, string> _md5 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

	public static bool IsGameDir(string d)
	{
		try
		{
			return !string.IsNullOrWhiteSpace(d) && File.Exists(Path.Combine(d, "TheyAreBillions.exe"));
		}
		catch
		{
			return false;
		}
	}

	public static string Normalize(string d)
	{
		try
		{
			return Path.GetFullPath(d.Trim().Trim('"')).TrimEnd('\\', '/');
		}
		catch
		{
			return d;
		}
	}

	public static string LoadSaved(string modDir)
	{
		try
		{
			string path = Path.Combine(modDir, "TABMP_gamedir.txt");
			if (!File.Exists(path))
			{
				return null;
			}
			string text = (from l in File.ReadAllLines(path)
				select l.Trim()).FirstOrDefault((string l) => l != "" && !l.StartsWith("#"));
			return (text == null) ? null : Normalize(text);
		}
		catch
		{
			return null;
		}
	}

	public static void Save(string modDir, string gameDir)
	{
		try
		{
			File.WriteAllText(Path.Combine(modDir, "TABMP_gamedir.txt"), Normalize(gameDir) + "\r\n");
		}
		catch
		{
		}
	}

	public static string Resolve(string modDir, string fromArgs, out string source)
	{
		source = "";
		if (!string.IsNullOrWhiteSpace(fromArgs))
		{
			string text = Normalize(fromArgs);
			if (IsGameDir(text))
			{
				source = "--game-dir";
				return text;
			}
		}
		string text2 = LoadSaved(modDir);
		if (IsGameDir(text2))
		{
			source = "saved";
			return text2;
		}
		string text3 = Detect(modDir).FirstOrDefault();
		if (text3 != null)
		{
			source = "found";
			Save(modDir, text3);
		}
		return text3;
	}

	public static List<string> Detect(string modDir)
	{
		List<string> list = new List<string>();
		try
		{
			DirectoryInfo directoryInfo = new DirectoryInfo(modDir);
			while (directoryInfo != null && list.Count < 8)
			{
				list.Add(directoryInfo.FullName);
				directoryInfo = directoryInfo.Parent;
			}
		}
		catch
		{
		}
		string[] array = new string[2] { "SOFTWARE\\WOW6432Node\\GOG.com\\Games", "SOFTWARE\\GOG.com\\Games" };
		foreach (string name in array)
		{
			RegistryView[] array2 = new RegistryView[2]
			{
				RegistryView.Registry64,
				RegistryView.Registry32
			};
			foreach (RegistryView view in array2)
			{
				try
				{
					using RegistryKey registryKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
					using RegistryKey registryKey2 = registryKey.OpenSubKey(name);
					if (registryKey2 == null)
					{
						continue;
					}
					string[] subKeyNames = registryKey2.GetSubKeyNames();
					foreach (string name2 in subKeyNames)
					{
						using RegistryKey registryKey3 = registryKey2.OpenSubKey(name2);
						if ((registryKey3?.GetValue("gameName") ?? registryKey3?.GetValue("GAMENAME")) is string text && text.IndexOf("They Are Billions", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							list.Add((registryKey3.GetValue("path") ?? registryKey3.GetValue("PATH")) as string);
						}
					}
				}
				catch
				{
				}
			}
		}
		list.AddRange(SteamFolders());
		RegistryHive[] array3 = new RegistryHive[2]
		{
			RegistryHive.LocalMachine,
			RegistryHive.CurrentUser
		};
		foreach (RegistryHive hKey in array3)
		{
			RegistryView[] array2 = new RegistryView[2]
			{
				RegistryView.Registry64,
				RegistryView.Registry32
			};
			foreach (RegistryView view2 in array2)
			{
				try
				{
					using RegistryKey registryKey4 = RegistryKey.OpenBaseKey(hKey, view2);
					using RegistryKey registryKey5 = registryKey4.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall");
					if (registryKey5 == null)
					{
						continue;
					}
					array = registryKey5.GetSubKeyNames();
					foreach (string name3 in array)
					{
						using RegistryKey registryKey6 = registryKey5.OpenSubKey(name3);
						if (registryKey6?.GetValue("DisplayName") is string text2 && text2.IndexOf("They Are Billions", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							list.Add(registryKey6.GetValue("InstallLocation") as string);
						}
					}
				}
				catch
				{
				}
			}
		}
		try
		{
			foreach (string item in from x in DriveInfo.GetDrives()
				where x.DriveType == DriveType.Fixed && x.IsReady
				select x.RootDirectory.FullName)
			{
				array = new string[9] { "GOG Games\\They Are Billions", "GOG Galaxy\\Games\\They Are Billions", "Program Files (x86)\\GOG Galaxy\\Games\\They Are Billions", "Program Files\\GOG Galaxy\\Games\\They Are Billions", "Program Files (x86)\\GOG Games\\They Are Billions", "Games\\They Are Billions", "They Are Billions", "Program Files (x86)\\Steam\\steamapps\\common\\They Are Billions", "SteamLibrary\\steamapps\\common\\They Are Billions" };
				foreach (string path in array)
				{
					list.Add(Path.Combine(item, path));
				}
			}
		}
		catch
		{
		}
		return (from d in list.Where((string d) => !string.IsNullOrWhiteSpace(d)).Select(Normalize).Where(IsGameDir)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList()
			orderby (!IsSupported(d)) ? 1 : 0
			select d).ToList();
	}

	public static string Md5(string gameDir)
	{
		lock (_md5)
		{
			if (_md5.TryGetValue(gameDir, out var value))
			{
				return value;
			}
			try
			{
				using MD5 mD = MD5.Create();
				using FileStream inputStream = File.OpenRead(Path.Combine(gameDir, "TheyAreBillions.exe"));
				value = string.Concat(from b in mD.ComputeHash(inputStream)
					select b.ToString("x2"));
			}
			catch
			{
				value = null;
			}
			_md5[gameDir] = value;
			return value;
		}
	}

	public static bool IsSupported(string gameDir)
	{
		return Build(gameDir) != null;
	}

	public static GameBuild Build(string gameDir)
	{
		string text = ((gameDir == null) ? null : Md5(gameDir));
		if (text != null)
		{
			return ModInfo.BuildFor(text);
		}
		return null;
	}

	private static IEnumerable<string> SteamFolders()
	{
		List<string> list = new List<string>();
		(RegistryHive, string, string)[] array = new(RegistryHive, string, string)[3]
		{
			(RegistryHive.CurrentUser, "Software\\Valve\\Steam", "SteamPath"),
			(RegistryHive.LocalMachine, "SOFTWARE\\WOW6432Node\\Valve\\Steam", "InstallPath"),
			(RegistryHive.LocalMachine, "SOFTWARE\\Valve\\Steam", "InstallPath")
		};
		for (int i = 0; i < array.Length; i++)
		{
			(RegistryHive, string, string) tuple = array[i];
			RegistryHive item = tuple.Item1;
			string item2 = tuple.Item2;
			string item3 = tuple.Item3;
			RegistryView[] array2 = new RegistryView[2]
			{
				RegistryView.Registry64,
				RegistryView.Registry32
			};
			foreach (RegistryView view in array2)
			{
				try
				{
					using RegistryKey registryKey = RegistryKey.OpenBaseKey(item, view);
					using RegistryKey registryKey2 = registryKey.OpenSubKey(item2);
					if (registryKey2?.GetValue(item3) is string text)
					{
						list.Add(text.Replace('/', '\\'));
					}
				}
				catch
				{
				}
			}
		}
		List<string> list2 = new List<string>();
		foreach (string item4 in list.Distinct(StringComparer.OrdinalIgnoreCase))
		{
			list2.Add(item4);
			try
			{
				string path = Path.Combine(item4, "steamapps", "libraryfolders.vdf");
				if (!File.Exists(path))
				{
					continue;
				}
				foreach (Match item5 in Regex.Matches(File.ReadAllText(path), "\"path\"\\s+\"([^\"]+)\""))
				{
					list2.Add(item5.Groups[1].Value.Replace("\\\\", "\\"));
				}
			}
			catch
			{
			}
		}
		foreach (string item6 in list2.Distinct(StringComparer.OrdinalIgnoreCase))
		{
			yield return File.Exists(Path.Combine(item6, "TheyAreBillions.exe")) ? item6 : Path.Combine(item6, "steamapps", "common", "They Are Billions");
		}
	}

	public static string Describe(string gameDir, out bool good)
	{
		good = false;
		if (!IsGameDir(gameDir))
		{
			return "TheyAreBillions.exe isn't in this folder.";
		}
		GameBuild gameBuild = Build(gameDir);
		if (gameBuild != null)
		{
			good = true;
			return "They Are Billions found - the " + gameBuild.Name + " build (64-bit).";
		}
		return "They Are Billions found, but not a build TABMP knows (" + ModInfo.SupportedList + ", 64-bit; fingerprint " + (Md5(gameDir) ?? "?").Substring(0, Math.Min(12, (Md5(gameDir) ?? "?").Length)) + "...). The game won't start with it.";
	}

	public static string Browse(IWin32Window owner, string start, string why)
	{
		while (true)
		{
			using FolderBrowserDialog folderBrowserDialog = new FolderBrowserDialog
			{
				Description = why,
				ShowNewFolderButton = false
			};
			if (IsGameDir(start))
			{
				folderBrowserDialog.SelectedPath = start;
			}
			if (folderBrowserDialog.ShowDialog(owner) != DialogResult.OK)
			{
				return null;
			}
			string text = Normalize(folderBrowserDialog.SelectedPath);
			if (IsGameDir(text))
			{
				return text;
			}
			if (MessageBox.Show(owner, "TheyAreBillions.exe isn't in\n" + text + "\n\nPick the folder They Are Billions is installed in (the one with TheyAreBillions.exe).", "TABMP - game folder", MessageBoxButtons.RetryCancel, MessageBoxIcon.Exclamation) != DialogResult.Retry)
			{
				return null;
			}
		}
	}
}
