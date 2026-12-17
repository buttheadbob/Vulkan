// GPU-driven opaque scene culling over persistent actor/part/LOD data. One thread per actor selects
// the camera LOD (stock hysteresis) for the forward buckets, then appends the LOD0 parts to the
// shadow caster buckets. The CPU submits one vkCmdDrawIndirectCount per bucket.
//
// Layouts must match ClientPlugin/Render/Scene/GpuSceneDraws.cs and Scene/Model.slang.

struct DrawMaterial
{
    float4 colorMulEmissive;
    uint colorMetal;
    uint normalGloss;
    uint extensions;
    uint alphamask;
    uint flags;
    float depthBias;
    uint pad0;
    uint pad1;
};

struct ModelVertex
{
    float4 position;
    float2 texcoord;
    uint normal;
    uint tangent;
};

// Must match GpuSceneActor (192 bytes)
struct SceneActor
{
    float4 world0;
    float4 world1;
    float4 world2;
    float4 world3;
    float4 colorMaskHsv;
    float4 bounds;       // xyz: absolute bounds center, w: radius
    float4 origin;       // xyz: absolute origin, w: scale
    float4 lodDistances0;
    float4 lodDistances1;
    uint64_t instances;
    uint64_t skinnedVertices; // deformed vertex buffer when flags has Skinned
    uint instanceStart;
    uint instanceCount;
    uint flags;          // 1: NoBackFaceCulling, 2: DrawOutsideViewDistance, 4: Visible, 8: Skinned, 16: GenericInstances
    uint rangeBase;
    uint lodStateIndex;
    uint lodCount;
    uint forcedLod;      // skinned actors use the LOD the skinning pass produced
    float maxViewDistance;
    // Previous frame's absolute world rows (TAA motion vectors); equal to world0..2 for still actors.
    float4 prevWorld0;
    float4 prevWorld1;
    float4 prevWorld2;
    // Per-block occlusion (Scene/CubeCull.slang): job index + 1 (0 = not block-culled), offset of this actor's
    // instance indices in each phase list, total indices per phase list.
    uint cubeJob;
    uint cubeIndexOffset;
    uint cubeIndexTotal;
    uint transparentRange; // GPU transparent parts: LOD range base + 1 in CullParams.transparentRanges (0 = none)
};

// Must match GpuScenePart (80 bytes)
struct ScenePart
{
    DrawMaterial material;
    ModelVertex* vertices;
    uint* indices;
    uint indexStart;
    uint indexCount;
    uint meshletStart;    // mesh-shader path (VULKAN_MESHLETS=1): first meshlet descriptor, uint offset in the meshlet pool
    uint meshletCount;
};

// Must match GpuLodRange (8 bytes): [start, start + count) in the persistent part buffer.
struct LodRange
{
    uint start;
    uint count;
};

// Must match CullParams (GpuSceneDraws.cs)
struct CullParams
{
    float lodCoefficient;
    float objectDistanceAdd;
    float objectDistanceMult;
    float hysteresis;
    uint enableLodSelection;
    uint lodSelection;
    uint lodUpdate;
    uint actorCount;
    uint maxParts;
    uint textureSlotBound; // slots at or above this were never written (0 = validation disabled)
    uint64_t bucket0;
    uint64_t bucket1;
    uint64_t bucket2;
    uint64_t bucket3;
    uint64_t diagnostics;
    float4 cameraPosition;
    float4 skinnedOffset; // main-camera-relative -> probe-camera-relative
    uint drawAll;
    uint shadowCulling;   // 1: append shadow casters, 0: reflection probe
    // Sun cascades (camera-relative light view-projection, transposed x/y rows): each shadow caster
    // gets a mask of the cascades its bounding sphere overlaps, so a cascade only rasterizes its own.
    float4 cascadeX[4];
    float4 cascadeY[4];
    // Frame lights (GpuLight, 80 B, camera-relative positionRange first): each draw gets a 64-bit mask of
    // the lights overlapping its actor, so the fragment shader skips the others.
    uint64_t lights;
    uint lightCount;
    uint lightPad;
    // Per-cascade shadow command lists ([8 counters, 64 B][8 regions x maxParts], region = kind * 4 +
    // cascade); firstInstance = the shadow draw-data slot. 0: only the cascade mask is used.
    uint64_t cascadeLists;
    // Cascades whose static layer re-renders this frame; static casters are listed only for those.
    uint staticCascadeMask;
    uint cascadePad;
    // Two-phase occlusion culling: 0 off, 1 = draw only actors visible last frame (main dispatch), 2 = test the
    // rest against the depth pyramid and append the newly visible ones (forward only).
    uint occlusionPhase;
    uint hizMipCount;
    uint64_t visibility;  // uint per actor record: visible last frame
    uint64_t hiz;         // float depth pyramid (Scene/HiZ.slang)
    uint4 hizMips[16];    // x: offset (floats), y: width, z: height
    // Per-block occlusion (Scene/CubeCull.slang): compacted instance indices (phase 1 list, then phase 2 list,
    // cubeIndexTotal apart) and per-job counts (phase 1, phase 2). 0 = off.
    uint64_t cubeIndices;
    uint64_t cubeCounts;
    // Per-tree occlusion (Scene/InstanceCull.slang): the same layout for tree sectors, whose cubeJob carries
    // TREE_JOB_FLAG. 0 = off.
    uint64_t treeIndices;
    uint64_t treeCounts;
    // Stock per-cascade LOD shifts for the far cascades 2/3 (GpuSceneDraws.CullParams).
    uint shadowLodShiftVisible2;
    uint shadowLodShiftVisible3;
    uint shadowLodShift2;
    uint shadowLodShift3;
    uint shadowMinLod2;
    uint shadowMinLod3;
    uint passLodShift;   // lodUpdate 3: stock per-pass lodding (probe = MyNewLoddingSettings.Forward)
    uint passMinLod;
    // GPU-driven transparent model parts (ModelTransparentGpu.cs): per-actor LOD ranges into the part records and
    // the two forward buckets of this dispatch (back-face culled / two-sided). 0 = off (probe, shadows).
    uint64_t transparentParts;
    uint64_t transparentRanges;
    uint64_t transparentBucketCull;
    uint64_t transparentBucketNoCull;
    uint transparentCapacity;
    uint skipEnvironment; // probe / sky-occlusion dispatches: skip records flagged Environment (64)
    float probeMinAngular; // reflection-probe faces: skip actors whose bounding sphere subtends less than this (radians)
    uint blockLod;        // 1: block-culled actors draw per-block LOD sub-lists (Scene/CubeCull.slang); main view only
    uint debugOneTriangle; // VULKAN_DEBUG_ONE_TRIANGLE=1: forward draws keep one triangle (per-draw overhead test)
    uint meshletMode;      // 1: forward draws also write mesh-task commands (VULKAN_MESHLETS=1, depth pre-pass)
};

