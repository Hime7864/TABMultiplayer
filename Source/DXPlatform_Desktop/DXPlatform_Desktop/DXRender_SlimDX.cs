using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DXVision;
using SlimDX;
using SlimDX.Direct3D11;
using SlimDX.DXGI;
using Device = SlimDX.Direct3D11.Device;
using Resource = SlimDX.Direct3D11.Resource;
using ResultCode = SlimDX.DXGI.ResultCode;

namespace DXPlatform_Desktop;

public partial class DXRender_SlimDX : IDXRenderer
{
	public static int MaxTextureSamplers = 15;
	public const int MaxObjectBatch = 10000;

	private const Format SurfaceFormat = Format.B8G8R8A8_UNorm;
	private static readonly FeatureLevel[] Levels = { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
	private Control _control;
	private Factory _factory;
	private readonly Dictionary<string, (Adapter Adapter, Output Output)> _outputs =
		new Dictionary<string, (Adapter, Output)>(StringComparer.OrdinalIgnoreCase);
	private string _gpuNames;
	private Device _device;
	private DeviceContext _context;
	private SwapChain _swapChain;
	private Texture2D _backBuffer;
	private RenderTargetView _screenView;
	private Size _bufferSize;
	private IntPtr _outputHandle;
	private string _monitor;
	private bool _warp;
	private bool _exclusive;
	private DXScene _scene;
	private ImageTexture _target;
	private Rectangle _renderArea;
	private Rectangle _viewport;
	private Rectangle _clip;
	private Rectangle _appliedClip;
	private Size _maxTextureSize;
	private long _textureMemory;

	Size IDXRenderer.MaxTextureSize => _maxTextureSize;
	long IDXRenderer.AvailableTextureMemory => _textureMemory;
	bool IDXRenderer.Enabled => _screenView != null && _device.DeviceRemovedReason.IsSuccess;
	public Size SelectResolution(Size size) => size;

	internal static Screen MonitorAt(int index)
	{
		Screen[] screens = Screen.AllScreens;
		return (uint)index < screens.Length ? screens[index] : Screen.PrimaryScreen;
	}

	public string GetCurrentMonitorDeviceName() => GetMonitorDeviceName(DXScreenParameters.Current.NScreen);
	public string GetMonitorDeviceName(int index) => MonitorAt(index).DeviceName;
	public Size GetMonitorResolution(int index) => MonitorAt(index).Bounds.Size;
	public int GetNMonitors() => Screen.AllScreens.Length;

	// DXGI enumerates supported timings, but not the desktop's current refresh rate.
	[StructLayout(LayoutKind.Explicit, Size = 220)]
	private struct DisplaySettings
	{
		[FieldOffset(68)] public ushort Size;
		[FieldOffset(184)] public uint Frequency;
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool EnumDisplaySettings(string deviceName, int mode, ref DisplaySettings settings);

	internal static DXDisplayMode DesktopMode(Screen screen)
	{
		var settings = new DisplaySettings { Size = (ushort)Marshal.SizeOf<DisplaySettings>() };
		float frequency = EnumDisplaySettings(screen.DeviceName, -1, ref settings) && settings.Frequency > 1 ? settings.Frequency : 60;
		return new DXDisplayMode(screen.Bounds.Size, frequency) { Desktop = true };
	}

	DXDisplayMode IDXRenderer.GetScreenDisplayMode(int index) => DesktopMode(MonitorAt(index));

	private void EnumerateAdapters()
	{
		// Factory owns the adapter wrappers, which in turn own their output wrappers.
		// Keep a single set alive until the factory is released, including across resizes.
		string[] names = new string[_factory.GetAdapterCount()];
		for (int i = 0; i < names.Length; i++)
		{
			Adapter adapter = _factory.GetAdapter(i);
			names[i] = adapter.Description.Description;
			int outputs = adapter.GetOutputCount();
			for (int j = 0; j < outputs; j++)
			{
				Output output = adapter.GetOutput(j);
				_outputs[output.Description.Name] = (adapter, output);
			}
		}
		_gpuNames = string.Join(", ", names);
	}

	List<DXDisplayMode> IDXRenderer.GetDisplayModes(int index)
	{
		var modes = new List<DXDisplayMode>();
		Screen screen = MonitorAt(index);
		if (_outputs.TryGetValue(screen.DeviceName, out var display))
		{
			foreach (var mode in display.Output.GetDisplayModeList(SurfaceFormat, 0))
			{
				var rate = mode.RefreshRate;
				if (rate.Denominator != 0)
					modes.Add(new DXDisplayMode(new Size(mode.Width, mode.Height), (float)rate.Numerator / rate.Denominator));
			}
		}
		if (modes.Count == 0)
			modes.Add(DesktopMode(screen));
		return modes;
	}

	string IDXRenderer.GetGPUsInfo() => _gpuNames ?? "(Not available)";

	void IDXRenderer.InitRenderer(object control)
	{
		lock (DXGame.SyncDrawing)
		{
			if (control != null) _control = (Control)control;
			if (_control == null || _control.IsDisposed) return;
			if (_device != null) ReleaseDevice();
			try
			{
				CreateDevice();
				CreatePipeline();
				ConfigureScreen();
				DXLog.Write($"Direct3D 11: {_device.FeatureLevel}, {_monitor}, {_bufferSize}, WARP={_warp}");
			}
			catch
			{
				ReleaseDevice();
				throw;
			}
		}
	}

	private void CreateDevice()
	{
		if ((uint)DXScreenParameters.Current.NScreen >= GetNMonitors())
			DXScreenParameters.Current.NScreen = 0;
		_monitor = GetCurrentMonitorDeviceName();
		_factory = new Factory();
		EnumerateAdapters();
		_outputs.TryGetValue(_monitor, out var display);
		Adapter adapter = display.Adapter;
		_warp = false;
		try
		{
			_device = adapter == null
				? new Device(DriverType.Hardware, DeviceCreationFlags.BgraSupport, Levels)
				: new Device(adapter, DeviceCreationFlags.BgraSupport, Levels);
		}
		catch (SlimDXException ex) when (ex.ResultCode == ResultCode.Unsupported)
		{
			DXLog.Write("Hardware feature level 10.0 unavailable; using D3D11 WARP");
			_device = new Device(DriverType.Warp, DeviceCreationFlags.BgraSupport, Levels);
			_warp = true;
		}
		_context = _device.ImmediateContext;
		int max = _device.FeatureLevel == FeatureLevel.Level_11_0 ? 16384 : 8192;
		_maxTextureSize = new Size(max, max);
		long memory = !_warp && adapter != null ? adapter.Description.DedicatedVideoMemory : 0;
		_textureMemory = memory > 0 ? memory : DXScene.DefaultTotalTextureMemory;
		SelectTextureFormats();
	}

	internal void LeaveFullScreen()
	{
		if (_exclusive)
		{
			_exclusive = false;
			if (_device.DeviceRemovedReason.IsSuccess && _swapChain.IsFullScreen)
				_swapChain.SetFullScreenState(false, null);
		}
	}

	private void ConfigureScreen()
	{
		ReleaseScreen();
		DXScreenParameters_FullScreen full = DXScreenParameters_FullScreen.Current;
		_bufferSize = full?.Size ?? _control.ClientSize;
		_bufferSize = new Size(Math.Max(1, _bufferSize.Width), Math.Max(1, _bufferSize.Height));
		var mode = new ModeDescription(_bufferSize.Width, _bufferSize.Height, new Rational(0, 1), SurfaceFormat);
		var desc = new SwapChainDescription
		{
			ModeDescription = mode,
			SampleDescription = new SampleDescription(1, 0),
			Usage = Usage.RenderTargetOutput,
			// Preserve the last presented frame for CaptureScreen outside DrawScene.
			SwapEffect = SwapEffect.Sequential,
			BufferCount = 1,
			OutputHandle = _control.Handle,
			IsWindowed = true,
			Flags = SwapChainFlags.AllowModeSwitch
		};
		_swapChain = new SwapChain(_factory, _device, desc);
		_outputHandle = desc.OutputHandle;
		_factory.SetWindowAssociation(_outputHandle, WindowAssociationFlags.IgnoreAll | WindowAssociationFlags.IgnoreAltEnter);
		if (full != null && !_warp && _control is Form { TopLevel: true, Visible: true })
		{
			if (_outputs.TryGetValue(_monitor, out var display))
			{
				if (full.RefreshRate > 0)
					mode.RefreshRate = new Rational((int)Math.Round(full.RefreshRate * 1000), 1000);
				try
				{
					_swapChain.SetFullScreenState(true, display.Output);
					_exclusive = _swapChain.IsFullScreen;
					if (_exclusive)
					{
						_swapChain.ResizeTarget(mode);
						_swapChain.ResizeBuffers(1, _bufferSize.Width, _bufferSize.Height, SurfaceFormat, desc.Flags);
					}
				}
				catch (SlimDXException ex) when (ex.ResultCode == ResultCode.NotCurrentlyAvailable || ex.ResultCode == ResultCode.Unsupported)
				{
					LeaveFullScreen();
					DXLog.Write("Exclusive DXGI output unavailable; presenting scaled to the monitor", ex);
				}
			}
		}
		_backBuffer = Resource.FromSwapChain<Texture2D>(_swapChain, 0);
		_screenView = new RenderTargetView(_device, _backBuffer);
	}

	void IDXRenderer.ScreenParametersChanged()
	{
		lock (DXGame.SyncDrawing)
		{
			if (_device == null) return;
			if (GetCurrentMonitorDeviceName() != _monitor || _device.DeviceRemovedReason.IsFailure)
			{
				((IDXRenderer)this).InitRenderer(null);
				return;
			}
			if (DXScreenParameters_Window.Current != null && _outputHandle == _control.Handle)
			{
				Size size = _control.ClientSize;
				if (size.Width <= 0 || size.Height <= 0 || size == _bufferSize) return;
				EndPass();
				_screenView.Dispose();
				_backBuffer.Dispose();
				_swapChain.ResizeBuffers(1, size.Width, size.Height, SurfaceFormat, SwapChainFlags.AllowModeSwitch);
				_bufferSize = size;
				_backBuffer = Resource.FromSwapChain<Texture2D>(_swapChain, 0);
				_screenView = new RenderTargetView(_device, _backBuffer);
				return;
			}
			ConfigureScreen();
		}
	}

	void IDXRenderer.Reset() => ((IDXRenderer)this).InitRenderer(null);

	void IDXRenderer.FinishRenderer()
	{
		lock (DXGame.SyncDrawing)
		{
			ReleaseDevice();
			_control = null;
		}
	}

	private void ReleaseScreen()
	{
		if (_swapChain == null) return;
		EndPass();
		LeaveFullScreen();
		_screenView?.Dispose();
		_backBuffer?.Dispose();
		_swapChain.Dispose();
		_screenView = null;
		_backBuffer = null;
		_swapChain = null;
		_context.Flush();
	}

	private void ReleaseDevice()
	{
		ReleaseScreen();
		if (_context != null)
		{
			_context.ClearState();
			DXImage.ClearGPU();
			ReleasePipeline();
			_context.Flush();
			// SlimDX's Device owns and disposes its ImmediateContext wrapper.
			_context = null;
		}
		_device?.Dispose();
		_device = null;
		_outputs.Clear();
		_factory?.Dispose();
		_factory = null;
	}

	void IDXRenderer.StartScene(DXScene scene, Color backColor, DXImageNativeTexture target)
	{
		if (_scene != null) EndPass(); // A prior scene may have been aborted by the engine.
		if (!((IDXRenderer)this).Enabled) ((IDXRenderer)this).InitRenderer(null);
		if (target == null && _outputHandle != _control.Handle) ConfigureScreen();
		_scene = scene;
		_renderArea = DXScreenParameters.Current.RenderArea;
		_plain.Resolution = new Vector2(_renderArea.Width, _renderArea.Height);
		_target = target == null ? null : GetRenderTarget(target);
		Size size = _target?.Size ?? _bufferSize;
		_viewport = new Rectangle(Point.Empty, size);
		if (_target == null && DXScene.FixedAspectRatio.HasValue)
			_viewport = new Rectangle(DXScreenParameters.Current.RenderOffset, _renderArea.Size);
		_clip = _viewport;
		RenderTargetView view = _target?.Target ?? _screenView;
		_context.OutputMerger.SetTargets(view);
		SetViewport(_viewport, _clip);
		if (_viewport.Size == size || backColor == Color.Black)
			_context.ClearRenderTargetView(view, new Color4(backColor));
		else
		{
			_context.ClearRenderTargetView(view, new Color4(Color.Black));
			DrawScreen(null, backColor);
		}
	}

	private void SetViewport(Rectangle viewport, Rectangle clip)
	{
		_context.Rasterizer.SetViewports(new Viewport(viewport.X, viewport.Y, viewport.Width, viewport.Height, 0, 1));
		_context.Rasterizer.SetScissorRectangles(clip);
		_appliedClip = clip;
	}

	private void SetClip(Rectangle clip)
	{
		if (_appliedClip == clip) return;
		_context.Rasterizer.SetScissorRectangles(clip);
		_appliedClip = clip;
	}

	void IDXRenderer.SetScissorRect(Rectangle? rect)
	{
		Rectangle clip = _viewport;
		if (rect.HasValue)
		{
			// DXScene supplies screen coordinates even for downsampled light and bloom passes.
			Rectangle r = rect.Value;
			float sx = (float)_viewport.Width / _renderArea.Width;
			float sy = (float)_viewport.Height / _renderArea.Height;
			int X(int x) => _viewport.X + (int)Math.Round((x - _renderArea.X) * sx);
			int Y(int y) => _viewport.Y + (int)Math.Round((y - _renderArea.Y) * sy);
			clip.Intersect(Rectangle.FromLTRB(X(r.Left), Y(r.Top), X(r.Right), Y(r.Bottom)));
		}
		// Capture the effective scissor with the next run; nested clips with no
		// intervening sprites need neither a draw boundary nor a driver call.
		_clip = clip;
	}

	private void EndPass()
	{
		DiscardSprites();
		_context.PixelShader.SetShaderResources(EmptyViews, 0, EmptyViews.Length);
		_context.OutputMerger.SetTargets((RenderTargetView)null);
		_target = null;
		_scene = null;
	}

	void IDXRenderer.FinishScene()
	{
		ImageTexture target = _target;
		try
		{
			FlushSprites();
		}
		finally
		{
			EndPass();
		}
		if (target != null)
		{
			if (target.Mipmaps) _context.GenerateMips(target.View);
			return;
		}
		try
		{
			_swapChain.Present(DXScene.VSyncEnabled ? 1 : 0, PresentFlags.None);
		}
		catch (SlimDXException ex) when (ex.ResultCode == ResultCode.DeviceRemoved || ex.ResultCode == ResultCode.DeviceReset)
		{
			DXLog.Write("DXGI presentation lost its device; rebuilding Direct3D resources", ex);
			((IDXRenderer)this).InitRenderer(null);
		}
	}
}
