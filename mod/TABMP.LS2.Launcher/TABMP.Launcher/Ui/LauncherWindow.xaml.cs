using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using TABMP.Launcher.Steam;

namespace TABMP.Launcher.Ui;

/// <summary>A page of the launcher window.</summary>
internal interface IPage
{
	/// <summary>Fills the page from the settings (again, e.g. after the classic launcher changed them).</summary>
	void Bind();

	/// <summary>The page is being shown.</summary>
	void OnShown();
}

internal enum ToastKind
{
	Info,
	Good,
	Warn,
	Error
}

/// <summary>
/// The launcher window (WPF): a borderless dark window with a navigation rail (Play, Game setup, Options, Steam &amp;
/// tools, About), the Steam party, toasts, an in-window dialog and the friends flyout. Closing it with a game to start
/// sets <see cref="Result"/> (the same contract as <see cref="MainForm.Result"/>); <see cref="Program"/> then starts it.
/// </summary>
internal partial class LauncherWindow : Window
{
	public readonly UiContext Ctx;

	/// <summary>The config to start the game with (null: the window was closed without starting).</summary>
	public Config Result { get; private set; }

	/// <summary>The game is started for a Steam party (its tunnel settings mustn't be saved).</summary>
	public bool SteamPartyLaunch { get; private set; }

	public string GameDir => Ctx.GameDir;

	public readonly PlayPage Play;

	public readonly GameSetupPage Setup;

	public readonly OptionsPage Options;

	public readonly ToolsPage Tools;

	public readonly AboutPage About;

	private readonly Dictionary<string, FrameworkElement> _pages = new Dictionary<string, FrameworkElement>();

	private readonly Dictionary<string, RadioButton> _nav = new Dictionary<string, RadioButton>();

	private string _page;

