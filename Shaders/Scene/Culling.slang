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
};

// Must match GpuScenePart (80 bytes)
struct ScenePart
{
    DrawMaterial material;
    ModelVertex* vertices;
    uint* indices;
    uint indexStart;
    uint indexCount;
    uint pad0;
    uint pad1;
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
    // Frame lights (GpuLight, 64 B, camera-relative positionRange first): each draw gets a 64-bit mask of
    // the lights overlapping its actor, so the fragment shader skips the others.
    uint64_t lights;
    uint lightCount;
    uint lightPad;
    // Per-cascade shadow command lists ([8 counters, 64 B][8 regions x maxParts], region = kind * 4 +
    // cascade); firstInstance = the shadow draw-data slot. 0: only the cascade mask is used.
    uint64_t cascadeLists;
};

struct LightSphere
{
    float4 positionRange;
    float4 colorFalloff;
    float4 params;
    float4 direction;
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
    uint pad3;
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
static const uint DrawStride = 184;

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

    uint lod = min(push.lodStates[actor.lodStateIndex], actor.lodCount - 1);
    if (params.lodUpdate == 0)
        return lod;

    float distance = length(actor.origin.xyz - params.cameraPosition.xyz);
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

DrawData makeDrawData(SceneActor actor, ScenePart part, float3 camera, CullParams params)
{
    DrawData draw;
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
        draw.vertices = (ModelVertex*)actor.skinnedVertices;
        draw.instances = (CubeInstance*)0;
        draw.instanceStart = 0;
        draw.instanceCount = 1;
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
        draw.vertices = part.vertices;
        draw.instances = (CubeInstance*)actor.instances;
        draw.instanceStart = actor.instanceStart;
        draw.instanceCount = actor.instanceCount;
        // 1024 = MaterialFlags.GenericInstanced: the instance buffer holds MyInstanceData (32 B),
        // not MyCubeInstanceData (64 B).
        if ((actor.flags & 16u) != 0)
            draw.material.flags |= 1024u;
    }

    draw.colorMaskHsv = actor.colorMaskHsv;
    draw.material = part.material;
    draw.indices = part.indices;
    draw.indexStart = part.indexStart;
    draw.indexCount = part.indexCount;
    draw.lightMaskLow = 0xffffffffu;
    draw.lightMaskHigh = 0xffffffffu;
    draw.cascadeMask = 0;
    draw.pad3 = 0;
    return draw;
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

        DrawData draw = makeDrawData(actor, part, camera, params);
        draw.cascadeMask = cascadeMask;
        shadowDraws[slot] = draw;

        if (params.cascadeLists != 0)
        {
            // One command per overlapping cascade, so each cascade pass only launches its own casters.
            uint kind = (actor.flags & 1u) != 0 ? 1u : 0u;
            uint* listCounters = (uint*)params.cascadeLists;
            DrawCommand* lists = (DrawCommand*)(params.cascadeLists + 64);
            command.firstInstance = slot;
            for (uint cascade = 0; cascade < 4; cascade++)
            {
                if ((cascadeMask & (1u << cascade)) == 0)
                    continue;
                uint region = kind * 4u + cascade;
                uint entry;
                InterlockedAdd(listCounters[region], 1u, entry);
                if (entry < params.maxParts)
                    lists[(uint64_t)region * params.maxParts + entry] = command;
            }
        }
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

    // Keep the first-person self actor out of the probe when its bounds surround the camera.
    if (params.shadowCulling == 0 && (actor.flags & 8u) != 0)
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

    uint lod = selectLod(actor, params);
    LodRange range = push.ranges[actor.rangeBase + lod];
    if (range.count == 0)
        return;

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
    if (cameraVisible && params.shadowCulling != 0 && (actor.flags & 16u) != 0)
        InterlockedAdd(diag->genericInstancesDrawn, max(actor.instanceCount, 1u));
    uint64_t base = (actor.flags & 1u) != 0 ? params.bucket1 : params.bucket0;
    uint* counter = (uint*)base;
    DrawCommand* commands = (DrawCommand*)(base + CommandOffset);
    DrawData* draws = (DrawData*)(base + CommandOffset + (uint64_t)params.maxParts * CommandStride);

    uint forwardParts = cameraVisible ? range.count : 0u;
    for (uint partIndex = 0; partIndex < forwardParts; partIndex++)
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

        uint instanceCount = (actor.flags & 8u) != 0 ? 1u : max(actor.instanceCount, 1u);
        InterlockedAdd(diag->triangles, (part.indexCount / 3u) * instanceCount);
        InterlockedAdd(diag->parts, 1u);
        InterlockedAdd(diag->instances, instanceCount);

        DrawCommand command;
        command.indexCount = part.indexCount;
        command.instanceCount = instanceCount;
        command.firstIndex = part.indexStart;
        command.vertexOffset = 0;
        command.firstInstance = 0;
        commands[slot] = command;

        DrawData draw = makeDrawData(actor, part, camera, params);
        draw.lightMaskLow = lightMask.x;
        draw.lightMaskHigh = lightMask.y;
        draws[slot] = draw;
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
    if (cascadeMask == 0)
        return;

    // Skinned actors (characters) cast from the LOD the skinning pass deformed (their vertex buffer only
    // holds that LOD), in every cascade they overlap.
    if ((actor.flags & 8u) != 0)
    {
        appendShadowCasters(actor, range, cascadeMask, camera, params, diag);
        return;
    }

    uint nearMask = cascadeMask & 3u;
    uint farMask = cascadeMask & 12u;
    if (lod == 0)
    {
        appendShadowCasters(actor, push.ranges[actor.rangeBase], cascadeMask, camera, params, diag);
    }
    else
    {
        if (nearMask != 0)
            appendShadowCasters(actor, push.ranges[actor.rangeBase], nearMask, camera, params, diag);
        if (farMask != 0)
            appendShadowCasters(actor, range, farMask, camera, params, diag);
    }
}
