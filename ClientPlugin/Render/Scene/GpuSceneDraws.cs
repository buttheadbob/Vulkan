using System;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using VRageMath;
using VRageRender;
using ClientPlugin.Render.Models;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace ClientPlugin.Render.Scene;

// Persistent per-part record, referenced by the culling compute. Materials/vertices/indices are
// resolved when the actor/model/material changes, not every frame. Must match Culling.slang.
[StructLayout(LayoutKind.Sequential)]
internal struct GpuScenePart
{
    public DrawMaterial Material;
    public ulong Vertices;
    public ulong Indices;
    public uint IndexStart;
    public uint IndexCount;
    public uint MeshletStart; // mesh-shader path: first meshlet descriptor (uint offset in ModelCache.MeshletPool)
    public uint MeshletCount;

    public const uint Size = 80;
}

// One entry per LOD of a cached actor: [start, start+count) in the persistent part buffer.
[StructLayout(LayoutKind.Sequential)]
internal struct GpuLodRange
{
    public uint Start;
    public uint Count;
}

// Per-frame actor state consumed by Culling.slang. All float4s are first so the std430 layout is
// unambiguous; the LOD selection state lives in a separate persistent buffer (lodStateIndex).
[StructLayout(LayoutKind.Sequential)]
internal struct GpuSceneActor
{
    public Vector4 World0;
    public Vector4 World1;
    public Vector4 World2;
    public Vector4 BoxHalf;      // xyz: half size of the model's geometry box along its own axes, around Bounds; 0 = sphere only
    public Vector4 ColorMaskHsv;
    public Vector4 Bounds;       // xyz: absolute bounds center, w: radius
    public Vector4 Origin;       // xyz: absolute origin, w: scale
    public Vector4 LodDistances0; // LOD1..4 switch distances
    public Vector4 LodDistances1; // LOD5..8 switch distances
    public ulong Instances;      // cube instance buffer address, 0 when not instanced
    public ulong SkinnedVertices; // deformed vertex buffer, when Flags has Skinned
    public uint InstanceStart;
    public uint InstanceCount;
    public uint Flags;           // 1: NoBackFaceCulling, 2: DrawOutsideViewDistance, 4: Visible, 8: Skinned, 16: GenericInstances
    public uint RangeBase;       // index into the persistent LOD range buffer
    public uint LodStateIndex;   // index into the persistent LOD state buffer
    public uint LodCount;
    public uint ForcedLod;       // skinned actors use the LOD the skinning pass produced
    public float MaxViewDistance;
    // Previous frame's absolute world rows (TAA motion vectors); ModelPass keeps them equal to World0..2 for
    // actors that did not move this frame.
    public Vector4 PrevWorld0;
    public Vector4 PrevWorld1;
    public Vector4 PrevWorld2;
    // Per-block occlusion (see Culling.slang SceneActor): job + 1, index offset, indices per phase list.
    public uint CubeJob;
    public uint CubeIndexOffset;
    public uint CubeIndexTotal;
    public uint TransparentRange; // GPU transparent parts: LOD range base + 1 (ModelTransparentGpu), 0 = none

