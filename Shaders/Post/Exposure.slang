// Auto exposure, a port of stock Postprocess/EyeAdaptation (UpdateHistogram.hlsl + EyeAdaptation.hlsl) driven by the
// world's MyPostprocessSettings: one 16x16 workgroup samples the HDR scene on a grid (stock: the half-resolution
// scene), builds the 64-bin log2-luminance histogram (sky pixels weighted by HistogramSkyboxFactor, optional
// screen-centre priority, integer weights as in stock), takes the arithmetic mean luminance of the
// [HistogramFilterMin, HistogramFilterMax] band, clamps it to the eye-adaptation brightness range, converts it with
// CalculateExposure (LuminanceKeyValueCendos) and adapts the previous exposure over time (EyeAdaptationSpeedUp/Down).
// With eye adaptation off it uses the constant-luminance path (ConstantExposure.hlsl).
//
// State (persistent buffer): x = linear exposure for the composite (x user ExposureScale), y = adapted log2
// exposure, z = 1 once initialised, w = filtered average luminance (diagnostics).

import Common.Bindless;
import Common.Oit;

struct ExposureParams
{
    float4 histogramScaleOffset; // stock: 1/(max-min), -min/(max-min), max-min, min (log2)
    float minBrightness;         // 2^MinEyeAdaptationLogBrightness
    float maxBrightness;         // 2^MaxEyeAdaptationLogBrightness
    float minFilter;             // HistogramFilterMin / 100
    float maxFilter;             // HistogramFilterMax / 100
    float skyboxFactor;          // HistogramSkyboxFactor
    float luminanceExposure;
    float constantLuminance;
    float frameTimeDelta;        // seconds
    float speedUp;
    float speedDown;
    float userScale;             // plugin ExposureScale
    uint eyeAdaptation;
    uint prioritizeCenter;
    uint sceneTexture;
    uint depthTexture;
    uint oitAccum;      // weighted OIT targets (0 = none): stock measures after the transparency resolve, so bright
    uint oitReveal;     // particles (fireworks, explosions) drive the eye adaptation
    uint pad0;
    uint pad1;
    uint pad2;
};

struct PushConstants
{
    ExposureParams* params;
    float4* state;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

static const uint BinCount = 64;
static const uint GridX = 160; // samples across the screen (stock: every half-resolution pixel)
static const uint GridY = 90;

groupshared uint histogram[BinCount];

float luminanceKeyValueCendos(float avgLuminance)
{
    float krawczyk = 1.03 - 2.0 / (2.0 + log10(avgLuminance + 1.0));
    return lerp(krawczyk, 1.0, saturate(avgLuminance * 2.0));
}

float calculateExposure(float avgLuminance, float exposure)
{
    float avg = max(avgLuminance, 0.0001);
    float linearExposure = luminanceKeyValueCendos(avg) / avg;
    return log2(max(linearExposure, 0.0001)) + exposure;
}

[shader("compute")]
[numthreads(16, 16, 1)]
void exposureMain(uint3 threadId : SV_GroupThreadID, uint threadIndex : SV_GroupIndex)
{
    ExposureParams p = *push.params;
    if (threadIndex < BinCount)
        histogram[threadIndex] = 0;
    GroupMemoryBarrierWithGroupSync();

    if (p.eyeAdaptation != 0)
    {
        for (uint y = threadId.y; y < GridY; y += 16)
        {
            for (uint x = threadId.x; x < GridX; x += 16)
            {
                float2 uv = (float2(x, y) + 0.5) / float2(GridX, GridY);
                float3 color = sampleTextureLevel(p.sceneTexture, SamplerSlot.LinearClamp, uv, 0.0).rgb;
                if (p.oitAccum != 0u)
                {
                    float4 accum = sampleTextureLevel(p.oitAccum, SamplerSlot.LinearClamp, uv, 0.0);
                    float reveal = saturate(sampleTextureLevel(p.oitReveal, SamplerSlot.LinearClamp, uv, 0.0).r);
                    color = color * reveal + oitAverage(accum) * (1.0 - reveal);
                }
                float depth = sampleTextureLevel(p.depthTexture, SamplerSlot.PointClamp, uv, 0.0).r;
                float luminance = dot(color, float3(0.2126, 0.7152, 0.0722));

                uint weight = 1;
                if (p.prioritizeCenter != 0)
                {
                    float2 d = abs(uv - 0.5);
                    float pixelWeight = 1.0 - dot(d, d);
                    weight = uint(pixelWeight * pixelWeight * 100.0);
                }
                // Stock: `weight *= depthWeight` on a uint, so the skybox factor truncates (0.25 x 1 -> 0).
                weight = uint(float(weight) * (depth > 0.0 ? 1.0 : p.skyboxFactor));
                if (weight == 0)
                    continue;

                float relativeBin = saturate(log2(max(luminance, 1e-8)) * p.histogramScaleOffset.x +
                                             p.histogramScaleOffset.y);
                InterlockedAdd(histogram[uint(relativeBin * float(BinCount - 1))], weight);
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();
    if (threadIndex != 0)
        return;

    float4 state = *push.state;
    float desired;
    float average = p.constantLuminance;
    if (p.eyeAdaptation != 0)
    {
        float total = 0.0;
        for (uint i = 0; i < BinCount; i++)
            total += float(histogram[i]);
        total = max(total, 1.0);

        float2 sumMin = 0.0;
        float2 sumMax = 0.0;
        for (uint i = 0; i < BinCount; i++)
        {
            float percentage = float(histogram[i]) / total;
            float logLuminance = float(i) / float(BinCount - 1) * p.histogramScaleOffset.z + p.histogramScaleOffset.w;
            float luminance = exp2(logLuminance);
            float percentageMin = min(percentage, p.minFilter - sumMin.y);
            float percentageMax = min(percentage, p.maxFilter - sumMax.y);
            sumMin += float2(luminance * percentageMin, percentageMin);
            sumMax += float2(luminance * percentageMax, percentageMax);
        }
        sumMin.y = max(sumMin.y, 0.0001);
        float2 filtered = sumMax - sumMin;
        average = clamp(filtered.x / max(filtered.y, 0.0001), p.minBrightness, p.maxBrightness);
        desired = calculateExposure(average, p.luminanceExposure);

        float last = state.z != 0.0 ? state.y : desired;
        float delta = desired - last;
        float speed = delta < 0.0 ? p.speedUp : p.speedDown;
        state.y = last + delta * (1.0 - exp2(-p.frameTimeDelta * speed));
    }
    else
    {
        state.y = calculateExposure(p.constantLuminance, p.luminanceExposure);
    }
    state.x = clamp(exp2(state.y) * p.userScale, 0.001, 64.0);
    state.z = 1.0;
    state.w = average;
    *push.state = state;
}
