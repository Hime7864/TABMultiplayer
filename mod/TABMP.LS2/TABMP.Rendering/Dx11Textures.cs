using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.MemoryMappedFiles;
using DXVision;
using SlimDX;
using SlimDX.Direct3D11;
using TABMP.Game;
using Format = SlimDX.DXGI.Format;
using SampleDescription = SlimDX.DXGI.SampleDescription;

namespace TABMP.Rendering;

// Access to the immediate context and texture lifetimes is serialized by DXGame.SyncDrawing.
internal sealed class Dx11Textures : IDisposable
{
	private const Format ColorFormat = Format.B8G8R8A8_UNorm;

	private sealed class Entry : IDisposable
	{
		// DXImage's finalizer calls UnloadImage. The device must not keep the image alive.
		private readonly WeakReference<DXImage> _owner;
		internal Texture2D Texture;
		internal ShaderResourceView View;
		internal RenderTargetView Target;
		internal Size Size;
		internal bool Mipmaps;
		internal Entry NextPending;

		internal Entry(DXImage owner)
		{
			_owner = new WeakReference<DXImage>(owner);
		}

		internal void Detach()
		{
			if (!_owner.TryGetTarget(out DXImage image))
				return;
			if (image.GPUTexture == this)
				image.GPUTexture = null;
			if (image is DXImageNativeTexture native && native.NativeData == this)
				native.NativeData = null;
		}

		public void Dispose()
		{
			Target?.Dispose();
			View?.Dispose();
			Texture?.Dispose();
		}
	}

	private readonly Device _device;
	private readonly DeviceContext _context;
	private readonly bool _autoMipmaps;
	private readonly HashSet<Entry> _live = new HashSet<Entry>();
	private Entry _pending;

	internal Dx11Textures(Device device)
	{
		_device = device;
		_context = device.ImmediateContext;
		_autoMipmaps = (device.CheckFormatSupport(ColorFormat) & FormatSupport.MipMapAutoGeneration) != 0;
	}

	private bool CanGenerateMips(Size size) => _autoMipmaps && (size.Width > 1 || size.Height > 1);

	private static Texture2DDescription Description(Size size, bool target, bool mipmaps)
	{
		return new Texture2DDescription
		{
			Width = size.Width,
			Height = size.Height,
			ArraySize = 1,
			MipLevels = mipmaps ? 0 : 1,
			Format = ColorFormat,
			SampleDescription = new SampleDescription(1, 0),
			Usage = target || mipmaps ? ResourceUsage.Default : ResourceUsage.Immutable,
			BindFlags = target || mipmaps ? BindFlags.ShaderResource | BindFlags.RenderTarget : BindFlags.ShaderResource,
			OptionFlags = mipmaps ? ResourceOptionFlags.GenerateMipMaps : ResourceOptionFlags.None
		};
	}

	internal object Load(DXImage image)
	{
		if (image is DXImageNativeTexture native)
			return native.NativeData;
		if (image.GPUTexture is Entry resident)
			return resident;

		var entry = new Entry(image);
		try
		{
			if (image is DXCompressedTexture compressed)
			{
				entry.Texture = LoadAtlas(compressed.FileName);
			}
			else
			{
				// The bitmap is borrowed. DXImage applies BitmapLife as soon as LoadImage returns.
				Upload(entry, image.GetBitmap());
			}
			entry.View = new ShaderResourceView(_device, entry.Texture);
			if (entry.Mipmaps)
				_context.GenerateMips(entry.View);
			_live.Add(entry);
			image.GPUTexture = entry;
			return entry;
		}
		catch
		{
			entry.Dispose();
			throw;
		}
	}

