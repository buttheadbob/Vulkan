using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;

namespace ClientPlugin.Render.Scene;

// GPU-driven voxel drawing for the main view: every visible voxel part has a persistent record (rebuilt only when
// cells, visibility or actor matrices change), Scene/VoxelCull.slang culls them by distance and frustum and writes
// indexed indirect commands per arena block, and the scene pass issues one vkCmdDrawIndexedIndirectCount per block.
// This replaces ~2,700 CPU draws (1.8 ms render-thread CPU at the user's terrain view). Probe, shadow and sky views
// still use the CPU path (RecordInternal). VULKAN_VOXEL_CPU_DRAW=1 forces the CPU path for the main view too.
internal sealed unsafe partial class VoxelPass
{
    // Must match VoxelDrawRecord in Scene/VoxelCull.slang (128 bytes).
    [StructLayout(LayoutKind.Sequential)]
    private struct VoxelDrawRecord
    {
        public Vector4 Row0;
        public Vector4 Row1;
        public Vector4 Row2;
        public Vector4 TranslationLow;
        public Vector3 BoundsMin;
        public uint MultiMaterial;
        public Vector4 BoundsMax;
        public Vector4 VoxelOffsetScale;
        public uint FirstIndex;
        public uint IndexCount;
        public int VertexOffset;
        public uint Block;
    }

    // Must match VoxelCullParams in Scene/VoxelCull.slang.
    [StructLayout(LayoutKind.Sequential)]
    private struct VoxelCullParams
    {
        public Vector4 ViewProjection0;
        public Vector4 ViewProjection1;
        public Vector4 ViewProjection2;
        public Vector4 ViewProjection3;
        public Vector4 CameraHigh;
        public Vector4 CameraLow;
        public uint RecordCount;
        public uint BlockCapacity;
        public float MaxDistanceSq;
        public uint Pad;
        public ulong Lights;
        public uint LightCount;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VoxelCullPush
    {
        public ulong Records;
        public ulong Params;
        public ulong Commands;
        public ulong Draws;
        public ulong Counts;
    }

    private const int GpuRing = 3;
    private const uint CommandStride = 20;
    private const uint DrawDataStride = 80;
    private static readonly bool cpuDrawForced = Environment.GetEnvironmentVariable("VULKAN_VOXEL_CPU_DRAW") == "1";

    private VoxelDrawRecord[] drawRecords = new VoxelDrawRecord[1024];
    private const int MaxSpherized = 8;
    private readonly List<VoxelActor> spherizeActors = new();
    private ulong spherizeTableAddress; // this frame's table (RecordMainCull), read by the main draws
    private int drawRecordCount;
    private long drawRecordsRevision = -1;
    private long drawRevision;
    private readonly GpuBuffer[] recordBuffers = new GpuBuffer[GpuRing];
    private readonly long[] recordBufferRevision = { -1, -1, -1 };
    private readonly GpuBuffer[] cullOutputs = new GpuBuffer[GpuRing];
    private VkPipeline voxelCullPipeline;
    private bool voxelCullFailed;
    private int gpuFrame;

    // This frame's culled output (valid between RecordMainCull and Record).
    private GpuBuffer gpuDrawOutput;
    private uint gpuDrawCapacity;
    private int gpuDrawBlocks;
    private ulong countsOffset;
    private ulong commandsOffset;
    private ulong drawsOffset;

    private void BumpDrawRevision() => drawRevision++;

    // Outside any render pass, before the scene pass: cull the main view's voxel parts on the GPU.
    // Lights of this frame (VulkanRender.BuildFrameLights) for the per-cell light masks.
    public (ulong Address, uint Count) FrameLights { get; set; }

