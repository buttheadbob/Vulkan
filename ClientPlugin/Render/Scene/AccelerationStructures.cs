using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Models;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;
using VRageRender.Import;

namespace ClientPlugin.Render.Scene;

// Phase 6 ray tracing: bottom-level acceleration structures (BLAS), one per model LOD0, built from the model's
// opaque parts (glass/holo/shield excluded: they must not block rays; skinned models later). Models are queued when
// ModelCache publishes them and built a few frames later (their staged uploads are then certainly complete), in the
// frame command buffer, under a per-frame triangle budget, with scratch memory from a per-frame-slot arena.
// Prefer-fast-trace + allow-compaction (compaction itself is a later step). The TLAS and ray queries build on this.
internal sealed unsafe class AccelerationStructures : IDisposable
{
    private const int SettleFrames = FrameLoop.FramesInFlight + 2;
    private const ulong ScratchArenaBytes = 64ul << 20;
    private const long TriangleBudget = 1_500_000;
    private const int BuildBudget = 64;

    public sealed class Blas
    {
        public VkAccelerationStructureKHR Handle;
        public GpuBuffer Storage;
        public ulong Address;
        public long Triangles;
        public uint GeometryBase; // first RtGeometryInfo entry (TLAS instance custom index); 0 = all opaque
    }

    // Must match Common/Environment.slang RtGeometry (32 bytes): per BLAS geometry, for the RT alpha test.
    [StructLayout(LayoutKind.Sequential)]
    private struct RtGeometryInfo
    {
        public ulong Vertices;
        public ulong Indices;
        public uint FirstIndex;
        public uint Alphamask;
        public uint ColorMetal;
        public uint Extensions;
    }

    private readonly List<RtGeometryInfo> geometryInfos = [default]; // entry 0: placeholder (opaque)
    private GpuBuffer geometryInfoBuffer;
    private int uploadedGeometryInfos;
    private int alphaTestedBlas;

    // Address of the RtGeometry table for FrameConstants.rtGeometry (0 until the first upload).
    public ulong GeometryInfoAddress => geometryInfoBuffer?.DeviceAddress ?? 0;

    // Records whose ColorMetal/Extensions were still loading when their BLAS was built: re-resolved until ready (else
    // reflections showed those parts as flat unpainted grey, e.g. a whole armour deck, depending on load timing).
    private readonly List<(int Index, ModelPart Part)> lateTextures = new();

    private static bool TextureStillLoading(Textures.TextureCache.Entry texture, uint slot) =>
        slot == 0 && texture != null && texture.Status != Textures.TextureCache.State.Failed;

    private void ResolveLateTextures()
    {
        if (lateTextures.Count == 0 || geometryInfoBuffer == null)
            return;
        var target = (RtGeometryInfo*)geometryInfoBuffer.Mapped;
        for (var i = lateTextures.Count - 1; i >= 0; i--)
        {
            var (index, part) = lateTextures[i];
            var info = geometryInfos[index];
            if (info.ColorMetal == 0 && part.ColorMetal is { Status: Textures.TextureCache.State.Ready })
                info.ColorMetal = Textures.TextureCache.SlotOf(part.ColorMetal);
            if (info.Extensions == 0 && part.Extensions is { Status: Textures.TextureCache.State.Ready })
                info.Extensions = Textures.TextureCache.SlotOf(part.Extensions);
            geometryInfos[index] = info;
            // A slot going from 0 to valid while a frame in flight reads it is benign (either value is consistent).
            if (index < uploadedGeometryInfos)
                target[index] = info;
            if (!TextureStillLoading(part.ColorMetal, info.ColorMetal) &&
                !TextureStillLoading(part.Extensions, info.Extensions))
                lateTextures.RemoveAt(i);
        }
    }

    private void UploadGeometryInfos()
    {
        ResolveLateTextures();
        if (uploadedGeometryInfos == geometryInfos.Count)
            return;
        var bytes = (ulong)geometryInfos.Count * 32;
        if (geometryInfoBuffer == null || geometryInfoBuffer.Size < bytes)
        {
            geometryInfoBuffer?.Dispose();
            geometryInfoBuffer = GpuBuffer.Create(context, Math.Max(bytes * 2, 64ul * 1024),
                VkBufferUsageFlags.StorageBuffer, hostVisible: true);
            geometryInfoBuffer.DebugName = "rt geometry infos";
            uploadedGeometryInfos = 0;
        }
        // Appended entries only (existing ones never change); in-flight frames read only entries below their count.
        var target = (RtGeometryInfo*)geometryInfoBuffer.Mapped;
        for (var i = uploadedGeometryInfos; i < geometryInfos.Count; i++)
            target[i] = geometryInfos[i];
        uploadedGeometryInfos = geometryInfos.Count;
    }

    // Block / tree / model instances further than this from the camera stay out of the TLAS (terrain cells always stay).
    // Measured 2026-11-03: half of a 115k-175k instance TLAS lay beyond 1.5 km; fewer instances cut the build and the
    // ray traversal. 250 m (user decision): reflections, GI and AO only need the neighbourhood, and the shadow cascades
    // cover the sun shadows out to the shadow distance. VULKAN_RT_RANGE=<m> overrides (0 = unlimited).
    public static readonly float InstanceRange =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_RT_RANGE"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var range) ? (range <= 0f ? 3.4e38f : range) : 250f;

    private readonly GpuContext context;
    private readonly Queue<(GpuModel Model, long ReadyFrame)> pending = new();
    private readonly Dictionary<GpuLod, Blas> built = new();
    private readonly HashSet<GpuModel> queued = new();
    private readonly GpuBuffer[] scratch = new GpuBuffer[FrameLoop.FramesInFlight];
    // Compaction: compacted sizes of this slot's builds are queried after the build and read back when the slot comes
    // around again (its fence passed), then each BLAS is copied into a right-sized one.
    private readonly VkQueryPool[] sizeQueries = new VkQueryPool[FrameLoop.FramesInFlight];
    private readonly List<GpuLod>[] querySlots = new List<GpuLod>[FrameLoop.FramesInFlight];
    private long savedBytes;
    private readonly ulong scratchAlignment;
    private long frame;
    private long totalBytes;
    private long totalTriangles;
    private long lastLog;
    private static readonly bool Debug = Environment.GetEnvironmentVariable("VULKAN_DEBUG_RT") == "1";

