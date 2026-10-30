// Screen-space ambient occlusion (horizon-style, in the spirit of the stock HBAO pass, which Space
// Engineers enables by default). Half resolution: each pixel reconstructs its camera-relative position from
// the resolved reverse-Z depth and its normal from the G-buffer, then marches 8 rotated directions x 4 steps
// within a world-space radius. The composite blurs it depth-aware and applies it mainly to ambient light.

import Common.Bindless;
import Common.Environment;

struct PushConstants
{
    FrameConstants* frame;
    uint depthTexture;      // resolved reverse-Z scene depth
    uint normalTexture;     // G-buffer: xyz world normal * 0.5 + 0.5, w gloss
    float radius;           // world-space radius (m)
    float bias;             // angle bias (stock HBAO Bias)
    float intensity;
    float pixelScale;       // full-resolution pixels per metre at 1 m view distance
    float2 fullResolution;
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

float3 reconstruct(FrameConstants frame, float2 uv, float depth)
{
    float4 clip = float4(uv * 2.0 - 1.0, depth, 1.0);
    float4 p = float4(dot(clip, frame.invViewProj0), dot(clip, frame.invViewProj1),
                      dot(clip, frame.invViewProj2), dot(clip, frame.invViewProj3));
    return p.xyz / p.w;
}

uint hash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    FrameConstants frame = *push.frame;
    float depth = sampleTextureLevel(push.depthTexture, SamplerSlot.PointClamp, input.uv, 0.0).r;
    if (depth <= 0.0)
        return float4(1.0, 1.0, 1.0, 1.0);

    float3 position = reconstruct(frame, input.uv, depth);
    float viewDistance = max(length(position), 0.05);
    float4 encoded = sampleTextureLevel(push.normalTexture, SamplerSlot.PointClamp, input.uv, 0.0);
    if (dot(encoded.xyz, encoded.xyz) < 0.01)
        return float4(1.0, 1.0, 1.0, 1.0);
    float3 normal = normalize(encoded.xyz * 2.0 - 1.0);
    if (dot(normal, -position) < 0.0)
        normal = -normal;

    // Radius in full-resolution pixels; very distant pixels get a tiny radius and contribute little.
    float radiusPixels = min(push.radius * push.pixelScale / viewDistance, 96.0);
    if (radiusPixels < 1.0)
        return float4(1.0, 1.0, 1.0, 1.0);

    uint2 pixel = uint2(input.position.xy);
    uint seed = hash(pixel.x * 1973u + pixel.y * 9277u);
    float rotation = float(seed & 0xffffu) / 65536.0;
    float jitter = float((seed >> 16) & 0xffffu) / 65536.0;
    float2 invResolution = 1.0 / max(push.fullResolution, float2(1.0, 1.0));
    float radiusSq = push.radius * push.radius;

    const int Directions = 8;
    const int Steps = 4;
    float occlusion = 0.0;
    for (int d = 0; d < Directions; d++)
    {
        float angle = (d + rotation) * (6.2831853 / Directions);
        float2 direction = float2(cos(angle), sin(angle));
        for (int s = 0; s < Steps; s++)
        {
            float2 offset = direction * radiusPixels * ((s + jitter) / Steps);
            float2 sampleUv = input.uv + offset * invResolution;
            if (any(sampleUv < 0.0) || any(sampleUv > 1.0))
                continue;
            float sampleDepth = sampleTextureLevel(push.depthTexture, SamplerSlot.PointClamp, sampleUv, 0.0).r;
            if (sampleDepth <= 0.0)
                continue;
            float3 v = reconstruct(frame, sampleUv, sampleDepth) - position;
            float distanceSq = dot(v, v);
            float cosine = dot(normal, v) * rsqrt(max(distanceSq, 1e-6));
            float falloff = saturate(1.0 - distanceSq / radiusSq);
            occlusion += max(cosine - push.bias, 0.0) * falloff;
        }
    }

    float ao = saturate(1.0 - push.intensity * occlusion / (Directions * Steps));
    return float4(ao, ao, ao, 1.0);
}
