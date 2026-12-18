// Phase 6 ray-traced diffuse global illumination (one bounce, with emissive light). Low-resolution fullscreen pass after the
// opaque scene: per texel 1/2 cosine-distributed rays are traced from the texel's centre pixel; the radiance of what they hit (sun, emissive
// panels, the ambient at the hit - Common/RtReflect.slang traceRadiance) is compared with what the environment probe already
// contributes along that direction, and only the DIFFERENCE is stored: the probe is a coarse, unshadowed capture of the scene that
// the forward ambient already uses, so the pass corrects it (bounce light the probe misses, emissive glow on nearby walls, ambient
// that real geometry blocks) instead of adding a second ambient term. Misses add nothing. The result is the RAW noisy estimate
// (rgb, signed): Scene/Denoise.slang accumulates and filters it (SvgfDenoiser) and the NEXT frame's forward pass reads that
// (Common/Lighting.slang sampleRtGi). Directions come from a per-texel scrambled R2 low-discrepancy sequence advanced every frame
// (much lower variance than hashed white noise). Only compiled with RAY_TRACING.
// computeMain (default) writes the estimate to a buffer and leaves no thread idle with the checkerboard; fragmentMain is the
// older version (VULKAN_GI_COMPUTE=0).

import Common.Bindless;
import Common.Environment;
import Common.Lighting;
import Common.RtReflect;

struct PushConstants
{
    FrameConstants* frame;
    uint depthTexture;
    uint gbufferTexture;
    uint checkerboard;      // 1: trace half of the texels per frame (alternating), the denoiser carries the others
    uint rays;              // rays per pixel
    uint frameIndex;
    float maxRadiance;      // fireflies are clamped to this per channel
    float blend;            // unused
    uint step;              // full-resolution pixels per target texel (2 half, 4 quarter)
    uint2* output;          // computeMain: width x height texels, four half floats each
    uint width;
    uint height;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

static const float GiRayLength = 250.0;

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

uint giHash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

float4 traceTexel(int2 texel)
{
    FrameConstants* frame = push.frame;
    uint width, height;
    textures[NonUniformResourceIndex(push.depthTexture)].GetDimensions(width, height);
    // The texel's centre pixel (the denoiser reads the same pixel's depth and normal).
    int2 pixel = min(texel * int(push.step) + int(push.step / 2u), int2(width - 1, height - 1));
    float depth = textures[NonUniformResourceIndex(push.depthTexture)].Load(int3(pixel, 0)).r;
    if (depth <= 0.0 || frame->tlas == 0)
        return float4(0.0, 0.0, 0.0, 0.0); // sky: no surface

    float2 uv = (float2(pixel) + 0.5) / float2(width, height);
    float4 clip = float4(uv * 2.0 - 1.0, depth, 1.0);
    float4 world = float4(dot(clip, frame->invViewProj0), dot(clip, frame->invViewProj1),
                          dot(clip, frame->invViewProj2), dot(clip, frame->invViewProj3));
    float3 position = world.xyz / world.w;
    float4 gbuffer = textures[NonUniformResourceIndex(push.gbufferTexture)].Load(int3(pixel, 0));
    if (dot(gbuffer.xyz, gbuffer.xyz) < 0.01)
        return float4(0.0, 0.0, 0.0, 0.0);
    float3 normal = normalize(gbuffer.xyz * 2.0 - 1.0);
    if (dot(normal, -position) < 0.0)
        normal = -normal;
    // Checkerboard (2026-12-17): every other texel per frame, alternating; alpha 0.5 tells Scene/Denoise.slang to keep
    // the history. Trace 2.56 -> 2.01 ms at 4K Medium with unchanged GI noise in a pan (8x8-block alternation: 1.93 ms
    // but visibly noisier in motion).
    if (push.checkerboard != 0u && ((uint(texel.x + texel.y) + push.frameIndex) & 1u) != 0u)
        return float4(0.0, 0.0, 0.0, 0.5);

    float3 tangent = normalize(abs(normal.y) < 0.99 ? cross(normal, float3(0, 1, 0)) : cross(normal, float3(1, 0, 0)));
    float3 bitangent = cross(normal, tangent);
    // R2 sequence (plastic-constant low-discrepancy) with a per-texel scramble; rays of one frame use consecutive terms.
    uint scramble = giHash(uint(texel.x) * 1973u + uint(texel.y) * 9277u);
    float2 offset = float2(float(scramble & 0xffffu), float(scramble >> 16)) / 65536.0;
    float3 origin = position + normal * (0.02 + length(position) * 2e-4);
    float3 sum = float3(0.0, 0.0, 0.0);
    for (uint r = 0u; r < push.rays; r++)
    {
        float index = float(push.frameIndex * push.rays + r);
        float2 u = frac(offset + index * float2(0.7548776662466927, 0.5698402909980532));
        float sinTheta = sqrt(u.x);
        float phi = 6.2831853 * u.y;
        float3 direction = tangent * (cos(phi) * sinTheta) + bitangent * (sin(phi) * sinTheta) +
                           normal * sqrt(max(1.0 - u.x, 0.0));
        bool hit;
        // 250 m rays (the TLAS holds blocks within 250 m; farther hits are what the probe already shows) and cascade
        // sun visibility at the hit instead of a second ray (2026-12-17: trace 3.65 ms at 4K Medium before).
        // Lamp light at the hits (one shadowed lamp per ray, chosen by importance) was measured 2026-12-18 at a lamp-lit
        // interior: +3 % brightness for +1.4 ms of trace - not kept.
        float3 radiance = traceRadiance(frame, origin, direction, true, false, hit, normal, GiRayLength, true);
        if (!hit)
            continue; // the probe already holds the sky
        radiance = min(radiance, push.maxRadiance);
        // What the forward ambient would have used for this direction (probe irradiance level, as ambientFloor).
        // (the stock forward ambient colour plus the probe, both scaled by the user's ambient setting).
        float3 expected = (frame->ambientColor.rgb * frame->ambientColor.w + iblColor(*frame, direction, 2.0) *
                           frame->skyboxParams.z) * renderSettings[0].tuning0.y;
        sum += radiance - expected;
    }
    return float4(sum / float(max(push.rays, 1u)), 1.0);
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    return traceTexel(int2(input.position.xy));
}

void writeTexel(uint2 texel, float4 value)
{
    if (texel.x < push.width && texel.y < push.height)
        push.output[texel.y * push.width + texel.x] = uint2(f32tof16(value.x) | (f32tof16(value.y) << 16),
                                                            f32tof16(value.z) | (f32tof16(value.w) << 16));
}

// With the checkerboard a thread stands for a pair of texels: it traces this frame's one, so no thread idles.
[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
    uint2 texel = id.xy;
    if (push.checkerboard != 0u)
    {
        uint odd = (id.y + push.frameIndex) & 1u;
        texel.x = id.x * 2u + odd;
        writeTexel(uint2(texel.x ^ 1u, texel.y), float4(0.0, 0.0, 0.0, 0.5)); // not traced: keep the history
    }
    if (texel.x < push.width && texel.y < push.height)
        writeTexel(texel, traceTexel(int2(texel)));
}
