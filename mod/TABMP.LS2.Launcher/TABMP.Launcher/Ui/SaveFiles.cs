using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using System.Windows.Media;

namespace TABMP.Launcher.Ui;

/// <summary>A save in the game's save folder.</summary>
internal sealed class SaveFile
{
	/// <summary>The file name without ".zxsav" (what the host loads).</summary>
	public string Name;

	/// <summary>The .zxsav's full path.</summary>
	public string Path;

	public DateTime Time;

	/// <summary>One of the game's auto-saves ("&lt;game&gt; (autosave 1|2)").</summary>
	public bool AutoSave;

	/// <summary>A multi-colony save: who played its seats (its .tabmp's seat names); null if not known.</summary>
	public string[] Players;

	public string PlayersText => Players == null ? "" : string.Join(", ", Players);
}

/// <summary>A picture of one seat's base, kept with a save (TABMP.MP.SaveShots).</summary>
internal sealed class SaveShot
{
	/// <summary>The seat in the save; -1: a single colony every player shares.</summary>
	public int Seat;

	/// <summary>Who played that seat ("" if not known).</summary>
	public string Name;

	public byte[] Jpeg;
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

	/// <summary>The pictures' file beside a save (TABMP.MP.SaveShots: "SHOT", version 1, then seat, name and JPEG per picture).</summary>
	public const string ShotsExtension = ".tabmp-shots";

	private const int ShotsMagic = 0x544F4853;

	private static readonly Dictionary<string, (DateTime time, List<SaveShot> shots)> ShotCache = new Dictionary<string, (DateTime, List<SaveShot>)>(StringComparer.OrdinalIgnoreCase);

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
		return new SaveFile { Name = name, Path = f.FullName, Time = f.LastWriteTime, AutoSave = AutoName.IsMatch(name), Players = Players(f) };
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

