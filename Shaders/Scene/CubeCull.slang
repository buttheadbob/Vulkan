// Per-block occlusion culling for grid blocks (cube-instanced actors), two-phase like the actor-level culling in
// Scene/Culling.slang but at instance granularity, so blocks hidden inside a large grid are not drawn:
// - phase 1 (before the scene pass): blocks inside the frustum that were visible last frame -> list 1;
// - phase 2 (after the depth pyramid): every block inside the frustum is tested against the pyramid, its
//   visibility is recorded, and blocks that became visible -> list 2.
// One job per block-culled actor record (ModelPass.CubeCullJob), one thread per instance. Scene/Culling.slang
// draws list 1 / list 2 through DrawData.instanceIndices (the vertex shader maps instance N to block index N).

struct CubeInstance
{
    uint4 bones0;
    uint4 bones1;
    float4 translationAndRot; // xyz: block position in the actor's local space
    float4 colorMaskHsv;
};

// Leading fields of Culling.slang SceneActor (world rows and the instance range).
struct SceneActorHead
{
    float4 world0;
    float4 world1;
    float4 world2;
    float4 world3;
    float4 colorMaskHsv;
    float4 bounds;
    float4 origin;
    float4 lodDistances0;
    float4 lodDistances1;
    uint64_t instances;
    uint64_t skinnedVertices;
    uint instanceStart;
    uint instanceCount;
};

// Must match ModelPass.CubeCullJob (32 bytes).
struct CubeCullJob
{
    uint actor;          // actor record index
    uint indexOffset;    // offset in each phase list (and in the visibility buffer)
    uint count;          // instances (= the actor's instanceCount when the jobs were built)
    uint pad;
    float3 center;       // model bounds centre (local)
    float radius;        // model bounding radius (local)
};

// Must match ModelPass.CubeCullParams.
struct CubeCullParams
{
    float4 viewProjection0; // transposed culling view-projection columns (camera-relative)
    float4 viewProjection1;
    float4 viewProjection2;
    float4 viewProjection3;
    float4 camera;          // xyz: absolute camera position
    uint jobCount;
    uint indexTotal;        // indices per phase list
    uint hizMipCount;
    uint debugMode;         // VULKAN_CUBE_CULL_DEBUG: 1 = no pyramid test, 2 = no frustum/pyramid test
    uint64_t hiz;
    uint4 hizMips[16];      // x: offset (floats), y: width, z: height
    // debugMode 3: [0] blocks tested, [1] blocks outside their actor's bounding sphere, [2..] first outlier
    // (block centre xyz, actor bounds xyzw, job, instance) as floats/uints.
    uint64_t debugOut;
};

