using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Textures;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRage;
using VRage.Library;
using VRageMath;
using VRageRender;
using VRageRender.Messages;
using VRageRender.Voxels;

namespace ClientPlugin.Render.Scene;

// Voxel/planet renderer. The game's clipmap owns the LOD and meshing work; this pass receives finished
// cell data, uploads it in a compact 24-byte vertex format, and draws it with a port of the stock
// triplanar shading (TriplanarSingle/TriplanarMulti: per-vertex material blending, distance-tiered
// tiling with far texture sets, anti-tiling offsets, triplanar normal mapping and per-vertex colour shift).
internal sealed unsafe partial class VoxelPass : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct VoxelVertex
    {
        public Vector3 Position;
        public uint Material;
        public uint PackedNormal;
        public uint ColorShift;
    }

    // Mirrors stock TriplanarMaterialConstants (Geometry/Materials/TriplanarMaterialConstants.hlsli) with
    // bindless slots instead of texture-array slices. Must match VoxelMaterial in Shaders/Scene/Voxel.slang
    // (152 bytes; this order gives the same offsets under scalar and std430 rules). Slots: per texture set
    // (0 = near, 1 = far1, 2 = far2) cmXZnY, cmY, ngXZnY, ngY, extXZnY, extY.
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct VoxelMaterialGpu
    {
        public MyRenderVoxelMaterialData.TilingSetup Tiling;
        public Vector3 ColorFar3;
        public uint Flags;
        public fixed uint Slots[18];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public ulong Frame;
        public ulong Materials;
        public ulong DrawData; // GPU-driven draws (VoxelGpuDraws); 0 = the per-draw fields below
        public Vector4 World0;
        public Vector4 World1;
        public Vector4 World2;
        public Vector4 World3;
        public uint MultiMaterial;
        public uint DrawBase;
        public Vector3 VoxelOffset;
        public float VoxelScale;
        public ulong Spherize; // per-frame table (VoxelGpuDraws): float4 per spherized actor, xyz camera-relative centre, w radius; 0 = none
    }

    private sealed class VoxelPart
    {
        // The cell's geometry in the shared arena; StartIndex is relative to the cell's indices.
        public VoxelArena.Allocation Geometry;
        public uint StartIndex;
        public uint IndexCount;
        public bool MultiMaterial;
        public MyVoxelMaterialTriple Materials;
    }

    private sealed class VoxelCell : IMyVoxelActorCell
    {
        private readonly VoxelPass pass;
        public readonly VoxelActor Actor;
        private readonly List<VoxelPart> parts = new();
        private VoxelArena.Allocation geometry;
        private uint indexCount;
        private ulong allocatedBytes;
        private bool visible = true;
        private bool disposed;

        public Vector3D Offset { get; }
        public int Lod { get; }
        public BoundingBox Bounds
        {
            get => bounds;
            private set
            {
                bounds = value;
                WorldBoundsVersion = -1; // recomputed by VoxelPass.CellWorldBounds
            }
        }
        private BoundingBox bounds = BoundingBox.CreateInvalid();
        // Absolute world AABB of Bounds under the actor matrix with version WorldBoundsVersion (-1 = stale).
        public BoundingBoxD WorldBounds;
        public long WorldBoundsVersion = -1;
        public bool Visible => visible;
        public IReadOnlyList<VoxelPart> Parts => parts;

        // Depth-only views (shadow cascades, spot maps, terrain/sky occlusion): the parts' index ranges merged into
        // contiguous runs - one draw per run instead of one per material part (2026-12-17: 86 cells drew ~3300 parts
        // per frame in the spot maps, ~1 ms of render-thread CPU). Rebuilt lazily when the parts change.
        private readonly List<(uint Start, uint Count)> depthRuns = new();
        private int depthRunsPartsVersion = -1;
        private int partsVersion;

        public List<(uint Start, uint Count)> DepthRuns
        {
            get
            {
                // Parts are replaced wholesale on every mesh update, which bumps partsVersion; a changed count also
                // catches any path that edits the list directly.
                var version = partsVersion ^ (parts.Count << 20);
                if (version == depthRunsPartsVersion)
                    return depthRuns;
                depthRunsPartsVersion = version;
                depthRuns.Clear();
                if (parts.Count == 0)
                    return depthRuns;
                var sorted = new List<(uint Start, uint End)>(parts.Count);
                foreach (var part in parts)
                {
                    if (part.IndexCount != 0)
                        sorted.Add((part.StartIndex, part.StartIndex + part.IndexCount));
                }
                sorted.Sort((a, b) => a.Start.CompareTo(b.Start));
                foreach (var (start, end) in sorted)
                {
                    if (depthRuns.Count > 0)
                    {
                        var last = depthRuns[^1];
                        var lastEnd = last.Start + last.Count;
                        if (start <= lastEnd)
                        {
                            if (end > lastEnd)
                                depthRuns[^1] = (last.Start, end - last.Start);
                            continue;
                        }
                    }
                    depthRuns.Add((start, end - start));
                }
                return depthRuns;
            }
        }
        public uint IndexCount => indexCount;
        public ulong GeometryVertexAddress => geometry.IsValid ? geometry.VertexAddress : 0;
        public ulong GeometryIndexAddress => geometry.IsValid ? geometry.IndexAddress : 0;
        // Generated grass for this mesh (VoxelFoliage.cs); dropped whenever the mesh changes.
        public FoliageStream Foliage;
        public float FoliageFade; // 0..1, see VoxelFoliage (LOD-switch cross-fade)
        public MatrixD FoliageWorld;  // absolute cell matrix the grass was last drawn with (fade-out after remesh)
        public float FoliageLodScale;

        public VoxelCell(VoxelPass pass, VoxelActor actor, Vector3D offset, int lod)
        {
            this.pass = pass;
            Actor = actor;
            Offset = offset;
            Lod = lod;
        }

        public void UpdateMesh(ref MyVoxelRenderCellData data, ref IMyVoxelUpdateBatch updateBatch)
        {
            if (disposed)
                return;
            Bounds = data.CellBounds;
            if (!pass.Enabled)
            {
                // Safe mode: keep advancing the clipmap (so world loading completes) but release any
                // GPU buffers and do not upload new terrain.
                pass.RayTracing?.ReleaseGeometry(this);
                pass.arena.Free(geometry);
                geometry = default;
                parts.Clear();
                partsVersion++;
                pass.RemoveBytes(allocatedBytes);
                allocatedBytes = 0;
                return;
            }

            if (data.Vertices == null || data.Normals == null || data.Indices == null)
                return;
            var vertexCount = data.VertexCount > 0 ? data.VertexCount : data.Vertices.Size / 16;
            var indexCountLocal = data.IndexCount > 0
                ? data.IndexCount
                : data.Indices.Size / (data.ShortIndices ? 2 : 4);
            if (vertexCount <= 0 || indexCountLocal <= 0)
                return;
            vertexCount = Math.Min(vertexCount, data.Vertices.Size / 16);
            vertexCount = Math.Min(vertexCount, data.Normals.Size / 8);
            indexCountLocal = Math.Min(indexCountLocal,
                data.Indices.Size / (data.ShortIndices ? 2 : 4));
            if (vertexCount <= 0 || indexCountLocal <= 0)
                return;
            // Guard against pathological cells (malformed stitch data or a very high LOD) that
            // would create a multi-million-vertex draw and stall the GPU.
            if (vertexCount > 2_000_000 || indexCountLocal > 6_000_000)
            {
                pass.ReportOversizedCell(vertexCount, indexCountLocal);
                return;
            }

            // Reject malformed cell data before it can become an out-of-bounds GPU vertex fetch.
            // Robust buffer access is not guaranteed on every driver; a bad index can hang the GPU.
            var maxIndex = 0u;
            if (data.ShortIndices)
            {
                var src = (ushort*)data.Indices.Ptr;
                for (var i = 0; i < indexCountLocal; i++)
                    maxIndex = Math.Max(maxIndex, src[i]);
            }
            else
            {
                var src = (uint*)data.Indices.Ptr;
                for (var i = 0; i < indexCountLocal; i++)
                    maxIndex = Math.Max(maxIndex, src[i]);
            }
            if (maxIndex >= (uint)vertexCount)
            {
                pass.ReportInvalidCell(maxIndex, vertexCount);
                return;
            }

            var vertexBytes = (ulong)Math.Max(1, vertexCount) * (ulong)sizeof(VoxelVertex);
            var indexBytes = (ulong)Math.Max(1, indexCountLocal) * sizeof(uint);
            var newBytes = vertexBytes + indexBytes;
            var projected = pass.allocatedBytes + newBytes - allocatedBytes;
            if (projected > VoxelByteBudget)
            {
                pass.ReportBudgetExceeded(projected);
                return;
            }

            var newGeometry = pass.arena.Allocate((uint)Math.Max(1, vertexCount), (uint)Math.Max(1, indexCountLocal));

            // Build one interleaved vertex stream and a native u32 index stream, then upload them
            // through the normal transfer path. Device-local buffers keep the GPU from reading
            // per-cell geometry out of host-visible/GTT memory, which is both slow and was causing
            // device faults on RADV.
            // Pooled staging arrays: UploadBuffer copies them into the upload ring immediately.
            var vertexBytesArray = System.Buffers.ArrayPool<byte>.Shared.Rent((int)vertexBytes);
            var srcPositions = (byte*)data.Vertices.Ptr;
            var srcNormals = (byte*)data.Normals.Ptr;
            fixed (byte* dstVertices = vertexBytesArray)
            {
                for (var i = 0; i < vertexCount; i++)
                {
                    Buffer.MemoryCopy(srcPositions + i * 16L, dstVertices + i * sizeof(VoxelVertex),
                        16, 16);
                    Buffer.MemoryCopy(srcNormals + i * 8L,
                        dstVertices + i * sizeof(VoxelVertex) + 16, 8, 8);
                }
            }

            var indexBytesArray = System.Buffers.ArrayPool<byte>.Shared.Rent((int)indexBytes);
            fixed (byte* dstIndicesBytes = indexBytesArray)
            {
                var dstIndices = (uint*)dstIndicesBytes;
                if (data.ShortIndices)
                {
                    var src = (ushort*)data.Indices.Ptr;
                    for (var i = 0; i < indexCountLocal; i++)
                        dstIndices[i] = src[i];
                }
                else
                {
                    Buffer.MemoryCopy(data.Indices.Ptr.ToPointer(), dstIndices,
                        (long)indexCountLocal * sizeof(uint), (long)indexCountLocal * sizeof(uint));
                }
            }
            pass.context.Uploads.UploadBuffer(newGeometry.Block.Vertices,
                vertexBytesArray.AsSpan(0, (int)vertexBytes), (ulong)newGeometry.VertexBase * VoxelArena.VertexStride);
            pass.context.Uploads.UploadBuffer(newGeometry.Block.Indices,
                indexBytesArray.AsSpan(0, (int)indexBytes), (ulong)newGeometry.IndexBase * sizeof(uint));
            System.Buffers.ArrayPool<byte>.Shared.Return(vertexBytesArray);
            System.Buffers.ArrayPool<byte>.Shared.Return(indexBytesArray);

            pass.RayTracing?.ReleaseGeometry(this);
            pass.arena.Free(geometry);
            parts.Clear();
            partsVersion++;
            pass.RemoveBytes(allocatedBytes);
            pass.RetireFoliage(this);
            pass.BumpRevision();

            geometry = newGeometry;
            indexCount = (uint)indexCountLocal;
            // Ray tracing (Phase 6): near terrain cells get a BLAS (built a few frames later, only if this cell still
            // owns this geometry - freed arena ranges can already hold another cell's mesh).
            if (pass.RayTracing != null && Lod <= RtMaxLod)
            {
                var built = newGeometry;
                var builtIndices = indexCount;
                pass.RayTracing.EnqueueGeometry(this, () => !disposed && geometry.Block == built.Block &&
                                                            geometry.VertexBase == built.VertexBase &&
                                                            geometry.IndexBase == built.IndexBase
                    ? new AccelerationStructures.GeometryDesc
                    {
                        VertexAddress = built.VertexAddress,
                        VertexStride = VoxelArena.VertexStride,
                        VertexCount = built.VertexCount,
                        IndexAddress = built.IndexAddress,
                        IndexCount = builtIndices,
                    }
                    : null);
            }
            allocatedBytes = newBytes;
            pass.AddBytes(newBytes);
            Bounds = data.CellBounds;

            if (data.Parts is { Length: > 0 })
            {
                foreach (var p in data.Parts)
                {
                    if (p.IndexCount <= 0 || p.StartIndex < 0)
                        continue;
                    var start = (uint)p.StartIndex;
                    var count = (uint)p.IndexCount;
                    if (start >= indexCountLocal)
                        continue;
                    var remaining = (uint)indexCountLocal - start;
                    if (count > remaining)
                        count = remaining;
                    if (count == 0)
                        continue;
                    parts.Add(new VoxelPart
                    {
                        Geometry = newGeometry,
                        StartIndex = start,
                        IndexCount = count,
                        // Stock TriplanarMulti vs TriplanarSingle (MyVoxelMaterialTriple.MultiMaterial); the
                        // material indices themselves come from the vertex stream in both cases.
                        MultiMaterial = p.Materials.I1 != byte.MaxValue,
                        Materials = p.Materials,
                    });
                }
            }
            if (parts.Count == 0)
            {
                parts.Add(new VoxelPart
                {
                    Geometry = newGeometry,
                    StartIndex = 0,
                    IndexCount = (uint)indexCountLocal,
                    Materials = new MyVoxelMaterialTriple { I0 = 0, I1 = byte.MaxValue, I2 = byte.MaxValue },
                });
            }
        }

        public void SetVisible(bool visible, bool notify = true)
        {
            // The clipmap batches cell swaps: applying visibility immediately makes the old LOD
            // disappear before the replacement has its mesh, which reads as sections of terrain
            // popping while moving.
            if (Actor.IsBatching)
                Actor.QueueVisibility(this, visible);
            else
            {
                if (this.visible != visible)
                    pass.BumpRevision();
                this.visible = visible;
            }
        }

        public void ApplyVisibility(bool value)
        {
            if (visible != value)
                pass.BumpRevision();
            visible = value;
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            pass.RetireFoliage(this);
            pass.BumpRevision();
            pass.RayTracing?.ReleaseGeometry(this);
            pass.arena.Free(geometry);
            geometry = default;
            parts.Clear();
            partsVersion++;
            pass.RemoveBytes(allocatedBytes);
            allocatedBytes = 0;
        }
    }

    private sealed class VoxelActor : IMyVoxelActor
    {
        private readonly VoxelPass pass;
        private readonly List<VoxelCell> cells = new();
        private readonly List<(VoxelCell Cell, bool Visible)> pendingVisibility = new();
        private readonly List<VoxelCell> pendingDeletion = new();
        public IMyLodController Clipmap { get; }
        public MatrixD WorldMatrix
        {
            get => worldMatrix;
            private set
            {
                worldMatrix = value;
                MatrixVersion++;
            }
        }
        private MatrixD worldMatrix;
        // Bumped whenever WorldMatrix changes (cached cell world bounds compare against it).
        public long MatrixVersion { get; private set; }
        public bool Visible { get; set; } = true;
        // Stock "spherical effect for planet from the distance" (VertexTemplateBase.hlsli): radius and centre of the planet.
        public float? SpherizeRadius { get; }
        public Vector3D SpherizeCenter { get; }

        public uint Id { get; }
        public Vector3I Size { get; set; }
        public MyVoxelActorTransitionMode TransitionMode { get; set; } = MyVoxelActorTransitionMode.Immediate;
        public bool IsBatching { get; private set; }

        public event VisibilityChange CellChange;
        public event ActionRef<MatrixD> Move;

        public List<VoxelCell> Cells => cells;

        public VoxelActor(VoxelPass pass, MyRenderMessageVoxelCreate message)
        {
            this.pass = pass;
            Clipmap = message.Clipmap;
            Id = message.Id;
            Size = message.Size;
            WorldMatrix = message.WorldMatrix;
            SpherizeRadius = message.SpherizeRadius;
            SpherizeCenter = message.SpherizePosition;
        }

        public IMyVoxelActorCell CreateCell(Vector3D offset, int lod, bool notify = false)
        {
            var cell = new VoxelCell(pass, this, offset, lod);
            cells.Add(cell);
            return cell;
        }

        public void DeleteCell(IMyVoxelActorCell cell, bool notify = false)
        {
            if (cell is not VoxelCell voxelCell)
                return;
            if (IsBatching)
            {
                // Keep drawing the old cell until the batch's replacement mesh is visible.
                if (!pendingDeletion.Contains(voxelCell))
                    pendingDeletion.Add(voxelCell);
                return;
            }
            cells.Remove(voxelCell);
            voxelCell.Dispose();
        }

        public void QueueVisibility(VoxelCell cell, bool visible) =>
            pendingVisibility.Add((cell, visible));

        public void BeginBatch(MyVoxelActorTransitionMode? switchMode = null)
        {
            IsBatching = true;
        }

        public void EndBatch(bool justLoaded)
        {
            foreach (var (cell, visible) in pendingVisibility)
                cell.ApplyVisibility(visible);
            pendingVisibility.Clear();
            foreach (var cell in pendingDeletion)
            {
                cells.Remove(cell);
                cell.Dispose();
            }
            pendingDeletion.Clear();
            IsBatching = false;
        }

        public void SetWorldMatrix(MatrixD matrix)
        {
            WorldMatrix = matrix;
            pass.BumpDrawRevision();
            Move?.Invoke(ref matrix);
        }

        public void NotifyCellChange(Vector3D offset, int lod, bool visible) =>
            CellChange?.Invoke(offset, lod, visible);

        public void Dispose()
        {
            try
            {
                Clipmap?.Unload();
            }
            catch (Exception e)
            {
                RenderLog.Warning($"Voxel clipmap unload failed: {e.Message}");
            }
            foreach (var cell in cells)
                cell.Dispose();
            cells.Clear();
            pendingVisibility.Clear();
            pendingDeletion.Clear();
        }
    }

    private const ulong VoxelByteBudget = 256UL * 1024 * 1024;

    // Safety cap for pathological clips. Real planet views need ~8k material-part draws for ~600
    // cells; the old 8192 limit silently truncated the tail of the cell list, which made whole
    // terrain regions disappear/flicker while moving.
    private const int MaxDrawsPerFrame = 65536;
    private const int LegacyDrawCap = 8192;
    private static readonly string UnstableMarker = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SpaceEngineers", "Storage", "Vulkan.voxels-unstable");

    private static readonly VkVertexInputBindingDescription[] VertexBindings =
    [
        new() { binding = 0, stride = (uint)sizeof(VoxelVertex), inputRate = VkVertexInputRate.Vertex },
    ];

    private static readonly VkVertexInputAttributeDescription[] VertexAttributes =
    [
        new() { location = 0, binding = 0, format = VkFormat.R32G32B32Sfloat, offset = 0 },
        new() { location = 1, binding = 0, format = VkFormat.R32Uint, offset = 12 },
        new() { location = 2, binding = 0, format = VkFormat.R32Uint, offset = 16 },
        new() { location = 3, binding = 0, format = VkFormat.R32Uint, offset = 20 },
    ];

    private readonly GpuContext context;
    private readonly VoxelArena arena;

    // Phase 6 ray tracing: terrain cells up to this LOD get a BLAS and a TLAS instance within RtMaxDistance.
    private const int RtMaxLod = 4;
    private const double RtMaxDistance = 3000.0;
    // VULKAN_RT_NO_TERRAIN=1 (test): no terrain instances in the TLAS (isolating ray-tracing artefacts).
    private static readonly bool RtNoTerrain = Environment.GetEnvironmentVariable("VULKAN_RT_NO_TERRAIN") == "1";
    public AccelerationStructures RayTracing { get; set; }

    // Camera-relative TLAS instances for the visible terrain cells that have a BLAS (row-vector cell world as in the
    // draw path: actor matrix, cell offset, LOD scale, minus the camera).
    public ulong MaterialBufferAddress => materialBuffer?.DeviceAddress ?? 0;

    public void AppendRtInstances(List<AccelerationStructures.InstanceData> target,
        List<AccelerationStructures.TerrainRecord> targetData, Vector3D cameraPosition)
    {
        if (RayTracing == null || RtNoTerrain)
            return;
        var maxSq = RtMaxDistance * RtMaxDistance;
        foreach (var actor in actors.Values)
        {
            if (!actor.Visible)
                continue;
            var actorMatrix = actor.WorldMatrix;
            foreach (var cell in actor.Cells)
            {
                if (!cell.Visible || cell.Lod > RtMaxLod || !RayTracing.TryGetGeometry(cell, out var blas))
                    continue;
                var lodScale = 1 << cell.Lod;
                var cellWorld = actorMatrix;
                cellWorld.Translation = actorMatrix.Translation + Vector3D.TransformNormal(cell.Offset, actorMatrix);
                cellWorld.M11 *= lodScale; cellWorld.M12 *= lodScale; cellWorld.M13 *= lodScale;
                cellWorld.M21 *= lodScale; cellWorld.M22 *= lodScale; cellWorld.M23 *= lodScale;
                cellWorld.M31 *= lodScale; cellWorld.M32 *= lodScale; cellWorld.M33 *= lodScale;
                cellWorld.Translation -= cameraPosition;
                if (cell.Bounds.Min.X <= cell.Bounds.Max.X)
                {
                    var bounds = cell.Bounds.Transform((Matrix)cellWorld);
                    var closest = Vector3.Clamp(Vector3.Zero, bounds.Min, bounds.Max);
                    if (closest.LengthSquared() > maxSq)
                        continue;
                }
                var world = Matrix.Transpose((Matrix)cellWorld);
                target.Add(new AccelerationStructures.InstanceData
                {
                    Row0 = new Vector4(world.M11, world.M12, world.M13, world.M14),
                    Row1 = new Vector4(world.M21, world.M22, world.M23, world.M24),
                    Row2 = new Vector4(world.M31, world.M32, world.M33, world.M34),
                    // Custom index 0xFFFFFF marks terrain: RT reflection hits read the cell's vertices from the data slot.
                    CustomIndexAndMask = 0xFFFFFFu | (0xFFu << 24),
                    SbtOffsetAndFlags = (0x4u | 0x1u) << 24, // FORCE_OPAQUE | FACING_CULL_DISABLE
                    Blas = blas.Address,
                });
                targetData.Add(new AccelerationStructures.TerrainRecord
                {
                    Vertices = cell.GeometryVertexAddress,
                    Indices = cell.GeometryIndexAddress,
                    VoxelOffset = new Vector3((float)cell.Offset.X, (float)cell.Offset.Y, (float)cell.Offset.Z),
                    VoxelScale = lodScale,
                });
            }
        }
    }
    private readonly TextureCache textures;
    private readonly VkPipeline pipeline;
    private readonly VkPipeline probePipeline;
    private readonly VkPipeline occlusionPipeline;
    private readonly Dictionary<uint, VoxelActor> actors = new();
    private readonly GpuBuffer materialBuffer;
    private readonly VoxelMaterialGpu[] materialData = new VoxelMaterialGpu[256];
    private MyRenderVoxelMaterialData[] cachedMaterials;

    // The game's voxel materials (index = voxel material index), for voxel-debris models.
    public MyRenderVoxelMaterialData[] Materials => cachedMaterials;
    private long materialGeneration = -1;
    // Terrain (within 3 km) in the reflection/ambient probe: without it the probe's lower hemisphere shows bright sky, so every shaded
    // surface (tree interiors, undersides) was 1.3-1.9x too bright and too blue against stock (2026-11-01, measured: +0.1 ms).
    // VULKAN_VOXEL_PROBE=0 turns it off (comparisons).
    private readonly bool probeVoxels = Environment.GetEnvironmentVariable("VULKAN_VOXEL_PROBE") != "0";
    private readonly bool disabledByEnvironment = Environment.GetEnvironmentVariable("VULKAN_NO_VOXEL") == "1";
    private readonly bool drawDisabledByEnvironment =
        Environment.GetEnvironmentVariable("VULKAN_VOXEL_NO_DRAW") == "1";
    private bool loggedMaterials;
    private bool loggedBudget;
    private bool loggedInvalidCell;
    private bool loggedOversizedCell;
    private bool loggedInvalidBuffer;
    private ulong allocatedBytes;
    private long lastStatsTimestamp;
    private int lastCellCount;
    private int lastDrawCount;
    private int lastFrameDrawCount;
    private int maxDrawCountSinceLog;
    private int drawCapHitsSinceLog;
    private bool markerWritten;
    private bool markerCleared;
    private long firstDrawTimestamp;

    public int ActorCount => actors.Count;
    public int DrawnCellCount { get; private set; }
    public int Cells => lastCellCount;
    public int DrawnParts => lastFrameDrawCount;
    public int PeakDraws => maxDrawCountSinceLog;
    public int CapHits => drawCapHitsSinceLog;
    public ulong AllocatedBytes => allocatedBytes;
    private bool Enabled => !disabledByEnvironment;

    private readonly VkSampleCountFlags sceneSamples;

    // Bumped whenever drawn voxel geometry changes (cell meshes, cell visibility, actors): the cached static
    // shadow layers re-render.
    public long StaticRevision { get; private set; }

    private void BumpRevision() => StaticRevision++;

    public VoxelPass(GpuContext context, TextureCache textures, VkSampleCountFlags samples)
    {
        this.context = context;
        this.textures = textures;
        sceneSamples = samples;
        arena = new VoxelArena(context);
        materialBuffer = GpuBuffer.Create(context, (ulong)(materialData.Length * sizeof(VoxelMaterialGpu)),
            VkBufferUsageFlags.StorageBuffer, hostVisible: true, deviceLocalPreferred: true);
        // Crash-loop guard: a marker is written when voxel drawing starts and removed after 30 s of
        // stable rendering. If it is still present on the next launch, the previous session died
        // while drawing voxels, so start this session with voxels off instead of risking another
        // GPU reset. Re-enable them in Graphics > Vulkan Renderer when ready to test again.
        try
        {
            if (File.Exists(UnstableMarker))
            {
                File.Delete(UnstableMarker);
                RenderLog.Warning("Previous voxel session ended unexpectedly; the crash marker was " +
                                  "cleared. Voxels remain enabled as required.");
            }
        }
        catch (Exception e)
        {
            RenderLog.Warning($"Could not check voxel crash marker: {e.Message}");
        }

        pipeline = new GraphicsPipelineBuilder
        {
            Code = context.Device.RayTracing ? ShaderBytecode.VoxelRt.Code.ToArray() : ShaderBytecode.Voxel.Code.ToArray(),
            VertexEntry = ShaderBytecode.Voxel.VertexMain,
            FragmentEntry = ShaderBytecode.Voxel.FragmentScene,
            ColorFormats = SceneTargets.MainColorFormats,
            BlendStates = [GraphicsPipelineBuilder.Opaque, GraphicsPipelineBuilder.Opaque, GraphicsPipelineBuilder.Opaque,
                SceneTargets.NoColorWrite],
            DepthFormat = SceneTargets.DepthFormat,
            VertexBindings = VertexBindings,
            VertexAttributes = VertexAttributes,
            Samples = samples,
            DepthTest = true,
            DepthWrite = true,
            CullMode = VkCullModeFlags.Back,
            FrontFace = VkFrontFace.Clockwise,
        }.Build(context, "voxel");

        probePipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Voxel.Code.ToArray(),
            VertexEntry = ShaderBytecode.Voxel.VertexMain,
            FragmentEntry = ShaderBytecode.Voxel.FragmentScene,
            ColorFormats = [SceneTargets.ColorFormat, SceneTargets.GBufferFormat, SceneTargets.GBufferFormat],
            DepthFormat = SceneTargets.DepthFormat,
            VertexBindings = VertexBindings,
            VertexAttributes = VertexAttributes,
            Samples = VkSampleCountFlags.Count1,
            DepthTest = true,
            DepthWrite = true,
            CullMode = VkCullModeFlags.Back,
            FrontFace = VkFrontFace.Clockwise,
        }.Build(context, "voxel-probe");

        // Depth-only top-down sky-occlusion map. The orthographic map has no Y flip, so the winding is
        // mirrored relative to the scene; draw both faces (roof undersides count as occluders too).
        occlusionPipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Voxel.Code.ToArray(),
            VertexEntry = ShaderBytecode.Voxel.VertexMain,
            FragmentEntry = null,
            DepthFormat = VkFormat.D32Sfloat,
            VertexBindings = VertexBindings,
            VertexAttributes = VertexAttributes,
            Samples = VkSampleCountFlags.Count1,
            DepthTest = true,
            DepthWrite = true,
            CullMode = VkCullModeFlags.None,
        }.Build(context, "voxel-sky-occlusion");
    }

    private void AddBytes(ulong bytes) => allocatedBytes += bytes;
    private void RemoveBytes(ulong bytes) =>
        allocatedBytes = bytes >= allocatedBytes ? 0 : allocatedBytes - bytes;

    private void ReportInvalidCell(uint maxIndex, int vertexCount)
    {
        if (loggedInvalidCell)
            return;
        loggedInvalidCell = true;
        RenderLog.Warning($"Voxel cell rejected: index {maxIndex} >= vertex count {vertexCount}");
    }

    private void ReportInvalidBuffer()
    {
        if (loggedInvalidBuffer)
            return;
        loggedInvalidBuffer = true;
        RenderLog.Warning("Voxel draw skipped: a cell has a null vertex/index buffer address");
    }

    private void ReportOversizedCell(int vertexCount, int indexCount)
    {
        if (loggedOversizedCell)
            return;
        loggedOversizedCell = true;
        RenderLog.Warning($"Voxel cell rejected as oversized: {vertexCount} vertices, {indexCount} indices");
    }

    private void ReportBudgetExceeded(ulong projected)
    {
        if (loggedBudget)
            return;
        loggedBudget = true;
        RenderLog.Warning($"Voxel GPU budget reached: {projected / (1024 * 1024)} MB of " +
                          $"{VoxelByteBudget / (1024 * 1024)} MB; further cell uploads are skipped");
    }

    public void SetMaterials(MyRenderVoxelMaterialData[] materials)
    {
        if (materials == null)
            return;
        cachedMaterials = materials;
        if (!loggedMaterials)
        {
            loggedMaterials = true;
            RenderLog.Info($"Voxel materials: {materials.Length}");
        }
        RefreshMaterials(force: true);
    }

    private void RefreshMaterials(bool force)
    {
        if (cachedMaterials == null)
            return;
        if (!force && materialGeneration == textures.ReadyGeneration)
            return;
        materialGeneration = textures.ReadyGeneration;

        var white = (uint)BindlessDescriptors.TextureSlot.White;
        for (var i = 0; i < materialData.Length; i++)
        {
            materialData[i] = default;
            fixed (uint* slots = materialData[i].Slots)
            {
                for (var k = 0; k < 18; k++)
                    slots[k] = white;
            }
            materialData[i].ColorFar3 = FallbackColor(i);
            materialData[i].Tiling.DistanceAndScale = new Vector4(2f, 4f, 4f, 4f);
            materialData[i].Tiling.TilingScale = 1f / 24f;
        }

        var count = Math.Min(cachedMaterials.Length, materialData.Length);
        for (var i = 0; i < count; i++)
        {
            var material = cachedMaterials[i];
            ref var gpu = ref materialData[i];
            var flags = 0u;
            fixed (uint* slots = gpu.Slots)
            {
                // A missing far set falls back to the nearer one (stock CreateStringArray keeps the
                // previous path for empty entries).
                for (var set = 0; set < 3; set++)
                {
                    var hasSet = material.TextureSets != null && set < material.TextureSets.Length &&
                                 !string.IsNullOrWhiteSpace(material.TextureSets[set].ColorMetalXZnY);
                    var o = set * 6;
                    if (!hasSet)
                    {
                        if (set > 0)
                        {
                            for (var k = 0; k < 6; k++)
                                slots[o + k] = slots[o - 6 + k];
                        }
                        continue;
                    }

                    var textureSet = material.TextureSets[set];
                    slots[o + 0] = TextureSlot(textureSet.ColorMetalXZnY, TextureCache.TextureKind.ColorMetal, white);
                    slots[o + 1] = TextureSlot(textureSet.ColorMetalY, TextureCache.TextureKind.ColorMetal, slots[o + 0]);
                    slots[o + 2] = TextureSlot(textureSet.NormalGlossXZnY, TextureCache.TextureKind.NormalGloss, white);
                    slots[o + 3] = TextureSlot(textureSet.NormalGlossY, TextureCache.TextureKind.NormalGloss, slots[o + 2]);
                    slots[o + 4] = TextureSlot(textureSet.ExtXZnY, TextureCache.TextureKind.Extensions, white);
                    slots[o + 5] = TextureSlot(textureSet.ExtY, TextureCache.TextureKind.Extensions, slots[o + 4]);
                    if (set == 0)
                    {
                        if (slots[0] != white) flags |= 1u;
                        if (slots[2] != white) flags |= 2u;
                        if (slots[4] != white) flags |= 4u;
                    }
                }
            }

            // Stock high quality uses StandardTiling; MyVoxelMaterials stores 1/TilingScale (the anti-tiling
            // random lookup scale), the texture scale itself is DistanceAndScale/Far*.
            var tiling = material.StandardTilingSetup;
            if (tiling.DistanceAndScale.X <= 0f)
                tiling = material.SimpleTilingSetup;
            if (tiling.DistanceAndScale.X <= 0f)
                tiling.DistanceAndScale = new Vector4(2f, 4f, 4f, 4f);
            tiling.TilingScale = 1f / (tiling.TilingScale > 0f ? tiling.TilingScale : 24f);
            gpu.Tiling = tiling;
            var far3 = new Vector3(material.Far3Color.X, material.Far3Color.Y, material.Far3Color.Z);
            gpu.ColorFar3 = far3.LengthSquared() > 0.0001f ? far3 : FallbackColor(i);
            gpu.Flags = flags;
        }

        fixed (VoxelMaterialGpu* source = materialData)
        {
            Buffer.MemoryCopy(source, materialBuffer.Mapped,
                materialData.Length * sizeof(VoxelMaterialGpu),
                materialData.Length * sizeof(VoxelMaterialGpu));
        }
        RefreshFoliageMaterials(ReadySlot);
    }

    private uint TextureSlot(string path, TextureCache.TextureKind kind, uint fallback)
    {
        if (string.IsNullOrWhiteSpace(path))
            return fallback;
        var normalized = path.Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        var entry = textures.Get(normalized, waitTillLoaded: false, kind);
        return entry is { Status: TextureCache.State.Ready }
            ? TextureCache.SlotOf(entry)
            : fallback;
    }

    public void Create(MyRenderMessageVoxelCreate message)
    {
        if (message.Clipmap == null)
        {
            RenderLog.Warning($"Voxel {message.Id} has no clipmap; skipping");
            return;
        }

        var actor = new VoxelActor(this, message);
        actors[message.Id] = actor;
        try
        {
            // The stock provider owns the temporary native vertex/index arrays. The clipmap fills
            // them and calls our cell's UpdateMesh, where they are copied to GPU buffers.
            var provider = CreateProcessorProvider();
            if (provider == null)
            {
                actors.Remove(message.Id);
                RenderLog.Error($"Voxel {message.Id}: stock render-data provider not found");
                return;
            }
            message.Clipmap.VoxelRenderDataProcessorProvider = provider;
            message.Clipmap.BindToActor(actor);
            actor.SetWorldMatrix(message.WorldMatrix);
            message.Clipmap.DoVisibilityUpdates = true;
        }
        catch (Exception e)
        {
            actors.Remove(message.Id);
            RenderLog.Error($"Failed to bind voxel clipmap {message.Id}", e);
        }
    }

    public void Update(CameraState camera)
    {
        RefreshMaterials(force: false);
        DrawnCellCount = 0;
        if (actors.Count == 0 || !camera.HasValue)
            return;

        var view = MatrixD.Invert(camera.ViewD);
        var frustum = new BoundingFrustumD(camera.WorldFrustumMatrix);
        foreach (var actor in actors.Values)
        {
            if (actor.Clipmap == null)
                continue;
            try
            {
                actor.Clipmap.DoVisibilityUpdates = true;
                actor.Clipmap.Update(ref view, frustum, camera.Far > 0 ? camera.Far : 15000f, true);
                if (actor.Visible)
                    MyRenderProxy.VisibleObjectsWrite.Add(actor.Id);
            }
            catch (Exception e)
            {
                RenderLog.Warning($"Voxel clipmap update failed for {actor.Id}: {e.Message}");
            }
        }
    }

    // Debug-camera helper: frame the nearest voxel/asteroid/planet instead of an MWM actor.
    public bool TryGetNearestActor(Vector3D position, out Vector3D center, out float radius)
    {
        center = Vector3D.Zero;
        radius = 1f;
        var best = double.MaxValue;
        foreach (var actor in actors.Values)
        {
            var candidate = actor.WorldMatrix.Translation;
            var distance = (candidate - position).LengthSquared();
            if (distance >= best)
                continue;
            best = distance;
            center = candidate;
            radius = Math.Max(actor.Size.X, Math.Max(actor.Size.Y, actor.Size.Z)) * 0.5f;
        }
        return best < double.MaxValue;
    }

    public void UpdateObject(MyRenderMessageUpdateRenderObject message)
    {
        if (actors.TryGetValue(message.ID, out var actor) && message.Data.HasWorldMatrix)
            actor.SetWorldMatrix(message.Data.WorldMatrix);
    }

    public void SetVisible(uint id, bool visible)
    {
        if (actors.TryGetValue(id, out var actor) && actor.Visible != visible)
        {
            actor.Visible = visible;
            BumpDrawRevision();
        }
    }

    public void InvalidateRange(uint id, Vector3I min, Vector3I max)
    {
        if (actors.TryGetValue(id, out var actor))
            actor.Clipmap?.InvalidateRange(min, max);
    }

    public void Remove(uint id)
    {
        if (!actors.Remove(id, out var actor))
            return;
        actor.Dispose();
    }

    public void Record(VkCommandBuffer commands, SceneTargets targets, CameraState camera,
        ulong frameConstants)
    {
        // GPU-driven path (VoxelGpuDraws) when RecordMainCull ran this frame.
        if (RecordGpuDraws(commands, targets.Extent, frameConstants))
            return;
        // Planets can be placed tens of kilometres away; the clipmap bounds the loaded cells, so
        // culling the whole planet by an absolute draw distance hides newly spawned planets.
        RecordInternal(commands, targets.Extent, camera, pipeline, frameConstants, float.PositiveInfinity);
    }

    // Depth-only voxels into the sky-occlusion map (inside SkyOcclusionMap.Begin/End).
    public void RecordSkyOcclusion(VkCommandBuffer commands, SkyOcclusionMap map, ulong frameConstants)
    {
        var radius = MathF.Sqrt(2f * SkyOcclusionMap.HalfExtent * SkyOcclusionMap.HalfExtent +
                                SkyOcclusionMap.Height * SkyOcclusionMap.Height);
        RecordInternal(commands, map.Extent, map.Camera, occlusionPipeline, frameConstants, radius, countStats: false);
    }

    // Depth-only voxels into one sun shadow cascade (inside its rendering pass). The light view-projection is
    // camera-relative and orthographic; cells outside its box are culled by the same frustum test.
    public void RecordShadowCascade(VkCommandBuffer commands, Matrix lightViewProjection, Vector3D cameraPosition,
        ulong frameConstants, uint size = ShadowMap.Size)
    {
        if (noVoxelShadows)
            return;
        var lightCamera = CameraState.CreateOrthographic(Matrix.Identity, lightViewProjection, cameraPosition);
        RecordInternal(commands, new VkExtent2D(size, size), lightCamera, occlusionPipeline,
            frameConstants, float.PositiveInfinity, countStats: false);
    }

    private static readonly bool noVoxelShadows = Environment.GetEnvironmentVariable("VULKAN_NO_VOXEL_SHADOWS") == "1";

    public void RecordProbe(VkCommandBuffer commands, SceneTargets targets, CameraState probeCamera,
        ulong frameConstants)
    {
        if (!probeVoxels)
            return;
        // Keep the probe to the nearby ground/asteroid colour. Planets are huge and drawing every
        // clipmap cell into six cube faces was the main cause of the loading GPU stall.
        RecordInternal(commands, targets.Extent, probeCamera, probePipeline, frameConstants, 3000f);
    }

    private void RecordInternal(VkCommandBuffer commands, VkExtent2D extent, CameraState camera,
        VkPipeline boundPipeline, ulong frameConstants, float maxDistance, bool countStats = true)
    {
        if (actors.Count == 0 || !Enabled || drawDisabledByEnvironment)
            return;

        if (!markerWritten)
        {
            markerWritten = true;
            firstDrawTimestamp = Environment.TickCount64;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(UnstableMarker)!);
                File.WriteAllText(UnstableMarker, DateTime.UtcNow.ToString("O"));
            }
            catch (Exception e)
            {
                RenderLog.Warning($"Could not write voxel crash marker: {e.Message}");
            }
        }
        else if (!markerCleared && Environment.TickCount64 - firstDrawTimestamp > 30000)
        {
            markerCleared = true;
            try { File.Delete(UnstableMarker); }
            catch (Exception e) { RenderLog.Warning($"Could not clear voxel marker: {e.Message}"); }
        }

        var api = context.Device.Api;
        var viewport = new VkViewport(0, 0, extent.width, extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, boundPipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);

        if (countStats)
        {
            lastCellCount = 0;
            foreach (var actor in actors.Values)
                lastCellCount += actor.Cells.Count;
        }

        var cameraPosition = camera.Position;
        // The scene uses the game's infinite reverse-Z projection, which has no finite far plane;
        // BoundingFrustum's sixth plane is degenerate and drops cells at the screen edges as the
        // camera turns. Use the five-plane stock frustum (same as the opaque path).
        var frustum = new Frustum(camera.CullingViewProjection);
        var maxDistanceSq = maxDistance * maxDistance;
        var drawCount = 0;
        VoxelArena.Block boundBlock = null;
        if (countStats)
            lastFrameDrawCount = 0;
        foreach (var actor in actors.Values)
        {
            if (!actor.Visible)
                continue;
            var actorMatrix = actor.WorldMatrix;
            foreach (var cell in actor.Cells)
            {
                if (!cell.Visible || cell.Parts.Count == 0)
                    continue;
                var lodScale = 1 << cell.Lod;

                var boundsValid = cell.Bounds.Min.X <= cell.Bounds.Max.X &&
                                  cell.Bounds.Min.Y <= cell.Bounds.Max.Y &&
                                  cell.Bounds.Min.Z <= cell.Bounds.Max.Z;
                if (boundsValid)
                {
                    // Cached absolute bounds (2026-12-17): building the cell matrix and transforming the box for every
                    // cell on every call cost ~0.5 ms CPU per shadow/spot view (731 cells); now only cells that pass.
                    if (cell.WorldBoundsVersion != actor.MatrixVersion)
                    {
                        cell.WorldBounds = new BoundingBoxD(cell.Bounds.Min, cell.Bounds.Max)
                            .TransformFast(CellWorld(actorMatrix, cell.Offset, lodScale));
                        cell.WorldBoundsVersion = actor.MatrixVersion;
                    }
                    // Camera-relative; test the box's closest point to the camera rather than its center/min corner,
                    // which culls long far cells that still reach into range (terrain pops at the clip boundary).
                    var worldBounds = new BoundingBox((Vector3)(cell.WorldBounds.Min - cameraPosition),
                        (Vector3)(cell.WorldBounds.Max - cameraPosition));
                    var closest = Vector3.Clamp(Vector3.Zero, worldBounds.Min, worldBounds.Max);
                    if (closest.LengthSquared() > maxDistanceSq)
                        continue;
                    if (!frustum.Intersects(worldBounds))
                        continue;
                }

                var cellWorld = CellWorld(actorMatrix, cell.Offset, lodScale);
                cellWorld.Translation -= cameraPosition;
                if (!countStats)
                    ShadowCellsPassed++;

                var first = cell.Parts[0];
                if (!first.Geometry.IsValid)
                {
                    ReportInvalidBuffer();
                    continue;
                }
                var world = Matrix.Transpose((Matrix)cellWorld);
                var block = first.Geometry.Block;
                if (block != boundBlock)
                {
                    boundBlock = block;
                    var vertexBuffer = block.Vertices.Handle;
                    ulong vertexOffset = 0;
                    api.vkCmdBindVertexBuffers(commands, 0, 1, &vertexBuffer, &vertexOffset);
                    api.vkCmdBindIndexBuffer(commands, block.Indices.Handle, 0, VkIndexType.Uint32);
                }
                if (boundPipeline == occlusionPipeline)
                {
                    // Depth only (no fragment stage; positions do not depend on the part): one push per cell and one
                    // draw per merged index run (all parts of a cell share its geometry allocation).
                    var depthPush = new PushConstants
                    {
                        Frame = frameConstants,
                        Materials = materialBuffer.DeviceAddress,
                        World0 = new Vector4(world.M11, world.M12, world.M13, world.M14),
                        World1 = new Vector4(world.M21, world.M22, world.M23, world.M24),
                        World2 = new Vector4(world.M31, world.M32, world.M33, world.M34),
                        World3 = new Vector4(world.M41, world.M42, world.M43, world.M44),
                        MultiMaterial = 0u,
                        VoxelOffset = new Vector3((float)cell.Offset.X, (float)cell.Offset.Y, (float)cell.Offset.Z),
                        VoxelScale = (float)lodScale,
                    };
                    api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout,
                        VkShaderStageFlags.All, 0, (uint)sizeof(PushConstants), &depthPush);
                    foreach (var (runStart, runCount) in cell.DepthRuns)
                    {
                        api.vkCmdDrawIndexed(commands, runCount, 1, first.Geometry.IndexBase + runStart,
                            (int)first.Geometry.VertexBase, 0);
                        if (countStats)
                            DrawnCellCount++;
                        else
                            ShadowDraws++;
                        if (++drawCount >= MaxDrawsPerFrame)
                        {
                            drawCapHitsSinceLog++;
                            maxDrawCountSinceLog = Math.Max(maxDrawCountSinceLog, drawCount);
                            lastFrameDrawCount = drawCount;
                            RenderLog.Warning($"Voxel draw cap hit: {drawCount} draws; remaining cells skipped");
                            LogStats(drawCount);
                            return;
                        }
                    }
                    continue;
                }
                foreach (var part in cell.Parts)
                {
                    if (part.IndexCount == 0)
                        continue;
                    var push = new PushConstants
                    {
                        Frame = frameConstants,
                        Materials = materialBuffer.DeviceAddress,
                        World0 = new Vector4(world.M11, world.M12, world.M13, world.M14),
                        World1 = new Vector4(world.M21, world.M22, world.M23, world.M24),
                        World2 = new Vector4(world.M31, world.M32, world.M33, world.M34),
                        World3 = new Vector4(world.M41, world.M42, world.M43, world.M44),
                        MultiMaterial = part.MultiMaterial ? 1u : 0u,
                        VoxelOffset = new Vector3((float)cell.Offset.X, (float)cell.Offset.Y,
                            (float)cell.Offset.Z),
                        VoxelScale = (float)lodScale,
                    };
                    api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout,
                        VkShaderStageFlags.All, 0, (uint)sizeof(PushConstants), &push);
                    api.vkCmdDrawIndexed(commands, part.IndexCount, 1, part.Geometry.IndexBase + part.StartIndex,
                        (int)part.Geometry.VertexBase, 0);
                    if (countStats)
                        DrawnCellCount++;
                    else
                        ShadowDraws++;
                    if (++drawCount >= MaxDrawsPerFrame)
                    {
                        drawCapHitsSinceLog++;
                        maxDrawCountSinceLog = Math.Max(maxDrawCountSinceLog, drawCount);
                        lastFrameDrawCount = drawCount;
                        RenderLog.Warning($"Voxel draw cap hit: {drawCount} draws; remaining cells skipped");
                        LogStats(drawCount);
                        return;
                    }
                }
            }
        }
        if (!countStats)
            return;
        lastFrameDrawCount = drawCount;
        maxDrawCountSinceLog = Math.Max(maxDrawCountSinceLog, drawCount);
        LogStats(drawCount);
    }

    // Diagnostics (VULKAN_SHADOW_STATS): cells passing the cull / draws recorded by the shadow-type views.
    public long ShadowCellsPassed, ShadowDraws;

    // Absolute cell matrix: the actor matrix moved to the cell offset, basis scaled by the cell's LOD (the mesher emits
    // coordinates in Lod0 voxels).
    private static MatrixD CellWorld(in MatrixD actorMatrix, Vector3D offset, int lodScale)
    {
        var cellWorld = actorMatrix;
        cellWorld.Translation = actorMatrix.Translation + Vector3D.TransformNormal(offset, actorMatrix);
        cellWorld.M11 *= lodScale; cellWorld.M12 *= lodScale; cellWorld.M13 *= lodScale;
        cellWorld.M21 *= lodScale; cellWorld.M22 *= lodScale; cellWorld.M23 *= lodScale;
        cellWorld.M31 *= lodScale; cellWorld.M32 *= lodScale; cellWorld.M33 *= lodScale;
        return cellWorld;
    }

    private void LogStats(int drawCount)
    {
        var now = Environment.TickCount64;
        if (now - lastStatsTimestamp < 5000)
            return;
        lastStatsTimestamp = now;
        lastDrawCount = drawCount;
        var peak = Math.Max(maxDrawCountSinceLog, drawCount);
        var overLegacy = peak > LegacyDrawCap
            ? $" (peak {peak} exceeds the old {LegacyDrawCap} draw cap)"
            : "";
        var capHits = drawCapHitsSinceLog > 0 ? $", {drawCapHitsSinceLog} cap-hit frame(s)" : "";
        RenderLog.Info($"Voxels: {actors.Count} actors, {lastCellCount} cells, {lastDrawCount} draws" +
                       $"{overLegacy}{capHits}, {allocatedBytes / (1024 * 1024)} MB GPU buffers");
        maxDrawCountSinceLog = 0;
        drawCapHitsSinceLog = 0;
    }

    private static IMyVoxelRenderDataProcessorProvider CreateProcessorProvider()
    {
        // VRage.Render11 is not publicized for plugin compilation. The type is internal only for
        // assembly-boundary reasons; its constructor and the interface are safe to use at runtime.
        var type = Type.GetType(
            "VRageRender.MyMeshes+MyVoxelRenderDataProcessorProvider, VRage.Render11");
        if (type == null)
            return null;
        try
        {
            return Activator.CreateInstance(type) as IMyVoxelRenderDataProcessorProvider;
        }
        catch (Exception e)
        {
            RenderLog.Error("Could not create the stock voxel render-data provider", e);
            return null;
        }
    }

    private static Vector3 FallbackColor(int index)
    {
        // Neutral rock/regolith for materials whose Far3Color is not populated (common for
        // asteroids). Snow/grass/planet materials carry their own Far3Color and are not replaced.
        var variation = ((index * 37) & 15) / 15f;
        var shade = 0.20f + variation * 0.06f;
        return new Vector3(shade, shade * 0.96f, shade * 0.88f);
    }

    public void Dispose()
    {
        DisposeFoliage();
        DisposeGpuDraws();
        foreach (var actor in actors.Values)
            actor.Dispose();
        actors.Clear();
        arena.Dispose();
        var api = context.Device.Api;
        var main = pipeline;
        var probe = probePipeline;
        context.Release(() => api.vkDestroyPipeline(main, null));
        context.Release(() => api.vkDestroyPipeline(probe, null));
        var occlusion = occlusionPipeline;
        context.Release(() => api.vkDestroyPipeline(occlusion, null));
    }
}
