using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TABMP.Launcher.Steam;

namespace TABMP.Launcher.Ui;

/// <summary>
/// The Steam &amp; tools page: Steam's launch options (so the Play button and invites start TABMP), the game folder,
/// updates, the logs folder and the classic launcher.
/// </summary>
internal partial class ToolsPage : UserControl, IPage
{
	private readonly LauncherWindow _w;

	private UiContext Ctx => _w.Ctx;

	private bool _loading;

	private LaunchOptionsState _state;

	/// <summary>The releases the version picker offers (null: not asked GitHub yet).</summary>
	private List<Updater.Release> _releases;

	private bool _versionsLoading;

	private bool _installing;

	public ToolsPage(LauncherWindow w)
	{
		_w = w;
		InitializeComponent();
		_w.LaunchOptionsChanged += OnLaunchOptionsChanged;
		Bind();
	}

	public void Bind()
	{
		_loading = true;
		CheckUpdates.IsChecked = Ctx.S.CheckUpdates;
		_loading = false;
		LaunchText.Text = SteamLaunchOptions.Desired(Ctx.Exe);
		ReadLaunchOptions();
		GameDirText.Text = Ctx.GameDir;
		GameDirState.Text = GameFolder.Describe(Ctx.GameDir, out bool good);
		GameDirState.Foreground = good ? Fx.Good : Fx.Bad;
		GameDirDot.Fill = good ? Fx.Good : Fx.Bad;
	}

	public void OnShown()
	{
		if (!_w.LaunchOptionsBusy)
		{
			ReadLaunchOptions();
		}
		if (_releases == null && !_versionsLoading)
		{
			LoadVersions();
		}
	}

	// ---------------------------------------------------------------- Steam launch options

	private void ReadLaunchOptions()
	{
		string current = null;
		try
		{
			_state = SteamLaunchOptions.Read(Ctx.Exe, out current);
		}
		catch (Exception ex)
		{
			LauncherLog.Error("Reading Steam's launch options failed", ex);
			_state = LaunchOptionsState.SteamNotFound;
		}
		(string text, Brush color, string glyph) = _state switch
		{
			LaunchOptionsState.Set => ("Steam's Play button starts TABMP.", (Brush)Fx.Good, "\uE73E"),
			LaunchOptionsState.NotSet => ("Steam's Play button starts the plain game.", Fx.Accent, "\uE946"),
			LaunchOptionsState.Other => ("The game has other launch options in Steam.", Fx.Warn, "\uE7BA"),
			_ => ("Steam (or its settings for this game) wasn't found on this PC.", Fx.Sub, "\uE711")
		};
		LaunchState.Text = text;
		LaunchState.Foreground = color;
		LaunchIcon.Text = glyph;
		LaunchIcon.Foreground = color;
		LaunchCurrent.Text = _state switch
		{
			LaunchOptionsState.Other => "Now: " + current + "  -  setting it up replaces them.",
			LaunchOptionsState.Set => "Accepted Steam invites open TABMP and join the party.",
			LaunchOptionsState.NotSet => "Set it up so friends' invites open TABMP straight away.",
			_ => "Set it by hand in Steam with the text below, once Steam is installed."
		};
		LaunchSetText.Text = _state == LaunchOptionsState.Other ? "Replace" : "Set up";
		LaunchSet.Visibility = _state == LaunchOptionsState.NotSet || _state == LaunchOptionsState.Other ? Visibility.Visible : Visibility.Collapsed;
		LaunchRemove.Visibility = _state == LaunchOptionsState.Set ? Visibility.Visible : Visibility.Collapsed;
	}

	private void LaunchSet_Click(object sender, RoutedEventArgs e) => _w.ApplyLaunchOptions(set: true);

	private void LaunchRemove_Click(object sender, RoutedEventArgs e) => _w.ApplyLaunchOptions(set: false);

	/// <summary>The window started or finished changing the launch options: the busy look, or the new state.</summary>
	private void OnLaunchOptionsChanged()
	{
		bool busy = _w.LaunchOptionsBusy;
		LaunchSet.IsEnabled = LaunchRemove.IsEnabled = !busy;
		LaunchSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
		LaunchIcon.Visibility = LaunchDotBg.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
		if (!busy)
		{
			ReadLaunchOptions();
			return;
		}
		LaunchState.Text = _w.LaunchOptionsSetting ? "Setting up Steam's launch options..." : "Removing TABMP from Steam's launch options...";
		LaunchState.Foreground = Fx.Text;
		LaunchCurrent.Text = SteamLaunchOptions.SteamRunning ? "Steam is restarting - this takes a few seconds." : "";
	}

