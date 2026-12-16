using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.MemoryMappedFiles;
using DXVision;
using SlimDX;
using SlimDX.Direct3D11;
using SlimDX.DXGI;
using MapFlags = SlimDX.Direct3D11.MapFlags;
using Device = SlimDX.Direct3D11.Device;

namespace DXPlatform_Desktop;

public partial class DXRender_SlimDX
{
	// The binding predates the DXGI 1.2 enum member. Support is queried on the actual device.
	private const Format Bgra4444 = (Format)115;
	private Format _color16;

	private sealed class ImageTexture : IDisposable
	{
		private readonly DXImageNativeTexture _owner;
		public readonly Texture2D Texture;
		public readonly ShaderResourceView View;
		public readonly RenderTargetView Target;
		public readonly Size Size;
		public readonly Vector2 AtlasScale;
		public readonly Format Format;
		public readonly bool Mipmaps;
		public uint Encoding => Format == Format.R8G8_UNorm ? 16u : 0u;

		public ImageTexture(Device device, Texture2D texture, DXImageNativeTexture owner = null)
		{
			Texture = texture;
			_owner = owner;
			try
			{
				Texture2DDescription desc = texture.Description;
				Format = desc.Format;
				Size = new Size(desc.Width, desc.Height);
				if ((desc.Width & (desc.Width - 1)) == 0 && (desc.Height & (desc.Height - 1)) == 0)
					AtlasScale = new Vector2(1f / desc.Width, 1f / desc.Height);
				Mipmaps = (desc.OptionFlags & ResourceOptionFlags.GenerateMipMaps) != 0;
				View = new ShaderResourceView(device, texture);
				if (owner != null)
				{
					Target = new RenderTargetView(device, texture);
					owner.NativeData = owner.GPUTexture = this;
				}
			}
			catch
			{
				Dispose();
				throw;
			}
		}

		public void Dispose()
		{
			if (_owner?.NativeData == this) _owner.NativeData = null;
			if (_owner?.GPUTexture == this) _owner.GPUTexture = null;
			Target?.Dispose();
			View?.Dispose();
			Texture.Dispose();
		}
	}

	private void SelectTextureFormats()
	{
		_color16 = SurfaceFormat;
		const FormatSupport required = FormatSupport.ShaderSampleIntrinsic | FormatSupport.MipMapAutoGeneration;
		try
		{
			if ((_device.CheckFormatSupport(Bgra4444) & required) == required) _color16 = Bgra4444;
		}
		catch (SlimDXException ex) when (ex.ResultCode.Code == unchecked((int)0x80070057))
		{
			DXLog.Write("DXGI 1.2 BGRA4444 unavailable; using BGRA8 for 16-bit images");
		}
	}

	private static Texture2DDescription TextureDescription(Size size, Format format, bool mipmaps) => new Texture2DDescription
	{
		Width = size.Width, Height = size.Height,
		Format = format, ArraySize = 1, SampleDescription = new SampleDescription(1, 0),
		MipLevels = mipmaps ? 0 : 1,
		Usage = ResourceUsage.Default,
		BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
		OptionFlags = mipmaps ? ResourceOptionFlags.GenerateMipMaps : ResourceOptionFlags.None
	};

	private ImageTexture GetRenderTarget(DXImageNativeTexture image)
	{
		if (image.NativeData is ImageTexture current)
		{
			if (current.Size == image.Size && current.Mipmaps == image.EnableMipmaps)
			{
				image.GPUTexture = current;
				return current;
			}
			UnloadImage(current);
		}
		var desc = TextureDescription(image.Size, SurfaceFormat, image.EnableMipmaps);
		return new ImageTexture(_device, new Texture2D(_device, desc), image);
	}

	public object LoadImage(DXImage image)
	{
		// DXImage also calls these methods from loader/finalizer threads. Serialize the
		// immediate context with the same lock used by DXScene for a complete frame.
		lock (DXGame.SyncDrawing)
		{
			if (_device == null) return null;
			if (image is DXImageNativeTexture native) return GetRenderTarget(native);
			if (image is DXCompressedTexture compressed) return LoadDds(compressed.FileName);
			Format format = image.GPUOptimization switch
			{
				DXGPUOptimizationType.To8BitsAlpha => Format.A8_UNorm,
				DXGPUOptimizationType.ToA4L4 => Format.R8G8_UNorm,
				DXGPUOptimizationType.To16Bits => _color16,
				_ => SurfaceFormat
			};
			Bitmap bitmap = image.GetBitmap();
			var desc = TextureDescription(bitmap.Size, format, true);
			var texture = new ImageTexture(_device, new Texture2D(_device, desc));
			try
			{
				UploadBitmap(texture, bitmap);
				_context.GenerateMips(texture.View);
				return texture;
			}
			catch
			{
				texture.Dispose();
				throw;
			}
		}
	}