    public AccelerationStructures(GpuContext context)
    {
        this.context = context;
        var asProperties = new VkPhysicalDeviceAccelerationStructurePropertiesKHR();
        var properties = new VkPhysicalDeviceProperties2 { pNext = &asProperties };
        context.Instance.Api.vkGetPhysicalDeviceProperties2(context.Device.PhysicalDevice, &properties);
        scratchAlignment = Math.Max(asProperties.minAccelerationStructureScratchOffsetAlignment, 1u);
        for (var i = 0; i < scratch.Length; i++)
        {
            scratch[i] = GpuBuffer.Create(context, ScratchArenaBytes,
                VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.ShaderDeviceAddress, hostVisible: false);
            scratch[i].DebugName = $"blas scratch {i}";
        }
        for (var i = 0; i < sizeQueries.Length; i++)
        {
            querySlots[i] = new List<GpuLod>();
            var poolInfo = new VkQueryPoolCreateInfo
            {
                queryType = VkQueryType.AccelerationStructureCompactedSizeKHR,
                queryCount = BuildBudget,
            };
            VkQueryPool pool;
            context.Device.Api.vkCreateQueryPool(&poolInfo, null, &pool).CheckResult("vkCreateQueryPool (BLAS sizes)");
            sizeQueries[i] = pool;
        }
        RenderLog.Info($"Ray tracing: BLAS manager ready (scratch alignment {scratchAlignment}, " +
                       $"max instances {asProperties.maxInstanceCount})");
    }

    // Incremented whenever a BLAS is built or replaced (compaction): BLAS address tables must be rebuilt.
    public long Version { get; private set; }

    // ---- TLAS (per frame, from the GPU actor records; see Scene/TlasInstances.slang) ----
    [StructLayout(LayoutKind.Sequential)]
    private struct TlasPush
    {
        public ulong Actors;
        public ulong BlasTable;
        public ulong Instances;
        public ulong Counter;
        public VRageMath.Vector4 Camera;
        public uint ActorCount;
        public uint Capacity;
        public ulong Extra;
        public uint ExtraCount;
        public float Range;
        public ulong Colors;
        public ulong ExtraData;
        public ulong Work;
        public uint WorkCapacity;
        public uint Diagnostics;
    }

    // CPU-written TLAS instances (terrain cells), copied in by the instance shader; filled per frame before RecordTlas.
    [StructLayout(LayoutKind.Sequential)]
    public struct InstanceData
    {
        public VRageMath.Vector4 Row0;
        public VRageMath.Vector4 Row1;
        public VRageMath.Vector4 Row2;
        public uint CustomIndexAndMask;
        public uint SbtOffsetAndFlags;
        public ulong Blas;
    }

    public readonly List<InstanceData> ExtraInstances = new();
    // Per extra instance (same order): a terrain record for RT reflection hit shading. Uploaded each frame; the
    // instance's data slot (FrameConstants.rtInstanceColors) holds the record's address in .xy.
    public readonly List<TerrainRecord> ExtraInstanceData = new();

    // Must match TerrainRecord in Shaders/Common/RtReflect.slang (32 bytes).
    [StructLayout(LayoutKind.Sequential)]
    public struct TerrainRecord
    {
        public ulong Vertices;
        public ulong Indices;
        public Vector3 VoxelOffset; // cell offset (the voxel shader's far-scale texture offset)
        public float VoxelScale;    // 1 << lod (vertex position -> texture coordinate)
    }

    private VkPipeline instancesPipeline;
    private VkPipeline emitPipeline;
    // Chunk work list of the parallel instance emission: 16 bytes of indirect dispatch args, then (actor, chunk) pairs.
    private GpuBuffer workBuffer;
    private uint workCapacity;
    private static readonly bool InstanceDiagnostics = Environment.GetEnvironmentVariable("VULKAN_GPU_PROFILE") == "1";
    private GpuBuffer instanceBuffer;
    private GpuBuffer instanceColors;
    private uint instanceCapacity;

    // Per TLAS instance slot: paint (colorMaskHsv) for RT reflection hit shading (FrameConstants.rtInstanceColors).
    public ulong InstanceColorsAddress => instanceColors?.DeviceAddress ?? 0;
    private GpuBuffer tlasStorage;
    private VkAccelerationStructureKHR tlas;
    private GpuBuffer tlasScratch;
    private readonly GpuBuffer[] counters = new GpuBuffer[FrameLoop.FramesInFlight];
    private bool[] counterWritten = new bool[FrameLoop.FramesInFlight];
    private uint lastWritten, lastDropped;

    // Device address of this frame's TLAS (camera-relative instances), 0 when none was built this frame.
    public ulong TlasAddress { get; private set; }
    public uint TlasInstances => lastWritten;
    public uint TlasCapacity => instanceCapacity;
    // Capacity for the next TLAS build: the last frames' instance demand (written + dropped) with 25 % headroom.
    public uint SuggestedCapacity =>
        (uint)Math.Min(16_000_000UL, Math.Max(16384UL, ((ulong)lastWritten + lastDropped) * 5 / 4 + 4096));
    // Section marker for the GPU/CPU profilers (set by VulkanRender).
    public Action<string> ProfileMark { get; set; }
    // generic (trees), cube (blocks), plain; instances within 50 / 150 / 500 / 1500 m of the camera.
    public readonly uint[] Breakdown = new uint[7];

    public int Count => built.Count;
    public long Bytes => totalBytes;
    public int Pending => pending.Count;

