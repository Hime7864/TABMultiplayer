using System.Windows;
using System.Windows.Controls;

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

	/// <summary>Shows the game; <paramref name="canChange"/> offers New game / Load save (the host).</summary>
	public void Show(string caption, string text, bool warn, bool canChange)
	{
		CaptionText.Text = caption;
		Summary.Text = text;
		Summary.ToolTip = text;
		Summary.Foreground = warn ? Fx.Warn : Fx.Text;
		Actions.Visibility = canChange ? Visibility.Visible : Visibility.Collapsed;
	}

	private void New_Click(object sender, RoutedEventArgs e) => NewGame?.Invoke(this, e);

	private void Load_Click(object sender, RoutedEventArgs e) => LoadSave?.Invoke(this, e);
}
