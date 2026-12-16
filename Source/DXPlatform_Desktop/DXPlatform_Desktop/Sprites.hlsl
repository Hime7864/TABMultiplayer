// Effect_* flags come from DXVision.TEffect. Keep the layout in sync with DrawParameters.
cbuffer Draw : register(b0)
{
    float2 Resolution;
    uint Effects;
    uint MaskLuminanceAlpha;
    float4 Tint;
    float4 Values;
    float4 Aux;
    float4 Blur; // radius, soft edge width, motion.xy
};

Texture2D Images[15] : register(t0);
SamplerState Filters[15] : register(s0);
Texture2D Mask : register(t15);
SamplerState MaskFilter : register(s15);

struct Sprite
{
    float4 top : POSITION0;
    float4 bottom : POSITION1;
    float4 bounds : TEXCOORD0;
    float2 uvScale : TEXCOORD2;
    float3 r : COLOR0;
    float3 g : COLOR1;
    float3 b : COLOR2;
    float4 a : COLOR3;
    uint textureId : TEXCOORD1;
};

struct Pixel
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
    float2 maskUv : TEXCOORD1;
    nointerpolation uint textureId : TEXCOORD2;
    nointerpolation float3 r : COLOR0;
    nointerpolation float3 g : COLOR1;
    nointerpolation float3 b : COLOR2;
    nointerpolation float4 a : COLOR3;
};

Pixel SpriteVS(Sprite sprite, uint vertex : SV_VertexID)
{
    Pixel p;
    float4 row = vertex < 2 ? sprite.top : sprite.bottom;
    float2 xy = (vertex & 1) ? row.zw : row.xy;
    // Integer coordinates already address pixel boundaries in D3D11.
    p.position = float4(xy * float2(2, -2) / Resolution + float2(-1, 1), 0, 1);
    p.maskUv = float2(vertex & 1, vertex >> 1);
    float4 bounds = sprite.bounds * sprite.uvScale.xyxy;
    p.uv = lerp(bounds.xy, bounds.zw, p.maskUv);
    p.textureId = sprite.textureId;
    p.r = sprite.r;
    p.g = sprite.g;
    p.b = sprite.b;
    p.a = sprite.a;
    return p;
}

float4 Transform(Pixel p, float4 color)
{
    return float4(p.r * color.r + p.g * color.g + p.b * color.b, 0) + p.a * color.a;
}

// Two filterable channels replace the packed four-bit luminance and alpha format.
float4 Decode(float4 color, uint id)
{
    return (id & 16) ? color.rrrg : color;
}

float4 Composite(Pixel p, float4 color)
{
    color = Transform(p, color);
    if (Effects & Effect_Mask)
    {
        float4 mask = Mask.Sample(MaskFilter, p.maskUv);
        color.a *= MaskLuminanceAlpha ? mask.g : mask.a;
    }
    return color;
}

// SM4 requires constant texture indices. Compute gradients before diverging by sprite.
float4 SpritePS(Pixel p) : SV_Target
{
    float2 dx = ddx(p.uv), dy = ddy(p.uv);
    float4 color = 0;
    #define SLOT(n) case n: color = Images[n].SampleGrad(Filters[n], p.uv, dx, dy); break;
    [branch] switch (p.textureId & 15)
    {
        SLOT(0) SLOT(1) SLOT(2) SLOT(3) SLOT(4)
        SLOT(5) SLOT(6) SLOT(7) SLOT(8) SLOT(9)
        SLOT(10) SLOT(11) SLOT(12) SLOT(13) SLOT(14)
        default: return 0;
    }
    return Composite(p, Decode(color, p.textureId));
}

// Effect passes use one source texture. All taps share its sampler and encoding.
float4 Tap(Pixel p, float2 uv, float lod)
{
    return Decode(Images[0].SampleLevel(Filters[0], uv, lod), p.textureId);
}

float Lod(float radius)
{
    return log2(max(1.0, radius * Resolution.x));
}

float Hue(float3 rgb)
{
    float hi = max(rgb.r, max(rgb.g, rgb.b));
    float delta = hi - min(rgb.r, min(rgb.g, rgb.b));
    if (delta == 0) return 0;
    if (hi == rgb.r) return (rgb.g - rgb.b) / (6 * delta);
    if (hi == rgb.g) return (2 + (rgb.b - rgb.r) / delta) / 6;
    return (4 + (rgb.r - rgb.g) / delta) / 6;
}

float3 ReplaceHue(float3 rgb)
{
    float factor = saturate(abs(Hue(rgb) - Hue(Tint.rgb)) / max(Values.x, 1e-6));
    float3 target = saturate(abs(frac(Hue(Aux.rgb) + float3(0, 2.0/3, 1.0/3)) * 6 - 3) - 1);
    float hi = max(rgb.r, max(rgb.g, rgb.b));
    float lo = min(rgb.r, min(rgb.g, rgb.b));
    return lerp(lerp(lo, hi, target), rgb, factor);
}

float2 Wave(float2 uv)
{
    float2 f = Values.y * (uv + Values.x);
    return float2(cos(f.x - f.y) * cos(f.y), sin(f.x + f.y) * sin(f.y));
}

float2 Water(float2 uv)
{
    float2 offset = (Wave(uv) - Wave(uv + Tint.z)) * Values.z * Aux.xy;
    if (Values.w == 1) return uv + offset;
    float fade = saturate((Values.w - uv.y) / max(Values.w - Tint.y, 1e-6));
    return lerp(uv, saturate(uv + offset), fade);
}