	public void UnloadImage(object texture)
	{
		if (!(texture is ImageTexture image)) return;
		lock (DXGame.SyncDrawing)
		{
			for (int i = 0; i < _runCount; i++)
			{
				var run = _runs[i];
				if (run.Mask != image.View && Array.IndexOf(run.Views, image.View, 0, run.Slots) < 0) continue;
				FlushSprites();
				break;
			}
			image.Dispose();
		}
	}

	private unsafe void UploadBitmap(ImageTexture texture, Bitmap bitmap)
	{
		Size size = bitmap.Size;
		var bits = bitmap.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
		try
		{
			if (texture.Format == SurfaceFormat && bits.Stride > 0)
			{
				using var pixels = new DataStream(bits.Scan0, (long)bits.Stride * size.Height, true, false);
				_context.UpdateSubresource(new DataBox(bits.Stride, 0, pixels), texture.Texture, 0);
				return;
			}
			int bpp = texture.Format == Format.A8_UNorm ? 1 : texture.Format == SurfaceFormat ? 4 : 2;
			int pitch = size.Width * bpp;
			using var packed = new DataStream((long)pitch * size.Height, true, true);
			for (int y = 0; y < size.Height; y++)
			{
				byte* src = (byte*)bits.Scan0 + y * bits.Stride;
				byte* dst = (byte*)packed.DataPointer + y * pitch;
				switch (texture.Format)
				{
					case Format.A8_UNorm:
						// The mask assets are grayscale: coverage is stored in blue, not source alpha.
						for (int x = 0; x < size.Width; x++, src += 4) dst[x] = src[0];
						break;
					case Format.R8G8_UNorm:
						for (int x = 0; x < size.Width; x++, src += 4, dst += 2)
						{
							dst[0] = (byte)(((18 * src[0] + 182 * src[1] + 55 * src[2]) >> 12) * 17);
							dst[1] = (byte)((src[3] >> 4) * 17);
						}
						break;
					case Bgra4444:
						for (int x = 0; x < size.Width; x++, src += 4, dst += 2)
						{
							dst[0] = (byte)((src[1] & 240) | (src[0] >> 4));
							dst[1] = (byte)((src[3] & 240) | (src[2] >> 4));
						}
						break;
					default:
						System.Buffer.MemoryCopy(src, dst, pitch, pitch);
						break;
				}
			}
			_context.UpdateSubresource(new DataBox(pitch, 0, packed), texture.Texture, 0);
		}
		finally
		{
			bitmap.UnlockBits(bits);
		}
	}

	// The game's .dat atlases are DDS files. Map the compressed mip chain directly
	// into immutable subresources instead of decoding entire 16K sheets on the CPU.
	private unsafe ImageTexture LoadDds(string path)
	{
		// The .NET Framework path overload opens the atlas exclusively. Multiple
		// clients can map the same immutable asset without copying the sheet.
		using var source = File.OpenRead(path);
		using var file = MemoryMappedFile.CreateFromFile(source, null, 0, MemoryMappedFileAccess.Read,
			HandleInheritability.None, leaveOpen: true);
		using var map = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
		if (map.Capacity < 128 || map.ReadUInt32(0) != 0x20534444 || map.ReadUInt32(4) != 124 || map.ReadUInt32(76) != 32)
			throw new InvalidDataException("Invalid DDS atlas: " + path);
		int width = map.ReadInt32(16), height = map.ReadInt32(12);
		int levels = Math.Max(1, map.ReadInt32(28));
		int offset = 128;
		Format format = map.ReadUInt32(84) switch
		{
			0x31545844 => Format.BC1_UNorm, // DXT1
			0x33545844 => Format.BC2_UNorm, // DXT3
			0x35545844 => Format.BC3_UNorm, // DXT5
			0x30315844 when map.Capacity >= 148 => (Format)map.ReadInt32(128), // DX10
			_ => throw new InvalidDataException("Unsupported DDS FourCC: " + path)
		};
		if (map.ReadUInt32(84) == 0x30315844) offset += 20;
		int blockSize = format switch
		{
			Format.BC1_UNorm or Format.BC1_UNorm_SRGB or Format.BC4_UNorm or Format.BC4_SNorm => 8,
			Format.BC2_UNorm or Format.BC2_UNorm_SRGB or Format.BC3_UNorm or Format.BC3_UNorm_SRGB or
			Format.BC5_UNorm or Format.BC5_SNorm or Format.BC6_UFloat16 or Format.BC6_SFloat16 or
			Format.BC7_UNorm or Format.BC7_UNorm_SRGB => 16,
			_ => throw new InvalidDataException("Unsupported DDS format: " + format)
		};
		if (width < 1 || height < 1 || width > 16384 || height > 16384 || levels > 15)
			throw new InvalidDataException("Invalid DDS dimensions: " + path);
		int Pitch(int w) => ((w + 3) / 4) * blockSize;
		int Length(int w, int h) => Pitch(w) * ((h + 3) / 4);
		while (width > _maxTextureSize.Width || height > _maxTextureSize.Height)
		{
			if (--levels == 0) throw new InvalidDataException("No DDS mip fits this device: " + path);
			offset += Length(width, height);
			width = Math.Max(1, width / 2);
			height = Math.Max(1, height / 2);
		}
		var desc = TextureDescription(new Size(width, height), format, false);
		desc.BindFlags = BindFlags.ShaderResource;
		desc.Usage = ResourceUsage.Immutable;
		desc.MipLevels = levels;
		var data = new DataRectangle[levels];
		byte* pointer = null;
		map.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
		try
		{
			for (int level = 0; level < levels; level++)
			{
				int length = Length(width, height);
				if (offset + length > map.Capacity) throw new InvalidDataException("Incomplete DDS mip chain: " + path);
				var pixels = new DataStream((IntPtr)(pointer + offset), length, true, false);
				data[level] = new DataRectangle(Pitch(width), pixels);
				offset += length;
				width = Math.Max(1, width / 2);
				height = Math.Max(1, height / 2);
			}
			return new ImageTexture(_device, new Texture2D(_device, desc, data));
		}
		finally
		{
			foreach (var level in data) level?.Data.Dispose();
			map.SafeMemoryMappedViewHandle.ReleasePointer();
		}
	}

