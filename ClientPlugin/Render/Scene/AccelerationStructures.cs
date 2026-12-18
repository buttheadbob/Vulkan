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
        // On-demand streaming: model BLAS owners are touched by near actors; evicted when unseen for RT_BLAS_AGE.
        public GpuModel Owner;
        public long LastUsedFrame;
    }

    // Must match Common/Environment.slang RtGeometry (112 bytes): per BLAS geometry, for the RT alpha test and hit
    // shading. The last fields are only used by A2 merged BLAS: per-block paint and local-to-actor rotation.
    [StructLayout(LayoutKind.Sequential)]
    private struct RtGeometryInfo
    {
        public ulong Vertices;
        public ulong Indices;
        public uint FirstIndex;
        public uint Alphamask;
        public uint ColorMetal;
        public uint Extensions;
        public Vector4 Paint;
        public Vector4 Local0;
        public Vector4 Local1;
        public Vector4 Local2;
        public uint Flags;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    private const uint MergedGeometryFlag = 1u;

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
        var bytes = (ulong)geometryInfos.Count * (ulong)sizeof(RtGeometryInfo);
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

    // On-demand BLAS builds use a prefetch ring beyond the TLAS range, so a model is ready before its blocks enter
    // the ray-traced neighbourhood. VULKAN_RT_BLAS_PREFETCH scales it (1 = no prefetch; default 1.5).
    public static readonly float BlasPrefetchRange = InstanceRange *
        (float.TryParse(Environment.GetEnvironmentVariable("VULKAN_RT_BLAS_PREFETCH"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var prefetch)
            ? Math.Max(1f, prefetch)
            : 1.5f);

    // A2: per-actor merged BLAS for cube-instance blocks. The BLAS is built in actor-local space with one geometry
    // per (block, opaque part), each geometry carrying its block's transformData; the TLAS then has one instance
    // for the whole actor instead of one per block. Off until verified; VULKAN_RT_MERGED=1 enables it.
    public static readonly bool MergedEnabled =
        Environment.GetEnvironmentVariable("VULKAN_RT_MERGED") == "1";
    public const int MergedMinInstances = 16;
    public static readonly int MergedStableFrames =
        int.TryParse(Environment.GetEnvironmentVariable("VULKAN_RT_MERGED_STABLE"),
            System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var stable)
            ? Math.Max(0, stable)
            : 20;
    public const float MergedBuildRange = 500f;
    public static readonly int MaxMergedGeometries =
        int.TryParse(Environment.GetEnvironmentVariable("VULKAN_RT_MERGED_MAX"),
            System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var maxGeometries)
            ? Math.Max(1, maxGeometries)
            : 8192;
    private const long MaxMergedTriangles = 1_500_000;
    private const int MergedBuildBudget = 1;
    private const long MergedTriangleBudget = 1_000_000;

    private sealed class MergedEntry
    {
        public uint ActorId;
        public uint InstanceBufferId;
        public long InstanceRevision;
        public GpuLod Lod;
        public Blas Blas;
        public long LastUsedFrame;
    }

    private sealed class MergedRequest
    {
        public uint ActorId;
        public uint InstanceBufferId;
        public long InstanceRevision;
        public GpuLod Lod;
        public CubeInstanceCpu[] Blocks;
        public Func<ModelPart, (uint ColorMetal, uint Extensions, bool Screen)> Resolve;
        public long ReadyFrame;
    }

    private readonly Dictionary<uint, MergedEntry> merged = new();
    private readonly Queue<MergedRequest> pendingMerged = new();
    private readonly HashSet<(uint ActorId, long Revision)> queuedMerged = new();
    private readonly Dictionary<uint, long> wantedMerged = new();

    private readonly GpuContext context;
    private readonly Queue<(GpuModel Model, long ReadyFrame)> pending = new();
    private readonly Dictionary<GpuLod, Blas> built = new();
    private readonly HashSet<GpuModel> queued = new();
    private readonly GpuBuffer[] scratch = new GpuBuffer[FrameLoop.FramesInFlight];
    // Compaction: compacted sizes of this slot's builds are queried after the build and read back when the slot comes
    // around again (its fence passed), then each BLAS is copied into a right-sized one.
    private readonly VkQueryPool[] sizeQueries = new VkQueryPool[FrameLoop.FramesInFlight];
    // Compaction query entries: a model LOD or a terrain/geometry key. Terrain BLASes are compacted on the same
    // delayed-query path as model BLASes (no frame-time cost; saves VRAM on the 256 MB+ terrain set).
    private struct CompactionEntry
    {
        public GpuLod Lod;
        public object Key;
    }

    private readonly List<CompactionEntry>[] querySlots = new List<CompactionEntry>[FrameLoop.FramesInFlight];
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
            querySlots[i] = new List<CompactionEntry>();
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
        RenderLog.Info($"Ray tracing: merged BLAS {(MergedEnabled ? "enabled" : "off")} " +
                       $"(VULKAN_RT_MERGED=1, min {MergedMinInstances} instances, " +
                       $"range {MergedBuildRange} m, max {MaxMergedGeometries} geometries)");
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
        // TLAS culling: per-block visibility age (frames since last visible), 0 = emit every block.
        public ulong CubeAges;
        public uint CubeAgeMax;
        public uint CubeAgePad;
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

    // Called by ModelPass for models used by actors inside the RT range; keeps their BLAS alive.
    public void Touch(GpuLod lod)
    {
        if (built.TryGetValue(lod, out var blas))
            blas.LastUsedFrame = frame;
    }

    public static readonly long BlasMaxAge =
        long.TryParse(Environment.GetEnvironmentVariable("VULKAN_RT_BLAS_AGE"), out var blasAge)
            ? Math.Max(30, blasAge)
            : 240;

    // Release model BLASes no near actor has touched for BlasMaxAge frames. The next near use re-enqueues the model.
    public void PruneUnused(long currentFrame)
    {
        List<GpuLod> remove = null;
        foreach (var pair in built)
        {
            var blas = pair.Value;
            if (blas.Owner == null || currentFrame - blas.LastUsedFrame <= BlasMaxAge)
                continue;
            (remove ??= []).Add(pair.Key);
        }
        if (remove == null)
            return;
        var api = context.Device.Api;
        long bytes = 0;
        foreach (var lod in remove)
        {
            if (!built.Remove(lod, out var blas))
                continue;
            var handle = blas.Handle;
            context.Release(() => api.vkDestroyAccelerationStructureKHR(handle, null));
            blas.Storage.Dispose();
            totalBytes -= (long)blas.Storage.Size;
            totalTriangles -= blas.Triangles;
            bytes += (long)blas.Storage.Size;
            if (blas.Owner != null)
                queued.Remove(blas.Owner);
            Version++;
        }
        if (Debug)
            RenderLog.Info($"Ray tracing: pruned {remove.Count} model BLAS ({bytes >> 20} MB, age {BlasMaxAge} frames)");
    }

    // High bit of RtGeometry.colorMetal: the texture is a generated screen target (LCD / cockpit screen): its alpha is
    // not metalness and the hit is shaded as an emissive display (as the rasterised Screen material flag).
    public const uint ScreenSlotFlag = 0x80000000u;

    // The parts of every BLAS, by geometry base, for per-actor texture variants.
    private readonly Dictionary<uint, ModelPart[]> geometryParts = new();

    // A BLAS is shared per model, but screens (ChangeMaterialTexture: LCDs, cockpit displays) and skins swap textures per
    // actor. An actor with swapped textures gets its own copy of the model's geometry records (RtGeometryInfo each) with the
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
        if (frame % 120 == 0)
            PruneUnused(frame);
        CompactQueried(commands, frameSlot);
        if (pending.Count == 0 && pendingGeometry.Count == 0 && pendingMerged.Count == 0)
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
            {
                var builtBlas = built[lod];
                builtBlas.Owner = model;
                builtBlas.LastUsedFrame = frame;
                builtThisFrame.Add(new CompactionEntry { Lod = lod });
            }
        }

        // Terrain cells after the models (compacted on the delayed-query path like model BLASes).
        BuildPendingGeometry(commands, arena, ref arenaOffset, ref triangles, ref builds, builtThisFrame);

        // A2 merged BLAS after the model/terrain builds, with their own per-frame budget.
        BuildPendingMerged(commands, arena, ref arenaOffset, ref triangles, ref builds);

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
                    handles[i] = ResolveCompaction(builtThisFrame[i])?.Handle ?? VkAccelerationStructureKHR.Null;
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
        var entries = querySlots[frameSlot];
        if (entries.Count == 0)
            return;
        var api = context.Device.Api;
        var sizes = stackalloc ulong[entries.Count];
        var result = api.vkGetQueryPoolResults(sizeQueries[frameSlot], 0, (uint)entries.Count, (nuint)(entries.Count * 8),
            sizes, 8, VkQueryResultFlags.Bit64);
        if (result != VkResult.Success)
        {
            RenderLog.Warning($"Ray tracing: BLAS size query not ready ({result}); compaction skipped for {entries.Count}");
            entries.Clear();
            return;
        }
        var copies = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            var original = ResolveCompaction(entries[i]);
            if (original == null || sizes[i] == 0 ||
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
            var replacement = new Blas
            {
                Handle = handle,
                Storage = storage,
                Address = api.vkGetAccelerationStructureDeviceAddressKHR(&addressInfo),
                Triangles = original.Triangles,
                GeometryBase = original.GeometryBase,
                Owner = original.Owner,
                LastUsedFrame = original.LastUsedFrame,
            };
            ReplaceCompaction(entries[i], replacement);
            var oldHandle = original.Handle;
            context.Release(() => api.vkDestroyAccelerationStructureKHR(oldHandle, null));
            original.Storage.Dispose();
            Version++;
            var saved = (long)(original.Storage.Size - sizes[i]);
            totalBytes -= saved;
            savedBytes += saved;
            copies++;
        }
        entries.Clear();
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

    private Blas ResolveCompaction(CompactionEntry entry) =>
        entry.Lod != null
            ? built.GetValueOrDefault(entry.Lod)
            : geometryBlas.GetValueOrDefault(entry.Key);

    private void ReplaceCompaction(CompactionEntry entry, Blas blas)
    {
        if (entry.Lod != null)
            built[entry.Lod] = blas;
        else if (entry.Key != null)
            geometryBlas[entry.Key] = blas;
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
        // A2 merged BLAS: per-block geometry transform (VkTransformMatrixKHR address) and the same rows for hit shading.
        public ulong TransformAddress;
        public Vector4 Local0;
        public Vector4 Local1;
        public Vector4 Local2;
        public Vector4 Paint;
        public bool Merged;
    }

    private long BuildOne(VkCommandBuffer commands, GpuLod lod, GpuBuffer arena, ref ulong arenaOffset)
    {
        var parts = CollectOpaqueRanges(lod, out var status);
        if (parts == null)
            return status;
        var blas = BuildRanges(commands, parts, arena, ref arenaOffset);
        if (blas == null)
            return -1;
        built[lod] = blas;
        return blas.Triangles;
    }

    // Opaque ranges of a model LOD, shared by the per-model BLAS and the A2 merged BLAS. status: 0 = no opaque
    // geometry, -2 = an alpha mask is still loading (retry later, do not bake solid leaves).
    private static List<Range> CollectOpaqueRanges(GpuLod lod, out int status,
        Func<ModelPart, (uint ColorMetal, uint Extensions, bool Screen)> resolve = null)
    {
        status = 0;
        if (lod?.Parts == null || lod.VertexCount == 0)
            return null;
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
                {
                    status = -2; // its mask is still loading: retry later (do not bake solid leaves)
                    return null;
                }
                alphamask = Textures.TextureCache.SlotOf(part.Alphamask);
            }
            var colorMetal = part.ColorMetal is { Status: Textures.TextureCache.State.Ready }
                ? Textures.TextureCache.SlotOf(part.ColorMetal)
                : 0u;
            var extensions = part.Extensions is { Status: Textures.TextureCache.State.Ready }
                ? Textures.TextureCache.SlotOf(part.Extensions)
                : 0u;
            if (resolve != null)
            {
                var (overrideColorMetal, overrideExtensions, screen) = resolve(part);
                if (overrideColorMetal != 0)
                    colorMetal = overrideColorMetal | (screen ? ScreenSlotFlag : 0u);
                if (overrideExtensions != 0)
                    extensions = overrideExtensions;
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
                ColorMetal = colorMetal,
                Extensions = extensions,
                Part = part,
            });
        }
        return parts.Count == 0 ? null : parts;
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
            triangleData.transformData.deviceAddress = parts[i].TransformAddress;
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
                        Paint = range.Paint,
                        Local0 = range.Local0,
                        Local1 = range.Local1,
                        Local2 = range.Local2,
                        Flags = range.Merged ? MergedGeometryFlag : 0u,
                    });
                }
                if (!parts[0].Merged)
                {
                    var partArray = new ModelPart[parts.Count];
                    for (var i = 0; i < partArray.Length; i++)
                        partArray[i] = parts[i].Part;
                    geometryParts[geometryBase] = partArray;
                }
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
        ref int builds, List<CompactionEntry> builtThisFrame)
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
            builtThisFrame.Add(new CompactionEntry { Key = key });
            triangles += blas.Triangles;
            builds++;
        }
    }

    // ---- A2 merged BLAS (cube instance blocks) ----

    public int MergedCount => merged.Count;

    // Called by ModelPass for a stable cube-instance actor; the block snapshot keeps the build independent of later
    // instance-buffer uploads. Duplicate requests for the same revision are ignored.
    public void EnqueueMerged(uint actorId, uint instanceBufferId, GpuLod lod, InstanceBuffer instances,
        int start, int count, long revision, long currentFrame,
        Func<ModelPart, (uint ColorMetal, uint Extensions, bool Screen)> resolve)
    {
        if (!MergedEnabled || lod == null || lod.Disposed || instances?.CubeData == null)
            return;
        if (start < 0 || count < MergedMinInstances || start + count > instances.CubeData.Length)
            return;

        if (merged.TryGetValue(actorId, out var existing))
        {
            if (existing.InstanceBufferId == instanceBufferId && existing.InstanceRevision == revision &&
                existing.Lod == lod)
                return;
            ReleaseMergedEntry(existing);
        }
        if (wantedMerged.TryGetValue(actorId, out var wanted) && wanted == revision &&
            queuedMerged.Contains((actorId, revision)))
            return;

        var parts = CollectOpaqueRanges(lod, out var status);
        if (parts == null || status != 0)
            return;
        long geometries = (long)parts.Count * count;
        long mergedTriangles = 0;
        foreach (var part in parts)
            mergedTriangles += part.IndexCount / 3;
        mergedTriangles *= count;
        if (geometries <= 0 || geometries > MaxMergedGeometries || mergedTriangles > MaxMergedTriangles)
        {
            if (Debug)
                RenderLog.Info($"Ray tracing: merged BLAS skipped for actor {actorId}: " +
                               $"{count} blocks x {parts.Count} parts = {geometries} geometries, " +
                               $"{mergedTriangles:N0} triangles");
            return;
        }

        var blocks = new CubeInstanceCpu[count];
        Array.Copy(instances.CubeData, start, blocks, 0, count);
        if (Debug)
            RenderLog.Info($"Ray tracing: merged BLAS queued actor {actorId}: {count} blocks, " +
                           $"{parts.Count} parts, revision {revision}");
        wantedMerged[actorId] = revision;
        queuedMerged.Add((actorId, revision));
        pendingMerged.Enqueue(new MergedRequest
        {
            ActorId = actorId,
            InstanceBufferId = instanceBufferId,
            InstanceRevision = revision,
            Lod = lod,
            Blocks = blocks,
            Resolve = resolve,
            ReadyFrame = frame + SettleFrames,
        });
    }

    public bool TryGetMerged(uint actorId, uint instanceBufferId, long revision, GpuLod lod, out Blas blas)
    {
        blas = null;
        if (!MergedEnabled || !merged.TryGetValue(actorId, out var entry))
            return false;
        if (entry.InstanceBufferId != instanceBufferId || entry.InstanceRevision != revision || entry.Lod != lod)
        {
            ReleaseMergedEntry(entry);
            return false;
        }
        entry.LastUsedFrame = frame;
        blas = entry.Blas;
        return true;
    }

    public void RemoveMerged(uint actorId)
    {
        if (merged.TryGetValue(actorId, out var entry))
            ReleaseMergedEntry(entry);
        wantedMerged.Remove(actorId);
    }

    public void RemoveAllMerged()
    {
        var ids = new List<uint>(merged.Keys);
        foreach (var id in ids)
            RemoveMerged(id);
        pendingMerged.Clear();
        queuedMerged.Clear();
        wantedMerged.Clear();
    }

    public void PruneMerged(long currentFrame, long maxUnusedFrames)
    {
        if (merged.Count == 0)
            return;
        var ids = new List<uint>(merged.Keys);
        foreach (var id in ids)
            if (merged.TryGetValue(id, out var entry) && currentFrame - entry.LastUsedFrame > maxUnusedFrames)
                RemoveMerged(id);
    }

    private void ReleaseMergedEntry(MergedEntry entry)
    {
        if (entry == null)
            return;
        merged.Remove(entry.ActorId);
        var blas = entry.Blas;
        if (blas == null)
            return;
        var api = context.Device.Api;
        var handle = blas.Handle;
        context.Release(() => api.vkDestroyAccelerationStructureKHR(handle, null));
        blas.Storage.Dispose();
        totalBytes -= (long)blas.Storage.Size;
        totalTriangles -= blas.Triangles;
        Version++;
    }

    private static readonly Vector3[] PackedDir =
    [
        new(0, 0, -1), new(0, 0, 1), new(-1, 0, 0),
        new(1, 0, 0), new(0, 1, 0), new(0, -1, 0),
    ];

    // MyCubeInstanceData.TranslationAndRot: xyz translation, w packed direction (same decode as Model.slang).
    private static void DecodeCubeTransform(Vector4 translationAndRot, out Vector4 local0, out Vector4 local1,
        out Vector4 local2)
    {
        var dir = (int)translationAndRot.W;
        if (dir < 0 || dir >= 36)
            dir = 0;
        var forward = PackedDir[dir / 6];
        var up = PackedDir[dir - (dir / 6) * 6];
        var right = Vector3.Cross(up, -forward);
        // TLAS-style 3x4 rows: the columns of the row-vector rotation, matching TlasInstances.slang's composition and
        // the hit shader's mul(matrix, normal) convention (the raster path uses mul(normal, rotation)).
        local0 = new Vector4(right.X, up.X, -forward.X, translationAndRot.X);
        local1 = new Vector4(right.Y, up.Y, -forward.Y, translationAndRot.Y);
        local2 = new Vector4(right.Z, up.Z, -forward.Z, translationAndRot.Z);
    }

    private static unsafe VkTransformMatrixKHR TransformMatrix(Vector4 r0, Vector4 r1, Vector4 r2)
    {
        var matrix = new VkTransformMatrixKHR();
        var p = (float*)&matrix;
        p[0] = r0.X; p[1] = r0.Y; p[2] = r0.Z; p[3] = r0.W;
        p[4] = r1.X; p[5] = r1.Y; p[6] = r1.Z; p[7] = r1.W;
        p[8] = r2.X; p[9] = r2.Y; p[10] = r2.Z; p[11] = r2.W;
        return matrix;
    }

    private void BuildPendingMerged(VkCommandBuffer commands, GpuBuffer arena, ref ulong arenaOffset,
        ref long triangles, ref int builds)
    {
        if (!MergedEnabled || pendingMerged.Count == 0)
            return;

        var mergedBuilds = 0;
        long mergedTriangles = 0;
        while (pendingMerged.Count > 0 && mergedBuilds < MergedBuildBudget && mergedTriangles < MergedTriangleBudget)
        {
            var request = pendingMerged.Peek();
            if (request.ReadyFrame > frame)
                break;
            pendingMerged.Dequeue();
            queuedMerged.Remove((request.ActorId, request.InstanceRevision));

            if (request.Lod.Disposed ||
                !wantedMerged.TryGetValue(request.ActorId, out var wanted) || wanted != request.InstanceRevision)
                continue;

            var parts = CollectOpaqueRanges(request.Lod, out var status, request.Resolve);
            if (parts == null)
            {
                if (status == -2)
                {
                    request.ReadyFrame = frame + 1; // alpha mask still loading
                    pendingMerged.Enqueue(request);
                    queuedMerged.Add((request.ActorId, request.InstanceRevision));
                }
                else
                    wantedMerged.Remove(request.ActorId);
                continue;
            }

            long geometries = (long)parts.Count * request.Blocks.Length;
            long mergedTrianglesEstimate = 0;
            foreach (var part in parts)
                mergedTrianglesEstimate += part.IndexCount / 3;
            mergedTrianglesEstimate *= request.Blocks.Length;
            if (geometries <= 0 || geometries > MaxMergedGeometries ||
                mergedTrianglesEstimate > MaxMergedTriangles)
            {
                wantedMerged.Remove(request.ActorId);
                continue;
            }

            var transformBytes = (ulong)request.Blocks.Length * (ulong)sizeof(VkTransformMatrixKHR);
            var transforms = GpuBuffer.Create(context, transformBytes,
                VkBufferUsageFlags.AccelerationStructureBuildInputReadOnlyKHR, hostVisible: true);
            transforms.DebugName = "merged blas transforms";
            var destination = (byte*)transforms.Mapped;
            var ranges = new List<Range>((int)geometries);
            for (var blockIndex = 0; blockIndex < request.Blocks.Length; blockIndex++)
            {
                var block = request.Blocks[blockIndex];
                DecodeCubeTransform(block.TranslationAndRot, out var local0, out var local1, out var local2);
                var matrix = TransformMatrix(local0, local1, local2);
                *(VkTransformMatrixKHR*)(destination + blockIndex * sizeof(VkTransformMatrixKHR)) = matrix;
                var transformAddress = transforms.DeviceAddress +
                                       (ulong)(blockIndex * sizeof(VkTransformMatrixKHR));
                foreach (var template in parts)
                {
                    var range = template;
                    range.TransformAddress = transformAddress;
                    range.Local0 = local0;
                    range.Local1 = local1;
                    range.Local2 = local2;
                    range.Paint = block.ColorMaskHsv;
                    range.Merged = true;
                    ranges.Add(range);
                }
            }

            // Host-written transform buffer -> AS build.
            var hostBarrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.Host,
                srcAccessMask = VkAccessFlags2.HostWrite,
                dstStageMask = VkPipelineStageFlags2.AccelerationStructureBuildKHR,
                dstAccessMask = VkAccessFlags2.ShaderRead,
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &hostBarrier };
            context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);

            var blas = BuildRanges(commands, ranges, arena, ref arenaOffset);
            if (blas == null)
            {
                transforms.Dispose(); // scratch arena full: retry next frame
                request.ReadyFrame = frame + 1;
                pendingMerged.Enqueue(request);
                queuedMerged.Add((request.ActorId, request.InstanceRevision));
                break;
            }
            context.Release(() => transforms.Dispose());

            if (merged.TryGetValue(request.ActorId, out var old))
                ReleaseMergedEntry(old);
            merged[request.ActorId] = new MergedEntry
            {
                ActorId = request.ActorId,
                InstanceBufferId = request.InstanceBufferId,
                InstanceRevision = request.InstanceRevision,
                Lod = request.Lod,
                Blas = blas,
                LastUsedFrame = frame,
            };
            wantedMerged.Remove(request.ActorId);
            triangles += blas.Triangles;
            builds++;
            mergedBuilds++;
            mergedTriangles += blas.Triangles;
            if (Debug)
                RenderLog.Info($"Ray tracing: merged BLAS actor {request.ActorId}: {request.Blocks.Length} blocks, " +
                               $"{parts.Count} parts, {geometries:N0} geometries, {blas.Triangles:N0} triangles, " +
                               $"{blas.Storage.Size >> 20} MB");
        }
    }

    // Outside any rendering scope, after the main culling dispatch (the actor records are this frame's).
    public void RecordTlas(VkCommandBuffer commands, int frameSlot, ulong actors, uint actorCount, ulong blasTable,
        uint capacity, VRageMath.Vector3 cameraFromOrigin, ulong cubeAges = 0, uint cubeAgeMax = 0, bool asyncQueue = false)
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
        if (!asyncQueue)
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
            CubeAges = cubeAges,
            CubeAgeMax = cubeAgeMax,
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
        if (!asyncQueue)
            ProfileMark?.Invoke("tlas-emit");

        var instancesData = new VkAccelerationStructureGeometryInstancesDataKHR { arrayOfPointers = false };
        instancesData.data.deviceAddress = instanceBuffer.DeviceAddress;
        var geometry = new VkAccelerationStructureGeometryKHR { geometryType = VkGeometryTypeKHR.Instances };
        geometry.geometry.instances = instancesData;
        var buildInfo = new VkAccelerationStructureBuildGeometryInfoKHR
        {
            type = VkAccelerationStructureTypeKHR.TopLevel,
            flags = TlasFlags,
            mode = VkBuildAccelerationStructureModeKHR.Build,
            geometryCount = 1,
            pGeometries = &geometry,
            dstAccelerationStructure = tlas,
        };
        buildInfo.scratchData.deviceAddress = AlignUp(tlasScratch.DeviceAddress, scratchAlignment);
        // Full capacity: unused slots are zero (inactive). Building only the live count (+25 %) measured no gain on
        // RADV (2026-12-17, 0.47 vs 0.48 ms for 81k live of 132k slots) and could drop instances on a sudden jump.
        var range = new VkAccelerationStructureBuildRangeInfoKHR { primitiveCount = instanceCapacity };
        var pRange = &range;
        api.vkCmdBuildAccelerationStructuresKHR(commands, 1, &buildInfo, &pRange);
        // Async compute queue: the semaphore makes everything visible to the graphics queue (no fragment stage here).
        if (!asyncQueue)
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

    // VULKAN_TLAS_FAST_BUILD=1: build the TLAS for build speed instead of trace speed (comparison).
    private static readonly VkBuildAccelerationStructureFlagsKHR TlasFlags =
        Environment.GetEnvironmentVariable("VULKAN_TLAS_FAST_BUILD") == "1"
            ? VkBuildAccelerationStructureFlagsKHR.PreferFastBuild
            : VkBuildAccelerationStructureFlagsKHR.PreferFastTrace;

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
            flags = TlasFlags,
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