	/// <summary>The pictures of a save's bases (written with it), or null.</summary>
	public static List<SaveShot> Shots(SaveFile save)
	{
		try
		{
			FileInfo zx = new FileInfo(save.Path);
			FileInfo side = new FileInfo(System.IO.Path.ChangeExtension(save.Path, ShotsExtension));
			if (!side.Exists || !zx.Exists || (side.LastWriteTimeUtc - zx.LastWriteTimeUtc).Duration() > SidecarSlack)
			{
				return null;
			}
			if (ShotCache.TryGetValue(side.FullName, out var hit) && hit.time == side.LastWriteTimeUtc)
			{
				return hit.shots;
			}
			List<SaveShot> shots = new List<SaveShot>();
			using (BinaryReader r = new BinaryReader(File.OpenRead(side.FullName), Encoding.UTF8))
			{
				if (r.ReadInt32() == ShotsMagic && r.ReadInt32() == 1)
				{
					int n = r.ReadInt32();
					for (int i = 0; i < n && i < 64; i++)
					{
						SaveShot s = new SaveShot { Seat = r.ReadInt32(), Name = r.ReadString() };
						int len = r.ReadInt32();
						if (len <= 0 || len > 4 << 20)
						{
							break;
						}
						s.Jpeg = r.ReadBytes(len);
						shots.Add(s);
					}
				}
			}
			List<SaveShot> result = shots.Count > 0 ? shots : null;
			ShotCache[side.FullName] = (side.LastWriteTimeUtc, result);
			return result;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>A player name as the game has it (TABMP.MP.ColonySaves.Norm, after the launcher's cleaning).</summary>
	public static string NormName(string name)
	{
		string t = new string((name ?? "").Where(ch => ch != '|' && ch != '=' && !char.IsControl(ch)).ToArray()).Trim();
		return t.Length <= 24 ? t : t.Substring(0, 24);
	}

	/// <summary>
	/// The picture of <paramref name="party"/>[<paramref name="me"/>]'s base, the players in seat order (the host
	/// first). As the game seats a loaded save (TABMP.MP.ColonySaves.Decide): a player gets the colony saved under their
	/// name; the others, in order, the colony of their own seat number if nobody here had it, else the first one nobody
	/// here had. <paramref name="byName"/>: found by the name (the others' seat numbers are only the launcher's guess).
	/// </summary>
	public static SaveShot ShotFor(List<SaveShot> shots, IList<string> party, int me, out bool byName)
	{
		byName = false;
		if (shots == null || shots.Count == 0 || me < 0 || me >= party.Count)
		{
			return null;
		}
		SaveShot shared = shots.FirstOrDefault(s => s.Seat < 0);
		if (shared != null)
		{
			return shared;
		}
		int n = shots.Max(s => s.Seat) + 1;
		string[] saved = new string[n];
		foreach (SaveShot s in shots)
		{
			saved[s.Seat] = NormName(s.Name);
		}
		int[] taken = Enumerable.Repeat(-1, n).ToArray();
		List<int> unmatched = new List<int>();
		for (int p = 0; p < party.Count; p++)
		{
			string name = NormName(party[p]);
			int seat = -1;
			for (int k = 0; k < n && name.Length > 0; k++)
			{
				if (taken[k] < 0 && string.Equals(saved[k], name, StringComparison.OrdinalIgnoreCase))
				{
					seat = k;
					break;
				}
			}
			if (seat >= 0)
			{
				taken[seat] = p;
			}
			else
			{
				unmatched.Add(p);
			}
		}
		foreach (int p in unmatched)
		{
			int seat = p < n && taken[p] < 0 ? p : Array.IndexOf(taken, -1);
			if (seat >= 0)
			{
				taken[seat] = p;
			}
		}
		int mine = Array.IndexOf(taken, me);
		byName = mine >= 0 && !unmatched.Contains(me);
		return mine < 0 ? null : shots.FirstOrDefault(s => s.Seat == mine);
	}

	/// <summary>The host's own base in a save: the seat with the host's name, else seat 0 (or the shared colony).</summary>
	public static SaveShot OwnShot(List<SaveShot> shots, string me)
	{
		if (shots == null || shots.Count == 0)
		{
			return null;
		}
		string name = NormName(me);
		return shots.FirstOrDefault(s => s.Seat < 0)
			?? (name.Length > 0 ? shots.FirstOrDefault(s => string.Equals(NormName(s.Name), name, StringComparison.OrdinalIgnoreCase)) : null)
			?? shots.FirstOrDefault(s => s.Seat == 0)
			?? shots[0];
	}

	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], BitmapSource> Pictures = new System.Runtime.CompilerServices.ConditionalWeakTable<byte[], BitmapSource>();

	/// <summary>A JPEG as a frozen image (decoded once per array); null if it can't be read.</summary>
	public static BitmapSource Picture(byte[] jpeg)
	{
		if (jpeg == null || jpeg.Length == 0)
		{
			return null;
		}
		if (Pictures.TryGetValue(jpeg, out BitmapSource hit))
		{
			return hit;
		}
		try
		{
			BitmapImage bi = new BitmapImage();
			bi.BeginInit();
			bi.CacheOption = BitmapCacheOption.OnLoad;
			bi.StreamSource = new MemoryStream(jpeg);
			bi.EndInit();
			bi.Freeze();
			Pictures.Add(jpeg, bi);
			return bi;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>A JPEG of at most <paramref name="max"/> bytes (lower quality, then smaller); null if it can't be made.</summary>
	public static byte[] Shrink(byte[] jpeg, int max)
	{
		if (jpeg == null || jpeg.Length <= max)
		{
			return jpeg;
		}
		BitmapSource src = Picture(jpeg);
		if (src == null)
		{
			return null;
		}
		foreach (double scale in new[] { 1.0, 0.8, 0.6 })
		{
			BitmapSource img = scale == 1.0 ? src : new TransformedBitmap(src, new ScaleTransform(scale, scale));
			foreach (int q in new[] { 70, 58, 46, 36 })
			{
				JpegBitmapEncoder enc = new JpegBitmapEncoder { QualityLevel = q };
				enc.Frames.Add(BitmapFrame.Create(img));
				using MemoryStream ms = new MemoryStream();
				enc.Save(ms);
				if (ms.Length <= max)
				{
					return ms.ToArray();
				}
			}
		}
		return null;
	}

	/// <summary>A picture with rounded corners, a larger copy in its tooltip.</summary>
	public static FrameworkElement Thumb(ImageSource img, double width, string tip)
	{
		StackPanel big = new StackPanel();
		big.Children.Add(new Image { Source = img, Width = 320, Height = 180, Stretch = Stretch.UniformToFill });
		if (!string.IsNullOrEmpty(tip))
		{
			big.Children.Add(new TextBlock { Text = tip, Margin = new Thickness(0, 6, 0, 0) });
		}
		return new Border
		{
			Width = width,
			Height = Math.Round(width * 9 / 16),
			CornerRadius = new CornerRadius(4),
			BorderThickness = new Thickness(1),
			BorderBrush = Fx.Brush(0x40FFFFFF),
			Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill },
			ToolTip = big,
			VerticalAlignment = VerticalAlignment.Center
		};
	}

	/// <summary>What a picture shows, for the host (<see cref="OwnShot"/>).</summary>
	public static string ShotCaption(SaveShot shot, string me)
	{
		if (shot == null)
		{
			return null;
		}
		if (shot.Seat < 0)
		{
			return "Your colony when this was saved";
		}
		return string.Equals(NormName(shot.Name), NormName(me), StringComparison.OrdinalIgnoreCase)
			? "Your base when this was saved"
			: "Player " + (shot.Seat + 1) + "'s base" + (string.IsNullOrEmpty(shot.Name) ? "" : " (" + shot.Name + ")") + " when this was saved";
	}

	/// <summary>
	/// A save's row in a list: its name (auto-saves marked), the players of a multi-colony save, and its date; with
	/// <paramref name="me"/> (the host's player name) the picture of the host's own base, if the save has pictures.
	/// </summary>
	public static ListBoxItem Row(SaveFile s, FrameworkElement res, string me = null)
	{
		FontFamily icons = (FontFamily)res.FindResource("IconFont");
		Grid row = new Grid();
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		SaveShot shot = me != null ? OwnShot(Shots(s), me) : null;
		ImageSource img = Picture(shot?.Jpeg);
		if (img != null)
		{
			FrameworkElement thumb = Thumb(img, 96, ShotCaption(shot, me));
			thumb.Margin = new Thickness(0, 0, 12, 0);
			row.Children.Add(thumb);
		}
		else
		{
			row.Children.Add(new TextBlock { Text = s.AutoSave ? "\uE823" : "\uE74E", FontFamily = icons, Foreground = Fx.Accent, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 12, 0) });
		}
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
