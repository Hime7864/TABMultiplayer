using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace TABMP.Launcher.Ui;

/// <summary>
/// "The game" box on the Play page (the Steam party and the direct host panel): the host's game in one line with
/// New game / Load save, or, for a party member, the game the host published, read-only.
/// </summary>
internal partial class GameBox : UserControl
{
	/// <summary>New game: set up a new survival map.</summary>
	public event RoutedEventHandler NewGame;

	/// <summary>Load save: pick a save to continue.</summary>
	public event RoutedEventHandler LoadSave;

	public GameBox()
	{
		InitializeComponent();
	}

	/// <summary>
	/// Shows the game; <paramref name="canChange"/> offers New game / Load save (the host). <paramref name="shot"/>: a
	/// picture of the player's own base in the save (null: the icon), <paramref name="shotCaption"/> what it shows.
	/// </summary>
	public void Show(string caption, string text, bool warn, bool canChange, ImageSource shot = null, string shotCaption = null)
	{
		CaptionText.Text = caption;
		Summary.Text = text;
		Summary.ToolTip = text;
		Summary.Foreground = warn ? Fx.Warn : Fx.Text;
		Actions.Visibility = canChange ? Visibility.Visible : Visibility.Collapsed;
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

	private void New_Click(object sender, RoutedEventArgs e) => NewGame?.Invoke(this, e);

	private void Load_Click(object sender, RoutedEventArgs e) => LoadSave?.Invoke(this, e);
}
