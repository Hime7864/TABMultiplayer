using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using DXVision;
using SlimDX;
using SlimDX.D3DCompiler;
using SlimDX.Direct3D11;
using SlimDX.DXGI;
using Blend = DXVision.DXObject.TBlendMode;
using Buffer = SlimDX.Direct3D11.Buffer;
using ImageFilter = DXVision.DXObject.TImageFilter;
using Style = DXVision.DXObjectState.TImageStyle;
using MapFlags = SlimDX.Direct3D11.MapFlags;

namespace DXPlatform_Desktop;

public partial class DXRender_SlimDX
{
	// Each instance supplies the four transformed corners. SV_VertexID selects a corner
	// of the triangle strip, so UVs and the color transform only need one upload.
	[StructLayout(LayoutKind.Sequential)]
	private struct Sprite
	{
		public PointF TopLeft, TopRight, BottomLeft, BottomRight;
		public Vector4 Bounds;
		public Vector2 UVScale;
		// DXObjectState's RGB rows never contribute to alpha, including after
		// hue rotation and parent composition. Only the last row carries opacity.
		public Vector3 R, G, B;
		public Vector4 A;
		public uint TextureId;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DrawParameters
	{
		public Vector2 Resolution;
		public TEffect Effects;
		public uint MaskLuminanceAlpha;
		public Vector4 Tint, Values, Aux, Blur;

		public readonly bool Matches(in DrawParameters other) => Effects == other.Effects &&
			MaskLuminanceAlpha == other.MaskLuminanceAlpha &&
			((Effects & ~TEffect.Effect_Mask) == 0 ||
				(Tint == other.Tint && Values == other.Values && Aux == other.Aux && Blur == other.Blur));
	}

	private const int MaskSlot = 15;
	private static readonly ShaderResourceView[] EmptyViews = new ShaderResourceView[MaskSlot + 1];
	// Keep draw boundaries, not object references: DXScene can change an object's
	// blend, opacity or mask immediately after DrawObject. All runs share one map.
	private sealed class SpriteRun
	{
		public readonly ShaderResourceView[] Views = new ShaderResourceView[MaskSlot];
		public readonly SamplerState[] Samplers = new SamplerState[MaskSlot];
		public int Slots, Count;
		public ShaderResourceView Mask;
		public SamplerState MaskSampler;
		public DrawParameters Parameters;
		public Blend Blend;
		public Rectangle Clip;
	}

	private readonly SpriteRun[] _runs = new SpriteRun[128];
	private int _runCount;
	private readonly SamplerState[] _samplerStates = new SamplerState[18];
	private readonly Dictionary<Blend, BlendState> _blends = new Dictionary<Blend, BlendState>();
	private VertexShader _spriteVS, _screenVS;
	private PixelShader _spritePS, _effectPS, _screenPS;
	private InputLayout _layout;
	private RasterizerState _rasterizer;
	private Buffer _instanceBuffer, _constants;
	private DataStream _mapped;
	private IntPtr _instances;
	private int _first, _count, _slotLimit;
	private DrawParameters _plain;