    public void RecordMainCull(VkCommandBuffer commands, CameraState camera)
    {
        gpuDrawOutput = null;
        if (cpuDrawForced || voxelCullFailed || actors.Count == 0 || !Enabled || drawDisabledByEnvironment ||
            arena.Blocks.Count == 0)
            return;
        EnsureVoxelCullPipeline();
        if (voxelCullPipeline == VkPipeline.Null)
            return;
        cameraForDebug = camera;

        if (drawRecordsRevision != drawRevision + StaticRevision)
            BuildDrawRecords();
        if (drawRecordCount == 0)
            return;

        var slot = gpuFrame++ % GpuRing;
        var api = context.Device.Api;

        // Records: persistent host-visible copies, refreshed per ring slot only after a change.
        var recordBytes = (ulong)drawRecordCount * (ulong)sizeof(VoxelDrawRecord);
        if (recordBuffers[slot] == null || recordBuffers[slot].Size < recordBytes)
        {
            recordBuffers[slot]?.Dispose();
            recordBuffers[slot] = GpuBuffer.Create(context, Math.Max(recordBytes, 64ul << 10) * 3 / 2,
                VkBufferUsageFlags.StorageBuffer, hostVisible: true, deviceLocalPreferred: true);
            recordBuffers[slot].DebugName = "voxel draw records";
            recordBufferRevision[slot] = -1;
        }
        if (recordBufferRevision[slot] != drawRecordsRevision)
        {
            fixed (VoxelDrawRecord* source = drawRecords)
                Buffer.MemoryCopy(source, recordBuffers[slot].Mapped, (long)recordBytes, (long)recordBytes);
            recordBufferRevision[slot] = drawRecordsRevision;
        }

        // Output: counts | commands | draw data, one region of `capacity` entries per arena block.
        var blocks = arena.Blocks.Count;
        var capacity = (uint)drawRecordCount;
        var countBytes = (ulong)Math.Max(blocks * 4, 256);
        var commandBytes = (ulong)blocks * capacity * CommandStride;
        var drawBytes = (ulong)blocks * capacity * DrawDataStride;
        var commandStart = Align(countBytes, 256);
        var drawStart = Align(commandStart + commandBytes, 256);
        var total = drawStart + drawBytes;
        if (cullOutputs[slot] == null || cullOutputs[slot].Size < total)
        {
            cullOutputs[slot]?.Dispose();
            cullOutputs[slot] = GpuBuffer.Create(context, total * 3 / 2,
                VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.IndirectBuffer | VkBufferUsageFlags.TransferDst,
                hostVisible: false);
            cullOutputs[slot].DebugName = "voxel cull output";
        }
        var output = cullOutputs[slot];

        // Spherize table (stock object_.spherizeCenter, camera-relative, refreshed every frame, and spherizeTo).
        spherizeTableAddress = 0;
        if (spherizeActors.Count > 0)
        {
            var table = context.Transient.Allocate<Vector4>(MaxSpherized);
            var entries = table.AsSpan<Vector4>(MaxSpherized);
            entries.Clear();
            for (var i = 0; i < spherizeActors.Count; i++)
            {
                var centre = spherizeActors[i].SpherizeCenter - camera.Position;
                entries[i] = new Vector4((float)centre.X, (float)centre.Y, (float)centre.Z, spherizeActors[i].SpherizeRadius ?? 0f);
            }
            spherizeTableAddress = table.Address;
        }

        var parameters = context.Transient.Allocate<VoxelCullParams>();
        var vp = camera.CullingViewProjection;
        var high = new Vector3((float)camera.Position.X, (float)camera.Position.Y, (float)camera.Position.Z);
        var low = new Vector3((float)(camera.Position.X - high.X), (float)(camera.Position.Y - high.Y),
            (float)(camera.Position.Z - high.Z));
        parameters.As<VoxelCullParams>() = new VoxelCullParams
        {
            ViewProjection0 = new Vector4(vp.M11, vp.M21, vp.M31, vp.M41),
            ViewProjection1 = new Vector4(vp.M12, vp.M22, vp.M32, vp.M42),
            ViewProjection2 = new Vector4(vp.M13, vp.M23, vp.M33, vp.M43),
            ViewProjection3 = new Vector4(vp.M14, vp.M24, vp.M34, vp.M44),
            CameraHigh = new Vector4(high, 0f),
            CameraLow = new Vector4(low, 0f),
            RecordCount = (uint)drawRecordCount,
            BlockCapacity = capacity,
            MaxDistanceSq = float.MaxValue,
            Lights = FrameLights.Count > 0 ? FrameLights.Address : 0,
            LightCount = FrameLights.Count,
        };

        api.vkCmdFillBuffer(commands, output.Handle, 0, countBytes, 0);
        MemoryBarrier(commands, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferWrite,
            VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
        var push = new VoxelCullPush
        {
            Records = recordBuffers[slot].DeviceAddress,
            Params = parameters.Address,
            Commands = output.DeviceAddress + commandStart,
            Draws = output.DeviceAddress + drawStart,
            Counts = output.DeviceAddress,
        };
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, voxelCullPipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Compute);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(VoxelCullPush), &push);
        api.vkCmdDispatch(commands, ((uint)drawRecordCount + 63) / 64, 1, 1);
        MemoryBarrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
            VkPipelineStageFlags2.DrawIndirect | VkPipelineStageFlags2.VertexShader | VkPipelineStageFlags2.FragmentShader,
            VkAccessFlags2.IndirectCommandRead | VkAccessFlags2.ShaderStorageRead);

