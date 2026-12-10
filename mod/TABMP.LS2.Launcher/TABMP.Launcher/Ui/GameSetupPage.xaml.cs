using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SD = System.Drawing;

namespace TABMP.Launcher.Ui;

/// <summary>
/// The Game setup page (<see cref="MainForm"/>'s BuildGameSetup, ported): what the host starts - a new survival map
/// (theme, duration, population, name, seed, size, zombies, multi-colony) or a save - and the list of maps played
/// (<see cref="SeedBook"/>). The game starts it by itself: there is no choosing in the game's menu.
/// </summary>
internal partial class GameSetupPage : UserControl, IPage
{
	private readonly LauncherWindow _w;

	private UiContext Ctx => _w.Ctx;

	private LauncherSettings S => _w.Ctx.S;

	/// <summary>True while the page is being filled (its change handlers do nothing).</summary>
	private bool _loading;

	private List<SeedEntry> _seeds = new List<SeedEntry>();

	private SeedEntry _seedSel;

	/// <summary>The tile colours of the map themes (by theme type), like the game's own map art.</summary>
	private static readonly Dictionary<int, (uint a, uint b, string glyph)> ThemeLook = new Dictionary<int, (uint, uint, string)>
	{
		[5] = (0xFF3A6B35, 0xFF13240F, "\uE8D7"),
		[1] = (0xFF5A4870, 0xFF1D1626, "\uE706"),
		[2] = (0xFF7C8A35, 0xFF283010, "\uE706"),
		[3] = (0xFF5A8DB5, 0xFF16283A, "\uE9CA"),
		[4] = (0xFFB0702E, 0xFF3A1F0B, "\uE706"),
		[6] = (0xFF8DB52E, 0xFF22320A, "\uE9CA")
	};

	/// <summary>The map theme pictures (<see cref="TABMP.MP.HudArt.ThemeImage"/>) by theme and size; null when the game's art can't be read.</summary>
	private readonly Dictionary<(int theme, int w, int h), BitmapSource> _themeArt = new Dictionary<(int, int, int), BitmapSource>();

	/// <summary>The preview picture shown (its file and time), so a settings change that keeps the map doesn't read it again.</summary>
	private (string path, DateTime time, BitmapSource img) _shown;

	/// <summary>The running "Preview map" run (one at a time), and whether it was cancelled.</summary>
	private Process _preview;

	private bool _previewCancelled;

	public GameSetupPage(LauncherWindow w)
	{
		_w = w;
		InitializeComponent();
		foreach (string n in SeedBook.DurationNames)
		{
			GDur.Items.Add(n);
		}
		foreach (string n in SeedBook.PopulationNames)
		{
			GPop.Items.Add(n);
		}
		GZSpread.Items.Add("Normal near colony, fewer far");
		GZSpread.Items.Add("Normal total, spread evenly");
		GZSpread.Items.Add("Normal density everywhere");
		GZTypes.Items.Add("Stretched with map size");
		GZTypes.Items.Add("Normal distances");
		GZExtras.Items.Add("More on larger maps");
		GZExtras.Items.Add("Normal numbers");
		foreach (string n in UiContext.BandNames)
		{
			GBand.Items.Add(n);
		}
		GSize.Minimum = SeedBook.MinMapScale * 4.0;
		GSize.Maximum = SeedBook.MaxMapScale * 4.0;
		Bind();
		Ctx.SetupChanged += RefreshPreview;
		// a click on the fitted map opens it large
		PreviewZoom.Clicked += OpenBigView;
		// another game folder: other art
		GameSkin.Changed += delegate
		{
			_themeArt.Clear();
			RefreshThemes();
			RefreshPreview();
			DrawSeeds();
		};
		// the preview run doesn't outlive the window
		_w.Closed += delegate
		{
			CancelPreview();
		};
	}

