// Phase 6 ray tracing: writes the top-level acceleration structure instances for this frame from the GPU actor
// records (the same records Scene/Culling.slang reads). One thread per actor; each instance gets the actor's LOD0 BLAS
// (blasTable[actor], 0 = none) and its transform, camera-relative so shaders trace from camera-relative positions.
// Cube instances (MyCubeInstanceData packed ortho matrix) and generic instances (trees, MyInstanceData columns) are
// composed with the actor world exactly like Scene/Model.slang. Skinned and invisible actors are skipped. Unused
// slots stay zero (BLAS reference 0 = inactive instance), so the build can use a CPU upper bound as its count.

struct SceneActor // must match GpuSceneActor / Scene/Culling.slang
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
    uint forcedLod;
    float maxViewDistance;
    float4 prevWorld0;
    float4 prevWorld1;
    float4 prevWorld2;
    uint cubeJob;
    uint cubeIndexOffset;
    uint cubeIndexTotal;
    uint transparentRange;
};

struct CubeInstance
{
    uint4 bones0;
    uint4 bones1;
    float4 translationAndRot;
    float4 colorMaskHsv;
};

struct GenericInstance
{
    float4 row0;
    float4 row1;
    float4 row2;
    float4 colorMaskHsv;
};

// VkAccelerationStructureInstanceKHR (64 bytes)
struct TlasInstance
{
    float4 row0;
    float4 row1;
    float4 row2;
    uint customIndexAndMask;    // 24-bit custom index | 8-bit mask << 24
    uint sbtOffsetAndFlags;     // 24-bit SBT offset | 8-bit flags << 24
    uint64_t blas;
};

struct BlasEntry // ModelPass.PrepareTlasInputs (32 bytes)
{
    uint64_t blas;
    uint geometryBase;          // first RtGeometry entry of the BLAS (instance custom index)
    uint flags;                 // 1: merged BLAS (one instance for all block instances)
    float4 emissive;            // rgb: ColorMul, w: emissivity of the actor (RT reflection hits)
};