	private unsafe void CreatePipeline()
	{
		_slotLimit = Math.Max(1, Math.Min(MaxTextureSamplers, MaskSlot));
		using var source = typeof(DXRender_SlimDX).Assembly.GetManifestResourceStream("DXPlatform_Desktop.Sprites.hlsl")
			?? throw new InvalidOperationException("Missing embedded Sprites.hlsl");
		using var reader = new StreamReader(source);
		string code = reader.ReadToEnd();
		var flags = (TEffect[])Enum.GetValues(typeof(TEffect));
		var macros = new ShaderMacro[flags.Length - 1];
		for (int i = 1; i < flags.Length; i++)
			macros[i - 1] = new ShaderMacro(flags[i].ToString(), ((int)flags[i]).ToString());
		ShaderBytecode Compile(string entry, string profile) => ShaderBytecode.Compile(code, entry, profile,
			ShaderFlags.EnableStrictness | ShaderFlags.OptimizationLevel3, EffectFlags.None, macros, null);
		InputElement Element(string name, int index, int offset, Format format = Format.R32G32B32A32_Float) =>
			new InputElement(name, index, format, offset, 0, InputClassification.PerInstanceData, 1);

		using (var vs = Compile("SpriteVS", "vs_4_0"))
		{
			_spriteVS = new VertexShader(_device, vs);
			_layout = new InputLayout(_device, vs, new[]
			{
				Element("POSITION", 0, 0), Element("POSITION", 1, 16), Element("TEXCOORD", 0, 32),
				Element("TEXCOORD", 2, 48, Format.R32G32_Float),
				Element("COLOR", 0, 56, Format.R32G32B32_Float), Element("COLOR", 1, 68, Format.R32G32B32_Float),
				Element("COLOR", 2, 80, Format.R32G32B32_Float), Element("COLOR", 3, 92),
				Element("TEXCOORD", 1, 108, Format.R32_UInt)
			});
		}
		using (var vs = Compile("ScreenVS", "vs_4_0")) _screenVS = new VertexShader(_device, vs);
		using (var ps = Compile("SpritePS", "ps_4_0")) _spritePS = new PixelShader(_device, ps);
		using (var ps = Compile("EffectPS", "ps_4_0")) _effectPS = new PixelShader(_device, ps);
		using (var ps = Compile("ScreenPS", "ps_4_0")) _screenPS = new PixelShader(_device, ps);

		_rasterizer = RasterizerState.FromDescription(_device, new RasterizerStateDescription
		{
			CullMode = CullMode.None, FillMode = FillMode.Solid, IsScissorEnabled = true, IsDepthClipEnabled = true
		});
		_context.Rasterizer.State = _rasterizer;
		_instanceBuffer = new Buffer(_device, sizeof(Sprite) * MaxObjectBatch, ResourceUsage.Dynamic,
			BindFlags.VertexBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
		_constants = new Buffer(_device, sizeof(DrawParameters), ResourceUsage.Dynamic,
			BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
		_context.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(_instanceBuffer, sizeof(Sprite), 0));
		_context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleStrip;
		_context.InputAssembler.InputLayout = _layout;
		_context.VertexShader.Set(_spriteVS);
		_context.VertexShader.SetConstantBuffer(_constants, 0);
		_context.PixelShader.SetConstantBuffer(_constants, 0);
	}

	private void ReleasePipeline()
	{
		DiscardSprites();
		Array.Clear(_runs, 0, _runs.Length);
		foreach (var sampler in _samplerStates) sampler?.Dispose();
		Array.Clear(_samplerStates, 0, _samplerStates.Length);
		foreach (var blend in _blends.Values) blend.Dispose();
		_blends.Clear();
		_layout?.Dispose();
		_spriteVS?.Dispose();
		_screenVS?.Dispose();
		_spritePS?.Dispose();
		_effectPS?.Dispose();
		_screenPS?.Dispose();
		_rasterizer?.Dispose();
		_instanceBuffer?.Dispose();
		_constants?.Dispose();
		_first = 0;
	}

	private SamplerState GetSampler(ImageFilter filter, Style style)
	{
		if (filter == ImageFilter.Default) filter = _scene._DefaultImageFilter;
		if (filter == ImageFilter.Default) filter = ImageFilter.Linear;
		if (style == Style.None || style == Style.TileXY_INV) style = Style.Stretch;
		int index = (int)style * 3 + (int)filter;
		if (_samplerStates[index] != null) return _samplerStates[index];
		TextureAddressMode u = TextureAddressMode.Mirror, v = TextureAddressMode.Mirror;
		if (style == Style.Zoom) u = v = TextureAddressMode.Border;
		if (style == Style.TileXY || style == Style.Tile_X_INVY) u = TextureAddressMode.Wrap;
		if (style == Style.TileXY || style == Style.Tile_INVX_Y) v = TextureAddressMode.Wrap;
		return _samplerStates[index] = SamplerState.FromDescription(_device, new SamplerDescription
		{
			Filter = filter switch
			{
				ImageFilter.Point => Filter.MinMagMipPoint,
				ImageFilter.Anisotropic => Filter.Anisotropic,
				_ => Filter.MinMagMipLinear
			},
			AddressU = u, AddressV = v, AddressW = TextureAddressMode.Clamp,
			ComparisonFunction = Comparison.Never, MaximumAnisotropy = 16, MaximumLod = float.MaxValue
		});
	}

	private BlendState GetBlend(Blend mode)
	{
		if (_blends.TryGetValue(mode, out var state)) return state;
		BlendOption src = BlendOption.SourceAlpha, dst = BlendOption.InverseSourceAlpha;
		BlendOperation operation = BlendOperation.Add;
		switch (mode)
		{
			case Blend.Shadow:
				src = BlendOption.Zero;
				dst = BlendOption.SourceColor;
				break;
			case Blend.Darkness:
				src = BlendOption.One;
				dst = BlendOption.DestinationColor;
				break;
			case Blend.Add:
			case Blend.Maximum:
			case Blend.Minimum:
				dst = BlendOption.One;
				if (mode == Blend.Maximum) operation = BlendOperation.Maximum;
				if (mode == Blend.Minimum) operation = BlendOperation.Minimum;
				break;
		}
		var desc = new BlendStateDescription();
		desc.RenderTargets[0] = new RenderTargetBlendDescription
		{
			BlendEnable = mode != Blend.None,
			SourceBlend = src, DestinationBlend = dst, BlendOperation = operation,
			SourceBlendAlpha = src, BlendOperationAlpha = operation,
			DestinationBlendAlpha = dst switch
			{
				BlendOption.SourceColor => BlendOption.SourceAlpha,
				BlendOption.DestinationColor => BlendOption.DestinationAlpha,
				_ => dst
			},
			RenderTargetWriteMask = ColorWriteMaskFlags.All
		};
		return _blends[mode] = BlendState.FromDescription(_device, desc);
	}

	private unsafe void UploadParameters(in DrawParameters parameters)
	{
		using var stream = _context.MapSubresource(_constants, MapMode.WriteDiscard, MapFlags.None).Data;
		*(DrawParameters*)stream.DataPointer = parameters;
		_context.UnmapSubresource(_constants, 0);
	}

	private void DrawScreen(ImageTexture source, Color color)
	{
		UploadParameters(new DrawParameters
		{
			Tint = ToVector(color), Values = new Vector4(source == null ? 0 : 1, source?.Encoding ?? 0, 0, 0)
		});
		_context.InputAssembler.InputLayout = null;
		_context.VertexShader.Set(_screenVS);
		_context.PixelShader.Set(_screenPS);
		_context.OutputMerger.BlendState = null;
		if (source != null) _context.PixelShader.SetShaderResource(source.View, 0);
		_context.Draw(3, 0);
		if (source != null) _context.PixelShader.SetShaderResource(null, 0);
		_context.InputAssembler.InputLayout = _layout;
		_context.VertexShader.Set(_spriteVS);
	}

	private void UnmapSprites()
	{
		if (_mapped == null) return;
		_context.UnmapSubresource(_instanceBuffer, 0);
		_mapped.Dispose();
		_mapped = null;
		_instances = IntPtr.Zero;
	}

	private void DiscardSprites()
	{
		UnmapSprites();
		for (int i = 0; i < _runCount; i++)
		{
			var run = _runs[i];
			Array.Clear(run.Views, 0, run.Slots);
			run.Mask = null;
			run.Slots = run.Count = 0;
		}
		_runCount = _count = 0;
	}

	private static bool SameBindings<T>(T[] current, T[] previous, int count) where T : class
	{
		for (int i = 0; i < count; i++)
			if (!ReferenceEquals(current[i], previous[i])) return false;
		return true;
	}

	private void FlushSprites()
	{
		if (_runCount == 0) return;
		UnmapSprites();
		// Compare only within this submission. Readbacks, screen draws and resets
		// outside it may change any of these bindings or overwrite the constants.
		SpriteRun previous = null;
		PixelShader shader = null;
		try
		{
			for (int i = 0; i < _runCount; i++)
			{
				var run = _runs[i];
				if (run.Count == 0) continue;
				if (previous == null || !run.Parameters.Matches(previous.Parameters))
					UploadParameters(run.Parameters);
				if (previous == null || run.Blend != previous.Blend)
					_context.OutputMerger.BlendState = GetBlend(run.Blend);
				var ps = (run.Parameters.Effects & ~TEffect.Effect_Mask) == 0 ? _spritePS : _effectPS;
				if (ps != shader)
				{
					_context.PixelShader.Set(ps);
					shader = ps;
				}
				bool moreSlots = previous == null || previous.Slots < run.Slots;
				if (moreSlots || !SameBindings(run.Views, previous.Views, run.Slots))
					_context.PixelShader.SetShaderResources(run.Views, 0, run.Slots);
				if (moreSlots || !SameBindings(run.Samplers, previous.Samplers, run.Slots))
					_context.PixelShader.SetSamplers(run.Samplers, 0, run.Slots);
				if (run.Mask != null)
				{
					if (previous == null || run.Mask != previous.Mask)
						_context.PixelShader.SetShaderResource(run.Mask, MaskSlot);
					if (previous == null || run.MaskSampler != previous.MaskSampler)
						_context.PixelShader.SetSampler(run.MaskSampler, MaskSlot);
				}
				SetClip(run.Clip);
				_context.DrawInstanced(4, run.Count, 0, _first);
				_first += run.Count;
				DXScene.NDrawCalls++;
				DXScene.NObjectDrawn += run.Count;
				previous = run;
			}
			if (_first == MaxObjectBatch) _first = 0;
		}
		finally
		{
			DiscardSprites();
		}
	}

	private static Vector3 Rgb(float[] row) => new Vector3(row[0], row[1], row[2]);
	private static Vector4 ToVector(Color color) => new Vector4(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);

	private static Vector4 TextureBounds(DXObject obj, DXImage image, ImageTexture texture, out Vector2 scaleUV)
	{
		scaleUV = new Vector2(1, 1);
		var state = obj._State;
		if (state._ImageStyle == Style.Stretch || state._ImageStyle == Style.None)
		{
			if (!state._ImageArea.HasValue) return new Vector4(0, 0, 1, 1);
			RectangleF area = state._ImageArea.Value;
			var size = image.Size;
			// Only replace division by exact binary reciprocals. Logical DDS sizes
			// may differ from the resident mip on feature level 10.
			if (texture.AtlasScale.X != 0 && size == texture.Size)
			{
				scaleUV = texture.AtlasScale;
				return new Vector4(area.Left, area.Top, area.Right, area.Bottom);
			}
			return new Vector4(area.Left / size.Width, area.Top / size.Height, area.Right / size.Width, area.Bottom / size.Height);
		}
		if (state._ImageStyle == Style.Zoom)
		{
			float x = obj.Width / image.Width, y = obj.Height / image.Height;
			float scale = Math.Min(x, y);
			float u = (1 - x / scale) / 2, v = (1 - y / scale) / 2;
			return new Vector4(u, v, 1 - u, 1 - v);
		}
		PointF offset = state._TileOffset;
		if (obj._Parent != null && obj.TileAligned)
		{
			offset.X += obj.X + obj._Parent.X;
			offset.Y += obj.Y + obj._Parent.Y;
		}
		float width = state._TileSize.Width == 0 ? image.Width : state._TileSize.Width;
		float height = state._TileSize.Height == 0 ? image.Height : state._TileSize.Height;
		return new Vector4(offset.X / width, offset.Y / height, (offset.X + state.Width) / width, (offset.Y + state.Height) / height);
	}

	void IDXRenderer.DrawObject(DXObject obj)
	{
		if (_clip.Width <= 0 || _clip.Height <= 0) return;
		DXImage image = obj._State._Image;
		if (!(image?.GPUTexture is ImageTexture texture) || texture == _target) return;
		Blend blend = obj._BlendMode;
		if (blend == Blend.Light)
		{
			if (!_scene.DrawingIlumination) return;
			blend = _scene.GlobalLightUseMaxValue ? Blend.Maximum : Blend.Add;
		}
		if (blend == Blend.LightAndBright) blend = Blend.Add;
		if (blend == Blend.GlobalIlumination) blend = Blend.Shadow;
		var sampler = GetSampler(obj._ImageFilter, obj._State._ImageStyle);
		var mask = obj._MaskImage?.GPUTexture as ImageTexture;
		bool hasEffect = obj != _scene._OIlumination && (obj._ShaderEffect != null || obj.SoftBorderFilter != 0 || obj._BlurComputedWithParent != 0);
		if (!hasEffect && mask == null)
		{
			QueueSprite(obj, image, texture, sampler, blend, _plain, null, null);
			return;
		}
		DrawParameters draw = _plain;
		if (hasEffect) SetEffects(ref draw, obj, image);
		SamplerState maskSampler = null;
		bool bloom = (draw.Effects & TEffect.Effect_BloomFullScreen) != 0;
		if (mask != null)
		{
			if (mask == _target) return;
			// DXScene lends the postprocessing object its auxiliary image for one pass.
			if (bloom) obj._MaskImage = null;
			else draw.Effects |= TEffect.Effect_Mask;
			draw.MaskLuminanceAlpha = mask.Encoding;
			maskSampler = GetSampler(bloom ? ImageFilter.Linear : obj._MaskImageFilter, Style.Stretch);
		}
		else if (bloom) return;

		QueueSprite(obj, image, texture, sampler, blend, draw, mask?.View, maskSampler);
	}

	private unsafe void QueueSprite(DXObject obj, DXImage image, ImageTexture texture, SamplerState sampler,
		Blend blend, in DrawParameters draw, ShaderResourceView mask, SamplerState maskSampler)
	{
		var bounds = TextureBounds(obj, image, texture, out var scale);
		if (_first + _count == MaxObjectBatch) FlushSprites();
		var run = _runCount == 0 ? null : _runs[_runCount - 1];
		int slot = 0;
		if (run != null && blend == run.Blend && mask == run.Mask && maskSampler == run.MaskSampler &&
			_clip == run.Clip && draw.Matches(run.Parameters))
		{
			while (slot < run.Slots && (run.Views[slot] != texture.View || run.Samplers[slot] != sampler)) slot++;
			// Multi-tap effects sample t0. Ordinary and masked sprites can share all 15 sources.
			if (slot == _slotLimit || (slot != 0 && (draw.Effects & ~TEffect.Effect_Mask) != 0)) run = null;
		}
		else run = null;
		if (run == null)
		{
			if (_runCount == _runs.Length) FlushSprites();
			if (_runCount == 0)
			{
				// Only discard on wrap. Never submit a draw while the stream is mapped.
				_mapped = _context.MapSubresource(_instanceBuffer, _first == 0 ? MapMode.WriteDiscard : MapMode.WriteNoOverwrite, MapFlags.None).Data;
				_instances = _mapped.DataPointer;
			}
			run = _runs[_runCount++] ??= new SpriteRun();
			run.Parameters = draw;
			run.Blend = blend;
			run.Clip = _clip;
			run.Mask = mask;
			run.MaskSampler = maskSampler;
			slot = 0;
		}
		if (slot == run.Slots)
		{
			run.Views[slot] = texture.View;
			run.Samplers[slot] = sampler;
			run.Slots++;
		}
		PointF[] corners = obj._InternalPointsObjectAreaToPixelArea4;
		float[][] matrix = obj._ColorMatrix;
		float[] alpha = matrix[3];
		var instance = (Sprite*)_instances + _first + _count;
		instance->TopLeft = corners[0];
		instance->TopRight = corners[1];
		instance->BottomLeft = corners[2];
		instance->BottomRight = corners[3];
		instance->Bounds = bounds;
		instance->UVScale = scale;
		instance->R = Rgb(matrix[0]);
		instance->G = Rgb(matrix[1]);
		instance->B = Rgb(matrix[2]);
		instance->A = new Vector4(alpha[0], alpha[1], alpha[2], alpha[3]);
		instance->TextureId = (uint)slot | texture.Encoding;
		run.Count++;
		_count++;
	}

	private void SetEffects(ref DrawParameters draw, DXObject obj, DXImage image)
	{
		var motion = obj._BlurOffsetComputedWithParent;
		if (obj._BlurComputedWithParent != 0)
			draw.Effects |= motion.IsEmpty ? TEffect.Effect_GaussianBlurr : TEffect.Effect_MotionBlurr;
		if (obj.SoftBorderFilter != 0) draw.Effects |= TEffect.Effect_SoftBorders;
		draw.Blur = new Vector4(obj._BlurComputedWithParent, (float)obj.SoftBorderFilter / Math.Max(image.Width, image.Height), motion.Width, motion.Height);
		if (obj._ShaderEffect == null) return;
		RectangleF area = obj.ImageArea ?? new RectangleF(0, 0, image.Width, image.Height);
		var region = new Vector4(area.X / image.Width, area.Y / image.Height, area.Width / image.Width, area.Height / image.Height);
		switch (obj._ShaderEffect)
		{
			case DXShaderEffect_Bloom bloom:
				float radius = bloom.Width;
				if (bloom.WidthUnit == DXShaderEffect_Bloom.UnitType.ScreenFactor)
					radius *= draw.Resolution.X / Math.Max(1, obj._PixelArea.Width);
				bool horizontal = bloom.Stage == DXShaderEffect_Bloom.TBloomStage.BlurHorizontal;
				if (horizontal || bloom.Stage == DXShaderEffect_Bloom.TBloomStage.BlurVertical)
				{
					draw.Effects |= TEffect.Effect_BlurOnePass;
					draw.Values = new Vector4(horizontal ? radius : 0, horizontal ? 0 : radius, 0, 0);
				}
				else
				{
					draw.Effects |= bloom.Stage == DXShaderEffect_Bloom.TBloomStage.Bloom ? TEffect.Effect_BloomFullScreen : TEffect.Effect_Bloom;
					draw.Values = new Vector4(radius, bloom.BloomIntensity, bloom.OriginalColorIntensity, bloom.MinLuminance);
					draw.Aux.X = bloom.FactorSaturation;
				}
				break;
			case DXShaderEffect_Vanish vanish:
				draw.Effects |= TEffect.Effect_Vanish;
				draw.Values = new Vector4(vanish.Direction.X, vanish.Direction.Y, vanish.FactorWidth, 0);
				draw.Aux = new Vector4(vanish.StartOpacity, vanish.EndOpacity, 0, 0);
				break;
			case DXShaderEffect_Shadow shadow:
				draw.Effects |= TEffect.Effect_Shadow;
				draw.Values = new Vector4(1 - shadow.FactorFixedBottom, 1 - shadow.FactorHeight, shadow.FactorHorizontal, shadow.ImageScale);
				draw.Aux = region;
				break;
			case DXShaderEffect_ReplaceColor replace:
				draw.Effects |= TEffect.Effect_ReplaceColor;
				draw.Tint = ToVector(replace.SourceColor);
				draw.Aux = ToVector(replace.TargetColor);
				draw.Values.X = replace.Factor;
				break;
			case DXShaderEffect_Border border:
				draw.Effects |= TEffect.Effect_Border;
				draw.Tint = ToVector(border.Color);
				draw.Aux = new Vector4(region.X, region.Y, area.Right / image.Width, area.Bottom / image.Height);
				if (border.Unit == DXShaderEffect_Border.TBorderUnit.InObjectPercentaje)
				{
					float factor = border.Width / (obj.MaxDimension * 10000f);
					draw.Values.X = factor * obj.Width * region.Z;
					draw.Values.Y = factor * obj.Height * region.W;
				}
				else
				{
					draw.Values.X = border.Width * region.Z / Math.Max(1, obj._PixelArea.Width);
					draw.Values.Y = border.Width * region.W / Math.Max(1, obj._PixelArea.Height);
				}
				draw.Values.Z = border.Type == DXShaderEffect_Border.TBorderType.Frame ? 0 : border.Type == DXShaderEffect_Border.TBorderType.Inside ? -1 : 1;
				draw.Values.W = draw.Values.Z * 0.5f;
				break;
			case DXShaderEffect_ColorKey key:
				draw.Effects |= TEffect.Effect_ColorKey;
				draw.Tint = ToVector(key.Color);
				draw.Values = new Vector4(key.FactorColor, key.FactorSmoothBlend, 0, 0);
				break;
			case DXShaderEffect_Water water:
				draw.Effects |= TEffect.Effect_Water;
				float time = (float)(_scene.VirtualTime + (water.RandomOffsetTime ? obj.GetHashCode() % 5000 : water.OffsetTime));
				draw.Values = new Vector4(time * water.Speed * region.Z * 0.0004f, water.Frequency * 8 / region.Z,
					region.Z * water.Amplitud * 0.008f, region.Y + water.FactorVerticalArea * region.W);
				draw.Aux = new Vector4(water.Scaling.Width, water.Scaling.Height, 0, 0);
				draw.Tint = region;
				break;
		}
	}
}