	private readonly DispatcherTimer _pump = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(33) };

	private readonly DispatcherTimer _friendsRefresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };

	private bool _steamHooked;

	private bool _pumpFailed;

	private Task _dialog = Task.CompletedTask;

	private TaskCompletionSource<int> _dialogResult;

	/// <summary>The newer release found, if any.</summary>
	private Updater.Release _update;

	public LauncherWindow(UiContext ctx)
	{
		Ctx = ctx;
		GameSkin.Apply(Ctx.GameDir);
		InitializeComponent();
		Title = ModInfo.ProductName + " " + ModInfo.Version;
		VersionText.Text = "TABMP " + ModInfo.Version;
		try
		{
			using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("TABMP.Launcher.logo.png");
			Logo.Source = Bitmap(s);
			using Stream i = Assembly.GetExecutingAssembly().GetManifestResourceStream("TABMP.Launcher.app.ico");
			Icon = BitmapFrame.Create(i, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
		}
		catch
		{
		}
		Play = new PlayPage(this);
		Setup = new GameSetupPage(this);
		Options = new OptionsPage(this);
		Tools = new ToolsPage(this);
		About = new AboutPage(this);
		Add("play", Play, NavPlay);
		Add("game", Setup, NavGame);
		Add("options", Options, NavOptions);
		Add("tools", Tools, NavTools);
		Add("about", About, NavAbout);
		Friends.InviteRequested = Play.InviteFriend;
		Friends.CloseRequested += CloseFriends;
		SavePick.Picked += SavePicked;
		SavePick.Cancelled += CloseSavePicker;
		SavePick.DeleteRequested += DeleteSaves;
		Ctx.RoleChanged += ApplyRole;
		ApplyRole();
		_pump.Tick += Pump_Tick;
		_friendsRefresh.Tick += delegate
		{
			_friendsRefresh.Stop();
			if (FriendsOpen)
			{
				Friends.Refresh();
			}
		};
		Root.SizeChanged += delegate
		{
			Root.Clip = new RectangleGeometry(new Rect(Root.RenderSize), 16, 16);
		};
		StateChanged += delegate
		{
			// No maximized state: the window has its own frame and shadow.
			if (WindowState == WindowState.Maximized)
			{
				WindowState = WindowState.Normal;
			}
		};
		PreviewKeyDown += Window_PreviewKeyDown;
		ContentRendered += Window_ContentRendered;
		Closing += Window_Closing;
		Closed += Window_Closed;
		UpdateRail();
		Navigate("play");

		void Add(string key, FrameworkElement page, RadioButton nav)
		{
			page.Visibility = Visibility.Collapsed;
			PageHost.Children.Add(page);
			_pages[key] = page;
			_nav[key] = nav;
		}
	}

	private static BitmapImage Bitmap(Stream s)
	{
		BitmapImage b = new BitmapImage();
		b.BeginInit();
		b.CacheOption = BitmapCacheOption.OnLoad;
		b.StreamSource = s;
		b.EndInit();
		b.Freeze();
		return b;
	}

	// ---------------------------------------------------------------- start / end

	private void Window_ContentRendered(object sender, EventArgs e)
	{
		ContentRendered -= Window_ContentRendered;
		Invite.RegisterLinkType(Ctx.Exe);
		Updater.CleanOld(Ctx.ModDir);
		if (Ctx.S.AutoClean)
		{
			int keep = Ctx.S.KeepRuns;
			Task.Run(delegate
			{
				try
				{
					Ctx.CleanRuns(keep);
				}
				catch
				{
				}
			});
		}
		if (MainForm.PendingInvite != null)
		{
			Invite inv = MainForm.PendingInvite;
			MainForm.PendingInvite = null;
			Play.ApplyInvite(inv);
		}
		if (Ctx.S.CheckUpdates)
		{
			CheckForUpdate(userAsked: false);
		}
		InitSteam();
		ShowWhatsNewOnUpdate();
	}

	/// <summary>
	/// The first start of a new version (after an update, or a new copy over the old settings): what changed since the
	/// version that last saved the settings (that version's own notes when the settings are older than 0.24.12, which
	/// didn't keep it). A first install, or an older copy started again, shows nothing.
	/// </summary>
	private void ShowWhatsNewOnUpdate()
	{
		string last = Ctx.S.LastVersion;
		if (string.Equals(last, ModInfo.Version, StringComparison.Ordinal))
		{
			return;
		}
		bool fresh = !Ctx.S.Existed;
		Ctx.S.LastVersion = ModInfo.Version;
		Ctx.SaveSettings();
		Version current = Updater.Parse(ModInfo.Version);
		Version since = Updater.Parse(last);
		if (!fresh && current != null && (since == null || since < current))
		{
			ShowWhatsNew(since, "What's new in TABMP " + ModInfo.Version);
		}
	}

	/// <summary>
	/// The notes of the versions after <paramref name="since"/> (null: this version's only) up to this one, from the
	/// README's release blocks (<see cref="ReleaseNotes.Since"/>, at most 6 versions); a toast if there are none.
	/// </summary>
	public async void ShowWhatsNew(Version since, string title)
	{
		Version current = Updater.Parse(ModInfo.Version);
		string notes;
		try
		{
			notes = current == null ? null : ReleaseNotes.Since(Ctx.ModDir, since, current);
		}
		catch (Exception ex)
		{
			LauncherLog.Warn("What's new: couldn't read the release notes: " + ex.Message);
			notes = null;
		}
		if (notes == null)
		{
			Toast("No release notes found in " + System.IO.Path.Combine(Ctx.ModDir, "README-TABMP.txt") + ".", ToastKind.Warn);
			return;
		}
		await Alert(title, notes + "\n\nThe About page shows this again (What's new).", ToastKind.Good);
	}

	/// <summary>Starts Steam (after the window has painted: it takes a moment), then pumps it ~30 times a second.</summary>
	public async void InitSteam()
	{
		Play.SteamConnecting();
		RailStatus.Text = "Connecting to Steam...";
		await Dispatcher.Yield(DispatcherPriority.Background);
		await Task.Delay(60);
		bool ok;
		try
		{
			ok = SteamService.TryInit(Ctx.GameDir);
		}
		catch (Exception ex)
		{
			LauncherLog.Error("Starting Steam failed", ex);
			ok = false;
		}
		if (ok)
		{
			HookSteam();
			_pump.Start();
		}
		UpdateRail();
		Play.SteamReady();
		Tools.Bind();
		if (ok && SteamService.StartupLobby != 0)
		{
			ulong lobby = SteamService.StartupLobby;
			SteamService.StartupLobby = 0;
			SteamParty.EndReturn();
			Play.JoinLobby(lobby);
		}
		else if (ok && SteamParty.Returning)
		{
			// back from a finished co-op game: into the same party
			Navigate("play");
			Toast("Back to your party...", ToastKind.Info);
			SteamParty.BeginReturn();
		}
		else
		{
			SteamParty.EndReturn();
		}
	}

	private void HookSteam()
	{
		if (_steamHooked)
		{
			return;
		}
		_steamHooked = true;
		SteamService.AvatarLoaded += Steam_AvatarLoaded;
		SteamService.PersonaChanged += Steam_PersonaChanged;
		SteamService.JoinLobbyRequested += Steam_JoinLobbyRequested;
		SteamService.InviteReceived += Steam_InviteReceived;
		SteamParty.Changed += Party_Changed;
		SteamParty.Error += Party_Error;
		SteamParty.LaunchRequested += Party_LaunchRequested;
		SteamParty.FriendPartiesChanged += Party_FriendPartiesChanged;
	}

	private void UnhookSteam()
	{
		if (!_steamHooked)
		{
			return;
		}
		_steamHooked = false;
		SteamService.AvatarLoaded -= Steam_AvatarLoaded;
		SteamService.PersonaChanged -= Steam_PersonaChanged;
		SteamService.JoinLobbyRequested -= Steam_JoinLobbyRequested;
		SteamService.InviteReceived -= Steam_InviteReceived;
		SteamParty.Changed -= Party_Changed;
		SteamParty.Error -= Party_Error;
		SteamParty.LaunchRequested -= Party_LaunchRequested;
		SteamParty.FriendPartiesChanged -= Party_FriendPartiesChanged;
	}

	private void Pump_Tick(object sender, EventArgs e)
	{
		try
		{
			// every 2 seconds: Steam closed under the launcher is let go of at once (else it can't sign in again)
			if (++_pumpTicks % 60 == 0 && !SteamService.SteamAlive())
			{
				SteamLost();
				return;
			}
			SteamService.Pump();
		}
		catch (Exception ex)
		{
			if (!_pumpFailed)
			{
				_pumpFailed = true;
				LauncherLog.Error("Steam callbacks failed", ex);
			}
		}
	}

	private int _pumpTicks;

	/// <summary>Steam was closed while the launcher ran: its connection is dropped, the party forgotten; Retry connects again.</summary>
	private void SteamLost()
	{
		_pump.Stop();
		SteamService.Lost();
		UpdateRail();
		Play.SteamReady();
		Toast("Steam was closed. Start it again, then press Retry.", ToastKind.Warn);
	}

	private void Steam_AvatarLoaded(ulong id)
	{
		Avatars.Invalidate(id);
		Play.AvatarArrived(id);
		Friends.AvatarArrived(id);
		InviteAvatarArrived(id);
		if (id == SteamService.MyId)
		{
			UpdateRail();
		}
	}

	private void Steam_PersonaChanged(ulong id)
	{
		Avatars.Invalidate(id);
		Play.PersonaChanged(id);
		if (id == SteamService.MyId)
		{
			UpdateRail();
		}
		if (FriendsOpen)
		{
			_friendsRefresh.Stop();
			_friendsRefresh.Start();
		}
	}

	private void Steam_JoinLobbyRequested(ulong lobby)
	{
		if (WindowState == WindowState.Minimized)
		{
			WindowState = WindowState.Normal;
		}
		Activate();
		Play.JoinLobby(lobby);
	}

	private void Party_Changed() => Play.PartyChanged();

	/// <summary>What's known about the friends' parties changed: the Play page's list and the invite list show it.</summary>
	private void Party_FriendPartiesChanged()
	{
		Play.FriendPartiesChanged();
		if (FriendsOpen)
		{
			Friends.Refresh();
		}
	}

	private void Party_Error(string msg) => Toast(msg, ToastKind.Error);

	private void Party_LaunchRequested(PartyLaunch launch) => Play.OnLaunchRequested(launch);

	/// <summary>The Steam card at the bottom of the rail.</summary>
	private void UpdateRail()
	{
		if (SteamService.Available)
		{
			RailName.Text = SteamService.MyName;
			RailInitial.Text = Avatars.Initial(SteamService.MyName);
			RailAvatar.ImageSource = Avatars.Get(SteamService.MyId);
			RailStatus.Text = SteamParty.InParty ? "In a party" : "Steam connected";
			RailDot.Fill = Fx.Good;
		}
		else
		{
			RailName.Text = "Steam";
			RailInitial.Text = "S";
			RailAvatar.ImageSource = null;
			RailStatus.Text = "Not available";
			RailDot.Fill = Fx.Offline;
		}
	}

	public void RefreshRail() => UpdateRail();

	private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
	{
		Ctx.SaveSettings();
	}

	private void Window_Closed(object sender, EventArgs e)
	{
		_pump.Stop();
		_friendsRefresh.Stop();
		Play.Detach();
		if (Result == null && SteamService.Available && SteamParty.Phase != PartyPhase.None)
		{
			try
			{
				SteamParty.Leave();
			}
			catch
			{
			}
		}
		UnhookSteam();
	}

	/// <summary>Closes the window with the config to start the game with.</summary>
	public void Finish(Config cfg, bool steamParty)
	{
		Result = cfg;
		SteamPartyLaunch = steamParty;
		LauncherLog.Info("Start chosen in the launcher window" + (steamParty ? " (Steam party)" : ""));
		Close();
	}

	/// <summary>Checks what every start needs: a name and a supported game folder. Shows what's wrong otherwise.</summary>
	public bool CanStart()
	{
		Ctx.S.Name = MainForm.SteamName() ?? UiContext.CleanName(Ctx.S.Name);
		if (string.IsNullOrWhiteSpace(Ctx.S.Name))
		{
			Navigate("play");
			Play.FlagName();
			Toast("Type the name the other players see first.", ToastKind.Warn);
			return false;
		}
		if (!GameFolder.IsSupported(Ctx.GameDir))
		{
			Navigate("tools");
			_ = Alert("Game folder", GameFolder.Describe(Ctx.GameDir, out _) + "\n\nPick the game folder on this page.", ToastKind.Warn);
			return false;
		}
		Ctx.SaveSettings();
		return true;
	}

	/// <summary>Opens the classic (WinForms) launcher: its diagnostics, bug report, replays. If it starts a game, this window closes with it.</summary>
	public void OpenClassic()
	{
		Ctx.SaveSettings();
		MainForm.PendingInvite = null;
		Config result = null;
		string gameDir = Ctx.GameDir;
		Hide();
		try
		{
			using MainForm f = new MainForm(Ctx.Cfg, Ctx.ModDir, Ctx.GameDir, Ctx.S);
			if (f.ShowDialog() == System.Windows.Forms.DialogResult.OK && f.Result != null)
			{
				result = f.Result;
			}
			gameDir = f.GameDir;
		}
		catch (Exception ex)
		{
			LauncherLog.Error("The classic launcher failed", ex);
			Toast("The classic launcher hit an error: " + ex.Message, ToastKind.Error);
		}
		Ctx.GameDir = gameDir;
		GameSkin.Apply(Ctx.GameDir);
		if (result != null)
		{
			Result = result;
			Close();
			return;
		}
		Show();
		Activate();
		// Both windows share one session, including the host rules that aren't saved to disk.
		Ctx.LoadGameInfo();
		foreach (IPage p in _pages.Values.OfType<IPage>())
		{
			p.Bind();
		}
	}

	/// <summary>Changes the game folder and saves it.</summary>
	public void SetGameDir(string d)
	{
		if (d == null)
		{
			return;
		}
		Ctx.GameDir = GameFolder.Normalize(d);
		GameFolder.Save(Ctx.ModDir, Ctx.GameDir);
		LauncherLog.GameFolderInfo(Ctx.GameDir, "the launcher window");
		Tools.Bind();
		About.Bind();
		Play.UpdateInstallLine();
		GameSkin.Apply(Ctx.GameDir);
	}

	// ---------------------------------------------------------------- navigation

	public void Navigate(string key)
	{
		// only the player who sets up the game (a party's host, a direct host) has Game setup
		if (key == "game" && !Ctx.CanSetUp)
		{
			return;
		}
		if (_nav.TryGetValue(key, out RadioButton rb))
		{
			if (rb.IsChecked == true)
			{
				ShowPage(key);
			}
			else
			{
				rb.IsChecked = true;
			}
		}
	}

	/// <summary>
	/// The role changed: Game setup and the save picker are only for the player who sets up the game - the host of
	/// their own Steam party, or a direct host (the direct connection open on Host).
	/// </summary>
	private void ApplyRole()
	{
		bool setUp = Ctx.CanSetUp;
		NavGame.IsEnabled = setUp;
		NavGame.ToolTip = setUp ? null : Ctx.IsClient && SteamService.Available && SteamParty.Phase != PartyPhase.None ? "The party's host sets up the game" : "Create a party to set up a game";
		if (!setUp)
		{
			CloseSavePicker();
			if (_page == "game")
			{
				Navigate("play");
			}
		}
	}

	private void Nav_Checked(object sender, RoutedEventArgs e)
	{
		if (sender is RadioButton rb && rb.Tag is string key && _pages.Count > 0)
		{
			ShowPage(key);
		}
	}

	private void ShowPage(string key)
	{
		if (!_pages.TryGetValue(key, out FrameworkElement page))
		{
			return;
		}
		if (_page != key)
		{
			foreach (KeyValuePair<string, FrameworkElement> p in _pages)
			{
				if (p.Key != key)
				{
					p.Value.Visibility = Visibility.Collapsed;
				}
			}
			page.Visibility = Visibility.Visible;
			Fx.Enter(page, 26, 0, 320);
			_page = key;
		}
		(page as IPage)?.OnShown();
		MoveIndicator(_nav[key]);
	}

	/// <summary>Slides the amber bar beside the selected navigation item.</summary>
	private void MoveIndicator(RadioButton rb)
	{
		if (!rb.IsLoaded)
		{
			rb.Loaded += Later;
			return;
		}
		double y = rb.TranslatePoint(new Point(0, 0), NavGrid).Y + (rb.ActualHeight - NavIndicator.Height) / 2;
		DoubleAnimation a = new DoubleAnimation(y, TimeSpan.FromMilliseconds(NavIndicator.Opacity == 0 ? 1 : 300)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 } };
		NavIndicatorY.BeginAnimation(TranslateTransform.YProperty, a);
		NavIndicator.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(250)));

		void Later(object s, RoutedEventArgs e)
		{
			rb.Loaded -= Later;
			MoveIndicator(rb);
		}
	}

	// ---------------------------------------------------------------- chrome

	private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

	private void Close_Click(object sender, RoutedEventArgs e) => Close();

	private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key != Key.Escape)
		{
			return;
		}
		if (DialogOverlay.Visibility == Visibility.Visible)
		{
			CloseDialog(0);
			e.Handled = true;
		}
		else if (SaveOverlay.Visibility == Visibility.Visible)
		{
			CloseSavePicker();
			e.Handled = true;
		}
		else if (FriendsOpen)
		{
			CloseFriends();
			e.Handled = true;
		}
	}

	// ---------------------------------------------------------------- save picker

	/// <summary>The host's Load save: the saves to pick from; the save picked becomes the game to start.</summary>
	public void PickSave()
	{
		if (!Ctx.CanSetUp)
		{
			return;
		}
		Ctx.LoadGameInfo();
		SavePick.Fill(Ctx.Info.SaveDir, Ctx.S.HostSave, Ctx.MyPlayerName);
		SaveOverlay.Visibility = Visibility.Visible;
		SaveOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
		Dispatcher.BeginInvoke(DispatcherPriority.Input, (Action)SavePick.FocusList);
	}

	private void SavePicked(string name)
	{
		Ctx.S.HostGame = "load";
		Ctx.S.HostSave = name;
		Ctx.SaveSettings();
		CloseSavePicker();
		Ctx.RaiseSetupChanged();
	}

	/// <summary>Deletes saves picked in the save picker (to the Recycle Bin, after asking), then lists the saves again.</summary>
	private async void DeleteSaves(List<string> names)
	{
		string what = names.Count == 1 ? "\"" + names[0] + "\"" : names.Count + " saves";
		if (!await Confirm("Delete " + what + "?", (names.Count == 1 ? "The save" : "They") + " and " + (names.Count == 1 ? "its" : "their") + " co-op files go to the Recycle Bin.", "Delete", "Keep", ToastKind.Warn))
		{
			return;
		}
		string dir = Ctx.Info.SaveDir;
		List<string> failed = names.SelectMany(n => SaveFiles.Delete(dir, n)).ToList();
		LauncherLog.Info("Save picker: deleted " + string.Join(", ", names) + (failed.Count > 0 ? " (failed: " + string.Join("; ", failed) + ")" : ""));
		bool current = names.Any(n => string.Equals(n, Ctx.S.HostSave, StringComparison.OrdinalIgnoreCase));
		if (current)
		{
			// the save to load is gone: pick another
			Ctx.S.HostSave = "";
			Ctx.SaveSettings();
			Ctx.RaiseSetupChanged();
		}
		SavePick.Fill(dir, Ctx.S.HostSave, Ctx.MyPlayerName);
		Toast(failed.Count > 0 ? "Some files couldn't be deleted: " + string.Join("; ", failed) : (names.Count == 1 ? "Save deleted." : names.Count + " saves deleted.") + " They're in the Recycle Bin.", failed.Count > 0 ? ToastKind.Error : ToastKind.Good);
	}

	private void CloseSavePicker()
	{
		SaveOverlay.BeginAnimation(OpacityProperty, null);
		SaveOverlay.Visibility = Visibility.Collapsed;
	}

	private void SaveDim_Click(object sender, MouseButtonEventArgs e) => CloseSavePicker();

	// ---------------------------------------------------------------- friends flyout

	public bool FriendsOpen => FriendsOverlay.Visibility == Visibility.Visible;

	public void OpenFriends()
	{
		if (!SteamService.Available)
		{
			Toast("Steam isn't available: " + SteamService.UnavailableReason, ToastKind.Warn);
			return;
		}
		Friends.Refresh();
		FriendsOverlay.Visibility = Visibility.Visible;
		Duration d = TimeSpan.FromMilliseconds(320);
		FriendsSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(420, 0, d) { EasingFunction = Fx.EaseOut });
		FriendsDim.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, d));
		Friends.FocusSearch();
	}

	public void CloseFriends()
	{
		if (!FriendsOpen)
		{
			return;
		}
		Duration d = TimeSpan.FromMilliseconds(220);
		DoubleAnimation slide = new DoubleAnimation(420, d) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
		slide.Completed += delegate
		{
			FriendsOverlay.Visibility = Visibility.Collapsed;
		};
		FriendsSlide.BeginAnimation(TranslateTransform.XProperty, slide);
		FriendsDim.BeginAnimation(OpacityProperty, new DoubleAnimation(0, d));
	}

	private void FriendsDim_Click(object sender, MouseButtonEventArgs e) => CloseFriends();

	// ---------------------------------------------------------------- toasts

	/// <summary>Shows a notification in the corner for a few seconds.</summary>
	public void Toast(string text, ToastKind kind = ToastKind.Info)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			return;
		}
		(Brush color, string glyph) = kind switch
		{
			ToastKind.Good => ((Brush)Fx.Good, "\uE73E"),
			ToastKind.Warn => (Fx.Warn, "\uE7BA"),
			ToastKind.Error => (Fx.Bad, "\uEA39"),
			_ => (Fx.Accent, "\uE946")
		};
		Grid content = new Grid();
		content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		TextBlock icon = new TextBlock { Text = glyph, Style = (Style)FindResource("Icon"), Foreground = color, Margin = new Thickness(0, 1, 12, 0), VerticalAlignment = VerticalAlignment.Top };
		TextBlock msg = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Fx.Text, FontSize = 13 };
		Button close = new Button { Content = "\uE711", Style = (Style)FindResource("IconButton"), Width = 26, Height = 26, MinHeight = 0, FontSize = 10, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Margin = new Thickness(8, -4, -6, 0), VerticalAlignment = VerticalAlignment.Top };
		Grid.SetColumn(msg, 1);
		Grid.SetColumn(close, 2);
		content.Children.Add(icon);
		content.Children.Add(msg);
		content.Children.Add(close);
		Border card = new Border
		{
			Background = Fx.Brush(0xF51B1F13),
			BorderBrush = Fx.Brush(0xFF6E5530),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(12),
			Padding = new Thickness(16, 12, 14, 12),
			Margin = new Thickness(0, 8, 0, 0),
			Child = content,
			Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.5 }
		};
		Border bar = new Border { Width = 3, CornerRadius = new CornerRadius(1.5), Background = color, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-10, 2, 0, 2) };
		content.Children.Insert(0, bar);
		while (ToastHost.Children.Count >= 4)
		{
			ToastHost.Children.RemoveAt(0);
		}
		ToastHost.Children.Add(card);
		Fx.Enter(card, 60, 0, 300);
		DispatcherTimer t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(kind == ToastKind.Error ? 9 : 5) };
		t.Tick += delegate
		{
			t.Stop();
			Dismiss();
		};
		close.Click += delegate
		{
			t.Stop();
			Dismiss();
		};
		t.Start();

		void Dismiss()
		{
			DoubleAnimation fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
			fade.Completed += delegate
			{
				ToastHost.Children.Remove(card);
			};
			card.BeginAnimation(OpacityProperty, fade);
			(card.RenderTransform as TranslateTransform)?.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(40, TimeSpan.FromMilliseconds(220)));
		}
	}

	// ---------------------------------------------------------------- Steam invites

	/// <summary>The invite cards shown, by lobby, with the inviter (their avatar is filled in when Steam has it).</summary>
	private readonly Dictionary<ulong, (Border card, ulong from, ImageBrush avatar)> _invites = new Dictionary<ulong, (Border, ulong, ImageBrush)>();

	/// <summary>A friend invited this player to their party: a card at the top right to join it (or not), so the Steam
	/// overlay or chat isn't needed. It stays a minute; a second invite to the same party replaces it.</summary>
	private void Steam_InviteReceived(ulong from, ulong lobby)
	{
		if (lobby == 0 || (SteamParty.InParty && SteamParty.LobbyId == lobby))
		{
			return;
		}
		CloseInvite(lobby, animate: false);
		string name = SteamService.NameOf(from);
		if (string.IsNullOrWhiteSpace(name))
		{
			name = "A friend";
		}
		Grid avatar = new Grid { Width = 46, Height = 46, VerticalAlignment = VerticalAlignment.Top };
		avatar.Children.Add(new Ellipse { Fill = Fx.Brush(0xFF252A19) });
		avatar.Children.Add(new TextBlock { Text = Avatars.Initial(name), FontWeight = FontWeights.SemiBold, FontSize = 18, Foreground = Fx.Text, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
		ImageBrush picture = new ImageBrush { ImageSource = Avatars.Get(from), Stretch = Stretch.UniformToFill };
		avatar.Children.Add(new Ellipse { Fill = picture });
		avatar.Children.Add(new Ellipse { Width = 14, Height = 14, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Fill = Fx.Good, Stroke = Fx.Brush(0xFF1B1F13), StrokeThickness = 2.5 });
		StackPanel text = new StackPanel { Margin = new Thickness(14, 0, 0, 0) };
		text.Children.Add(new TextBlock { Text = "PARTY INVITE", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Fx.Accent });
		text.Children.Add(new TextBlock { Text = name, FontSize = 15.5, FontWeight = FontWeights.SemiBold, Foreground = Fx.Text, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
		string what = "invited you to play They Are Billions together.";
		if (SteamParty.InParty)
		{
			what += " Joining leaves your current party.";
		}
		text.Children.Add(new TextBlock { Text = what, FontSize = 12.5, Foreground = Fx.Sub, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
		Button join = new Button { Content = "Join party", Style = (Style)FindResource("PrimaryButton"), MinHeight = 32, Padding = new Thickness(16, 0, 16, 0) };
		Button decline = new Button { Content = "Not now", Style = (Style)FindResource("GhostButton"), MinHeight = 32, Margin = new Thickness(8, 0, 0, 0) };
		StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
		buttons.Children.Add(join);
		buttons.Children.Add(decline);
		text.Children.Add(buttons);
		Grid content = new Grid();
		content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		Grid.SetColumn(text, 1);
		content.Children.Add(avatar);
		content.Children.Add(text);
		Border card = new Border
		{
			Background = Fx.Brush(0xF71B1F13),
			BorderBrush = Fx.Brush(0xFFC8A050),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(14),
			Padding = new Thickness(16, 14, 16, 14),
			Margin = new Thickness(0, 8, 0, 0),
			Child = content,
			Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 22, ShadowDepth = 3, Opacity = 0.55, Color = Colors.Black }
		};
		WindowChrome.SetIsHitTestVisibleInChrome(card, true);
		_invites[lobby] = (card, from, picture);
		InviteHost.Children.Add(card);
		Fx.Enter(card, 0, -24, 320);
		DispatcherTimer t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
		t.Tick += delegate
		{
			t.Stop();
			CloseInvite(lobby, animate: true);
		};
		t.Start();
		join.Click += delegate
		{
			t.Stop();
			CloseInvite(lobby, animate: true);
			LauncherLog.Info($"Steam: invite from {from} accepted in the launcher");
			if (WindowState == WindowState.Minimized)
			{
				WindowState = WindowState.Normal;
			}
			Play.JoinLobby(lobby);
		};
		decline.Click += delegate
		{
			t.Stop();
			CloseInvite(lobby, animate: true);
		};
		// get the player's attention without taking the focus from another window
		if (!IsActive)
		{
			FlashTaskbar();
		}
	}

	private void CloseInvite(ulong lobby, bool animate)
	{
		if (!_invites.TryGetValue(lobby, out var invite))
		{
			return;
		}
		_invites.Remove(lobby);
		Border card = invite.card;
		if (!animate)
		{
			InviteHost.Children.Remove(card);
			return;
		}
		DoubleAnimation fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(200));
		fade.Completed += delegate
		{
			InviteHost.Children.Remove(card);
		};
		card.BeginAnimation(OpacityProperty, fade);
	}

	/// <summary>An inviter's avatar arrived from Steam: shown on their card.</summary>
	private void InviteAvatarArrived(ulong id)
	{
		foreach (var invite in _invites.Values)
		{
			if (invite.from == id)
			{
				invite.avatar.ImageSource = Avatars.Get(id);
			}
		}
	}

	[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
	private struct FLASHWINFO
	{
		public uint cbSize;

		public IntPtr hwnd;

		public uint dwFlags;

		public uint uCount;

		public uint dwTimeout;
	}

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

	/// <summary>Flashes the taskbar button until the window comes to the front (FLASHW_TRAY | FLASHW_TIMERNOFG).</summary>
	private void FlashTaskbar()
	{
		try
		{
			FLASHWINFO f = new FLASHWINFO
			{
				cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(FLASHWINFO)),
				hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle,
				dwFlags = 2u | 12u,
				uCount = 0u,
				dwTimeout = 0u
			};
			FlashWindowEx(ref f);
		}
		catch
		{
		}
	}

	// ---------------------------------------------------------------- dialogs (in the window, not Win32 message boxes)

	/// <summary>Asks a question; true if the first (primary) button was chosen.</summary>
	public async Task<bool> Confirm(string title, string text, string yes = "OK", string no = "Cancel", ToastKind kind = ToastKind.Info)
	{
		return await ShowDialogAsync(title, text, kind, null, yes, no) == 1;
	}

	public Task Alert(string title, string text, ToastKind kind = ToastKind.Info) => ShowDialogAsync(title, text, kind, null, "OK");

	// ---------------------------------------------------------------- Steam's launch options

	/// <summary>Steam's launch options are being changed (the pages show it and keep their buttons off).</summary>
	public bool LaunchOptionsBusy { get; private set; }

	/// <summary>While <see cref="LaunchOptionsBusy"/>: true when TABMP is being set, false when removed.</summary>
	public bool LaunchOptionsSetting { get; private set; }

	/// <summary>The launch options started or finished changing: the pages read them again.</summary>
	public event Action LaunchOptionsChanged;

	/// <summary>
	/// Sets (or removes) TABMP as the game's Steam launch option - for the Steam &amp; tools page and the Play page's
	/// banner. Steam only reads it when it starts, so a running Steam is closed and started again (asked first). That
	/// is the helper's work (<see cref="SteamLaunchOptions.StartHelper"/>): Steam closes the launcher along with
	/// itself, and a launcher still connected to it would keep the new Steam from signing in - so the launcher closes
	/// first, and the helper reopens TABMP through Steam's Play button (the option at work), or as it was once removed.
	/// </summary>
	public async void ApplyLaunchOptions(bool set)
	{
		if (LaunchOptionsBusy)
		{
			return;
		}
		if (SteamLaunchOptions.SteamRunning)
		{
			if (!await Confirm("Restart Steam?", "Steam only reads its launch options when it starts. The launcher closes, Steam closes, TABMP is " + (set ? "set in" : "removed from") + " the game's launch options, Steam starts again and TABMP reopens" + (set ? " through Steam's Play button" : "") + ".\n\nAnything running in Steam (other games, downloads) stops for a moment" + (SteamService.Available && SteamParty.Phase != PartyPhase.None ? ", and you leave your party." : "."), set ? "Restart Steam and set up" : "Restart Steam and remove", "Cancel", ToastKind.Warn))
			{
				return;
			}
			string why = SteamLaunchOptions.StartHelper(Ctx.Exe, set);
			if (why != null)
			{
				await Alert("Steam launch options", "That didn't work: " + why + "\n\nYou can set it by hand: copy the text on the Steam & tools page into Steam > They Are Billions > Properties > Launch options.", ToastKind.Error);
				return;
			}
			Close();
			return;
		}
		// Steam isn't running: its settings file can be edited right away
		LaunchOptionsBusy = true;
		LaunchOptionsSetting = set;
		LaunchOptionsChanged?.Invoke();
		string exe = Ctx.Exe;
		string err;
		try
		{
			err = await Task.Run(() => SteamLaunchOptions.Apply(exe, set, 0));
		}
		catch (Exception ex)
		{
			err = ex.Message;
		}
		LaunchOptionsBusy = false;
		LaunchOptionsChanged?.Invoke();
		if (err != null)
		{
			LauncherLog.Warn("Steam launch options: " + err);
			await Alert("Steam launch options", "That didn't work: " + err + "\n\nYou can set it by hand: copy the text on the Steam & tools page into Steam > They Are Billions > Properties > Launch options.", ToastKind.Error);
			return;
		}
		Toast(set ? "Steam's Play button now starts TABMP." : "Steam's Play button starts the plain game again.", ToastKind.Good);
	}

	/// <summary>Asks for a line of text; null if cancelled.</summary>
	public async Task<string> Prompt(string title, string text, string value)
	{
		int r = await ShowDialogAsync(title, text, ToastKind.Info, value ?? "", "OK", "Cancel");
		return r == 1 ? DialogInput.Text : null;
	}

	/// <summary>Called from a background thread: asks on the window's thread and waits for the answer.</summary>
	public bool ConfirmFromWorker(string title, string text, string yes, string no)
	{
		return Dispatcher.Invoke(() => Confirm(title, text, yes, no, ToastKind.Warn)).GetAwaiter().GetResult();
	}

	/// <summary>Shows the dialog (one at a time); 1 = the primary button, 0 = the other / Escape.</summary>
	private async Task<int> ShowDialogAsync(string title, string text, ToastKind kind, string input, string primary, string secondary = null)
	{
		while (!_dialog.IsCompleted)
		{
			await _dialog;
		}
		TaskCompletionSource<int> tcs = new TaskCompletionSource<int>();
		_dialogResult = tcs;
		_dialog = tcs.Task;
		DialogTitle.Text = title;
		DialogText.Text = text;
		// a long text (what's new, release notes) gets a wider card; it scrolls past 400 pixels
		DialogCard.Width = text.Length > 500 ? 640 : 480;
		DialogScroll.ScrollToTop();
		(Brush color, string glyph, uint bg) = kind switch
		{
			ToastKind.Warn => ((Brush)Fx.Warn, "\uE7BA", 0x26F0A040u),
			ToastKind.Error => (Fx.Bad, "\uEA39", 0x26EC6450u),
			ToastKind.Good => (Fx.Good, "\uE73E", 0x26A6D35Eu),
			_ => (Fx.Accent, "\uE946", 0x26F0A63Cu)
		};
		DialogIcon.Text = glyph;
		DialogIcon.Foreground = color;
		DialogIconBg.Background = Fx.Brush(bg);
		DialogInput.Visibility = input != null ? Visibility.Visible : Visibility.Collapsed;
		DialogInput.Text = input ?? "";
		DialogButtons.Children.Clear();
		if (secondary != null)
		{
			Button b2 = new Button { Content = secondary, MinWidth = 100, Margin = new Thickness(0, 0, 10, 0) };
			b2.Click += delegate
			{
				CloseDialog(0);
			};
			DialogButtons.Children.Add(b2);
		}
		Button b1 = new Button { Content = primary, MinWidth = 110, Style = (Style)FindResource("PrimaryButton"), IsDefault = true };
		b1.Click += delegate
		{
			CloseDialog(1);
		};
		DialogButtons.Children.Add(b1);
		DialogOverlay.Visibility = Visibility.Visible;
		Duration d = TimeSpan.FromMilliseconds(240);
		DialogOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
		DialogScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1, d) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 } });
		DialogScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1, d) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 } });
		if (input != null)
		{
			DialogInput.Focus();
			DialogInput.SelectAll();
		}
		else
		{
			b1.Focus();
		}
		return await tcs.Task;
	}

	private void CloseDialog(int result)
	{
		TaskCompletionSource<int> tcs = _dialogResult;
		if (tcs == null)
		{
			return;
		}
		_dialogResult = null;
		DoubleAnimation fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140));
		fade.Completed += delegate
		{
			if (_dialogResult == null)
			{
				DialogOverlay.Visibility = Visibility.Collapsed;
			}
		};
		DialogOverlay.BeginAnimation(OpacityProperty, fade);
		tcs.TrySetResult(result);
	}

	// ---------------------------------------------------------------- updates

	/// <summary>
	/// Asks GitHub for the latest release in the background; shows it in the rail (and on the tools page) if it's newer.
	/// <paramref name="install"/> (the rail's Update button): a newer release is installed right away (after the
	/// player confirms: downloaded, checked, the files replaced, the launcher restarted).
	/// </summary>
	public void CheckForUpdate(bool userAsked, bool install = false)
	{
		Tools.SetUpdateStatus("Asking GitHub...", Fx.Sub, busy: true);
		RailUpdate.IsEnabled = false;
		Task.Run(delegate
		{
			Updater.Release r = Updater.Latest(out string why);
			Dispatcher.BeginInvoke((Action)delegate
			{
				RailUpdate.IsEnabled = true;
				bool newer = Updater.IsNewer(r);
				_update = newer ? r : null;
				UpdateText.Text = newer ? "TABMP " + r.Version.ToString(3) + " is available" : "";
				Fx.Show(UpdateChip, newer);
				if (newer)
				{
					UpdateChip.ToolTip = (r.Name ?? r.Tag) + "\n" + (r.Notes.Length > 600 ? r.Notes.Substring(0, 600) + "..." : r.Notes);
				}
				Tools.SetUpdateStatus(r == null ? "Couldn't check: " + why : newer ? r.Version.ToString(3) + " is available" : "Up to date (" + ModInfo.Version + ")", r == null ? Fx.Warn : newer ? Fx.Accent : Fx.Good, busy: false, canInstall: newer);
				if (install && newer)
				{
					InstallUpdate();
				}
				else if (userAsked)
				{
					Toast(r == null ? "Couldn't check for updates: " + why : newer ? "TABMP " + r.Version.ToString(3) + " is available." : "You have the latest version (" + ModInfo.Version + ").", r == null ? ToastKind.Warn : ToastKind.Info);
				}
			});
		});
	}

	private void RailUpdate_Click(object sender, RoutedEventArgs e) => CheckForUpdate(userAsked: true, install: true);

	private void UpdateInstall_Click(object sender, RoutedEventArgs e) => InstallUpdate();

	/// <summary>Installs the newer release (<see cref="Updater.Install"/>) and restarts the launcher.</summary>
	public async void InstallUpdate()
	{
		Updater.Release r = _update;
		string notes = r == null ? "" : ReleaseNotes.Plain(r.Notes);
		if (r == null || Installing || !await Confirm("Install TABMP " + r.Version.ToString(3) + "?", (notes.Length > 0 ? "What changed:\n" + notes + "\n\n" : "") + "The launcher downloads it from GitHub, checks it, replaces its files (your settings, logs, recordings and maps stay) and restarts. Every player needs the same version.\n\nRelease page: " + r.Page, "Install", "Not now") || Installing)
		{
			return;
		}
		await InstallRelease(r, canRetryUpdate: true);
	}

	/// <summary>A release is being installed: the pages keep their install buttons off (<see cref="InstallingChanged"/>).</summary>
	public bool Installing { get; private set; }

	public event Action InstallingChanged;

	private void SetInstalling(bool on)
	{
		Installing = on;
		InstallingChanged?.Invoke();
	}

	/// <summary>
	/// Installs another version (an older one included: the Tools page's list and stable versions, the Play page's
	/// banner) after the player confirms; see <see cref="InstallRelease"/>.
	/// </summary>
	public async Task InstallVersion(Updater.Release r)
	{
		if (Installing)
		{
			return;
		}
		string v = r.Version.ToString(3);
		Version current = Updater.Parse(ModInfo.Version);
		bool older = current != null && r.Version < current;
		string text = (r.Stable ? v + " is a stable version. " : "") + "Every player in a game needs the same version.\n\nThe launcher downloads it from GitHub, checks it, replaces its files and restarts. Your settings, saves, maps and recordings stay" + (older ? " (a recording made with a newer version may not play in " + v + ").\n\nTo come back to the newest version: Steam & tools > Updates > Check now, then Install update." : ".");
		if (await Confirm((older ? "Go back to TABMP " : "Install TABMP ") + v + "?", text, "Install", "Cancel") && !Installing)
		{
			await InstallRelease(r, canRetryUpdate: false);
		}
	}

	/// <summary>
	/// Downloads and installs a release (the newer one, or another version) with the update area's progress, then
	/// restarts the launcher. Returns null when it restarted, else why it wasn't installed.
	/// <paramref name="canRetryUpdate"/>: an update that failed still offers itself again.
	/// </summary>
	public async Task<string> InstallRelease(Updater.Release r, bool canRetryUpdate)
	{
		Ctx.SaveSettings();
		SetInstalling(true);
		UpdateInstall.IsEnabled = false;
		Tools.SetUpdateStatus("Installing TABMP " + r.Version.ToString(3) + "...", Fx.Sub, busy: true);
		string err = await Task.Run(delegate
		{
			try
			{
				return Updater.Install(r, Ctx.ModDir, () => ConfirmFromWorker("Update", "This release publishes no checksum, so the download can't be checked. Install it anyway?", "Install", "Cancel"), delegate(string msg)
				{
					Dispatcher.BeginInvoke((Action)delegate
					{
						UpdateText.Text = msg;
						Tools.SetUpdateStatus(msg, Fx.Sub, busy: true);
					});
				});
			}
			catch (Exception ex)
			{
				return (ex.InnerException ?? ex).Message;
			}
		});
		if (err != null)
		{
			SetInstalling(false);
			UpdateInstall.IsEnabled = true;
			if (canRetryUpdate)
			{
				UpdateText.Text = "TABMP " + r.Version.ToString(3) + " is available";
			}
			Tools.SetUpdateStatus("TABMP " + r.Version.ToString(3) + " wasn't installed: " + err, Fx.Bad, busy: false, canInstall: canRetryUpdate);
			await Alert("Update", "TABMP " + r.Version.ToString(3) + " wasn't installed: " + err, ToastKind.Error);
			return err;
		}
		try
		{
			// The update can rename the launcher: start whichever is now in the mod folder.
			Process.Start(new ProcessStartInfo(ModInfo.LauncherPath(Ctx.ModDir)) { UseShellExecute = true, WorkingDirectory = Ctx.ModDir });
		}
		catch
		{
		}
		Close();
		return null;
	}
}
