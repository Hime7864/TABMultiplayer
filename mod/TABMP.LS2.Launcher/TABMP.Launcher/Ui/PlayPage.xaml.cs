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
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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

	/// <summary>Teams by colour: the avatar's outline in the member's colour; an automatic colour (the one it most
	/// likely gets) dimmed and dashed.</summary>
	public Brush ColorBrush { get; private set; }

	public double ColorOpacity { get; private set; }

	public DoubleCollection ColorDash { get; private set; }

	public string ColorTip { get; private set; }

	/// <summary>"Team blue" when others share the colour (and so the colony), else the colour's name.</summary>
	public string TeamText { get; private set; }

	public bool IsTeam { get; private set; }

	private static readonly Brush PillGood = Fx.Brush(0x26A6D35E);
	private static readonly Brush PillHost = Fx.Brush(0x26E8C060);
	private static readonly Brush PillIdle = Fx.Brush(0xFF252A19);
	private static readonly Brush RingIdle = Fx.Brush(0xFF3A3424);
	private static readonly DoubleCollection AutoDash = Frozen(new DoubleCollection { 2, 1.2 });

	private static DoubleCollection Frozen(DoubleCollection d)
	{
		d.Freeze();
		return d;
	}

	public static MemberVm Empty() => new MemberVm { IsEmpty = true };

	public static MemberVm For(PartyMember m, bool inParty, int color, bool team)
	{
		MemberVm vm = new MemberVm { Id = m.Id };
		vm.Update(m, inParty, color, team);
		return vm;
	}

	/// <summary>
	/// Shows a member; <paramref name="inParty"/> false: you, before a party exists. <paramref name="color"/>: the colour
	/// the member plays in (theirs, or the one an automatic colour most likely becomes); <paramref name="team"/>: others
	/// have it too.
	/// </summary>
	public void Update(PartyMember m, bool inParty, int color, bool team)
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
			(PillText, PillGlyph, PillForeground, PillBackground, RingBrush) = ("Not ready", "\uE916", Fx.Sub, PillIdle, RingIdle);
		}
		if (VersionBad)
		{
			RingBrush = Fx.Bad;
		}
		bool auto = m.Color < 0;
		string name = Fx.ColorName(color);
		ColorBrush = Fx.PlayerColors[color];
		ColorOpacity = auto ? 0.45 : 1.0;
		ColorDash = auto ? AutoDash : null;
		IsTeam = team;
		TeamText = team ? "Team " + name.ToLowerInvariant() : name + (auto ? " (auto)" : "");
		ColorTip = (auto ? "Automatic colour: most likely " + name.ToLowerInvariant() + " (the lowest colour nobody picked)" : name)
			+ (team ? " - shares one colony with the other " + name.ToLowerInvariant() + " players" : " - a colony of its own");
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

	/// <summary>The host info last sent to the party, and the party's host then.</summary>
	private string _sentHostInfo;

	private ulong _sentHostId;

	/// <summary>The colonies planned last (a change updates the host's game, Game setup and the party's info).</summary>
	private int _plannedColonies = -1;

	/// <summary>Your colour's swatches: [0] automatic, [1 + i] colour i.</summary>
	private readonly List<RadioButton> _swatches = new List<RadioButton>();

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
		PlayersBox.Items.Add("2 players (recommended)");
		for (int i = 3; i <= Config.MaxPlayers; i++)
		{
			PlayersBox.Items.Add(i + " players (3+ player mode)");
		}
		PlayersBox.ToolTip = "2 players: the proven 2-player mode. 3 to " + Config.MaxPlayers + " players: orders go through the host, and the game runs at the slowest PC's pace.";
		BuildSwatches();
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
			_swatches[S.Color + 1].IsChecked = true;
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
		UpdateGame();
		PushHostInfo();
	}

	/// <summary>
	/// The "The game" boxes: the host's choice (with New game / Load save), or what the party's host chose (a member);
	/// a save's picture of the player's own base with it.
	/// </summary>
	private void UpdateGame()
	{
		string mine = Ctx.HostGameSummary();
		bool warn = Ctx.HostGameIncomplete;
		SaveShot own = Ctx.HostGameShot(out string ownCaption);
		ImageSource ownImg = SaveFiles.Picture(own?.Jpeg);
		DirectGame.Show("The game", mine, warn, canChange: true, ownImg, ownCaption);
		if (SteamService.Available && SteamParty.InParty && !SteamParty.IsHost)
		{
			IReadOnlyList<PartyMember> members = SteamParty.Members ?? new List<PartyMember>();
			int me = members.ToList().FindIndex(m => m.IsMe);
			SaveShot shot = SaveFiles.ShotFor(SteamParty.HostShots, members.Select(m => m.Name).ToList(), me, out bool byName);
			string caption = shot == null ? null
				: shot.Seat < 0 ? "Your colony when the host saved"
				: byName ? "Your base when the host saved"
				: "Probably your base: player " + (shot.Seat + 1) + "'s" + (string.IsNullOrEmpty(shot.Name) ? "" : " (" + shot.Name + "'s)") + " colony - you aren't in this save under your name";
			PartyGame.Show("The host's game", string.IsNullOrWhiteSpace(SteamParty.HostInfo) ? "The host hasn't chosen yet." : SteamParty.HostInfo, warn: false, canChange: false, SaveFiles.Picture(shot?.Jpeg), caption);
		}
		else
		{
			PartyGame.Show(SteamService.Available && SteamParty.IsHost ? "The game · the party sees it" : "The game", mine, warn, canChange: true, ownImg, ownCaption);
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
			SteamBannerText.Text = SteamService.UnavailableReason + "  You can still host or join over a direct connection below.";
		}
		PartyCard.Visibility = !_steamConnecting && !avail ? Visibility.Collapsed : Visibility.Visible;
		PartyPhase phase = avail ? SteamParty.Phase : PartyPhase.None;
		bool busy = _steamConnecting || phase == PartyPhase.Creating || phase == PartyPhase.Joining;
		PartyBusyText.Text = _steamConnecting ? "Connecting to Steam..." : phase == PartyPhase.Creating ? "Creating the party..." : "Joining the party...";
		PartyBusy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
		bool none = !busy && avail && phase == PartyPhase.None;
		bool lobby = !busy && avail && phase == PartyPhase.Lobby;
		// the eight slots: before a party (and while it's being made) you and open slots, in it you and the others
		bool slots = none || lobby || (!_steamConnecting && avail && phase == PartyPhase.Creating);
		PartyNone.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
		// the game is chosen in a party (its host) or over the direct connection: not before a party exists
		PartyGame.Visibility = lobby ? Visibility.Visible : Visibility.Collapsed;
		TeamHint.Visibility = slots ? Visibility.Visible : Visibility.Collapsed;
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
		if (!slots)
		{
			_members.Clear();
		}
		else if (!lobby)
		{
			SyncMembers(new[] { new PartyMember { Id = SteamService.MyId, Name = SteamService.MyName, IsMe = true, VersionOk = true, Color = S.Color } }, inParty: false);
		}
		UpdateDirect();
		UpdateGame();
		if (!lobby)
		{
			return;
		}
		bool isHost = SteamParty.IsHost;
		IReadOnlyList<PartyMember> members = SteamParty.Members ?? new List<PartyMember>();
		PartyCount.Text = members.Count + " / " + Config.MaxPlayers;
		PartyRole.Text = isHost ? "You host" : "You join";
		SyncMembers(members, inParty: true);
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
			status = notReady.Count > 0 ? "Waiting for " + string.Join(", ", notReady.Select(m => m.Name)) + " to get ready." : others.Count == 0 ? "Press + to invite friends, or start now: they can join the game from the party later." : "Everyone is ready.";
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
	}

	/// <summary>The direct connection: in a Steam party (or while making or joining one) the game starts from the party.</summary>
	private void UpdateDirect()
	{
		bool party = SteamService.Available && SteamParty.Phase != PartyPhase.None;
		DirectPartyNote.Visibility = party ? Visibility.Visible : Visibility.Collapsed;
		DirectBody.Visibility = party ? Visibility.Collapsed : Visibility.Visible;
	}

	/// <summary>
	/// Updates the player cards in place (new ones fade in), then fills up to <see cref="Config.MaxPlayers"/> with open
	/// slots: you in the first slot, the others in the party's order (host first). Teams by colour: the colours are worked
	/// out in the party's order, as the host's game does (<see cref="UiContext.FinalColors"/>).
	/// </summary>
	private void SyncMembers(IReadOnlyList<PartyMember> party, bool inParty)
	{
		int[] colors = UiContext.FinalColors(party.Select(m => m.Color).ToList());
		Dictionary<ulong, int> colorOf = new Dictionary<ulong, int>();
		for (int c = 0; c < party.Count; c++)
		{
			colorOf[party[c].Id] = colors[c];
		}
		int i = 0;
		foreach (PartyMember m in party.OrderByDescending(p => p.IsMe))
		{
			int color = colorOf[m.Id];
			bool team = colors.Count(x => x == color) > 1;
			if (i < _members.Count && !_members[i].IsEmpty && _members[i].Id == m.Id)
			{
				_members[i].Update(m, inParty, color, team);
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
					_members[i].Update(m, inParty, color, team);
				}
				else
				{
					_members.Insert(i, MemberVm.For(m, inParty, color, team));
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

	/// <summary>Your colour's swatches (Your colour, by the in-game name): automatic, then the 8 colours.</summary>
	private void BuildSwatches()
	{
		Style style = (Style)FindResource("ColorSwatch");
		for (int c = -1; c < Fx.PlayerColors.Length; c++)
		{
			int color = c;
			RadioButton rb = new RadioButton
			{
				Style = style,
				GroupName = "mycolor",
				Background = color < 0 ? AutoSwatch : Fx.PlayerColors[color],
				Content = color < 0 ? "A" : null,
				ToolTip = ColorChoiceTip(color)
			};
			AutomationProperties.SetName(rb, Fx.ColorName(color));
			rb.Checked += delegate
			{
				if (!_binding)
				{
					SetMyColor(color);
				}
			};
			_swatches.Add(rb);
			ColorSwatches.Children.Add(rb);
		}
	}

	private static readonly Brush AutoSwatch = Fx.Brush(0xFF2A2A1C);

	private static string ColorChoiceTip(int color) => color < 0
		? "Automatic: the host gives you the lowest colour nobody picked - a colony of your own."
		: Fx.ColorName(color) + ": players with the same colour share one colony (command center, units and resources).";

	/// <summary>Your colour (-1 = automatic): saved, given to the game, and shown to the party.</summary>
	private void SetMyColor(int color)
	{
		S.Color = color >= 0 && color < Fx.PlayerColors.Length ? color : -1;
		_binding = true;
		_swatches[S.Color + 1].IsChecked = true;
		_binding = false;
		SteamParty.SetColor(S.Color);
		Ctx.SaveSettings();
		RefreshParty();
	}

	/// <summary>Your slot's colour button: the colours to pick from.</summary>
	private void MyColor_Click(object sender, RoutedEventArgs e)
	{
		ContextMenu menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
		for (int c = -1; c < Fx.PlayerColors.Length; c++)
		{
			int color = c;
			MenuItem item = new MenuItem
			{
				Header = MenuHeader(color < 0 ? "\uE8B1" : null, color < 0 ? null : Fx.PlayerColors[color], Fx.ColorName(color) + (color == S.Color ? "  \u2713" : "")),
				ToolTip = ColorChoiceTip(color)
			};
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

	/// <summary>An open slot's "+": opens the invite list, creating the party first when there's none yet.</summary>
	private void Slot_Click(object sender, RoutedEventArgs e)
	{
		if (SteamService.Available && SteamParty.Phase == PartyPhase.None)
		{
			SteamParty.Create();
			RefreshParty();
		}
		_w.OpenFriends();
	}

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

	/// <summary>The host's Load save: the save picker.</summary>
	private void LoadSave_Click(object sender, RoutedEventArgs e) => _w.PickSave();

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

	/// <summary>Host: starts the party's game (tells the members through the lobby, opens the Steam tunnel).</summary>
	private void StartPartyGame()
	{
		if (Ctx.HostGameIncomplete)
		{
			_w.PickSave();
			_w.Toast("Pick the save to load first.", ToastKind.Warn);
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
		if (S.Hosting && Ctx.HostGameIncomplete)
		{
			_w.PickSave();
			_w.Toast("Pick the save to load first.", ToastKind.Warn);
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