struct PushConstants
{
    SceneActor* actors;
    BlasEntry* blasTable;
    TlasInstance* instances;
    uint* counter;              // [0] instances written, [1] dropped (capacity), [2] generic, [3] cube, [4] plain, [5..8] within 50/150/500/1500 m
    float4 camera;              // xyz: camera relative to the render origin
    uint actorCount;
    uint capacity;
    TlasInstance* extra;        // CPU-written instances (terrain cells), copied after the actors
    uint extraCount;
    float range;                // actor/block/tree instances further from the camera are left out
    float4* colors;             // per instance slot (2 x float4): paint (colorMaskHsv), emissive (ColorMul, emissivity)
    float4* extraData;          // per extra instance: its data slot content (terrain: vertex/index addresses)
    uint* work;                 // [0..2] indirect dispatch args (x = chunks), [3] pad, then uint2 (actor, chunk) items from uint 4
    uint workCapacity;          // item capacity of `work`
    uint diagnostics;           // 1: also count instances by kind / distance (counter[2..8])
    uint64_t cubeIndices;       // main-view per-block list 1 (uint*); 0 = emit every block
    uint64_t cubeCounts;        // per cube job: list 1 count, list 2 count
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

static const uint TREE_JOB_FLAG = 0x80000000u;

bool useCubeList(SceneActor actor, BlasEntry entry)
{
    return (entry.flags & 1u) == 0u && actor.instances != 0 && actor.cubeJob != 0 &&
           (actor.cubeJob & TREE_JOB_FLAG) == 0 && push.cubeCounts != 0 && push.cubeIndices != 0;
}

uint cubeListCount(SceneActor actor)
{
    uint* counts = (uint*)push.cubeCounts;
    return min(counts[(actor.cubeJob - 1u) * 2u], actor.instanceCount);
}

static const float3 PACKED_DIR[6] =
{
    float3(0, 0, -1), float3(0, 0, 1), float3(-1, 0, 0),
    float3(1, 0, 0), float3(0, 1, 0), float3(0, -1, 0)
};

// TRIANGLE_FACING_CULL_DISABLE (shadow rays must hit both sides of thin geometry). Not FORCE_OPAQUE: alpha-masked
// geometries are non-opaque and alpha-tested by the ray queries (Common/Lighting.slang rtOccluded).
static const uint INSTANCE_FLAGS = 0x1u;

void emit(float3x3 rotation, float3 translation, SceneActor actor, uint64_t blas, uint geometryBase, float4 paint,
          float4 emissive, uint kind)
{
    // Row-vector local transform (p * rotation + translation), then the actor rows (dot(p, worldN)):
    // m[r][c] = dot(rotation[c], world_r.xyz), m[r][3] = dot(translation, world_r.xyz) + world_r.w.
    float4 rows[3] = { actor.world0, actor.world1, actor.world2 };
    TlasInstance instance;
    float4 outRows[3];
    [unroll]
    for (uint r = 0; r < 3; r++)
    {
        float3 w = rows[r].xyz;
        outRows[r] = float4(dot(rotation[0], w), dot(rotation[1], w), dot(rotation[2], w),
                            dot(translation, w) + rows[r].w - push.camera[r]);
    }
    instance.row0 = outRows[0];
    instance.row1 = outRows[1];
    instance.row2 = outRows[2];
    instance.customIndexAndMask = (geometryBase & 0xFFFFFFu) | (0xFFu << 24);
    instance.sbtOffsetAndFlags = INSTANCE_FLAGS << 24;
    instance.blas = blas;
    float distance = length(float3(outRows[0].w, outRows[1].w, outRows[2].w));
    if (distance > push.range)
        return;
    uint slot;
    InterlockedAdd(push.counter[0], 1u, slot);
    if (push.diagnostics != 0u)
    {
        InterlockedAdd(push.counter[2u + kind], 1u);
        if (distance < 1500.0)
            InterlockedAdd(push.counter[8], 1u);
        if (distance < 500.0)
            InterlockedAdd(push.counter[7], 1u);
        if (distance < 150.0)
            InterlockedAdd(push.counter[6], 1u);
        if (distance < 50.0)
            InterlockedAdd(push.counter[5], 1u);
    }
    if (slot < push.capacity)
    {
        push.instances[slot] = instance;
        if (push.colors != nullptr)
        {
            push.colors[slot * 2u] = paint;
            push.colors[slot * 2u + 1u] = emissive;
        }
    }
    else
        InterlockedAdd(push.counter[1], 1u);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void instancesMain(uint3 id : SV_DispatchThreadID)
{
    uint index = id.x;
    if (index >= push.actorCount)
    {
        uint extraIndex = index - push.actorCount;
        if (extraIndex < push.extraCount)
        {
            uint slot;
            InterlockedAdd(push.counter[0], 1u, slot);
            if (slot < push.capacity)
            {
                push.instances[slot] = push.extra[extraIndex];
                if (push.colors != nullptr)
                {
                    push.colors[slot * 2u] = push.extraData != nullptr ? push.extraData[extraIndex] : float4(0, 0, 0, 0);
                    push.colors[slot * 2u + 1u] = float4(0, 0, 0, 0);
                }
            }
        }
        return;
    }
    BlasEntry entry = push.blasTable[index];
    if (entry.blas == 0)
        return;
    SceneActor actor = push.actors[index];
    if ((actor.flags & 4u) == 0 || (actor.flags & 8u) != 0) // invisible or skinned
        return;
    // One work item per chunk of 64 instances: emitMain (one 64-thread group per chunk) writes them in parallel. The
    // old single thread per actor looped over every instance of a grid's block type serially (~1 ms for 115k blocks).
    // A merged BLAS already contains every block of this actor: one TLAS instance for the whole actor.
    // Cube-list culling emits only the blocks in the main view's phase-1 visible list.
    bool cubeList = useCubeList(actor, entry);
    uint count = (entry.flags & 1u) != 0u ? 1u : (actor.instances == 0 ? 1u : actor.instanceCount);
    if (cubeList)
        count = cubeListCount(actor);
    if (count == 0)
        return;
    uint chunks = (count + 63u) / 64u;
    uint first;
    InterlockedAdd(push.work[0], chunks, first);
    uint2* items = (uint2*)(push.work + 4);
    for (uint c = 0; c < chunks && first + c < push.workCapacity; c++)
        items[first + c] = uint2(index, c);
    if (first + chunks > push.workCapacity)
        InterlockedAdd(push.counter[1], count); // dropped: the capacity hint grows next frame
}

[shader("compute")]
[numthreads(64, 1, 1)]
void emitMain(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
    if (group.x >= push.workCapacity)
        return;
    uint2 item = ((uint2*)(push.work + 4))[group.x];
    uint index = item.x;
    uint i = item.y * 64u + thread.x;
    BlasEntry entry = push.blasTable[index];
    SceneActor actor = push.actors[index];
    uint64_t blas = entry.blas;
    uint geometryBase = entry.geometryBase;
    if ((entry.flags & 1u) != 0u)
    {
        // Merged BLAS: the geometry is in actor-local space (each block already carries its transform).
        if (i == 0)
        {
            float3x3 identity = float3x3(float3(1, 0, 0), float3(0, 1, 0), float3(0, 0, 1));
            emit(identity, float3(0, 0, 0), actor, blas, geometryBase, actor.colorMaskHsv, entry.emissive, 1u);
        }
        return;
    }
    if (actor.instances == 0)
    {
        if (i == 0)
        {
            float3x3 identity = float3x3(float3(1, 0, 0), float3(0, 1, 0), float3(0, 0, 1));
            emit(identity, float3(0, 0, 0), actor, blas, geometryBase, actor.colorMaskHsv, entry.emissive, 2u);
        }
        return;
    }
    bool cubeList = useCubeList(actor, entry);
    uint visibleCount = cubeList ? cubeListCount(actor) : actor.instanceCount;
    if (i >= visibleCount)
        return;
    if ((actor.flags & 16u) != 0)
    {
        GenericInstance* generic = (GenericInstance*)actor.instances;
        GenericInstance g = generic[actor.instanceStart + i];
        float3x3 rotation = float3x3(float3(g.row0.x, g.row1.x, g.row2.x),
                                     float3(g.row0.y, g.row1.y, g.row2.y),
                                     float3(g.row0.z, g.row1.z, g.row2.z));
        emit(rotation, float3(g.row0.w, g.row1.w, g.row2.w), actor, blas, geometryBase, g.colorMaskHsv,
             entry.emissive, 0u);
        return;
    }
    uint blockIndex = i;
    if (cubeList)
    {
        blockIndex = ((uint*)push.cubeIndices)[actor.cubeIndexOffset + i];
        if (blockIndex >= actor.instanceCount)
            return;
    }
    CubeInstance* cubes = (CubeInstance*)actor.instances;
    CubeInstance cube = cubes[actor.instanceStart + blockIndex];
    float4 packed = cube.translationAndRot;
    int dir = (int)packed.w;
    float3 forward = PACKED_DIR[dir / 6];
    float3 up = PACKED_DIR[dir - (dir / 6) * 6];
    float3 right = cross(up, -forward);
    emit(float3x3(right, up, -forward), packed.xyz, actor, blas, geometryBase, cube.colorMaskHsv, entry.emissive, 1u);
}
