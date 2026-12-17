// HDR bloom prefilter + separable blur. The composite adds the blurred bright pass over the
// scene. Bright-pass threshold is in linear HDR units, so emissive indicators and stars bloom.

import Common.Bindless;
import Common.Oit;

struct PushConstants
{
    uint source;       // bindless slot of the source color target
    float threshold;   // stock BloomLumaThreshold (exposed luminance)
    float2 direction;  // texel-space blur direction
    uint oitAccum;
    uint oitReveal;
    uint exposureTexture; // 1x1 linear exposure (Post/Exposure.slang)
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

struct VertexOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
VertexOutput vertexMain(uint vertexId : SV_VertexID)
{
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    VertexOutput output;
    output.position = float4(uv * 2 - 1, 0, 1);
    output.uv = uv;
    return output;
}

float3 brightPass(float3 color)
{
    float brightness = max(color.r, max(color.g, color.b));
    float knee = max(push.threshold * 0.5, 1.0e-4);
    float soft = clamp(brightness - push.threshold + knee, 0.0, 2.0 * knee);
    soft = soft * soft / (4.0 * knee + 1.0e-4);
    float contribution = max(soft, brightness - push.threshold) / max(brightness, 1.0e-4);
    return color * contribution;
}

float3 blur(float2 uv, float2 direction)
{
    // 9-tap Gaussian, sampled at half resolution by the target size.
    float3 result = sampleTexture(push.source, SamplerSlot.LinearClamp, uv).rgb * 0.227027;
    result += sampleTexture(push.source, SamplerSlot.LinearClamp, uv + direction * 1.384615).rgb * 0.316216;
    result += sampleTexture(push.source, SamplerSlot.LinearClamp, uv - direction * 1.384615).rgb * 0.316216;
    result += sampleTexture(push.source, SamplerSlot.LinearClamp, uv + direction * 3.230769).rgb * 0.070270;
    result += sampleTexture(push.source, SamplerSlot.LinearClamp, uv - direction * 3.230769).rgb * 0.070270;
    return result;
}

float3 sceneColor(float2 uv)
{
    float3 color = sampleTexture(push.source, SamplerSlot.LinearClamp, uv).rgb;
    float4 accum = sampleTexture(push.oitAccum, SamplerSlot.LinearClamp, uv);
    float reveal = saturate(sampleTexture(push.oitReveal, SamplerSlot.LinearClamp, uv).r);
    float3 oitColor = oitAverage(accum);
    float oitAlpha = 1.0 - reveal;
    return color * (1.0 - oitAlpha) + oitColor * oitAlpha;
}

// Stock Postprocess/Bloom/Init.hlsl BrightPass2: four taps around the half-resolution texel; each tap's bloom amount
// is saturate((exposed luminance - BloomLumaThreshold) / 2) and the amounts are multiplied, so only areas bright
// across the whole footprint bloom (no halo from single bright pixels). Output stays unexposed (the composite
// exposes the scene and the bloom together). Not ported: the depth falloff and the G-buffer emissive mask.
[shader("fragment")]
float4 prefilterMain(VertexOutput input) : SV_Target0
{
    float exposure = sampleTextureLevel(push.exposureTexture, SamplerSlot.PointClamp, float2(0.5, 0.5), 0.0).r;
    uint width, height;
    textures[NonUniformResourceIndex(push.source)].GetDimensions(width, height);
    float2 texel = 1.0 / float2(width, height);
    const float2 offsets[4] = { float2(-1.0, 1.0), float2(1.0, 1.0), float2(-1.0, -1.0), float2(1.0, -1.0) };
    float3 colorSum = 0.0;
    float weight = 1.0;
    [unroll]
    for (uint i = 0; i < 4; i++)
    {
        float3 color = sceneColor(input.uv + offsets[i] * texel);
        float luminance = dot(color * exposure, float3(0.2126, 0.7152, 0.0722));
        weight *= saturate((luminance - push.threshold) / 2.0);
        colorSum += color;
    }
    return float4(colorSum / 4.0 * weight, 1.0);
}

[shader("fragment")]
float4 blurHorizontalMain(VertexOutput input) : SV_Target0
{
    return float4(blur(input.uv, push.direction), 1.0);
}

[shader("fragment")]
float4 blurVerticalMain(VertexOutput input) : SV_Target0
{
    return float4(blur(input.uv, push.direction), 1.0);
}