        gpuDrawOutput = output;
        gpuDrawCapacity = capacity;
        gpuDrawBlocks = blocks;
        countsOffset = 0;
        commandsOffset = commandStart;
        drawsOffset = drawStart;
    }

    // Inside the scene pass: one indirect draw per arena block. Returns false when the GPU path is not active.
    private bool RecordGpuDraws(VkCommandBuffer commands, VkExtent2D extent, ulong frameConstants)
    {
        if (gpuDrawOutput == null)
            return false;
        var api = context.Device.Api;
        var viewport = new VkViewport(0, 0, extent.width, extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);

        for (var b = 0; b < gpuDrawBlocks && b < arena.Blocks.Count; b++)
        {
            var block = arena.Blocks[b];
            var vertexBuffer = block.Vertices.Handle;
            ulong vertexOffset = 0;
            api.vkCmdBindVertexBuffers(commands, 0, 1, &vertexBuffer, &vertexOffset);
            api.vkCmdBindIndexBuffer(commands, block.Indices.Handle, 0, VkIndexType.Uint32);
            var push = new PushConstants
            {
                Frame = frameConstants,
                Materials = materialBuffer.DeviceAddress,
                DrawData = gpuDrawOutput.DeviceAddress + drawsOffset,
                DrawBase = (uint)b * gpuDrawCapacity,
                Spherize = spherizeTableAddress,
            };
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
                (uint)sizeof(PushConstants), &push);
            api.vkCmdDrawIndexedIndirectCount(commands, gpuDrawOutput.Handle,
                commandsOffset + (ulong)b * gpuDrawCapacity * CommandStride,
                gpuDrawOutput.Handle, countsOffset + (ulong)b * 4, gpuDrawCapacity, CommandStride);
        }
        lastFrameDrawCount = drawRecordCount;
        gpuDrawOutput = null; // valid for this frame only
        return true;
    }

    private void BuildDrawRecords()
    {
        drawRecordsRevision = drawRevision + StaticRevision;
        var count = 0;
        spherizeActors.Clear();
        foreach (var actor in actors.Values)
        {
            if (!actor.Visible)
                continue;
            var actorMatrix = actor.WorldMatrix;
            // Spherized actor (planet): its 1-based slot in the per-frame table the vertex shader reads (0 = none).
            var spherizeSlot = 0f;
            if (actor.SpherizeRadius.HasValue && spherizeActors.Count < MaxSpherized)
            {
                spherizeActors.Add(actor);
                spherizeSlot = spherizeActors.Count;
            }
            foreach (var cell in actor.Cells)
            {
                if (!cell.Visible || cell.Parts.Count == 0)
                    continue;
                if (cell.Lod > DebugMaxLod)
                    continue;
                var lodScale = 1 << cell.Lod;
                var cellWorld = actorMatrix;
                cellWorld.Translation = actorMatrix.Translation + Vector3D.TransformNormal(cell.Offset, actorMatrix);
                cellWorld.M11 *= lodScale; cellWorld.M12 *= lodScale; cellWorld.M13 *= lodScale;
                cellWorld.M21 *= lodScale; cellWorld.M22 *= lodScale; cellWorld.M23 *= lodScale;
                cellWorld.M31 *= lodScale; cellWorld.M32 *= lodScale; cellWorld.M33 *= lodScale;
                var translation = cellWorld.Translation;
                var high = new Vector3((float)translation.X, (float)translation.Y, (float)translation.Z);
                var low = new Vector3((float)(translation.X - high.X), (float)(translation.Y - high.Y),
                    (float)(translation.Z - high.Z));
                var bounds = cell.Bounds;
                var boundsValid = bounds.Min.X <= bounds.Max.X && bounds.Min.Y <= bounds.Max.Y &&
                                  bounds.Min.Z <= bounds.Max.Z;
                var boundsMin = boundsValid ? bounds.Min : new Vector3(-1e7f);
                var boundsMax = boundsValid ? bounds.Max : new Vector3(1e7f);
                var offsetScale = new Vector4((float)cell.Offset.X, (float)cell.Offset.Y, (float)cell.Offset.Z,
                    lodScale);

                foreach (var part in cell.Parts)
                {
                    if (part.IndexCount == 0 || !part.Geometry.IsValid)
                        continue;
                    if (count == drawRecords.Length)
                        Array.Resize(ref drawRecords, drawRecords.Length * 2);
                    drawRecords[count++] = new VoxelDrawRecord
                    {
                        Row0 = new Vector4((float)cellWorld.M11, (float)cellWorld.M21, (float)cellWorld.M31, high.X),
                        Row1 = new Vector4((float)cellWorld.M12, (float)cellWorld.M22, (float)cellWorld.M32, high.Y),
                        Row2 = new Vector4((float)cellWorld.M13, (float)cellWorld.M23, (float)cellWorld.M33, high.Z),
                        TranslationLow = new Vector4(low, spherizeSlot),
                        BoundsMin = boundsMin,
                        MultiMaterial = part.MultiMaterial ? 1u : 0u,
                        BoundsMax = new Vector4(boundsMax, 0f),
                        VoxelOffsetScale = offsetScale,
                        FirstIndex = part.Geometry.IndexBase + part.StartIndex,
                        IndexCount = part.IndexCount,
                        VertexOffset = (int)part.Geometry.VertexBase,
                        Block = (uint)part.Geometry.Block.Index,
                    };
                }
            }
        }
        drawRecordCount = count;
        if (DebugVoxelCells && ++debugVoxelCellLogs % 120 == 1)
            LogVoxelCells();
    }

    // VULKAN_DEBUG_VOXEL_CELLS=1: every ~120 record rebuilds, per voxel actor: cell count, farthest cell centre from the actor
    // origin and the cells beyond 1.3 x the largest radius (stray geometry such as a phantom body in orbit views).
    private static readonly bool DebugVoxelCells = Environment.GetEnvironmentVariable("VULKAN_DEBUG_VOXEL_CELLS") == "1";
    private int debugVoxelCellLogs;
    // VULKAN_DEBUG_VOXEL_MAXLOD=<n>: skip cells above LOD n (isolating which LOD draws stray geometry).
    private static readonly int DebugMaxLod =
        int.TryParse(Environment.GetEnvironmentVariable("VULKAN_DEBUG_VOXEL_MAXLOD"), out var maxLod) ? maxLod : int.MaxValue;
    private CameraState cameraForDebug;

    private void LogVoxelCells()
    {
        foreach (var actor in actors.Values)
        {
            var origin = actor.WorldMatrix.Translation;
            var farthest = 0.0;
            var visibleCells = 0;
            foreach (var cell in actor.Cells)
            {
                if (!cell.Visible || cell.Parts.Count == 0)
                    continue;
                visibleCells++;
                var center = actor.WorldMatrix.Translation + Vector3D.TransformNormal(cell.Offset, actor.WorldMatrix);
                farthest = Math.Max(farthest, Vector3D.Distance(center, origin));
            }
            RenderLog.Info($"Voxel cells: actor {actor.Id} origin {origin} size {actor.Size} spherize {actor.SpherizeRadius} at {actor.SpherizeCenter} visible {actor.Visible} cells {actor.Cells.Count} " +
                           $"drawn {visibleCells} farthest cell offset {farthest:0} m");
            // Distance from the camera to each drawn cell's origin, by LOD (planet cells vs stray far cells).
            if (cameraForDebug != null)
            {
                var byLod = new SortedDictionary<int, (int Count, double Min, double Max)>();
                foreach (var cell in actor.Cells)
                {
                    if (!cell.Visible || cell.Parts.Count == 0)
                        continue;
                    var centre = actor.WorldMatrix.Translation + Vector3D.TransformNormal(cell.Offset, actor.WorldMatrix);
                    var size = 32.0 * (1 << cell.Lod);
                    var distance = Vector3D.Distance(centre + new Vector3D(size * 0.5), cameraForDebug.Position);
                    byLod.TryGetValue(cell.Lod, out var entry);
                    byLod[cell.Lod] = (entry.Count + 1, entry.Count == 0 ? distance : Math.Min(entry.Min, distance),
                        Math.Max(entry.Max, distance));
                }
                foreach (var pair in byLod)
                    RenderLog.Info($"  lod {pair.Key}: {pair.Value.Count} cells, centre distance from camera {pair.Value.Min:0}..{pair.Value.Max:0} m");
            }
            // Where the finest cells project on the screen (CPU, from the data): compare with where they are drawn.
            if (cameraForDebug != null)
            {
                var projected = 0;
                var projectedPerLod = new Dictionary<int, int>();
                foreach (var cell in actor.Cells)
                {
                    if (!cell.Visible || cell.Parts.Count == 0 || (cell.Lod != 0 && cell.Lod != 4 && cell.Lod < 6) || projected >= 14 || (projectedPerLod.TryGetValue(cell.Lod, out var seen) && seen >= 2))
                        continue;
                    var b = cell.Bounds;
                    var local = new Vector3D((b.Min.X + b.Max.X) * 0.5, (b.Min.Y + b.Max.Y) * 0.5, (b.Min.Z + b.Max.Z) * 0.5) *
                                (1 << cell.Lod);
                    var world = actor.WorldMatrix.Translation + Vector3D.TransformNormal(cell.Offset + local, actor.WorldMatrix);
                    var relative = world - cameraForDebug.Position;
                    var vp = cameraForDebug.CullingViewProjection;
                    var rel = new Vector3((float)relative.X, (float)relative.Y, (float)relative.Z);
                    var clip = Vector4.Transform(new Vector4(rel, 1f), vp);
                    RenderLog.Info($"  lod {cell.Lod} cell centre camera-relative {rel} distance {rel.Length():0} -> ndc " +
                                   $"({clip.X / clip.W:0.00}, {clip.Y / clip.W:0.00}) w {clip.W:0}");
                    projectedPerLod[cell.Lod] = projectedPerLod.TryGetValue(cell.Lod, out var count) ? count + 1 : 1;
                    projected++;
                }
            }
            // Cells whose geometry centre lies far outside the planet sphere (should not exist).
            if (actor.SpherizeRadius is { } radius)
            {
                var outside = 0;
                foreach (var cell in actor.Cells)
                {
                    if (!cell.Visible || cell.Parts.Count == 0)
                        continue;
                    var b = cell.Bounds;
                    var local = new Vector3D((b.Min.X + b.Max.X) * 0.5, (b.Min.Y + b.Max.Y) * 0.5, (b.Min.Z + b.Max.Z) * 0.5) *
                                (1 << cell.Lod);
                    var geometryCentre = actor.WorldMatrix.Translation +
                                         Vector3D.TransformNormal(cell.Offset + local, actor.WorldMatrix);
                    var fromPlanet = Vector3D.Distance(geometryCentre, actor.SpherizeCenter);
                    if (fromPlanet > radius * 1.25 && outside++ < 8)
                        RenderLog.Info($"  OUTSIDE cell lod {cell.Lod} offset {cell.Offset} geometry centre {fromPlanet:0} m from the planet " +
                                       $"centre, {Vector3D.Distance(geometryCentre, cameraForDebug.Position):0} m from the camera, parts {cell.Parts.Count}");
                }
                RenderLog.Info($"  cells with geometry centre beyond 1.25 x radius: {outside}");
            }
            var shown = 0;
            foreach (var cell in actor.Cells)
            {
                if (!cell.Visible || cell.Parts.Count == 0)
                    continue;
                var center = actor.WorldMatrix.Translation + Vector3D.TransformNormal(cell.Offset, actor.WorldMatrix);
                if (Vector3D.Distance(center, origin) > farthest * 0.9 && shown++ < 6)
                    RenderLog.Info($"  far cell lod {cell.Lod} offset {cell.Offset} bounds {cell.Bounds.Min}..{cell.Bounds.Max} " +
                                   $"parts {cell.Parts.Count}");
            }
        }
    }

    private void EnsureVoxelCullPipeline()
    {
        if (voxelCullPipeline != VkPipeline.Null || voxelCullFailed)
            return;
        try
        {
            var api = context.Device.Api;
            var module = ShaderModule.Create(context.Device, ShaderBytecode.VoxelCull.Code);
            try
            {
                using var names = new VkStringArray([ShaderBytecode.VoxelCull.CullMain]);
                var createInfo = new VkComputePipelineCreateInfo
                {
                    stage = new VkPipelineShaderStageCreateInfo
                    {
                        stage = VkShaderStageFlags.Compute,
                        module = module,
                        pName = ((byte**)names)[0],
                    },
                    layout = context.Bindless.PipelineLayout,
                };
                VkPipeline result;
                api.vkCreateComputePipelines(context.Device.PipelineCache, 1, &createInfo, null, &result)
                    .CheckResult("vkCreateComputePipelines (voxel cull)");
                voxelCullPipeline = result;
            }
            finally
            {
                api.vkDestroyShaderModule(module, null);
            }
        }
        catch (Exception e)
        {
            voxelCullFailed = true;
            RenderLog.Error("Voxel GPU culling pipeline could not be created; using CPU voxel draws", e);
        }
    }

    private static ulong Align(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;

    private void DisposeGpuDraws()
    {
        for (var i = 0; i < GpuRing; i++)
        {
            recordBuffers[i]?.Dispose();
            cullOutputs[i]?.Dispose();
        }
        var cull = voxelCullPipeline;
        if (cull != VkPipeline.Null)
            context.Release(() => context.Device.Api.vkDestroyPipeline(cull, null));
    }
}