// Must match ModelTransparentGpu.GpuTransparentPart (128 bytes): the 96-byte DrawTransparentMaterial first, so the
// part record's address is the material pointer of its draws.
struct TransparentPart
{
    float4 material[6];
    uint64_t vertices;
    uint indexStart;     // in the shared model index pool
    uint indexCount;
    uint noCull;         // 1: two-sided (TriangleFaceCulling off)
    uint pad0;
    uint pad1;
    uint pad2;
};

// Must match Scene/Transparent.slang TransparentDraw (96 bytes).
struct TransparentDraw
{
    float4 world0;       // camera-relative world rows
    float4 world1;
    float4 world2;
    uint64_t material;   // TransparentPart address (DrawTransparentMaterial at offset 0)
    uint64_t vertices;
    uint64_t instances;
    uint64_t instanceIndices; // compacted visible blocks (per-block occlusion), null = all
    uint instanceStart;
    uint instanceCount;
    uint pad0;
    uint pad1;
};

static const uint TREE_JOB_FLAG = 0x80000000u;

struct LightSphere
{
    float4 positionRange;
    float4 colorFalloff;
    float4 params;
    float4 direction;
    float4 mask;
};

// Must match GpuDiagnosticsCounters (32 bytes); written with atomics from this pass.
struct GpuDiagnostics
{
    uint triangles;
    uint parts;
    uint instances;
    uint visibleActors;
    uint culledActors;
    uint invalidMaterials;
    uint firstInvalidPart;
    uint firstInvalidSlot;
    uint invalidDrawData;
    uint firstInvalidDrawPart;
    uint firstInvalidDrawKind; // 1: vertices, 2: indices, 3: instances, 4: skinned vertices
    uint genericInstancesDrawn;
    // Forward triangle split (Cull dispatches log): block-list draws (grid cells), LOD0 draws, block-list LOD0 draws.
    uint blockTriangles;
    uint lod0Triangles;
    uint blockLod0Triangles;
};

// A material slot is valid when it is one of the fixed slots (0-3) or below the slot count that
// was actually written. Sampling an unwritten bindless slot has no image and faults on RADV.
bool validPartMaterial(DrawMaterial material, uint slotBound)
{
    if (slotBound == 0)
        return true;
    return material.colorMetal < slotBound && material.normalGloss < slotBound &&
           material.extensions < slotBound && material.alphamask < slotBound;
}

uint invalidMaterialSlot(DrawMaterial material, uint slotBound)
{
    if (material.colorMetal >= slotBound) return material.colorMetal;
    if (material.normalGloss >= slotBound) return material.normalGloss;
    if (material.extensions >= slotBound) return material.extensions;
    if (material.alphamask >= slotBound) return material.alphamask;
    return 0xFFFFFFFFu;
}

bool rejectPart(ScenePart part, uint partIndex, uint slotBound, GpuDiagnostics* diag)
{
    if (slotBound == 0)
        return false;
    uint badSlot = invalidMaterialSlot(part.material, slotBound);
    if (badSlot == 0xFFFFFFFFu)
        return false;
    InterlockedAdd(diag->invalidMaterials, 1u);
    InterlockedMin(diag->firstInvalidPart, partIndex);
    InterlockedMin(diag->firstInvalidSlot, badSlot);
    return true;
}

// Returns 0 when the draw data will have valid pointers, otherwise the offending field. A skinned
// draw replaces the vertex pointer with the skinning output; an instanced draw must carry an
// instance buffer. Both are null when the corresponding GPU work has not produced data, and either
// would make the vertex shader fetch from address 0.
uint invalidDrawDataKind(SceneActor actor, ScenePart part)
{
    if (part.vertices == nullptr)
        return 1;
    if (part.indices == nullptr)
        return 2;
    if ((part.material.flags & 64u) != 0 && actor.instances == 0)
        return 3;
    if ((actor.flags & 8u) != 0 && actor.skinnedVertices == 0)
        return 4;
    return 0;
}

// Must match Scene/Model.slang (32 bytes of bones, packed ortho matrix, key color)
struct CubeInstance
{
    uint4 bones0;
    uint4 bones1;
    float4 translationAndRot;
    float4 colorMaskHsv;
};

