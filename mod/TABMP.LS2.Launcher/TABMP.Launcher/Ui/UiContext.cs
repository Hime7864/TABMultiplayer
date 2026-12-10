using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using TABMP.Launcher.Steam;

namespace TABMP.Launcher.Ui;

/// <summary>What the player is in the launcher: the host (chooses and starts the game) or a client (joins the host's).</summary>
internal enum Role
{
	Host,
	Client
}

/// <summary>
/// What the launcher window's pages share: the config to start with, the settings (TABMP_launcher.ini), the folders,
/// and the logic ported from <see cref="MainForm"/> (game info, the host's game summary, the configs to start with).
/// </summary>
internal sealed class UiContext
{
	/// <summary>The game's map themes (type, name, menu order), used until the game has run once and reported its own.</summary>
	private static readonly (int type, string name, int order)[] KnownThemes =
	{
		(5, "The Deep Forest", 1),
		(1, "The Dark Moorland", 2),
		(2, "The Peaceful Lowlands", 3),
		(3, "The Frozen Highlands", 4),
		(4, "The Desolated Wasteland", 5),
		(6, "Caustic Lands", 6)
	};

	/// <summary>Short names for theme types, for a map in the list when the game's names aren't known.</summary>
	private static readonly string[] FallbackThemes = { "", "BR", "TM", "AL", "DS", "FA", "VO" };

	/// <summary>The zombie band densities offered for multi-colony maps, and their names.</summary>
	public static readonly double[] BandValues = { 0.0, 0.5, 1.0, 1.5, 2.0, 3.0 };

	public static readonly string[] BandNames = { "None", "Half", "Normal", "1.5x", "Double", "Triple" };

	/// <summary>The thread counts offered for the multi-core simulation (0 = automatic).</summary>
	public static readonly int[] ThreadChoices = { 0, 2, 3, 4, 6, 8 };

	/// <summary>The window sizes offered ("" = the game's setting).</summary>
	public static readonly string[] Windows = { "", "1280x720", "1600x900", "1920x1080" };

	public readonly Config Cfg;

	public readonly string ModDir;

	public readonly string SettingsPath;

	/// <summary>This exe (to start the test tools, Steam's launch options and the tabmp:// link type).</summary>
	public readonly string Exe;

	public string GameDir;

	public LauncherSettings S;

	public GameInfo Info = new GameInfo();

	/// <summary>The themes came from the game (so locked maps are known).</summary>
	public bool ThemesFromGame;

	/// <summary>A setting that changes what the host starts changed (the party's host info is updated).</summary>
	public event Action SetupChanged;

	/// <summary>
	/// The player's role: in a Steam party the lobby owner hosts and the others are clients (joining one is too);
	/// otherwise a client only with the direct connection open on Join (<see cref="SetDirectJoin"/>).
	/// </summary>
	public Role Role { get; private set; } = Role.Host;

	public bool IsClient => Role == Role.Client;

	/// <summary><see cref="Role"/> changed.</summary>
	public event Action RoleChanged;

	private bool _directJoin;

	public UiContext(Config cfg, string modDir, string gameDir)
	{
		Cfg = cfg;
		ModDir = modDir;
		GameDir = gameDir;
		Exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
		SettingsPath = Path.Combine(modDir, "TABMP_launcher.ini");
		LoadSettings();
		Info = LoadGameInfo();
	}

	public void LoadSettings()
	{
		S = LauncherSettings.Load(SettingsPath);
		S.Engine = "woven";
	}

	public void SaveSettings()
	{
		try
		{
			S.Save(SettingsPath);
		}
		catch
		{
		}
	}

	public void RaiseSetupChanged() => SetupChanged?.Invoke();

	/// <summary>The Play page's direct connection: open on Join (true) or not.</summary>
	public void SetDirectJoin(bool join)
	{
		_directJoin = join;
		UpdateRole();
	}