float4 Shadow(Pixel p)
{
    float2 uv = (p.uv - Aux.xy) / Aux.zw;
    uv = (uv - Values.w * 0.5) / max(Values.w, 1e-6);
    if (uv.y < Values.y || uv.y > 1) return 0;
    if (uv.y < Values.x)
    {
        float t = (uv.y - Values.y) / (Values.x - Values.y);
        uv.y = Values.x * t;
        uv.x -= Values.z * Values.x * (1 - t);
    }
    if (uv.x < 0 || uv.x > 1) return 0;
    return Tap(p, uv * Aux.zw + Aux.xy, 0);
}

float4 Blur2D(Pixel p, float radius, bool bloom)
{
    float stepWidth = radius / 3;
    float lod = Lod(stepWidth);
    if (bloom) lod = round(lod + 0.5);
    float4 sum = 0;
    float total = 0;
    [loop] for (int y = -3; y <= 3; ++y)
    {
        [loop] for (int x = -3; x <= 3; ++x)
        {
            float weight = bloom ? pow(1.5, -abs(x) - abs(y)) : exp(-0.2 * (x*x + y*y));
            float4 sampleColor = Tap(p, p.uv + float2(x, y) * stepWidth, lod);
            if (!bloom || max(sampleColor.r, max(sampleColor.g, sampleColor.b)) >= Values.w)
                sum += weight * sampleColor;
            total += weight;
        }
    }
    return sum / total;
}

float4 BlurAxis(Pixel p)
{
    float2 stepWidth = Values.xy / 9;
    float lod = floor(Lod(max(stepWidth.x, stepWidth.y)));
    float total = 1;
    float4 sum = Tap(p, p.uv, lod);
    [loop] for (int i = 1; i < 9; ++i)
    {
        float weight = pow(1.5, -i);
        sum += weight * (Tap(p, p.uv + i * stepWidth, lod) + Tap(p, p.uv - i * stepWidth, lod));
        total += 2 * weight;
    }
    return sum / total;
}

bool Border(Pixel p, float alpha)
{
    if (Values.z == 0)
        return any(p.uv <= Aux.xy + Values.xy) || any(p.uv >= Aux.zw - Values.xy);
    if (Values.z * alpha >= Values.w) return false;
    float2 stepWidth = Values.xy * 0.5;
    float lod = round(Lod(stepWidth.x / 16) + 0.5);
    [loop] for (int y = -2; y <= 2; ++y)
        [loop] for (int x = -2; x <= 2; ++x)
            if (Values.z * Tap(p, p.uv + float2(x, y) * stepWidth, lod).a > Values.w) return true;
    return false;
}

float4 EffectPS(Pixel p) : SV_Target
{
    float2 uv = (Effects & Effect_Water) ? Water(p.uv) : p.uv;
    float4 color = Decode(Images[0].Sample(Filters[0], uv), p.textureId);
    if (Effects & Effect_ReplaceColor) color.rgb = ReplaceHue(color.rgb);
    if (Effects & Effect_SoftBorders)
    {
        float alpha = color.a;
        [unroll] for (int y = -1; y <= 1; ++y)
            [unroll] for (int x = -1; x <= 1; ++x)
                if (x || y) alpha += Decode(Images[0].Sample(Filters[0], p.uv + float2(x, y) * Blur.y), p.textureId).a;
        color.a = alpha / 9;
    }
    [branch] if (Effects & Effect_GaussianBlurr) color = Blur2D(p, Blur.x, false);
    [branch] if (Effects & Effect_MotionBlurr)
    {
        float4 sum = 0;
        float lod = round(Lod(max(abs(Blur.z), abs(Blur.w))) + 0.5);
        [loop] for (int i = 1; i <= 10; ++i) sum += Tap(p, p.uv - Blur.zw * i, lod);
        color = lerp(color, sum * 0.1, Blur.x);
    }
    if (Effects & Effect_ColorKey)
    {
        float4 difference = abs(color - Tint);
        if (length(difference) <= Values.x)
            color.a = min(color.a, Values.y * max(difference.r, max(difference.g, difference.b)) / max(Values.x, 1e-6));
    }
    [branch] if (Effects & Effect_Shadow) color = Shadow(p);
    [branch] if (Effects & Effect_Bloom)
    {
        float4 glow = Blur2D(p, Values.x, true);
        float grey = dot(glow, float4(0.3, 0.59, 0.11, 1));
        glow = lerp(grey, glow, Aux.x) * Values.y;
        color = Values.z * color * (1 - saturate(glow)) + glow;
    }
    [branch] if (Effects & Effect_BlurOnePass) color = BlurAxis(p);
    if (Effects & Effect_BloomFullScreen)
    {
        float4 glow = Mask.Sample(MaskFilter, p.uv);
        color = Values.z * color + Values.y * saturate((glow - Values.w) / max(1 - Values.w, 1e-6));
    }
    color = Composite(p, color);
    [branch] if (Effects & Effect_Border)
        if (Border(p, color.a)) return Transform(p, Tint);
    if (Effects & Effect_Vanish)
    {
        float2 direction = Values.xy / max(length(Values.xy), 1e-6);
        float t = dot(direction, p.uv - step(direction, 0));
        color.a = min(color.a, lerp(Aux.x, Aux.y, saturate(t / max(Values.z, 1e-6))));
    }
    return color;
}

// Full viewport triangle for letterbox clears and conversion of non-BGRA readbacks.
float4 ScreenVS(uint vertex : SV_VertexID) : SV_Position
{
    return float4(vertex == 1 ? 3 : -1, vertex == 2 ? -3 : 1, 0, 1);
}

float4 ScreenPS(float4 position : SV_Position) : SV_Target
{
    if (Values.x == 0) return Tint;
    return Decode(Images[0].Load(int3(position.xy, 0)), (uint)Values.y);
}
