// Phase 6 ray-traced reflections: one mirror reflection ray per glossy pixel (fullscreen pass after the opaque scene,
// before the composite). Hits are shaded from the hit triangle's material (RtGeometry: interpolated normal through the
// instance transform, ColorMetal texture) with the sun (one shadow ray on High) and the ambient floor; misses and
// terrain hits use the environment probe/skybox along the ray. The composite blends it over the probe reflection by
// gloss. rgb: reflected radiance, a: 1 where traced. Only compiled with RAY_TRACING.

import Common.Bindless;
import Common.Environment;
import Common.Lighting;
import Common.RtReflect;

struct PushConstants
{
    FrameConstants* frame;
    uint depthTexture;
    uint gbufferTexture;
    uint shadowRays;    // 1: shadow ray at the hit (High)
    float minGloss;     // surfaces below this gloss keep the probe (0.5; Low: 0.7)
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

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    FrameConstants* frame = push.frame;
    uint width, height;
    textures[NonUniformResourceIndex(push.depthTexture)].GetDimensions(width, height);
    int2 pixel = min(int2(input.uv * float2(width, height)), int2(width - 1, height - 1));
    float depth = textures[NonUniformResourceIndex(push.depthTexture)].Load(int3(pixel, 0)).r;
    // Debug view 36: primary camera rays through the hit shading, sky pixels included (see Post/Composite.slang).
    int debugView = (int)frame->colorizeHsv.w;
    if ((debugView >= 36 && debugView <= 42) && frame->tlas != 0)
    {
        float2 primaryUv = (float2(pixel) + 0.5) / float2(width, height); // sky pixels too
        float4 farClip = float4(primaryUv * 2.0 - 1.0, 0.5, 1.0);
        float4 farWorld = float4(dot(farClip, frame->invViewProj0), dot(farClip, frame->invViewProj1),
                                 dot(farClip, frame->invViewProj2), dot(farClip, frame->invViewProj3));
        return float4(traceReflection(frame, float3(0.0), normalize(farWorld.xyz / farWorld.w), push.shadowRays != 0u),
                      1.0);
    }
    if (depth <= 0.0 || frame->tlas == 0)
        return float4(0.0, 0.0, 0.0, 0.0);
    float4 gbuffer = textures[NonUniformResourceIndex(push.gbufferTexture)].Load(int3(pixel, 0));
    float gloss = gbuffer.w;
    if (gloss < push.minGloss)
        return float4(0.0, 0.0, 0.0, 0.0); // rough: the probe's prefiltered mips are the better answer

    float2 uv = (float2(pixel) + 0.5) / float2(width, height);
    float4 clip = float4(uv * 2.0 - 1.0, depth, 1.0);
    float4 world = float4(dot(clip, frame->invViewProj0), dot(clip, frame->invViewProj1),
                          dot(clip, frame->invViewProj2), dot(clip, frame->invViewProj3));
    float3 position = world.xyz / world.w;
    float3 normal = normalize(gbuffer.xyz * 2.0 - 1.0);
    float3 toCamera = normalize(-position);
    if (dot(normal, toCamera) < 0.0)
        normal = -normal;
    float3 direction = reflect(-toCamera, normal);

    return float4(traceReflection(frame, position + normal * (0.02 + length(position) * 2e-4), direction,
                                  push.shadowRays != 0u, normal), 1.0);
}
