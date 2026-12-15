using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TABMP.Launcher;

/// <summary>
/// The launcher's remembered choices, kept in TABMP_launcher.ini in the mod folder (key=value lines, ; comments).
/// Unknown keys are ignored and missing ones keep their defaults, so files from other versions load.
/// </summary>
internal sealed class LauncherSettings
{
	/// <summary>The player name shown to the other players.</summary>
	public string Name = Environment.UserName;

	/// <summary>The last choice on the Play page: host (true) or join.</summary>
	public bool Hosting = true;

	/// <summary>Players in a hosted game (2 to Config.MaxPlayers; 3+ is a party game).</summary>
	public int Players = 2;

	/// <summary>Teams by colour: this player's colour, an index into Pings.Colors (0..7), or -1 = automatic (the host gives
	/// the lowest colour nobody picked). Players with the same colour share one colony (Config.Color).</summary>
	public int Color = -1;

	/// <summary>The port to host on, and the port to join when the address doesn't give one.</summary>
	public int Port = 27077;

	public int JoinPort = 27077;

	/// <summary>The monitor to open the game on (0 = the game's choice).</summary>
	public int Monitor;

	/// <summary>The last address or invite link joined, and up to 8 recent hosts (; separated).</summary>
	public string JoinAddress = "";

	public string Recent = "";

	/// <summary>Window size ("1280x720", "1600x900", "1920x1080"; "" = the game's setting).</summary>
	public string Window = "";

	public bool Dx11;

	/// <summary>Quick start: the colony starts with 999 of every resource (for testing).</summary>
	public bool QuickStart;

	/// <summary>mc19: quick start without researching every technology (to test research).</summary>
	public bool QuickNoResearch;

	/// <summary>Repair or resync automatically after a desync.</summary>
	public bool AutoResync = true;

	/// <summary>Co-op display: the other players' order and building markers, map pings (with sound and duration), the info panel and building ghosts.</summary>
	public bool ShowMoveMarkers = true;

	public bool ShowBuildMarkers = true;

	public bool ShowPings = true;

	public bool PingSound = true;

	public bool ShowGhosts = true;

	public bool ShowCursors = true;

	public bool ShowTeamHud = true;

	public int PingSeconds = 5;

	/// <summary>The host saves the co-op game every <see cref="AutoSaveMinutes"/> minutes of play (1-30).</summary>
	public bool AutoSave = true;

	public int AutoSaveMinutes = 5;

	/// <summary>The detailed network log: every co-op message and command is written to logs\rpc_*.log (for bug reports).
	/// On by default while co-op is still unstable.</summary>
	public bool NetLog = true;

	/// <summary>Full diagnostic logging in co-op games (slower; for reproducing a bug): every random draw traced and the
	/// world grid hashed every tick. Off by default (0.25.12; on from 0.24.2).</summary>
	public bool CoopDiagnostics;

	/// <summary>Which defaults the file has seen: below <see cref="DefaultsRev"/>, the newer defaults are applied once
	/// on load (1, 0.24.2: auto-save 10 -> 5 minutes, network log on; 2, 0.25.12: full diagnostic logging off).</summary>
	private int _defaultsRev;

	private const int DefaultsRev = 2;

	/// <summary>The test keys: Ctrl+Shift+F11 / F12 end the game, D / G / O force a desync.</summary>
	public bool EndTestKeys;

	/// <summary>Delete old run folders automatically, keeping the newest <see cref="KeepRuns"/>.</summary>
	public bool AutoClean = true;

	public int KeepRuns = 3;

	/// <summary>Bug reports: anonymize the logs (user and PC names, user folder path, public IP addresses).</summary>
	public bool BugPrivacy = true;

	/// <summary>The engine to run: "woven" (the game's DXVision with the hooks woven in) is the only one offered.</summary>
	public string Engine = "woven";

	/// <summary>What the host starts: "new" survival map, "load" a save or "custom" level (an older file's "" - the game chosen by hand in the game's menu - reads as "new").</summary>
	public string HostGame = "new";

	/// <summary>A new map's name, seed (if not random), theme, and duration and population as indexes into <see cref="SeedBook"/>'s steps.
	/// An empty name is automatic: the mod names the game "&lt;map&gt; co-op", numbered when that save exists (TABMP.MP.GameName).</summary>
	public string NewName = "";

	public string NewSeed = "";

	/// <summary>The save to host.</summary>
	public string HostSave = "";

	/// <summary>The custom level to host: the full path of its .TABLevel file (Ui.CustomLevels finds them).</summary>
	public string CustomLevel = "";

	public int NewTheme = 1;

	public int NewDur = 2;

	public int NewPop = 3;

	/// <summary>0.16.0: the new map's area scale, x1-x2 in quarters.</summary>
	public double MapScale = 1.0;

	/// <summary>0.19.1: zombies on larger maps (see Config.ZombieSpread / ZombieTypes / ZombieExtras).</summary>
	public int ZombieSpread;