    public const uint NoBackFaceCulling = 1u << 0;
    public const uint DrawOutsideViewDistance = 1u << 1;
    public const uint Visible = 1u << 2;
    public const uint Skinned = 1u << 3;
    public const uint GenericInstances = 1u << 4;
    // Moved recently: drawn into the per-frame dynamic shadow layer instead of the cached static one.
    public const uint Dynamic = 1u << 5;
    // Environment vegetation (trees/bushes): the reflection probe and the sky-occlusion map skip these records.
    public const uint Environment = 1u << 6;
    // Just stopped moving: drawn into the static layers of cascades re-baked this frame AND into the dynamic layer of
    // the others, until every cascade it overlaps has been re-baked with it (otherwise its shadow vanished for the
    // 1-4 frames the one-cascade-per-frame re-bake needed; shadow review 2026-12-17).
    public const uint DemotePending = 1u << 7;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CullParams
{
    // VULKAN_DEBUG_ONE_TRIANGLE=1: forward draws keep one triangle; =2: zero instances (command-processor cost only).
    public static readonly uint DebugOneTriangleMode =
        uint.TryParse(System.Environment.GetEnvironmentVariable("VULKAN_DEBUG_ONE_TRIANGLE"), out var oneTriangle) ? oneTriangle : 0u;

    public float LodCoefficient;
    public float ObjectDistanceAdd;
    public float ObjectDistanceMult;
    public float Hysteresis;
    public uint EnableLodSelection;
    public uint LodSelection;
    public uint LodUpdate;
    public uint ActorCount;
    public uint MaxParts;
    public uint TextureSlotBound;
    public ulong Bucket0;
    public ulong Bucket1;
    public ulong Bucket2;
    public ulong Bucket3;
    public ulong Diagnostics;
    public Vector4 CameraPosition;
    public Vector4 SkinnedOffset;   // main-camera-relative -> probe-camera-relative for skinned draws
    public uint DrawAll;
    public uint ShadowCulling;      // 1: append LOD0 shadow casters, 0: probe
    public Vector4 CascadeX0;
    public Vector4 CascadeX1;
    public Vector4 CascadeX2;
    public Vector4 CascadeX3;
    public Vector4 CascadeY0;
    public Vector4 CascadeY1;
    public Vector4 CascadeY2;
    public Vector4 CascadeY3;
    public ulong Lights;      // GpuLight array of the frame (camera-relative), for per-draw light masks
    public uint LightCount;
    public uint LightPad;
    public ulong CascadeLists; // per-cascade shadow command lists (0: shadows use the cascade mask only)
    // Cascades whose static shadow layer is re-rendered this frame (bit per cascade). Static casters are only
    // listed for those; dynamic casters (moving, skinned, environment instances) are listed for every cascade.
    public uint StaticCascadeMask;
    public uint ActorBox;        // bit 0: frustum and occlusion tests with the actor's box, bit 1: LOD distance to it

    // VULKAN_ACTOR_BOX=<bits>: the box tests in use (default 3; 0 = only the bounding sphere). "ab": alternates 0 and 3
    // every 120 frames. 7 with VULKAN_STATS_PASS=occlusion: correctness check, actors hidden by the occlusion test are
    // drawn in the second phase; its fragment count must stay what it is with 3 (newly visible actors only).
    private static readonly string ActorBoxSetting = Environment.GetEnvironmentVariable("VULKAN_ACTOR_BOX");
    public static readonly bool ActorBoxAb = ActorBoxSetting == "ab";
    public static uint ActorBoxMode = uint.TryParse(ActorBoxSetting, out var bits) ? bits : 3u;
    // Two-phase occlusion culling (see Culling.slang): phase, pyramid mip count, per-actor visibility bits,
    // depth pyramid buffer and per-mip (offset, width, height, 0).
    public uint OcclusionPhase;
    public uint HizMipCount;
    public ulong Visibility;
    public ulong Hiz;
    public fixed uint HizMips[64];
    // Per-block occlusion (CubeCull): compacted instance indices and per-job counts; 0 = off.
    public ulong CubeIndices;
    public ulong CubeCounts;
    // Per-tree occlusion (InstanceCull.slang): the same lists for tree sectors; 0 = off.
    public ulong TreeIndices;
    public ulong TreeCounts;
    // Stock per-cascade LOD shifts (MyNewLoddingSettings.CascadeDepths, MyPreparePass) for the far cascades 2/3:
    // lod = min(max(MinLod, mainLod + (visible ? LodShiftVisible : LodShift)), last). Near cascades keep LOD0.
    public uint ShadowLodShiftVisible2;
    public uint ShadowLodShiftVisible3;
    public uint ShadowLodShift2;
    public uint ShadowLodShift3;
    public uint ShadowMinLod2;
    public uint ShadowMinLod3;
    // LodUpdate 3 (per-pass stock lodding, e.g. the probe's MyNewLoddingSettings.Forward):
    // lod = min(max(PassMinLod, mainLod + PassLodShift), last).
    public uint PassLodShift;
    public uint PassMinLod;
    // GPU-driven transparent parts (ModelTransparentGpu.cs); 0 = off (probe/shadow dispatches).
    public ulong TransparentParts;
    public ulong TransparentRanges;
    public ulong TransparentBucketCull;
    public ulong TransparentBucketNoCull;
    public uint TransparentCapacity;
    public uint SkipEnvironment; // probe / sky-occlusion dispatches: skip records flagged Environment
    public float ProbeMinAngular; // reflection-probe faces: skip actors whose bounding sphere subtends less than this (radians); 0 = off
    public uint BlockLod; // 1: block-culled actors draw per-block LOD sub-lists (ModelPass.BlockLodEnabled; main view)
    public uint DebugOneTriangle; // VULKAN_DEBUG_ONE_TRIANGLE=1 (per-draw overhead measurement)
    public uint MeshletMode; // forward draws also write mesh-task commands (VULKAN_MESHLETS=1)
    public float ShadowTexelDistance1; // LOD distance whose pixel is as large as a texel of sun cascade 1-3 (0 = off)
    public float ShadowTexelDistance2;
    public float ShadowTexelDistance3;

    // VULKAN_SHADOW_TEXEL_LOD=<factor>: scales those distances (default 1, 0 = off); "ab" alternates 0 and 1 every 120 frames.
    private static readonly string ShadowTexelSetting = Environment.GetEnvironmentVariable("VULKAN_SHADOW_TEXEL_LOD");
    public static readonly bool ShadowTexelAb = ShadowTexelSetting == "ab";
    public static float ShadowTexelFactor = float.TryParse(ShadowTexelSetting, System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture, out var factor) ? factor : 1f;

    // LOD distances are authored for a 1080-line image with 70 degrees (CameraState.LodCoefficient).
    public static float ShadowTexelDistance(int cascade) => 2f * ShadowMap.Extents[cascade] / ShadowMap.Size /
        (2f * 0.70021f / 1080f) * ShadowTexelFactor / Math.Max(Config.EffectiveModelDetail, 0.01f);
}

// Must match Shaders/Scene/Culling.slang and Scene/Model.slang (240 bytes)
[StructLayout(LayoutKind.Sequential)]
internal struct GpuDrawData
{
    public Vector4 World0;
    public Vector4 World1;
    public Vector4 World2;
    public Vector4 World3;
    public Vector4 ColorMaskHsv;
    public DrawMaterial Material;
    public ulong Vertices;
    public ulong Indices;
    public uint IndexStart;
    public uint IndexCount;
    public uint Pad0;
    public uint Pad1;
    public ulong Instances;
    public uint InstanceStart;
    public uint InstanceCount;
    public uint Pad2;
    public uint MeshletStart; // mesh-shader path: first meshlet descriptor of the part
    public Vector4 PrevWorld0;
    public Vector4 PrevWorld1;
    public Vector4 PrevWorld2;
    public ulong InstanceIndices;
}

// Must match Shaders/Scene/Culling.slang
[StructLayout(LayoutKind.Sequential)]
internal struct CullPushConstants
{
    public Vector4 ViewProjection0;
    public Vector4 ViewProjection1;
    public Vector4 ViewProjection2;
    public Vector4 ViewProjection3;
    public ulong Actors;
    public ulong Parts;
    public ulong Ranges;
    public ulong LodStates;
    public ulong Params;
}

// GPU-driven opaque path. The persistent part/range/LOD-state buffers are owned by ModelPass and
// rebuilt only on render messages; this class owns the per-frame indirect buckets: forward cull and
// no-cull, plus LOD0 shadow caster cull and no-cull. The shadow buckets are always LOD0 so a ship
// switching to LOD1 does not lose its shadows.
internal sealed unsafe class GpuSceneDraws : IDisposable
{
    public const int CommandOffset = 64;
    public const int DrawStride = 240;
    // VkDrawIndexedIndirectCommand: buckets are drawn indexed from the shared model index pool.
    public const int CommandStride = 20;
    // Mesh-shader path (VULKAN_MESHLETS=1): VkDrawMeshTasksIndirectCommandEXT per draw slot, after the draw data.
    public const int MeshCommandStride = 12;
    // Set by ModelPass when the device has mesh shaders and VULKAN_MESHLETS=1: Culling.slang writes mesh commands.
    public bool MeshletsActive;
    public ulong MeshCommandOffset => (ulong)CommandOffset + (ulong)capacities[slot] * (CommandStride + DrawStride);

    // Frame light list (address, count) used for the per-draw light masks of every dispatch.
    public ulong FrameLights { get; set; }

    public uint FrameLightCount { get; set; }
    private const int InitialCapacity = 8192;

