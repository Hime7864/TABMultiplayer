using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TABMP.Launcher;

internal sealed class LauncherSettings
{
	public string Name = Environment.UserName;

	public bool Hosting = true;

	public int Players = 2;

	public int Port = 27077;

	public int JoinPort = 27077;

	public int Delay;

	public int Monitor;

	public string JoinAddress = "";

	public string Recent = "";

	public string Window = "";

	public bool QuickStart;

	public bool AutoResync = true;

	public bool ShowMoveMarkers = true;

	public bool ShowBuildMarkers = true;

	public bool ShowPings = true;

	public bool PingSound = true;

	public bool ShowInfo = true;

	public bool ShowGhosts = true;

	public int PingSeconds = 5;

	public bool CoopDiagnostics;

	public bool EndTestKeys;

	public bool AutoClean = true;

	public int KeepRuns = 3;

	public bool BugPrivacy = true;

	public string Engine = "woven";

	public string HostGame = "";

	public string NewName = "TABMP co-op";

	public string NewSeed = "";

	public string HostSave = "";

	public int NewTheme = 1;

	public int NewDur = 2;

	public int NewPop = 3;

	public bool SeedRandom = true;

	public string HostPassword = "";

	public string JoinPassword = "";

	public bool Upnp = true;

	public bool CheckUpdates = true;

	public bool MultiCore;

	public int Threads;

	public bool Smooth = true;

	public IEnumerable<string> RecentHosts => Recent.Split(new char[1] { ';' }, StringSplitOptions.RemoveEmptyEntries);

	public void AddRecent(string host)
	{
		if (!string.IsNullOrWhiteSpace(host))
		{
			IEnumerable<string> values = new string[1] { host.Trim() }.Concat(RecentHosts.Where((string h) => !string.Equals(h, host.Trim(), StringComparison.OrdinalIgnoreCase))).Take(8);
			Recent = string.Join(";", values);
		}
	}

	public static LauncherSettings Load(string path)
	{
		LauncherSettings launcherSettings = new LauncherSettings();
		if (!File.Exists(path))
		{
			return launcherSettings;
		}
		string[] array = File.ReadAllLines(path);
		foreach (string text in array)
		{
			int num = text.IndexOf('=');
			string v;
			if (num > 0 && !text.TrimStart().StartsWith(";"))
			{
				string text2 = text.Substring(0, num).Trim().ToLowerInvariant();
				v = text.Substring(num + 1).Trim();
				switch (text2)
				{
				case "name":
					launcherSettings.Name = v;
					break;
				case "hosting":
					launcherSettings.Hosting = B();
					break;
				case "players":
					launcherSettings.Players = Math.Max(2, Math.Min(8, I(2)));
					break;
				case "port":
					launcherSettings.Port = I(27077);
					break;
				case "joinport":
					launcherSettings.JoinPort = I(27077);
					break;
				case "inputdelay":
					launcherSettings.Delay = I(0);
					break;
				case "monitor":
					launcherSettings.Monitor = I(0);
					break;
				case "join":
					launcherSettings.JoinAddress = v;
					break;
				case "recent":
					launcherSettings.Recent = v;
					break;
				case "window":
					launcherSettings.Window = v;
					break;
				case "quickstart":
					launcherSettings.QuickStart = B();
					break;
				case "multicore":
					launcherSettings.MultiCore = B();
					break;
				case "smooth":
					launcherSettings.Smooth = B();
					break;
				case "threads":
					launcherSettings.Threads = I(0);
					break;
				case "autoresync":
					launcherSettings.AutoResync = B();
					break;
				case "showmovemarkers":
					launcherSettings.ShowMoveMarkers = B();
					break;
				case "showbuildmarkers":
					launcherSettings.ShowBuildMarkers = B();
					break;
				case "showghosts":
					launcherSettings.ShowGhosts = B();
					break;
				case "showpings":
					launcherSettings.ShowPings = B();
					break;
				case "showinfo":
					launcherSettings.ShowInfo = B();
					break;
				case "pingsound":
					launcherSettings.PingSound = B();
					break;
				case "pingseconds":
					launcherSettings.PingSeconds = Math.Max(1, Math.Min(30, I(5)));
					break;
				case "coopdiagnostics":
					launcherSettings.CoopDiagnostics = B();
					break;
				case "endtestkeys":
					launcherSettings.EndTestKeys = B();
					break;
				case "cleanruns":
					launcherSettings.AutoClean = B();
					break;
				case "keeprecordings":
					launcherSettings.KeepRuns = Math.Max(1, I(3));
					break;
				case "reportprivacy":
					launcherSettings.BugPrivacy = B();
					break;
				case "hostgame":
					launcherSettings.HostGame = ((v == "new" || v == "load") ? v : "");
					break;
				case "newname":
					launcherSettings.NewName = v;
					break;
				case "newseed":
					launcherSettings.NewSeed = v;
					break;
				case "seedrandom":
					launcherSettings.SeedRandom = B();
					break;
				case "hostsave":
					launcherSettings.HostSave = v;
					break;
				case "newtheme":
					launcherSettings.NewTheme = I(1);
					break;
				case "newdur":
					launcherSettings.NewDur = Math.Max(0, Math.Min(3, I(2)));
					break;
				case "newpop":
					launcherSettings.NewPop = Math.Max(0, Math.Min(5, I(3)));
					break;
				case "hostpassword":
					launcherSettings.HostPassword = v;
					break;
				case "joinpassword":
					launcherSettings.JoinPassword = v;
					break;
				case "upnp":
					launcherSettings.Upnp = B();
					break;
				case "checkupdates":
					launcherSettings.CheckUpdates = B();
					break;
				}
			}
			bool B()
			{
				if (!(v == "1"))
				{
					return v.ToLowerInvariant() == "true";
				}
				return true;
			}
			int I(int d)
			{
				if (!int.TryParse(v, out var result))
				{
					return d;
				}
				return result;
			}
		}
		return launcherSettings;
	}

