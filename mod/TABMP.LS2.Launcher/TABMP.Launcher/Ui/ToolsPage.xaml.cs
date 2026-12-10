using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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

	private bool _applying;

	private LaunchOptionsState _state;

	public ToolsPage(LauncherWindow w)
	{
		_w = w;
		InitializeComponent();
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
		if (!_applying)
		{
			ReadLaunchOptions();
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

	private void LaunchSet_Click(object sender, RoutedEventArgs e) => ApplyLaunchOptions(set: true);

	private void LaunchRemove_Click(object sender, RoutedEventArgs e) => ApplyLaunchOptions(set: false);

	private async void ApplyLaunchOptions(bool set)
	{
		if (_applying)
		{
			return;
		}
		if (SteamLaunchOptions.SteamRunning && !await _w.Confirm("Restart Steam?", "Steam only reads its launch options when it starts, so the launcher closes Steam, " + (set ? "sets" : "removes") + " TABMP in the game's launch options and starts Steam again.\n\nAnything running in Steam (other games, downloads) stops for a moment.", set ? "Restart Steam and set up" : "Restart Steam and remove", "Cancel", ToastKind.Warn))
		{
			return;
		}
		_applying = true;
		LaunchSet.IsEnabled = LaunchRemove.IsEnabled = false;
		LaunchSpinner.Visibility = Visibility.Visible;
		LaunchIcon.Visibility = LaunchDotBg.Visibility = Visibility.Collapsed;
		LaunchState.Text = set ? "Setting up Steam's launch options..." : "Removing TABMP from Steam's launch options...";
		LaunchState.Foreground = Fx.Text;
		LaunchCurrent.Text = SteamLaunchOptions.SteamRunning ? "Steam is restarting - this takes a few seconds." : "";
		string err;
		try
		{
			err = await SteamLaunchOptions.ApplyAsync(Ctx.Exe, set);
		}
		catch (Exception ex)
		{
			err = ex.Message;
		}
		_applying = false;
		LaunchSet.IsEnabled = LaunchRemove.IsEnabled = true;
		LaunchSpinner.Visibility = Visibility.Collapsed;
		LaunchIcon.Visibility = LaunchDotBg.Visibility = Visibility.Visible;
		ReadLaunchOptions();
		if (err != null)
		{
			LauncherLog.Warn("Steam launch options: " + err);
			await _w.Alert("Steam launch options", "That didn't work: " + err + "\n\nYou can set it by hand: copy the text on this page into Steam > They Are Billions > Properties > Launch options.", ToastKind.Error);
		}
		else
		{
			_w.Toast(set ? "Steam's Play button now starts TABMP." : "Steam's Play button starts the plain game again.", ToastKind.Good);
		}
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

	private void CheckNow_Click(object sender, RoutedEventArgs e) => _w.CheckForUpdate(userAsked: true);

	private void UpdInstall_Click(object sender, RoutedEventArgs e) => _w.InstallUpdate();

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