    private readonly GpuContext context;
    private readonly GpuBuffer[,] bucketBuffers = new GpuBuffer[FrameLoop.FramesInFlight, 8];
    private readonly GpuBuffer[] diagnosticsBuffers = new GpuBuffer[FrameLoop.FramesInFlight];
    // Separate counters for the occlusion phase-2 and probe dispatches (the main buffer used to sum all three).
    private readonly GpuBuffer[] occlusionDiagnosticsBuffers = new GpuBuffer[FrameLoop.FramesInFlight];
    private readonly GpuBuffer[] probeDiagnosticsBuffers = new GpuBuffer[FrameLoop.FramesInFlight];
    // Per-cascade shadow lists: [8 counters, 64 B][8 regions x capacity x 20 B]; region = kind * 4 + cascade
    // (kind 0: back-face culled, 1: no culling). firstInstance carries the shadow draw-data index.
    private readonly GpuBuffer[] cascadeListBuffers = new GpuBuffer[FrameLoop.FramesInFlight];
    private readonly bool cascadeListsSupported;
    private readonly int[] capacities = new int[FrameLoop.FramesInFlight];
    private readonly VkPipeline pipeline;
    private int slot;

    public GpuDiagnosticsCounters Counters { get; private set; }
    public GpuDiagnosticsCounters OcclusionCounters { get; private set; }
    public GpuDiagnosticsCounters ProbeCounters { get; private set; }

    // GPU-driven transparent parts (ModelTransparentGpu.cs): the part records and per-actor LOD ranges of this frame
    // (set by ModelPass before Begin) and four buckets per frame slot: [phase 1 | phase 2] x [culled | two-sided],
    // laid out like the opaque buckets (counter, commands, then TransparentDraw records).
    public const int TransparentDrawStride = 96;
    public ulong TransparentParts { get; set; }
    public ulong TransparentRanges { get; set; }
    public int TransparentPartCount { get; set; }
    private readonly GpuBuffer[,] transparentBuckets = new GpuBuffer[FrameLoop.FramesInFlight, 4];
    private readonly int[] transparentCapacities = new int[FrameLoop.FramesInFlight];
    private bool transparentActive;

    public bool TransparentActive => transparentActive;

    public VkBuffer TransparentBucketBuffer(int bucket) => transparentBuckets[slot, bucket].Handle;

    public ulong TransparentDrawsAddress(int bucket) => transparentBuckets[slot, bucket].DeviceAddress +
        (ulong)(CommandOffset + transparentCapacities[slot] * CommandStride);

    public uint TransparentCapacity => (uint)transparentCapacities[slot];

    private void BeginTransparent()
    {
        transparentActive = TransparentParts != 0 && TransparentPartCount > 0;
        if (!transparentActive)
            return;
        var needed = TransparentPartCount;
        if (transparentCapacities[slot] < needed || transparentBuckets[slot, 0] == null)
        {
            var capacity = Math.Max(Math.Max(needed, 1024), transparentCapacities[slot] * 2);
            var size = (ulong)(CommandOffset + capacity * CommandStride + capacity * TransparentDrawStride);
            for (var bucket = 0; bucket < 4; bucket++)
            {
                transparentBuckets[slot, bucket]?.Dispose();
                transparentBuckets[slot, bucket] = GpuBuffer.Create(context, size,
                    VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.IndirectBuffer, hostVisible: true);
                transparentBuckets[slot, bucket].DebugName = $"transparent bucket {bucket}";
            }
            transparentCapacities[slot] = capacity;
        }
        for (var bucket = 0; bucket < 4; bucket++)
            *(uint*)transparentBuckets[slot, bucket].Mapped = 0;
    }

    // Fills the transparent fields of a forward dispatch (phase 0/1: buckets 0/1, phase 2: buckets 2/3).
    private void SetTransparent(ref CullParams parameters, int phase)
    {
        if (!transparentActive)
            return;
        var first = phase == 2 ? 2 : 0;
        parameters.TransparentParts = TransparentParts;
        parameters.TransparentRanges = TransparentRanges;
        parameters.TransparentBucketCull = transparentBuckets[slot, first].DeviceAddress;
        parameters.TransparentBucketNoCull = transparentBuckets[slot, first + 1].DeviceAddress;
        parameters.TransparentCapacity = (uint)transparentCapacities[slot];
    }

    public GpuSceneDraws(GpuContext context)
    {
        this.context = context;
        pipeline = BuildPipeline(context);
        cascadeListsSupported = context.Device.Caps.DrawIndirectFirstInstance;
        for (var i = 0; i < diagnosticsBuffers.Length; i++)
        {
            diagnosticsBuffers[i] = GpuBuffer.Create(context, (ulong)sizeof(GpuDiagnosticsCounters),
                VkBufferUsageFlags.StorageBuffer, hostVisible: true);
            occlusionDiagnosticsBuffers[i] = GpuBuffer.Create(context, (ulong)sizeof(GpuDiagnosticsCounters),
                VkBufferUsageFlags.StorageBuffer, hostVisible: true);
            probeDiagnosticsBuffers[i] = GpuBuffer.Create(context, (ulong)sizeof(GpuDiagnosticsCounters),
                VkBufferUsageFlags.StorageBuffer, hostVisible: true);
        }
    }

    private static VkPipeline BuildPipeline(GpuContext context)
    {
        var api = context.Device.Api;
        var module = ShaderModule.Create(context.Device, ShaderBytecode.Culling.Code);
        try
        {
            using var names = new VkStringArray([ShaderBytecode.Culling.Main]);
            var stage = new VkPipelineShaderStageCreateInfo
            {
                stage = VkShaderStageFlags.Compute,
                module = module,
                pName = ((byte**)names)[0],
            };
            var createInfo = new VkComputePipelineCreateInfo
            {
                stage = stage,
                layout = context.Bindless.PipelineLayout,
            };

            VkPipeline created;
            api.vkCreateComputePipelines(context.Device.PipelineCache, 1, &createInfo, null, &created)
                .CheckResult("vkCreateComputePipelines (culling)");
            return created;
        }
        finally
        {
            api.vkDestroyShaderModule(module, null);
        }
    }

    public Action BeforeSlotReuse; // mesh path: ModelPass.UpdateMeshletGuard

    // VULKAN_SHADOW_CHECK=1: every 60 frames, checks on the CPU that each command of the per-cascade shadow lists points at
    // its own draw data (a mismatch makes the vertex stage follow a wild address and hangs the GPU, 2026-12-17 20:00).
    // "dry": the same check, but the model casters are not drawn, so a wrong list is harmless. Use it first after any
    // change to appendShadowCasters (Scene/Culling.slang) or DrawShadowCasters.
    private static readonly string ShadowCheckSetting = Environment.GetEnvironmentVariable("VULKAN_SHADOW_CHECK");
    public static readonly bool ShadowCheck = ShadowCheckSetting is "1" or "dry";
    public static readonly bool ShadowCheckDry = ShadowCheckSetting == "dry";
    private int shadowCheckFrame;