    public bool TryGet(GpuLod lod, out Blas blas) => built.TryGetValue(lod, out blas);

    // High bit of RtGeometry.colorMetal: the texture is a generated screen target (LCD / cockpit screen): its alpha is
    // not metalness and the hit is shaded as an emissive display (as the rasterised Screen material flag).
    public const uint ScreenSlotFlag = 0x80000000u;

    // The parts of every BLAS, by geometry base, for per-actor texture variants.
    private readonly Dictionary<uint, ModelPart[]> geometryParts = new();

    // A BLAS is shared per model, but screens (ChangeMaterialTexture: LCDs, cockpit displays) and skins swap textures per
    // actor. An actor with swapped textures gets its own copy of the model's geometry records (32 bytes each) with the
    // swapped slots, used as the TLAS instance's custom index; the BLAS itself stays shared. `variantBase` is the actor's
    // previous variant (0 = none yet); the records are rewritten in place so a changed slot (screen re-created) follows.
    // `resolve` returns the part's ColorMetal / Extensions slot (0 = keep the model's) and whether it is a screen.
    public uint ResolveVariant(Blas blas, uint variantBase, Func<ModelPart, (uint ColorMetal, uint Extensions, bool Screen)> resolve)
    {
        if (blas.GeometryBase == 0 || !geometryParts.TryGetValue(blas.GeometryBase, out var parts))
            return blas.GeometryBase;
        var changed = false;
        Span<(uint, uint, bool)> resolved = parts.Length <= 64 ? stackalloc (uint, uint, bool)[parts.Length] : new (uint, uint, bool)[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            resolved[i] = parts[i] == null ? default : resolve(parts[i]);
            changed |= resolved[i].Item1 != 0 || resolved[i].Item2 != 0;
        }
        if (!changed)
            return blas.GeometryBase;
        if (variantBase == 0)
        {
            variantBase = (uint)geometryInfos.Count;
            for (var i = 0; i < parts.Length; i++)
                geometryInfos.Add(geometryInfos[(int)blas.GeometryBase + i]);
        }
        for (var i = 0; i < parts.Length; i++)
        {
            var info = geometryInfos[(int)blas.GeometryBase + i];
            var (colorMetal, extensions, screen) = resolved[i];
            if (colorMetal != 0)
                info.ColorMetal = colorMetal | (screen ? ScreenSlotFlag : 0u);
            if (extensions != 0)
                info.Extensions = extensions;
            var index = (int)variantBase + i;
            geometryInfos[index] = info;
            if (index < uploadedGeometryInfos)
                ((RtGeometryInfo*)geometryInfoBuffer.Mapped)[index] = info;
        }
        return variantBase;
    }

    // Render thread: a model became GPU-ready (ModelCache.Publish).
    public void Enqueue(GpuModel model)
    {
        if (model?.Lods == null || model.Lods.Length == 0 || !queued.Add(model))
            return;
        pending.Enqueue((model, frame + SettleFrames));
    }

    // Outside any rendering scope, after this frame's upload recording.
    public void RecordBuilds(VkCommandBuffer commands, int frameSlot)
    {
        frame++;
        CompactQueried(commands, frameSlot);
        if (pending.Count == 0 && pendingGeometry.Count == 0)
        {
            LogStats();
            return;
        }

        var api = context.Device.Api;
        var builtThisFrame = querySlots[frameSlot];
        builtThisFrame.Clear();
        api.vkCmdResetQueryPool(commands, sizeQueries[frameSlot], 0, BuildBudget);
        var arena = scratch[frameSlot];
        ulong arenaOffset = 0;
        long triangles = 0;
        var builds = 0;
        var watch = Stopwatch.StartNew();
        while (pending.Count > 0 && builds < BuildBudget && triangles < TriangleBudget)
        {
            var (model, readyFrame) = pending.Peek();
            if (readyFrame > frame)
                break;
            pending.Dequeue();
            var lod = model.Lods[0];
            if (lod == null || lod.Vertices == null || lod.Indices == null || lod.HasSkinnedParts || built.ContainsKey(lod))
                continue;
            var count = BuildOne(commands, lod, arena, ref arenaOffset);
            if (count == -2)
            {
                // An alphamask is still loading: retry in a moment (requeued at the end, settle delay again).
                queued.Remove(model);
                Enqueue(model);
                continue;
            }
            if (count < 0)
            {
                // Scratch arena full this frame: retry next frame.
                queued.Remove(model);
                Enqueue(model);
                break;
            }
            triangles += count;
            builds++;
            if (count > 0)
                builtThisFrame.Add(lod);
        }

        // Terrain cells after the models (not compacted: cells are replaced as the clipmap moves).
        BuildPendingGeometry(commands, arena, ref arenaOffset, ref triangles, ref builds);

        if (builds > 0)
        {
            // BLAS builds must finish before any TLAS build or ray query reads them.
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AccelerationStructureBuildKHR,
                srcAccessMask = VkAccessFlags2.AccelerationStructureWriteKHR,
                dstStageMask = VkPipelineStageFlags2.AccelerationStructureBuildKHR | VkPipelineStageFlags2.AllCommands,
                dstAccessMask = VkAccessFlags2.AccelerationStructureReadKHR,
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(commands, &dependency);
            if (builtThisFrame.Count > 0)
            {
                var handles = stackalloc VkAccelerationStructureKHR[builtThisFrame.Count];
                for (var i = 0; i < builtThisFrame.Count; i++)
                    handles[i] = built[builtThisFrame[i]].Handle;
                api.vkCmdWriteAccelerationStructuresPropertiesKHR(commands, (uint)builtThisFrame.Count, handles,
                    VkQueryType.AccelerationStructureCompactedSizeKHR, sizeQueries[frameSlot], 0);
            }
            if (Debug)
                RenderLog.Info($"Ray tracing: {builds} BLAS recorded ({triangles:N0} triangles, " +
                               $"{watch.Elapsed.TotalMilliseconds:F2} ms CPU), {pending.Count} pending");
        }
        LogStats();
    }