	Bitmap IDXRenderer.CaptureScreen(Size? size)
	{
		lock (DXGame.SyncDrawing)
		{
			if (_backBuffer == null) return null;
			FlushSprites();
			Bitmap result = ReadPixels(_backBuffer, _bufferSize, true);
			if (!size.HasValue || size.Value == result.Size) return result;
			using (result) return DXHelper_Image.FromImage(result, size.Value);
		}
	}

	Bitmap IDXRenderer.BitmapFromTexture(DXImage image)
	{
		lock (DXGame.SyncDrawing)
		{
			if (!(image?.GPUTexture is ImageTexture source)) return null;
			FlushSprites();
			if (source.Format == SurfaceFormat) return ReadPixels(source.Texture, source.Size, false);
			var desc = TextureDescription(source.Size, SurfaceFormat, false);
			desc.BindFlags = BindFlags.RenderTarget;
			using var converted = new Texture2D(_device, desc);
			using var view = new RenderTargetView(_device, converted);
			Rectangle area = new Rectangle(Point.Empty, source.Size);
			try
			{
				_context.OutputMerger.SetTargets(view);
				SetViewport(area, area);
				DrawScreen(source, Color.Empty);
			}
			finally
			{
				_context.OutputMerger.SetTargets(_scene == null ? null : _target?.Target ?? _screenView);
				if (_scene != null) SetViewport(_viewport, _clip);
			}
			return ReadPixels(converted, source.Size, false);
		}
	}

	private unsafe Bitmap ReadPixels(Texture2D source, Size size, bool opaque)
	{
		var desc = TextureDescription(size, SurfaceFormat, false);
		desc.BindFlags = BindFlags.None;
		desc.Usage = ResourceUsage.Staging;
		desc.CpuAccessFlags = CpuAccessFlags.Read;
		using var staging = new Texture2D(_device, desc);
		_context.CopySubresourceRegion(source, 0, staging, 0, 0, 0, 0);
		DataBox map = _context.MapSubresource(staging, 0, MapMode.Read, MapFlags.None);
		using var stream = map.Data;
		try
		{
			var format = opaque ? PixelFormat.Format32bppRgb : PixelFormat.Format32bppArgb;
			var bitmap = new Bitmap(size.Width, size.Height, format);
			var bits = bitmap.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.WriteOnly, format);
			try
			{
				int length = size.Width * 4;
				for (int y = 0; y < size.Height; y++)
					System.Buffer.MemoryCopy((byte*)stream.DataPointer + y * map.RowPitch, (byte*)bits.Scan0 + y * bits.Stride, length, length);
			}
			finally
			{
				bitmap.UnlockBits(bits);
			}
			return bitmap;
		}
		finally
		{
			_context.UnmapSubresource(staging, 0);
		}
	}
}
