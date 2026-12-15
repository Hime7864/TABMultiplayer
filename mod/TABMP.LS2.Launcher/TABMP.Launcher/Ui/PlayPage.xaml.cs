using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TABMP.Launcher.Steam;
using TABMP.Net;

namespace TABMP.Launcher.Ui;

/// <summary>
/// How a member's colour and team show (<see cref="PlayPage"/> works it out): the colour, dimmed when it isn't the
/// member's own choice (automatic, or a newcomer to a saved game put in a team), the line under the name, its tooltip,
/// and a resumed save's marks.
/// </summary>
internal sealed class SeatLook
{
	public int Color;

	public bool Dim;

	public bool Team;

	public string Text;

	public string Tip;

	/// <summary>A resumed save: the save knows this player (their colour is the save's).</summary>
	public bool Saved;

	/// <summary>A resumed save: a player the save doesn't know (they join a team).</summary>
	public bool New;
}

/// <summary>A friend's TABMP party in the Play page's "Friends playing" list, with its Join button.</summary>
public sealed class FriendPartyVm : Notifier
{
	private string _name;

	private ImageSource _avatar;

	private string _detail;

	private Brush _detailBrush;

	private bool _canJoin;

	private string _tip;

	public ulong FriendId { get; set; }

	public ulong LobbyId { get; set; }

	public string Name
	{
		get => _name;
		set
		{
			Set(ref _name, value);
			Initial = Avatars.Initial(value);
			Raise(nameof(Initial));
		}
	}

	public string Initial { get; private set; }

	public ImageSource Avatar
	{
		get => _avatar;
		set => Set(ref _avatar, value);
	}

	/// <summary>"In a TABMP party · 2/8 players", or why Join is off.</summary>
	public string Detail
	{
		get => _detail;
		set => Set(ref _detail, value);
	}

	public Brush DetailBrush
	{
		get => _detailBrush;
		set => Set(ref _detailBrush, value);
	}

	public bool CanJoin
	{
		get => _canJoin;
		set => Set(ref _canJoin, value);
	}

	public string Tip
	{
		get => _tip;
		set => Set(ref _tip, value);
	}
}

/// <summary>A party member card (or an open slot).</summary>
public sealed class MemberVm : Notifier
{
	public ulong Id { get; private set; }

	public bool IsEmpty { get; private set; }

	public bool IsMe { get; private set; }

	public string Name { get; private set; }

	public string Initial { get; private set; }

	public ImageSource Avatar { get; private set; }

	public bool IsHost { get; private set; }

	public bool VersionBad { get; private set; }

	public string VersionText { get; private set; }

	public string VersionShort { get; private set; }

	public string PillText { get; private set; }

	public string PillGlyph { get; private set; }

	public Brush PillForeground { get; private set; }

	public Brush PillBackground { get; private set; }

	/// <summary>The card's frame: the member's state (host, ready, not ready, another version).</summary>
	public Brush RingBrush { get; private set; }

	/// <summary>Teams by colour: the avatar's outline in the member's colour; one that isn't their own choice (automatic,
	/// or a team on a resumed save) dimmed and dashed.</summary>
	public Brush ColorBrush { get; private set; }

	public double ColorOpacity { get; private set; }

	public DoubleCollection ColorDash { get; private set; }

	public string ColorTip { get; private set; }

	/// <summary>"Team blue" when others share the colony, else the colour's name (a newcomer to a save: the team they join).</summary>
	public string TeamText { get; private set; }

	public bool IsTeam { get; private set; }

	/// <summary>A resumed save knows this player: their colour is the save's (locked).</summary>
	public bool IsSaved { get; private set; }

	/// <summary>A resumed save doesn't know this player: "Not in this save".</summary>
	public bool IsNew { get; private set; }

	/// <summary>Your own slot: the colour can be chosen (not when the save sets it).</summary>
	public bool CanPickColor { get; private set; }

	/// <summary>Your own slot while you aren't ready: its "Not ready" pill pulses so you notice it.</summary>
	public bool Pulse { get; private set; }

	private static readonly Brush PillGood = Fx.Brush(0x26A6D35E);
	private static readonly Brush PillHost = Fx.Brush(0x26E8C060);
	private static readonly Brush PillWarn = Fx.Brush(0x2EF0A040);
	private static readonly Brush RingWarn = Fx.Brush(0xB4F0A040);
	private static readonly DoubleCollection AutoDash = Frozen(new DoubleCollection { 2, 1.2 });

	private static DoubleCollection Frozen(DoubleCollection d)
	{
		d.Freeze();
		return d;
	}

	public static MemberVm Empty() => new MemberVm { IsEmpty = true };

	internal static MemberVm For(PartyMember m, bool inParty, SeatLook look)
	{
		MemberVm vm = new MemberVm { Id = m.Id };
		vm.Update(m, inParty, look);
		return vm;
	}

	/// <summary>Shows a member; <paramref name="inParty"/> false: you, before a party exists.</summary>
	internal void Update(PartyMember m, bool inParty, SeatLook look)
	{
		IsMe = m.IsMe;
		Name = (m.Name ?? "?") + (m.IsMe ? " (you)" : "");
		Initial = Avatars.Initial(m.Name);
		Avatar = Avatars.Get(m.Id);
		IsHost = m.IsHost;
		VersionBad = !m.VersionOk;
		VersionShort = "TABMP " + (string.IsNullOrEmpty(m.ModVersion) ? "?" : m.ModVersion);
		VersionText = "Different TABMP version: " + VersionShort + " (you have " + ModInfo.Version + "). Every player needs the same version.";
		if (!inParty)
		{
			(PillText, PillGlyph, PillForeground, PillBackground, RingBrush) = ("You", "\uE77B", Fx.Accent, PillHost, Fx.Accent);
		}
		else if (m.IsHost)
		{
			(PillText, PillGlyph, PillForeground, PillBackground, RingBrush) = ("Host", "\uE734", Fx.Accent, PillHost, Fx.Accent);
		}
		else if (m.Ready)
		{
			(PillText, PillGlyph, PillForeground, PillBackground, RingBrush) = ("Ready", "\uE73E", Fx.Good, PillGood, Fx.Good);
		}
		else
		{
			(PillText, PillGlyph, PillForeground, PillBackground, RingBrush) = ("Not ready", "\uE916", Fx.Warn, PillWarn, RingWarn);
		}
		Pulse = inParty && m.IsMe && !m.IsHost && !m.Ready;
		if (VersionBad)
		{
			RingBrush = Fx.Bad;
		}
		ColorBrush = Fx.PlayerColors[look.Color];
		ColorOpacity = look.Dim ? 0.45 : 1.0;
		ColorDash = look.Dim ? AutoDash : null;
		IsTeam = look.Team;
		TeamText = look.Text;
		ColorTip = look.Tip;
		IsSaved = look.Saved;
		IsNew = look.New;
		CanPickColor = m.IsMe && !look.Saved;
		Raise("");
	}

	public void SetAvatar(ImageSource img)
	{
		Avatar = img;
		Raise(nameof(Avatar));
	}
}

/// <summary>
/// The Play page: your Steam profile and in-game name, the Steam party (members, ready states, invites, start / join),
/// and the direct connection (host on a port or join an address / invite link - <see cref="MainForm"/>'s Play page).
/// </summary>
internal partial class PlayPage : UserControl, IPage
{
	private readonly LauncherWindow _w;

	private UiContext Ctx => _w.Ctx;

	private LauncherSettings S => _w.Ctx.S;

	private readonly ObservableCollection<MemberVm> _members = new ObservableCollection<MemberVm>();

	/// <summary>Friends to invite once the party being created exists.</summary>
	private readonly List<ulong> _pendingInvites = new List<ulong>();

	/// <summary>The "Friends playing" list: the friends' TABMP parties (<see cref="SteamParty.FriendParties"/>).</summary>
	private readonly ObservableCollection<FriendPartyVm> _friendParties = new ObservableCollection<FriendPartyVm>();

	private bool _steamConnecting = true;

	private bool _binding;

	private PartyPhase _lastPhase = (PartyPhase)(-1);

	/// <summary>The host info last sent to the party, and the party's host then.</summary>
	private string _sentHostInfo;

	private ulong _sentHostId;

	/// <summary>The colonies planned last (a change updates the host's game, Game setup and the party's info).</summary>
	private int _plannedColonies = -1;

	/// <summary>
	/// A resumed save (two colonies or more): the plan for the players here (null otherwise), where you are in it, and
	/// the colours of the save's colonies (a newcomer picks only among them).
	/// </summary>
	private TeamPlan _plan;

	private int _planMe = -1;

	private int[] _saveColors;

	private string _publicIp;

	/// <summary>Whether the internet address shows masked (it starts masked on every launch).</summary>
	private bool _publicIpMasked = true;

	private bool _querying;

	private bool _removedOnce;

	private bool _applyingInvite;