	public void Bind()
	{
		_loading = true;
		try
		{
			GName.Text = S.NewName;
			GDur.SelectedIndex = S.NewDur;
			GPop.SelectedIndex = S.NewPop;
			GSeed.Text = S.NewSeed;
			GRandom.IsChecked = S.SeedRandom;
			GSeed.IsEnabled = !S.SeedRandom;
			GSize.Value = Math.Max(GSize.Minimum, Math.Min(GSize.Maximum, Math.Round(S.MapScale * 4.0)));
			GZSpread.SelectedIndex = Math.Max(0, Math.Min(2, S.ZombieSpread));
			GZTypes.SelectedIndex = Math.Max(0, Math.Min(1, S.ZombieTypes));
			GZExtras.SelectedIndex = Math.Max(0, Math.Min(1, S.ZombieExtras));
			GMulti.IsChecked = S.MultiColony;
			int band = Array.IndexOf(UiContext.BandValues, S.BandDensity);
			GBand.SelectedIndex = band >= 0 ? band : 2;
			GEven.IsChecked = S.EvenStarts;
			GColExtras.IsChecked = S.ColonyExtras;
			(S.HostGame == "load" ? GLoad : GNew).IsChecked = true;
		}
		finally
		{
			_loading = false;
		}
		RefreshThemes();
		ShowHostGame(animate: false);
		MapSizeNote();
		LoadSeeds();
	}

	public void OnShown()
	{
		// The game may have written new themes or saves since.
		Ctx.LoadGameInfo();
		RefreshThemes();
		if (S.HostGame == "load")
		{
			RefreshSaves();
		}
		LoadSeeds();
		// the players (Play page) or the party may have changed: the colonies and so the map's size with them
		MapSizeNote();
		RefreshPreview();
	}

	private void Changed()
	{
		if (!_loading)
		{
			Ctx.RaiseSetupChanged();
		}
	}

	// ---------------------------------------------------------------- what to start

	private void HostGame_Checked(object sender, RoutedEventArgs e)
	{
		if (_loading)
		{
			return;
		}
		S.HostGame = GLoad.IsChecked == true ? "load" : "new";
		ShowHostGame(animate: true);
		Changed();
	}

	private void ShowHostGame(bool animate)
	{
		string what = S.HostGame;
		NewPanel.Visibility = what == "new" ? Visibility.Visible : Visibility.Collapsed;
		LoadPanel.Visibility = what == "load" ? Visibility.Visible : Visibility.Collapsed;
		PreviewCard.Visibility = NewPanel.Visibility;
		if (animate)
		{
			Fx.Enter(what == "load" ? LoadPanel : NewPanel, 0, 10, 240);
		}
		if (what == "load")
		{
			RefreshSaves();
		}
		ZombieOptionsEnabled();
		ColonyOptionsEnabled();
		MapSizeNote();
		RefreshPreview();
	}

