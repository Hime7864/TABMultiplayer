using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using DXVision;
using SlimDX;
using SlimDX.Direct3D11;
using SlimDX.DXGI;
using Device = SlimDX.Direct3D11.Device;
using Resource = SlimDX.Direct3D11.Resource;
using ResultCode = SlimDX.DXGI.ResultCode;

namespace TABMP.Rendering;

/// <summary>Direct3D 11 implementation of the game's scene interface. The platform owns the window and
/// fullscreen transitions. The renderer never reads or advances the multiplayer clock.</summary>
internal sealed class Dx11Renderer : IDXRenderer
{
	private const Format BackFormat = Format.B8G8R8A8_UNorm;
	private static readonly Func<DXScene, bool> DrawingLight = (Func<DXScene, bool>)typeof(DXScene)
		.GetProperty("DrawingIlumination", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
		.GetGetMethod(true).CreateDelegate(typeof(Func<DXScene, bool>));

	private Control _window;
	private Device _device;
	private DeviceContext _context;
	private SwapChain _chain;
	private RasterizerState _rasterizer;
	private Texture2D _buffer;
	private RenderTargetView _screen;
	private Dx11Textures _images;
	private Dx11Sprites _sprites;
	private DXImageNativeTexture _target;
	private Rectangle _viewport, _screenArea, _clip;
	private Size _bufferSize;
	private bool _resize;
	private string _gpu;
	private long _frames;

	public bool Enabled => _screen != null;
	public Size MaxTextureSize => new Size(16384, 16384);
	public long AvailableTextureMemory => DXScene.DefaultTotalTextureMemory;
	public string GetGPUsInfo() => _gpu;
	public DXDisplayMode GetScreenDisplayMode(int index) => DesktopGraphics.CurrentMode(index);
	public List<DXDisplayMode> GetDisplayModes(int index) => DesktopGraphics.Modes(index);
	public Size SelectResolution(Size size) => size;

	public void InitRenderer(object window)
	{
		lock (DXGame.SyncDrawing)
		{
			if (Enabled) return;
			_window = (Control)window ?? _window ?? throw new InvalidOperationException("No game window for Direct3D 11");
			try
			{
				_device = new Device(DriverType.Hardware, DeviceCreationFlags.BgraSupport, new[] { FeatureLevel.Level_11_0 });
				_context = _device.ImmediateContext;
				using (var dxgi = new Device1(_device))
				using (var adapter = dxgi.Adapter)
				{
					// Don't queue multiple frames of stale local input behind a GPU-bound scene.
					dxgi.MaximumFrameLatency = 1;
					_gpu = adapter.Description.Description.TrimEnd('\0', ' ');
				}
				_rasterizer = RasterizerState.FromDescription(_device, new RasterizerStateDescription
				{
					FillMode = FillMode.Solid, CullMode = CullMode.None, IsScissorEnabled = true, IsDepthClipEnabled = true
				});
				_sprites = new Dx11Sprites(_device);
				_images = new Dx11Textures(_device);
				AttachWindow();
				_window.Disposed += WindowDisposed;
				Log.Info($"Direct3D 11 ready: {_gpu}, {_device.FeatureLevel}, {_bufferSize.Width}x{_bufferSize.Height}, frame latency 1");
			}
			catch
			{
				ReleaseDevice();
				throw;
			}
		}
	}

	private Size PresentationSize()
	{
		// The desktop platform manages a borderless fullscreen window at the monitor's native size.
		// The chosen game resolution is the back buffer size; DXGI scales it to that window.
		Size size = DXScreenParameters.Current is DXScreenParameters_FullScreen full ? full.Size : _window.ClientSize;
		return new Size(Math.Max(size.Width, 1), Math.Max(size.Height, 1));
	}

	private void AttachWindow()
	{
		Size size = PresentationSize();
		using var factory = _device.Factory;
		factory.SetWindowAssociation(_window.Handle, WindowAssociationFlags.IgnoreAll);
		_chain = new SwapChain(factory, _device, new SwapChainDescription
		{
			ModeDescription = new ModeDescription(size.Width, size.Height, new Rational(0, 1), BackFormat),
			// The game captures the current frame *after* Present. Sequential preserves it without
			// a copy to a second full-resolution texture every frame.
			BufferCount = 1, SwapEffect = SwapEffect.Sequential, IsWindowed = true,
			Usage = Usage.RenderTargetOutput, OutputHandle = _window.Handle, SampleDescription = new SampleDescription(1, 0)
		});
		BindScreen(size);
	}

	private void BindScreen(Size size)
	{
		_buffer = Resource.FromSwapChain<Texture2D>(_chain, 0);
		_screen = new RenderTargetView(_device, _buffer);
		_bufferSize = size;
		_resize = false;
	}

	public void ScreenParametersChanged() => _resize = true;
	public void Reset() => _resize = true;

	private void Resize()
	{
		Size size = PresentationSize();
		_resize = false;
		if (size == _bufferSize && _chain.Description.OutputHandle == _window.Handle) return;
		_context.OutputMerger.SetTargets((RenderTargetView)null);
		_screen.Dispose();
		_buffer.Dispose();
		if (_chain.Description.OutputHandle != _window.Handle)
		{
			_chain.Dispose();
			AttachWindow();
		}
		else
		{
			_chain.ResizeBuffers(1, size.Width, size.Height, BackFormat, SwapChainFlags.None);
			BindScreen(size);
		}
	}

	public void StartScene(DXScene scene, Color clear, DXImageNativeTexture target)
	{
		lock (DXGame.SyncDrawing)
		{
			if (!Enabled) InitRenderer(null);
			if (_resize) Resize();
			bool lighting = DrawingLight(scene);
			_target = target;
			_screenArea = DXScreenParameters.Current.RenderArea;
			RenderTargetView view;
			if (target == null)
			{
				view = _screen;
				_viewport = _screenArea;
				if (_viewport.Width <= 0 || _viewport.Height <= 0) _viewport = new Rectangle(Point.Empty, _bufferSize);
			}
			else
			{
				_viewport = new Rectangle(Point.Empty, target.Size);
				view = _images.Target(target, target.Size);
			}
			_context.OutputMerger.SetTargets(view);
			var rs = _context.Rasterizer;
			rs.State = _rasterizer;
			rs.SetViewports(new Viewport(_viewport.X, _viewport.Y, _viewport.Width, _viewport.Height));
			rs.SetScissorRectangles(_clip = _viewport);
			var color = new Color4(clear);
			if (target != null && !lighting && clear.A != 255)
				color = new Color4(color.Alpha, color.Red * color.Alpha, color.Green * color.Alpha, color.Blue * color.Alpha);
			_context.ClearRenderTargetView(view, color);
			_sprites.Begin(scene, _viewport.Size, lighting);
		}
	}

	// DrawScene holds DXGame.SyncDrawing across all sprite submissions. Only a clip change
	// requires a draw here: the sprite batch owns texture slots and material transitions.
	public void SetScissorRect(Rectangle? rect)
	{
		Rectangle clip = rect ?? _viewport;
		if (rect.HasValue)
		{
			// DXScene already added the screen origin. Offscreen light targets can be smaller.
			if (_target != null && _screenArea.Width > 0 && _screenArea.Height > 0)
			{
				clip.Offset(-_screenArea.X, -_screenArea.Y);
				float x = (float)_viewport.Width / _screenArea.Width;
				float y = (float)_viewport.Height / _screenArea.Height;
				clip = Rectangle.FromLTRB((int)Math.Floor(clip.Left * x), (int)Math.Floor(clip.Top * y),
					(int)Math.Ceiling(clip.Right * x), (int)Math.Ceiling(clip.Bottom * y));
			}
			clip.Intersect(_viewport);
		}
		if (clip == _clip) return;
		_sprites.Flush();
		_context.Rasterizer.SetScissorRectangles(_clip = clip);
	}

	public void DrawObject(DXObject o)
	{
		DXImage image = o.Image;
		if (image == null || _clip.IsEmpty) return;
		var texture = _images.View(image);
		if (texture == null) return;
		var mask = o.MaskImage;
		_sprites.Draw(o, texture, mask == null ? null : _images.View(mask));
	}

	public void FinishScene()
	{
		lock (DXGame.SyncDrawing)
		{
			_sprites.Flush();
			_context.OutputMerger.SetTargets((RenderTargetView)null);
			_images.ReleasePending();
			if (_target != null)
			{
				_images.FinishTarget(_target);
				_target = null;
				return;
			}
			try
			{
				_chain.Present(DXScene.VSyncEnabled ? 1 : 0, PresentFlags.None);
				if (++_frames == 1) Log.Info("Direct3D 11: first frame presented");
			}
			catch (SlimDXException e) when (e.ResultCode == ResultCode.DeviceRemoved || e.ResultCode == ResultCode.DeviceReset)
			{
				Log.Warn("Direct3D 11 device lost: " + _device.DeviceRemovedReason + "; recreating on the next frame");
				ReleaseDevice();
			}
		}
	}

	public object LoadImage(DXImage image)
	{
		lock (DXGame.SyncDrawing) return _images.Load(image);
	}

	public void UnloadImage(object texture)
	{
		lock (DXGame.SyncDrawing) _images?.Unload(texture);
	}

	public Bitmap CaptureScreen(Size? size)
	{
		lock (DXGame.SyncDrawing)
		{
			_sprites.Flush();
			return _images.Capture(_buffer, size);
		}
	}

	public Bitmap BitmapFromTexture(DXImage image)
	{
		lock (DXGame.SyncDrawing)
		{
			_sprites.Flush();
			return _images.BitmapFromTexture(image);
		}
	}

	private void WindowDisposed(object sender, EventArgs args) => FinishRenderer();

	public void FinishRenderer()
	{
		lock (DXGame.SyncDrawing)
		{
			ReleaseDevice();
			_window = null;
		}
	}

	private void ReleaseDevice()
	{
		if (_window != null) _window.Disposed -= WindowDisposed;
		_context?.ClearState();
		_target = null;
		_screen?.Dispose();
		_screen = null;
		_buffer?.Dispose();
		_buffer = null;
		_images?.Dispose();
		_images = null;
		_sprites?.Dispose();
		_sprites = null;
		_rasterizer?.Dispose();
		_rasterizer = null;
		_chain?.Dispose();
		_chain = null;
		_context?.Dispose();
		_context = null;
		_device?.Dispose();
		_device = null;
	}
}
