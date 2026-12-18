// Phase 6 ray-traced sun shadow mask: one ray per visible pixel (fullscreen pass after the opaque scene), instead of
// one per shaded fragment in the forward pass (overdraw made that cost ~14 ms at 4K). The NEXT frame's forward pass
// reprojects its fragments into this mask (TAA previous-frame clip) and uses the stored visibility where the stored
// view depth matches; disocclusions trace inline. r: sun visibility (1 lit, 0 blocked, -1 not traced: the surface is
// turned away from the sun), g: view depth (m).
// Only compiled with RAY_TRACING (shaders.json) and only used on ray-tracing devices.

import Common.Bindless;
import Common.Environment;
import Common.Lighting;

struct PushConstants
{
    FrameConstants* frame;
    uint depthTexture;
    uint gbufferTexture;
    uint soft;          // 1: soft sun-disc penumbra (High)
    uint pad;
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

struct MaskOutput
{
    float4 sun : SV_Target0;    // r visibility, g view depth
    float4 lights : SV_Target1; // ray-traced visibility bits of the frame->rtLightsTrace lights (1 = lit / not traced)
};

// Short shadow rays from the surface to every shadow-casting dynamic light that reaches it (frame->rtLightsTrace bits,
// intersected with the light cluster of the pixel; range, facing and spot cone are tested first so only lights that can
// light the pixel cost a ray). Output: the 64 light bits (1 = lit or not traced), 16 per channel (RGBA16 unorm).
float4 traceLights(FrameConstants* frame, float3 position, float3 normal, float bias, float2 pixel)
{
    uint2 visible = uint2(0xffffffffu, 0xffffffffu);
    uint2 trace = frame->rtLightsTrace.xy;
    if (frame->lightCount == 0 || frame->tlas == 0 || (trace.x | trace.y) == 0u)
        return float4(1.0, 1.0, 1.0, 1.0);
    uint lightCount = min(frame->lightCount, 64u);
    uint2 mask = trace & clusterLightMask(frame, position);
    if (lightCount < 32u)
    {
        mask.x &= (1u << lightCount) - 1u;
        mask.y = 0u;
    }
    else if (lightCount < 64u)
        mask.y &= (1u << (lightCount - 32u)) - 1u;
    GpuLight* lights = frame->lights;
    LightTests tests = lightTests(frame);
    for (uint word = 0; word < 2; word++)
    {
        uint bits = word == 0 ? mask.x : mask.y;
        while (bits != 0u)
        {
            uint bit = firstbitlow(bits);
            bits &= bits - 1u;
            uint i = word * 32u + bit;
            float4 positionRange = tests.spheres[i];
            float3 toLight = positionRange.xyz - position;
            float distanceToLight = length(toLight);
            if (distanceToLight >= positionRange.w || distanceToLight < 0.05)
                continue;
            float3 direction = toLight / distanceToLight;
            if (dot(normal, direction) <= 0.0)
                continue;
            float4 cone = tests.cones[i];
            if (cone.w >= -1.0 && -dot(direction, cone.xyz) < cone.w)
                continue; // outside the spot cone: unlit anyway
            RayDesc ray;
            float offset = bias + length(position) * 2e-4;
            ray.Origin = position + normal * offset;
            float stopShort = 0.1; // stop short of the lamp's own geometry
            if (cone.w < -1.0)
            {
                // Point light with an emitter shape (light block, Config.LightEmitters = Fixture): the ray goes to a random
                // point of the emitter, a new one every frame - the temporal filter turns that into a penumbra.
                GpuLight light = lights[i];
                if (dot(light.direction.xyz, light.direction.xyz) > 1e-8)
                {
                    float2 seed = pixel + frame->jitter.xy * 4096.0 + float(i) * 7.31;
                    float noiseA = frac(52.9829189 * frac(dot(seed, float2(0.06711056, 0.00583715))));
                    float noiseB = frac(52.9829189 * frac(dot(seed + 17.0, float2(0.00583715, 0.06711056))));
                    toLight += light.direction.xyz * (noiseA * 2.0 - 1.0) + light.mask.xyz * (noiseB * 2.0 - 1.0);
                    distanceToLight = length(toLight);
                    direction = toLight / max(distanceToLight, 1e-4);
                }
                stopShort = max(stopShort, max(light.mask.w + 0.05, light.direction.w));
            }
            ray.Direction = direction;
            ray.TMin = 0.0;
            ray.TMax = max(distanceToLight - offset - stopShort, 0.0);
            if (rtOccludedSkipSelf(frame, ray, position, normal))
            {
                if (word == 0)
                    visible.x &= ~(1u << bit);
                else
                    visible.y &= ~(1u << bit);
            }
        }
    }
    return float4(float(visible.x & 0xffffu), float(visible.x >> 16u), float(visible.y & 0xffffu), float(visible.y >> 16u)) / 65535.0;
}

[shader("fragment")]
MaskOutput fragmentMain(VertexOutput input)
{
    MaskOutput output;
    output.sun = fragmentSun(input, output.lights);
    return output;
}

float3 reconstructPosition(FrameConstants* frame, int2 pixel, uint width, uint height)
{
    pixel = clamp(pixel, int2(0, 0), int2(width - 1, height - 1));
    float depth = textures[NonUniformResourceIndex(push.depthTexture)].Load(int3(pixel, 0)).r;
    float2 uv = (float2(pixel) + 0.5) / float2(width, height);
    float4 clip = float4(uv * 2.0 - 1.0, depth, 1.0);
    float4 world = float4(dot(clip, frame->invViewProj0), dot(clip, frame->invViewProj1),
                          dot(clip, frame->invViewProj2), dot(clip, frame->invViewProj3));
    return world.xyz / world.w;
}

float4 fragmentSun(VertexOutput input, out float4 lights)
{
    lights = float4(1.0, 1.0, 1.0, 1.0);
    FrameConstants* frame = push.frame;
    // The mask may be half resolution (Medium): each mask texel takes the depth texel at its centre.
    uint width, height;
    textures[NonUniformResourceIndex(push.depthTexture)].GetDimensions(width, height);
    int2 pixel = min(int2(input.uv * float2(width, height)), int2(width - 1, height - 1));
    float depth = textures[NonUniformResourceIndex(push.depthTexture)].Load(int3(pixel, 0)).r;
    if (depth <= 0.0)
        return float4(1.0, 0.0, 0.0, 0.0); // sky: no surface (depth 0 never matches a fragment)

    float2 uv = (float2(pixel) + 0.5) / float2(width, height);
    float4 clip = float4(uv * 2.0 - 1.0, depth, 1.0);
    float4 world = float4(dot(clip, frame->invViewProj0), dot(clip, frame->invViewProj1),
                          dot(clip, frame->invViewProj2), dot(clip, frame->invViewProj3));
    float3 position = world.xyz / world.w;
    float viewDepth = dot(position, frame->cameraForward.xyz);

    float3 normal = normalize(textures[NonUniformResourceIndex(push.gbufferTexture)].Load(int3(pixel, 0)).xyz * 2.0 - 1.0);
    // Geometric (facet) normal from the depth neighbours (the smaller difference per axis, so silhouettes do not blow it up).
    // Where the smooth shading normal leans away from the facet - the shadow terminator of coarse curved meshes (tanks,
    // pipes, rails) - a light ray from the flat facet is blocked by the neighbouring facets or the mesh itself; lifting the
    // origin along the normal by the facet deviation removes the flat dark patches while flat surfaces keep tight contact
    // shadows (bias stays 2 cm there).
    // Only texels with a traced light in their cluster need the facet estimate (4 depth reconstructions) and the light
    // rays; outdoors most texels have none (2026-12-17).
    uint2 lightTrace = frame->rtLightsTrace.xy;
    bool lightsHere = frame->lightCount != 0 && frame->tlas != 0 && (lightTrace.x | lightTrace.y) != 0u &&
                      any((lightTrace & clusterLightMask(frame, position)) != 0u);
    if (lightsHere)
    {
    float3 positionX0 = reconstructPosition(frame, pixel + int2(-1, 0), width, height);
    float3 positionX1 = reconstructPosition(frame, pixel + int2(1, 0), width, height);
    float3 positionY0 = reconstructPosition(frame, pixel + int2(0, -1), width, height);
    float3 positionY1 = reconstructPosition(frame, pixel + int2(0, 1), width, height);
    float3 dx = length(positionX1 - position) < length(position - positionX0) ? positionX1 - position : position - positionX0;
    float3 dy = length(positionY1 - position) < length(position - positionY0) ? positionY1 - position : position - positionY0;
    float3 facet = normalize(cross(dx, dy));
    if (dot(facet, normal) < 0.0)
        facet = -facet;
    float deviation = saturate(1.0 - dot(facet, normal));
    deviation = (deviation == deviation) ? deviation : 0.0;
    float lightBias = clamp(0.15 + 25.0 * deviation, 0.15, 0.3);
    lights = traceLights(frame, position, normal, lightBias, float2(pixel));
    }
    float3 toSun = -normalize(frame->sunDirection.xyz);
    // Faces turned away from the sun get no direct light anyway; planet-occluded sun: nothing to trace. -1, not "lit": at an
    // inside corner the sunlit-side face next to it finds this texel at the same depth, and a stored 1 let the sun
    // through there (dashed bright lines along corners, flecks at normal-mapped grooves; fixed 2026-12-18).
    if (dot(normal, toSun) <= 0.0 || planetSunOcclusion(frame, position, toSun) <= 0.0)
        return float4(-1.0, viewDepth, 0.0, 0.0);
    float visibility = push.soft != 0
        ? rayTracedSunShadowSoft(frame, position, normal, toSun, float2(pixel))
        : rayTracedSunVisibility(frame, position, normal, toSun);
    return float4(visibility, viewDepth, 0.0, 0.0);
}