	/// <summary>The theme tiles, from the game info (locked maps marked).</summary>
	private void RefreshThemes()
	{
		ThemeTiles.Children.Clear();
		List<(int type, string name, bool locked, int order, string description)> themes = Ctx.Info.Themes.OrderBy(t => t.order).ToList();
		if (!themes.Any(t => t.type == S.NewTheme) && themes.Count > 0)
		{
			S.NewTheme = themes[0].type;
		}
		foreach (var t in themes)
		{
			RadioButton tile = new RadioButton
			{
				Style = (Style)FindResource("MapTile"),
				GroupName = "theme",
				Height = 112,
				Tag = t.type,
				IsChecked = t.type == S.NewTheme,
				ToolTip = string.IsNullOrEmpty(t.description) ? t.name : t.description
			};
			AutomationProperties.SetName(tile, t.name);
			BitmapSource art = ThemeArt(t.type, 480, 224);
			if (art != null)
			{
				ImageBrush bg = new ImageBrush(art) { Stretch = Stretch.UniformToFill };
				RenderOptions.SetBitmapScalingMode(bg, BitmapScalingMode.HighQuality);
				bg.Freeze();
				tile.Background = bg;
				Grid content = new Grid();
				if (t.locked)
				{
					content.Children.Add(LockBadge());
				}
				content.Children.Add(new TextBlock
				{
					Text = t.name,
					FontWeight = FontWeights.SemiBold,
					FontSize = 14,
					Foreground = Brushes.White,
					TextTrimming = TextTrimming.CharacterEllipsis,
					VerticalAlignment = VerticalAlignment.Bottom,
					Effect = new System.Windows.Media.Effects.DropShadowEffect { ShadowDepth = 1, BlurRadius = 4, Opacity = 0.9 }
				});
				tile.Content = content;
			}
			else
			{
				// no game art: the theme's colours
				(uint a, uint b, string glyph) look = ThemeLook.TryGetValue(t.type, out var l) ? l : (0xFF4A4D55u, 0xFF1A1B20u, "\uE909");
				LinearGradientBrush bg = new LinearGradientBrush(Fx.Brush(look.a).Color, Fx.Brush(look.b).Color, 55);
				bg.Freeze();
				tile.Background = bg;
				StackPanel content = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
				content.Children.Add(t.locked ? LockBadge() : new TextBlock { Text = look.glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14, Foreground = Brushes.White, Opacity = 0.85 });
				content.Children.Add(new TextBlock { Text = t.name, FontWeight = FontWeights.SemiBold, FontSize = 13.5, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 26, 0, 0) });
				tile.Content = content;
			}
			if (t.locked)
			{
				tile.Opacity = 0.6;
			}
			tile.Checked += delegate
			{
				if (!_loading)
				{
					S.NewTheme = (int)tile.Tag;
					UpdateThemeNote();
					Changed();
				}
			};
			ThemeTiles.Children.Add(tile);
		}
		UpdateThemeNote();
	}

	/// <summary>The lock glyph and "Locked" at a locked theme's top left.</summary>
	private StackPanel LockBadge()
	{
		StackPanel top = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left };
		top.Children.Add(new TextBlock { Text = "\uE72E", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
		top.Children.Add(new TextBlock { Text = "Locked", Margin = new Thickness(6, 0, 0, 0), FontSize = 11.5, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
		return top;
	}

	/// <summary>A map theme's picture at <paramref name="w"/> x <paramref name="h"/> pixels (made once), or null without the game's art.</summary>
	private BitmapSource ThemeArt(int theme, int w, int h)
	{
		if (_themeArt.TryGetValue((theme, w, h), out BitmapSource s))
		{
			return s;
		}
		// the art is read from GameArt.GameDir, which GameSkin sets to the game folder (nothing to do if it already has)
		if (!string.IsNullOrEmpty(Ctx.GameDir) && Directory.Exists(Ctx.GameDir))
		{
			GameSkin.Apply(Ctx.GameDir);
		}
		try
		{
			using SD.Bitmap b = TABMP.MP.HudArt.ThemeImage(theme, w, h);
			s = b != null ? GameSkin.Source(b) : null;
		}
		catch (Exception ex)
		{
			LauncherLog.Warn("The map theme's picture couldn't be made: " + ex.Message);
			s = null;
		}
		_themeArt[(theme, w, h)] = s;
		return s;
	}

	/// <summary>A preview picture from its file (decoded <paramref name="width"/> pixels wide; 0 = as it is), or null if it can't be read.</summary>
	private static BitmapSource LoadPicture(string path, int width)
	{
		try
		{
			using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			BitmapImage b = new BitmapImage();
			b.BeginInit();
			b.CacheOption = BitmapCacheOption.OnLoad;
			if (width > 0)
			{
				b.DecodePixelWidth = width;
			}
			b.StreamSource = fs;
			b.EndInit();
			b.Freeze();
			return b;
		}
		catch
		{
			return null;
		}
	}

	// ---------------------------------------------------------------- the map preview

	/// <summary>True if the next game's seed isn't chosen yet (random, or none typed): the game picks one when it starts.</summary>
	private bool SeedUnchosen => S.SeedRandom || string.IsNullOrWhiteSpace(S.NewSeed);

	/// <summary>The width (cells) the host's new map gets with the players planned now.</summary>
	private int PlannedCells => SeedBook.CellsFor(S.MapScale, Ctx.PlannedColonies());

	/// <summary>Where the preview of the host's next new map is kept, or null when its seed isn't a chosen number.</summary>
	private string PreviewFile()
	{
		if (SeedUnchosen || !int.TryParse(S.NewSeed.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed))
		{
			return null;
		}
		return SeedBook.PreviewPath(Ctx.ModDir, S.NewTheme, seed, SeedBook.Durations[S.NewDur], SeedBook.Populations[S.NewPop], PlannedCells);
	}

	/// <summary>Shows the preview of the map the settings make, if it has been made; else the theme's picture dimmed and the button.</summary>
	private void RefreshPreview()
	{
		if (PreviewZoom == null || S.HostGame != "new")
		{
			return;
		}
		int cells = PlannedCells;
		string png = PreviewFile();
		PreviewTitle.Text = Ctx.ThemeLabel(S.NewTheme);
		PreviewInfo.Text = SeedBook.DurationText(SeedBook.Durations[S.NewDur]) + "  ·  " + SeedBook.PopulationNames[S.NewPop] + "  ·  " + cells + " x " + cells + " cells  ·  "
			+ (SeedUnchosen ? "random seed" : "seed " + S.NewSeed.Trim());
		BitmapSource img = null;
		if (png != null)
		{
			FileInfo f = new FileInfo(png);
			if (f.Exists)
			{
				if (!string.Equals(_shown.path, png, StringComparison.OrdinalIgnoreCase) || _shown.time != f.LastWriteTimeUtc || _shown.img == null)
				{
					_shown = (png, f.LastWriteTimeUtc, LoadPicture(png, 0));
				}
				img = _shown.img;
			}
		}
		bool busy = _preview != null;
		PreviewZoom.Source = img;
		PreviewMap.Visibility = img != null ? Visibility.Visible : Visibility.Collapsed;
		PreviewArt.Source = img == null ? ThemeArt(S.NewTheme, 860, 600) : null;
		if (BigView.Visibility == Visibility.Visible)
		{
			if (img == null)
			{
				CloseBigView();
			}
			else
			{
				ShowBigView();
			}
		}
		PreviewEmpty.Visibility = img == null && !busy ? Visibility.Visible : Visibility.Collapsed;
		PreviewBusy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
		bool badSeed = !SeedUnchosen && png == null;
		PreviewButton.IsEnabled = !badSeed && !ThemeLocked;
		PreviewEmptyText.Text = ThemeLocked ? "This map is still locked on your account: the game can't make it, so it can't be previewed."
			: badSeed ? "The seed isn't a whole number: type one, or tick Random seed."
			: SeedUnchosen ? "Random seed: previewing picks the seed now, so the map you see is the map you'll play."
			: "No preview of this map yet.";
	}

	/// <summary>The chosen theme is locked on the player's account (known once the game has run): the game won't make it.</summary>
	private bool ThemeLocked => Ctx.ThemesFromGame && Ctx.Info.Themes.FirstOrDefault(x => x.type == S.NewTheme).locked;

	/// <summary>
	/// Makes the preview of the host's next map: a hidden run of this exe makes it as hosting would and writes its
	/// picture (UiContext.MapPreviewArgs). An unchosen seed is picked first, so the map previewed is the map played.
	/// </summary>
	private async void Preview_Click(object sender, RoutedEventArgs e)
	{
		if (_preview != null)
		{
			return;
		}
		if (ThemeLocked)
		{
			_w.Toast("This map is still locked on your account - the game won't make it.", ToastKind.Warn);
			return;
		}
		if (SeedUnchosen)
		{
			int seed = new Random().Next(int.MinValue, int.MaxValue);
			GSeed.Text = seed.ToString(CultureInfo.InvariantCulture);
			GRandom.IsChecked = false;
			Ctx.SaveSettings();
			PreviewNote.Text = "Random seed is off now: seed " + seed + " is the map you preview and the map you'll play. Tick Random seed again for a map you haven't seen.";
			PreviewNote.Visibility = Visibility.Visible;
		}
		string png = PreviewFile();
		if (png == null)
		{
			_w.Toast("Type a whole number as the seed first.", ToastKind.Warn);
			return;
		}
		string args = Ctx.MapPreviewArgs(png);
		Process p;
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(png));
			LauncherLog.Info("Map preview: " + Ctx.Exe + " " + args);
			p = Process.Start(new ProcessStartInfo(Ctx.Exe, args) { UseShellExecute = false, WorkingDirectory = Ctx.ModDir });
		}
		catch (Exception ex)
		{
			_w.Toast("The map preview couldn't start: " + ex.Message, ToastKind.Error);
			return;
		}
		_preview = p;
		_previewCancelled = false;
		RefreshPreview();
		int code;
		try
		{
			await Task.Run(() => p.WaitForExit());
			code = p.ExitCode;
		}
		catch
		{
			code = -1;
		}
		finally
		{
			p.Dispose();
			_preview = null;
		}
		bool made = code == 0 && File.Exists(png);
		LauncherLog.Info("Map preview " + (made ? "made: " + png : "failed (exit code " + code + ")" + (_previewCancelled ? ", cancelled" : "")));
		if (!_previewCancelled)
		{
			if (made)
			{
				_w.Toast("The map preview is ready.", ToastKind.Good);
			}
			else
			{
				_w.Toast(code == 3 ? "This map can't be made: it's locked on your account." : "The map preview failed (exit code " + code + ") - the game's log is in the logs folder.", ToastKind.Error);
			}
		}
		RefreshPreview();
		DrawSeeds();
	}

	private void Enlarge_Click(object sender, RoutedEventArgs e) => OpenBigView();

	private void BigClose_Click(object sender, RoutedEventArgs e) => CloseBigView();

	/// <summary>Shows the map preview large over the page (the same picture, zoomed and panned on its own).</summary>
	private void OpenBigView()
	{
		if (PreviewZoom.Source == null)
		{
			return;
		}
		ShowBigView();
		BigZoom.Fit();
		BigView.Visibility = Visibility.Visible;
		Fx.Enter(BigView, 0, 10, 200);
		BigView.Focus();
	}

	/// <summary>The large view's picture, title and info line from the card's.</summary>
	private void ShowBigView()
	{
		BigZoom.Source = PreviewZoom.Source;
		BigTitle.Text = PreviewTitle.Text;
		BigInfo.Text = PreviewInfo.Text;
	}

	private void CloseBigView()
	{
		BigView.Visibility = Visibility.Collapsed;
		BigZoom.Source = null;
	}

	private void Page_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
	{
		if (e.Key == System.Windows.Input.Key.Escape && BigView.Visibility == Visibility.Visible)
		{
			CloseBigView();
			e.Handled = true;
		}
	}

	private void PreviewCancel_Click(object sender, RoutedEventArgs e) => CancelPreview();

	/// <summary>Stops the preview run, if one is running.</summary>
	private void CancelPreview()
	{
		Process p = _preview;
		if (p == null)
		{
			return;
		}
		_previewCancelled = true;
		try
		{
			p.Kill();
		}
		catch
		{
		}
	}

	/// <summary>The note under the themes: the map's description, or that it is locked.</summary>
	private void UpdateThemeNote()
	{
		if (!Ctx.ThemesFromGame)
		{
			ThemeNote.Text = "Which maps your account has unlocked shows here once the game has run (a locked map isn't started).";
			ThemeNote.Foreground = Fx.Sub;
			return;
		}
		var t = Ctx.Info.Themes.FirstOrDefault(x => x.type == S.NewTheme);
		ThemeNote.Text = t.locked ? "This map is still locked on your account (the game unlocks it with a high enough score factor) - the game won't start it." : t.description;
		ThemeNote.Foreground = t.locked ? Fx.Bad : Fx.Sub;
	}

	private void GName_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (!_loading)
		{
			S.NewName = new string(GName.Text.Where(ch => char.IsLetterOrDigit(ch) || ch == ' ').ToArray());
			Changed();
		}
	}

	private void GDur_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!_loading && GDur.SelectedIndex >= 0)
		{
			S.NewDur = GDur.SelectedIndex;
			Changed();
		}
	}

	private void GPop_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!_loading && GPop.SelectedIndex >= 0)
		{
			S.NewPop = GPop.SelectedIndex;
			Changed();
		}
	}

	private void GSeed_TextChanged(object sender, TextChangedEventArgs e)
	{
		string seed = GSeed.Text.Trim();
		Fx.SetInvalid(GSeed, seed != "" && !int.TryParse(seed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
		if (!_loading)
		{
			S.NewSeed = seed;
			Changed();
		}
	}

	private void GRandom_Changed(object sender, RoutedEventArgs e)
	{
		GSeed.IsEnabled = GRandom.IsChecked != true;
		if (!_loading)
		{
			S.SeedRandom = GRandom.IsChecked == true;
			Changed();
		}
	}

	// ---------------------------------------------------------------- size, zombies, colonies

	private void GSize_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (GSizeText == null)
		{
			return;
		}
		if (!_loading)
		{
			S.MapScale = GSize.Value / 4.0;
			Changed();
		}
		MapSizeNote();
		ZombieOptionsEnabled();
	}

	private void MapSizeNote()
	{
		if (GSizeText == null)
		{
			return;
		}
		int colonies = Ctx.PlannedColonies();
		GSizeText.Text = SeedBook.MapSizeText(S.MapScale, colonies) + (SeedBook.ColonyMapScale(S.MapScale, colonies) > 1.0 ? "" : "  -  normal");
	}

	/// <summary>The map size applies to a new map; the zombie options only matter above x1.</summary>
	private void ZombieOptionsEnabled()
	{
		if (GZSpread == null)
		{
			return;
		}
		GSize.IsEnabled = S.HostGame == "new";
		bool on = S.MapScale > 1.0 && S.HostGame == "new";
		GZSpread.IsEnabled = GZTypes.IsEnabled = GZExtras.IsEnabled = on;
		ZombieHint.Text = S.HostGame != "new" ? "The map size and zombie options apply to a new survival game." : on ? "These apply to this larger map." : "The zombie options apply to maps larger than x1.";
	}

	/// <summary>The colony options only matter with multi-colony on a new map.</summary>
	private void ColonyOptionsEnabled()
	{
		bool on = S.MultiColony && S.HostGame == "new";
		GMulti.IsEnabled = S.HostGame == "new";
		GBand.IsEnabled = GEven.IsEnabled = GColExtras.IsEnabled = on;
	}

	private void Zombie_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loading)
		{
			return;
		}
		S.ZombieSpread = Math.Max(0, GZSpread.SelectedIndex);
		S.ZombieTypes = Math.Max(0, GZTypes.SelectedIndex);
		S.ZombieExtras = Math.Max(0, GZExtras.SelectedIndex);
		Changed();
	}

	private void GMulti_Changed(object sender, RoutedEventArgs e)
	{
		if (!_loading)
		{
			S.MultiColony = GMulti.IsChecked == true;
			Changed();
		}
		ColonyOptionsEnabled();
		MapSizeNote();
	}

	private void GBand_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!_loading)
		{
			S.BandDensity = UiContext.BandValues[Math.Max(0, GBand.SelectedIndex)];
			Changed();
		}
	}

	private void Colony_Changed(object sender, RoutedEventArgs e)
	{
		if (!_loading)
		{
			S.EvenStarts = GEven.IsChecked == true;
			S.ColonyExtras = GColExtras.IsChecked == true;
			Changed();
		}
	}

	// ---------------------------------------------------------------- saves

	/// <summary>Lists the saves in the game's save folder (not the mod's own TABMP_ saves), newest first.</summary>
	private void RefreshSaves()
	{
		_loading = true;
		Saves.Items.Clear();
		try
		{
			string dir = Ctx.Info.SaveDir;
			if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
			{
				SavesNote.Text = "No save folder yet (" + dir + ") - the game makes it with your first save.";
				SavesNote.Foreground = Fx.Warn;
				return;
			}
			List<FileInfo> files = new DirectoryInfo(dir).GetFiles("*.zxsav").Where(f => !f.Name.StartsWith("TABMP_", StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => f.LastWriteTime).ToList();
			SavesNote.Text = files.Count == 0 ? "No saves in " + dir : $"{files.Count} saves in {dir}";
			SavesNote.Foreground = Fx.Sub;
			foreach (FileInfo f in files)
			{
				string name = Path.GetFileNameWithoutExtension(f.Name);
				Grid row = new Grid();
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
				row.Children.Add(new TextBlock { Text = "\uE74E", FontFamily = (FontFamily)FindResource("IconFont"), Foreground = Fx.Accent, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 12, 0) });
				TextBlock n = new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
				TextBlock d = new TextBlock { Text = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"), Foreground = Fx.Sub, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
				Grid.SetColumn(n, 1);
				Grid.SetColumn(d, 2);
				row.Children.Add(n);
				row.Children.Add(d);
				ListBoxItem item = new ListBoxItem { Content = row, Tag = name };
				Saves.Items.Add(item);
				if (string.Equals(name, S.HostSave, StringComparison.OrdinalIgnoreCase))
				{
					item.IsSelected = true;
				}
			}
		}
		catch (Exception ex)
		{
			SavesNote.Text = "Couldn't read the saves: " + ex.Message;
			SavesNote.Foreground = Fx.Warn;
		}
		finally
		{
			_loading = false;
		}
	}

	private void Saves_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!_loading && Saves.SelectedItem is ListBoxItem item)
		{
			S.HostSave = (string)item.Tag;
			Changed();
		}
	}

	private void RefreshSaves_Click(object sender, RoutedEventArgs e)
	{
		Ctx.LoadGameInfo();
		RefreshSaves();
	}

	// ---------------------------------------------------------------- the maps played

	/// <summary>Loads the map list (trimmed to its maximum) and shows it.</summary>
	private void LoadSeeds()
	{
		_seeds = SeedBook.Trim(SeedBook.Load(Ctx.ModDir));
		if (_seedSel != null)
		{
			_seedSel = _seeds.FirstOrDefault(x => x.SameMap(_seedSel));
		}
		DrawSeeds();
	}

	private void SaveSeeds()
	{
		SeedBook.Save(Ctx.ModDir, _seeds);
		LoadSeeds();
	}

	/// <summary>Shows the map list, favourites first then newest: each map with its theme, duration, population and seed; the star marks a favourite.</summary>
	private void DrawSeeds()
	{
		_loading = true;
		try
		{
			Seeds.Items.Clear();
			SeedsEmpty.Visibility = _seeds.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
			Seeds.Visibility = _seeds.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
			foreach (SeedEntry entry in _seeds.OrderByDescending(x => x.Favourite).ThenByDescending(x => x.When))
			{
				SeedEntry s = entry;
				Grid row = new Grid();
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
				row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
				Button star = new Button
				{
					Style = (Style)FindResource("IconButton"),
					Content = s.Favourite ? "\uE735" : "\uE734",
					Foreground = s.Favourite ? Fx.Accent : Fx.Sub,
					Background = Brushes.Transparent,
					BorderThickness = new Thickness(0),
					Width = 32,
					Height = 32,
					MinHeight = 0,
					Margin = new Thickness(-4, 0, 8, 0),
					ToolTip = s.Favourite ? "Favourite (stays in the list)" : "Mark as a favourite"
				};
				star.Click += delegate
				{
					s.Favourite = !s.Favourite;
					_seedSel = s;
					SaveSeeds();
				};
				// the map's picture if it has been made (played or previewed), else its theme's
				string png = SeedBook.PreviewPath(Ctx.ModDir, s.Theme, s.Seed, s.Duration, s.Population, s.Cells);
				BitmapSource pic = File.Exists(png) ? LoadPicture(png, 128) : null;
				Border thumb = new Border
				{
					Width = 64,
					Height = 64,
					Margin = new Thickness(0, 0, 12, 0),
					BorderThickness = new Thickness(1),
					BorderBrush = (Brush)FindResource("BrassDarkBrush"),
					Background = Brushes.Black,
					// the map whole (it's landscape, transparent around the land), the theme's picture filling the square
					Child = new Image { Source = pic ?? ThemeArt(s.Theme, 128, 128), Stretch = pic != null ? Stretch.Uniform : Stretch.UniformToFill, Opacity = pic != null ? 1.0 : 0.7 },
					ToolTip = pic != null ? "This map" : "No picture of this map yet (it's made when the map is played or previewed)"
				};
				RenderOptions.SetBitmapScalingMode(thumb, BitmapScalingMode.HighQuality);
				string theme = string.IsNullOrEmpty(s.ThemeName) ? Ctx.ThemeLabel(s.Theme) : s.ThemeName;
				StackPanel text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
				text.Children.Add(new TextBlock { Text = s.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
				text.Children.Add(new TextBlock
				{
					Text = $"{theme}  ·  {SeedBook.DurationText(s.Duration)}  ·  {SeedBook.PopulationText(s.Population)}"
						+ (s.Cells != SeedBook.VanillaCells ? "  ·  map x" + SeedBook.AreaOfCells(s.Cells).ToString("0.##", CultureInfo.InvariantCulture) : "") + $"  ·  seed {s.Seed}",
					Foreground = Fx.Sub,
					FontSize = 12.5,
					TextTrimming = TextTrimming.CharacterEllipsis,
					Margin = new Thickness(0, 2, 0, 0)
				});
				TextBlock when = new TextBlock { Text = s.When.ToString("yyyy-MM-dd HH:mm"), Foreground = Fx.Sub, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
				Grid.SetColumn(thumb, 1);
				Grid.SetColumn(text, 2);
				Grid.SetColumn(when, 3);
				row.Children.Add(star);
				row.Children.Add(thumb);
				row.Children.Add(text);
				row.Children.Add(when);
				ListBoxItem item = new ListBoxItem { Content = row, Tag = s, Padding = new Thickness(10, 6, 12, 6) };
				Seeds.Items.Add(item);
				if (_seedSel != null && _seedSel.SameMap(s))
				{
					item.IsSelected = true;
				}
			}
		}
		finally
		{
			_loading = false;
		}
	}

	private void Seeds_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!_loading)
		{
			_seedSel = (Seeds.SelectedItem as ListBoxItem)?.Tag as SeedEntry;
		}
	}

	private bool Selected()
	{
		if (_seedSel == null)
		{
			_w.Toast("Pick a map in the list first.", ToastKind.Warn);
			return false;
		}
		return true;
	}

	/// <summary>Sets up a new game with the selected map's theme, duration, population, size and seed.</summary>
	private void UseSeed_Click(object sender, RoutedEventArgs e)
	{
		if (!Selected())
		{
			return;
		}
		SeedEntry s = _seedSel;
		S.NewTheme = s.Theme;
		S.NewDur = SeedBook.DurationIndex(s.Duration);
		S.NewPop = SeedBook.PopulationIndex(s.Population);
		// 0.22.0: the chosen scale that makes this map's size with the players now (x players / 2 with 3 or 4 multi-colony players)
		S.MapScale = SeedBook.ScaleForCells(s.Cells, S.MultiColony ? S.ColonyCount(Ctx.PlannedPlayers()) : 1);
		S.NewSeed = s.Seed.ToString(CultureInfo.InvariantCulture);
		S.SeedRandom = false;
		S.HostGame = "new";
		Ctx.SaveSettings();
		Bind();
		Ctx.RaiseSetupChanged();
		_w.Toast("Your next game uses " + s.Title + ".", ToastKind.Good);
	}

	private void Favourite_Click(object sender, RoutedEventArgs e)
	{
		if (Selected())
		{
			_seedSel.Favourite = !_seedSel.Favourite;
			SaveSeeds();
		}
	}

	private async void Rename_Click(object sender, RoutedEventArgs e)
	{
		if (!Selected())
		{
			return;
		}
		SeedEntry s = _seedSel;
		string name = await _w.Prompt("Name this map", "A name for this map (leave it empty for the game's name):", s.Label);
		if (name != null)
		{
			s.Label = name.Trim();
			SaveSeeds();
		}
	}

	private void CopySeed_Click(object sender, RoutedEventArgs e)
	{
		if (!Selected())
		{
			return;
		}
		try
		{
			Clipboard.SetText(_seedSel.Seed.ToString(CultureInfo.InvariantCulture));
			_w.Toast("Seed " + _seedSel.Seed + " copied.", ToastKind.Good);
		}
		catch
		{
		}
	}

	private void RemoveSeed_Click(object sender, RoutedEventArgs e)
	{
		if (Selected())
		{
			_seeds.Remove(_seedSel);
			_seedSel = null;
			SaveSeeds();
		}
	}
}