    private void CheckShadowLists()
    {
        var lists = cascadeListBuffers[slot];
        if (lists == null)
            return;
        var capacity = (uint)capacities[slot];
        var counters = (uint*)lists.Mapped;
        var total = 0u;
        var maskedCommands = 0u;
        var bad = 0u;
        var first = "";
        for (var region = 0; region < CascadeListRegions; region++)
        {
            var kind = region / 4;
            var cascade = region % 4;
            var bucket = (byte*)bucketBuffers[slot, (kind & 1) != 0 ? 3 : 2].Mapped; // as in ModelPass.DrawShadowCasters
            var drawCount = Math.Min(*(uint*)bucket, capacity);
            var draws = (GpuDrawData*)(bucket + CommandOffset + (long)capacity * CommandStride);
            var commands = (uint*)((byte*)lists.Mapped + CascadeListCommandOffset(kind, cascade));
            var count = Math.Min(counters[region], capacity);
            for (var i = 0u; i < count; i++)
            {
                var command = commands + i * (CommandStride / sizeof(uint));
                var drawSlot = command[4];
                total++;
                string problem = null;
                if (drawSlot >= drawCount)
                    problem = $"draw slot {drawSlot} of {drawCount}";
                else
                {
                    var draw = draws + drawSlot;
                    var masked = (draw->Material.Flags & 40u) == 40u;
                    if (masked)
                        maskedCommands++;
                    if (draw->IndexCount != command[0] || draw->IndexStart != command[2])
                        problem = $"draw slot {drawSlot} belongs to another part";
                    else if (draw->Vertices == 0 || (draw->Pad2 & (1u << cascade)) == 0)
                        problem = $"draw slot {drawSlot}: vertices 0x{draw->Vertices:X}, cascade mask {draw->Pad2}";
                }
                if (problem != null && bad++ == 0)
                    first = $", first: kind {kind} cascade {cascade} command {i}: {problem}";
            }
        }
        RenderLog.Info($"Shadow list check: {total} commands ({maskedCommands} alpha-masked), {bad} bad{first}");
    }

    public void Begin(int frameSlot, int maxDraws)
    {
        slot = frameSlot;
        // The fence for this slot was waited on, so the previous use's counters are complete.
        peakDemand[slot] = MeasureDemand(frameSlot);
        BeforeSlotReuse?.Invoke(); // the slot's finished buckets are still intact here
        if (ShadowCheck && ++shadowCheckFrame % 60 == 0)
            CheckShadowLists();
        Counters = *(GpuDiagnosticsCounters*)diagnosticsBuffers[slot].Mapped;
        OcclusionCounters = *(GpuDiagnosticsCounters*)occlusionDiagnosticsBuffers[slot].Mapped;
        ProbeCounters = *(GpuDiagnosticsCounters*)probeDiagnosticsBuffers[slot].Mapped;
        *(GpuDiagnosticsCounters*)occlusionDiagnosticsBuffers[slot].Mapped = default;
        *(GpuDiagnosticsCounters*)probeDiagnosticsBuffers[slot].Mapped = default;
        var counters = (GpuDiagnosticsCounters*)diagnosticsBuffers[slot].Mapped;
        *counters = default;
        counters->FirstInvalidPart = uint.MaxValue;
        counters->FirstInvalidSlot = uint.MaxValue;
        counters->FirstInvalidDrawPart = uint.MaxValue;
        counters->FirstInvalidDrawKind = uint.MaxValue;
        EnsureCapacity(maxDraws);
        for (var bucket = 0; bucket < 8; bucket++)
        {
            if (bucket is 4 or 5)
                continue; // probe buckets are reset on the GPU
            *(uint*)bucketBuffers[slot, bucket].Mapped = 0;
        }
        if (cascadeListBuffers[slot] != null)
            new Span<uint>((void*)cascadeListBuffers[slot].Mapped, CascadeListRegions).Clear();
        BeginTransparent();
    }

    // Regions are kind * 4 + cascade; kind = back-face culled (0) / no culling (1), +2 for dynamic casters.
    public const int CascadeListRegions = 16;

    public bool CascadeListsEnabled => cascadeListsSupported && cascadeListBuffers[slot] != null;

    public VkBuffer CascadeListBuffer => cascadeListBuffers[slot].Handle;

    public ulong CascadeListCommandOffset(int kind, int cascade) =>
        64ul + (ulong)(kind * 4 + cascade) * (ulong)capacities[slot] * CommandStride;

    public static ulong CascadeListCountOffset(int kind, int cascade) => (ulong)(kind * 4 + cascade) * sizeof(uint);

    // The culling shader derives its planes from these columns, replacing the old CPU Frustum.
    private static void GetViewProjectionColumns(Matrix matrix,
        out Vector4 c0, out Vector4 c1, out Vector4 c2, out Vector4 c3)
    {
        c0 = new Vector4(matrix.M11, matrix.M21, matrix.M31, matrix.M41);
        c1 = new Vector4(matrix.M12, matrix.M22, matrix.M32, matrix.M42);
        c2 = new Vector4(matrix.M13, matrix.M23, matrix.M33, matrix.M43);
        c3 = new Vector4(matrix.M14, matrix.M24, matrix.M34, matrix.M44);
    }

    public void EnsureProbeBuckets(VkCommandBuffer commands)
    {
        // Whole-cube capture records several probe faces into one command buffer, so the CPU-side
        // counter reset in Begin() would happen before the GPU executes any of them. Reset the
        // counters on the GPU instead, between faces.
        var api = context.Device.Api;
        var waitForPreviousFace = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.DrawIndirect | context.Device.GeometryStages,
            srcAccessMask = VkAccessFlags2.IndirectCommandRead | VkAccessFlags2.ShaderRead,
            dstStageMask = VkPipelineStageFlags2.Transfer | VkPipelineStageFlags2.ComputeShader,
            dstAccessMask = VkAccessFlags2.TransferWrite | VkAccessFlags2.ShaderRead |
                            VkAccessFlags2.ShaderWrite,
        };
        var waitInfo = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &waitForPreviousFace };
        api.vkCmdPipelineBarrier2(commands, &waitInfo);

