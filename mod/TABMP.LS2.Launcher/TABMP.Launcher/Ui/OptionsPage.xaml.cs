using System;
using System.Windows;
using System.Windows.Controls;

namespace TABMP.Launcher.Ui;

/// <summary>The Options page (<see cref="MainForm"/>'s BuildOptions, plus the window, monitor and input delay from its Play page).</summary>
internal partial class OptionsPage : UserControl, IPage
{
	private readonly LauncherWindow _w;

	private LauncherSettings S => _w.Ctx.S;

	private bool _loading;

	public OptionsPage(LauncherWindow w)
	{
		_w = w;
		_loading = true;
		InitializeComponent();
		foreach (string s in new[] { "The game's own setting", "Window 1280 x 720", "Window 1600 x 900", "Window 1920 x 1080" })
		{
			OWindow.Items.Add(s);
		}
		OMonitor.Items.Add("The main monitor");
		for (int i = 1; i <= 8; i++)
		{
			OMonitor.Items.Add("Monitor " + i);
		}
		foreach (string s in new[] { "Automatic input delay", "LAN (100 ms input delay)", "Internet (200 ms)", "Long distance (300 ms)" })
		{
			ODelay.Items.Add(s);
		}
		foreach (int n in UiContext.ThreadChoices)
		{
			OThreads.Items.Add(n == 0 ? $"Auto ({Config.AutoThreads})" : n.ToString());
		}
		OThreads.ToolTip = $"How many worker threads this PC uses for the multi-core simulation ({Environment.ProcessorCount} cores here). The game is the same with any number; more than 4 rarely helps and leaves fewer cores for drawing.";
		Keys.ItemsSource = new[]
		{
			Tuple.Create("Shift + middle mouse button", "Ping the map (or the minimap) for everyone."),
			Tuple.Create("Ctrl + Shift + P", "Look at the latest ping (again: the one before)."),
			Tuple.Create("Hold ` (left of 1)", "Show the player list: colours, connection, sync."),
			Tuple.Create("Space", "Pause or unpause the game for everyone."),
			Tuple.Create("Ctrl + Shift + R", "Resync: the host's game is sent to everyone again."),
			Tuple.Create("Ctrl + Shift + Enter", "Host, 3+ players: start with the players connected so far."),
			Tuple.Create("Mayor window", "Every player votes; the most votes wins, and a tie is a coin flip.")
		};
		_loading = false;
		Bind();
	}

	public void Bind()
	{
		_loading = true;
		try
		{
			OMove.IsChecked = S.ShowMoveMarkers;
			OBuild.IsChecked = S.ShowBuildMarkers;
			OGhosts.IsChecked = S.ShowGhosts;
			OCursors.IsChecked = S.ShowCursors;
			OTeamHud.IsChecked = S.ShowTeamHud;
			OPings.IsChecked = S.ShowPings;
			OSound.IsChecked = S.PingSound;
			OSecs.Value = Math.Max(1, Math.Min(30, S.PingSeconds));
			OAutoSave.IsChecked = S.AutoSave;
			OAutoSaveMin.Value = Math.Max(1, Math.Min(30, S.AutoSaveMinutes));
			ONetLog.IsChecked = S.NetLog;
			OWindow.SelectedIndex = Math.Max(0, Array.IndexOf(UiContext.Windows, S.Window));
			OMonitor.SelectedIndex = Math.Max(0, Math.Min(8, S.Monitor));
			ODelay.SelectedIndex = S.Delay > 0 ? (S.Delay >= 9 ? 3 : S.Delay < 6 ? 1 : 2) : 0;
			OThreads.SelectedIndex = Math.Max(0, Array.IndexOf(UiContext.ThreadChoices, S.Threads));
		}
		finally
		{
			_loading = false;
		}
		Update();
	}

	public void OnShown()
	{
	}

	private void Update()
	{
		PingOptions.IsEnabled = OPings.IsChecked == true;
		OSecsText.Text = (int)OSecs.Value + (OSecs.Value == 1 ? " second" : " seconds");
		AutoSaveOptions.IsEnabled = OAutoSave.IsChecked == true;
		OAutoSaveText.Text = (int)OAutoSaveMin.Value + (OAutoSaveMin.Value == 1 ? " minute" : " minutes");
	}

	private void Changed(object sender, RoutedEventArgs e)
	{
		if (_loading)
		{
			return;
		}
		S.ShowMoveMarkers = OMove.IsChecked == true;
		S.ShowBuildMarkers = OBuild.IsChecked == true;
		S.ShowGhosts = OGhosts.IsChecked == true;
		S.ShowCursors = OCursors.IsChecked == true;
		S.ShowTeamHud = OTeamHud.IsChecked == true;
		S.ShowPings = OPings.IsChecked == true;
		S.PingSound = OSound.IsChecked == true;
		S.PingSeconds = (int)OSecs.Value;
		S.AutoSave = OAutoSave.IsChecked == true;
		S.AutoSaveMinutes = (int)OAutoSaveMin.Value;
		S.NetLog = ONetLog.IsChecked == true;
		S.Window = UiContext.Windows[Math.Max(0, OWindow.SelectedIndex)];
		S.Monitor = Math.Max(0, OMonitor.SelectedIndex);
		S.Delay = ODelay.SelectedIndex switch
		{
			3 => 9,
			2 => 6,
			1 => 3,
			_ => 0
		};
		S.Threads = UiContext.ThreadChoices[Math.Max(0, OThreads.SelectedIndex)];
		Update();
	}

	private void OSecs_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (OSecsText != null)
		{
			Changed(sender, e);
			Update();
		}
	}

	private void OAutoSaveMin_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (OAutoSaveText != null)
		{
			Changed(sender, e);
			Update();
		}
	}
}
