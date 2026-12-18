// Clustered lights: the view is split into screen tiles x depth slices; every cluster gets a mask of the dynamic lights that can
// reach it (lights 0..63: one uint2; lights 64..1023: words 2..31 of a second table, whose word 0 flags the words in use).
// Common/Lighting.slang dynamicLightsShadowed then visits only the lights of the shaded position's cluster (ANDed with the
// draw's actor/cell mask) instead of every light.
//
// One thread group per tile. First all threads together test every light against the four side planes of the tile; then one
// thread per depth slice tests the few lights that are left against its cell: a box aligned with the view (a box along the world
// axes is about twice as large in a diagonal view) and, for spot lights, the cone against the cell's bounding sphere. Until
// 2026-12-17 every cluster tested every light as a full sphere against a world-aligned box: 10 lights per pixel of which 0.2
// lit it.

import Common.Environment;

struct PushConstants
{
    FrameConstants* frame;
    uint2* clusters;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

static const uint GroupThreads = 64;
groupshared uint tileLights[32];

// Camera-relative point at view depth 1 on the view ray through an NDC position.
float3 rayAtDepthOne(FrameConstants* frame, float2 ndc)
{
    float4 clip = float4(ndc, 0.5, 1.0);
    float4 p = float4(dot(clip, frame.invViewProj0), dot(clip, frame.invViewProj1), dot(clip, frame.invViewProj2),
                      dot(clip, frame.invViewProj3));
    float3 direction = normalize(p.xyz / p.w);
    return direction / max(dot(direction, frame.cameraForward.xyz), 1e-4);
}

// Plane through the eye and two tile corners, its normal pointing to the inside of the tile.
float3 sidePlane(float3 a, float3 b, float3 inside)
{
    float3 normal = normalize(cross(a, b));
    return dot(normal, inside) < 0.0 ? -normal : normal;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void clusterMain(uint3 tile : SV_GroupID, uint lane : SV_GroupThreadID)
{
    FrameConstants* frame = push.frame;
    uint3 grid = uint3(frame.clusterGrid.xyz);
    float3 forward = frame.cameraForward.xyz;
    uint total = min(frame.lightCount, 1024u);
    uint wordCount = (total + 31u) / 32u;
    LightTests tests = lightTests(frame);

    float2 ndcMin = float2(tile.xy) / float2(grid.xy) * 2.0 - 1.0;
    float2 ndcMax = float2(tile.xy + 1u) / float2(grid.xy) * 2.0 - 1.0;
    float3 c00 = rayAtDepthOne(frame, ndcMin);
    float3 c10 = rayAtDepthOne(frame, float2(ndcMax.x, ndcMin.y));
    float3 c01 = rayAtDepthOne(frame, float2(ndcMin.x, ndcMax.y));
    float3 c11 = rayAtDepthOne(frame, ndcMax);
    float3 middle = (c00 + c10 + c01 + c11) * 0.25;

    if (lane < 32u)
        tileLights[lane] = 0u;
    GroupMemoryBarrierWithGroupSync();

    float3 left = sidePlane(c00, c01, middle);
    float3 right = sidePlane(c10, c11, middle);
    float3 bottom = sidePlane(c00, c10, middle);
    float3 top = sidePlane(c01, c11, middle);
    for (uint i = lane; i < total; i += GroupThreads)
    {
        float4 bounds = tests.bounds[i];
        if (bounds.w <= 0.0)
            continue;
        float inside = min(min(dot(left, bounds.xyz), dot(right, bounds.xyz)),
                           min(dot(bottom, bounds.xyz), dot(top, bounds.xyz)));
        if (min(inside, dot(forward, bounds.xyz)) >= -bounds.w)
            InterlockedOr(tileLights[i >> 5u], 1u << (i & 31u));
    }
    GroupMemoryBarrierWithGroupSync();

    uint slice = lane;
    if (slice >= grid.z)
        return;
    // Slice depths along the camera forward axis (exponential, as clusterIndex). The first slice also holds everything closer.
    float nearDepth = slice == 0u ? 0.0 : frame.clusterDepth.x * exp(float(slice) / frame.clusterDepth.y);
    float farDepth = frame.clusterDepth.x * exp(float(slice + 1u) / frame.clusterDepth.y);

    // The cell's box in view axes (x along the tile's lower edge, z = depth).
    float3 xAxis = normalize(c10 - c00);
    float3 yAxis = cross(forward, xAxis);
    float2 p00 = float2(dot(c00, xAxis), dot(c00, yAxis));
    float2 p10 = float2(dot(c10, xAxis), dot(c10, yAxis));
    float2 p01 = float2(dot(c01, xAxis), dot(c01, yAxis));
    float2 p11 = float2(dot(c11, xAxis), dot(c11, yAxis));
    float2 low = min(min(p00, p10), min(p01, p11));
    float2 high = max(max(p00, p10), max(p01, p11));
    float3 boxMin = float3(min(low * nearDepth, low * farDepth), nearDepth);
    float3 boxMax = float3(max(high * nearDepth, high * farDepth), farDepth);
    float3 boxCenter = (boxMin + boxMax) * 0.5;
    float3 cellCenter = xAxis * boxCenter.x + yAxis * boxCenter.y + forward * boxCenter.z;
    float cellRadius = length(boxMax - boxMin) * 0.5;

    uint index = (slice * grid.y + tile.y) * grid.x + tile.x;
    uint* extra = (uint*)(push.clusters + grid.x * grid.y * grid.z) + index * 32u;
    uint2 primary = uint2(0u, 0u);
    uint used = 0u;
    for (uint word = 0u; word < wordCount; word++)
    {
        uint candidates = tileLights[word];
        uint bits = 0u;
        while (candidates != 0u)
        {
            uint bit = firstbitlow(candidates);
            candidates &= candidates - 1u;
            uint light = word * 32u + bit;
            float4 bounds = tests.bounds[light];
            float3 center = float3(dot(bounds.xyz, xAxis), dot(bounds.xyz, yAxis), dot(bounds.xyz, forward));
            float3 delta = center - clamp(center, boxMin, boxMax);
            if (dot(delta, delta) > bounds.w * bounds.w)
                continue;
            float4 cone = tests.cones[light];
            if (cone.w > 0.0)
            {
                // Distance from the cell's bounding sphere to the cone surface.
                float3 fromApex = cellCenter - tests.spheres[light].xyz;
                float along = dot(fromApex, cone.xyz);
                float across = sqrt(max(dot(fromApex, fromApex) - along * along, 0.0));
                float sine = sqrt(max(1.0 - cone.w * cone.w, 0.0));
                if (cone.w * across - along * sine > cellRadius || along < -cellRadius)
                    continue;
            }
            bits |= 1u << bit;
        }
        if (word == 0u)
            primary.x = bits;
        else if (word == 1u)
            primary.y = bits;
        else if (bits != 0u) // words that are not flagged are never read
        {
            extra[word] = bits;
            used |= 1u << word;
        }
    }
    push.clusters[index] = primary;
    if (total > 64u)
        extra[0] = used; // the shading loop reads the second table only beyond 64 lights
}
