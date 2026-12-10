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
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TABMP.Launcher.Steam;
using TABMP.Net;

namespace TABMP.Launcher.Ui;

/// <summary>A party member card (or an open slot).</summary>
public sealed class MemberVm : Notifier
{
	public ulong Id { get; private set; }

	public bool IsEmpty { get; private set; }

	public bool CanInvite { get; private set; } = true;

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

	public Brush RingBrush { get; private set; }

	private static readonly Brush PillGood = Fx.Brush(0x264CC38A);
	private static readonly Brush PillHost = Fx.Brush(0x26F0A63C);
	private static readonly Brush PillIdle = Fx.Brush(0xFF2A2C33);
	private static readonly Brush RingIdle = Fx.Brush(0xFF34373F);

	public static MemberVm Empty(bool canInvite) => new MemberVm { IsEmpty = true, CanInvite = canInvite };

	public static MemberVm For(PartyMember m)
	{
		MemberVm vm = new MemberVm { Id = m.Id };
		vm.Update(m);
		return vm;
	}

	public void Update(PartyMember m)
	{
		Name = (m.Name ?? "?") + (m.IsMe ? " (you)" : "");
		Initial = Avatars.Initial(m.Name);
		Avatar = Avatars.Get(m.Id);
		IsHost = m.IsHost;
		VersionBad = !m.VersionOk;
		VersionShort = "TABMP " + (string.IsNullOrEmpty(m.ModVersion) ? "?" : m.ModVersion);
		VersionText = "Different TABMP version: " + VersionShort + " (you have " + ModInfo.Version + "). Every player needs the same version.";
		if (m.IsHost)
		{
			(PillText, PillGlyph, PillForeground, PillBackground, RingBrush) = ("Host", "\uE734", Fx.Accent, PillHost, Fx.Accent);
		}
		else if (m.Ready)
		{
			(PillText, PillGlyph, PillForeground, PillBackground, RingBrush) = ("Ready", "\uE73E", Fx.Good, PillGood, Fx.Good);
		}
		else
		{
			(PillText, PillGlyph, PillForeground, PillBackground, RingBrush) = ("Not ready", "\uE916", Fx.Sub, PillIdle, RingIdle);
		}
		if (VersionBad)
		{
			RingBrush = Fx.Bad;
		}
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

	private bool _steamConnecting = true;

	private bool _binding;

	private PartyPhase _lastPhase = (PartyPhase)(-1);

	/// <summary>The host info last sent to the party.</summary>
	private string _sentHostInfo;

	private string _publicIp;

	private bool _querying;

	private bool _removedOnce;

	private bool _applyingInvite;

	private readonly DispatcherTimer _lobbyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };

	private readonly DispatcherTimer _fwTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };

	public PlayPage(LauncherWindow w)
	{
		_w = w;
		InitializeComponent();
		MembersList.ItemsSource = _members;
		for (int i = 2; i <= 8; i++)
		{
			NewSize.Items.Add(i + " players");
			HostSize.Items.Add(i + " players");
		}
		PlayersBox.Items.Add("2 players (recommended)");
		for (int i = 3; i <= 8; i++)
		{
			PlayersBox.Items.Add(i + " players (3+ player mode)");
		}
		JoinAddr.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(JoinAddr_TextChanged));
		List<string> lan = UiContext.LanAddresses();
		LanIp.Text = lan.Count == 0 ? "none found" : lan[0];
		if (lan.Count > 1)
		{
			LanIp.ToolTip = "All local addresses: " + string.Join(", ", lan);
		}
		_lobbyTimer.Tick += delegate
		{
			if (IsVisible && DirectPanel.IsVisible && !S.Hosting)
			{
				QueryLobby(userAsked: false);
			}
		};
		_lobbyTimer.Start();
		_fwTimer.Tick += delegate
		{
			_fwTimer.Stop();
			CheckFirewall();
		};
		Ctx.SetupChanged += OnSetupChanged;
		Bind();
		FetchPublicIp();
		UpdateMe();
		RefreshParty();
	}

	public void Detach()
	{
		_lobbyTimer.Stop();
		_fwTimer.Stop();
		Ctx.SetupChanged -= OnSetupChanged;
	}

	// ---------------------------------------------------------------- binding

	public void Bind()
	{
		_binding = true;
		try
		{
			NameBox.Text = S.Name;
			int size = Math.Max(2, Math.Min(8, S.Players));
			NewSize.SelectedIndex = size - 2;
			PlayersBox.SelectedIndex = Math.Max(0, Math.Min(6, S.Players - 2));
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
		}
		finally
		{
			_binding = false;
		}
		UpdateHostJoin();
		UpdateSummary();
		UpdateInstallLine();
	}

	public void OnShown()
	{
		UpdateSummary();
		UpdateInstallLine();
		if (DirectPanel.IsVisible)
		{
			if (S.Hosting)
			{
				CheckFirewall();
			}
			else
			{
				QueryLobby(userAsked: false);
			}
		}
	}

	private void OnSetupChanged()
	{
		UpdateSummary();
		PushHostInfo();
	}

	private void UpdateSummary()
	{
		HostSummary.Text = Ctx.HostGameSummary();
		HostSummary.Foreground = Ctx.HostGameIncomplete ? Fx.Warn : Fx.Text;
		if (SteamService.Available && SteamParty.IsHost)
		{
			HostInfoText.Text = Ctx.HostGameSummary();
			HostInfoText.Foreground = Ctx.HostGameIncomplete ? Fx.Warn : Fx.Text;
		}
	}

	public void UpdateInstallLine()
	{
		InstallLine.Text = Ctx.InstallSummary(out bool ok);
		InstallLine.ToolTip = "Game folder: " + Ctx.GameDir;
		InstallLine.Foreground = ok ? (Brush)FindResource("DimBrush") : Fx.Bad;
		InstallDot.Fill = ok ? Fx.Good : Fx.Bad;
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
	}

	/// <summary>The host tells the party what it will start.</summary>
	private void PushHostInfo()
	{
		if (SteamService.Available && SteamParty.IsHost)
		{
			string summary = Ctx.HostGameSummary();
			if (summary != _sentHostInfo)
			{
				_sentHostInfo = summary;
				SteamParty.SetHostInfo(summary);
			}
		}
	}

	private void RefreshParty()
	{
		bool avail = SteamService.Available;
		Fx.Show(SteamBanner, !_steamConnecting && !avail);
		if (!_steamConnecting && !avail)
		{
			SteamBannerText.Text = SteamService.UnavailableReason + "  You can still host or join over a direct connection below.";
		}
		PartyCard.Visibility = !_steamConnecting && !avail ? Visibility.Collapsed : Visibility.Visible;
		PartyPhase phase = avail ? SteamParty.Phase : PartyPhase.None;
		bool busy = _steamConnecting || phase == PartyPhase.Creating || phase == PartyPhase.Joining;
		PartyBusyText.Text = _steamConnecting ? "Connecting to Steam..." : phase == PartyPhase.Creating ? "Creating the party..." : "Joining the party...";
		PartyBusy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
		bool none = !busy && avail && phase == PartyPhase.None;
		bool lobby = !busy && avail && phase == PartyPhase.Lobby;
		PartyNone.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
		PartyLobby.Visibility = lobby ? Visibility.Visible : Visibility.Collapsed;
		PartyCountChip.Visibility = lobby ? Visibility.Visible : Visibility.Collapsed;
		HostSizePanel.Visibility = lobby && SteamParty.IsHost ? Visibility.Visible : Visibility.Collapsed;
		if (phase != _lastPhase)
		{
			_lastPhase = phase;
			if (none)
			{
				Fx.Enter(PartyNone, 0, 10);
			}
			if (lobby)
			{
				Fx.Enter(PartyLobby, 0, 10);
			}
		}
		if (!lobby)
		{
			_members.Clear();
			UpdateLaunchText();
			return;
		}
		bool isHost = SteamParty.IsHost;
		IReadOnlyList<PartyMember> members = SteamParty.Members ?? new List<PartyMember>();
		int max = Math.Max(members.Count, SteamParty.MaxMembers);
		PartyCount.Text = members.Count + " / " + max;
		_binding = true;
		HostSize.SelectedIndex = Math.Max(0, Math.Min(6, SteamParty.MaxMembers - 2));
		_binding = false;
		// The game: the host's own summary, or what the host said it will start.
		HostInfoTitle.Text = isHost ? "Your game (the party sees this)" : "The host's game";
		HostInfoText.Text = isHost ? Ctx.HostGameSummary() : string.IsNullOrWhiteSpace(SteamParty.HostInfo) ? "The host hasn't said yet." : SteamParty.HostInfo;
		HostInfoText.Foreground = isHost && Ctx.HostGameIncomplete ? Fx.Warn : Fx.Text;
		ChangeGame.Visibility = isHost ? Visibility.Visible : Visibility.Collapsed;
		SyncMembers(members, max);
		// Actions
		bool started = SteamParty.HostStarted;
		List<PartyMember> others = members.Where(m => !m.IsMe).ToList();
		List<PartyMember> notReady = others.Where(m => !m.Ready && !m.IsHost).ToList();
		List<PartyMember> badVersion = members.Where(m => !m.VersionOk).ToList();
		ReadyBtn.Visibility = isHost ? Visibility.Collapsed : Visibility.Visible;
		bool ready = SteamParty.MyReady;
		ReadyText.Text = ready ? "Ready" : "Get ready";
		ReadyGlyph.Text = ready ? "\uE73E" : "\uE916";
		ReadyBtn.Style = (Style)(ready ? FindResource("GoodButton") : FindResource(typeof(Button)));
		ReadyBtn.IsEnabled = !started;
		StartBtn.Visibility = isHost && !started ? Visibility.Visible : Visibility.Collapsed;
		StartBtn.IsEnabled = notReady.Count == 0 && badVersion.Count == 0;
		StartText.Text = others.Count == 0 ? "Start now" : "Start game";
		JoinBtn.Visibility = !isHost && started ? Visibility.Visible : Visibility.Collapsed;
		InviteBtn.IsEnabled = members.Count < max;
		bool waiting = false;
		string status;
		Brush color = Fx.Sub;
		if (badVersion.Count > 0)
		{
			status = "Every player needs TABMP " + ModInfo.Version + ": " + string.Join(", ", badVersion.Select(m => m.Name)) + (badVersion.Count == 1 ? " has " : " have ") + "another version.";
			color = Fx.Bad;
		}
		else if (isHost)
		{
			status = notReady.Count > 0 ? "Waiting for " + string.Join(", ", notReady.Select(m => m.Name)) + " to get ready." : others.Count == 0 ? "Invite friends, or start now: they can join the game from the party later." : "Everyone is ready.";
			waiting = notReady.Count > 0;
			if (notReady.Count == 0 && others.Count > 0)
			{
				color = Fx.Good;
			}
		}
		else if (started)
		{
			status = "The host has started the game - join it now.";
			color = Fx.Accent;
		}
		else
		{
			status = ready ? "Waiting for the host to start the game..." : "Get ready when you are - the game starts when the host starts it.";
			waiting = ready;
		}
		PartyStatus.Text = status;
		PartyStatus.Foreground = color;
		WaitSpinner.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
		UpdateLaunchText();
	}

	/// <summary>The direct section's launch button: in a Steam party it starts (or waits for) the party's game.</summary>
	private void UpdateLaunchText()
	{
		bool party = SteamService.Available && SteamParty.InParty;
		LaunchText.Text = party ? (SteamParty.IsHost ? "START PARTY GAME" : "PARTY: WAIT FOR HOST") : S.Hosting ? "HOST GAME" : "JOIN GAME";
	}

	/// <summary>Updates the member cards in place (new ones fade in), then the open slots.</summary>
	private void SyncMembers(IReadOnlyList<PartyMember> members, int max)
	{
		bool canInvite = members.Count < max;
		int i = 0;
		foreach (PartyMember m in members)
		{
			if (i < _members.Count && !_members[i].IsEmpty && _members[i].Id == m.Id)
			{
				_members[i].Update(m);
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
					_members[i].Update(m);
				}
				else
				{
					_members.Insert(i, MemberVm.For(m));
				}
			}
			i++;
		}
		for (; i < max; i++)
		{
			if (i < _members.Count && _members[i].IsEmpty)
			{
				if (_members[i].CanInvite != canInvite)
				{
					_members[i] = MemberVm.Empty(canInvite);
				}
			}
			else
			{
				_members.Insert(i, MemberVm.Empty(canInvite));
			}
		}
		while (_members.Count > max)
		{
			_members.RemoveAt(_members.Count - 1);
		}
	}

	private int PartySize(ComboBox box) => Math.Max(2, box.SelectedIndex + 2);

	private void CreateParty_Click(object sender, RoutedEventArgs e)
	{
		SteamParty.Create(PartySize(NewSize));
		RefreshParty();
	}

	private void HostSize_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_binding || !SteamParty.IsHost || HostSize.SelectedIndex < 0)
		{
			return;
		}
		int n = PartySize(HostSize);
		if (n < SteamParty.Members.Count)
		{
			_w.Toast("The party already has " + SteamParty.Members.Count + " players.", ToastKind.Warn);
			RefreshParty();
			return;
		}
		SteamParty.SetMaxMembers(n);
		RefreshParty();
	}

	private void InviteFriends_Click(object sender, RoutedEventArgs e) => _w.OpenFriends();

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

	private void ChangeGame_Click(object sender, RoutedEventArgs e) => _w.Navigate("game");

	/// <summary>Invites a friend (from the flyout): straight away in a party, else after creating one.</summary>
	public bool InviteFriend(ulong id)
	{
		if (!SteamService.Available)
		{
			return false;
		}
		if (SteamParty.InParty)
		{
			if (SteamParty.Members.Count >= SteamParty.MaxMembers)
			{
				_w.Toast("The party is full - make it bigger first (Party size).", ToastKind.Warn);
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
			SteamParty.Create(PartySize(NewSize));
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

	/// <summary>Host: starts the party's game (tells the members through the lobby, opens the Steam tunnel).</summary>
	private void StartPartyGame()
	{
		if (Ctx.HostGameIncomplete)
		{
			_w.Navigate("game");
			_w.Toast("Pick the save to load first.", ToastKind.Warn);
			return;
		}
		int players = Math.Max(2, SteamParty.Members.Count);
		string colonyProblem = S.ColonyProblem(players);
		if (colonyProblem != null)
		{
			_w.Navigate("game");
			_w.Toast(colonyProblem, ToastKind.Warn);
			return;
		}
		PartyLaunch launch = SteamParty.Start(players);
		if (launch == null)
		{
			_w.Toast("Couldn't start the party's game.", ToastKind.Error);
			return;
		}
		Config cfg = Ctx.PartyHostConfig(launch, players);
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
		if (open)
		{
			OnShown();
		}
	}

	/// <summary>Opens the direct connection section.</summary>
	public void OpenDirect() => DirectToggle.IsChecked = true;

	private void Mode_Checked(object sender, RoutedEventArgs e)
	{
		if (_binding)
		{
			return;
		}
		S.Hosting = ModeHost.IsChecked == true;
		UpdateHostJoin();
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
		UpdateLaunchText();
	}

	private void PlayersBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!_binding && PlayersBox.SelectedIndex >= 0)
		{
			S.Players = PlayersBox.SelectedIndex + 2;
			// 0.22.0: one colony per player - the summary's colonies follow the players
			UpdateSummary();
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
				PublicIp.Text = ip ?? "couldn't find out (no internet connection?)";
				PublicIp.Foreground = ip != null ? Fx.Text : Fx.Warn;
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
		// In a Steam party the game must start through the party: a plain host would never tell the members (or open the tunnel).
		if (SteamService.Available && SteamParty.InParty)
		{
			if (!SteamParty.IsHost)
			{
				_w.Toast(SteamParty.HostStarted ? "The host has started: press Join game in the party." : "You're in a Steam party: your game starts when the host starts it. Leave the party to use direct connect.", ToastKind.Info);
				return;
			}
			if (!StartBtn.IsEnabled)
			{
				_w.Toast("Wait until everyone in the party is ready (and has TABMP " + ModInfo.Version + ").", ToastKind.Warn);
				return;
			}
			StartPartyGame();
			return;
		}
		if (S.Hosting && Ctx.HostGameIncomplete)
		{
			_w.Navigate("game");
			_w.Toast("Pick the save to load first.", ToastKind.Warn);
			return;
		}
		string colonyProblem = S.Hosting ? S.ColonyProblem(S.Players) : null;
		if (colonyProblem != null)
		{
			_w.Navigate("game");
			_w.Toast(colonyProblem, ToastKind.Warn);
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

	/// <summary>Starts the game in the menu mode (host or join from the game's own menu).</summary>
	private void LaunchMenu_Click(object sender, RoutedEventArgs e)
	{
		if (_w.CanStart())
		{
			_w.Finish(Ctx.MenuConfig(), steamParty: false);
		}
	}
}
