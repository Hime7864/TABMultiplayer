using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace TABMP.Launcher.Ui;

/// <summary>
/// "The game" box on the Play page (the Steam party and the direct host panel): the host's game in one line with
/// New game / Custom level / Load save and the tick rate under it, or, for a party member, the game the host published, read-only.
/// </summary>
internal partial class GameBox : UserControl
{
	/// <summary>New game: set up a new survival map.</summary>
	public event RoutedEventHandler NewGame;

	/// <summary>Custom level: pick a custom level to host.</summary>
	public event RoutedEventHandler CustomGame;

	/// <summary>Load save: pick a save to continue.</summary>
	public event RoutedEventHandler LoadSave;

	/// <summary>The host moved the tick rate slider (ticks a second).</summary>
	public event Action<int> TickRateChanged;

	/// <summary>The host switched the client simulation on or off (every player's game takes it).</summary>
	public event Action<bool> ClientSimChanged;

	/// <summary>The slider / the switch is being set from the settings, not moved by the player.</summary>
	private bool _settingTick;

	private bool _settingSim;

	public GameBox()
	{
		InitializeComponent();
	}

	/// <summary>
	/// Shows the game; <paramref name="canChange"/> offers New game / Custom level / Load save (the host). <paramref name="shot"/>: a
	/// picture of the player's own base in the save, or of the custom level (null: the icon), <paramref name="shotCaption"/> what it shows.
	/// </summary>
	public void Show(string caption, string text, bool warn, bool canChange, ImageSource shot = null, string shotCaption = null)
	{
		CaptionText.Text = caption;
		Summary.Text = text;
		Summary.ToolTip = text;
		Summary.Foreground = warn ? Fx.Warn : Fx.Text;
		Actions.Visibility = canChange ? Visibility.Visible : Visibility.Collapsed;
		// the tick rate and the client simulation are the host's game rules: a party member's game runs the host's (shown
		// in its summary)
		TickRow.Visibility = canChange ? Visibility.Visible : Visibility.Collapsed;
		if (shot != _shot || shotCaption != _shotCaption)
		{
			_shot = shot;
			_shotCaption = shotCaption;
			ShotHost.Content = shot == null ? null : SaveFiles.Thumb(shot, 112, shotCaption);
			AutomationProperties.SetName(ShotHost, shotCaption ?? "");
		}
		ShotHost.Visibility = shot != null ? Visibility.Visible : Visibility.Collapsed;
		GameIcon.Visibility = shot != null ? Visibility.Collapsed : Visibility.Visible;
	}

	/// <summary>A save's players under the line, each colony's in its colour (nothing for a new game or an unknown save).</summary>
	public void ShowTeams(SaveTeams teams)
	{
		SaveFiles.TeamRuns(TeamsLine.Inlines, teams, Fx.Sub);
		TeamsLine.Visibility = TeamsLine.Inlines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
		TeamsLine.ToolTip = TeamsLine.Inlines.Count > 0 ? "Players in this save: " + string.Join(", ", teams.Names) : null;
	}

	private ImageSource _shot;

	private string _shotCaption;

	/// <summary>The host's tick rate on the slider.</summary>
	public void ShowTickRate(int rate)
	{
		_settingTick = true;
		try
		{
			TickSlider.Value = rate;
		}
		finally
		{
			_settingTick = false;
		}
		TickText.Text = TickLabel(rate);
	}

	private static string TickLabel(int rate)
	{
		return rate + " ticks/s" + (rate == Config.DefaultTickRate ? " (game's own)" : "");
	}

	/// <summary>The host's client simulation on the switch.</summary>
	public void ShowClientSim(bool on)
	{
		_settingSim = true;
		try
		{
			(on ? SimOn : SimOff).IsChecked = true;
		}
		finally
		{
			_settingSim = false;
		}
		SimText.Text = SimLabel(on);
	}

	private static string SimLabel(bool on)
	{
		return on ? "Units drawn at your frame rate, moving at the click" : "Units drawn on the ticks, moving when the order runs";
	}

	private void Sim_Checked(object sender, RoutedEventArgs e)
	{
		bool on = sender == SimOn;
		SimText.Text = SimLabel(on);
		if (!_settingSim)
		{
			ClientSimChanged?.Invoke(on);
		}
	}

	private void TickSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		// also raised while the XAML is read, before the label exists
		if (TickText == null)
		{
			return;
		}
		int rate = (int)Math.Round(e.NewValue);
		TickText.Text = TickLabel(rate);
		if (!_settingTick)
		{
			TickRateChanged?.Invoke(rate);
		}
	}

	private void New_Click(object sender, RoutedEventArgs e) => NewGame?.Invoke(this, e);

	private void Custom_Click(object sender, RoutedEventArgs e) => CustomGame?.Invoke(this, e);

	private void Load_Click(object sender, RoutedEventArgs e) => LoadSave?.Invoke(this, e);
}