	public void Save(string path)
	{
		File.WriteAllLines(path, new string[41]
		{
			"; TABMP launcher settings",
			"name=" + Name,
			"hosting=" + b(Hosting),
			"players=" + Players,
			"port=" + Port,
			"joinport=" + JoinPort,
			"inputdelay=" + Delay,
			"monitor=" + Monitor,
			"join=" + JoinAddress,
			"recent=" + Recent,
			"window=" + Window,
			"quickstart=" + b(QuickStart),
			"multicore=" + b(MultiCore),
			"threads=" + Threads,
			"smooth=" + b(Smooth),
			"autoresync=" + b(AutoResync),
			"showmovemarkers=" + b(ShowMoveMarkers),
			"showbuildmarkers=" + b(ShowBuildMarkers),
			"showghosts=" + b(ShowGhosts),
			"showpings=" + b(ShowPings),
			"showinfo=" + b(ShowInfo),
			"pingsound=" + b(PingSound),
			"pingseconds=" + PingSeconds,
			"coopdiagnostics=" + b(CoopDiagnostics),
			"endtestkeys=" + b(EndTestKeys),
			"cleanruns=" + b(AutoClean),
			"keeprecordings=" + KeepRuns,
			"reportprivacy=" + b(BugPrivacy),
			"engine=" + Engine,
			"hostgame=" + HostGame,
			"newname=" + NewName,
			"newseed=" + NewSeed,
			"seedrandom=" + b(SeedRandom),
			"hostsave=" + HostSave,
			"newtheme=" + NewTheme,
			"newdur=" + NewDur,
			"newpop=" + NewPop,
			"hostpassword=" + HostPassword,
			"joinpassword=" + JoinPassword,
			"upnp=" + b(Upnp),
			"checkupdates=" + b(CheckUpdates)
		});
		static string b(bool x)
		{
			if (!x)
			{
				return "0";
			}
			return "1";
		}
	}
}