        for (var bucket = 4; bucket < 6; bucket++)
            api.vkCmdFillBuffer(commands, bucketBuffers[slot, bucket].Handle, 0, sizeof(uint), 0);
    }

    // The largest number of draws any bucket / cascade list was asked for during this slot's previous use (the GPU keeps
    // counting past the capacity, so an overflow shows as demand above it). Read before the counters are reset.
    private readonly int[] peakDemand = new int[FrameLoop.FramesInFlight];
    private readonly int[] shrinkFrames = new int[FrameLoop.FramesInFlight];

    private int MeasureDemand(int frameSlot)
    {
        var demand = 0u;
        for (var bucket = 0; bucket < 8; bucket++)
        {
            var buffer = bucketBuffers[frameSlot, bucket];
            if (buffer != null)
                demand = Math.Max(demand, *(uint*)buffer.Mapped);
        }
        var lists = cascadeListBuffers[frameSlot];
        if (lists != null)
        {
            var counters = (uint*)lists.Mapped;
            for (var region = 0; region < CascadeListRegions; region++)
                demand = Math.Max(demand, counters[region]);
        }
        return (int)Math.Min(demand, int.MaxValue / 4u);
    }

    // Bucket capacity follows the measured demand (+50 % and a floor) instead of the total part count of the scene: the
    // buckets hold 260 bytes per entry in 8 buckets x 3 frame slots, and a 426k-part scene drew ~6-14k per frame
    // (3 GB reserved for ~2 % use). Grows at once when the demand rises, shrinks only after ~10 s well below capacity.
    // A sudden jump (teleport into a dense area) truncates draws for at most the frames until the slot comes round again.
    private void EnsureCapacity(int needed)
    {
        var capacity = capacities[slot];
        var cap = Math.Max(needed, InitialCapacity);
        var demand = peakDemand[slot];
        var target = capacity == 0
            ? Math.Min(cap, 65536)
            : Math.Clamp(demand + demand / 2 + 2048, InitialCapacity, cap);
        if (capacity != 0 && bucketBuffers[slot, 0] != null)
        {
            if (capacity >= target)
            {
                shrinkFrames[slot] = capacity > target * 4 ? shrinkFrames[slot] + 1 : 0;
                if (shrinkFrames[slot] < 600)
                    return;
            }
            else
                target = Math.Min(cap, Math.Max(target, capacity + capacity / 2)); // grow with some slack
        }
        shrinkFrames[slot] = 0;

        var newCapacity = target;
        var bucketSize = (ulong)(CommandOffset + newCapacity * CommandStride + newCapacity * DrawStride) +
                         (MeshletBuilder.Enabled ? (ulong)newCapacity * MeshCommandStride : 0ul);
        for (var bucket = 0; bucket < 8; bucket++)
        {
            bucketBuffers[slot, bucket]?.Dispose();
            bucketBuffers[slot, bucket] = GpuBuffer.Create(context, bucketSize,
                VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.IndirectBuffer |
                VkBufferUsageFlags.TransferDst, hostVisible: true, deviceLocalPreferred: true);
            *(uint*)bucketBuffers[slot, bucket].Mapped = 0;
        }

        if (cascadeListsSupported)
        {
            cascadeListBuffers[slot]?.Dispose();
            cascadeListBuffers[slot] = GpuBuffer.Create(context, 64ul + (ulong)CascadeListRegions * (ulong)newCapacity * CommandStride,
                VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.IndirectBuffer, hostVisible: true,
                deviceLocalPreferred: true);
            cascadeListBuffers[slot].DebugName = "shadow cascade lists";
            new Span<uint>((void*)cascadeListBuffers[slot].Mapped, CascadeListRegions).Clear();
        }

        if (capacity != 0)
            RenderLog.Info($"Draw buckets (slot {slot}): capacity {capacity:N0} -> {newCapacity:N0} entries " +
                           $"(demand {demand:N0}, {needed:N0} cached parts, {bucketSize * 8 >> 20} MB buckets)");
        capacities[slot] = newCapacity;
    }

    private long actorBoxFrame;

    public void Dispatch(VkCommandBuffer commands, Matrix cullingViewProjection, Vector3D cameraPosition,
        float lodCoefficient, ulong actors, uint actorCount, ulong parts, ulong ranges, ulong lodStates,
        MyNewLoddingSettings lodding, uint textureSlotBound, Matrix[] cascades = null, uint staticCascadeMask = 0xFu,
        ulong occlusionVisibility = 0, ulong cubeIndices = 0, ulong cubeCounts = 0, ulong treeIndices = 0,
        ulong treeCounts = 0)
    {
        if (actorCount == 0)
            return;
        if (CullParams.ActorBoxAb)
            CullParams.ActorBoxMode = actorBoxFrame++ / 120 % 2 == 0 ? 3u : 0u;
        if (CullParams.ShadowTexelAb)
            CullParams.ShadowTexelFactor = actorBoxFrame++ / 120 % 2 == 0 ? 1f : 0f;

        var api = context.Device.Api;
        var hostBarrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.Host,
            srcAccessMask = VkAccessFlags2.HostWrite,
            // The culling dispatch reads the actor/cull data; the vertex stage reads the compacted
            // per-view instance list written into the same transient buffer.
            dstStageMask = VkPipelineStageFlags2.ComputeShader | context.Device.GeometryStages,
            dstAccessMask = VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite,
        };
        var hostDependency = new VkDependencyInfo
        {
            memoryBarrierCount = 1,
            pMemoryBarriers = &hostBarrier,
        };
        api.vkCmdPipelineBarrier2(commands, &hostDependency);

        GetViewProjectionColumns(cullingViewProjection,
            out var vp0, out var vp1, out var vp2, out var vp3);

        var settings = MyGlobalLoddingSettings.Default;
        var cascade2 = CascadeLodding(lodding, 2);
        var cascade3 = CascadeLodding(lodding, 3);
        var parameters = new CullParams
        {
            ShadowLodShiftVisible2 = (uint)Math.Clamp(cascade2.LodShiftVisible, 0, 7),
            ShadowLodShiftVisible3 = (uint)Math.Clamp(cascade3.LodShiftVisible, 0, 7),
            ShadowLodShift2 = (uint)Math.Clamp(cascade2.LodShift, 0, 7),
            ShadowLodShift3 = (uint)Math.Clamp(cascade3.LodShift, 0, 7),
            ShadowMinLod2 = (uint)Math.Clamp(cascade2.MinLod, 0, 7),
            ShadowMinLod3 = (uint)Math.Clamp(cascade3.MinLod, 0, 7),
            ShadowTexelDistance1 = CullParams.ShadowTexelDistance(1),
            ShadowTexelDistance2 = CullParams.ShadowTexelDistance(2),
            ShadowTexelDistance3 = CullParams.ShadowTexelDistance(3),
            LodCoefficient = lodCoefficient,
            ObjectDistanceAdd = settings.ObjectDistanceAdd,
            ObjectDistanceMult = settings.ObjectDistanceMult,
            Hysteresis = settings.HisteresisRatio,
            EnableLodSelection = settings.EnableLodSelection ? 1u : 0u,
            LodSelection = (uint)Math.Clamp(settings.LodSelection, 0, 7),
            LodUpdate = settings.IsUpdateEnabled ? 1u : 0u,
            ActorCount = actorCount,
            MaxParts = (uint)capacities[slot],
            TextureSlotBound = textureSlotBound,
            Bucket0 = bucketBuffers[slot, 0].DeviceAddress,
            Bucket1 = bucketBuffers[slot, 1].DeviceAddress,
            Bucket2 = bucketBuffers[slot, 2].DeviceAddress,
            Bucket3 = bucketBuffers[slot, 3].DeviceAddress,
            Diagnostics = diagnosticsBuffers[slot].DeviceAddress,
            CameraPosition = new Vector4((Vector3)cameraPosition, 0),
            SkinnedOffset = Vector4.Zero,
            DrawAll = 0,
            ShadowCulling = 1u,
            Lights = FrameLights,
            LightCount = FrameLightCount,
            CascadeLists = CascadeListsEnabled ? cascadeListBuffers[slot].DeviceAddress : 0,
            StaticCascadeMask = staticCascadeMask,
            // Phase 1 of occlusion culling: forward-draw only what was visible last frame.
            OcclusionPhase = occlusionVisibility != 0 ? 1u : 0u,
            Visibility = occlusionVisibility,
            CubeIndices = occlusionVisibility != 0 ? cubeIndices : 0,
            CubeCounts = occlusionVisibility != 0 ? cubeCounts : 0,
            BlockLod = occlusionVisibility != 0 && cubeIndices != 0 && ModelPass.BlockLodEnabled ? 1u : 0u,
            MeshletMode = MeshletsActive ? 1u : 0u,
            DebugOneTriangle = CullParams.DebugOneTriangleMode,
            ActorBox = CullParams.ActorBoxMode,
            TreeIndices = occlusionVisibility != 0 ? treeIndices : 0,
            TreeCounts = occlusionVisibility != 0 ? treeCounts : 0,
        };
        SetTransparent(ref parameters, occlusionVisibility != 0 ? 1 : 0);
        if (cascades is { Length: >= 4 })
        {
            // Transposed x/y rows of each camera-relative cascade view-projection (ortho, w = 1).
            static Vector4 X(Matrix m) => new(m.M11, m.M21, m.M31, m.M41);
            static Vector4 Y(Matrix m) => new(m.M12, m.M22, m.M32, m.M42);
            parameters.CascadeX0 = X(cascades[0]); parameters.CascadeY0 = Y(cascades[0]);
            parameters.CascadeX1 = X(cascades[1]); parameters.CascadeY1 = Y(cascades[1]);
            parameters.CascadeX2 = X(cascades[2]); parameters.CascadeY2 = Y(cascades[2]);
            parameters.CascadeX3 = X(cascades[3]); parameters.CascadeY3 = Y(cascades[3]);
        }
        var paramsAllocation = context.Transient.Allocate<CullParams>();
        paramsAllocation.As<CullParams>() = parameters;

        var push = new CullPushConstants
        {
            ViewProjection0 = vp0,
            ViewProjection1 = vp1,
            ViewProjection2 = vp2,
            ViewProjection3 = vp3,
            Actors = actors,
            Parts = parts,
            Ranges = ranges,
            LodStates = lodStates,
            Params = paramsAllocation.Address,
        };

        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, pipeline);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(CullPushConstants), &push);
        api.vkCmdDispatch(commands, (actorCount + 63) / 64, 1, 1);

        var drawBarrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ComputeShader,
            srcAccessMask = VkAccessFlags2.ShaderWrite,
            dstStageMask = context.Device.GeometryStages | VkPipelineStageFlags2.DrawIndirect,
            dstAccessMask = VkAccessFlags2.ShaderRead | VkAccessFlags2.IndirectCommandRead,
        };
        var drawDependency = new VkDependencyInfo
        {
            memoryBarrierCount = 1,
            pMemoryBarriers = &drawBarrier,
        };
        api.vkCmdPipelineBarrier2(commands, &drawDependency);
    }

    // Phase 2 of occlusion culling: forward-only re-test of the frustum-visible actors against the depth pyramid
    // built from phase 1; newly visible actors are appended to buckets 6/7, all visibility bits updated.
    public void DispatchOcclusion(VkCommandBuffer commands, Matrix cullingViewProjection, Vector3D cameraPosition,
        float lodCoefficient, ulong actors, uint actorCount, ulong parts, ulong ranges, ulong lodStates,
        MyNewLoddingSettings lodding, uint textureSlotBound, ulong visibility, ulong hiz, ReadOnlySpan<uint> mips,
        uint mipCount, ulong cubeIndices = 0, ulong cubeCounts = 0, ulong treeIndices = 0, ulong treeCounts = 0)
    {
        if (actorCount == 0)
            return;
        var api = context.Device.Api;
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.Host,
            srcAccessMask = VkAccessFlags2.ShaderWrite | VkAccessFlags2.HostWrite,
            dstStageMask = VkPipelineStageFlags2.ComputeShader,
            dstAccessMask = VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        api.vkCmdPipelineBarrier2(commands, &dependency);

        GetViewProjectionColumns(cullingViewProjection, out var vp0, out var vp1, out var vp2, out var vp3);
        var settings = MyGlobalLoddingSettings.Default;
        var parameters = new CullParams
        {
            LodCoefficient = lodCoefficient,
            ObjectDistanceAdd = settings.ObjectDistanceAdd,
            ObjectDistanceMult = settings.ObjectDistanceMult,
            Hysteresis = settings.HisteresisRatio,
            EnableLodSelection = settings.EnableLodSelection ? 1u : 0u,
            LodSelection = (uint)Math.Clamp(settings.LodSelection, 0, 7),
            LodUpdate = 0, // phase 1 already selected this frame's LODs
            ActorCount = actorCount,
            MaxParts = (uint)capacities[slot],
            TextureSlotBound = textureSlotBound,
            Bucket0 = bucketBuffers[slot, 6].DeviceAddress,
            Bucket1 = bucketBuffers[slot, 7].DeviceAddress,
            Bucket2 = bucketBuffers[slot, 6].DeviceAddress,
            Bucket3 = bucketBuffers[slot, 7].DeviceAddress,
            Diagnostics = occlusionDiagnosticsBuffers[slot].DeviceAddress,
            CameraPosition = new Vector4((Vector3)cameraPosition, 0),
            DrawAll = 0,
            ShadowCulling = 0,
            Lights = FrameLights,
            LightCount = FrameLightCount,
            OcclusionPhase = 2,
            HizMipCount = mipCount,
            CubeIndices = cubeIndices,
            CubeCounts = cubeCounts,
            BlockLod = cubeIndices != 0 && ModelPass.BlockLodEnabled ? 1u : 0u,
            MeshletMode = MeshletsActive ? 1u : 0u,
            DebugOneTriangle = CullParams.DebugOneTriangleMode,
            ActorBox = CullParams.ActorBoxMode,
            TreeIndices = treeIndices,
            TreeCounts = treeCounts,
            Visibility = visibility,
            Hiz = hiz,
        };
        SetTransparent(ref parameters, 2);
        for (var i = 0; i < Math.Min(mips.Length, 64); i++)
            parameters.HizMips[i] = mips[i];
        var paramsAllocation = context.Transient.Allocate<CullParams>();
        paramsAllocation.As<CullParams>() = parameters;
        var push = new CullPushConstants
        {
            ViewProjection0 = vp0, ViewProjection1 = vp1, ViewProjection2 = vp2, ViewProjection3 = vp3,
            Actors = actors, Parts = parts, Ranges = ranges, LodStates = lodStates,
            Params = paramsAllocation.Address,
        };
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, pipeline);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(CullPushConstants), &push);
        api.vkCmdDispatch(commands, (actorCount + 63) / 64, 1, 1);

        var drawBarrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ComputeShader,
            srcAccessMask = VkAccessFlags2.ShaderWrite,
            dstStageMask = context.Device.GeometryStages | VkPipelineStageFlags2.DrawIndirect |
                           VkPipelineStageFlags2.FragmentShader,
            dstAccessMask = VkAccessFlags2.ShaderRead | VkAccessFlags2.IndirectCommandRead,
        };
        var drawDependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &drawBarrier };
        api.vkCmdPipelineBarrier2(commands, &drawDependency);
    }

    // The game's cascade lodding (Environment.sbc CascadeDepths; the last entry repeats like stock SetLoddingSetting).
    // VULKAN_NO_SHADOW_LOD_SHIFT=1: far cascades use the main view's LOD (the previous behaviour, A/B).
    private static readonly bool NoShadowLodShift = Environment.GetEnvironmentVariable("VULKAN_NO_SHADOW_LOD_SHIFT") == "1";

    private static MyPassLoddingSetting CascadeLodding(MyNewLoddingSettings lodding, int cascade)
    {
        if (NoShadowLodShift)
            return default;
        var depths = lodding?.CascadeDepths;
        if (depths == null || depths.Length == 0)
            return default;
        return depths[Math.Min(cascade, depths.Length - 1)];
    }

    public void DispatchProbe(VkCommandBuffer commands, Matrix cullingViewProjection, Vector3D cameraPosition,
        float lodCoefficient, ulong actors, uint actorCount, ulong parts, ulong ranges, ulong lodStates,
        MyNewLoddingSettings lodding, Vector3 skinnedOffset, uint textureSlotBound, uint lodMode = 0,
        MyPassLoddingSetting passLodding = default, bool skipEnvironment = true, float probeMinAngular = 0f)
    {
        if (actorCount == 0)
            return;

        var api = context.Device.Api;
        EnsureProbeBuckets(commands);
        var hostBarrier = new VkMemoryBarrier2
        {
            // Compute is included so the main view's LOD-state writes are visible to the probe
            // cull dispatches (the probe reads that state with LodUpdate = 0).
            srcStageMask = VkPipelineStageFlags2.Host | VkPipelineStageFlags2.Transfer |
                           VkPipelineStageFlags2.ComputeShader,
            srcAccessMask = VkAccessFlags2.HostWrite | VkAccessFlags2.TransferWrite |
                            VkAccessFlags2.ShaderWrite,
            dstStageMask = VkPipelineStageFlags2.ComputeShader,
            dstAccessMask = VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite,
        };
        var hostDependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &hostBarrier };
        api.vkCmdPipelineBarrier2(commands, &hostDependency);

        GetViewProjectionColumns(cullingViewProjection,
            out var vp0, out var vp1, out var vp2, out var vp3);
        var settings = MyGlobalLoddingSettings.Default;
        var parameters = new CullParams
        {
            LodCoefficient = lodCoefficient,
            ObjectDistanceAdd = settings.ObjectDistanceAdd,
            ObjectDistanceMult = settings.ObjectDistanceMult,
            Hysteresis = settings.HisteresisRatio,
            EnableLodSelection = settings.EnableLodSelection ? 1u : 0u,
            LodSelection = (uint)Math.Clamp(settings.LodSelection, 0, 7),
            // The probe uses the main view's LOD state: re-selecting from a different capture
            // position would both corrupt the main LOD state and mismatch skinned vertex buffers.
            LodUpdate = lodMode, // 0: the main view's LODs; 2: coarsest (sky-occlusion map); 3: passLodding
            PassLodShift = (uint)Math.Clamp(passLodding.LodShiftVisible, 0, 15),
            PassMinLod = (uint)Math.Clamp(passLodding.MinLod, 0, 15),
            ActorCount = actorCount,
            SkipEnvironment = skipEnvironment ? 1u : 0u,
            ProbeMinAngular = probeMinAngular,
            ActorBox = CullParams.ActorBoxMode,
            MaxParts = (uint)capacities[slot],
            TextureSlotBound = textureSlotBound,
            Bucket0 = bucketBuffers[slot, 4].DeviceAddress,
            Bucket1 = bucketBuffers[slot, 5].DeviceAddress,
            Bucket2 = bucketBuffers[slot, 4].DeviceAddress,
            Bucket3 = bucketBuffers[slot, 5].DeviceAddress,
            Diagnostics = probeDiagnosticsBuffers[slot].DeviceAddress,
            CameraPosition = new Vector4((Vector3)cameraPosition, 0),
            SkinnedOffset = new Vector4(skinnedOffset, 0),
            DrawAll = 0,
            ShadowCulling = 0,
            Lights = FrameLights,
            LightCount = FrameLightCount,
        };
        var paramsAllocation = context.Transient.Allocate<CullParams>();
        paramsAllocation.As<CullParams>() = parameters;
        var push = new CullPushConstants
        {
            ViewProjection0 = vp0, ViewProjection1 = vp1, ViewProjection2 = vp2, ViewProjection3 = vp3,
            Actors = actors, Parts = parts, Ranges = ranges, LodStates = lodStates,
            Params = paramsAllocation.Address,
        };
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, pipeline);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(CullPushConstants), &push);
        api.vkCmdDispatch(commands, (actorCount + 63) / 64, 1, 1);
        var drawBarrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ComputeShader,
            srcAccessMask = VkAccessFlags2.ShaderWrite,
            dstStageMask = context.Device.GeometryStages | VkPipelineStageFlags2.DrawIndirect,
            dstAccessMask = VkAccessFlags2.ShaderRead | VkAccessFlags2.IndirectCommandRead,
        };
        var drawDependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &drawBarrier };
        api.vkCmdPipelineBarrier2(commands, &drawDependency);
    }

    // Device-lost forensics: the bucket command and draw-data buffers are host visible, so after a
    // fault we can print what the culling compute produced for that frame. Any draw with a null
    // vertex/index pointer, an instanced draw without instances, or a material slot at or above the
    // written texture range is reported with its command slot and world position.
    public unsafe void DumpFrame(int frameSlot, uint textureSlotBound)
    {
        if (frameSlot < 0 || frameSlot >= FrameLoop.FramesInFlight)
            return;

        var capacity = capacities[frameSlot];
        if (capacity == 0)
            return;

        for (var bucket = 0; bucket < 8; bucket++)
        {
            var buffer = bucketBuffers[frameSlot, bucket];
            if (buffer == null)
                continue;

            var mapped = buffer.Mapped;
            var count = *(uint*)mapped;
            var draws = (GpuDrawData*)(mapped + CommandOffset + (ulong)capacity * CommandStride);
            var limit = Math.Min(count, (uint)capacity);
            var bad = 0;
            var reported = 0;
            for (var i = 0u; i < limit; i++)
            {
                var draw = draws[i];
                var instanced = (draw.Material.Flags & DrawMaterial.Instanced) != 0;
                var invalid = draw.Vertices == 0 || draw.Indices == 0 ||
                              (instanced && draw.Instances == 0) ||
                              (textureSlotBound != 0 &&
                               (draw.Material.ColorMetal >= textureSlotBound ||
                                draw.Material.NormalGloss >= textureSlotBound ||
                                draw.Material.Extensions >= textureSlotBound ||
                                draw.Material.Alphamask >= textureSlotBound));
                if (!invalid)
                    continue;

                bad++;
                if (reported++ >= 8)
                    continue;

                RenderLog.Error($"GPU draw bucket {bucket} slot {i}: vertices 0x{draw.Vertices:X}, " +
                                $"indices 0x{draw.Indices:X}, instances 0x{draw.Instances:X} x{draw.InstanceCount}, " +
                                $"index {draw.IndexStart}+{draw.IndexCount}, flags 0x{draw.Material.Flags:X}, " +
                                $"slots {draw.Material.ColorMetal}/{draw.Material.NormalGloss}/" +
                                $"{draw.Material.Extensions}/{draw.Material.Alphamask}, " +
                                $"world {draw.World3.X:F1},{draw.World3.Y:F1},{draw.World3.Z:F1}");
            }

            RenderLog.Error($"GPU draw bucket {bucket}: count {count}, capacity {capacity}, invalid {bad}");
        }
    }

    // Guard for the mesh path: checks on the CPU the task commands the culling shader wrote for this slot's previous frame
    // (finished: call it before the slot is reused). Returns null when all are valid, otherwise the first problem.
    // sample: check at most this many commands per bucket, a different part each time (the buckets are video memory: a full
    // check of 16k commands costs the CPU ~80 ms).
    public unsafe string CheckMeshCommands(int sample, out MeshCommandStats stats)
    {
        stats = default;
        uint commands = 0, largestX = 0, largestY = 0, withoutMeshlets = 0;
        ulong groups = 0, meshlets = 0, packed = 0;
        meshCheckOffset += 7919;
        var capacity = capacities[slot];
        for (var bucket = 0; bucket < 2 && capacity > 0; bucket++)
        {
            var buffer = bucketBuffers[slot, bucket];
            if (buffer == null)
                continue;
            var mapped = buffer.Mapped;
            var count = Math.Min(*(uint*)mapped, (uint)capacity);
            var draws = (GpuDrawData*)(mapped + CommandOffset + (ulong)capacity * CommandStride);
            var mesh = (uint*)(mapped + MeshCommandOffset);
            var checks = Math.Min(count, (uint)sample);
            for (var n = 0u; n < checks; n++)
            {
                var i = checks == count ? n : (uint)((meshCheckOffset + (ulong)n * (count / checks)) % count);
                uint x = mesh[i * 3], y = mesh[i * 3 + 1], z = mesh[i * 3 + 2];
                commands++;
                largestX = Math.Max(largestX, x);
                largestY = Math.Max(largestY, y);
                groups += (ulong)x * y;
                if (x > 65535 || y > 65535 || z != 1 || (ulong)x * y > 4194304)
                    return $"bucket {bucket} command {i}: {x} x {y} x {z} task groups";
                if (x == 0)
                {
                    withoutMeshlets++;
                    continue;
                }
                var start = draws[i].MeshletStart & 0x3FFFFFFFu;
                if (!Models.MeshletBuilder.UploadedParts.TryGetValue(start, out var expected) || (expected + 31) / 32 != x)
                    return $"bucket {bucket} command {i}: {x} groups for meshlet start {start} (uploaded: {expected} meshlets)";
                if (draws[i].Vertices == 0)
                    return $"bucket {bucket} command {i}: no vertex buffer";
                meshlets += (ulong)expected * y;
                packed += ((ulong)expected * y + 31) / 32;
            }
        }
        stats = new MeshCommandStats(commands, largestX, largestY, withoutMeshlets, groups, meshlets, packed);
        return null;
    }

    // Meshlets = meshlet instances before culling; PackedGroups = task groups if every group were filled with 32 of them.
    public readonly record struct MeshCommandStats(uint Commands, uint LargestX, uint LargestY, uint WithoutMeshlets,
        ulong Groups, ulong Meshlets, ulong PackedGroups);

    private ulong meshCheckOffset;

    public VkBuffer BucketBuffer(int bucket) => bucketBuffers[slot, bucket].Handle;

    public ulong DrawDataAddress(int bucket) =>
        bucketBuffers[slot, bucket].DeviceAddress + (ulong)(CommandOffset + capacities[slot] * CommandStride);

    public uint MaxParts => (uint)capacities[slot];

    public void Dispose()
    {
        var handle = pipeline;
        var api = context.Device.Api;
        context.Release(() => api.vkDestroyPipeline(handle, null));

        foreach (var buffer in transparentBuckets)
            buffer?.Dispose();
        foreach (var buffer in bucketBuffers)
            buffer?.Dispose();
        foreach (var buffer in diagnosticsBuffers)
            buffer?.Dispose();
        foreach (var buffer in occlusionDiagnosticsBuffers)
            buffer?.Dispose();
        foreach (var buffer in probeDiagnosticsBuffers)
            buffer?.Dispose();
        foreach (var buffer in cascadeListBuffers)
            buffer?.Dispose();

    }
}
