using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TABMP.Launcher.Ui;

/// <summary>
/// A picture that can be zoomed and panned: the mouse wheel zooms around the cursor (from the whole picture fitted
/// in up to 8x that, or two screen pixels per picture pixel if that's more), dragging pans (the picture can't leave
/// the view), a double-click fits it again; +, - and Fit buttons in the bottom right corner. Zoomed out it is drawn
/// smoothly, beyond one screen pixel per picture pixel with hard edges so the map's cells stay crisp.
/// </summary>
internal sealed class ZoomView : Grid
{
	private const double Step = 1.5;

	/// <summary>The drag distance (DIPs) beyond which a press is a pan and not a click.</summary>
	private const double DragSlop = 4;

	private readonly Canvas _host = new Canvas { ClipToBounds = true, Background = Brushes.Transparent };

	private readonly Image _img = new Image { Stretch = Stretch.Fill };

	private readonly MatrixTransform _tf = new MatrixTransform();

	private readonly StackPanel _tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 8, 8) };

	private readonly Button _in;

	private readonly Button _out;

	private readonly Button _fitButton;

	private BitmapSource _src;

	/// <summary>The scale (DIPs per picture pixel) and the picture's top left in the view.</summary>
	private double _scale = 1, _ox, _oy;

	/// <summary>True while the picture is fitted (it is fitted again when the view's size changes).</summary>
	private bool _fitted = true;

	private Point? _down;

	private Point _downOffset;

	private bool _dragged;

	/// <summary>The picture was clicked (no drag) while fitted.</summary>
	public event Action Clicked;

	public ZoomView()
	{
		ClipToBounds = true;
		_img.RenderTransform = _tf;
		_host.Children.Add(_img);
		Children.Add(_host);
		_in = Tool("\uE710", "Zoom in", delegate
		{
			ZoomAt(Centre, Step);
		});
		_out = Tool("\uE738", "Zoom out", delegate
		{
			ZoomAt(Centre, 1 / Step);
		});
		_fitButton = Tool("\uE9A6", "Fit", delegate
		{
			Fit();
		});
		_fitButton.ToolTip = "Show the whole map (or double-click it)";
		Children.Add(_tools);
		_tools.Visibility = Visibility.Collapsed;
		SizeChanged += delegate
		{
			if (_fitted)
			{
				Fit();
			}
			else
			{
				Clamp();
				Apply();
			}
		};
		// a picture set while the view was hidden or not laid out yet (no size) is fitted once it has one
		LayoutUpdated += delegate
		{
			if (_fitted && _src != null && ActualWidth > 0 && ActualHeight > 0 && Math.Abs(_scale - FitScale) > 1e-6)
			{
				Fit();
			}
		};
		_host.MouseWheel += Host_MouseWheel;
		_host.MouseLeftButtonDown += Host_MouseLeftButtonDown;
		_host.MouseMove += Host_MouseMove;
		_host.MouseLeftButtonUp += Host_MouseLeftButtonUp;
		_host.LostMouseCapture += delegate
		{
			_down = null;
		};
	}

	/// <summary>The picture (shown whole); null shows nothing.</summary>
	public BitmapSource Source
	{
		get => _src;
		set
		{
			if (ReferenceEquals(value, _src))
			{
				return;
			}
			_src = value;
			_img.Source = value;
			_img.Width = value?.PixelWidth ?? 0;
			_img.Height = value?.PixelHeight ?? 0;
			_tools.Visibility = value != null ? Visibility.Visible : Visibility.Collapsed;
			Fit();
		}
	}

	/// <summary>True while zoomed in beyond the fitted picture.</summary>
	public bool Zoomed => !_fitted;

	private Point Centre => new Point(ActualWidth / 2, ActualHeight / 2);

	/// <summary>Device pixels per DIP.</summary>
	private double Dpi => VisualTreeHelper.GetDpi(this).DpiScaleX;

	private double FitScale => _src == null || _src.PixelWidth == 0 || _src.PixelHeight == 0 ? 1 : Math.Min(ActualWidth / _src.PixelWidth, ActualHeight / _src.PixelHeight);

	private double MaxScale => Math.Max(8 * FitScale, 2 / Dpi);

	private Button Tool(string glyph, string name, RoutedEventHandler click)
	{
		Button b = new Button
		{
			Style = (Style)FindResource("IconButton"),
			Content = glyph,
			Width = 30,
			Height = 30,
			MinHeight = 0,
			FontSize = 12,
			Margin = new Thickness(4, 0, 0, 0),
			ToolTip = name,
			Focusable = false
		};
		AutomationProperties.SetName(b, name);
		b.Click += click;
		_tools.Children.Add(b);
		return b;
	}

	/// <summary>Shows the whole picture, centred.</summary>
	public void Fit()
	{
		_scale = FitScale;
		_fitted = true;
		Clamp();
		Apply();
	}

	/// <summary>Zooms by <paramref name="factor"/> keeping the picture's point under <paramref name="at"/> in place.</summary>
	private void ZoomAt(Point at, double factor)
	{
		if (_src == null || ActualWidth <= 0 || ActualHeight <= 0)
		{
			return;
		}
		double fit = FitScale;
		double s = Math.Max(fit, Math.Min(MaxScale, _scale * factor));
		_ox = at.X - (at.X - _ox) * s / _scale;
		_oy = at.Y - (at.Y - _oy) * s / _scale;
		_scale = s;
		_fitted = s <= fit * 1.0001;
		Clamp();
		Apply();
	}

	/// <summary>Keeps the picture in view: centred along a side it doesn't fill, else no gap at either edge.</summary>
	private void Clamp()
	{
		if (_src == null)
		{
			return;
		}
		_ox = Axis(_ox, _src.PixelWidth * _scale, ActualWidth);
		_oy = Axis(_oy, _src.PixelHeight * _scale, ActualHeight);

		static double Axis(double o, double size, double view)
		{
			return size <= view ? (view - size) / 2 : Math.Max(view - size, Math.Min(0, o));
		}
	}

	private void Apply()
	{
		_tf.Matrix = new Matrix(_scale, 0, 0, _scale, _ox, _oy);
		RenderOptions.SetBitmapScalingMode(_img, _scale * Dpi > 1.001 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
		_in.IsEnabled = _scale < MaxScale * 0.9999;
		_out.IsEnabled = _fitButton.IsEnabled = !_fitted;
		_host.Cursor = _fitted ? (Clicked != null ? Cursors.Hand : null) : Cursors.SizeAll;
	}

	private void Host_MouseWheel(object sender, MouseWheelEventArgs e)
	{
		if (_src == null)
		{
			return;
		}
		ZoomAt(e.GetPosition(_host), Math.Pow(1.2, e.Delta / 120.0));
		// the page under it doesn't scroll
		e.Handled = true;
	}

	private void Host_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
	{
		if (_src == null)
		{
			return;
		}
		e.Handled = true;
		if (e.ClickCount == 2)
		{
			_down = null;
			Fit();
			return;
		}
		_down = e.GetPosition(_host);
		_downOffset = new Point(_ox, _oy);
		_dragged = false;
		_host.CaptureMouse();
	}

	private void Host_MouseMove(object sender, MouseEventArgs e)
	{
		if (_down == null || !_host.IsMouseCaptured)
		{
			return;
		}
		Vector d = e.GetPosition(_host) - _down.Value;
		if (!_dragged && d.Length < DragSlop)
		{
			return;
		}
		_dragged = true;
		if (!_fitted)
		{
			_ox = _downOffset.X + d.X;
			_oy = _downOffset.Y + d.Y;
			Clamp();
			Apply();
		}
	}

	private void Host_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
	{
		if (_down == null)
		{
			return;
		}
		_down = null;
		_host.ReleaseMouseCapture();
		e.Handled = true;
		if (!_dragged && _fitted)
		{
			Clicked?.Invoke();
		}
	}
}