	private readonly DispatcherTimer _lobbyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };

	/// <summary>Looks for the friends' parties again while the page shows.</summary>
	private readonly DispatcherTimer _friendPartiesTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };

	private readonly DispatcherTimer _fwTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };

	public PlayPage(LauncherWindow w)
	{
		_w = w;
		InitializeComponent();
		MembersList.ItemsSource = _members;
		FriendPartiesList.ItemsSource = _friendParties;
		PlayersBox.Items.Add("2 players (recommended)");
		for (int i = 3; i <= Config.MaxPlayers; i++)
		{
			PlayersBox.Items.Add(i + " players (3+ player mode)");
		}
		PlayersBox.ToolTip = "2 players: the proven 2-player mode. 3 to " + Config.MaxPlayers + " players: orders go through the host, and the game runs at the slowest PC's pace.";
		JoinAddr.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(JoinAddr_TextChanged));
		List<string> lan = UiContext.LanAddresses();
		LanIp.Text = lan.Count == 0 ? "none found" : lan[0];
		if (lan.Count > 1)
		{
			LanIp.ToolTip = "All local addresses: " + string.Join(", ", lan);
		}
		_lobbyTimer.Tick += delegate
		{
			if (IsVisible && JoinPanel.IsVisible)
			{
				QueryLobby(userAsked: false);
			}
		};
		_lobbyTimer.Start();
		_friendPartiesTimer.Tick += delegate
		{
			if (IsVisible && !_steamConnecting)
			{
				SteamParty.ScanFriendParties();
			}
		};
		_friendPartiesTimer.Start();
		_fwTimer.Tick += delegate
		{
			_fwTimer.Stop();
			CheckFirewall();
		};
		Ctx.SetupChanged += OnSetupChanged;
		_w.LaunchOptionsChanged += CheckLaunchOptions;
		_w.InstallingChanged += ShowStableBanner;
		PartyGame.TickRateChanged += OnTickRate;
		DirectGame.TickRateChanged += OnTickRate;
		PartyGame.ClientSimChanged += OnClientSim;
		DirectGame.ClientSimChanged += OnClientSim;
		Bind();
		FetchPublicIp();
		UpdateMe();
		RefreshParty();
		CheckLaunchOptions();
		ShowStableBanner();
	}

	public void Detach()
	{
		_lobbyTimer.Stop();
		_friendPartiesTimer.Stop();
		_fwTimer.Stop();
		Ctx.SetupChanged -= OnSetupChanged;
		_w.LaunchOptionsChanged -= CheckLaunchOptions;
		_w.InstallingChanged -= ShowStableBanner;
	}

	// ---------------------------------------------------------------- binding

	public void Bind()
	{
		_binding = true;
		try
		{
			NameBox.Text = S.Name;
			PlayersBox.SelectedIndex = Math.Max(2, Math.Min(Config.MaxPlayers, S.Players)) - 2;
			HostPort.Text = S.Port.ToString(CultureInfo.InvariantCulture);
			HostPw.Text = S.HostPassword;
			UpnpBox.IsChecked = S.Upnp;
			JoinAddr.Items.Clear();
			foreach (string h in S.RecentHosts)
			{
				JoinAddr.Items.Add(h);
			}
			JoinAddr.Text = S.JoinAddress;
			JoinPort.Text = S.JoinPort.ToString(CultureInfo.InvariantCulture);
			JoinPw.Text = S.JoinPassword;
			(S.Hosting ? ModeHost : ModeJoin).IsChecked = true;
			SteamParty.SetColor(S.Color);
		}
		finally
		{
			_binding = false;
		}
		UpdateHostJoin();
		DirectRoleChanged();
		UpdateInstallLine();
	}

	public void OnShown()
	{
		UpdateGame();
		UpdateInstallLine();
		SteamParty.ScanFriendParties();
		CheckLaunchOptions();
		if (HostPanel.IsVisible)
		{
			CheckFirewall();
		}
		else if (JoinPanel.IsVisible)
		{
			QueryLobby(userAsked: false);
		}
	}

	private void OnSetupChanged()
	{
		PushHostInfo();
		// a save picked (or a new game): its teams set the slots' colours
		RefreshParty();
	}

	/// <summary>
	/// The "The game" boxes: the host's choice (with New game / Custom level / Load save), or what the party's host chose
	/// (a member); a save's picture of the player's own base and its players in their colonies' colours with it, or a
	/// custom level's own picture.
	/// </summary>
	private void UpdateGame()
	{
		string mine = Ctx.HostGameSummary();
		bool warn = Ctx.HostGameIncomplete;
		SaveShot own = Ctx.HostGameShot(out string ownCaption);
		ImageSource ownImg = SaveFiles.Picture(own?.Jpeg);
		CustomLevel level = Ctx.HostCustomLevel();
		if (level?.Preview != null)
		{
			ownImg = SaveFiles.Picture(level.Preview);
			ownCaption = level.Title;
		}
		SaveTeams ownTeams = Ctx.HostSaveFile?.Teams;
		DirectGame.Show("The game", mine, warn, canChange: true, ownImg, ownCaption);
		DirectGame.ShowTeams(ownTeams);
		DirectGame.ShowTickRate(S.TickRate);
		PartyGame.ShowTickRate(S.TickRate);
		DirectGame.ShowClientSim(S.ClientSim);
		PartyGame.ShowClientSim(S.ClientSim);
		if (SteamService.Available && SteamParty.InParty && !SteamParty.IsHost)
		{
			IReadOnlyList<PartyMember> members = SteamParty.Members ?? new List<PartyMember>();
			SaveShot shot;
			string caption;
			if (_plan != null && _planMe >= 0 && SteamParty.HostShots != null)
			{
				// a resumed save: the colony the game gives you
				bool saved = _plan.Saved[_planMe];
				shot = SteamParty.HostShots.FirstOrDefault(s => s.Seat == _plan.Colony[_planMe]);
				caption = shot == null ? null : saved ? "Your colony when the host saved" : "The colony you join" + (string.IsNullOrEmpty(shot.Name) ? "" : " (" + shot.Name + ")");
			}
			else
			{
				int me = members.ToList().FindIndex(m => m.IsMe);
				shot = SaveFiles.ShotFor(SteamParty.HostShots, members.Select(m => m.Name).ToList(), me, out bool byName);
				caption = shot == null ? null
					: shot.Seat < 0 ? "Your colony when the host saved"
					: byName ? "Your base when the host saved"
					: "Probably your base: player " + (shot.Seat + 1) + "'s" + (string.IsNullOrEmpty(shot.Name) ? "" : " (" + shot.Name + "'s)") + " colony - you aren't in this save under your name";
			}
			PartyGame.Show("The host's game", string.IsNullOrWhiteSpace(SteamParty.HostInfo) ? "The host hasn't chosen yet." : SteamParty.HostInfo, warn: false, canChange: false, SaveFiles.Picture(shot?.Jpeg), caption);
			PartyGame.ShowTeams(SteamParty.SaveTeams);
		}
		else
		{
			PartyGame.Show(SteamService.Available && SteamParty.IsHost ? "The game · the party sees it" : "The game", mine, warn, canChange: true, ownImg, ownCaption);
			PartyGame.ShowTeams(ownTeams);
		}
	}

	/// <summary>Shows the install line only when something is wrong (missing files, an unknown game build).</summary>
	public void UpdateInstallLine()
	{
		InstallLine.Text = Ctx.InstallSummary(out bool ok);
		InstallLine.ToolTip = "Game folder: " + Ctx.GameDir;
		InstallLine.Foreground = Fx.Bad;
		InstallDot.Fill = Fx.Bad;
		InstallRow.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
	}

	public void FlagName()
	{
		Fx.SetInvalid(NameBox, true);
		NameBox.Focus();
	}

	private void NameBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		Fx.SetInvalid(NameBox, false);
		if (!_binding)
		{
			S.Name = NameBox.Text;
		}
	}

	// ---------------------------------------------------------------- Steam: you

	private void UpdateMe()
	{
		if (SteamService.Available)
		{
			MeName.Text = SteamService.MyName;
			MeInitial.Text = Avatars.Initial(SteamService.MyName);
			MeAvatar.ImageSource = Avatars.Get(SteamService.MyId);
			MeSub.Text = SteamParty.InParty ? (SteamParty.IsHost ? "Hosting a Steam party" : "In a Steam party") : "Signed in to Steam";
		}
		else
		{
			string n = string.IsNullOrWhiteSpace(S.Name) ? "Player" : S.Name;
			MeName.Text = n;
			MeInitial.Text = Avatars.Initial(n);
			MeAvatar.ImageSource = null;
			MeSub.Text = _steamConnecting ? "Connecting to Steam..." : "Playing without Steam";
		}
	}

	public void SteamConnecting()
	{
		_steamConnecting = true;
		UpdateMe();
		RefreshParty();
	}

	public void SteamReady()
	{
		_steamConnecting = false;
		string steamName = MainForm.SteamName();
		if (steamName != null)
		{
			// Steam players play under their Steam name: no custom name
			S.Name = steamName;
			_binding = true;
			NameBox.Text = S.Name;
			_binding = false;
		}
		NamePanel.Visibility = steamName != null ? Visibility.Collapsed : Visibility.Visible;
		if (!SteamService.Available)
		{
			DirectToggle.IsChecked = true;
		}
		UpdateMe();
		RefreshParty();
		SteamParty.ScanFriendParties();
	}

	public void AvatarArrived(ulong id)
	{
		if (id == SteamService.MyId)
		{
			MeAvatar.ImageSource = Avatars.Get(id);
		}
		foreach (MemberVm vm in _members.Where(m => m.Id == id && !m.IsEmpty))
		{
			vm.SetAvatar(Avatars.Get(id));
		}
		foreach (FriendPartyVm vm in _friendParties.Where(p => p.FriendId == id))
		{
			vm.Avatar = Avatars.Get(id);
		}
	}

	public void PersonaChanged(ulong id)
	{
		if (id == SteamService.MyId)
		{
			UpdateMe();
		}
		if (_members.Any(m => m.Id == id))
		{
			RefreshParty();
		}
		else if (_friendParties.Any(p => p.FriendId == id))
		{
			ShowFriendParties();
		}
	}

	// ---------------------------------------------------------------- Steam: the party

	public void PartyChanged()
	{
		if (SteamParty.InParty && _pendingInvites.Count > 0)
		{
			foreach (ulong id in _pendingInvites)
			{
				if (!SteamParty.Invite(id))
				{
					_w.Toast("Couldn't invite " + SteamService.NameOf(id) + ".", ToastKind.Warn);
				}
			}
			_pendingInvites.Clear();
		}
		if (SteamParty.Phase == PartyPhase.None)
		{
			_pendingInvites.Clear();
			_sentHostInfo = null;
		}
		PushHostInfo();
		UpdateMe();
		_w.RefreshRail();
		RefreshParty();
		// this player's own party leaves the list (or comes back to it)
		SteamParty.ScanFriendParties();
	}

	/// <summary>What's known about the friends' parties changed.</summary>
	public void FriendPartiesChanged() => ShowFriendParties();

	/// <summary>
	/// The "Friends playing" list (out of a party, or in one: then Join says to leave it first), each with Join or why
	/// it's off (another version, removed, started, full).
	/// </summary>
	private void ShowFriendParties()
	{
		PartyPhase phase = SteamService.Available ? SteamParty.Phase : PartyPhase.None;
		IReadOnlyList<FriendParty> parties = SteamService.Available && !_steamConnecting && (phase == PartyPhase.None || phase == PartyPhase.Lobby) ? SteamParty.FriendParties : new List<FriendParty>();
		if (!parties.Select(p => p.LobbyId).SequenceEqual(_friendParties.Select(v => v.LobbyId)) || !parties.Select(p => p.FriendId).SequenceEqual(_friendParties.Select(v => v.FriendId)))
		{
			_friendParties.Clear();
			foreach (FriendParty p in parties)
			{
				_friendParties.Add(new FriendPartyVm { FriendId = p.FriendId, LobbyId = p.LobbyId });
			}
		}
		for (int i = 0; i < parties.Count; i++)
		{
			FriendParty p = parties[i];
			FriendPartyVm vm = _friendParties[i];
			string why = SteamParty.WhyNotJoin(p);
			string size = p.Members > 0 ? " · " + p.Members + "/" + p.Max + " players" : "";
			vm.Name = SteamService.NameOf(p.FriendId);
			vm.Avatar = Avatars.Get(p.FriendId);
			vm.CanJoin = why == null;
			vm.Detail = (why ?? "In a TABMP party") + size;
			vm.DetailBrush = why == null ? Fx.Good : Fx.Sub;
			vm.Tip = why ?? "Join " + vm.Name + "'s party";
		}
		FriendPartiesPanel.Visibility = parties.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
	}

	/// <summary>A friend's party's Join: joins it the way accepting their invite does (<see cref="JoinLobby"/>).</summary>
	private void JoinFriendParty_Click(object sender, RoutedEventArgs e)
	{
		if (!((sender as FrameworkElement)?.Tag is FriendPartyVm vm))
		{
			return;
		}
		FriendParty p = SteamParty.FriendParties.FirstOrDefault(x => x.LobbyId == vm.LobbyId);
		string why = p == null ? "it's gone" : SteamParty.WhyNotJoin(p);
		if (why != null)
		{
			_w.Toast("Can't join " + vm.Name + "'s party: " + why + ".", ToastKind.Warn);
			ShowFriendParties();
			return;
		}
		LauncherLog.Info($"Steam: joining {p.FriendId}'s party ({p.LobbyId}) from the friends playing list");
		JoinLobby(p.LobbyId);
	}

	/// <summary>The host tells the party what it will start, with the pictures of the picked save's bases.</summary>
	private void PushHostInfo()
	{
		if (SteamService.Available && SteamParty.IsHost)
		{
			if (_sentHostId != SteamParty.HostId)
			{
				// made the host (the host left or handed the party over): our game is the party's now
				_sentHostId = SteamParty.HostId;
				_sentHostInfo = null;
			}
			string summary = Ctx.HostGameSummary();
			if (summary != _sentHostInfo)
			{
				_sentHostInfo = summary;
				SteamParty.SetHostInfo(summary);
			}
			SaveFile save = Ctx.HostSaveFile;
			// resuming a save: its teams, so every launcher shows who keeps which colony
			SteamParty.SetSaveTeams(save?.Teams?.Format() ?? "");
			List<SaveShot> shots = save == null ? null : SaveFiles.Shots(save);
			string id = shots == null ? "" : ((uint)(save.Name.ToLowerInvariant() + "|" + File.GetLastWriteTimeUtc(System.IO.Path.ChangeExtension(save.Path, SaveFiles.ShotsExtension)).Ticks).GetHashCode()).ToString("x8");
			SteamParty.SetHostShots(id, () => shots.Take(SteamParty.MaxShots)
				.Select(s => new SaveShot { Seat = s.Seat, Name = s.Name, Jpeg = SaveFiles.Shrink(s.Jpeg, SteamParty.MaxShotBytes) })
				.Where(s => s.Jpeg != null)
				.ToList());
		}
	}

	private void RefreshParty()
	{
		Ctx.UpdateRole();
		// teams by colour: the colonies follow the party's colours (or the direct host's choice)
		int planned = Ctx.PlannedColonies();
		if (planned != _plannedColonies)
		{
			_plannedColonies = planned;
			Ctx.RaiseSetupChanged();
		}
		bool avail = SteamService.Available;
		Fx.Show(SteamBanner, !_steamConnecting && !avail);
		if (!_steamConnecting && !avail)
		{
			SteamBannerText.Text = SteamService.UnavailableReason;
		}
		PartyCard.Visibility = !_steamConnecting && !avail ? Visibility.Collapsed : Visibility.Visible;
		PartyPhase phase = avail ? SteamParty.Phase : PartyPhase.None;
		bool busy = _steamConnecting || phase == PartyPhase.Creating || phase == PartyPhase.Joining;
		PartyBusyText.Text = _steamConnecting ? "Connecting to Steam..." : phase == PartyPhase.Creating ? "Creating the party..." : "Joining the party...";
		PartyBusy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
		bool none = !busy && avail && phase == PartyPhase.None;
		bool lobby = !busy && avail && phase == PartyPhase.Lobby;
		// the eight slots: while the party is being made you and open slots, in it you and the others (none before)
		bool slots = lobby || (!_steamConnecting && avail && phase == PartyPhase.Creating);
		PartyNone.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
		// the game is chosen in a party (its host) or over the direct connection: not before a party exists
		PartyGame.Visibility = lobby ? Visibility.Visible : Visibility.Collapsed;
		MembersList.Visibility = slots ? Visibility.Visible : Visibility.Collapsed;
		PartyLobby.Visibility = lobby ? Visibility.Visible : Visibility.Collapsed;
		PartyCountChip.Visibility = lobby ? Visibility.Visible : Visibility.Collapsed;
		PartyRoleChip.Visibility = lobby ? Visibility.Visible : Visibility.Collapsed;
		if (phase != _lastPhase)
		{
			_lastPhase = phase;
			if (none)
			{
				Fx.Enter(PartyNone, 0, 10);
			}
			if (lobby)
			{
				Fx.Enter(PartyGame, 0, 10);
				Fx.Enter(PartyLobby, 0, 10);
			}
		}
		// the players the colours are worked out for: the party, or you alone while it's being made
		IReadOnlyList<PartyMember> party = lobby ? SteamParty.Members ?? new List<PartyMember>()
			: new[] { new PartyMember { Id = avail ? SteamService.MyId : 0, Name = avail ? SteamService.MyName : Ctx.MyPlayerName, IsMe = true, VersionOk = true, Color = S.Color } };
		SeatLook[] looks = Looks(party, out List<string> missing);
		if (!slots)
		{
			_members.Clear();
		}
		else
		{
			SyncMembers(party, lobby, looks);
		}
		SaveMissing.Text = "Missing from the save: " + string.Join(", ", missing);
		SaveMissing.Visibility = slots && missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
		UpdateDirect();
		UpdateGame();
		ShowFriendParties();
		if (!lobby)
		{
			return;
		}
		bool isHost = SteamParty.IsHost;
		IReadOnlyList<PartyMember> members = SteamParty.Members ?? new List<PartyMember>();
		PartyCount.Text = members.Count + " / " + Config.MaxPlayers;
		PartyRole.Text = isHost ? "You host" : "You join";
		// Actions
		bool started = SteamParty.HostStarted;
		List<PartyMember> others = members.Where(m => !m.IsMe).ToList();
		List<PartyMember> notReady = others.Where(m => !m.Ready && !m.IsHost).ToList();
		List<PartyMember> badVersion = members.Where(m => !m.VersionOk).ToList();
		ReadyBtn.Visibility = isHost ? Visibility.Collapsed : Visibility.Visible;
		bool ready = SteamParty.MyReady;
		// who the game waits for (the host doesn't ready up): you by your local state, the others by their member data
		List<string> waitingFor = members.Where(m => !m.IsHost && !(m.IsMe ? ready : m.Ready)).Select(m => m.IsMe ? "you" : m.Name).ToList();
		ReadyText.Text = ready ? "Ready" : "Get ready";
		ReadyGlyph.Text = ready ? "\uE73E" : "\uE916";
		// not ready: the accent, so it stands out
		ReadyBtn.Style = (Style)FindResource(ready ? "GoodButton" : "PrimaryButton");
		ReadyBtn.IsEnabled = !started;
		StartBtn.Visibility = isHost && !started ? Visibility.Visible : Visibility.Collapsed;
		StartBtn.IsEnabled = notReady.Count == 0 && badVersion.Count == 0;
		// a host whose players aren't all ready can start with those who are
		ForceStartBtn.Visibility = isHost && !started && notReady.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
		StartBtn.ToolTip = notReady.Count > 0 ? "Waiting for " + string.Join(", ", notReady.Select(m => m.Name)) + " to get ready."
			: badVersion.Count > 0 ? "Every player needs TABMP " + ModInfo.Version + "."
			: null;
		StartText.Text = others.Count == 0 ? "Start now" : "Start game";
		JoinBtn.Visibility = !isHost && started ? Visibility.Visible : Visibility.Collapsed;
		bool waiting = false;
		string status;
		Brush color = Fx.Sub;
		if (badVersion.Count > 0)
		{
			status = "Every player needs TABMP " + ModInfo.Version + ": " + string.Join(", ", badVersion.Select(m => m.Name)) + (badVersion.Count == 1 ? " has " : " have ") + "another version.";
			color = Fx.Bad;
		}
		else if (started && !isHost)
		{
			status = "The host has started the game - join it now.";
			color = Fx.Accent;
		}
		else if (isHost && others.Count == 0)
		{
			status = "No one else yet";
		}
		else if (waitingFor.Count > 0)
		{
			status = "Waiting for: " + string.Join(", ", waitingFor);
			color = Fx.Warn;
			waiting = isHost || ready;
		}
		else
		{
			status = isHost ? "Everyone is ready" : "Everyone is ready - waiting for the host to start";
			color = Fx.Good;
			waiting = !isHost;
		}
		PartyStatus.Text = status;
		PartyStatus.Foreground = color;
		WaitSpinner.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
	}

	/// <summary>The direct connection: in a Steam party (or while making or joining one) the game starts from the party.</summary>
	private void UpdateDirect()
	{
		bool party = SteamService.Available && SteamParty.Phase != PartyPhase.None;
		DirectPartyNote.Visibility = party ? Visibility.Visible : Visibility.Collapsed;
		DirectBody.Visibility = party ? Visibility.Collapsed : Visibility.Visible;
	}

	/// <summary>
	/// How each player's colour shows (in the party's order). A resumed save with two colonies or more: as the game will
	/// decide it (<see cref="SaveTeams.Plan"/>) - a saved player in their colony's colour, a newcomer in the team they
	/// join; else each player's colour, an automatic one the lowest nobody picked (<see cref="UiContext.FinalColors"/>).
	/// <paramref name="missing"/>: the saved players who aren't here.
	/// </summary>
	private SeatLook[] Looks(IReadOnlyList<PartyMember> party, out List<string> missing)
	{
		SaveTeams teams = Ctx.ActiveSaveTeams();
		List<string> names = party.Select(m => m.Name ?? "").ToList();
		List<int> wants = party.Select(m => m.Color).ToList();
		_plan = teams != null && teams.Forced ? teams.Plan(names, wants) : null;
		_planMe = party.ToList().FindIndex(m => m.IsMe);
		missing = _plan?.Missing ?? teams?.MissingFrom(names) ?? new List<string>();
		SeatLook[] looks = new SeatLook[party.Count];
		if (_plan == null)
		{
			_saveColors = null;
			int[] colors = UiContext.FinalColors(wants);
			for (int i = 0; i < party.Count; i++)
			{
				bool auto = wants[i] < 0;
				bool team = colors.Count(x => x == colors[i]) > 1;
				string name = Fx.ColorName(colors[i]);
				looks[i] = new SeatLook
				{
					Color = colors[i],
					Dim = auto,
					Team = team,
					Text = team ? "Team " + name.ToLowerInvariant() : name + (auto ? " (auto)" : ""),
					Tip = (auto ? "Automatic colour: most likely " + name.ToLowerInvariant() + " (the lowest colour nobody picked)" : name)
						+ (team ? " - shares one colony with the other " + name.ToLowerInvariant() + " players" : " - a colony of its own")
				};
			}
			return looks;
		}
		// a newcomer picks among the save's colonies' colours
		_saveColors = teams.Colors.Where(c => c >= 0).Concat(Enumerable.Range(0, party.Count).Where(i => _plan.Saved[i]).Select(i => _plan.Color[i])).Distinct().OrderBy(c => c).ToArray();
		for (int i = 0; i < party.Count; i++)
		{
			int colony = _plan.Colony[i];
			string name = Fx.ColorName(_plan.Color[i]).ToLowerInvariant();
			List<string> mates = Enumerable.Range(0, party.Count).Where(j => j != i && _plan.Colony[j] == colony).Select(j => names[j]).ToList();
			SeatLook look = new SeatLook { Color = _plan.Color[i], Team = mates.Count > 0, Saved = _plan.Saved[i], New = !_plan.Saved[i] };
			if (look.Saved)
			{
				look.Text = look.Team ? "Team " + name : Fx.ColorName(_plan.Color[i]);
				look.Tip = "Colour from the save" + (look.Team ? " - shares the colony with " + string.Join(", ", mates) : " - their colony in the save");
			}
			else
			{
				List<string> owners = teams.NamesOf(colony);
				look.Dim = !_plan.ByPick[i];
				look.Text = look.Team ? "Team " + name + " with " + string.Join(", ", mates)
					: "Takes over " + (owners.Count > 0 ? string.Join(" and ", owners) + "'s colony" : "colony " + (colony + 1));
				look.Tip = "Not in this save: " + look.Text + " (" + name + "). On a saved game a new player joins a team: "
					+ (_plan.ByPick[i] ? "the one of their colour." : "the one with the fewest players here.");
			}
			looks[i] = look;
		}
		return looks;
	}

	/// <summary>
	/// Updates the player cards in place (new ones fade in), then fills up to <see cref="Config.MaxPlayers"/> with open
	/// slots: you in the first slot, the others in the party's order (host first).
	/// </summary>
	private void SyncMembers(IReadOnlyList<PartyMember> party, bool inParty, SeatLook[] looks)
	{
		int i = 0;
		foreach (int p in Enumerable.Range(0, party.Count).OrderByDescending(x => party[x].IsMe))
		{
			PartyMember m = party[p];
			SeatLook look = looks[p];
			if (i < _members.Count && !_members[i].IsEmpty && _members[i].Id == m.Id)
			{
				_members[i].Update(m, inParty, look);
			}
			else
			{
				int found = -1;
				for (int k = i + 1; k < _members.Count; k++)
				{
					if (!_members[k].IsEmpty && _members[k].Id == m.Id)
					{
						found = k;
						break;
					}
				}
				if (found >= 0)
				{
					_members.Move(found, i);
					_members[i].Update(m, inParty, look);
				}
				else
				{
					_members.Insert(i, MemberVm.For(m, inParty, look));
				}
			}
			i++;
		}
		for (; i < Config.MaxPlayers; i++)
		{
			if (i >= _members.Count || !_members[i].IsEmpty)
			{
				_members.Insert(i, MemberVm.Empty());
			}
		}
		while (_members.Count > Config.MaxPlayers)
		{
			_members.RemoveAt(_members.Count - 1);
		}
	}

	// ---------------------------------------------------------------- teams by colour

	private static string ColorChoiceTip(int color) => color < 0
		? "Automatic: the host gives you the lowest colour nobody picked - a colony of your own."
		: Fx.ColorName(color) + ": players with the same colour share one colony (command center, units and resources).";

	/// <summary>Your colour (-1 = automatic): saved, given to the game, and shown to the party.</summary>
	private void SetMyColor(int color)
	{
		S.Color = color >= 0 && color < Fx.PlayerColors.Length ? color : -1;
		SteamParty.SetColor(S.Color);
		Ctx.SaveSettings();
		RefreshParty();
	}

	/// <summary>
	/// Your slot's colour button: the colours to pick from. A resumed save that doesn't know you: only its colonies'
	/// colours (or Auto) - a new player joins a team.
	/// </summary>
	private void MyColor_Click(object sender, RoutedEventArgs e)
	{
		ContextMenu menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
		for (int c = -1; c < Fx.PlayerColors.Length; c++)
		{
			int color = c;
			bool allowed = _saveColors == null || color < 0 || Array.IndexOf(_saveColors, color) >= 0;
			MenuItem item = new MenuItem
			{
				Header = MenuHeader(color < 0 ? "\uE8B1" : null, color < 0 ? null : Fx.PlayerColors[color], Fx.ColorName(color) + (color == S.Color ? "  \u2713" : "")),
				ToolTip = !allowed ? "On a saved game you join a team"
					: _saveColors != null ? (color < 0 ? "Automatic: you join the team with the fewest players here." : "You join the " + Fx.ColorName(color).ToLowerInvariant() + " team of the save.")
					: ColorChoiceTip(color),
				IsEnabled = allowed
			};
			ToolTipService.SetShowOnDisabled(item, true);
			item.Click += delegate
			{
				SetMyColor(color);
			};
			menu.Items.Add(item);
		}
		menu.IsOpen = true;
	}

	/// <summary>
	/// A right click on a member: the host can make them the host or remove them; everyone can open their Steam profile
	/// (your own slot: only that).
	/// </summary>
	private void Member_RightClick(object sender, MouseButtonEventArgs e)
	{
		if (!((sender as FrameworkElement)?.DataContext is MemberVm vm) || vm.IsEmpty || vm.Id == 0)
		{
			return;
		}
		e.Handled = true;
		ulong id = vm.Id;
		string name = SteamService.Available ? SteamService.NameOf(id) : vm.Name;
		ContextMenu menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.MousePoint };
		if (!vm.IsMe && SteamService.Available && SteamParty.IsHost)
		{
			MenuItem host = new MenuItem { Header = MenuHeader("\uE734", null, "Make host"), ToolTip = name + " chooses and starts the game; you join as a player." };
			host.Click += async delegate
			{
				if (await _w.Confirm("Make " + name + " the host?", name + " chooses and starts the party's game from now on; you join it as a player.", "Make host", "Cancel")
					&& SteamParty.IsHost && SteamParty.Members.Any(m => m.Id == id) && !SteamParty.MakeHost(id))
				{
					_w.Toast("Steam didn't make " + name + " the host.", ToastKind.Error);
				}
			};
			MenuItem kick = new MenuItem { Header = MenuHeader("\uE8F8", null, "Remove from party", Fx.Bad), ToolTip = name + "'s launcher leaves the party, and can't join again until you invite them." };
			kick.Click += async delegate
			{
				if (await _w.Confirm("Remove " + name + " from the party?", name + "'s launcher leaves the party and can't join it again until you invite them.", "Remove", "Cancel")
					&& SteamParty.IsHost)
				{
					SteamParty.Kick(id);
					_w.Toast(name + " is removed from the party.", ToastKind.Info);
				}
			};
			menu.Items.Add(host);
			menu.Items.Add(kick);
			menu.Items.Add(new Separator());
		}
		MenuItem profile = new MenuItem { Header = MenuHeader("\uE77B", null, "Open Steam profile") };
		profile.Click += delegate
		{
			SteamParty.OpenProfile(id);
		};
		menu.Items.Add(profile);
		menu.IsOpen = true;
	}

	/// <summary>A menu item's look: an icon glyph or a colour dot, then the text.</summary>
	private object MenuHeader(string glyph, Brush dot, string text, Brush color = null)
	{
		StackPanel p = new StackPanel { Orientation = Orientation.Horizontal };
		if (dot != null)
		{
			p.Children.Add(new Ellipse { Width = 12, Height = 12, Fill = dot, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
		}
		else if (glyph != null)
		{
			p.Children.Add(new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 12, Width = 12, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = color ?? Fx.Sub });
		}
		p.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Foreground = color ?? Fx.Text });
		return p;
	}

	private void CreateParty_Click(object sender, RoutedEventArgs e)
	{
		SteamParty.Create();
		RefreshParty();
	}

	/// <summary>Without a party: the game on its own (its menus, campaign and survival), no co-op.</summary>
	private void SinglePlayer_Click(object sender, RoutedEventArgs e)
	{
		if (!_w.CanStart())
		{
			return;
		}
		_w.Finish(Ctx.SinglePlayerConfig(), steamParty: false);
	}

	// ---------------------------------------------------------------- the last stable version's banner

	/// <summary>The banner was closed with "Not now": it stays away until the launcher starts again.</summary>
	private bool _stableBannerHidden;

	/// <summary>
	/// A test build newer than the last stable version (<see cref="Updater.AdvisedStable"/>) shows a banner that takes the
	/// player back to it in one click (the confirm, then the install and the restart). Needs no network to show.
	/// </summary>
	private void ShowStableBanner()
	{
		Updater.Release stable = Updater.AdvisedStable();
		Fx.Show(StableBanner, stable != null && !_stableBannerHidden);
		if (stable == null)
		{
			return;
		}
		string v = stable.Version.ToString(3);
		StableBannerTitle.Text = "TABMP " + ModInfo.Version + " isn't stable: go back to " + v;
		StableBannerText.Text = v + " is the last stable version, and it plays better. Every player in a game needs the same version; your settings, saves and maps stay.";
		StableBannerGo.Content = _w.Installing ? "Installing..." : "Go back to " + v;
		StableBannerGo.IsEnabled = !_w.Installing;
		StableBannerGo.Tag = stable;
	}

	private async void StableBannerGo_Click(object sender, RoutedEventArgs e)
	{
		if (StableBannerGo.Tag is Updater.Release stable)
		{
			await _w.InstallVersion(stable);
		}
	}

	private void StableBannerHide_Click(object sender, RoutedEventArgs e)
	{
		_stableBannerHidden = true;
		Fx.Show(StableBanner, false);
	}

	// ---------------------------------------------------------------- Steam's launch options banner

	/// <summary>The banner was closed with "Not now": it stays away until the launcher starts again.</summary>
	private bool _launchBannerHidden;

	private int _launchReadGen;

	/// <summary>
	/// Reads the game's Steam launch options (in the background: Steam's settings file is large) and shows the banner
	/// when they don't start this launcher - none, another program's, or a TABMP in another folder: Steam's Play
	/// button and accepted invites would then start something else. Nothing is shown without Steam.
	/// </summary>
	private void CheckLaunchOptions()
	{
		int gen = ++_launchReadGen;
		if (_launchBannerHidden || _w.LaunchOptionsBusy)
		{
			Fx.Show(LaunchBanner, false);
			return;
		}
		string exe = Ctx.Exe;
		// the result goes back through the dispatcher: the first check runs while the window is being made, before
		// its synchronisation context exists, so an await would come back on a pool thread
		Task.Run(delegate
		{
			string current = null;
			LaunchOptionsState state;
			try
			{
				state = SteamLaunchOptions.Read(exe, out current);
			}
			catch (Exception ex)
			{
				LauncherLog.Warn("Steam launch options: couldn't read them: " + ex.Message);
				state = LaunchOptionsState.SteamNotFound;
			}
			Dispatcher.BeginInvoke((Action)delegate
			{
				ShowLaunchBanner(gen, state, current);
			});
		});
	}

	private void ShowLaunchBanner(int gen, LaunchOptionsState state, string current)
	{
		if (gen != _launchReadGen)
		{
			return;
		}
		bool show = !_launchBannerHidden && !_w.LaunchOptionsBusy && (state == LaunchOptionsState.NotSet || state == LaunchOptionsState.Other);
		if (show)
		{
			string now = current == null ? "" : current.Trim();
			LaunchBannerText.Text = state == LaunchOptionsState.NotSet
				? "Steam's Play button and accepted invites start the plain game. Fix it to have them open TABMP (Steam restarts)."
				: (now.IndexOf("Multiplayer Mod", StringComparison.OrdinalIgnoreCase) >= 0 ? "They start a TABMP in another folder" : "They are set to something else")
					+ ": " + (now.Length > 90 ? now.Substring(0, 90) + "..." : now) + ". Fix it to have Play and invites open this TABMP (Steam restarts).";
		}
		Fx.Show(LaunchBanner, show);
	}

	private void LaunchBannerFix_Click(object sender, RoutedEventArgs e) => _w.ApplyLaunchOptions(set: true);

	private void LaunchBannerHide_Click(object sender, RoutedEventArgs e)
	{
		_launchBannerHidden = true;
		Fx.Show(LaunchBanner, false);
	}

	/// <summary>An open slot's "+": opens the invite list.</summary>
	private void Slot_Click(object sender, RoutedEventArgs e) => _w.OpenFriends();

	private async void Leave_Click(object sender, RoutedEventArgs e)
	{
		if (SteamParty.IsHost && SteamParty.Members.Count > 1 && !await _w.Confirm("Leave the party?", "You're the host: the others stay together and Steam makes one of them the host.", "Leave", "Stay"))
		{
			return;
		}
		SteamParty.Leave();
		RefreshParty();
	}

	private void Ready_Click(object sender, RoutedEventArgs e)
	{
		SteamParty.SetReady(!SteamParty.MyReady);
		RefreshParty();
	}

	/// <summary>The host's New game: Game setup, on a new survival map.</summary>
	private void NewGame_Click(object sender, RoutedEventArgs e)
	{
		if (S.HostGame != "new")
		{
			S.HostGame = "new";
			Ctx.RaiseSetupChanged();
		}
		_w.Navigate("game");
	}

	/// <summary>The host's Custom level: Game setup, on its custom levels (the level picked last, if any, is the game again).</summary>
	private void CustomGame_Click(object sender, RoutedEventArgs e)
	{
		if (S.HostGame != "custom")
		{
			S.HostGame = "custom";
			Ctx.SaveSettings();
			Ctx.RaiseSetupChanged();
		}
		_w.Navigate("game");
	}

	/// <summary>The host's Load save: the save picker.</summary>
	private void LoadSave_Click(object sender, RoutedEventArgs e) => _w.PickSave();

	/// <summary>The host's game can't start yet: opens where it is picked (the save picker; Game setup for a custom level) and says so.</summary>
	private void AskForGame()
	{
		if (S.HostGame == "custom")
		{
			_w.Navigate("game");
			_w.Toast("Pick the custom level to host first.", ToastKind.Warn);
			return;
		}
		_w.PickSave();
		_w.Toast("Pick the save to load first.", ToastKind.Warn);
	}

	/// <summary>The host's tick rate slider: a game rule every player's game runs; the party sees it in the game's summary.</summary>
	private void OnTickRate(int rate)
	{
		if (S.TickRate != rate)
		{
			S.TickRate = rate;
			Ctx.RaiseSetupChanged();
		}
	}

	/// <summary>The host's client simulation switch: a game rule every player's game takes; the party sees "client
	/// simulation off" in the game's summary.</summary>
	private void OnClientSim(bool on)
	{
		if (S.ClientSim != on)
		{
			S.ClientSim = on;
			Ctx.RaiseSetupChanged();
		}
	}

	/// <summary>Invites a friend (from the flyout): straight away in a party, else after creating one.</summary>
	public bool InviteFriend(ulong id)
	{
		if (!SteamService.Available)
		{
			return false;
		}
		if (SteamParty.InParty)
		{
			if (SteamParty.Members.Count >= Config.MaxPlayers)
			{
				_w.Toast("The party is full: a game has room for " + Config.MaxPlayers + " players.", ToastKind.Warn);
				return false;
			}
			if (SteamParty.Invite(id))
			{
				_w.Toast("Invited " + SteamService.NameOf(id) + ".", ToastKind.Good);
				return true;
			}
			_w.Toast("Couldn't invite " + SteamService.NameOf(id) + ".", ToastKind.Error);
			return false;
		}
		if (!_pendingInvites.Contains(id))
		{
			_pendingInvites.Add(id);
		}
		if (SteamParty.Phase == PartyPhase.None)
		{
			SteamParty.Create();
			_w.Toast("Creating a party - " + SteamService.NameOf(id) + " is invited as soon as it's ready.", ToastKind.Info);
		}
		RefreshParty();
		return true;
	}

	/// <summary>Joins a party (a Steam invite accepted, "Join game" in Steam, or +connect_lobby).</summary>
	public void JoinLobby(ulong lobby)
	{
		_w.Navigate("play");
		if (!SteamService.Available)
		{
			_w.Toast("Steam isn't available: " + SteamService.UnavailableReason, ToastKind.Error);
			return;
		}
		if (SteamParty.InParty && SteamParty.LobbyId == lobby)
		{
			return;
		}
		if (SteamParty.Phase != PartyPhase.None)
		{
			SteamParty.Leave();
		}
		SteamParty.Join(lobby);
		_w.Toast("Joining the party...", ToastKind.Info);
		RefreshParty();
	}

	/// <summary>The host started the game: a ready member starts it too, through the Steam tunnel.</summary>
	public void OnLaunchRequested(PartyLaunch launch)
	{
		if (launch == null || SteamParty.IsHost)
		{
			return;
		}
		RefreshParty();
		if (SteamParty.MyReady)
		{
			_w.Toast("The host started the game - starting yours...", ToastKind.Good);
			LaunchMember(launch);
		}
		else
		{
			_w.Toast("The host started the game. Press Join game to play.", ToastKind.Info);
		}
	}

	private void JoinGame_Click(object sender, RoutedEventArgs e)
	{
		PartyLaunch launch = SteamParty.CurrentLaunch;
		if (launch == null)
		{
			_w.Toast("The host hasn't started the game yet.", ToastKind.Warn);
			return;
		}
		LaunchMember(launch);
	}

	private void LaunchMember(PartyLaunch launch)
	{
		if (!_w.CanStart())
		{
			return;
		}
		int port;
		try
		{
			port = SteamTunnel.StartClient(launch.HostId);
		}
		catch (Exception ex)
		{
			LauncherLog.Error("Steam tunnel (client) failed", ex);
			_w.Toast("Couldn't connect to the host through Steam: " + ex.Message, ToastKind.Error);
			return;
		}
		_w.Finish(Ctx.PartyMemberConfig(launch, port), steamParty: true);
	}

	private void Start_Click(object sender, RoutedEventArgs e)
	{
		if (!SteamParty.IsHost || !_w.CanStart())
		{
			return;
		}
		StartPartyGame();
	}

	/// <summary>
	/// Host: starts with only the players who are ready and on this TABMP version, leaving the others out. They aren't
	/// launched by the start; they can press Join game later and join the running game.
	/// </summary>
	private async void ForceStart_Click(object sender, RoutedEventArgs e)
	{
		if (!SteamParty.IsHost || !_w.CanStart())
		{
			return;
		}
		IReadOnlyList<PartyMember> members = SteamParty.Members ?? new List<PartyMember>();
		List<PartyMember> others = members.Where(m => !m.IsMe).ToList();
		List<PartyMember> notReady = others.Where(m => !m.Ready && !m.IsHost).ToList();
		List<PartyMember> badVersion = members.Where(m => !m.VersionOk).ToList();
		List<string> leftOut = notReady.Concat(badVersion).Select(m => string.IsNullOrWhiteSpace(m.Name) ? "a player" : m.Name).Distinct().ToList();
		if (leftOut.Count == 0)
		{
			return;
		}
		string text = "They can join the running game later with Join game.";
		if (badVersion.Count > 0)
		{
			text = Names(badVersion.Select(m => string.IsNullOrWhiteSpace(m.Name) ? "a player" : m.Name)) + (badVersion.Count == 1 ? " is" : " are")
				+ " on another TABMP version and can't join. The others can join the running game later with Join game.";
		}
		if (!await _w.Confirm("Start without " + Names(leftOut) + "?", text, "Force start", "Cancel") || !SteamParty.IsHost)
		{
			return;
		}
		// who is ready by now (a member may have readied up while the question was open)
		IReadOnlyList<PartyMember> now = SteamParty.Members ?? new List<PartyMember>();
		int ready = now.Count(m => !m.IsMe && m.Ready && m.VersionOk);
		// 0 means "the whole party" to the game, and a 3+ game needs one connection to start: start with the first to join
		StartPartyGame(Math.Max(1, ready));
	}

	private static string Names(IEnumerable<string> names)
	{
		List<string> list = names.ToList();
		return list.Count < 3 ? string.Join(" and ", list) : string.Join(", ", list.Take(list.Count - 1)) + " and " + list[list.Count - 1];
	}

	/// <summary>
	/// Host: starts the party's game for the whole party (tells the members through the lobby, opens the Steam tunnel).
	/// <paramref name="waitFor"/>: the players the game waits for before it starts (0: all of them) - a force start
	/// passes the ready ones, so it doesn't wait for the others; they can join the running game later.
	/// </summary>
	private void StartPartyGame(int waitFor = 0)
	{
		if (Ctx.HostGameIncomplete)
		{
			AskForGame();
			return;
		}
		int players = Math.Max(2, SteamParty.Members.Count);
		if (players > Config.MaxPlayers)
		{
			_w.Toast($"The party has {players} players - a game has room for {Config.MaxPlayers} at most.", ToastKind.Warn);
			return;
		}
		PartyLaunch launch = SteamParty.Start(players);
		if (launch == null)
		{
			_w.Toast("Couldn't start the party's game.", ToastKind.Error);
			return;
		}
		Config cfg = Ctx.PartyHostConfig(launch, players, waitFor);
		try
		{
			SteamTunnel.StartHost(cfg.Port);
		}
		catch (Exception ex)
		{
			LauncherLog.Error("Steam tunnel (host) failed", ex);
			_w.Toast("Couldn't open the Steam connection for the party: " + ex.Message, ToastKind.Error);
			return;
		}
		_w.Finish(cfg, steamParty: true);
	}

	private void SteamRetry_Click(object sender, RoutedEventArgs e) => _w.InitSteam();

	// ---------------------------------------------------------------- direct connection

	private void DirectToggle_Changed(object sender, RoutedEventArgs e)
	{
		bool open = DirectToggle.IsChecked == true;
		Fx.Show(DirectPanel, open);
		DirectRoleChanged();
		if (open)
		{
			OnShown();
		}
	}

	/// <summary>Opens the direct connection section.</summary>
	public void OpenDirect() => DirectToggle.IsChecked = true;

	/// <summary>The direct connection counts for the role while it's open: Join makes this player a client, Host lets them set up the game.</summary>
	private void DirectRoleChanged()
	{
		Ctx.SetDirectOpen(DirectToggle.IsChecked == true);
		RefreshParty();
	}

	private void Mode_Checked(object sender, RoutedEventArgs e)
	{
		if (_binding)
		{
			return;
		}
		S.Hosting = ModeHost.IsChecked == true;
		UpdateHostJoin();
		DirectRoleChanged();
		if (S.Hosting)
		{
			CheckFirewall();
		}
		else
		{
			QueryLobby(userAsked: false);
		}
	}

	private void UpdateHostJoin()
	{
		HostPanel.Visibility = S.Hosting ? Visibility.Visible : Visibility.Collapsed;
		JoinPanel.Visibility = S.Hosting ? Visibility.Collapsed : Visibility.Visible;
		Fx.Enter(S.Hosting ? (UIElement)HostPanel : JoinPanel, 0, 8, 220);
		LaunchText.Text = S.Hosting ? "HOST GAME" : "JOIN GAME";
	}

	private void PlayersBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!_binding && PlayersBox.SelectedIndex >= 0)
		{
			S.Players = PlayersBox.SelectedIndex + 2;
			// the direct host's colonies (one per player by default) and so the map's size follow the players
			RefreshParty();
		}
	}

	private static int? Port(TextBox box)
	{
		return int.TryParse(box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p >= 1025 && p <= 65000 ? p : (int?)null;
	}

	private void HostPort_TextChanged(object sender, TextChangedEventArgs e)
	{
		int? p = Port(HostPort);
		Fx.SetInvalid(HostPort, p == null);
		if (!_binding && p != null && p != S.Port)
		{
			S.Port = p.Value;
			_fwTimer.Stop();
			_fwTimer.Start();
		}
	}

	private void JoinPort_TextChanged(object sender, TextChangedEventArgs e)
	{
		int? p = Port(JoinPort);
		Fx.SetInvalid(JoinPort, p == null);
		if (!_binding && p != null)
		{
			S.JoinPort = p.Value;
		}
	}

	/// <summary>A port box left with something invalid shows the port in use again.</summary>
	private void Port_LostFocus(object sender, RoutedEventArgs e)
	{
		_binding = true;
		if (Port(HostPort) == null)
		{
			HostPort.Text = S.Port.ToString(CultureInfo.InvariantCulture);
		}
		if (Port(JoinPort) == null)
		{
			JoinPort.Text = S.JoinPort.ToString(CultureInfo.InvariantCulture);
		}
		_binding = false;
	}

	private void HostPw_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (!_binding)
		{
			S.HostPassword = HostPw.Text;
		}
	}

	private void JoinPw_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (!_binding)
		{
			S.JoinPassword = JoinPw.Text;
		}
	}

	private void Upnp_Changed(object sender, RoutedEventArgs e)
	{
		if (!_binding)
		{
			S.Upnp = UpnpBox.IsChecked == true;
		}
	}

	private void JoinAddr_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (_binding || _applyingInvite)
		{
			return;
		}
		S.JoinAddress = JoinAddr.Text.Trim();
		Invite inv = Invite.Find(JoinAddr.Text);
		if (inv != null)
		{
			Dispatcher.BeginInvoke((Action)delegate
			{
				ApplyInvite(inv);
			});
		}
	}

	private void Copy(string text, string what)
	{
		if (string.IsNullOrEmpty(text))
		{
			return;
		}
		try
		{
			Clipboard.SetText(text);
			_w.Toast(what + " copied.", ToastKind.Good);
		}
		catch
		{
		}
	}

	private void CopyPublic_Click(object sender, RoutedEventArgs e) => Copy(_publicIp, "Internet address");

	/// <summary>Shows the internet address in full on the first click, masked again on the next.</summary>
	private void PublicIp_MouseUp(object sender, MouseButtonEventArgs e)
	{
		if (string.IsNullOrEmpty(_publicIp))
		{
			return;
		}
		_publicIpMasked = !_publicIpMasked;
		ShowPublicIp();
	}

	/// <summary>Paints the internet address masked or in full; the status texts stay as they are.</summary>
	private void ShowPublicIp()
	{
		PublicIp.Text = _publicIp == null
			? "couldn't find out (no internet connection?)"
			: _publicIpMasked ? MaskPublicIp(_publicIp) : _publicIp;
		PublicIp.Cursor = _publicIp == null ? null : Cursors.Hand;
		PublicIp.ToolTip = _publicIp == null ? null : _publicIpMasked ? "Click to show" : "Click to hide";
	}

	/// <summary>Hides all but the first octet (or IPv6 group) of an address: 84.•••.•••.•••, 2001:•••.</summary>
	private static string MaskPublicIp(string ip)
	{
		if (!IPAddress.TryParse(ip, out IPAddress a))
		{
			return "•••";
		}
		int cut = ip.IndexOf(a.AddressFamily == AddressFamily.InterNetworkV6 ? ':' : '.');
		return cut > 0 ? ip.Substring(0, cut) + (a.AddressFamily == AddressFamily.InterNetworkV6 ? ":•••" : ".•••.•••.•••") : "•••";
	}

	private void CopyLan_Click(object sender, RoutedEventArgs e) => Copy(UiContext.LanAddresses().FirstOrDefault(), "LAN address");

	/// <summary>Copies an invite link (public and LAN addresses, port, password, host name) to the clipboard.</summary>
	private void CopyInvite_Click(object sender, RoutedEventArgs e)
	{
		Invite invite = new Invite { Port = S.Port, Password = S.HostPassword, Host = UiContext.CleanName(S.Name) };
		if (!string.IsNullOrEmpty(_publicIp))
		{
			invite.Addresses.Add(_publicIp);
		}
		invite.Addresses.AddRange(UiContext.LanAddresses().Take(2));
		if (invite.Addresses.Count == 0)
		{
			_w.Toast("No address to put in the invite (no network?).", ToastKind.Warn);
			return;
		}
		Copy(invite.ToLink(), "Invite link");
	}

	private void PasteInvite_Click(object sender, RoutedEventArgs e)
	{
		string text = "";
		try
		{
			text = Clipboard.GetText();
		}
		catch
		{
		}
		Invite invite = Invite.Find(text);
		if (invite == null)
		{
			SetLobbyHead("There's no TABMP invite link on the clipboard - copy the whole link the host sent you.", Fx.Warn);
			return;
		}
		ApplyInvite(invite);
	}

	private void CheckHost_Click(object sender, RoutedEventArgs e) => QueryLobby(userAsked: true);

	private void SetLobbyHead(string text, Brush color)
	{
		LobbyHead.Text = text;
		LobbyHead.Foreground = color;
	}

	/// <summary>
	/// Fills the join settings from an invite. With several addresses, each is asked for the status in the background
	/// (LAN addresses first) and the first that answers is used.
	/// </summary>
	public void ApplyInvite(Invite inv)
	{
		if (_applyingInvite)
		{
			return;
		}
		_applyingInvite = true;
		try
		{
			_w.Navigate("play");
			OpenDirect();
			S.Hosting = false;
			ModeJoin.IsChecked = true;
			S.JoinPort = inv.Port;
			JoinPort.Text = inv.Port.ToString(CultureInfo.InvariantCulture);
			S.JoinPassword = inv.Password;
			JoinPw.Text = inv.Password;
			S.JoinAddress = inv.Addresses[0];
			JoinAddr.SelectedIndex = -1;
			JoinAddr.Text = inv.Addresses[0];
			SetLobbyHead("Invite" + (inv.Host != "" ? " from " + inv.Host : "") + ": finding which address answers...", Fx.Sub);
		}
		finally
		{
			_applyingInvite = false;
		}
		if (inv.Addresses.Count < 2)
		{
			QueryLobby(userAsked: true);
			return;
		}
		LobbySpinner.Visibility = Visibility.Visible;
		Task.Run(delegate
		{
			string found = inv.Addresses.OrderBy(x => x.StartsWith("192.168.") || x.StartsWith("10.") || x.StartsWith("172.") ? 0 : 1).FirstOrDefault(a => StatusServer.Query(a, inv.Port, 1500, out _) != null);
			Dispatcher.BeginInvoke((Action)delegate
			{
				LobbySpinner.Visibility = Visibility.Collapsed;
				if (found != null)
				{
					_applyingInvite = true;
					S.JoinAddress = found;
					JoinAddr.SelectedIndex = -1;
					JoinAddr.Text = found;
					_applyingInvite = false;
				}
				QueryLobby(userAsked: true);
			});
		});
	}

	/// <summary>Asks the host's status server what it is doing (in the background); <paramref name="userAsked"/> shows progress and errors.</summary>
	private void QueryLobby(bool userAsked)
	{
		string host = JoinAddr.Text.Trim();
		int port = S.JoinPort;
		if (host == "" || _querying)
		{
			if (userAsked && host == "")
			{
				SetLobbyHead("Type the host's address first.", Fx.Warn);
			}
			return;
		}
		_querying = true;
		if (userAsked)
		{
			SetLobbyHead("Asking " + host + "...", Fx.Sub);
			LobbySpinner.Visibility = Visibility.Visible;
		}
		Task.Run(delegate
		{
			string text = StatusServer.Query(host, port, 2500, out string err);
			Dispatcher.BeginInvoke((Action)delegate
			{
				_querying = false;
				LobbySpinner.Visibility = Visibility.Collapsed;
				ShowLobby(host, text, err);
			});
		});
	}

	/// <summary>Shows the host's status: its version (warning if it differs), state, map and players.</summary>
	private void ShowLobby(string host, string text, string err)
	{
		LobbyRows.Children.Clear();
		if (text == null || !text.StartsWith("TABMP-STATUS"))
		{
			SetLobbyHead("Can't reach " + host + ": " + (err ?? "not a TABMP host") + ". The host's game must be running, and its firewall open.", Fx.Bad);
			return;
		}
		Dictionary<string, string> d = new Dictionary<string, string>();
		List<string[]> players = new List<string[]>();
		foreach (string line in text.Split('\n'))
		{
			int eq = line.IndexOf('=');
			if (eq > 0)
			{
				string k = line.Substring(0, eq);
				string v = line.Substring(eq + 1).Trim();
				if (k == "player")
				{
					players.Add(v.Split('|'));
				}
				else
				{
					d[k] = v;
				}
			}
		}
		string version = d.TryGetValue("version", out string v1) ? v1 : "?";
		string mode = d.TryGetValue("mode", out string v2) ? v2 : "2";
		string state = d.TryGetValue("state", out string v3) ? v3 : "?";
		// A host still starting may not have said its version yet ("?"): not a mismatch.
		bool sameMod = version == ModInfo.Version || version == "?";
		string mine = GameFolder.Md5(Ctx.GameDir);
		bool sameGame = !d.TryGetValue("game", out string game) || string.IsNullOrEmpty(game) || game == "?" || mine == null || game == mine;
		string crossNote = "";
		if (!sameGame && Ctx.Cfg.CrossPlay && ModInfo.BuildFor(game) != null && ModInfo.BuildFor(mine) != null)
		{
			sameGame = true;
			crossNote = "  ·  cross-play (host: " + ModInfo.BuildFor(game).Name + ", you: " + ModInfo.BuildFor(mine).Name + ")";
		}
		string extra = d.ContainsKey("password") ? "\nThis game has a password." : "";
		if (d.TryGetValue("map", out string map))
		{
			string[] m = map.Split('|');
			if (m.Length >= 4)
			{
				extra += "\nMap: " + m[0] + "  ·  " + m[1] + "  ·  " + m[2] + "  ·  seed " + m[3];
			}
		}
		SetLobbyHead("Host reachable  ·  " + (mode == "2" ? "2-player game" : mode + "-player game") + "  ·  " + state + "  ·  TABMP " + version
			+ (!sameMod ? "  -  YOU HAVE " + ModInfo.Version + ": update first" : "") + crossNote
			+ (!sameGame ? "  -  DIFFERENT GAME VERSION (host: " + (ModInfo.BuildFor(game)?.Name ?? "unknown") + ", you: " + (ModInfo.BuildFor(mine)?.Name ?? "unknown") + ")" : "") + extra,
			sameMod && sameGame ? Fx.Good : Fx.Bad);
		foreach (string[] p in players)
		{
			int n = int.TryParse(p[0], out int r) ? r : 0;
			System.Drawing.Color c = Pings.Colors[(n % 8 + 8) % 8];
			Grid row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
			row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
			row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
			row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			Border dot = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
			TextBlock name = new TextBlock { Text = p.Length > 1 ? p[1] : "?", FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
			TextBlock info = new TextBlock { Text = Pings.ColorNames[(n % 8 + 8) % 8] + "  ·  " + (p.Length > 3 ? p[3] : "") + "  ·  TABMP " + (p.Length > 2 ? p[2] : "?"), Foreground = Fx.Sub, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
			Grid.SetColumn(name, 1);
			Grid.SetColumn(info, 2);
			row.Children.Add(dot);
			row.Children.Add(name);
			row.Children.Add(info);
			LobbyRows.Children.Add(row);
		}
	}

	/// <summary>Finds this PC's public IPv4 address from the first "what is my IP" service that answers.</summary>
	private void FetchPublicIp()
	{
		Task.Run(delegate
		{
			string ip = null;
			try
			{
				ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
			}
			catch
			{
			}
			foreach (string url in new[] { "https://api.ipify.org", "https://icanhazip.com", "https://checkip.amazonaws.com" })
			{
				try
				{
					HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
					req.Timeout = 4000;
					req.ReadWriteTimeout = 4000;
					req.UserAgent = "TABMP-launcher";
					using WebResponse resp = req.GetResponse();
					using StreamReader r = new StreamReader(resp.GetResponseStream());
					string t = r.ReadToEnd().Trim();
					if (IPAddress.TryParse(t, out IPAddress a) && a.AddressFamily == AddressFamily.InterNetwork)
					{
						ip = t;
						break;
					}
				}
				catch
				{
				}
			}
			Dispatcher.BeginInvoke((Action)delegate
			{
				_publicIp = ip;
				PublicSpinner.Visibility = Visibility.Collapsed;
				PublicIp.Foreground = ip != null ? Fx.Text : Fx.Warn;
				ShowPublicIp();
			});
		});
	}

	/// <summary>Checks in the background whether the host port is open in the firewall, and shows it with the add / remove buttons.</summary>
	private void CheckFirewall(string note = null)
	{
		int port = S.Port;
		string exe = Ctx.Exe;
		Task.Run(delegate
		{
			bool? open = Firewall.Check(port, exe, out string why, out List<string> rules);
			bool ours = Firewall.OurRuleExists();
			Dispatcher.BeginInvoke((Action)delegate
			{
				bool ok = open == true;
				string text = !open.HasValue ? "Couldn't check the firewall: " + why + "." : ok ? $"Port {port} is open for incoming connections - {why}." : $"Port {port} isn't open: {why}.";
				if (ok && !ours && note == null && _removedOnce)
				{
					text = "This launcher's rule is removed, but the ports are still open - " + why + ". Remove that one in Windows Defender Firewall if you want them closed.";
				}
				if (note != null)
				{
					text = note + " " + text;
				}
				FwStatus.Text = text;
				FwStatus.ToolTip = rules != null && rules.Count > 1 ? text.Split(new[] { " - allowed by " }, StringSplitOptions.None)[0].TrimEnd('.') + $".\n\nAllowed by {rules.Count} firewall rules:\n" + string.Join("\n", rules.Select(r => "  " + r)) : text;
				FwDot.Fill = note != null || !open.HasValue ? Fx.Warn : ok ? Fx.Good : Fx.Bad;
				FwAdd.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
				FwRemove.Visibility = ours ? Visibility.Visible : Visibility.Collapsed;
			});
		});
	}

	private async void FwAdd_Click(object sender, RoutedEventArgs e)
	{
		FwStatus.Text = "Waiting for the Windows admin prompt...";
		FwDot.Fill = Fx.Warn;
		int port = S.Port;
		await Task.Run(() => Firewall.Create(port));
		CheckFirewall();
	}

	private async void FwRemove_Click(object sender, RoutedEventArgs e)
	{
		FwStatus.Text = "Waiting for the Windows admin prompt...";
		FwDot.Fill = Fx.Warn;
		bool removed = await Task.Run(() => Firewall.Remove());
		_removedOnce = true;
		CheckFirewall(removed ? null : "The rule wasn't removed (the admin prompt was declined?).");
	}

	/// <summary>The direct connection's launch button: checks the choices, then closes with the host or join config.</summary>
	private void Launch_Click(object sender, RoutedEventArgs e)
	{
		if (!_w.CanStart())
		{
			return;
		}
		if (S.Hosting && Ctx.HostGameIncomplete)
		{
			AskForGame();
			return;
		}
		if (!S.Hosting)
		{
			S.JoinAddress = JoinAddr.Text.Trim();
			if (string.IsNullOrWhiteSpace(S.JoinAddress))
			{
				JoinAddr.Focus();
				_w.Toast("Type the host's address first.", ToastKind.Warn);
				return;
			}
			S.AddRecent(S.JoinAddress);
			Ctx.SaveSettings();
		}
		_w.Finish(Ctx.DirectConfig(), steamParty: false);
	}
}