	// The shipped .dat sheets are block-compressed DDS. D3DX expanding a single 16K atlas
	// to BGRA costs 683 MiB *per process*, plus the conversion buffers. Upload the native
	// mip chain without expanding it or copying the file into a managed byte array.
	private unsafe Texture2D LoadAtlas(string path)
	{
		using var file = File.OpenRead(path);
		using var map = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, true);
		// A zero-length view rounds Capacity up to the next page on Windows. Do not treat
		// that padding as part of the last mip.
		using var view = map.CreateViewAccessor(0, file.Length, MemoryMappedFileAccess.Read);
		bool dds = view.Capacity >= 128 && view.ReadUInt32(0) == 0x20534444 && view.ReadUInt32(4) == 124;
		Format format = !dds ? Format.Unknown : view.ReadUInt32(84) switch
		{
			0x33545844 => Format.BC2_UNorm, // DXT3
			0x35545844 => Format.BC3_UNorm, // DXT5
			_ => Format.Unknown
		};
		if (format == Format.Unknown)
		{
			var info = ImageLoadInformation.FromDefaults();
			info.Format = ColorFormat;
			info.MipLevels = ImageLoadInformation.FileDefaultValue;
			info.BindFlags = BindFlags.ShaderResource;
			return Texture2D.FromFile(_device, path, info);
		}
		int w = view.ReadInt32(16), h = view.ReadInt32(12), count = view.ReadInt32(28);
		if (w <= 0 || h <= 0 || w > 16384 || h > 16384 || count < 0 || count > 15)
			throw new InvalidDataException("Invalid atlas dimensions: " + path);
		var desc = Description(new Size(w, h), false, false);
		desc.Format = format;
		desc.MipLevels = Math.Max(1, count);
		var levels = new DataRectangle[desc.MipLevels];
		byte* start = null;
		view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
		try
		{
			int offset = 128;
			for (int level = 0; level < levels.Length; level++)
			{
				int pitch = (w + 3) / 4 * 16;
				int length = pitch * ((h + 3) / 4);
				if (offset + length > view.Capacity) throw new InvalidDataException("Truncated atlas: " + path);
				levels[level] = new DataRectangle(pitch, new DataStream((IntPtr)(start + offset), length, true, false));
				offset += length;
				w = Math.Max(1, w / 2);
				h = Math.Max(1, h / 2);
			}
			return new Texture2D(_device, desc, levels);
		}
		finally
		{
			foreach (var level in levels) level?.Data.Dispose();
			view.SafeMemoryMappedViewHandle.ReleasePointer();
		}
	}

	private void Upload(Entry entry, Bitmap bitmap)
	{
		Size size = bitmap.Size;
		entry.Mipmaps = CanGenerateMips(size);
		var description = Description(size, false, entry.Mipmaps);
		// Request straight alpha even for indexed, RGB and premultiplied sources.
		BitmapData bits = bitmap.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
		try
		{
			int pitch = bits.Stride > 0 ? bits.Stride : size.Width * 4;
			int length = checked(pitch * size.Height);
			// Wrap GDI+'s buffer directly. D3D pitches are unsigned, so only bottom-up images need a copy.
			using var data = bits.Stride > 0 ? new DataStream(bits.Scan0, length, true, false) : new DataStream(length, true, true);
			if (bits.Stride < 0)
				CopyRows(bits.Scan0, bits.Stride, data.DataPointer, pitch, size);
			if (entry.Mipmaps)
			{
				entry.Texture = new Texture2D(_device, description);
				_context.UpdateSubresource(new DataBox(pitch, length, data), entry.Texture, 0);
			}
			else
			{
				entry.Texture = new Texture2D(_device, description, new DataRectangle(pitch, data));
			}
		}
		finally
		{
			bitmap.UnlockBits(bits);
		}
	}

	private Entry Resolve(DXImage image)
	{
		// LoadInGPU records this frame's use and refreshes LastTimeAccess even for a cache hit.
		if (DXScene.Current != null)
			image.LoadInGPU();
		else
		{
			// Readback can be requested outside a scene, when LoadInGPU has no frame clock.
			image.IsUsedInGPU = true;
			image.GPUTexture ??= Load(image);
		}
		return (Entry)image.GPUTexture;
	}

	internal ShaderResourceView View(DXImage image) => Resolve(image)?.View;

	internal RenderTargetView Target(DXImageNativeTexture image, Size size)
	{
		bool mipmaps = image.EnableMipmaps && CanGenerateMips(size);
		var entry = (Entry)image.NativeData;
		if (entry == null || entry.Size != size || entry.Mipmaps != mipmaps)
		{
			var replacement = new Entry(image) { Size = size, Mipmaps = mipmaps };
			try
			{
				replacement.Texture = new Texture2D(_device, Description(size, true, mipmaps));
				replacement.View = new ShaderResourceView(_device, replacement.Texture);
				replacement.Target = new RenderTargetView(_device, replacement.Texture);
				_live.Add(replacement);
			}
			catch
			{
				replacement.Dispose();
				throw;
			}
			Unload(entry);
			entry = replacement;
			image.NativeData = entry;
		}
		// DXVision bypasses LoadImage for native targets. Keep both handles synchronized,
		// including for targets read back or disposed without ever being used as sprites.
		image.GPUTexture = entry;
		image.IsUsedInGPU = true;
		return entry.Target;
	}

	internal void FinishTarget(DXImageNativeTexture image)
	{
		if (image.NativeData is Entry entry && entry.Mipmaps)
			_context.GenerateMips(entry.View);
	}

	internal void Unload(object texture)
	{
		// May run on the finalizer thread, or while a sprite batch still references the view.
		if (texture is Entry entry && _live.Remove(entry))
		{
			entry.Detach();
			entry.NextPending = _pending;
			_pending = entry;
		}
	}

	// Called after the renderer submits the batch and unbinds its views. No GPU wait is needed.
	internal void ReleasePending()
	{
		while (_pending != null)
		{
			Entry entry = _pending;
			_pending = entry.NextPending;
			entry.NextPending = null;
			entry.Dispose();
		}
	}

	public void Dispose()
	{
		ReleasePending();
		foreach (Entry entry in _live)
		{
			entry.Detach();
			entry.Dispose();
		}
		_live.Clear();
	}

	internal Bitmap BitmapFromTexture(DXImage image)
	{
		Entry entry = Resolve(image);
		if (entry == null)
			return null;
		return Readback(entry.Texture, null, entry.Target != null ? PixelFormat.Format32bppPArgb : PixelFormat.Format32bppArgb);
	}

	internal Bitmap Capture(Texture2D texture, Size? outputSize) => Readback(texture, outputSize, PixelFormat.Format32bppRgb);

	private Bitmap Readback(Texture2D texture, Size? outputSize, PixelFormat format)
	{
		var description = texture.Description;
		var size = new Size(description.Width, description.Height);
		description.MipLevels = 1;
		description.Usage = ResourceUsage.Staging;
		description.BindFlags = BindFlags.None;
		description.OptionFlags = ResourceOptionFlags.None;
		description.CpuAccessFlags = CpuAccessFlags.Read;
		using var staging = new Texture2D(_device, description);
		_context.CopySubresourceRegion(texture, 0, staging, 0, 0, 0, 0);
		DataBox mapped = _context.MapSubresource(staging, 0, MapMode.Read, MapFlags.None);
		try
		{
			using DataStream data = mapped.Data;
			// Readback of a compressed engine image (never the swap chain). D3DX11 cannot
			// blit BC2/3 to BGRA on all drivers. Share the HUD's DDS decoder, honoring GPU row pitch.
			if (description.Format == Format.BC2_UNorm || description.Format == Format.BC3_UNorm)
				return GameArt.DecodeAtlas(data, mapped.RowPitch, size, description.Format == Format.BC3_UNorm);
			return ReadPixels(data.DataPointer, mapped.RowPitch, size, outputSize ?? size, format);
		}
		finally
		{
			_context.UnmapSubresource(staging, 0);
		}
	}

	private static Bitmap ReadPixels(IntPtr source, int pitch, Size size, Size output, PixelFormat format)
	{
		var result = new Bitmap(output.Width, output.Height, format);
		try
		{
			if (output == size)
			{
				BitmapData bits = result.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.WriteOnly, format);
				try
				{
					CopyRows(source, pitch, bits.Scan0, bits.Stride, size);
				}
				finally
				{
					result.UnlockBits(bits);
				}
			}
			else
			{
				// Scale directly from mapped memory; never allocate an intermediate full-size bitmap.
				using var input = new Bitmap(size.Width, size.Height, pitch, format, source);
				using var graphics = Graphics.FromImage(result);
				graphics.CompositingMode = CompositingMode.SourceCopy;
				graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
				graphics.PixelOffsetMode = PixelOffsetMode.Half;
				using var attributes = new ImageAttributes();
				attributes.SetWrapMode(WrapMode.TileFlipXY);
				graphics.DrawImage(input, new Rectangle(Point.Empty, output), 0, 0, size.Width, size.Height, GraphicsUnit.Pixel, attributes);
			}
			return result;
		}
		catch
		{
			result.Dispose();
			throw;
		}
	}

	private static unsafe void CopyRows(IntPtr source, int srcPitch, IntPtr destination, int dstPitch, Size size)
	{
		int bytes = size.Width * 4;
		byte* src = (byte*)source;
		byte* dst = (byte*)destination;
		if (srcPitch == bytes && dstPitch == bytes)
		{
			long length = (long)bytes * size.Height;
			System.Buffer.MemoryCopy(src, dst, length, length);
			return;
		}
		for (int y = 0; y < size.Height; y++)
		{
			System.Buffer.MemoryCopy(src, dst, bytes, bytes);
			src += srcPitch;
			dst += dstPitch;
		}
	}
}
