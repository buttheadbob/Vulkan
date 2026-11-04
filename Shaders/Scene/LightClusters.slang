// Clustered lights: one thread per cluster (screen tile x depth slice) tests every dynamic light sphere against the
// cluster's camera-relative bounding box and writes a 64-bit mask. Common/Lighting.slang dynamicLights then visits
// only the lights of the shaded position's cluster (ANDed with the draw's actor/cell mask) instead of every light.

import Common.Environment;

struct PushConstants
{
    FrameConstants* frame;
    uint2* clusters;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

// Camera-relative direction of the view ray through an NDC position.
float3 rayDirection(FrameConstants frame, float2 ndc)
{
    float4 clip = float4(ndc, 0.5, 1.0);
    float4 p = float4(dot(clip, frame.invViewProj0), dot(clip, frame.invViewProj1), dot(clip, frame.invViewProj2),
                      dot(clip, frame.invViewProj3));
    return normalize(p.xyz / p.w);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void clusterMain(uint3 id : SV_DispatchThreadID)
{
    FrameConstants frame = *push.frame;
    uint3 grid = uint3(frame.clusterGrid.xyz);
    uint total = grid.x * grid.y * grid.z;
    uint index = id.x;
    if (index >= total)
        return;
    uint x = index % grid.x;
    uint y = (index / grid.x) % grid.y;
    uint s = index / (grid.x * grid.y);

    // Slice depths along the camera forward axis (exponential, as clusterLightMask).
    float nearDepth = frame.clusterDepth.x * exp(float(s) / frame.clusterDepth.y);
    float farDepth = frame.clusterDepth.x * exp(float(s + 1u) / frame.clusterDepth.y);
    if (s == 0u)
        nearDepth = 0.0; // the first slice also holds everything closer than the near depth

    float2 ndcMin = float2(x, y) / float2(grid.xy) * 2.0 - 1.0;
    float2 ndcMax = float2(x + 1u, y + 1u) / float2(grid.xy) * 2.0 - 1.0;
    float3 forward = frame.cameraForward.xyz;
    float3 boxMin = float3(1e30);
    float3 boxMax = float3(-1e30);
    [unroll]
    for (uint corner = 0; corner < 4; corner++)
    {
        float2 ndc = float2((corner & 1u) != 0 ? ndcMax.x : ndcMin.x, (corner & 2u) != 0 ? ndcMax.y : ndcMin.y);
        float3 dir = rayDirection(frame, ndc);
        float along = max(dot(dir, forward), 1e-4);
        float3 a = dir * (nearDepth / along);
        float3 b = dir * (farDepth / along);
        boxMin = min(boxMin, min(a, b));
        boxMax = max(boxMax, max(a, b));
    }

    uint2 mask = uint2(0u, 0u);
    uint lightCount = min(frame.lightCount, 64u);
    for (uint i = 0; i < lightCount; i++)
    {
        float4 light = frame.lights[i].positionRange;
        if (light.w <= 0.0)
            continue;
        float3 nearest = clamp(light.xyz, boxMin, boxMax);
        float3 delta = light.xyz - nearest;
        if (dot(delta, delta) <= light.w * light.w)
        {
            if (i < 32u)
                mask.x |= 1u << i;
            else
                mask.y |= 1u << (i - 32u);
        }
    }
    push.clusters[index] = mask;
}