struct DrawData
{
    float4 world0;
    float4 world1;
    float4 world2;
    float4 world3;
    float4 colorMaskHsv;
    DrawMaterial material;
    ModelVertex* vertices;
    uint* indices;
    uint indexStart;
    uint indexCount;
    uint lightMaskLow;  // lights 0..31 overlapping the actor
    uint lightMaskHigh; // lights 32..63
    CubeInstance* instances;
    uint instanceStart;
    uint instanceCount;
    uint cascadeMask; // shadow draws: bit i = overlaps sun cascade i (0 = every cascade)
    uint meshletStart; // mesh-shader path: the part's first meshlet descriptor (uint offset in the meshlet pool)
    // Previous frame's world rows, camera-relative to the current camera (TAA motion vectors).
    float4 prevWorld0;
    float4 prevWorld1;
    float4 prevWorld2;
    // Compacted visible-block indices (relative to instanceStart); null = draw instances 0..instanceCount-1.
    uint* instanceIndices;
};

// VkDrawIndexedIndirectCommand (20 bytes): parts are drawn indexed from the shared model index pool,
// so the hardware vertex cache is used (firstIndex = the part's pool offset).
struct DrawCommand
{
    uint indexCount;
    uint instanceCount;
    uint firstIndex;
    int vertexOffset;
    uint firstInstance;
};
static const uint64_t CommandStride = 20;