	/// <summary>Works out <see cref="Role"/> again (the party or the direct connection changed); raises <see cref="RoleChanged"/>.</summary>
	public void UpdateRole()
	{
		PartyPhase phase = SteamService.Available ? SteamParty.Phase : PartyPhase.None;
		Role role = phase == PartyPhase.Lobby ? (SteamParty.IsHost ? Role.Host : Role.Client)
			: phase == PartyPhase.Joining ? Role.Client
			: phase == PartyPhase.Creating ? Role.Host
			: _directJoin ? Role.Client : Role.Host;
		if (role != Role)
		{
			Role = role;
			RoleChanged?.Invoke();
		}
	}

	/// <summary>The game info the mod wrote (TABMP_gameinfo.txt), with the known themes and the usual save folder as defaults.</summary>
	public GameInfo LoadGameInfo()
	{
		GameInfo gameInfo = GameInfo.Load(ModDir);
		ThemesFromGame = gameInfo.Themes.Count > 0;
		if (!ThemesFromGame)
		{
			gameInfo.Themes = KnownThemes.Select(t => (t.type, t.name, false, t.order, "")).ToList();
		}
		if (string.IsNullOrEmpty(gameInfo.SaveDir))
		{
			try
			{
				gameInfo.SaveDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "My Games", "They Are Billions", "Saves");
			}
			catch
			{
			}
		}
		Info = gameInfo;
		return gameInfo;
	}

	/// <summary>A theme's name (from the game info, the given fallback, or a short name).</summary>
	public string ThemeLabel(int type, string fallback = null)
	{
		string text = Info.Themes.FirstOrDefault(x => x.type == type).name ?? fallback;
		if (text != null)
		{
			return text;
		}
		return type <= 0 || type >= FallbackThemes.Length ? "map " + type : "Map " + FallbackThemes[type];
	}

	public string BandText()
	{
		int i = Array.IndexOf(BandValues, S.BandDensity);
		return i >= 0 ? new[] { "none", "half", "normal", "1.5x", "double", "triple" }[i] : "x" + S.BandDensity.ToString("0.##", CultureInfo.InvariantCulture);
	}

	/// <summary>
	/// What the host will start, in one line, the main choice first (the "The game" boxes, and the Steam party's
	/// lobby data "info" that the members see).
	/// </summary>
	public string HostGameSummary()
	{
		LauncherSettings s = S;
		if (s.HostGame == "new")
		{
			string size = s.MapScale > 1.0
				? " · map x" + s.MapScale.ToString("0.##", CultureInfo.InvariantCulture) + " (zombies: " + new[] { "fewer far", "normal total", "normal density" }[Math.Max(0, Math.Min(2, s.ZombieSpread))]
					+ (s.ZombieTypes == 0 ? ", types stretched" : ", normal type distances") + (s.ZombieExtras == 0 ? ", more villages/giants" : "") + ")"
				: "";
			string colonies = s.MultiColony ? " · " + s.ColoniesText(PlannedPlayers()) + " (zombies between: " + BandText() + (s.EvenStarts ? ", even starts" : "") + (s.ColonyExtras ? "" : ", no villages/giants") + ")" : "";
			return "New survival: " + ThemeLabel(s.NewTheme) + ", " + SeedBook.DurationText(SeedBook.Durations[s.NewDur]) + ", " + SeedBook.PopulationNames[s.NewPop]
				+ ", " + (s.SeedRandom || s.NewSeed == "" ? "random seed" : "seed " + s.NewSeed) + size + colonies;
		}
		if (string.IsNullOrEmpty(s.HostSave))
		{
			return "Load save: none picked yet";
		}
		SaveFile save = SaveFiles.Find(Info.SaveDir, s.HostSave);
		if (save == null)
		{
			return "Load save \"" + s.HostSave + "\" - not found";
		}
		return "Load save \"" + s.HostSave + "\"" + (save.Players != null ? " · " + save.PlayersText : "");
	}

	/// <summary>0.22.0: the players the host's game is for - the Steam party's members while in one, else Players.</summary>
	public int PlannedPlayers()
	{
		return SteamService.Available && SteamParty.InParty ? Math.Max(2, SteamParty.Members.Count) : S.Players;
	}

	/// <summary>0.22.0: the colonies the host's new map gets (1: multi-colony is off or it isn't a new map).</summary>
	public int PlannedColonies()
	{
		return S.MultiColony && S.HostGame == "new" ? S.ColonyCount(PlannedPlayers()) : 1;
	}

	/// <summary>
	/// The command line of a hidden run of this exe that makes the host's new map exactly as hosting would now (the
	/// config <see cref="MainForm.ApplyPlay"/> makes for the host, with the planned players) and writes its picture to
	/// <paramref name="png"/> (--map-preview: no network, the game closes once the map is made).
	/// </summary>
	public string MapPreviewArgs(string png)
	{
		LauncherSettings s = S;
		Config c = new Config();
		(bool hosting, int players, string game) saved = (s.Hosting, s.Players, s.HostGame);
		try
		{
			s.Hosting = true;
			s.Players = Math.Max(2, Math.Min(Config.MaxPlayers, PlannedPlayers()));
			s.HostGame = "new";
			MainForm.ApplyPlay(c, s);
		}
		finally
		{
			(s.Hosting, s.Players, s.HostGame) = saved;
		}
		CultureInfo inv = CultureInfo.InvariantCulture;
		List<string> a = new List<string>
		{
			"--auto", "--engine", c.Engine, "--game-dir", (GameDir ?? "").TrimEnd('\\', '/'),
			"--host", c.Port.ToString(inv), "--players", c.Players.ToString(inv), "--new-game",
			"--map", c.NewTheme.ToString(inv), "--days", ((int)Math.Round(c.NewDuration * 100f)).ToString(inv),
			"--infected", SeedBook.PopulationIndex(c.NewPopulation).ToString(inv), "--game-name", c.NewGameName ?? "",
			"--map-scale", c.MapScale.ToString(inv),
			"--zombie-spread", c.ZombieSpread == 1 ? "even" : c.ZombieSpread == 2 ? "vanilla" : "near",
			"--zombie-types", c.ZombieTypes == 1 ? "vanilla" : "stretched",
			"--zombie-extras", c.ZombieExtras == 1 ? "vanilla" : "more",
			"--colonies", c.Colonies.ToString(inv), "--band-density", c.BandDensity.ToString(inv),
			"--window", "320x180", "--window-pos", "-4000,-4000", "--map-preview", png,
			// its own logs (logs\TABMP_preview_*), apart from a game being hosted or joined
			"--instance", "preview"
		};
		if (!string.IsNullOrEmpty(c.NewSeed))
		{
			a.Add("--seed");
			a.Add(c.NewSeed);
		}
		if (c.EvenStarts)
		{
			a.Add("--even-starts");
		}
		if (!c.ColonyExtras)
		{
			a.Add("--no-colony-extras");
		}
		return string.Join(" ", a.Select(x => x.Length > 0 && x.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? x : "\"" + x.Replace("\"", "\\\"") + "\""));
	}

	/// <summary>True if the host's choice can't start yet (a save to load isn't picked, or it's gone).</summary>
	public bool HostGameIncomplete => S.HostGame == "load" && (string.IsNullOrEmpty(S.HostSave) || SaveFiles.Find(Info.SaveDir, S.HostSave) == null);

	/// <summary>The player name with the characters the protocol uses taken out.</summary>
	public static string CleanName(string name)
	{
		return new string((name ?? "").Trim().Where(ch => ch != '|' && ch != '=' && !char.IsControl(ch)).ToArray());
	}

	/// <summary>This PC's LAN IPv4 addresses (no loopback or link-local), 192.168.x first.</summary>
	public static List<string> LanAddresses()
	{
		try
		{
			return NetworkInterface.GetAllNetworkInterfaces()
				.Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
				.SelectMany(n => n.GetIPProperties().UnicastAddresses)
				.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254"))
				.Select(a => a.Address.ToString())
				.OrderBy(a => a.StartsWith("192.168.") ? 0 : a.StartsWith("10.") ? 1 : 2)
				.Distinct()
				.ToList();
		}
		catch
		{
			return new List<string>();
		}
	}

	/// <summary>The game exe's version ("?" if it can't be read).</summary>
	public string GameVersion()
	{
		try
		{
			return FileVersionInfo.GetVersionInfo(Path.Combine(GameDir, "TheyAreBillions.exe")).FileVersion ?? "?";
		}
		catch
		{
			return "?";
		}
	}

	/// <summary>A line on the install: missing mod files, an unsupported game build, or OK.</summary>
	public string InstallSummary(out bool ok)
	{
		List<string> missing = new[] { "TABMP.Multiplayer.dll", "0Harmony.dll", "Mono.Cecil.dll" }.Where(f => !File.Exists(Path.Combine(ModDir, f))).Select(f => f + " missing").ToList();
		if (missing.Count > 0)
		{
			ok = false;
			return "Install problem: " + string.Join(", ", missing) + " - copy all the TABMP files again";
		}
		GameFolder.Describe(GameDir, out ok);
		if (!ok)
		{
			return "Game folder problem: " + GameDir + " doesn't have a build TABMP knows (" + ModInfo.SupportedList + ") - pick the game folder on Steam & tools";
		}
		return "Install OK";
	}

	/// <summary>Deletes old run folders: keeps the newest <paramref name="keep"/>, plus up to 10 that had a desync (for bug reports).</summary>
	public void CleanRuns(int keep)
	{
		DirectoryInfo runs = new DirectoryInfo(Path.Combine(ModDir, "runs"));
		if (!runs.Exists)
		{
			return;
		}
		List<DirectoryInfo> all = runs.GetDirectories().Where(d => d.Name.StartsWith("rec-") || d.Name.StartsWith("coop-rec-")).OrderByDescending(d => d.LastWriteTimeUtc).ToList();
		List<DirectoryInfo> desynced = all.Where(HadDesync).ToList();
		foreach (DirectoryInfo d in all.Where(d => !desynced.Contains(d)).Skip(keep).Concat(desynced.Skip(10)))
		{
			try
			{
				d.Delete(recursive: true);
			}
			catch
			{
			}
		}
	}

	/// <summary>True if a run's coop.txt mentions a desync.</summary>
	private static bool HadDesync(DirectoryInfo d)
	{
		try
		{
			return d.GetFiles("coop.txt", SearchOption.AllDirectories).Any(f => File.ReadAllText(f.FullName).IndexOf("DESYNC", StringComparison.Ordinal) >= 0);
		}
		catch
		{
			return false;
		}
	}

	/// <summary>The host or join config from the settings (direct connect).</summary>
	public Config DirectConfig()
	{
		MainForm.ApplyPlay(Cfg, S);
		return Cfg;
	}

	/// <summary>
	/// The Steam party host's config: hosting on the usual port without UPnP (the party connects through Steam), with
	/// the party's password and size. The Steam-only values are put back afterwards, so they aren't saved.
	/// </summary>
	public Config PartyHostConfig(PartyLaunch launch, int players)
	{
		return WithSteamValues(delegate
		{
			S.Hosting = true;
			S.Players = Math.Max(2, Math.Min(Config.MaxPlayers, players));
			S.HostPassword = launch.Password ?? "";
			S.Upnp = false;
		});
	}

	/// <summary>The Steam party member's config: joining the host through the local end of the Steam tunnel.</summary>
	public Config PartyMemberConfig(PartyLaunch launch, int tunnelPort)
	{
		return WithSteamValues(delegate
		{
			S.Hosting = false;
			S.JoinAddress = "127.0.0.1";
			S.JoinPort = tunnelPort;
			S.JoinPassword = launch.Password ?? "";
		});
	}

	private Config WithSteamValues(Action set)
	{
		LauncherSettings s = S;
		(bool hosting, int players, string hostPw, bool upnp, string join, int joinPort, string joinPw) saved = (s.Hosting, s.Players, s.HostPassword, s.Upnp, s.JoinAddress, s.JoinPort, s.JoinPassword);
		try
		{
			set();
			MainForm.ApplyPlay(Cfg, s);
			return Cfg;
		}
		finally
		{
			(s.Hosting, s.Players, s.HostPassword, s.Upnp, s.JoinAddress, s.JoinPort, s.JoinPassword) = saved;
		}
	}
}
