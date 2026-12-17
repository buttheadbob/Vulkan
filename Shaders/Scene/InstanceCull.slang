// Per-instance frustum culling of environment instance buffers (trees/bushes), replacing the CPU loop in
// ModelPass.CullGenericInstances. One job per visible sector (generic-instanced actor record); one thread per source
// instance. Visible instances are appended to the frame's compacted buffer at the job's output offset; the append
// counter is the instanceCount field of that actor record in this frame's GPU actor array (the CPU set it to 0), so
// Scene/Culling.slang draws exactly the visible instances without any readback.

// MyInstanceData as uploaded by InstanceBuffers (64 bytes): columns of the row-vector local matrix + key colour.
struct GenericInstance
{
    float4 row0;
    float4 row1;
    float4 row2;
    float4 colorMaskHsv;
};

// Must match ModelPass.InstanceCullJob (96 bytes).
struct InstanceCullJob
{
    float4 world0;        // camera-relative sector world (row-vector columns, transposed rows)
    float4 world1;
    float4 world2;
    float3 boundsCenter;  // model bounds centre (local)
    float radius;         // model bounding radius x actor scale
    GenericInstance* source;
    uint* count;          // &actors[i].instanceCount
    uint sourceStart;
    uint sourceCount;
    uint outputOffset;
    uint visibilityBase;  // persistent visibility slot of source instance sourceStart (tree occlusion)
};

// Per-tree two-phase occlusion (like Scene/CubeCull.slang for grid blocks). Must match ModelPass.TreeOcclusionParams.
// Pass 1 (cullMain) also lists the kept trees that were visible last frame (list 1); pass 2 (occlusionMain, after
// the depth pyramid) tests every kept tree, records its visibility and lists the newly visible ones (list 2).
// Scene/Culling.slang draws the lists through DrawData.instanceIndices (forward only; shadows keep the full list).
struct TreeOcclusionParams
{
    uint* visibility;     // persistent, per source instance: visible last frame
    uint* sourceSlot;     // per kept instance (output index): its visibility slot
    uint* indices;        // list 1 [0, indexTotal), list 2 [indexTotal, 2 * indexTotal); output-relative slots
    uint* counts;         // per job: list 1 count, list 2 count
    uint indexTotal;
    uint hizMipCount;
    uint pad0;
    uint pad1;
    uint64_t hiz;
    float4 viewProjection0; // transposed culling view-projection columns (camera-relative)
    float4 viewProjection1;
    float4 viewProjection2;
    float4 viewProjection3;
    uint4 hizMips[16];
};