struct PushConstants
{
    // View-projection columns. The shader derives the five cull planes on the GPU instead of
    // receiving them from the CPU.
    float4 viewProjection0;
    float4 viewProjection1;
    float4 viewProjection2;
    float4 viewProjection3;
    SceneActor* actors;
    ScenePart* parts;
    LodRange* ranges;
    uint* lodStates;
    CullParams* params;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

// Bucket layout (see GpuSceneDraws.cs): counter @0, commands @64 (16 B each), draw data @64 + capacity * 16.
static const uint64_t CommandOffset = 64;
static const uint DrawStride = 240;
// Mesh-path commands (VkDrawMeshTasksIndirectCommandEXT: meshlets, instances, 1) after the draw data of each bucket.
static const uint MeshCommandStride = 12;

float4 normalizePlane(float4 p)
{
    float lengthSq = dot(p.xyz, p.xyz);
    return lengthSq > 1e-12 ? p * rsqrt(lengthSq) : p;
}

float lodThreshold(SceneActor actor, uint lod)
{
    float4 distances0 = actor.lodDistances0;
    float4 distances1 = actor.lodDistances1;
    if (lod == 1) return distances0.x;
    if (lod == 2) return distances0.y;
    if (lod == 3) return distances0.z;
    if (lod == 4) return distances0.w;
    if (lod == 5) return distances1.x;
    if (lod == 6) return distances1.y;
    if (lod == 7) return distances1.z;
    return distances1.w;
}

uint selectLod(SceneActor actor, CullParams params)
{
    if (actor.lodCount <= 1)
        return 0;

    // The skinning pass produced vertices for one specific LOD; use exactly that LOD so the
    // index range and deformed vertex buffer match, and do not disturb the main LOD state.
    if ((actor.flags & 8u) != 0)
        return min(actor.forcedLod, actor.lodCount - 1);

    if (params.enableLodSelection != 0)
        return min(params.lodSelection, actor.lodCount - 1);
    // lodUpdate 2: coarsest LOD, no state change (sky-occlusion map: roof outlines, not detail).
    if (params.lodUpdate == 2)
        return actor.lodCount - 1;

    uint lod = min(push.lodStates[actor.lodStateIndex], actor.lodCount - 1);
    if (params.lodUpdate == 0)
        return lod;
    // lodUpdate 3: stock MyPreparePass shift on the main view's LOD, no state change.
    if (params.lodUpdate == 3)
        return min(max(params.passMinLod, lod + params.passLodShift), actor.lodCount - 1);

    // Stock MyActor.CalculateCameraDistanceSquared: distance to the actor's bounding box (0 inside it), not to its
    // origin. With the origin, every tree of an environment sector (one actor, many generic instances) took the LOD of
    // the far sector origin - near trees showed their sparse low LODs. The record carries a bounding sphere: distance
    // to its surface (equal to the box distance when inside, slightly finer LOD outside).
    float distance = max(length(actor.bounds.xyz - params.cameraPosition.xyz) - actor.bounds.w, 0.0);
    float scale = max(actor.origin.w, 1.0e-6);
    float d = (distance / scale * params.lodCoefficient + params.objectDistanceAdd)
              * params.objectDistanceMult;

    // MyLodStrategyInfo.GetTheBestLodWithHisteresis (10% dead zone by default)
    while (lod > 0)
    {
        float threshold = lodThreshold(actor, lod);
        if (d >= threshold - threshold * params.hysteresis)
            break;
        lod--;
    }

    while (lod < actor.lodCount - 1)
    {
        float threshold = lodThreshold(actor, lod + 1);
        if (d <= threshold + threshold * params.hysteresis)
            break;
        lod++;
    }

    push.lodStates[actor.lodStateIndex] = lod;
    return lod;
}

// Per-block occlusion: this actor's compacted instance list for the current occlusion phase (forward draws only).
bool cubeCulled(SceneActor actor, CullParams params)
{
    if (actor.cubeJob == 0 || params.occlusionPhase == 0)
        return false;
    return (actor.cubeJob & TREE_JOB_FLAG) != 0 ? params.treeIndices != 0 : params.cubeIndices != 0;
}

// Per-block LOD sub-lists of the block lists (Scene/CubeCull.slang BlockLodSlots); tree lists have one list per phase.
static const uint BlockLodSlots = 4;

uint cubeSlotCount(SceneActor actor, CullParams params, uint slot)
{
    uint phase = params.occlusionPhase == 2 ? 1u : 0u;
    uint job = (actor.cubeJob & ~TREE_JOB_FLAG) - 1u;
    if ((actor.cubeJob & TREE_JOB_FLAG) != 0)
        return slot == 0u ? ((uint*)params.treeCounts)[job * 2u + phase] : 0u;
    return ((uint*)params.cubeCounts)[(job * 2u + phase) * BlockLodSlots + slot];
}

uint cubePhaseCount(SceneActor actor, CullParams params)
{
    if ((actor.cubeJob & TREE_JOB_FLAG) != 0)
        return cubeSlotCount(actor, params, 0u);
    uint count = 0u;
    for (uint slot = 0u; slot < BlockLodSlots; slot++)
        count += cubeSlotCount(actor, params, slot);
    return count;
}

// Element offset of this phase's (LOD slot) list in the cube or tree index buffer.
uint cubeListBase(SceneActor actor, CullParams params, uint slot)
{
    uint phase = params.occlusionPhase == 2 ? 1u : 0u;
    if ((actor.cubeJob & TREE_JOB_FLAG) != 0)
        return phase * actor.cubeIndexTotal + actor.cubeIndexOffset;
    return (phase * BlockLodSlots + slot) * actor.cubeIndexTotal + actor.cubeIndexOffset;
}

DrawData makeDrawData(SceneActor actor, ScenePart part, float3 camera, CullParams params, bool forward)
{
    DrawData draw;
    // The material must be copied before the branches below adjust its flags (generic-instance flag,
    // skinned draws clearing the instancing flags). It used to be assigned afterwards, which dropped
    // GenericInstanced: tree/bush MyInstanceData was decoded as MyCubeInstanceData, so every environment
    // instance was drawn near its sector origin with a garbage orientation.
    draw.material = part.material;
    if ((actor.flags & 8u) != 0)
    {
        // Skinned vertices were deformed relative to the main camera; shift them into the probe
        // camera's frame (zero for the main view). The skinning pass already applied the world
        // transform, so only this translation is needed.
        float3 offset = params.skinnedOffset.xyz;
        draw.world0 = float4(1.0, 0.0, 0.0, offset.x);
        draw.world1 = float4(0.0, 1.0, 0.0, offset.y);
        draw.world2 = float4(0.0, 0.0, 1.0, offset.z);
        draw.world3 = float4(0.0, 0.0, 0.0, 1.0);
        // Skinned vertices are already in world space; bone motion is not tracked (actor motion only).
        draw.prevWorld0 = draw.world0;
        draw.prevWorld1 = draw.world1;
        draw.prevWorld2 = draw.world2;
        draw.vertices = (ModelVertex*)actor.skinnedVertices;
        draw.instances = (CubeInstance*)0;
        draw.instanceStart = 0;
        draw.instanceCount = 1;
        draw.instanceIndices = (uint*)0;
        // Skinned draws are never instanced: clear the flags so the vertex shader never dereferences
        // the (deliberately) null instance pointer.
        draw.material.flags &= ~(64u | 1024u);
    }
    else
    {
        // Records store absolute transforms; the forward pass is camera-relative.
        draw.world0 = actor.world0;
        draw.world1 = actor.world1;
        draw.world2 = actor.world2;
        draw.world3 = actor.world3;
        draw.world0.w -= camera.x;
        draw.world1.w -= camera.y;
        draw.world2.w -= camera.z;
        draw.prevWorld0 = actor.prevWorld0;
        draw.prevWorld1 = actor.prevWorld1;
        draw.prevWorld2 = actor.prevWorld2;
        draw.prevWorld0.w -= camera.x;
        draw.prevWorld1.w -= camera.y;
        draw.prevWorld2.w -= camera.z;
        draw.vertices = part.vertices;
        draw.instances = (CubeInstance*)actor.instances;
        draw.instanceStart = actor.instanceStart;
        draw.instanceCount = actor.instanceCount;
        draw.instanceIndices = (uint*)0;
        if (forward && cubeCulled(actor, params))
        {
            // Slot 0 list (the per-block LOD path overrides list and count per slot).
            uint64_t lists = (actor.cubeJob & TREE_JOB_FLAG) != 0 ? params.treeIndices : params.cubeIndices;
            draw.instanceIndices = (uint*)lists + cubeListBase(actor, params, 0u);
            draw.instanceCount = cubePhaseCount(actor, params);
        }
        // 1024 = MaterialFlags.GenericInstanced: the instance buffer holds MyInstanceData (32 B),
        // not MyCubeInstanceData (64 B).
        if ((actor.flags & 16u) != 0)
            draw.material.flags |= 1024u;
    }

    draw.colorMaskHsv = actor.colorMaskHsv;
    draw.indices = part.indices;
    draw.indexStart = part.indexStart;
    draw.indexCount = part.indexCount;
    draw.lightMaskLow = 0xffffffffu;
    draw.lightMaskHigh = 0xffffffffu;
    draw.cascadeMask = 0;
    // Mesh path flags (Model.slang meshMain): bit 31 no meshlet culling (skinned: bind-pose bounds), bit 30 no
    // back-face cone test (two-sided actors, generic instances).
    draw.meshletStart = part.meshletStart | ((actor.flags & 8u) != 0 ? 0x80000000u : 0u) |
                        ((actor.flags & (1u | 16u)) != 0 ? 0x40000000u : 0u);
    return draw;
}

// Casters that change from frame to frame: recently moved actors (32), skinned characters (8) and environment
// instances (16, compacted to the camera-visible set every frame).
bool isDynamicCaster(SceneActor actor)
{
    return (actor.flags & (32u | 8u | 16u)) != 0;
}

void appendShadowCasters(SceneActor actor, LodRange shadowRange, uint cascadeMask, float3 camera,
                         CullParams params, GpuDiagnostics* diag)
{
    if (shadowRange.count == 0)
        return;
    uint64_t shadowBase = (actor.flags & 1u) != 0 ? params.bucket3 : params.bucket2;
    uint* shadowCounter = (uint*)shadowBase;
    DrawCommand* shadowCommands = (DrawCommand*)(shadowBase + CommandOffset);
    DrawData* shadowDraws = (DrawData*)(shadowBase + CommandOffset + (uint64_t)params.maxParts * CommandStride);

    for (uint partIndex = 0; partIndex < shadowRange.count; partIndex++)
    {
        ScenePart part = push.parts[shadowRange.start + partIndex];
        if (part.indexCount == 0 || part.vertices == nullptr || part.indices == nullptr)
            continue;

        uint absolutePart = shadowRange.start + partIndex;
        if (rejectPart(part, absolutePart, params.textureSlotBound, diag))
            continue;
        uint badKind = invalidDrawDataKind(actor, part);
        if (badKind != 0)
        {
            InterlockedAdd(diag->invalidDrawData, 1u);
            InterlockedMin(diag->firstInvalidDrawPart, absolutePart);
            InterlockedMin(diag->firstInvalidDrawKind, badKind);
            continue;
        }

        uint slot;
        InterlockedAdd(shadowCounter[0], 1, slot);
        if (slot >= params.maxParts)
            break;

        DrawCommand command;
        command.indexCount = part.indexCount;
        command.instanceCount = max(actor.instanceCount, 1u);
        command.firstIndex = part.indexStart;
        command.vertexOffset = 0;
        command.firstInstance = 0;
        shadowCommands[slot] = command;

        DrawData draw = makeDrawData(actor, part, camera, params, false);
        draw.cascadeMask = cascadeMask;
        shadowDraws[slot] = draw;

        if (params.cascadeLists != 0)
        {
            // One command per overlapping cascade, so each cascade pass only launches its own casters.
            // Kind: culled / no-cull, +2 for dynamic casters (drawn every frame over the cached static layer).
            uint kind = ((actor.flags & 1u) != 0 ? 1u : 0u) + (isDynamicCaster(actor) ? 2u : 0u);
            // DemotePending (128): static in the cascades re-baked this frame, dynamic in the others.
            bool demotePending = (actor.flags & 128u) != 0 && kind < 2u;
            uint* listCounters = (uint*)params.cascadeLists;
            DrawCommand* lists = (DrawCommand*)(params.cascadeLists + 64);
            command.firstInstance = slot;
            for (uint cascade = 0; cascade < 4; cascade++)
            {
                if ((cascadeMask & (1u << cascade)) == 0)
                    continue;
                uint cascadeKind = demotePending && (params.staticCascadeMask & (1u << cascade)) == 0 ? kind + 2u : kind;
                uint region = cascadeKind * 4u + cascade; // 16 regions
                uint entry;
                InterlockedAdd(listCounters[region], 1u, entry);
                if (entry < params.maxParts)
                    lists[(uint64_t)region * params.maxParts + entry] = command;
            }
        }
    }
}

// Conservative occlusion test of a camera-relative bounding sphere against the depth pyramid: the sphere's
// screen rectangle (from its bounding cube) is covered by at most 2x2 texels of the chosen mip; the object is
// hidden when even its nearest point is farther than the farthest depth stored there (reverse-Z).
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

bool occludedByHiZ(float3 center, float radius, CullParams params)
{
    if (params.hiz == 0 || params.hizMipCount == 0)
        return false;
    return hizOccluded(center, radius, push.viewProjection0, push.viewProjection1, push.viewProjection2,
                       push.viewProjection3, params.hiz, params.hizMips, params.hizMipCount);
}

// Forward opaque draws of one LOD range of an actor. list != 0: per-block LOD sub-list (overrides the instance list).
void emitForwardParts(SceneActor actor, LodRange range, uint instanceCount, uint64_t list, float3 camera,
                      CullParams params, uint64_t base, uint2 lightMask, GpuDiagnostics* diag, uint lod, bool blockDraw)
{
    uint* counter = (uint*)base;
    DrawCommand* commands = (DrawCommand*)(base + CommandOffset);
    DrawData* draws = (DrawData*)(base + CommandOffset + (uint64_t)params.maxParts * CommandStride);
    for (uint partIndex = 0; partIndex < range.count; partIndex++)
    {
        ScenePart part = push.parts[range.start + partIndex];
        if (part.indexCount == 0 || part.vertices == nullptr || part.indices == nullptr)
            continue;

        uint absolutePart = range.start + partIndex;
        if (rejectPart(part, absolutePart, params.textureSlotBound, diag))
            continue;
        uint badKind = invalidDrawDataKind(actor, part);
        if (badKind != 0)
        {
            InterlockedAdd(diag->invalidDrawData, 1u);
            InterlockedMin(diag->firstInvalidDrawPart, absolutePart);
            InterlockedMin(diag->firstInvalidDrawKind, badKind);
            continue;
        }

        uint slot;
        InterlockedAdd(counter[0], 1, slot);
        if (slot >= params.maxParts)
            break;

        uint triangles = (part.indexCount / 3u) * instanceCount;
        InterlockedAdd(diag->triangles, triangles);
        InterlockedAdd(diag->parts, 1u);
        InterlockedAdd(diag->instances, instanceCount);
        if (blockDraw)
            InterlockedAdd(diag->blockTriangles, triangles);
        if (lod == 0u)
            InterlockedAdd(diag->lod0Triangles, triangles);
        if (blockDraw && lod == 0u)
            InterlockedAdd(diag->blockLod0Triangles, triangles);

        DrawCommand command;
        command.indexCount = params.debugOneTriangle != 0 ? 3u : part.indexCount;
        command.instanceCount = params.debugOneTriangle == 2u ? 0u : instanceCount;
        command.firstIndex = part.indexStart;
        command.vertexOffset = 0;
        command.firstInstance = 0;
        commands[slot] = command;

        DrawData draw = makeDrawData(actor, part, camera, params, true);
        if (list != 0)
        {
            draw.instanceIndices = (uint*)list;
            draw.instanceCount = instanceCount;
        }
        if (params.meshletMode != 0u)
        {
            uint* meshCommand = (uint*)(base + CommandOffset + (uint64_t)params.maxParts * (CommandStride + DrawStride) +
                                        (uint64_t)slot * MeshCommandStride);
            // Task workgroups of 32 meshlets x instances (Model.slang taskMain), inside the device limits (65535 per
            // dimension, 4194304 in total): exceeding them is undefined behaviour, i.e. a GPU hang.
            uint taskGroups = min((part.meshletCount + 31u) / 32u, 65535u);
            uint taskInstances = min(min(instanceCount, 65535u), 4194304u / max(taskGroups, 1u));
            meshCommand[0] = taskGroups;
            meshCommand[1] = params.debugOneTriangle == 2u ? 0u : taskInstances;
            meshCommand[2] = 1u;
        }
        draw.lightMaskLow = lightMask.x;
        draw.lightMaskHigh = lightMask.y;
        draws[slot] = draw;
    }
}

// Transparent parts (glass) of one LOD range: same visibility decision as the opaque forward parts (including the
// occlusion phases and the per-block lists), appended to the transparent buckets of this dispatch.
void emitTransparentParts(SceneActor actor, LodRange transparentRange, uint instanceCount, uint64_t list,
                          float3 camera, CullParams params)
{
    TransparentPart* transparentParts = (TransparentPart*)params.transparentParts;
    for (uint t = 0; t < transparentRange.count; t++)
    {
        uint64_t partAddress = params.transparentParts + (uint64_t)(transparentRange.start + t) * 128u;
        TransparentPart part = transparentParts[transparentRange.start + t];
        if (part.indexCount == 0 || part.vertices == 0)
            continue;
        uint64_t bucket = part.noCull != 0 ? params.transparentBucketNoCull : params.transparentBucketCull;
        uint transparentSlot;
        InterlockedAdd(((uint*)bucket)[0], 1u, transparentSlot);
        if (transparentSlot >= params.transparentCapacity)
            break;
        DrawCommand transparentCommand;
        transparentCommand.indexCount = part.indexCount;
        transparentCommand.instanceCount = instanceCount;
        transparentCommand.firstIndex = part.indexStart;
        transparentCommand.vertexOffset = 0;
        transparentCommand.firstInstance = 0;
        ((DrawCommand*)(bucket + CommandOffset))[transparentSlot] = transparentCommand;

        TransparentDraw transparentDraw;
        transparentDraw.world0 = actor.world0;
        transparentDraw.world1 = actor.world1;
        transparentDraw.world2 = actor.world2;
        transparentDraw.world0.w -= camera.x;
        transparentDraw.world1.w -= camera.y;
        transparentDraw.world2.w -= camera.z;
        transparentDraw.material = partAddress;
        transparentDraw.vertices = part.vertices;
        transparentDraw.instances = actor.instances;
        transparentDraw.instanceStart = actor.instanceStart;
        transparentDraw.instanceCount = instanceCount;
        transparentDraw.instanceIndices = list;
        transparentDraw.pad0 = 0;
        transparentDraw.pad1 = 0;
        ((TransparentDraw*)(bucket + CommandOffset + (uint64_t)params.transparentCapacity * CommandStride))[transparentSlot] =
            transparentDraw;
    }
}

[numthreads(64, 1, 1)]
[shader("compute")]
void main(uint3 threadId : SV_DispatchThreadID)
{
    uint index = threadId.x;
    if (index >= push.params.actorCount)
        return;

    CullParams params = *push.params;
    SceneActor actor = push.actors[index];
    if ((actor.flags & 4u) == 0)
        return;
    // Reflection probe / sky occlusion: vegetation is left out (it contributes little to ship reflections and some planet
    // tree models are unsafe to capture while streaming). The probe used to get a compacted copy of the actor array.
    if (params.skipEnvironment != 0 && (actor.flags & 64u) != 0)
        return;
    // Reflection probe faces: an actor that covers only a few texels of the face adds triangles but no visible reflection.
    if (params.probeMinAngular > 0.0)
    {
        float3 probeCenter = actor.bounds.xyz - params.cameraPosition.xyz;
        if (actor.bounds.w < params.probeMinAngular * max(length(probeCenter), 1.0) && (actor.flags & 8u) == 0)
            return;
    }
    // Environment sectors: Scene/InstanceCull.slang wrote the visible instance count; nothing visible -> no draw
    // (the command would otherwise draw max(count, 1) instances).
    if ((actor.flags & 16u) != 0 && actor.instanceCount == 0)
        return;

    float3 camera = params.cameraPosition.xyz;
    float3 center = actor.bounds.xyz - camera;
    float radius = actor.bounds.w;
    GpuDiagnostics* diag = (GpuDiagnostics*)params.diagnostics;


    if ((actor.flags & 2u) == 0 && actor.maxViewDistance < 3.4e38
        && length(center) - radius > actor.maxViewDistance)
    {
        InterlockedAdd(diag->culledActors, 1u);
        return;
    }

    // Keep the first-person self actor out of the probe when its bounds surround the camera. Probe dispatches only:
    // occlusion phase 2 also runs without shadow culling, and skipping the character there hid it in third person
    // (never marked visible, so phase 1 never drew it) until the camera zoomed out past the margin.
    if (params.shadowCulling == 0 && params.occlusionPhase == 0 && (actor.flags & 8u) != 0)
    {
        float selfDistance = length(actor.origin.xyz - camera);
        if (selfDistance - radius < 0.5)
        {
            InterlockedAdd(diag->culledActors, 1u);
            return;
        }
    }

    // Outside the camera view an actor is not drawn, but in the main dispatch it can still shadow what is
    // visible (a superstructure behind the camera, with the sun behind it): it continues to the
    // shadow-caster code, where the per-cascade light-space test decides. Generic-instance actors
    // (trees) are excluded off-screen: their instance ranges are compacted to the visible set.
    bool cameraVisible = true;
    if (params.drawAll == 0)
    {
        // Plane extraction from the transposed view-projection columns (same formula as the old
        // CPU Frustum helper). This keeps per-view cull setup on the GPU.
        float4 c0 = push.viewProjection0;
        float4 c1 = push.viewProjection1;
        float4 c2 = push.viewProjection2;
        float4 c3 = push.viewProjection3;
        float4 planes[5] =
        {
            normalizePlane(c3 + c0), // left
            normalizePlane(c3 - c0), // right
            normalizePlane(c3 + c1), // bottom
            normalizePlane(c3 - c1), // top
            normalizePlane(c3 - c2), // near
        };

        [unroll]
        for (uint i = 0; i < 5; i++)
        {
            float4 plane = planes[i];
            if (dot(plane.xyz, center) + plane.w < -radius)
                cameraVisible = false;
        }
        if (!cameraVisible)
        {
            InterlockedAdd(diag->culledActors, 1u);
            if (params.shadowCulling == 0 || (actor.flags & 16u) != 0)
                return;
        }
    }

    if (params.occlusionPhase == 2 && !cameraVisible)
    {
        ((uint*)params.visibility)[index] = 0u;
        return;
    }

    uint lod = selectLod(actor, params);
    LodRange range = push.ranges[actor.rangeBase + lod];
    LodRange transparentRange;
    transparentRange.start = 0;
    transparentRange.count = 0;
    if (params.transparentRanges != 0 && actor.transparentRange != 0 && (actor.flags & 24u) == 0)
        transparentRange = ((LodRange*)params.transparentRanges)[actor.transparentRange - 1u + lod];
    // Block-culled actors: Scene/CubeCull.slang already decided visibility per block; draw this phase's list
    // (with per-block LOD: one sub-list per LOD).
    bool blockCulled = cubeCulled(actor, params);
    bool blockLodDraw = blockCulled && (actor.cubeJob & TREE_JOB_FLAG) == 0u && params.blockLod != 0u;
    if (range.count == 0 && transparentRange.count == 0 && !blockLodDraw)
        return;
    uint blockCount = blockCulled ? cubePhaseCount(actor, params) : 0u;
    if (params.occlusionPhase == 2 && blockCulled && blockCount == 0)
        return;

    // Two-phase occlusion: phase 2 records this frame's visibility and only appends what phase 1 did not draw.
    if (params.occlusionPhase == 2 && !blockCulled)
    {
        bool visibleNow = !occludedByHiZ(center, radius, params);
        uint* visibility = (uint*)params.visibility;
        uint previous = visibility[index];
        visibility[index] = visibleNow ? 1u : 0u;
        if (!visibleNow || previous != 0u)
            return;
    }

    if (cameraVisible)
        InterlockedAdd(diag->visibleActors, 1u);

    uint2 lightMask = uint2(0u, 0u);
    if (params.lights != 0)
    {
        LightSphere* lightSpheres = (LightSphere*)params.lights;
        uint lightCount = min(params.lightCount, 64u);
        for (uint li = 0; li < lightCount; li++)
        {
            float4 light = lightSpheres[li].positionRange;
            if (light.w > 0.0 && length(light.xyz - center) <= radius + light.w)
            {
                if (li < 32u)
                    lightMask.x |= 1u << li;
                else
                    lightMask.y |= 1u << (li - 32u);
            }
        }
    }
    // Count generic instanced objects once per actor (part draws multiply the instance count).
    // The probe dispatch shares the counter, so only the main view contributes.
    // Occlusion-culled trees count their phase lists (phase 1 in the main dispatch, phase 2 in the occlusion one).
    if (cameraVisible && (actor.flags & 16u) != 0)
    {
        if (blockCulled && (params.shadowCulling != 0 || params.occlusionPhase == 2))
            InterlockedAdd(diag->genericInstancesDrawn, blockCount);
        else if (!blockCulled && params.shadowCulling != 0)
            InterlockedAdd(diag->genericInstancesDrawn, max(actor.instanceCount, 1u));
    }
    uint64_t base = (actor.flags & 1u) != 0 ? params.bucket1 : params.bucket0;

    // Phase 1 draws only the actors that were visible last frame; phase 2 tests the rest.
    bool forwardAllowed = cameraVisible;
    if (params.occlusionPhase == 1 && !blockCulled && ((uint*)params.visibility)[index] == 0u)
        forwardAllowed = false;
    if (blockCulled && blockCount == 0)
        forwardAllowed = false;
    bool transparentAllowed = forwardAllowed && params.transparentBucketCull != 0 && params.transparentRanges != 0 &&
                              actor.transparentRange != 0 && (actor.flags & 24u) == 0;
    if (forwardAllowed && blockLodDraw)
    {
        // Per-block LOD: one draw set per non-empty LOD sub-list (Scene/CubeCull.slang).
        uint slots = min(max(actor.lodCount, 1u), BlockLodSlots);
        for (uint s = 0u; s < slots; s++)
        {
            uint n = cubeSlotCount(actor, params, s);
            if (n == 0u)
                continue;
            uint64_t list = params.cubeIndices + (uint64_t)cubeListBase(actor, params, s) * 4u;
            emitForwardParts(actor, push.ranges[actor.rangeBase + s], n, list, camera, params, base, lightMask, diag, s,
                             true);
            if (transparentAllowed)
                emitTransparentParts(actor, ((LodRange*)params.transparentRanges)[actor.transparentRange - 1u + s], n,
                                     list, camera, params);
        }
    }
    else if (forwardAllowed)
    {
        uint instanceCount = (actor.flags & 8u) != 0 ? 1u : blockCulled ? blockCount : max(actor.instanceCount, 1u);
        emitForwardParts(actor, range, instanceCount, 0, camera, params, base, lightMask, diag, lod, blockCulled);
        if (transparentAllowed && transparentRange.count != 0)
        {
            uint64_t lists = (actor.cubeJob & TREE_JOB_FLAG) != 0 ? params.treeIndices : params.cubeIndices;
            uint64_t list = blockCulled ? lists + (uint64_t)cubeListBase(actor, params, 0u) * 4u : 0;
            emitTransparentParts(actor, transparentRange, blockCulled ? blockCount : max(actor.instanceCount, 1u), list,
                                 camera, params);
        }
    }

    // The reflection probe captures the full surrounding scene, not a shadow-caster list.
    if (params.shadowCulling == 0)
        return;

    // Shadow casters: the two near cascades use LOD0 (stable close silhouettes); the two far cascades use
    // the forward-selected LOD, so distant shadows match the drawn models and cost far fewer triangles.
    // Each caster part gets a cascade mask; shadowMain drops draws outside the cascade being rendered.
    uint cascadeMask = 0;
    [unroll]
    for (uint cascade = 0; cascade < 4; cascade++)
    {
        float4 rowX = params.cascadeX[cascade];
        float4 rowY = params.cascadeY[cascade];
        float x = dot(rowX.xyz, center) + rowX.w;
        float y = dot(rowY.xyz, center) + rowY.w;
        float rx = radius * length(rowX.xyz);
        float ry = radius * length(rowY.xyz);
        if (abs(x) <= 1.0 + rx && abs(y) <= 1.0 + ry)
            cascadeMask |= 1u << cascade;
    }
    // Static casters only matter for cascades whose cached static layer is re-rendered this frame.
    if (params.cascadeLists != 0 && !isDynamicCaster(actor) && (actor.flags & 128u) == 0)
        cascadeMask &= params.staticCascadeMask;
    if (cascadeMask == 0)
        return;

    // Skinned actors (characters) cast from the LOD the skinning pass deformed (their vertex buffer only
    // holds that LOD), in every cascade they overlap.
    if ((actor.flags & 8u) != 0)
    {
        appendShadowCasters(actor, range, cascadeMask, camera, params, diag);
        return;
    }

    // Near cascades: LOD0 (stable close silhouettes, user feedback 2026-10-21). Far cascades: stock MyPreparePass
    // shadow LOD = min(max(MinLod, lod + (visible in the main view ? LodShiftVisible : LodShift)), last LOD).
    uint last = max(actor.lodCount, 1u) - 1u;
    uint lod2 = min(max(params.shadowMinLod2, lod + (cameraVisible ? params.shadowLodShiftVisible2 : params.shadowLodShift2)), last);
    uint lod3 = min(max(params.shadowMinLod3, lod + (cameraVisible ? params.shadowLodShiftVisible3 : params.shadowLodShift3)), last);
    uint mask0 = cascadeMask & 3u;
    uint mask2 = cascadeMask & 4u;
    uint mask3 = cascadeMask & 8u;
    // Merge cascades that end up with the same LOD (one caster append each).
    if (lod2 == 0) { mask0 |= mask2; mask2 = 0u; }
    if (lod3 == 0) { mask0 |= mask3; mask3 = 0u; }
    if (mask2 != 0 && mask3 != 0 && lod2 == lod3) { mask2 |= mask3; mask3 = 0u; }
    if (mask0 != 0)
        appendShadowCasters(actor, push.ranges[actor.rangeBase], mask0, camera, params, diag);
    if (mask2 != 0)
        appendShadowCasters(actor, push.ranges[actor.rangeBase + lod2], mask2, camera, params, diag);
    if (mask3 != 0)
        appendShadowCasters(actor, push.ranges[actor.rangeBase + lod3], mask3, camera, params, diag);
}
