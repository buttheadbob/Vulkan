// HDR10 output (Phase 6): the linear BT.709 display image (paper white = 1.0, highlights above it, UI composited in
// it) to the BT.2020 / SMPTE ST 2084 (PQ) swapchain. Paper white maps to the user's nits; values are clamped to the
// peak brightness.

import Common.Bindless;

struct PushConstants
{
    uint source;        // bindless slot of the display image
    float paperWhite;   // nits of 1.0
    float peak;         // nits
    float pad;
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
    VertexOutput output;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    output.uv = uv;
    output.position = float4(uv * 2.0 - 1.0, 0.0, 1.0);
    return output;
}

// ITU-R BT.2087 BT.709 -> BT.2020 (linear).
static const float3x3 Bt709ToBt2020 = float3x3(
    0.6274040, 0.3292820, 0.0433136,
    0.0690970, 0.9195400, 0.0113612,
    0.0163916, 0.0880132, 0.8955950);

// SMPTE ST 2084 inverse EOTF: linear nits / 10000 -> PQ code value.
float3 pqEncode(float3 y)
{
    const float m1 = 2610.0 / 16384.0;
    const float m2 = 2523.0 / 4096.0 * 128.0;
    const float c1 = 3424.0 / 4096.0;
    const float c2 = 2413.0 / 4096.0 * 32.0;
    const float c3 = 2392.0 / 4096.0 * 32.0;
    float3 p = pow(saturate(y), m1);
    return pow((c1 + c2 * p) / (1.0 + c3 * p), m2);
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    float3 color = max(sampleTextureLevel(push.source, SamplerSlot.PointClamp, input.uv, 0.0).rgb, 0.0);
    float3 bt2020 = max(mul(Bt709ToBt2020, color), 0.0);
    float3 nits = min(bt2020 * push.paperWhite, push.peak);
    return float4(pqEncode(nits / 10000.0), 1.0);
}