	public int ZombieTypes;

	public int ZombieExtras;

	/// <summary>The direct host's new map: how many colonies (colour groups) it gets; 0 = one per player (every player
	/// a colour of their own). A Steam party's host doesn't use it: the party's colour groups decide.</summary>
	public int DirectColonies;

	/// <summary>The colonies the direct host's new map gets for its players (1 = one colony everyone shares).</summary>
	public int DirectColonyCount()
	{
		int players = Math.Max(2, Math.Min(Config.MaxPlayers, Players));
		return Math.Max(1, Math.Min(SeedBook.MaxColonies, DirectColonies <= 0 ? players : Math.Min(DirectColonies, players)));
	}

	/// <summary>"4 colonies, map x2" - a new map with this many colonies, with the map's size when they make it larger
	/// (SeedBook.ColonyMapScale).</summary>
	public string ColoniesText(int colonies)
	{
		return colonies + " colonies" + (colonies > 2 ? ", map x" + SeedBook.ColonyMapScale(MapScale, colonies).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : "");
	}

	public bool EvenStarts = true;

	public double BandDensity = 1.0;

	/// <summary>0.25.15: the host's tick rate, ticks a second (12 to 120; 30 = the game's own): a game rule every player's
	/// game runs (Config.TickRate).</summary>
	public int TickRate = Config.DefaultTickRate;

	/// <summary>0.25.16: the host's client simulation (the players' units drawn at the frame rate, move orders at the
	/// click): a game rule every player's game takes (Config.ClientSim).</summary>
	public bool ClientSim = true;

	public bool ColonyExtras = true;

	public bool SeedRandom = true;

	/// <summary>The game password set when hosting, and the one used to join.</summary>
	public string HostPassword = "";

	public string JoinPassword = "";

	/// <summary>Open the host's port on the router with UPnP.</summary>
	public bool Upnp = true;

	/// <summary>Check GitHub for a newer release at start.</summary>
	public bool CheckUpdates = true;

	/// <summary>The version that last saved this file ("" before 0.24.12): a newer one shows what changed since.</summary>
	public string LastVersion = "";

	/// <summary>The file was there when loaded (false: a first start, with the defaults).</summary>
	public bool Existed { get; private set; }

	/// <summary>Not used any more: a host always runs the multi-core simulation (kept so the file keeps its key).</summary>
	public bool MultiCore;

	/// <summary>The recent hosts, newest first.</summary>
	public IEnumerable<string> RecentHosts => Recent.Split(new char[1] { ';' }, StringSplitOptions.RemoveEmptyEntries);

	/// <summary>Puts a host first in the recent list (no duplicates, at most 8).</summary>
	public void AddRecent(string host)
	{
		if (!string.IsNullOrWhiteSpace(host))
		{
			IEnumerable<string> values = new string[1] { host.Trim() }.Concat(RecentHosts.Where((string h) => !string.Equals(h, host.Trim(), StringComparison.OrdinalIgnoreCase))).Take(8);
			Recent = string.Join(";", values);
		}
	}

