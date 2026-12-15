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
	/// otherwise a client only with the direct connection open on Join (<see cref="SetDirectOpen"/>).
	/// </summary>
	public Role Role { get; private set; } = Role.Host;

	public bool IsClient => Role == Role.Client;

	/// <summary>
	/// This player sets up the game (Game setup, the save picker): they own a Steam party (or are making one), or have
	/// the direct connection open on Host outside a party.
	/// </summary>
	public bool CanSetUp { get; private set; }

	/// <summary><see cref="Role"/> or <see cref="CanSetUp"/> changed.</summary>
	public event Action RoleChanged;

	private bool _directOpen;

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

	/// <summary>The Play page's direct connection is open (true) or not; its Host / Join choice is <see cref="LauncherSettings.Hosting"/>.</summary>
	public void SetDirectOpen(bool open)
	{
		_directOpen = open;
		UpdateRole();
	}

	/// <summary>Works out <see cref="Role"/> and <see cref="CanSetUp"/> again (the party or the direct connection changed); raises <see cref="RoleChanged"/>.</summary>
	public void UpdateRole()
	{
		PartyPhase phase = SteamService.Available ? SteamParty.Phase : PartyPhase.None;
		bool directJoin = _directOpen && !S.Hosting;
		Role role = phase == PartyPhase.Lobby ? (SteamParty.IsHost ? Role.Host : Role.Client)
			: phase == PartyPhase.Joining ? Role.Client
			: phase == PartyPhase.Creating ? Role.Host
			: directJoin ? Role.Client : Role.Host;
		bool setUp = phase == PartyPhase.Lobby ? SteamParty.IsHost
			: phase == PartyPhase.Creating || (phase == PartyPhase.None && _directOpen && S.Hosting);
		if (role != Role || setUp != CanSetUp)
		{
			Role = role;
			CanSetUp = setUp;
			RoleChanged?.Invoke();
		}
	}

	/// <summary>
	/// Teams by colour: each player's colour from their choices in slot order (-1 = automatic). An automatic player gets
	/// the lowest colour nobody picked (and no automatic player before them got), so each is a group of its own - as the
	/// host's game decides it.
	/// </summary>
	public static int[] FinalColors(IReadOnlyList<int> picks)
	{
		int[] final = new int[picks.Count];
		bool[] taken = new bool[Pings.Colors.Length];
		foreach (int p in picks)
		{
			if (p >= 0 && p < taken.Length)
			{
				taken[p] = true;
			}
		}
		for (int i = 0; i < picks.Count; i++)
		{
			int p = picks[i];
			if (p < 0 || p >= taken.Length)
			{
				p = Array.IndexOf(taken, false);
				if (p < 0)
				{
					// more players than colours can't happen (at most Config.MaxPlayers = 8): share the last one
					p = taken.Length - 1;
				}
				taken[p] = true;
			}
			final[i] = p;
		}
		return final;
	}

	/// <summary>The Steam party's colour groups (its members' colours, <see cref="FinalColors"/>), at least 1.</summary>
	public static int PartyColonies()
	{
		IReadOnlyList<PartyMember> members = SteamParty.Members ?? new List<PartyMember>();
		return Math.Max(1, FinalColors(members.Select(m => m.Color).ToList()).Distinct().Count());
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
		// 0.25.15: the tick rate when it isn't the game's own (the party sees the host's rule with the game); 0.25.16: the
		// client simulation when it's off
		return GameSummary() + (S.TickRate != Config.DefaultTickRate ? " · " + S.TickRate + " ticks/s" : "") + (S.ClientSim ? "" : " · client simulation off");
	}

	private string GameSummary()
	{
		LauncherSettings s = S;
		if (s.HostGame == "new")
		{
			string size = s.MapScale > 1.0
				? " · map x" + s.MapScale.ToString("0.##", CultureInfo.InvariantCulture) + " (zombies: " + new[] { "fewer far", "normal total", "normal density" }[Math.Max(0, Math.Min(2, s.ZombieSpread))]
					+ (s.ZombieTypes == 0 ? ", types stretched" : ", normal type distances") + (s.ZombieExtras == 0 ? ", more villages/giants" : "") + ")"
				: "";
			int n = PlannedColonies();
			string colonies = n > 1 ? " · " + s.ColoniesText(n) + " (zombies between: " + BandText() + (s.EvenStarts ? ", even starts" : "") + (s.ColonyExtras ? "" : ", no villages/giants") + ")" : "";
			return "New survival: " + ThemeLabel(s.NewTheme) + ", " + SeedBook.DurationText(SeedBook.Durations[s.NewDur]) + ", " + SeedBook.PopulationNames[s.NewPop]
				+ ", " + (s.SeedRandom || s.NewSeed == "" ? "random seed" : "seed " + s.NewSeed) + size + colonies;
		}
		if (s.HostGame == "custom")
		{
			if (string.IsNullOrEmpty(s.CustomLevel))
			{
				return "Custom level: none picked yet";
			}
			CustomLevel level = HostCustomLevel();
			if (level == null)
			{
				return "Custom level: its file wasn't found - pick it again";
			}
			// a level without a theme of its own takes the one chosen for it on Game setup
			return "Custom level: " + level.Title + (level.Author.Length > 0 ? " by " + level.Author : "") + (level.Workshop ? " · Steam Workshop" : "")
				+ (level.Theme == 0 ? " · " + ThemeLabel(s.NewTheme) : "");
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
		return "Load save \"" + s.HostSave + "\"" + (save.Teams != null ? " · " + save.PlayersText : "");
	}

	/// <summary>0.22.0: the players the host's game is for - the Steam party's members while in one, else Players.</summary>
	public int PlannedPlayers()
	{
		return SteamService.Available && SteamParty.InParty ? Math.Max(2, SteamParty.Members.Count) : S.Players;
	}

	/// <summary>
	/// Teams by colour: the colonies the host's new map gets - the Steam party's colour groups while in one, else the
	/// direct host's choice (<see cref="LauncherSettings.DirectColonyCount"/>). 1: one colony everyone shares.
	/// </summary>
	public int PlannedColonies()
	{
		return Math.Min(SeedBook.MaxColonies, SteamService.Available && SteamParty.InParty ? PartyColonies() : S.DirectColonyCount());
	}

	/// <summary>
	/// The command line of a hidden run of this exe that makes the host's new map exactly as hosting would now (the
	/// config <see cref="MainForm.ApplyPlay"/> makes for the host, with the planned players and colonies) and writes its picture to
	/// <paramref name="png"/> (--map-preview: no network, the game closes once the map is made).
	/// </summary>
	public string MapPreviewArgs(string png)
	{
		LauncherSettings s = S;
		Config c = new Config();
		int colonies = PlannedColonies();
		(bool hosting, int players, string game) saved = (s.Hosting, s.Players, s.HostGame);
		try
		{
			s.Hosting = true;
			s.Players = Math.Max(2, Math.Min(Config.MaxPlayers, PlannedPlayers()));
			s.HostGame = "new";
			MainForm.ApplyPlay(c, s, colonies);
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

	/// <summary>True if the host's choice can't start yet (a save to load or a custom level isn't picked, or it's gone).</summary>
	public bool HostGameIncomplete => S.HostGame == "load" ? string.IsNullOrEmpty(S.HostSave) || SaveFiles.Find(Info.SaveDir, S.HostSave) == null
		: S.HostGame == "custom" && HostCustomLevel() == null;

	/// <summary>The custom level read last (<see cref="HostCustomLevel"/>): its file, that file's time and what was read (null: unreadable).</summary>
	private (string path, DateTime time, CustomLevel level) _customLevel;

	/// <summary>
	/// The host's picked custom level (its header, read again only when the file changed), or null when the host isn't
	/// starting one, none is picked, or its file is gone or isn't a level.
	/// </summary>
	public CustomLevel HostCustomLevel()
	{
		string path = S.HostGame == "custom" ? S.CustomLevel : null;
		if (string.IsNullOrEmpty(path))
		{
			return null;
		}
		DateTime time;
		try
		{
			time = File.GetLastWriteTimeUtc(path);
		}
		catch
		{
			return null;
		}
		if (!string.Equals(_customLevel.path, path, StringComparison.OrdinalIgnoreCase) || _customLevel.time != time)
		{
			_customLevel = (path, time, CustomLevels.Read(path));
		}
		return _customLevel.level;
	}

	/// <summary>The name this PC plays under in the game (the Steam name, or the launcher's name without Steam).</summary>
	public string MyPlayerName => MainForm.SteamName() ?? S.Name ?? "";

	/// <summary>The host's picked save (loading a save), or null.</summary>
	public SaveFile HostSaveFile => S.HostGame == "load" && !string.IsNullOrEmpty(S.HostSave) ? SaveFiles.Find(Info.SaveDir, S.HostSave) : null;

	/// <summary>
	/// The teams of the save the game resumes, for the lobby: in a Steam party the host's picked save (the host's own, a
	/// member's from the lobby data "saveteams"); outside one the direct host's picked save. Null for a new game, or a
	/// save without a .tabmp.
	/// </summary>
	public SaveTeams ActiveSaveTeams()
	{
		if (SteamService.Available && SteamParty.InParty)
		{
			return SteamParty.IsHost ? HostSaveFile?.Teams : SteamParty.SaveTeams;
		}
		return CanSetUp ? HostSaveFile?.Teams : null;
	}

	/// <summary>The picture of the host's own base in the picked save, and what it shows; null without one.</summary>
	public SaveShot HostGameShot(out string caption)
	{
		SaveFile save = HostSaveFile;
		SaveShot shot = save == null ? null : SaveFiles.OwnShot(SaveFiles.Shots(save), MyPlayerName, save.Teams);
		caption = SaveFiles.ShotCaption(shot, MyPlayerName);
		return shot;
	}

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

	/// <summary>
	/// Single player loads the engine and command desk without a co-op session. The game keeps its own
	/// menus, campaign and survival. The next co-op start sets its mode again from the settings.
	/// </summary>
	public Config SinglePlayerConfig()
	{
		Cfg.Mode = Mode.Off;
		Cfg.Dx11 = S.Dx11;
		return Cfg;
	}

	/// <summary>The host or join config from the settings (direct connect).</summary>
	public Config DirectConfig()
	{
		MainForm.ApplyPlay(Cfg, S, PlannedColonies());
		Cfg.PartyWaitFor = 0;
		return Cfg;
	}

	/// <summary>
	/// The Steam party host's config: hosting on the usual port without UPnP (the party connects through Steam), with
	/// the party's password, size and colour groups. The Steam-only values are put back afterwards, so they aren't saved.
	/// <paramref name="waitFor"/>: how many players the game waits for before it starts (0: the whole party).
	/// </summary>
	public Config PartyHostConfig(PartyLaunch launch, int players, int waitFor = 0)
	{
		return WithSteamValues(delegate
		{
			S.Hosting = true;
			S.Players = Math.Max(2, Math.Min(Config.MaxPlayers, players));
			S.HostPassword = launch.Password ?? "";
			S.Upnp = false;
			Cfg.PartyWaitFor = Math.Max(0, Math.Min(Config.MaxPlayers, waitFor));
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
		int colonies = PlannedColonies();
		(bool hosting, int players, string hostPw, bool upnp, string join, int joinPort, string joinPw) saved = (s.Hosting, s.Players, s.HostPassword, s.Upnp, s.JoinAddress, s.JoinPort, s.JoinPassword);
		try
		{
			set();
			MainForm.ApplyPlay(Cfg, s, colonies);
			return Cfg;
		}
		finally
		{
			(s.Hosting, s.Players, s.HostPassword, s.Upnp, s.JoinAddress, s.JoinPort, s.JoinPassword) = saved;
		}
	}
}
