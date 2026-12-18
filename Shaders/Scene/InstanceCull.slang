// Per-instance frustum culling of environment instance buffers (trees/bushes), replacing the CPU loop in
// ModelPass.CullGenericInstances. One job per visible sector (generic-instanced actor record); one thread per source
// instance. Visible instances are appended to the frame's compacted buffer at the job's output offset; the append
// counter is the instanceCount field of that actor record in this frame's GPU actor array (the CPU set it to 0), so
// Scene/Culling.slang draws exactly the visible instances without any readback.

import Common.HiZ;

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