	/// <summary>Reads the settings file (defaults if it doesn't exist); numbers are clamped where a range applies.</summary>
	public static LauncherSettings Load(string path)
	{
		LauncherSettings launcherSettings = new LauncherSettings { _defaultsRev = DefaultsRev };
		if (!File.Exists(path))
		{
			return launcherSettings;
		}
		launcherSettings._defaultsRev = 0;
		launcherSettings.Existed = true;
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
					launcherSettings.Players = Math.Max(2, Math.Min(Config.MaxPlayers, I(2)));
					break;
				case "port":
					launcherSettings.Port = I(27077);
					break;
				case "joinport":
					launcherSettings.JoinPort = I(27077);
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
				case "dx11":
					launcherSettings.Dx11 = B();
					break;
				case "quickstart":
					launcherSettings.QuickStart = B();
					break;
				case "quicknoresearch":
					launcherSettings.QuickNoResearch = B();
					break;
				case "multicore":
					launcherSettings.MultiCore = B();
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
				case "showcursors":
					launcherSettings.ShowCursors = B();
					break;
				case "showteamhud":
					launcherSettings.ShowTeamHud = B();
					break;
				case "pingsound":
					launcherSettings.PingSound = B();
					break;
				case "pingseconds":
					launcherSettings.PingSeconds = Math.Max(1, Math.Min(30, I(5)));
					break;
				case "autosave":
					launcherSettings.AutoSave = B();
					break;
				case "autosaveminutes":
					launcherSettings.AutoSaveMinutes = Math.Max(1, Math.Min(30, I(5)));
					break;
				case "netlog":
					launcherSettings.NetLog = B();
					break;
				case "coopdiagnostics":
					launcherSettings.CoopDiagnostics = B();
					break;
				case "defaultsrev":
					launcherSettings._defaultsRev = I(0);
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
					launcherSettings.HostGame = v == "load" ? "load" : v == "custom" ? "custom" : "new";
					break;
				case "newname":
					// the old fixed default "TABMP co-op" becomes the automatic name
					launcherSettings.NewName = v == "TABMP co-op" ? "" : v;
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
				case "customlevel":
					launcherSettings.CustomLevel = v;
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
				case "mapscale":
				{
					double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ms);
					launcherSettings.MapScale = Math.Max(SeedBook.MinMapScale, Math.Min(SeedBook.MaxMapScale, Math.Round(ms * 4.0) / 4.0));
					break;
				}
				case "zombiespread":
					launcherSettings.ZombieSpread = Math.Max(0, Math.Min(2, I(0)));
					break;
				case "zombietypes":
					launcherSettings.ZombieTypes = Math.Max(0, Math.Min(1, I(0)));
					break;
				case "zombieextras":
					launcherSettings.ZombieExtras = Math.Max(0, Math.Min(1, I(0)));
					break;
				// older "colonies" and "multicolony" keys are ignored: teams by colour decide the colonies
				case "color":
					launcherSettings.Color = I(-1) is int col && col >= 0 && col < 8 ? col : -1;
					break;
				case "directcolonies":
					launcherSettings.DirectColonies = Math.Max(0, Math.Min(Config.MaxPlayers, I(0)));
					break;
				case "evenstarts":
					launcherSettings.EvenStarts = B();
					break;
				case "banddensity":
				{
					double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var bd);
					launcherSettings.BandDensity = Math.Max(0.0, Math.Min(4.0, bd));
					break;
				}
				case "tickrate":
					launcherSettings.TickRate = Config.ClampTickRate(I(Config.DefaultTickRate));
					break;
				case "clientsim":
					launcherSettings.ClientSim = B();
					break;
				case "colonyextras":
					launcherSettings.ColonyExtras = B();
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
				case "lastversion":
					launcherSettings.LastVersion = v;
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
		if (launcherSettings._defaultsRev < 1)
		{
			// 0.24.2: still unstable - every player keeps the network log, and the old 10-minute auto-save becomes 5
			launcherSettings.NetLog = true;
			if (launcherSettings.AutoSaveMinutes == 10)
			{
				launcherSettings.AutoSaveMinutes = 5;
			}
		}
		if (launcherSettings._defaultsRev < 2)
		{
			// 0.25.12: the full diagnostic logging (on for everyone since 0.24.2) costs every tick: off until turned on for a bug
			launcherSettings.CoopDiagnostics = false;
		}
		launcherSettings._defaultsRev = DefaultsRev;
		return launcherSettings;
	}

	/// <summary>Writes every setting to the file.</summary>
	public void Save(string path)
	{
		File.WriteAllLines(path, new string[]
		{
			"; TABMP launcher settings",
			"name=" + Name,
			"hosting=" + b(Hosting),
			"players=" + Players,
			"color=" + Color,
			"port=" + Port,
			"joinport=" + JoinPort,
			"monitor=" + Monitor,
			"join=" + JoinAddress,
			"recent=" + Recent,
			"window=" + Window,
			"dx11=" + b(Dx11),
			"quickstart=" + b(QuickStart),
			"quicknoresearch=" + b(QuickNoResearch),
			"multicore=" + b(MultiCore),
			"autoresync=" + b(AutoResync),
			"showmovemarkers=" + b(ShowMoveMarkers),
			"showbuildmarkers=" + b(ShowBuildMarkers),
			"showghosts=" + b(ShowGhosts),
			"showpings=" + b(ShowPings),
			"showcursors=" + b(ShowCursors),
			"showteamhud=" + b(ShowTeamHud),
			"pingsound=" + b(PingSound),
			"pingseconds=" + PingSeconds,
			"autosave=" + b(AutoSave),
			"autosaveminutes=" + AutoSaveMinutes,
			"netlog=" + b(NetLog),
			"coopdiagnostics=" + b(CoopDiagnostics),
			"defaultsrev=" + _defaultsRev,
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
			"customlevel=" + CustomLevel,
			"newtheme=" + NewTheme,
			"newdur=" + NewDur,
			"newpop=" + NewPop,
			"mapscale=" + MapScale.ToString(System.Globalization.CultureInfo.InvariantCulture),
			"zombiespread=" + ZombieSpread,
			"zombietypes=" + ZombieTypes,
			"zombieextras=" + ZombieExtras,
			"directcolonies=" + DirectColonies,
			"evenstarts=" + b(EvenStarts),
			"banddensity=" + BandDensity.ToString(System.Globalization.CultureInfo.InvariantCulture),
			"tickrate=" + TickRate,
			"clientsim=" + b(ClientSim),
			"colonyextras=" + b(ColonyExtras),
			"hostpassword=" + HostPassword,
			"joinpassword=" + JoinPassword,
			"upnp=" + b(Upnp),
			"checkupdates=" + b(CheckUpdates),
			"lastversion=" + LastVersion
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
