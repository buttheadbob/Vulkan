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
    uint flags;
    uint rangeBase;
    uint lodStateIndex;
    uint lodCount;
};

// Per-block LOD (2026-12-17): the visible lists are split into BlockLodSlots sub-lists by the LOD of each block,
// chosen with the stock distance rule and hysteresis (Culling.slang selectLod) from the block's own bounding sphere
// instead of the actor's. Block actors are grid render cells with 40-100 m bounding radii, so the actor rule drew
// every block of a nearby cell at LOD0 (18M triangles in the dense ship view). LODs beyond the last slot draw the
// last slot's LOD (finer than asked, never coarser). Must match Culling.slang BlockLodSlots.
static const uint BlockLodSlots = 4;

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
    // Per-block LOD (same values as the main CullParams).
    float lodCoefficient;
    float objectDistanceAdd;
    float objectDistanceMult;
    float hysteresis;
    uint enableLodSelection; // debug: forced LOD lodSelection
    uint lodSelection;
    uint lodUpdate;          // 0: keep the stored LODs (stock lodding updates disabled)
    uint blockLod;           // 0: every block in slot 0 (the actor's LOD is drawn)
};

struct PushConstants
{
    uint64_t actors;     // this frame's SceneActor array (stride ActorStride)
    CubeCullJob* jobs;
    CubeCullParams* params;
    uint* visibility;    // per block: bit 0 = visible, bits 1..8 = frames since last visible (persistent)
    uint* indices;       // list (phase p, LOD slot s) at ((p - 1) * BlockLodSlots + s) * indexTotal
    uint* counts;        // per job: phase 1 slots 0..3, phase 2 slots 0..3
    uint actorStride;
    uint phase;          // 1 or 2
    uint* blockLods;     // per block: current LOD (persistent, hysteresis state)
};

float blockLodThreshold(SceneActorHead actor, uint lod)
{
    if (lod == 1) return actor.lodDistances0.x;
    if (lod == 2) return actor.lodDistances0.y;
    if (lod == 3) return actor.lodDistances0.z;
    if (lod == 4) return actor.lodDistances0.w;
    if (lod == 5) return actor.lodDistances1.x;
    if (lod == 6) return actor.lodDistances1.y;
    if (lod == 7) return actor.lodDistances1.z;
    return actor.lodDistances1.w;
}

// Culling.slang selectLod (stock MyLodStrategyInfo.GetTheBestLodWithHisteresis) for one block: distance from the
// camera to the block's bounding sphere surface.
uint selectBlockLod(SceneActorHead actor, CubeCullParams params, float distance, uint previous)
{
    if (actor.lodCount <= 1 || params.blockLod == 0)
        return 0;
    if (params.enableLodSelection != 0)
        return min(params.lodSelection, actor.lodCount - 1);
    uint lod = min(previous, actor.lodCount - 1);
    if (params.lodUpdate == 0)
        return lod;
    float scale = max(actor.origin.w, 1.0e-6);
    float d = (distance / scale * params.lodCoefficient + params.objectDistanceAdd) * params.objectDistanceMult;
    while (lod > 0)
    {
        float threshold = blockLodThreshold(actor, lod);
        if (d >= threshold - threshold * params.hysteresis)
            break;
        lod--;
    }
    while (lod < actor.lodCount - 1)
    {
        float threshold = blockLodThreshold(actor, lod + 1);
        if (d <= threshold + threshold * params.hysteresis)
            break;
        lod++;
    }
    return lod;
}

// Appends block id.x of job jobIndex to its (phase, LOD slot) list; updates the block's LOD state.
void appendBlock(SceneActorHead actor, CubeCullParams params, CubeCullJob job, uint jobIndex, uint block,
                 float distance)
{
    uint stateIndex = job.indexOffset + block;
    uint lod = selectBlockLod(actor, params, distance, push.blockLods[stateIndex]);
    push.blockLods[stateIndex] = lod;
    uint slotIndex = min(lod, BlockLodSlots - 1u);
    uint phase = push.phase - 1u;
    uint slot;
    InterlockedAdd(push.counts[(jobIndex * 2u + phase) * BlockLodSlots + slotIndex], 1u, slot);
    push.indices[(phase * BlockLodSlots + slotIndex) * params.indexTotal + job.indexOffset + slot] = block;
}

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

// Same test as Culling.slang hizOccluded (kept in sync).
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

bool occludedByHiZ(CubeCullParams params, float3 center, float radius)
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
        appendBlock(actor, params, job, id.y, id.x, max(length(center) - radius, 0.0));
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
    appendBlock(actor, params, job, id.y, id.x, max(length(center) - radius, 0.0));
}
