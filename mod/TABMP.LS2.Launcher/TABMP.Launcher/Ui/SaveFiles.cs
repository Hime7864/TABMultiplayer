using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TABMP.Launcher.Ui;

/// <summary>A save in the game's save folder.</summary>
internal sealed class SaveFile
{
	/// <summary>The file name without ".zxsav" (what the host loads).</summary>
	public string Name;

	public DateTime Time;

	/// <summary>One of the game's auto-saves ("&lt;game&gt; (autosave 1|2)").</summary>
	public bool AutoSave;

	/// <summary>A multi-colony save: who played its seats (its .tabmp's seat names); null if not known.</summary>
	public string[] Players;

	public string PlayersText => Players == null ? "" : string.Join(", ", Players);
}

/// <summary>The host's saves (not the mod's own TABMP_ saves), newest first, as the save picker and Game setup list them.</summary>
internal static class SaveFiles
{
	private static readonly Regex AutoName = new Regex(@"\(autosave \d+\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	/// <summary>The seats section's tag in a .tabmp (TABMP.MP.ColonySaves: the last section, "SEAT", the count, the names).</summary>
	private const int SeatsMagic = 0x54414553;

	/// <summary>A .tabmp written this long before or after its save belongs to another save of that name (a later single-colony game writes none).</summary>
	private static readonly TimeSpan SidecarSlack = TimeSpan.FromMinutes(10);

	private static readonly Dictionary<string, (DateTime time, string[] names)> SeatCache = new Dictionary<string, (DateTime, string[])>(StringComparer.OrdinalIgnoreCase);

	/// <summary>The saves in <paramref name="dir"/>, newest first (throws if the folder can't be read).</summary>
	public static List<SaveFile> List(string dir)
	{
		return new DirectoryInfo(dir).GetFiles("*.zxsav")
			.Where(f => !f.Name.StartsWith("TABMP_", StringComparison.OrdinalIgnoreCase))
			.OrderByDescending(f => f.LastWriteTime)
			.Select(Make)
			.ToList();
	}

	/// <summary>The save named <paramref name="name"/> in <paramref name="dir"/>; null if it isn't there.</summary>
	public static SaveFile Find(string dir, string name)
	{
		if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name))
		{
			return null;
		}
		try
		{
			FileInfo f = new FileInfo(Path.Combine(dir, name + ".zxsav"));
			return f.Exists ? Make(f) : null;
		}
		catch
		{
			return null;
		}
	}

	private static SaveFile Make(FileInfo f)
	{
		string name = Path.GetFileNameWithoutExtension(f.Name);
		return new SaveFile { Name = name, Time = f.LastWriteTime, AutoSave = AutoName.IsMatch(name), Players = Players(f) };
	}

	/// <summary>The players kept in a save's .tabmp (written with it), or null.</summary>
	private static string[] Players(FileInfo save)
	{
		try
		{
			FileInfo side = new FileInfo(Path.ChangeExtension(save.FullName, ".tabmp"));
			if (!side.Exists || (side.LastWriteTimeUtc - save.LastWriteTimeUtc).Duration() > SidecarSlack)
			{
				return null;
			}
			if (SeatCache.TryGetValue(side.FullName, out var hit) && hit.time == side.LastWriteTimeUtc)
			{
				return hit.names;
			}
			string[] names = SeatNames(File.ReadAllBytes(side.FullName));
			SeatCache[side.FullName] = (side.LastWriteTimeUtc, names);
			return names;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// The seat names at the end of a .tabmp (the last "SEAT" tag whose names end exactly at the end of the file);
	/// null in one saved before they were kept, or with no names.
	/// </summary>
	private static string[] SeatNames(byte[] b)
	{
		for (int i = b.Length - 8; i >= 0; i--)
		{
			if (BitConverter.ToInt32(b, i) != SeatsMagic)
			{
				continue;
			}
			try
			{
				using BinaryReader r = new BinaryReader(new MemoryStream(b, i + 4, b.Length - i - 4), Encoding.UTF8);
				int n = r.ReadInt32();
				if (n <= 0 || n > 255)
				{
					continue;
				}
				string[] names = new string[n];
				for (int k = 0; k < n; k++)
				{
					names[k] = r.ReadString().Trim();
				}
				if (r.BaseStream.Position != r.BaseStream.Length)
				{
					continue;
				}
				names = names.Where(x => x.Length > 0).ToArray();
				return names.Length > 0 ? names : null;
			}
			catch
			{
			}
		}
		return null;
	}

	/// <summary>A save's row in a list: its name (auto-saves marked), the players of a multi-colony save, and its date.</summary>
	public static ListBoxItem Row(SaveFile s, FrameworkElement res)
	{
		FontFamily icons = (FontFamily)res.FindResource("IconFont");
		Grid row = new Grid();
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		row.Children.Add(new TextBlock { Text = s.AutoSave ? "\uE823" : "\uE74E", FontFamily = icons, Foreground = Fx.Accent, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 12, 0) });
		StackPanel text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
		text.Children.Add(new TextBlock { Text = s.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
		if (s.Players != null)
		{
			text.Children.Add(new TextBlock { Text = s.PlayersText, Foreground = Fx.Sub, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) });
		}
		StackPanel right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
		if (s.AutoSave)
		{
			right.Children.Add(new Border
			{
				CornerRadius = new CornerRadius(3),
				Background = Fx.Brush(0x26E8C060),
				Padding = new Thickness(7, 1, 7, 2),
				Margin = new Thickness(0, 0, 12, 0),
				VerticalAlignment = VerticalAlignment.Center,
				Child = new TextBlock { Text = "Auto-save", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Fx.Accent }
			});
		}
		right.Children.Add(new TextBlock { Text = s.Time.ToString("yyyy-MM-dd HH:mm"), Foreground = Fx.Sub, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
		Grid.SetColumn(text, 1);
		Grid.SetColumn(right, 2);
		row.Children.Add(text);
		row.Children.Add(right);
		return new ListBoxItem { Content = row, Tag = s.Name, ToolTip = s.Players != null ? "Players: " + s.PlayersText : null };
	}
}