	private void CopyLaunch_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			Clipboard.SetText(LaunchText.Text);
			_w.Toast("Launch options copied - paste them in Steam > They Are Billions > Properties.", ToastKind.Good);
		}
		catch
		{
		}
	}

	// ---------------------------------------------------------------- game folder

	private void ChangeDir_Click(object sender, RoutedEventArgs e)
	{
		_w.SetGameDir(GameFolder.Browse(new Win32Owner(_w), Ctx.GameDir, "Pick the They Are Billions folder (the one with TheyAreBillions.exe)"));
	}

	private void FindDir_Click(object sender, RoutedEventArgs e)
	{
		List<string> found = GameFolder.Detect(Ctx.ModDir);
		if (found.Count == 0)
		{
			FindNote.Text = "Not found - use Change... to pick the folder.";
			FindNote.Foreground = Fx.Bad;
			return;
		}
		FindNote.ToolTip = found.Count > 1 ? "Found:\n" + string.Join("\n", found) : null;
		if (!string.Equals(found[0], Ctx.GameDir, StringComparison.OrdinalIgnoreCase))
		{
			_w.SetGameDir(found[0]);
			FindNote.Text = "Found and picked.";
			FindNote.Foreground = Fx.Good;
		}
		else
		{
			FindNote.Text = found.Count == 1 ? "This is the only game folder found." : $"Found {found.Count} game folders; this one is the best match.";
			FindNote.Foreground = Fx.Sub;
		}
	}

	// ---------------------------------------------------------------- updates

	private void CheckUpdates_Changed(object sender, RoutedEventArgs e)
	{
		if (!_loading)
		{
			Ctx.S.CheckUpdates = CheckUpdates.IsChecked == true;
		}
	}

	private void CheckNow_Click(object sender, RoutedEventArgs e)
	{
		_w.CheckForUpdate(userAsked: true);
		if (!_versionsLoading)
		{
			LoadVersions();
		}
	}

	private void UpdInstall_Click(object sender, RoutedEventArgs e) => _w.InstallUpdate();

	/// <summary>
	/// Asks GitHub for the releases (100 per request): the stable versions' buttons and the version list, newest first.
	/// The stable versions are offered also when GitHub can't be asked.
	/// </summary>
	private async void LoadVersions()
	{
		_versionsLoading = true;
		VersionBox.IsEnabled = false;
		VersionInstall.IsEnabled = false;
		VersionNote.Text = "Asking GitHub for the releases...";
		VersionNote.Foreground = Fx.Sub;
		VersionNote.Visibility = Visibility.Visible;
		string why = null;
		List<Updater.Release> releases = await Task.Run(() => Updater.Releases(out why));
		_versionsLoading = false;
		_releases = releases;
		Version current = Updater.Parse(ModInfo.Version);
		List<VersionChoice> choices = releases.Select((Updater.Release r) => new VersionChoice(r, r.Version == current)).ToList();
		StableList.ItemsSource = choices.Where((VersionChoice c) => c.Release.Stable).ToList();
		VersionBox.ItemsSource = choices;
		VersionBox.IsEnabled = true;
		VersionBox.SelectedItem = choices.FirstOrDefault((VersionChoice c) => c.Installed) ?? choices.FirstOrDefault();
		if (why != null)
		{
			VersionNote.Text = "Couldn't list every release: " + why + ". The stable versions can still be installed.";
			VersionNote.Foreground = Fx.Warn;
		}
		Fx.Show(VersionNote, why != null);
		UpdateVersionInstall();
	}

	private void VersionBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateVersionInstall();

	private void UpdateVersionInstall()
	{
		VersionInstall.IsEnabled = !_installing && VersionBox.SelectedItem is VersionChoice choice && choice.CanInstall;
		StableList.IsEnabled = !_installing;
	}

	private void VersionInstall_Click(object sender, RoutedEventArgs e)
	{
		if (VersionBox.SelectedItem is VersionChoice choice)
		{
			Install(choice);
		}
	}

	private void StableInstall_Click(object sender, RoutedEventArgs e)
	{
		if ((sender as FrameworkElement)?.Tag is VersionChoice choice)
		{
			Install(choice);
		}
	}

	/// <summary>
	/// Installs a release from the version list or a stable version's button (an older one included) after the
	/// launcher's confirm: the update flow's download, checksum, file swap and restart.
	/// </summary>
	private async void Install(VersionChoice choice)
	{
		if (_installing || !choice.CanInstall)
		{
			return;
		}
		Updater.Release r = choice.Release;
		string v = r.Version.ToString(3);
		Version current = Updater.Parse(ModInfo.Version);
		bool older = current != null && r.Version < current;
		string text = (r.Stable ? v + " is a stable version. " : "") + "Every player in a game needs the same version.\n\nThe launcher downloads it from GitHub, checks it, replaces its files and restarts. Your settings, saves, maps and recordings stay" + (older ? " (a recording made with a newer version may not play in " + v + ").\n\nTo come back to the newest version: Steam & tools > Updates > Check now, then Install update." : ".");
		if (!await _w.Confirm((older ? "Go back to TABMP " : "Install TABMP ") + v + "?", text, "Install", "Cancel"))
		{
			return;
		}
		_installing = true;
		UpdateVersionInstall();
		string err = await _w.InstallRelease(r, canRetryUpdate: false);
		_installing = false;
		if (err != null)
		{
			UpdateVersionInstall();
		}
	}

	/// <summary>A release in the version list and the stable versions' buttons: what they show, and the release.</summary>
	public sealed class VersionChoice
	{
		public Updater.Release Release { get; }

		/// <summary>The running version (it can't be installed again).</summary>
		public bool Installed { get; }

		public VersionChoice(Updater.Release release, bool installed)
		{
			Release = release;
			Installed = installed;
		}

		public string Label => Release.Version.ToString(3);

		public string Detail => (Release.PublishedAt == default ? "" : Release.PublishedAt.ToString("yyyy-MM-dd")) + (Installed ? (Release.PublishedAt == default ? "" : " - ") + "installed" : "");

		public Visibility StableVisibility => Release.Stable ? Visibility.Visible : Visibility.Collapsed;

		public bool CanInstall => !Installed;

		public string ButtonText => Installed ? Label + " (installed)" : "Install " + Label;

		public string ButtonGlyph => Installed ? "\uE73E" : "\uE896";

		public string Tip => Installed ? "The version you have." : "Downloads TABMP " + Label + " from GitHub, checks it and restarts the launcher with it.";

		/// <summary>The list item's whole text (what a screen reader says).</summary>
		public string Text => Label + (Release.Stable ? " stable" : "") + (Detail.Length > 0 ? " - " + Detail : "");

		public override string ToString() => Text;
	}

	public void SetUpdateStatus(string text, Brush color, bool busy, bool canInstall = false)
	{
		UpdStatus.Text = text;
		UpdStatus.Foreground = color;
		UpdSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
		UpdInstall.Visibility = canInstall && !busy ? Visibility.Visible : Visibility.Collapsed;
	}

	// ---------------------------------------------------------------- tools

	private void Classic_Click(object sender, RoutedEventArgs e) => _w.OpenClassic();

	private void Logs_Click(object sender, RoutedEventArgs e) => OpenFolder(LogDir.Of(Ctx.ModDir));

	/// <summary>Zips the last game's logs (<see cref="LogPack.LastGame"/>, anonymized as the bug report setting says) and
	/// puts the zip on the clipboard as a file, ready to paste into a chat or an email.</summary>
	private async void CopyLogs_Click(object sender, RoutedEventArgs e)
	{
		string modDir = Ctx.ModDir;
		bool scrub = Ctx.S.BugPrivacy;
		try
		{
			string zip = await System.Threading.Tasks.Task.Run(() => LogPack.LastGame(modDir, scrub));
			if (zip == null)
			{
				_w.Toast("There are no game logs yet - play a game first.", ToastKind.Warn);
				return;
			}
			Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { zip });
			_w.Toast($"The last game's logs are copied ({new FileInfo(zip).Length / 1024 + 1} KB zip) - paste them into your message.", ToastKind.Good);
		}
		catch (Exception ex)
		{
			_w.Toast("Couldn't copy the logs: " + ex.Message, ToastKind.Error);
		}
	}

	private void ModDir_Click(object sender, RoutedEventArgs e) => OpenFolder(Ctx.ModDir);

	private void OpenFolder(string dir)
	{
		try
		{
			Directory.CreateDirectory(dir);
			Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
		}
		catch (Exception ex)
		{
			_w.Toast("Couldn't open " + dir + ": " + ex.Message, ToastKind.Error);
		}
	}
}
