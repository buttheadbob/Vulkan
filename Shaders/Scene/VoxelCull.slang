// GPU-driven voxel drawing: one thread per voxel part record (VoxelPass.VoxelDrawRecord). Visible parts append an
// indexed indirect command and its per-draw data to their arena block's region; the scene then issues one
// vkCmdDrawIndexedIndirectCount per block instead of one CPU draw per part.

// Must match VoxelPass.VoxelDrawRecord (128 bytes).
struct VoxelDrawRecord
{
    float4 row0;            // cell world columns (row-vector convention) with LOD scale; w: translation (high part)
    float4 row1;
    float4 row2;
    float4 translationLow;  // xyz: low part of the absolute translation (double = high + low), w: spherize table slot (1-based, 0 none)
    float4 boundsMin;       // cell bounds in mesh units
    float4 boundsMax;
    float4 voxelOffsetScale;
    uint firstIndex;        // arena index base + part start
    uint indexCount;
    int vertexOffset;       // arena vertex base
    uint block;
};

// Must match VoxelPass.VoxelDrawData (80 bytes) and Scene/Voxel.slang.
struct VoxelDrawData
{
    float4 world0;          // camera-relative
    float4 world1;
    float4 world2;
    float4 voxelOffsetScale;
    uint multiMaterial;
    uint lightMaskLow;      // dynamic lights 0..31 overlapping the cell (the fragment loop tests only these)
    uint lightMaskHigh;     // lights 32..63
    uint pad2;
};

// Must match Common/Environment.slang GpuLight (camera-relative position).
struct LightSphere
{
    float4 positionRange;
    float4 colorFalloff;
    float4 params;
    float4 direction;
    float4 mask;
};

struct DrawIndexedCommand
{
    uint indexCount;
    uint instanceCount;
    uint firstIndex;
    int vertexOffset;
    uint firstInstance;
};

// Must match VoxelPass.VoxelCullParams.
struct VoxelCullParams
{
    float4 viewProjection0; // transposed culling view-projection columns (camera-relative, unjittered)
    float4 viewProjection1;
    float4 viewProjection2;
    float4 viewProjection3;
    float4 cameraHigh;
    float4 cameraLow;
    uint recordCount;
    uint blockCapacity;     // commands per block region
    float maxDistanceSq;
    uint pad;
    LightSphere* lights;    // this frame's dynamic lights (FrameConstants.lights), 0 = none
    uint lightCount;
    uint pad1;
};

struct CullPush
{
    VoxelDrawRecord* records;
    VoxelCullParams* params;
    DrawIndexedCommand* commands;
    VoxelDrawData* draws;
    uint* counts;           // one per block
};

[[vk::push_constant]] ConstantBuffer<CullPush> push;

float4 normalizePlane(float4 p)
{
    float lengthSq = dot(p.xyz, p.xyz);
    return lengthSq > 1e-12 ? p * rsqrt(lengthSq) : p;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void cullMain(uint3 id : SV_DispatchThreadID)
{
    VoxelCullParams params = *push.params;
    uint index = id.x;
    if (index >= params.recordCount)
        return;
    VoxelDrawRecord record = push.records[index];
    if (record.indexCount == 0)
        return;

    // Camera-relative translation from the split absolute translation.
    float3 translation = (float3(record.row0.w, record.row1.w, record.row2.w) - params.cameraHigh.xyz) +
                         (record.translationLow.xyz - params.cameraLow.xyz);

    // World-space AABB of the cell bounds (centre/extent through the matrix).
    float3 localCenter = (record.boundsMin.xyz + record.boundsMax.xyz) * 0.5;
    float3 localExtent = (record.boundsMax.xyz - record.boundsMin.xyz) * 0.5;
    float3 center = float3(dot(record.row0.xyz, localCenter), dot(record.row1.xyz, localCenter),
                           dot(record.row2.xyz, localCenter)) + translation;
    float3 extent = float3(dot(abs(record.row0.xyz), localExtent), dot(abs(record.row1.xyz), localExtent),
                           dot(abs(record.row2.xyz), localExtent));

    // Distance to the box's closest point (CPU path: terrain must not pop at the clip boundary).
    float3 closest = clamp(float3(0.0), center - extent, center + extent);
    if (dot(closest, closest) > params.maxDistanceSq)
        return;

    float4 c0 = params.viewProjection0;
    float4 c1 = params.viewProjection1;
    float4 c2 = params.viewProjection2;
    float4 c3 = params.viewProjection3;
    float4 planes[5] =
    {
        normalizePlane(c3 + c0),
        normalizePlane(c3 - c0),
        normalizePlane(c3 + c1),
        normalizePlane(c3 - c1),
        normalizePlane(c3 - c2),
    };
    [unroll]
    for (uint i = 0; i < 5; i++)
    {
        float4 plane = planes[i];
        float radius = dot(abs(plane.xyz), extent);
        if (dot(plane.xyz, center) + plane.w < -radius)
            return;
    }

    uint slot;
    InterlockedAdd(push.counts[record.block], 1u, slot);
    if (slot >= params.blockCapacity)
        return;
    uint output = record.block * params.blockCapacity + slot;

    DrawIndexedCommand command;
    command.indexCount = record.indexCount;
    command.instanceCount = 1;
    command.firstIndex = record.firstIndex;
    command.vertexOffset = record.vertexOffset;
    command.firstInstance = 0;
    push.commands[output] = command;

    VoxelDrawData draw;
    draw.world0 = float4(record.row0.xyz, translation.x);
    draw.world1 = float4(record.row1.xyz, translation.y);
    draw.world2 = float4(record.row2.xyz, translation.z);
    draw.voxelOffsetScale = record.voxelOffsetScale;
    draw.multiMaterial = asuint(record.boundsMin.w);
    // Lights whose sphere touches the cell box (like the per-actor masks of Scene/Culling.slang).
    uint2 lightMask = uint2(0u, 0u);
    if (params.lights != nullptr)
    {
        uint lightCount = min(params.lightCount, 64u);
        for (uint li = 0; li < lightCount; li++)
        {
            float4 light = params.lights[li].positionRange;
            float3 nearest = clamp(light.xyz, center - extent, center + extent);
            if (light.w > 0.0 && length(light.xyz - nearest) <= light.w)
            {
                if (li < 32u)
                    lightMask.x |= 1u << li;
                else
                    lightMask.y |= 1u << (li - 32u);
            }
        }
    }
    draw.lightMaskLow = lightMask.x;
    draw.lightMaskHigh = lightMask.y;
    draw.pad2 = uint(record.translationLow.w + 0.5); // spherize table slot
    push.draws[output] = draw;
}