struct PushConstants
{
    uint64_t actors;     // this frame's SceneActor array (stride ActorStride)
    CubeCullJob* jobs;
    CubeCullParams* params;
    uint* visibility;    // per block: bit 0 = visible, bits 1..8 = frames since last visible (persistent)
    uint* indices;       // list 1 [0, indexTotal), list 2 [indexTotal, 2 * indexTotal)
    uint* counts;        // per job: list 1 count, list 2 count
    uint actorStride;
    uint phase;          // 1 or 2
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

float4 normalizePlane(float4 p)
{
    float lengthSq = dot(p.xyz, p.xyz);
    return lengthSq > 1e-12 ? p * rsqrt(lengthSq) : p;
}

float4 clipOf(CubeCullParams params, float3 p)
{
    float4 q = float4(p, 1.0);
    return float4(dot(params.viewProjection0, q), dot(params.viewProjection1, q), dot(params.viewProjection2, q),
                  dot(params.viewProjection3, q));
}

// Same test as Culling.slang occludedByHiZ (box corners of the sphere, nearest reverse-Z depth vs the farthest
// pyramid depth over a 2x2 texel footprint).
bool occludedByHiZ(CubeCullParams params, float3 center, float radius)
{
    if (params.hiz == 0 || params.hizMipCount == 0)
        return false;
    float2 minUv = float2(1e9, 1e9);
    float2 maxUv = float2(-1e9, -1e9);
    float nearest = 0.0;
    [unroll]
    for (uint corner = 0; corner < 8; corner++)
    {
        float3 offset = float3((corner & 1u) != 0 ? radius : -radius, (corner & 2u) != 0 ? radius : -radius,
                               (corner & 4u) != 0 ? radius : -radius);
        float4 clip = clipOf(params, center + offset);
        if (clip.w <= 1e-3)
            return false;
        float3 ndc = clip.xyz / clip.w;
        // The culling view-projection is the stock D3D matrix (no Y flip); the scene, and so the depth pyramid,
        // is rendered with the flipped one: row 0 of the pyramid is NDC y = +1 here. Without this flip the test
        // read the vertically mirrored screen position (blocks/actors vanished depending on the camera pitch).
        float2 uv = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
        minUv = min(minUv, uv);
        maxUv = max(maxUv, uv);
        nearest = max(nearest, ndc.z);
    }
    minUv = saturate(minUv);
    maxUv = saturate(maxUv);
    if (nearest >= 1.0)
        return false;

    float2 size0 = float2(params.hizMips[0].y, params.hizMips[0].z);
    float2 extent = (maxUv - minUv) * size0;
    uint mip = uint(clamp(ceil(log2(max(max(extent.x, extent.y), 1.0))), 0.0, float(params.hizMipCount - 1)));
    uint4 level = params.hizMips[mip];
    uint2 levelSize = uint2(max(level.y, 1u), max(level.z, 1u));
    uint2 t0 = min(uint2(minUv * float2(levelSize)), levelSize - 1u);
    uint2 t1 = min(uint2(maxUv * float2(levelSize)), levelSize - 1u);
    if ((t1.x - t0.x > 1u || t1.y - t0.y > 1u) && mip + 1 < params.hizMipCount)
    {
        mip++;
        level = params.hizMips[mip];
        levelSize = uint2(max(level.y, 1u), max(level.z, 1u));
        t0 = min(uint2(minUv * float2(levelSize)), levelSize - 1u);
        t1 = min(uint2(maxUv * float2(levelSize)), levelSize - 1u);
    }
    float* data = (float*)params.hiz + level.x;
    float farthest = 1.0;
    for (uint y = t0.y; y <= min(t1.y, t0.y + 1u); y++)
    {
        for (uint x = t0.x; x <= min(t1.x, t0.x + 1u); x++)
            farthest = min(farthest, data[y * levelSize.x + x]);
    }
    return nearest < farthest;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void cullMain(uint3 id : SV_DispatchThreadID)
{
    CubeCullParams params = *push.params;
    if (id.y >= params.jobCount)
        return;
    CubeCullJob job = push.jobs[id.y];
    if (id.x >= job.count)
        return;
    SceneActorHead actor = *(SceneActorHead*)(push.actors + (uint64_t)job.actor * push.actorStride);
    if (actor.instances == 0 || id.x >= actor.instanceCount)
        return;

    CubeInstance instance = ((CubeInstance*)actor.instances)[actor.instanceStart + id.x];
    // Block sphere in the actor's local space: the block position plus the model bounds (rotation unknown here,
    // so the centre offset is added to the radius), then into camera-relative world space.
    float4 local = float4(instance.translationAndRot.xyz, 1.0);
    float3 center = float3(dot(local, actor.world0), dot(local, actor.world1), dot(local, actor.world2)) -
                    params.camera.xyz;
    float scale = max(length(actor.world0.xyz), max(length(actor.world1.xyz), length(actor.world2.xyz)));
    float radius = (job.radius + length(job.center)) * scale;
    if (params.debugMode == 3 && params.debugOut != 0 && push.phase == 1)
    {
        uint* debug = (uint*)params.debugOut;
        InterlockedAdd(debug[0], 1u);
        float3 absolute = center + params.camera.xyz;
        if (length(absolute - actor.bounds.xyz) > actor.bounds.w + radius)
        {
            uint first;
            InterlockedAdd(debug[1], 1u, first);
            if (first == 0)
            {
                float* f = (float*)params.debugOut;
                f[2] = absolute.x; f[3] = absolute.y; f[4] = absolute.z;
                f[5] = actor.bounds.x; f[6] = actor.bounds.y; f[7] = actor.bounds.z; f[8] = actor.bounds.w;
                debug[9] = id.y; debug[10] = id.x;
                f[11] = instance.translationAndRot.x; f[12] = instance.translationAndRot.y;
                f[13] = instance.translationAndRot.z; f[14] = instance.translationAndRot.w;
            }
        }
    }

    float4 c0 = params.viewProjection0;
    float4 c1 = params.viewProjection1;
    float4 c2 = params.viewProjection2;
    float4 c3 = params.viewProjection3;
    float4 planes[5] = { normalizePlane(c3 + c0), normalizePlane(c3 - c0), normalizePlane(c3 + c1),
                         normalizePlane(c3 - c1), normalizePlane(c3 - c2) };
    bool inFrustum = true;
    [unroll]
    for (uint p = 0; p < 5; p++)
    {
        if (dot(planes[p].xyz, center) + planes[p].w < -radius)
            inFrustum = false;
    }
    if (params.debugMode == 2)
        inFrustum = true;

    uint visibilityIndex = job.indexOffset + id.x;
    if (push.phase == 1)
    {
        if (!inFrustum || (push.visibility[visibilityIndex] & 1u) == 0u)
            return;
        uint slot;
        InterlockedAdd(push.counts[id.y * 2u], 1u, slot);
        push.indices[job.indexOffset + slot] = id.x;
        return;
    }

    // Phase 2: record visibility and the TLAS hysteresis age in the same word; append blocks that phase 1 did not
    // draw. bit 0 = visible, bits 1..8 = frames since last visible.
    uint previous = push.visibility[visibilityIndex];
    bool wasVisible = (previous & 1u) != 0u;
    uint age = previous >> 1;
    if (!inFrustum)
    {
        push.visibility[visibilityIndex] = min(age + 1u, 255u) << 1;
        return;
    }
    bool visible = params.debugMode != 0 || !occludedByHiZ(params, center, radius);
    push.visibility[visibilityIndex] = visible ? 1u : (min(age + 1u, 255u) << 1);
    if (!visible || wasVisible)
        return;
    uint slot2;
    InterlockedAdd(push.counts[id.y * 2u + 1u], 1u, slot2);
    push.indices[params.indexTotal + job.indexOffset + slot2] = id.x;
}
