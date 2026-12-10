using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TABMP.Launcher.Ui;

/// <summary>
/// The host's save picker (in the launcher window): the saves newest first; picking one raises <see cref="Picked"/>,
/// deleting the selected ones (Delete, or the Del key) <see cref="DeleteRequested"/>.
/// </summary>
internal partial class SavePicker : UserControl
{
	/// <summary>A save was chosen (its name, without ".zxsav").</summary>
	public event Action<string> Picked;

	public event Action Cancelled;

	/// <summary>The selected saves are to be deleted (their names).</summary>
	public event Action<List<string>> DeleteRequested;

	public SavePicker()
	{
		InitializeComponent();
	}

	/// <summary>Lists the saves in <paramref name="dir"/>, <paramref name="current"/> selected, each with the picture of
	/// <paramref name="me"/>'s (the host's) base if it has pictures.</summary>
	public void Fill(string dir, string current, string me)
	{
		List.Items.Clear();
		LoadBtn.IsEnabled = false;
		DeleteBtn.IsEnabled = false;
		try
		{
			if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
			{
				SetNote("No save folder yet (" + dir + ") - the game makes it with your first save.", true);
				return;
			}
			List<SaveFile> saves = SaveFiles.List(dir);
			SetNote(saves.Count == 0 ? "No saves in " + dir : $"{saves.Count} saves in {dir}", false);
			foreach (SaveFile s in saves)
			{
				ListBoxItem item = SaveFiles.Row(s, this, me ?? "");
				List.Items.Add(item);
				if (string.Equals(s.Name, current, StringComparison.OrdinalIgnoreCase))
				{
					item.IsSelected = true;
				}
			}
			if (List.SelectedItem is ListBoxItem sel)
			{
				List.ScrollIntoView(sel);
			}
		}
		catch (Exception ex)
		{
			SetNote("Couldn't read the saves: " + ex.Message, true);
		}
	}

	public void FocusList()
	{
		(List.SelectedItem as ListBoxItem ?? (List.Items.Count > 0 ? List.Items[0] as ListBoxItem : null))?.Focus();
	}

	private void SetNote(string text, bool warn)
	{
		Note.Text = text;
		Note.ToolTip = text;
		Note.Foreground = warn ? Fx.Warn : Fx.Sub;
	}

	private List<string> Selected() => List.SelectedItems.OfType<ListBoxItem>().Select(i => (string)i.Tag).ToList();

	private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		int n = List.SelectedItems.Count;
		LoadBtn.IsEnabled = n == 1;
		DeleteBtn.IsEnabled = n > 0;
		DeleteText.Text = n > 1 ? "Delete " + n + " saves" : "Delete";
	}

	private void Delete_Click(object sender, RoutedEventArgs e)
	{
		List<string> names = Selected();
		if (names.Count > 0)
		{
			DeleteRequested?.Invoke(names);
		}
	}

	private void List_KeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.Delete)
		{
			e.Handled = true;
			Delete_Click(sender, e);
		}
	}

	private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
	{
		if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(List, d) is ListBoxItem)
		{
			Load_Click(sender, e);
		}
	}

	private void Load_Click(object sender, RoutedEventArgs e)
	{
		if (List.SelectedItems.Count == 1 && List.SelectedItem is ListBoxItem item)
		{
			Picked?.Invoke((string)item.Tag);
		}
	}

	private void Cancel_Click(object sender, RoutedEventArgs e) => Cancelled?.Invoke();
}
