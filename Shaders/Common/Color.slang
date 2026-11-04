// Color space conversions
module Color;

// Exact sRGB transfer functions (IEC 61966-2-1)
public float3 srgbToLinear(float3 c)
{
    return select(c <= 0.04045, c / 12.92, pow((c + 0.055) / 1.055, 2.4));
}

public float3 linearToSrgb(float3 c)
{
    return select(c <= 0.0031308, c * 12.92, 1.055 * pow(c, 1.0 / 2.4) - 0.055);
}

// RGBA8 packed with R in the lowest byte (VRageMath.Color.PackedValue)
public float4 unpackRgba8(uint packed)
{
    return float4(packed & 0xFF, (packed >> 8) & 0xFF, (packed >> 16) & 0xFF, packed >> 24) / 255.0;
}

// Stock paint (PixelUtilsMaterials.hlsli ColorizeGray, as Scene/Model.slang colorizeGray) for passes that shade model
// materials outside Model.slang (ray-traced reflection hits). Named apart from Model.slang's local helpers.
float3 paintHsvToRgb(float3 hsv)
{
    float4 k = float4(1.0, 2.0 / 3.0, 1.0 / 3.0, 3.0);
    float3 p = abs(frac(hsv.xxx + k.xyz) * 6.0 - k.www);
    return hsv.z * lerp(k.xxx, saturate(p - k.xxx), hsv.y);
}

float3 paintRgbToHsv(float3 rgb)
{
    float4 k = float4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
    float4 p = lerp(float4(rgb.bg, k.wz), float4(rgb.gb, k.xy), step(rgb.b, rgb.g));
    float4 q = lerp(float4(p.xyw, rgb.r), float4(rgb.r, p.yzx), step(p.x, rgb.r));
    float d = q.x - min(q.w, q.y);
    return float3(abs(q.z + (q.w - q.y) / (6.0 * d + 1.0e-10)), d / (q.x + 1.0e-10), q.x);
}

public float3 paintColorizeGray(float3 texel, float3 hsvMask, float coloring)
{
    if (coloring <= 0.0)
        return texel;
    float3 srgb = lerp(texel * 12.92, pow(abs(texel), 1.0 / 2.4) * 1.055 - 0.055, step(0.0031308, texel));
    float3 hsv = paintRgbToHsv(srgb);
    hsv.xy = 0;
    float3 painted = paintHsvToRgb(saturate(hsv + hsvMask));
    float3 linearPainted = lerp(painted / 12.92, pow((abs(painted) + 0.055) / 1.055, 2.4), step(0.04045, painted));
    return lerp(texel, linearPainted, coloring);
}