    // The slot's fence was waited before this frame, so the compacted sizes queried when it was last recorded are
    // available: copy each BLAS into a right-sized one (compact mode) and release the original after this frame.
    private void CompactQueried(VkCommandBuffer commands, int frameSlot)
    {
        var lods = querySlots[frameSlot];
        if (lods.Count == 0)
            return;
        var api = context.Device.Api;
        var sizes = stackalloc ulong[lods.Count];
        var result = api.vkGetQueryPoolResults(sizeQueries[frameSlot], 0, (uint)lods.Count, (nuint)(lods.Count * 8),
            sizes, 8, VkQueryResultFlags.Bit64);
        if (result != VkResult.Success)
        {
            RenderLog.Warning($"Ray tracing: BLAS size query not ready ({result}); compaction skipped for {lods.Count}");
            lods.Clear();
            return;
        }
        var copies = 0;
        for (var i = 0; i < lods.Count; i++)
        {
            if (!built.TryGetValue(lods[i], out var original) || sizes[i] == 0 ||
                sizes[i] >= (ulong)(original.Storage.Size * 0.95))
                continue;
            var storage = GpuBuffer.Create(context, sizes[i],
                VkBufferUsageFlags.AccelerationStructureStorageKHR | VkBufferUsageFlags.ShaderDeviceAddress,
                hostVisible: false);
            storage.DebugName = "blas (compacted)";
            var createInfo = new VkAccelerationStructureCreateInfoKHR
            {
                buffer = storage.Handle,
                size = sizes[i],
                type = VkAccelerationStructureTypeKHR.BottomLevel,
            };
            VkAccelerationStructureKHR handle;
            api.vkCreateAccelerationStructureKHR(&createInfo, null, &handle).CheckResult("vkCreateAccelerationStructureKHR (compact)");
            var copy = new VkCopyAccelerationStructureInfoKHR
            {
                src = original.Handle,
                dst = handle,
                mode = VkCopyAccelerationStructureModeKHR.Compact,
            };
            api.vkCmdCopyAccelerationStructureKHR(commands, &copy);
            var addressInfo = new VkAccelerationStructureDeviceAddressInfoKHR { accelerationStructure = handle };
            built[lods[i]] = new Blas
            {
                Handle = handle,
                Storage = storage,
                Address = api.vkGetAccelerationStructureDeviceAddressKHR(&addressInfo),
                Triangles = original.Triangles,
                GeometryBase = original.GeometryBase,
            };
            var oldHandle = original.Handle;
            context.Release(() => api.vkDestroyAccelerationStructureKHR(oldHandle, null));
            original.Storage.Dispose();
            Version++;
            var saved = (long)(original.Storage.Size - sizes[i]);
            totalBytes -= saved;
            savedBytes += saved;
            copies++;
        }
        lods.Clear();
        if (copies == 0)
            return;
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AccelerationStructureBuildKHR,
            srcAccessMask = VkAccessFlags2.AccelerationStructureWriteKHR,
            dstStageMask = VkPipelineStageFlags2.AccelerationStructureBuildKHR | VkPipelineStageFlags2.AllCommands,
            dstAccessMask = VkAccessFlags2.AccelerationStructureReadKHR,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        api.vkCmdPipelineBarrier2(commands, &dependency);
        if (Debug)
            RenderLog.Info($"Ray tracing: {copies} BLAS compacted ({savedBytes >> 20} MB saved so far)");
    }

    // Returns the triangle count, 0 when the LOD has no opaque geometry, -1 when the scratch arena is exhausted.
    // One opaque triangle range of a BLAS (float3 positions at offset 0, uint32 indices).
    private struct Range
    {
        public ulong VertexAddress;
        public uint VertexStride;
        public uint VertexCount;
        public ulong IndexAddress;
        public uint FirstIndex;
        public uint IndexCount;
        public bool Opaque;
        public uint Alphamask; // bindless slot for non-opaque (alpha-tested) ranges
        public uint ColorMetal; // bindless slot of the part's ColorMetal (RT reflections), 0 = none/not ready
        public uint Extensions; // bindless slot of the part's Extensions (paint coloring), 0 = none/not ready
        public ModelPart Part;  // for late texture slots (textures still loading when the BLAS was built)
    }

    private long BuildOne(VkCommandBuffer commands, GpuLod lod, GpuBuffer arena, ref ulong arenaOffset)
    {
        var parts = new List<Range>();
        foreach (var part in lod.Parts)
        {
            if (part == null || part.IndexCount < 3 || IsTransparent(part.Technique))
                continue;
            // Alpha-tested parts (leaves, grates): non-opaque, alpha-tested by the ray queries like the shadow pass.
            var alphamask = 0u;
            if (IsAlphaTested(part.Technique) && part.Alphamask != null &&
                part.Alphamask.Status != Textures.TextureCache.State.Failed)
            {
                if (part.Alphamask.Status != Textures.TextureCache.State.Ready)
                    return -2; // its mask is still loading: retry later (do not bake solid leaves)
                alphamask = Textures.TextureCache.SlotOf(part.Alphamask);
            }
            parts.Add(new Range
            {
                VertexAddress = lod.Vertices.DeviceAddress,
                VertexStride = ModelVertex.Size,
                VertexCount = lod.VertexCount,
                IndexAddress = lod.Indices.DeviceAddress,
                FirstIndex = (uint)part.IndexStart,
                IndexCount = (uint)part.IndexCount,
                Opaque = alphamask == 0,
                Alphamask = alphamask,
                ColorMetal = part.ColorMetal is { Status: Textures.TextureCache.State.Ready }
                    ? Textures.TextureCache.SlotOf(part.ColorMetal)
                    : 0u,
                Extensions = part.Extensions is { Status: Textures.TextureCache.State.Ready }
                    ? Textures.TextureCache.SlotOf(part.Extensions)
                    : 0u,
                Part = part,
            });
        }
        if (parts.Count == 0 || lod.VertexCount == 0)
            return 0;
        var blas = BuildRanges(commands, parts, arena, ref arenaOffset);
        if (blas == null)
            return -1;
        built[lod] = blas;
        return blas.Triangles;
    }

