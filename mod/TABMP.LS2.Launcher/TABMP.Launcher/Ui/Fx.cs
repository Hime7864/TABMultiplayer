using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using TABMP.Launcher.Steam;

namespace TABMP.Launcher.Ui;

/// <summary>The launcher's WPF styles (Styles.xaml), merged into the application's resources once.</summary>
internal partial class Styles : ResourceDictionary
{
	public Styles()
	{
		InitializeComponent();
	}
}

/// <summary>Attached properties the templates in Styles.xaml read: corner radius, an icon glyph, and an invalid-input flag.</summary>
internal static class Fx
{
	public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached("Radius", typeof(CornerRadius), typeof(Fx), new FrameworkPropertyMetadata(new CornerRadius(8)));

	public static CornerRadius GetRadius(DependencyObject o) => (CornerRadius)o.GetValue(RadiusProperty);

	public static void SetRadius(DependencyObject o, CornerRadius v) => o.SetValue(RadiusProperty, v);

	public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached("Icon", typeof(string), typeof(Fx), new FrameworkPropertyMetadata(""));

	public static string GetIcon(DependencyObject o) => (string)o.GetValue(IconProperty);

	public static void SetIcon(DependencyObject o, string v) => o.SetValue(IconProperty, v);

	public static readonly DependencyProperty InvalidProperty = DependencyProperty.RegisterAttached("Invalid", typeof(bool), typeof(Fx), new FrameworkPropertyMetadata(false));

	public static bool GetInvalid(DependencyObject o) => (bool)o.GetValue(InvalidProperty);

	public static void SetInvalid(DependencyObject o, bool v) => o.SetValue(InvalidProperty, v);

	public static readonly IEasingFunction EaseOut = Frozen(new CubicEase { EasingMode = EasingMode.EaseOut });

	private static IEasingFunction Frozen(CubicEase e)
	{
		e.Freeze();
		return e;
	}

	/// <summary>Fades and slides an element in (page transitions, cards that appear).</summary>
	public static void Enter(UIElement e, double dx = 0, double dy = 14, int ms = 280)
	{
		TranslateTransform t = new TranslateTransform(dx, dy);
		e.RenderTransform = t;
		Duration d = TimeSpan.FromMilliseconds(ms);
		e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, d) { EasingFunction = EaseOut });
		t.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dx, 0, d) { EasingFunction = EaseOut });
		t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dy, 0, d) { EasingFunction = EaseOut });
	}

	/// <summary>Shows or hides an element with a short fade (and a small slide when it appears).</summary>
	public static void Show(UIElement e, bool show)
	{
		if (show)
		{
			if (e.Visibility != Visibility.Visible)
			{
				e.Visibility = Visibility.Visible;
				Enter(e, 0, -6, 220);
			}
			return;
		}
		e.BeginAnimation(UIElement.OpacityProperty, null);
		e.Visibility = Visibility.Collapsed;
	}

	public static SolidColorBrush Brush(uint argb)
	{
		SolidColorBrush b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
		b.Freeze();
		return b;
	}

	public static readonly SolidColorBrush Text = Brush(0xFFF2EBD3);
	public static readonly SolidColorBrush Sub = Brush(0xFFBDB491);
	public static readonly SolidColorBrush Accent = Brush(0xFFE8C060);
	public static readonly SolidColorBrush Good = Brush(0xFFA6D35E);
	public static readonly SolidColorBrush Bad = Brush(0xFFEC6450);
	public static readonly SolidColorBrush Warn = Brush(0xFFF0A040);
	public static readonly SolidColorBrush Online = Brush(0xFF5AA9FF);
	public static readonly SolidColorBrush Offline = Brush(0xFF6E6A58);

	/// <summary>Teams by colour: the players' colours (TABMP.Pings.Colors, by colour index) and their names.</summary>
	public static readonly SolidColorBrush[] PlayerColors = Array.ConvertAll(Pings.Colors, c => Brush(0xFF000000u | (uint)c.R << 16 | (uint)c.G << 8 | c.B));

	public static string ColorName(int color) => color >= 0 && color < Pings.ColorNames.Length ? char.ToUpperInvariant(Pings.ColorNames[color][0]) + Pings.ColorNames[color].Substring(1) : "Automatic";
}

/// <summary>true: Collapsed, false: Visible.</summary>
internal sealed class InverseBoolVisibility : IValueConverter
{
	public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? Visibility.Collapsed : Visibility.Visible;

	public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Base for the small view models (party members, friends).</summary>
public abstract class Notifier : INotifyPropertyChanged
{
	public event PropertyChangedEventHandler PropertyChanged;

	protected void Set<T>(ref T field, T value, [CallerMemberName] string name = null)
	{
		if (!EqualityComparer<T>.Default.Equals(field, value))
		{
			field = value;
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
		}
	}

	protected void Raise(params string[] names)
	{
		foreach (string n in names)
		{
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
		}
	}
}

/// <summary>Steam avatars as WPF images, cached until Steam reports a newer one.</summary>
internal static class Avatars
{
	private static readonly Dictionary<ulong, ImageSource> _cache = new Dictionary<ulong, ImageSource>();

	public static ImageSource Get(ulong id)
	{
		if (id == 0 || !SteamService.Available)
		{
			return null;
		}
		if (_cache.TryGetValue(id, out ImageSource img))
		{
			return img;
		}
		AvatarImage a = SteamService.Avatar(id);
		if (a == null || a.Bgra == null || a.Width <= 0 || a.Height <= 0 || a.Bgra.Length < a.Width * a.Height * 4)
		{
			return null;
		}
		BitmapSource bs = BitmapSource.Create(a.Width, a.Height, 96, 96, PixelFormats.Bgra32, null, a.Bgra, a.Width * 4);
		bs.Freeze();
		_cache[id] = bs;
		return bs;
	}

	public static void Invalidate(ulong id) => _cache.Remove(id);

	/// <summary>The first letter of a name, for the avatar placeholder.</summary>
	public static string Initial(string name)
	{
		name = (name ?? "").Trim();
		return name.Length == 0 ? "?" : char.ToUpperInvariant(name[0]).ToString();
	}
}

/// <summary>A WPF window as the owner of WinForms dialogs (the folder picker, the classic launcher).</summary>
internal sealed class Win32Owner : System.Windows.Forms.IWin32Window
{
	public Win32Owner(Window w)
	{
		Handle = new WindowInteropHelper(w).Handle;
	}

	public IntPtr Handle { get; }
}
