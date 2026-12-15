namespace TABMP.Rendering;

internal sealed unsafe partial class Dx11Sprites
{
	// SM4: texture resources must be indexed statically. Only the inexpensive sprite path selects
	// between atlases; multipass and multi-tap effects use t0 plus the optional engine mask at t8.
	private const string ShaderSource = @"
Texture2D image0 : register(t0);
Texture2D image1 : register(t1);
Texture2D image2 : register(t2);
Texture2D image3 : register(t3);
Texture2D image4 : register(t4);
Texture2D image5 : register(t5);
Texture2D image6 : register(t6);
Texture2D image7 : register(t7);
Texture2D maskImage : register(t8);
SamplerState imageFilter : register(s0);
SamplerState maskFilter : register(s1);

struct InstanceData
{
    float4 originX : TEXCOORD0;
    float4 yInset : TEXCOORD1;
    float4 atlas : TEXCOORD2;
    float4 uv : TEXCOORD3;
    float4 red : TEXCOORD4;
    float4 green : TEXCOORD5;
    float4 blue : TEXCOORD6;
    float4 bias : TEXCOORD7;
    float4 info : TEXCOORD8;
    float4 blur : TEXCOORD9;
    float4 fx : TEXCOORD10;
    float4 a : TEXCOORD11;
    float4 b : TEXCOORD12;
};

struct PixelData
{
    float4 pos : SV_Position;
    float2 local : TEXCOORD0;
    nointerpolation float2 inset : TEXCOORD1;
    nointerpolation float4 atlas : TEXCOORD2;
    nointerpolation float4 uv : TEXCOORD3;
    nointerpolation float3 red : TEXCOORD4;
    nointerpolation float3 green : TEXCOORD5;
    nointerpolation float3 blue : TEXCOORD6;
    nointerpolation float4 bias : TEXCOORD7;
    nointerpolation float4 info : TEXCOORD8;
    nointerpolation float4 blur : TEXCOORD9;
    nointerpolation float4 fx : TEXCOORD10;
    nointerpolation float4 a : TEXCOORD11;
    nointerpolation float4 b : TEXCOORD12;
};

PixelData SpriteVS(InstanceData i, uint vertex : SV_VertexID)
{
    PixelData o;
    float2 q = float2(vertex & 1, vertex >> 1);
    float2 axisX = i.originX.zw, axisY = i.yInset.xy;
    o.b = i.b;
    if (i.fx.x == 1) // Border. Expand outside the source quad so an outer outline is not clipped.
    {
        float2 size = float2(length(axisX * i.b.xy), length(axisY * i.b.xy));
        o.b.xy = i.fx.w == 0 ? i.fx.z / max(size, 0.001) : i.fx.z * 0.01;
        if (i.fx.y == 1) q += (2 * q - 1) * o.b.xy;
    }
    if (i.fx.x == 5) // Bloom width, relative to object or full screen
    {
        float2 extent = float2(length(axisX), length(axisY));
        o.b.zw = i.fx.w == 0 ? i.fx.z : 2 * i.fx.z / max(extent, 0.00001);
    }
    float2 xy = i.originX.xy + q.x * axisX + q.y * axisY + q.x * q.y * float2(i.red.w, i.green.w);
    o.pos = float4(xy, 0, 1);
    o.local = q;
    o.inset = min(i.yInset.zw, i.atlas.zw * 0.5);
    o.atlas = i.atlas;
    o.uv = i.uv;
    o.red = i.red.xyz;
    o.green = i.green.xyz;
    o.blue = i.blue.xyz;
    o.bias = i.bias;
    o.info = i.info;
    o.blur = i.blur;
    o.fx = i.fx;
    o.a = i.a;
    return o;
}

static const uint Native = 1, Masked = 2, AtlasTile = 4, MirrorX = 8, MirrorY = 16, HardwareTile = 32;

float2 TexCoord(PixelData p, float2 q, uint flags)
{
    float2 uv = p.uv.xy + q * p.uv.zw;
    if (flags & HardwareTile) return uv;
    if (flags & AtlasTile)
    {
        float2 mirrored = 1 - abs(frac(uv * 0.5) * 2 - 1);
        uv = frac(uv);
        if (flags & MirrorX) uv.x = mirrored.x;
        if (flags & MirrorY) uv.y = mirrored.y;
    }
    return p.atlas.xy + clamp(uv * p.atlas.zw, p.inset, p.atlas.zw - p.inset);
}

// All render targets use premultiplied source-over, while uploaded BGRA bitmaps are straight.
// DXVision's last color row holds an additive RGB bias and the inherited opacity separately.
float4 Composite(PixelData p, float4 c, bool premultiplied)
{
    float3 rgb = c.r * p.red + c.g * p.green + c.b * p.blue;
    float opacity = saturate(p.bias.a);
    float alpha = saturate(c.a * opacity);
    if (p.info.y == 1) return float4(lerp(1, saturate(rgb + p.bias.rgb), opacity), 1); // ambient map
    if (p.info.y == 3) return float4(0, 0, 0, alpha); // silhouette
    rgb = premultiplied ? clamp(rgb + p.bias.rgb * c.a, 0, c.a) * opacity : saturate(rgb + p.bias.rgb) * alpha;
    if (p.info.y == 2) rgb += 1 - alpha; // neutral transparent pixels for MIN
    return float4(rgb, alpha * p.info.z);
}

float4 SpritePS(PixelData p) : SV_Target
{
    uint flags = (uint)p.info.w;
    float2 uv = TexCoord(p, p.local, flags);
    // Derivatives precede tile wrapping and resource selection. Otherwise seams select the lowest mip.
    float2 scaleUV = p.uv.zw * p.atlas.zw;
    float2 dx = ddx(p.local) * scaleUV, dy = ddy(p.local) * scaleUV;
    float4 c;
    [branch] switch ((uint)p.info.x)
    {
        case 1: c = image1.SampleGrad(imageFilter, uv, dx, dy); break;
        case 2: c = image2.SampleGrad(imageFilter, uv, dx, dy); break;
        case 3: c = image3.SampleGrad(imageFilter, uv, dx, dy); break;
        case 4: c = image4.SampleGrad(imageFilter, uv, dx, dy); break;
        case 5: c = image5.SampleGrad(imageFilter, uv, dx, dy); break;
        case 6: c = image6.SampleGrad(imageFilter, uv, dx, dy); break;
        case 7: c = image7.SampleGrad(imageFilter, uv, dx, dy); break;
        default: c = image0.SampleGrad(imageFilter, uv, dx, dy); break;
    }
    return Composite(p, c, (flags & Native) != 0);
}

struct Gradients { float2 dx; float2 dy; };

// Filter taps in premultiplied space, including masks and partially transparent atlas edges.
float4 Fetch(PixelData p, float2 q, Gradients g)
{
    uint flags = (uint)p.info.w;
    float4 c = image0.SampleGrad(imageFilter, TexCoord(p, q, flags), g.dx, g.dy);
    if (!(flags & Native)) c.rgb *= c.a;
    return c;
}

float Coverage(PixelData p, float2 q, Gradients g)
{
    return all(q >= 0) && all(q <= 1) ? Fetch(p, q, g).a : 0;
}

float4 Outline(PixelData p, float2 q, Gradients g, float4 c)
{
    float2 radius = p.b.xy;
    float4 ink = float4(p.a.rgb * p.a.a, p.a.a);
    if (p.fx.y == 2) return any(min(q, 1 - q) <= radius) ? ink + c * (1 - ink.a) : c;
    bool outside = p.fx.y == 1;
    if (any(q < 0) || any(q > 1)) c = 0;
    float a = c.a;
    [unroll] for (int j = 0; j < 8; ++j)
    {
        float angle = 0.7853981634 * j;
        float tap = Coverage(p, q + radius * float2(cos(angle), sin(angle)), g);
        a = outside ? max(a, tap) : min(a, tap);
    }
    if (outside) return c + ink * (a - c.a);
    return float4(lerp(c.rgb, ink.rgb * c.a, (c.a - a) / max(c.a, 0.00001) * ink.a), c.a);
}

float4 Filtered(PixelData p, float2 q, float2 onePixel, Gradients g)
{
    float4 c = Fetch(p, q, g);
    float2 motion = p.blur.yz * onePixel;
    [branch] if (p.blur.x > 0 || any(motion != 0))
    {
        float2 r = p.blur.x * onePixel;
        float2 u = float2(r.x, 0) + motion * 0.5;
        float2 v = float2(0, r.y) + motion * 0.25;
        c = c * 4 + 2 * (Fetch(p, q + u, g) + Fetch(p, q - u, g) + Fetch(p, q + v, g) + Fetch(p, q - v, g));
        c += Fetch(p, q + u + v, g) + Fetch(p, q - u - v, g) + Fetch(p, q + u - v, g) + Fetch(p, q - u + v, g);
        c *= 0.0625;
    }
    return c;
}

float Luma(float3 rgb) { return dot(rgb, float3(0.3086, 0.6094, 0.0820)); }

float4 Bloom(PixelData p, float2 q, Gradients g, float4 original, float4 auxiliary)
{
    // DXScene supplies two reduced-size ping-pong targets followed by the untouched image and
    // the second target in the mask slot. Stage zero is the standalone object effect.
    int stage = (int)p.fx.y;
    float3 glow = auxiliary.rgb;
    [branch] if (stage != 3)
    {
        float2 direction = stage == 1 ? float2(1, 0) : stage == 2 ? float2(0, 1) : p.b.xy;
        float2 delta = p.b.zw * direction * 0.25;
        float4 sum = 0;
        [unroll] for (int j = -4; j <= 4; ++j)
        {
            float4 tap = Fetch(p, q + delta * j, g);
            if (stage != 2) tap.rgb *= smoothstep(p.a.y, p.a.y + 0.1, Luma(tap.rgb));
            sum += tap * (5 - abs(j));
        }
        sum *= 0.04;
        if (stage != 0) return sum;
        glow = sum.rgb;
    }
    glow = lerp(Luma(glow), glow, p.a.w);
    return float4(original.rgb * p.a.z + glow * p.a.x, original.a);
}

float4 EffectPS(PixelData p) : SV_Target
{
    uint flags = (uint)p.info.w;
    int kind = (int)p.fx.x;
    float2 q = p.local;
    float2 dx = ddx(q), dy = ddy(q);
    float2 onePixel = max(sqrt(dx * dx + dy * dy), 0.000001);
    Gradients g;
    g.dx = dx * p.uv.zw * p.atlas.zw;
    g.dy = dy * p.uv.zw * p.atlas.zw;
    float4 maskValue = 1;
    [branch] if (flags & Masked) maskValue = maskImage.SampleGrad(maskFilter, q, dx, dy);
    if (kind == 3) // Water / animated fabric, in scene time, not wall time
    {
        float2 phase = q.yx * p.a.yx * p.fx.z * 12.5663706 + p.fx.y * float2(2.2, -1.7);
        float envelope = saturate((p.a.z - q.y) / max(p.a.z, 0.00001));
        q += sin(phase) * float2(0.012, 0.006) * p.fx.w * envelope;
    }
    float4 c = Filtered(p, q, onePixel, g);
    [branch] if (kind == 1) c = Outline(p, q, g, c);
    else if (kind == 2 || kind == 4)
    {
        float distanceRGB = length(c.rgb / max(c.a, 0.00001) - p.a.rgb);
        if (kind == 2) c *= smoothstep(p.fx.y, p.fx.y + max(0.00001, p.fx.z * p.fx.y), distanceRGB);
        else c.rgb = lerp(p.b.rgb * c.a, c.rgb, smoothstep(0, max(0.00001, p.fx.y), distanceRGB));
    }
    else if (kind == 5) c = Bloom(p, q, g, c, maskValue);
    else if (kind == 6)
    {
        float projection = dot(q - 0.5, p.a.xy) / max(dot(abs(p.a.xy), float2(1, 1)), 0.00001) + 0.5;
        c *= lerp(p.a.z, p.a.w, smoothstep(1 - max(0.00001, p.fx.y), 1, projection));
    }
    if (p.blur.w > 0)
    {
        float2 edge = min(p.local, 1 - p.local) / onePixel;
        c *= saturate(min(edge.x, edge.y) / p.blur.w);
    }
    if (kind != 5 || p.fx.y != 3) c *= maskValue.a;
    return Composite(p, c, true);
}
";
}