    // Builds one BLAS from opaque triangle ranges; null when this frame's scratch arena is exhausted.
    private Blas BuildRanges(VkCommandBuffer commands, List<Range> parts, GpuBuffer arena, ref ulong arenaOffset)
    {
        var api = context.Device.Api;
        var geometries = new VkAccelerationStructureGeometryKHR[parts.Count];
        var ranges = new VkAccelerationStructureBuildRangeInfoKHR[parts.Count];
        var primitiveCounts = new uint[parts.Count];
        long triangles = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            var triangleData = new VkAccelerationStructureGeometryTrianglesDataKHR
            {
                vertexFormat = VkFormat.R32G32B32Sfloat,
                vertexStride = parts[i].VertexStride,
                maxVertex = Math.Max(parts[i].VertexCount, 1u) - 1,
                indexType = VkIndexType.Uint32,
            };
            triangleData.vertexData.deviceAddress = parts[i].VertexAddress;
            triangleData.indexData.deviceAddress = parts[i].IndexAddress;
            geometries[i] = new VkAccelerationStructureGeometryKHR
            {
                geometryType = VkGeometryTypeKHR.Triangles,
                flags = parts[i].Opaque ? VkGeometryFlagsKHR.Opaque : VkGeometryFlagsKHR.None,
            };
            geometries[i].geometry.triangles = triangleData;
            primitiveCounts[i] = parts[i].IndexCount / 3;
            ranges[i] = new VkAccelerationStructureBuildRangeInfoKHR
            {
                primitiveCount = primitiveCounts[i],
                primitiveOffset = parts[i].FirstIndex * 4u,
            };
            triangles += primitiveCounts[i];
        }