struct PushConstants
{
    float4 planes[5];     // camera-relative, normalized (Frustum.WritePlanes)
    InstanceCullJob* jobs;
    GenericInstance* output;
    uint jobCount;
    uint pad;
    TreeOcclusionParams* occlusion; // 0: frustum only
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

// Camera-relative bounding sphere of one instance; false for empty (all-zero) slots.
bool instanceSphere(InstanceCullJob job, GenericInstance instance, out float4 sphere)
{
    sphere = float4(0.0, 0.0, 0.0, 0.0);
    float3x3 rotation = float3x3(
        float3(instance.row0.x, instance.row1.x, instance.row2.x),
        float3(instance.row0.y, instance.row1.y, instance.row2.y),
        float3(instance.row0.z, instance.row1.z, instance.row2.z));
    if (dot(rotation[1], rotation[1]) < 1e-8)
        return false;
    float3 translation = float3(instance.row0.w, instance.row1.w, instance.row2.w);
    // Sphere centred on the model bounds (trees pivot at their base), as the CPU version.
    float4 local = float4(mul(job.boundsCenter, rotation) + translation, 1.0);
    float3 center = float3(dot(local, job.world0), dot(local, job.world1), dot(local, job.world2));
    float scale = max(length(instance.row0.xyz), max(length(instance.row1.xyz), length(instance.row2.xyz)));
    sphere = float4(center, job.radius * scale);
    return true;
}

// Same test as Scene/Culling.slang hizOccluded (kept in sync).
// Depth-pyramid occlusion test of a bounding sphere (camera-relative centre). Screen rectangle: the projected corners
// of the sphere's bounding box (conservative). Nearest depth: the sphere point nearest the camera plane (2026-12-17;
// the box corners overstated it by up to sqrt(3) x radius - interior blocks right behind a 2.5 m hull reached in front
// of it and were never culled: 20M triangles of gyroscopes, walls and furniture in the dense ship view). The farthest
// pyramid depth is read over up to 4x4 texels of the finest level where the rectangle spans at most 4 texels (was
// 2x2 texels one level coarser: up to 256x256 pixels near a hull edge, where sky or far terrain kept everything).
bool hizOccluded(float3 center, float radius, float4 c0, float4 c1, float4 c2, float4 c3, uint64_t hiz,
                 uint4 hizMips[16], uint hizMipCount)
{
    float2 minUv = float2(1e9, 1e9);
    float2 maxUv = float2(-1e9, -1e9);
    [unroll]
    for (uint corner = 0; corner < 8; corner++)
    {
        float3 offset = float3((corner & 1u) != 0 ? radius : -radius, (corner & 2u) != 0 ? radius : -radius,
                               (corner & 4u) != 0 ? radius : -radius);
        float4 p = float4(center + offset, 1.0);
        float4 clip = float4(dot(c0, p), dot(c1, p), dot(c2, p), dot(c3, p));
        if (clip.w <= 1e-3)
            return false; // crosses the camera plane
        float2 ndc = clip.xy / clip.w;
        // The culling view-projection is the stock D3D matrix (no Y flip); the scene, and so the depth pyramid,
        // is rendered with the flipped one: row 0 of the pyramid is NDC y = +1 here. Without this flip the test
        // read the vertically mirrored screen position (blocks/actors vanished depending on the camera pitch).
        float2 uv = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
        minUv = min(minUv, uv);
        maxUv = max(maxUv, uv);
    }
    // clip.w grows along the camera forward axis: c3.xyz is its direction.
    float3 forward = normalize(c3.xyz);
    float4 q = float4(center - forward * radius, 1.0);
    float4 nearClip = float4(dot(c0, q), dot(c1, q), dot(c2, q), dot(c3, q));
    if (nearClip.w <= 1e-3)
        return false;
    float nearest = nearClip.z / nearClip.w; // reverse-Z: larger is nearer
    if (nearest >= 1.0)
        return false;
    minUv = saturate(minUv);
    maxUv = saturate(maxUv);

    float2 size0 = float2(hizMips[0].y, hizMips[0].z);
    float2 extent = (maxUv - minUv) * size0;
    uint mip = uint(clamp(ceil(log2(max(max(extent.x, extent.y) / 3.0, 1.0))), 0.0, float(hizMipCount - 1)));
    uint4 level = hizMips[mip];
    uint2 levelSize = uint2(max(level.y, 1u), max(level.z, 1u));
    uint2 t0 = min(uint2(minUv * float2(levelSize)), levelSize - 1u);
    uint2 t1 = min(uint2(maxUv * float2(levelSize)), levelSize - 1u);
    // Rounding (and odd level sizes) can span 5 texels; step up until the rectangle fits 4x4.
    while ((t1.x - t0.x > 3u || t1.y - t0.y > 3u) && mip + 1 < hizMipCount)
    {
        mip++;
        level = hizMips[mip];
        levelSize = uint2(max(level.y, 1u), max(level.z, 1u));
        t0 = min(uint2(minUv * float2(levelSize)), levelSize - 1u);
        t1 = min(uint2(maxUv * float2(levelSize)), levelSize - 1u);
    }
    if (t1.x - t0.x > 3u || t1.y - t0.y > 3u)
        return false;
    float* data = (float*)hiz + level.x;
    float farthest = 1.0;
    for (uint y = t0.y; y <= t1.y; y++)
    {
        for (uint x = t0.x; x <= t1.x; x++)
            farthest = min(farthest, data[y * levelSize.x + x]);
    }
    return nearest < farthest;
}

bool occludedByHiZ(TreeOcclusionParams params, float3 center, float radius)
{
    if (params.hiz == 0 || params.hizMipCount == 0)
        return false;
    return hizOccluded(center, radius, params.viewProjection0, params.viewProjection1, params.viewProjection2,
                       params.viewProjection3, params.hiz, params.hizMips, params.hizMipCount);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void cullMain(uint3 id : SV_DispatchThreadID)
{
    if (id.y >= push.jobCount)
        return;
    InstanceCullJob job = push.jobs[id.y];
    if (id.x >= job.sourceCount)
        return;

    GenericInstance instance = job.source[job.sourceStart + id.x];
    float4 sphere;
    // Empty slots (removed trees) are all zero.
    if (!instanceSphere(job, instance, sphere))
        return;
    TreeOcclusionParams* occlusion = push.occlusion;
    uint visibilitySlot = job.visibilityBase + id.x;
    [unroll]
    for (int p = 0; p < 5; p++)
    {
        if (dot(push.planes[p].xyz, sphere.xyz) + push.planes[p].w < -sphere.w)
        {
            if (occlusion != nullptr)
                occlusion->visibility[visibilitySlot] = 0u; // re-tested by pass 2 when it comes back into view
            return;
        }
    }

    uint slot;
    InterlockedAdd(*job.count, 1u, slot);
    push.output[job.outputOffset + slot] = instance;
    if (occlusion != nullptr)
    {
        occlusion->sourceSlot[job.outputOffset + slot] = visibilitySlot;
        if (occlusion->visibility[visibilitySlot] != 0u)
        {
            uint listed;
            InterlockedAdd(occlusion->counts[id.y * 2u], 1u, listed);
            occlusion->indices[job.outputOffset + listed] = slot;
        }
    }
}

// Pass 2: one thread per kept instance (job.count was filled by pass 1).
[shader("compute")]
[numthreads(64, 1, 1)]
void occlusionMain(uint3 id : SV_DispatchThreadID)
{
    if (id.y >= push.jobCount || push.occlusion == nullptr)
        return;
    InstanceCullJob job = push.jobs[id.y];
    if (id.x >= *job.count)
        return;
    TreeOcclusionParams* occlusion = push.occlusion;
    GenericInstance instance = push.output[job.outputOffset + id.x];
    float4 sphere;
    if (!instanceSphere(job, instance, sphere))
        return;
    uint visibilitySlot = occlusion->sourceSlot[job.outputOffset + id.x];
    bool visible = !occludedByHiZ(*occlusion, sphere.xyz, sphere.w);
    uint previous = occlusion->visibility[visibilitySlot];
    occlusion->visibility[visibilitySlot] = visible ? 1u : 0u;
    if (!visible || previous != 0u)
        return;
    uint listed;
    InterlockedAdd(occlusion->counts[id.y * 2u + 1u], 1u, listed);
    occlusion->indices[occlusion->indexTotal + job.outputOffset + listed] = id.x;
}