        fixed (VkAccelerationStructureGeometryKHR* pGeometries = geometries)
        fixed (VkAccelerationStructureBuildRangeInfoKHR* pRanges = ranges)
        fixed (uint* pCounts = primitiveCounts)
        {
            var buildInfo = new VkAccelerationStructureBuildGeometryInfoKHR
            {
                type = VkAccelerationStructureTypeKHR.BottomLevel,
                flags = VkBuildAccelerationStructureFlagsKHR.PreferFastTrace |
                        VkBuildAccelerationStructureFlagsKHR.AllowCompaction,
                mode = VkBuildAccelerationStructureModeKHR.Build,
                geometryCount = (uint)geometries.Length,
                pGeometries = pGeometries,
            };
            var sizes = new VkAccelerationStructureBuildSizesInfoKHR();
            api.vkGetAccelerationStructureBuildSizesKHR(VkAccelerationStructureBuildTypeKHR.Device, &buildInfo, pCounts,
                &sizes);

            // Scratch: from this frame slot's arena, or a one-off buffer for models larger than the whole arena.
            ulong scratchAddress;
            GpuBuffer oneOff = null;
            var aligned = (arenaOffset + scratchAlignment - 1) / scratchAlignment * scratchAlignment;
            if (sizes.buildScratchSize > ScratchArenaBytes)
            {
                oneOff = GpuBuffer.Create(context, sizes.buildScratchSize + scratchAlignment,
                    VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.ShaderDeviceAddress, hostVisible: false);
                scratchAddress = (oneOff.DeviceAddress + scratchAlignment - 1) / scratchAlignment * scratchAlignment;
            }
            else if (aligned + sizes.buildScratchSize > ScratchArenaBytes)
            {
                return null;
            }
            else
            {
                scratchAddress = arena.DeviceAddress + aligned;
                arenaOffset = aligned + sizes.buildScratchSize;
            }

            var storage = GpuBuffer.Create(context, sizes.accelerationStructureSize,
                VkBufferUsageFlags.AccelerationStructureStorageKHR | VkBufferUsageFlags.ShaderDeviceAddress,
                hostVisible: false);
            storage.DebugName = "blas";
            var createInfo = new VkAccelerationStructureCreateInfoKHR
            {
                buffer = storage.Handle,
                size = sizes.accelerationStructureSize,
                type = VkAccelerationStructureTypeKHR.BottomLevel,
            };
            VkAccelerationStructureKHR handle;
            api.vkCreateAccelerationStructureKHR(&createInfo, null, &handle).CheckResult("vkCreateAccelerationStructureKHR");

            buildInfo.dstAccelerationStructure = handle;
            buildInfo.scratchData.deviceAddress = scratchAddress;
            var pRange = pRanges;
            api.vkCmdBuildAccelerationStructuresKHR(commands, 1, &buildInfo, &pRange);
            if (oneOff != null)
                oneOff.Dispose(); // deferred release: freed once this frame's commands completed

            var addressInfo = new VkAccelerationStructureDeviceAddressInfoKHR { accelerationStructure = handle };
            totalBytes += (long)sizes.accelerationStructureSize;
            totalTriangles += triangles;
            Version++;
            // Geometry records (RT alpha test, RT reflection hit shading) for model BLAS; terrain BLAS (32-byte model
            // vertex layout does not apply) get none: base 0.
            var geometryBase = 0u;
            if (parts[0].VertexStride == ModelVertex.Size)
            {
                geometryBase = (uint)geometryInfos.Count;
                var anyAlpha = false;
                foreach (var range in parts)
                {
                    anyAlpha |= !range.Opaque;
                    if (range.Part != null && (TextureStillLoading(range.Part.ColorMetal, range.ColorMetal) ||
                                               TextureStillLoading(range.Part.Extensions, range.Extensions)))
                        lateTextures.Add((geometryInfos.Count, range.Part));
                    geometryInfos.Add(new RtGeometryInfo
                    {
                        Vertices = range.VertexAddress,
                        Indices = range.IndexAddress,
                        FirstIndex = range.FirstIndex,
                        Alphamask = range.Opaque ? 0u : range.Alphamask,
                        ColorMetal = range.ColorMetal,
                        Extensions = range.Extensions,
                    });
                }
                var partArray = new ModelPart[parts.Count];
                for (var i = 0; i < partArray.Length; i++)
                    partArray[i] = parts[i].Part;
                geometryParts[geometryBase] = partArray;
                if (anyAlpha)
                    alphaTestedBlas++;
            }
            return new Blas
            {
                Handle = handle,
                Storage = storage,
                Address = api.vkGetAccelerationStructureDeviceAddressKHR(&addressInfo),
                Triangles = triangles,
                GeometryBase = geometryBase,
            };
        }
    }

    // ---- Geometry BLAS (terrain cells): built from a resolver that returns the key's CURRENT geometry (null when it
    // changed or is gone: arena ranges may already belong to another cell), released when the geometry changes. ----
    public struct GeometryDesc
    {
        public ulong VertexAddress;
        public uint VertexStride;
        public uint VertexCount;
        public ulong IndexAddress;
        public uint IndexCount;
    }

    private readonly Queue<(object Key, Func<GeometryDesc?> Resolve, long ReadyFrame)> pendingGeometry = new();
    private readonly Dictionary<object, Blas> geometryBlas = new();

    public void EnqueueGeometry(object key, Func<GeometryDesc?> resolve) =>
        pendingGeometry.Enqueue((key, resolve, frame + SettleFrames));

    public bool TryGetGeometry(object key, out Blas blas) => geometryBlas.TryGetValue(key, out blas);

    public void ReleaseGeometry(object key)
    {
        if (!geometryBlas.Remove(key, out var blas))
            return;
        var api = context.Device.Api;
        var handle = blas.Handle;
        context.Release(() => api.vkDestroyAccelerationStructureKHR(handle, null));
        blas.Storage.Dispose();
        totalBytes -= (long)blas.Storage.Size;
        totalTriangles -= blas.Triangles;
        Version++;
    }

    private void BuildPendingGeometry(VkCommandBuffer commands, GpuBuffer arena, ref ulong arenaOffset, ref long triangles,
        ref int builds)
    {
        while (pendingGeometry.Count > 0 && builds < BuildBudget && triangles < TriangleBudget)
        {
            var (key, resolve, readyFrame) = pendingGeometry.Peek();
            if (readyFrame > frame)
                break;
            pendingGeometry.Dequeue();
            var desc = resolve();
            if (desc is not { } geometry || geometry.IndexCount < 3 || geometry.VertexCount == 0)
                continue;
            var blas = BuildRanges(commands, [new Range
            {
                VertexAddress = geometry.VertexAddress,
                VertexStride = geometry.VertexStride,
                VertexCount = geometry.VertexCount,
                IndexAddress = geometry.IndexAddress,
                FirstIndex = 0,
                IndexCount = geometry.IndexCount,
                Opaque = true,
            }], arena, ref arenaOffset);
            if (blas == null)
            {
                pendingGeometry.Enqueue((key, resolve, frame + 1)); // scratch full: next frame
                break;
            }
            ReleaseGeometry(key);
            geometryBlas[key] = blas;
            triangles += blas.Triangles;
            builds++;
        }
    }

    // Outside any rendering scope, after the main culling dispatch (the actor records are this frame's).
    public void RecordTlas(VkCommandBuffer commands, int frameSlot, ulong actors, uint actorCount, ulong blasTable,
        uint capacity, VRageMath.Vector3 cameraFromOrigin)
    {
        TlasAddress = 0;
        UploadGeometryInfos();
        var extraCount = (uint)ExtraInstances.Count;
        capacity += extraCount;
        if ((actors == 0 || actorCount == 0) && extraCount == 0 || capacity == 0)
            return;
        ulong extraAddress = 0;
        ulong extraDataAddress = 0;
        if (extraCount > 0)
        {
            var allocation = context.Transient.Allocate<InstanceData>((int)extraCount);
            var span = allocation.AsSpan<InstanceData>((int)extraCount);
            for (var i = 0; i < span.Length; i++)
                span[i] = ExtraInstances[i];
            extraAddress = allocation.Address;
            var records = context.Transient.Allocate<TerrainRecord>((int)extraCount);
            var recordSpan = records.AsSpan<TerrainRecord>((int)extraCount);
            var data = context.Transient.Allocate<ulong>((int)extraCount * 2);
            var dataSpan = data.AsSpan<ulong>((int)extraCount * 2);
            for (var i = 0; i < (int)extraCount; i++)
            {
                var valid = i < ExtraInstanceData.Count;
                recordSpan[i] = valid ? ExtraInstanceData[i] : default;
                dataSpan[i * 2] = valid ? records.Address + (ulong)(i * sizeof(TerrainRecord)) : 0ul;
                dataSpan[i * 2 + 1] = 0ul;
            }
            extraDataAddress = data.Address;
        }
        var api = context.Device.Api;
        ReadCounter(frameSlot);
        EnsureTlas(capacity);
        var counter = counters[frameSlot] ??= GpuBuffer.Create(context, 64,
            VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst, hostVisible: true);

        var chunkCapacity = capacity / 64u + actorCount + 16u;
        if (workBuffer == null || workCapacity < chunkCapacity)
        {
            workBuffer?.Dispose();
            workCapacity = chunkCapacity + chunkCapacity / 4;
            workBuffer = GpuBuffer.Create(context, 16ul + (ulong)workCapacity * 8,
                VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.IndirectBuffer | VkBufferUsageFlags.TransferDst,
                hostVisible: false);
            workBuffer.DebugName = "tlas emit work";
        }
        // The previous frame's emit/build still read the work list and instances: order the clears after them.
        Barrier(commands, VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AccelerationStructureBuildKHR,
            VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite | VkAccessFlags2.AccelerationStructureReadKHR,
            VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferWrite);
        var dispatchArgs = stackalloc uint[4] { 0u, 1u, 1u, 0u };
        api.vkCmdUpdateBuffer(commands, workBuffer.Handle, 0, 16, dispatchArgs);
        api.vkCmdFillBuffer(commands, instanceBuffer.Handle, 0, (ulong)instanceCapacity * 64, 0);
        api.vkCmdFillBuffer(commands, counter.Handle, 0, 64, 0);
        Barrier(commands, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferWrite,
            VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite);
        ProfileMark?.Invoke("tlas-clear");

        instancesPipeline = instancesPipeline != VkPipeline.Null ? instancesPipeline : CreateInstancesPipeline(ShaderBytecode.TlasInstances.InstancesMain);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, instancesPipeline);
        var push = new TlasPush
        {
            Actors = actors,
            BlasTable = blasTable,
            Instances = instanceBuffer.DeviceAddress,
            Counter = counter.DeviceAddress,
            Camera = new VRageMath.Vector4(cameraFromOrigin, 0f),
            ActorCount = actorCount,
            Capacity = instanceCapacity,
            Extra = extraAddress,
            ExtraCount = extraCount,
            Range = InstanceRange,
            Colors = instanceColors.DeviceAddress,
            ExtraData = extraDataAddress,
            Work = workBuffer.DeviceAddress + 0,
            WorkCapacity = workCapacity,
            Diagnostics = InstanceDiagnostics ? 1u : 0u,
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(TlasPush), &push);
        api.vkCmdDispatch(commands, (actorCount + extraCount + 63) / 64, 1, 1); // plan: one thread per actor
        Barrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite,
            VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.DrawIndirect,
            VkAccessFlags2.ShaderRead | VkAccessFlags2.IndirectCommandRead);
        emitPipeline = emitPipeline != VkPipeline.Null ? emitPipeline : CreateInstancesPipeline(ShaderBytecode.TlasInstances.EmitMain);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, emitPipeline);
        api.vkCmdDispatchIndirect(commands, workBuffer.Handle, 0); // emit: one group per 64-instance chunk
        Barrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite,
            VkPipelineStageFlags2.AccelerationStructureBuildKHR, VkAccessFlags2.ShaderRead);
        ProfileMark?.Invoke("tlas-emit");

        var instancesData = new VkAccelerationStructureGeometryInstancesDataKHR { arrayOfPointers = false };
        instancesData.data.deviceAddress = instanceBuffer.DeviceAddress;
        var geometry = new VkAccelerationStructureGeometryKHR { geometryType = VkGeometryTypeKHR.Instances };
        geometry.geometry.instances = instancesData;
        var buildInfo = new VkAccelerationStructureBuildGeometryInfoKHR
        {
            type = VkAccelerationStructureTypeKHR.TopLevel,
            flags = VkBuildAccelerationStructureFlagsKHR.PreferFastTrace,
            mode = VkBuildAccelerationStructureModeKHR.Build,
            geometryCount = 1,
            pGeometries = &geometry,
            dstAccelerationStructure = tlas,
        };
        buildInfo.scratchData.deviceAddress = AlignUp(tlasScratch.DeviceAddress, scratchAlignment);
        var range = new VkAccelerationStructureBuildRangeInfoKHR { primitiveCount = instanceCapacity };
        var pRange = &range;
        api.vkCmdBuildAccelerationStructuresKHR(commands, 1, &buildInfo, &pRange);
        Barrier(commands, VkPipelineStageFlags2.AccelerationStructureBuildKHR, VkAccessFlags2.AccelerationStructureWriteKHR,
            VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader,
            VkAccessFlags2.AccelerationStructureReadKHR);
        counterWritten[frameSlot] = true;
        var addressInfo = new VkAccelerationStructureDeviceAddressInfoKHR { accelerationStructure = tlas };
        TlasAddress = api.vkGetAccelerationStructureDeviceAddressKHR(&addressInfo);
    }

    // The slot's fence passed: the counter written when this slot was last recorded is final.
    private void ReadCounter(int frameSlot)
    {
        if (!counterWritten[frameSlot] || counters[frameSlot] == null)
            return;
        var values = (uint*)counters[frameSlot].Mapped;
        if (values == null)
            return;
        lastWritten = values[0];
        lastDropped = values[1];
        for (var i = 0; i < 7; i++)
            Breakdown[i] = values[2 + i];
        if (lastDropped > 0 && Debug)
            RenderLog.Warning($"Ray tracing: TLAS capacity exceeded, {lastDropped} instances dropped");
    }

    private void EnsureTlas(uint capacity)
    {
        if (tlas != VkAccelerationStructureKHR.Null && capacity <= instanceCapacity)
            return;
        var api = context.Device.Api;
        var newCapacity = Math.Max(capacity + capacity / 4, 4096u);
        if (tlas != VkAccelerationStructureKHR.Null)
        {
            var old = tlas;
            context.Release(() => api.vkDestroyAccelerationStructureKHR(old, null));
            tlasStorage.Dispose();
            tlasScratch.Dispose();
            instanceBuffer.Dispose();
            instanceColors.Dispose();
        }
        instanceCapacity = newCapacity;
        // 32 bytes per instance slot: paint (or the terrain record address), emissive colour/strength.
        instanceColors = GpuBuffer.Create(context, (ulong)newCapacity * 32, VkBufferUsageFlags.StorageBuffer,
            hostVisible: false);
        instanceColors.DebugName = "tlas instance colors";
        instanceBuffer = GpuBuffer.Create(context, (ulong)newCapacity * 64,
            VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst |
            VkBufferUsageFlags.AccelerationStructureBuildInputReadOnlyKHR, hostVisible: false);
        instanceBuffer.DebugName = "tlas instances";

        var instancesData = new VkAccelerationStructureGeometryInstancesDataKHR { arrayOfPointers = false };
        var geometry = new VkAccelerationStructureGeometryKHR { geometryType = VkGeometryTypeKHR.Instances };
        geometry.geometry.instances = instancesData;
        var buildInfo = new VkAccelerationStructureBuildGeometryInfoKHR
        {
            type = VkAccelerationStructureTypeKHR.TopLevel,
            flags = VkBuildAccelerationStructureFlagsKHR.PreferFastTrace,
            mode = VkBuildAccelerationStructureModeKHR.Build,
            geometryCount = 1,
            pGeometries = &geometry,
        };
        var count = newCapacity;
        var sizes = new VkAccelerationStructureBuildSizesInfoKHR();
        api.vkGetAccelerationStructureBuildSizesKHR(VkAccelerationStructureBuildTypeKHR.Device, &buildInfo, &count, &sizes);
        tlasStorage = GpuBuffer.Create(context, sizes.accelerationStructureSize,
            VkBufferUsageFlags.AccelerationStructureStorageKHR, hostVisible: false);
        tlasStorage.DebugName = "tlas";
        tlasScratch = GpuBuffer.Create(context, sizes.buildScratchSize + scratchAlignment,
            VkBufferUsageFlags.StorageBuffer, hostVisible: false);
        var createInfo = new VkAccelerationStructureCreateInfoKHR
        {
            buffer = tlasStorage.Handle,
            size = sizes.accelerationStructureSize,
            type = VkAccelerationStructureTypeKHR.TopLevel,
        };
        VkAccelerationStructureKHR handle;
        api.vkCreateAccelerationStructureKHR(&createInfo, null, &handle).CheckResult("vkCreateAccelerationStructureKHR (TLAS)");
        tlas = handle;
        RenderLog.Info($"Ray tracing: TLAS capacity {newCapacity:N0} instances ({sizes.accelerationStructureSize >> 20} MB, " +
                       $"scratch {sizes.buildScratchSize >> 20} MB)");
    }

    private VkPipeline CreateInstancesPipeline(string entry)
    {
        var api = context.Device.Api;
        var module = ShaderModule.Create(context.Device, ShaderBytecode.TlasInstances.Code);
        try
        {
            using var names = new VkStringArray([entry]);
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
            VkPipeline created;
            api.vkCreateComputePipelines(context.Device.PipelineCache, 1, &createInfo, null, &created)
                .CheckResult("vkCreateComputePipelines (tlas instances)");
            return created;
        }
        finally
        {
            api.vkDestroyShaderModule(module, null);
        }
    }

    private void Barrier(VkCommandBuffer commands, VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess,
        VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
    {
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = srcStage,
            srcAccessMask = srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;

    // Not in the BLAS: transparent parts (must not block rays) and decals (coplanar: self-shadowing). Alpha-tested parts
    // are non-opaque geometry, alpha-tested by the ray queries (Common/Lighting.slang rtOccluded).
    private static bool IsTransparent(MyMeshDrawTechnique technique) =>
        technique is MyMeshDrawTechnique.GLASS or MyMeshDrawTechnique.HOLO or MyMeshDrawTechnique.SHIELD
            or MyMeshDrawTechnique.SHIELD_LIT
            or MyMeshDrawTechnique.DECAL or MyMeshDrawTechnique.DECAL_NOPREMULT or MyMeshDrawTechnique.DECAL_CUTOUT;

    private static bool IsAlphaTested(MyMeshDrawTechnique technique) =>
        technique is MyMeshDrawTechnique.ALPHA_MASKED or MyMeshDrawTechnique.ALPHA_MASKED_SINGLE_SIDED
            or MyMeshDrawTechnique.FOLIAGE or MyMeshDrawTechnique.MESH_INSTANCED_GENERIC_MASKED;

    private void LogStats()
    {
        if (Environment.TickCount64 - lastLog < (Debug ? 5000 : 60000) || built.Count == 0)
            return;
        lastLog = Environment.TickCount64;
        RenderLog.Info($"Ray tracing: {built.Count} BLAS, {totalTriangles:N0} triangles, {totalBytes >> 20} MB " +
                       $"(compaction saved {savedBytes >> 20} MB), {pending.Count} pending; {geometryBlas.Count} terrain BLAS; " +
                       $"{alphaTestedBlas} alpha-tested BLAS ({geometryInfos.Count - 1} geometry entries); TLAS {lastWritten:N0} instances");
    }

    public void Dispose()
    {
        var api = context.Device.Api;
        foreach (var blas in built.Values)
        {
            var handle = blas.Handle;
            context.Release(() => api.vkDestroyAccelerationStructureKHR(handle, null));
            blas.Storage.Dispose();
        }
        built.Clear();
        foreach (var blas in geometryBlas.Values)
        {
            var handle = blas.Handle;
            context.Release(() => api.vkDestroyAccelerationStructureKHR(handle, null));
            blas.Storage.Dispose();
        }
        geometryBlas.Clear();
        foreach (var buffer in scratch)
            buffer?.Dispose();
        if (tlas != VkAccelerationStructureKHR.Null)
        {
            var tlasHandle = tlas;
            context.Release(() => api.vkDestroyAccelerationStructureKHR(tlasHandle, null));
            tlasStorage?.Dispose();
            tlasScratch?.Dispose();
            instanceBuffer?.Dispose();
            instanceColors?.Dispose();
            workBuffer?.Dispose();
        }
        foreach (var counter in counters)
            counter?.Dispose();
        geometryInfoBuffer?.Dispose();
        if (instancesPipeline != VkPipeline.Null)
        {
            var pipeline = instancesPipeline;
            context.Release(() => api.vkDestroyPipeline(pipeline, null));
        }
        if (emitPipeline != VkPipeline.Null)
        {
            var pipeline = emitPipeline;
            context.Release(() => api.vkDestroyPipeline(pipeline, null));
        }
        foreach (var pool in sizeQueries)
        {
            var handle = pool;
            if (handle != VkQueryPool.Null)
                context.Release(() => api.vkDestroyQueryPool(handle, null));
        }
    }
}
