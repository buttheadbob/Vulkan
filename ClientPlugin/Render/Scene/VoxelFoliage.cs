using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Textures;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRage;
using VRageMath;
using VRageRender;
using VRageRender.Voxels;

namespace ClientPlugin.Render.Scene;

// Voxel grass (stock MyFoliageComponent/MyFoliageGeneratingPass/MyFoliageRenderingPass), GPU-driven:
// - a cell gets grass when it is visible, LOD <= 4, within 1.2x the grass draw distance and has foliage
//   materials (stock MyFoliageManager.UpdateFoliage + generating-pass distance test); rocks/pebbles are not
//   implemented yet;
// - generation is one compute dispatch per cell (Scene/FoliageGenerate.slang) into a device-local point buffer
//   sized with the stock estimate; the shader's append counter is the instance count of the cell's indirect draw,
//   so the CPU never reads anything back;
// - drawing is one vkCmdDrawIndirect per cell (Scene/Foliage.slang), cells beyond the cached distance release
//   their buffers like stock.
internal sealed unsafe partial class VoxelPass
{
    internal sealed class FoliageStream
    {
        public GpuBuffer Points;
        public GpuBuffer Args;
        public uint Capacity;
        public ulong Bytes;
        // Quantization box (cell-local metres, uniform scale) and the stock distance band the stream was thinned
        // for: when the camera comes closer than that band the cell is regenerated with more blades.
        public Vector3 QuantMin;
        public float QuantScale = 1f;
        public int ThinPart;
    }

    // Must match FoliageMaterial in Shaders/Common/Foliage.slang (96 bytes).
    [StructLayout(LayoutKind.Sequential)]
    private struct FoliageMaterialGpu
    {
        public Vector2 Scale;
        public float ScaleVariation;
        public uint TextureCount;
        public uint Type;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
        public fixed uint ColorSlots[8];
        public fixed uint NormalSlots[8];
    }

    // Must match FoliagePart in Shaders/Common/Foliage.slang (32 bytes).
    [StructLayout(LayoutKind.Sequential)]
    private struct FoliageGenPart
    {
        public uint StartIndex;
        public uint IndexCount;
        public uint Materials;
        public uint MultiMaterial;
        public Vector3 Density;
        public uint Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FoliageGeneratePush
    {
        public ulong Vertices;
        public ulong Indices;
        public ulong Parts;
        public ulong Points;
        public ulong Args;
        public uint PartCount;
        public uint Capacity;
        public uint TriangleCount;
        public float LodScale;
        public Vector3 QuantMin;
        public float QuantInvScale;
        public int ThinPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FoliageRenderPush
    {
        public ulong Frame;
        public ulong Points;
        public ulong Materials;
        public Vector4 World0;
        public Vector4 World1;
        public Vector4 World2;
        public Vector4 WindTime;
        public Vector4 ClippingScaling;
        public float FoliageMultiplier;
        public uint Capacity;
        public float Fade;
        public float QuantScale;
        public uint Enhanced;
    }

    private const int FoliageLodLimit = 4;           // stock MyFoliageManager.GRASS_LOD_LIMIT
    private const float FoliageCachedFactor = 1.2f;  // stock MyFoliageManager.CACHED_DISTANCE
    private const uint MaxPointsPerCell = 1u << 20;
    // Point-buffer budget: VRAM / 16, 128 MB .. 1 GB (24 GB card: 1 GB, 8 GB: 512 MB, 4 GB: 256 MB). Long grass
    // distances (the game allows 5 km) need far more than this; cells are generated nearest first and a nearer
    // cell evicts the farthest streams, so the budget only ever trims the far end.
    private ulong FoliageByteBudget => foliageBudget ??= Math.Clamp(context.Memory.DeviceLocalTotalBytes / 16,
        128ul << 20, 1ul << 30);
    private ulong? foliageBudget;
    private const int MaxFoliageGenerationsPerFrame = 12;
    private const float FoliageFadeSeconds = 0.6f; // voxel LOD switches cross-fade the cells' grass
    private const uint FoliagePointSize = 12;
    // Generation thins for this fraction of the cell's nearest distance, so walking towards a cell does not
    // regenerate it at every band.
    private const float FoliageThinMargin = 0.75f;
    private const uint FoliageArgsSize = 20;

    private readonly FoliageMaterialGpu[] foliageMaterials = new FoliageMaterialGpu[256];
    private readonly float[] foliageDensity = new float[256];   // 0 = no grass for this material
    private GpuBuffer foliageMaterialBuffer;
    private VkPipeline foliageGeneratePipeline;
    private VkPipeline foliagePipeline;
    private bool foliageFailed;
    private ulong foliageBytes;
    private readonly List<(VoxelCell Cell, Matrix World, float LodScale)> foliageDraws = new();
    private long lastFoliageFrame;
    // Grass of re-meshed or removed cells, drawn while it fades out (the replacing LOD fades in meanwhile).
    private readonly List<(FoliageStream Stream, MatrixD World, float LodScale, float Fade)> retiredFoliage = new();
    private readonly List<(FoliageStream Stream, Matrix World, float LodScale, float Fade)> retiredDraws = new();
    private readonly List<(VoxelCell Cell, BoundingBox LocalBounds, float LodScale, float DistanceSq)> foliageCandidates = new();
    private readonly List<(VoxelCell Cell, float DistanceSq)> foliageResident = new(); // farthest first after sort
    private long lastFoliageBudgetLog;
    private static readonly bool noFoliage = Environment.GetEnvironmentVariable("VULKAN_NO_FOLIAGE") == "1";
    private readonly long foliageStart = Stopwatch.GetTimestamp();

    // Stock settings for this frame (VulkanRender sets them from the game's render settings).
    public float GrassDrawDistance { get; set; }
    public float GrassDensityFactor { get; set; } = 1f;
    public Vector3 WindVector { get; set; }
    public int FoliageCells { get; private set; }
    public long FoliageMemory => (long)foliageBytes;

    private void RefreshFoliageMaterials(TextureSlotResolver resolve)
    {
        var previousDensity = (float[])foliageDensity.Clone();
        Array.Clear(foliageMaterials);
        Array.Clear(foliageDensity);
        if (cachedMaterials == null)
            return;

        var count = Math.Min(cachedMaterials.Length, foliageMaterials.Length);
        for (var i = 0; i < count; i++)
        {
            var foliage = cachedMaterials[i].Foliage;
            if (!foliage.HasValue || foliage.Value.Entries is not { Length: > 0 } entries)
                continue;
            // Rocks (MyFoliageType.Rock, LOD0 pebbles) are not implemented yet.
            if (foliage.Value.Type != MyFoliageType.Grass)
                continue;

            ref var gpu = ref foliageMaterials[i];
            var textures = 0u;
            fixed (uint* colors = gpu.ColorSlots)
            fixed (uint* normals = gpu.NormalSlots)
            {
                for (var e = 0; e < entries.Length && textures < 8; e++)
                {
                    var color = resolve(entries[e].ColorAlphaTexture, TextureCache.TextureKind.ColorMetal);
                    var normal = resolve(entries[e].NormalGlossTexture, TextureCache.TextureKind.NormalGloss);
                    if (color == 0)
                        continue;
                    colors[textures] = color;
                    normals[textures] = normal != 0 ? normal : (uint)BindlessDescriptors.TextureSlot.White;
                    textures++;
                }
            }

            // Stock MaterialFoliageData: the first entry's size/variation, TexturesNum = entry count.
            gpu.Scale = entries[0].Size;
            gpu.ScaleVariation = entries[0].SizeVariation;
            gpu.TextureCount = textures;
            gpu.Type = (uint)foliage.Value.Type;
            if (textures > 0)
                foliageDensity[i] = foliage.Value.Density;
        }

        if (foliageMaterialBuffer == null)
        {
            foliageMaterialBuffer = GpuBuffer.Create(context,
                (ulong)(foliageMaterials.Length * sizeof(FoliageMaterialGpu)), VkBufferUsageFlags.StorageBuffer,
                hostVisible: true, deviceLocalPreferred: true);
            foliageMaterialBuffer.DebugName = "voxel foliage materials";
        }
        fixed (FoliageMaterialGpu* source = foliageMaterials)
        {
            Buffer.MemoryCopy(source, foliageMaterialBuffer.Mapped,
                foliageMaterials.Length * sizeof(FoliageMaterialGpu), foliageMaterials.Length * sizeof(FoliageMaterialGpu));
        }

        // Grass materials became ready (textures load asynchronously) or changed: regenerate, so cells that were
        // generated (or found empty) before keep up with the material table.
        if (!previousDensity.AsSpan().SequenceEqual(foliageDensity))
            ReleaseAllFoliage();
    }

    private delegate uint TextureSlotResolver(string path, TextureCache.TextureKind kind);

    // Returns 0 while the texture is not ready (the material table is rebuilt when textures arrive).
    private uint ReadySlot(string path, TextureCache.TextureKind kind)
    {
        var white = (uint)BindlessDescriptors.TextureSlot.White;
        var slot = TextureSlot(path, kind, white);
        return slot == white ? 0u : slot;
    }

    private void EnsureFoliagePipelines()
    {
        if (foliagePipeline != VkPipeline.Null || foliageFailed)
            return;
        try
        {
            foliageGeneratePipeline = BuildFoliageComputePipeline();
            foliagePipeline = new GraphicsPipelineBuilder
            {
                Code = ShaderBytecode.Foliage.Code.ToArray(),
                VertexEntry = ShaderBytecode.Foliage.VertexMain,
                FragmentEntry = ShaderBytecode.Foliage.FragmentMain,
                ColorFormats = SceneTargets.MainColorFormats,
                BlendStates = [GraphicsPipelineBuilder.Opaque, GraphicsPipelineBuilder.Opaque, GraphicsPipelineBuilder.Opaque,
                    SceneTargets.NoColorWrite],
                DepthFormat = SceneTargets.DepthFormat,
                Samples = sceneSamples,
                Topology = VkPrimitiveTopology.TriangleStrip,
                DepthTest = true,
                DepthWrite = true,
                CullMode = VkCullModeFlags.None,
            }.Build(context, "voxel-foliage");
        }
        catch (Exception e)
        {
            foliageFailed = true;
            RenderLog.Error("Voxel foliage pipelines could not be created; grass is disabled", e);
        }
    }

    private VkPipeline BuildFoliageComputePipeline()
    {
        var api = context.Device.Api;
        var module = ShaderModule.Create(context.Device, ShaderBytecode.FoliageGenerate.Code);
        try
        {
            using var names = new VkStringArray([ShaderBytecode.FoliageGenerate.GenerateMain]);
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
                .CheckResult("vkCreateComputePipelines (voxel foliage)");
            return result;
        }
        finally
        {
            api.vkDestroyShaderModule(module, null);
        }
    }

    // Called before the scene's dynamic rendering pass: releases far streams and generates new ones.
    public void RecordFoliageGeneration(VkCommandBuffer commands, CameraState camera)
    {
        foliageDraws.Clear();
        FoliageCells = 0;
        if (noFoliage || actors.Count == 0 || !Enabled || drawDisabledByEnvironment || GrassDrawDistance <= 0f)
        {
            ReleaseAllFoliage();
            return;
        }
        EnsureFoliagePipelines();
        if (foliagePipeline == VkPipeline.Null || foliageMaterialBuffer == null)
            return;

        var api = context.Device.Api;
        var drawDistanceSq = GrassDrawDistance * GrassDrawDistance;
        var cachedDistance = GrassDrawDistance * FoliageCachedFactor;
        var cachedDistanceSq = cachedDistance * cachedDistance;
        var frustum = new Frustum(camera.CullingViewProjection);
        var generated = 0;
        var now = Stopwatch.GetTimestamp();
        var frameSeconds = lastFoliageFrame == 0 ? 0f
            : Math.Min((float)((now - lastFoliageFrame) / (double)Stopwatch.Frequency), 0.25f);
        lastFoliageFrame = now;
        var fadeStep = frameSeconds / FoliageFadeSeconds;
        retiredDraws.Clear();
        for (var i = retiredFoliage.Count - 1; i >= 0; i--)
        {
            var (stream, retiredWorld, retiredLodScale, fade) = retiredFoliage[i];
            fade -= fadeStep;
            if (fade <= 0f)
            {
                FreeStream(stream);
                retiredFoliage.RemoveAt(i);
                continue;
            }
            retiredFoliage[i] = (stream, retiredWorld, retiredLodScale, fade);
            var relative = retiredWorld;
            relative.Translation -= camera.Position;
            retiredDraws.Add((stream, (Matrix)relative, retiredLodScale, fade));
        }
        foliageCandidates.Clear();
        foliageResident.Clear();

        foreach (var actor in actors.Values)
        {
            foreach (var cell in actor.Cells)
            {
                if (cell.Lod > FoliageLodLimit || cell.Parts.Count == 0)
                {
                    ReleaseFoliage(cell);
                    continue;
                }

                var lodScale = (float)(1 << cell.Lod);
                var cellWorld = actor.WorldMatrix;
                cellWorld.Translation = actor.WorldMatrix.Translation +
                                        Vector3D.TransformNormal(cell.Offset, actor.WorldMatrix);
                cellWorld.Translation -= camera.Position;
                var boundsValid = cell.Bounds.Min.X <= cell.Bounds.Max.X;
                if (!boundsValid)
                    continue;
                var localBounds = new BoundingBox(cell.Bounds.Min * lodScale, cell.Bounds.Max * lodScale);
                var world = (Matrix)cellWorld;
                var worldBounds = localBounds.Transform(world);
                cell.FoliageWorld = cellWorld;
                cell.FoliageWorld.Translation += camera.Position;
                cell.FoliageLodScale = lodScale;
                var closest = Vector3.Clamp(Vector3.Zero, worldBounds.Min, worldBounds.Max);
                var distanceSq = closest.LengthSquared();
                if (distanceSq >= cachedDistanceSq || !actor.Visible)
                {
                    ReleaseFoliage(cell);
                    continue;
                }
                // Fade towards the cell's visibility: a hidden cell (replaced by another LOD) keeps drawing its
                // grass while it fades out, a newly shown one fades in once its grass is generated.
                var ready = cell.Foliage is { Capacity: > 0 };
                cell.FoliageFade = cell.Visible && ready
                    ? Math.Min(1f, cell.FoliageFade + fadeStep)
                    : Math.Max(0f, cell.FoliageFade - fadeStep);
                if (!cell.Visible)
                {
                    if (ready && cell.FoliageFade > 0f && distanceSq < drawDistanceSq && frustum.Intersects(worldBounds))
                        foliageDraws.Add((cell, world, lodScale));
                    continue;
                }

                if (cell.Foliage == null)
                {
                    // Generated below, nearest first; drawn from the next frame on.
                    foliageCandidates.Add((cell, localBounds, lodScale, distanceSq));
                    continue;
                }
                if (cell.Foliage.Bytes > 0)
                    foliageResident.Add((cell, distanceSq));
                // Closer than the band this stream was thinned for: regenerate with more blades (the old stream
                // keeps drawing until the new one replaces it in the same frame).
                if (cell.Foliage.ThinPart > 0 && ThinPart(MathF.Sqrt(distanceSq), lodScale) < cell.Foliage.ThinPart)
                    foliageCandidates.Add((cell, localBounds, lodScale, distanceSq));

                if (cell.Foliage.Capacity == 0 || cell.FoliageFade <= 0f || distanceSq >= drawDistanceSq ||
                    !frustum.Intersects(worldBounds))
                    continue;
                foliageDraws.Add((cell, world, lodScale));
            }
        }

        if (foliageCandidates.Count > 0)
        {
            foliageCandidates.Sort((a, b) => a.DistanceSq.CompareTo(b.DistanceSq));
            foliageResident.Sort((a, b) => b.DistanceSq.CompareTo(a.DistanceSq));
            // Cell meshes are uploaded by transfer commands earlier in the frame.
            MemoryBarrier(commands, VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.Transfer,
                VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.TransferWrite);
            foreach (var (cell, localBounds, lodScale, distanceSq) in foliageCandidates)
            {
                if (generated >= MaxFoliageGenerationsPerFrame)
                    break;
                var result = GenerateFoliage(commands, cell, localBounds, lodScale, distanceSq);
                if (result == FoliageResult.Generated)
                    generated++;
                else if (result == FoliageResult.OverBudget)
                    break; // every remaining candidate is farther
            }
        }

        if (generated > 0)
        {
            MemoryBarrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.DrawIndirect | VkPipelineStageFlags2.VertexShader,
                VkAccessFlags2.IndirectCommandRead | VkAccessFlags2.ShaderStorageRead);
        }
        FoliageCells = foliageDraws.Count;
    }

    private enum FoliageResult { Generated, Empty, OverBudget, NotReady }

    // Frees the farthest streams (farther than the requesting cell) until bytes fit into the budget.
    private bool ReserveFoliage(ulong bytes, float distanceSq)
    {
        var budget = FoliageByteBudget;
        while (foliageBytes + bytes > budget && foliageResident.Count > 0)
        {
            var (farthest, farthestDistanceSq) = foliageResident[0];
            if (farthestDistanceSq <= distanceSq)
                break;
            foliageResident.RemoveAt(0);
            ReleaseFoliage(farthest);
        }
        if (foliageBytes + bytes <= budget)
            return true;
        if (Stopwatch.GetTimestamp() - lastFoliageBudgetLog > Stopwatch.Frequency * 30)
        {
            lastFoliageBudgetLog = Stopwatch.GetTimestamp();
            RenderLog.Info($"Grass memory budget ({budget >> 20} MB) reached: grass is generated up to " +
                           $"{MathF.Sqrt(distanceSq):F0} m of the {GrassDrawDistance:F0} m grass distance");
        }
        return false;
    }

    private FoliageResult GenerateFoliage(VkCommandBuffer commands, VoxelCell cell, BoundingBox localBounds,
        float lodScale, float distanceSq)
    {
        // Stock MyFoliageComponent.FillStreams: blade estimate per part from the cell extent.
        var size = localBounds.Max - localBounds.Min;
        var extent = Math.Max(size.X, Math.Max(size.Y, size.Z)) * 1.5f;
        var areaEstimate = extent * extent * 1.3f;
        var totalIndices = Math.Max(1u, cell.IndexCount);
        var multiplier = 1f / lodScale * GrassDensityFactor; // stock FoliageMultiplier = 1 / 2^lod
        var parts = new List<FoliageGenPart>(cell.Parts.Count);
        var estimate = 0.0;
        foreach (var part in cell.Parts)
        {
            var triple = part.Materials;
            var count = triple.I2 != byte.MaxValue ? 3 : 2;
            var grass = IsGrass(triple.I0) + IsGrass(triple.I1) + IsGrass(triple.I2);
            // Stock skipGrass: a multi-material part only grows grass when all of its materials do.
            if (part.MultiMaterial && grass < count)
                continue;
            var density = new Vector3(Density(triple.I0), Density(triple.I1), Density(triple.I2)) * multiplier;
            if (density.X <= 0f && density.Y <= 0f && density.Z <= 0f)
                continue;
            var fraction = part.IndexCount / (float)totalIndices;
            estimate += (density.X + density.Y + density.Z) * areaEstimate * fraction;
            parts.Add(new FoliageGenPart
            {
                StartIndex = part.StartIndex,
                IndexCount = part.IndexCount,
                Materials = (uint)triple.I0 | ((uint)triple.I1 << 8) | ((uint)triple.I2 << 16),
                MultiMaterial = part.MultiMaterial ? 1u : 0u,
                Density = density,
            });
        }

        // Only blades that survive the stock distance thinning at the cell's nearest point are stored.
        var thinPart = ThinPart(MathF.Sqrt(distanceSq) * FoliageThinMargin, lodScale);
        var replacing = cell.Foliage;
        var capacity = (uint)Math.Min(estimate * KeptFraction(thinPart) * 1.1 + 64, MaxPointsPerCell);
        if (parts.Count == 0 || estimate <= 0.0)
        {
            // Nothing grows here; remember that so the cell is not re-examined every frame.
            if (replacing != null)
                ReleaseFoliage(cell);
            cell.Foliage = new FoliageStream();
            foliageStreams++;
            return FoliageResult.Empty;
        }

        var first = cell.Parts[0];
        if (!first.Geometry.IsValid)
            return FoliageResult.NotReady;

        var bytes = (ulong)capacity * FoliagePointSize;
        var replacedBytes = replacing?.Bytes ?? 0;
        if (bytes > replacedBytes && !ReserveFoliage(bytes - replacedBytes, distanceSq))
            return FoliageResult.OverBudget;
        if (replacing != null)
        {
            // Regeneration for a closer band: the new stream replaces the old one in this frame (its blades are a
            // superset at the same positions), so there is no visible switch.
            cell.Foliage = null;
            FreeStream(replacing);
        }

        var quantScale = Math.Max(Math.Max(size.X, size.Y), Math.Max(size.Z, 1e-3f));

        var stream = new FoliageStream
        {
            Points = GpuBuffer.Create(context, bytes, VkBufferUsageFlags.StorageBuffer, hostVisible: false),
            Args = GpuBuffer.Create(context, 32, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.IndirectBuffer |
                                                 VkBufferUsageFlags.TransferDst, hostVisible: false),
            Capacity = capacity,
            Bytes = bytes,
            QuantMin = localBounds.Min,
            QuantScale = quantScale,
            ThinPart = thinPart,
        };
        stream.Points.DebugName = "voxel foliage points";
        cell.Foliage = stream;
        foliageStreams++;
        foliageBytes += bytes;

        var api = context.Device.Api;
        var args = stackalloc uint[8];
        args[0] = 4; // vertexCount: one strip quad per blade
        for (var i = 1; i < 8; i++)
            args[i] = 0;
        api.vkCmdUpdateBuffer(commands, stream.Args.Handle, 0, 32, args);
        MemoryBarrier(commands, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferWrite,
            VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);

        var partAllocation = context.Transient.Allocate<FoliageGenPart>(parts.Count);
        CollectionsMarshal.AsSpan(parts).CopyTo(partAllocation.AsSpan<FoliageGenPart>(parts.Count));
        var push = new FoliageGeneratePush
        {
            Vertices = first.Geometry.VertexAddress,
            Indices = first.Geometry.IndexAddress,
            Parts = partAllocation.Address,
            Points = stream.Points.DeviceAddress,
            Args = stream.Args.DeviceAddress,
            PartCount = (uint)parts.Count,
            Capacity = capacity,
            TriangleCount = cell.IndexCount / 3,
            LodScale = lodScale,
            QuantMin = localBounds.Min,
            QuantInvScale = 1f / quantScale,
            ThinPart = thinPart,
        };
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, foliageGeneratePipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Compute);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(FoliageGeneratePush), &push);
        api.vkCmdDispatch(commands, (push.TriangleCount + 63) / 64, 1, 1);
        return FoliageResult.Generated;
    }

    // Stock GrassFoliage.hlsli distance band of a blade at this distance (16 bands per scaling distance, scaled by
    // the cell LOD's FoliageMultiplier); matches Scene/Foliage.slang.
    private static int ThinPart(float distance, float lodScale)
    {
        var scalingDistance = MyRenderSettings.Default.GrassGeometryScalingFarDistance * 0.4f;
        if (scalingDistance <= 0f)
            return 0;
        return (int)Math.Min(distance / scalingDistance / lodScale * 16f, 15f);
    }

    // Fraction of blades getSkip keeps at a band (blade seeds are uniform 0..255).
    private static double KeptFraction(int part) => part switch
    {
        <= 0 => 1.0,
        <= 2 => 0.75,
        3 => 0.5,
        4 => 0.25,
        <= 6 => 0.125,
        <= 8 => 0.0625,
        _ => 1.0 / 32.0,
    };

    private int IsGrass(byte material) => material != byte.MaxValue && foliageDensity[material] > 0f ? 1 : 0;

    private float Density(byte material) => material == byte.MaxValue ? 0f : foliageDensity[material];

    // Inside the scene's dynamic rendering pass, after the voxels.
    public void RecordFoliage(VkCommandBuffer commands, VkExtent2D extent, ulong frameConstants)
    {
        if ((foliageDraws.Count == 0 && retiredDraws.Count == 0) || foliagePipeline == VkPipeline.Null ||
            frameConstants == 0)
            return;
        var api = context.Device.Api;
        var viewport = new VkViewport(0, 0, extent.width, extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, foliagePipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);

        var settings = MyRenderSettings.Default;
        var time = (float)((Stopwatch.GetTimestamp() - foliageStart) / (double)Stopwatch.Frequency);
        // Stock MyCommon frame constants: Foliage.ClippingScaling and WindVector.
        var clipping = new Vector4(GrassDrawDistance, settings.GrassGeometryScalingNearDistance * 0.4f,
            settings.GrassGeometryScalingFarDistance * 0.4f, settings.GrassGeometryDistanceScalingFactor);
        foreach (var (cell, world, lodScale) in foliageDraws)
        {
            if (cell.Foliage?.Points != null)
                DrawFoliageStream(commands, frameConstants, cell.Foliage, world, lodScale, cell.FoliageFade, time, clipping);
        }
        foreach (var (stream, world, lodScale, fade) in retiredDraws)
            DrawFoliageStream(commands, frameConstants, stream, world, lodScale, fade, time, clipping);
    }

    private void DrawFoliageStream(VkCommandBuffer commands, ulong frameConstants, FoliageStream stream, Matrix world,
        float lodScale, float fade, float time, Vector4 clipping)
    {
        var api = context.Device.Api;
        // Points are quantized in the stream's box: fold box scale and offset into the cell matrix.
        var t = Matrix.Transpose(Matrix.CreateScale(stream.QuantScale) * Matrix.CreateTranslation(stream.QuantMin) * world);
        var push = new FoliageRenderPush
        {
            Frame = frameConstants,
            Points = stream.Points.DeviceAddress,
            Materials = foliageMaterialBuffer.DeviceAddress,
            World0 = new Vector4(t.M11, t.M12, t.M13, t.M14),
            World1 = new Vector4(t.M21, t.M22, t.M23, t.M24),
            World2 = new Vector4(t.M31, t.M32, t.M33, t.M34),
            WindTime = new Vector4(WindVector, time),
            ClippingScaling = clipping,
            FoliageMultiplier = 1f / lodScale,
            Capacity = stream.Capacity,
            Fade = fade,
            QuantScale = stream.QuantScale,
            Enhanced = Config.Current.EnhancedFoliage ? 1u : 0u,
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(FoliageRenderPush), &push);
        api.vkCmdDrawIndirect(commands, stream.Args.Handle, 0, 1, 16);
    }

    private void ReleaseFoliage(VoxelCell cell)
    {
        var stream = cell.Foliage;
        if (stream == null)
            return;
        cell.Foliage = null;
        cell.FoliageFade = 0f;
        FreeStream(stream);
    }

    // Re-meshed or removed cell: its grass fades out from the cell's last position instead of vanishing.
    private void RetireFoliage(VoxelCell cell)
    {
        var stream = cell.Foliage;
        if (stream == null)
            return;
        if (stream.Points == null || cell.FoliageFade <= 0f || noFoliage)
        {
            ReleaseFoliage(cell);
            return;
        }
        cell.Foliage = null;
        retiredFoliage.Add((stream, cell.FoliageWorld, cell.FoliageLodScale, cell.FoliageFade));
        cell.FoliageFade = 0f;
    }

    private void FreeStream(FoliageStream stream)
    {
        foliageStreams--;
        stream.Points?.Dispose();
        stream.Args?.Dispose();
        foliageBytes -= stream.Bytes;
    }

    private int foliageStreams;

    private void ReleaseAllFoliage()
    {
        foreach (var retired in retiredFoliage)
            FreeStream(retired.Stream);
        retiredFoliage.Clear();
        retiredDraws.Clear();
        if (foliageStreams == 0)
            return;
        foreach (var actor in actors.Values)
        foreach (var cell in actor.Cells)
            ReleaseFoliage(cell);
    }

    private void MemoryBarrier(VkCommandBuffer commands, VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess,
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

    private void DisposeFoliage()
    {
        ReleaseAllFoliage();
        foliageMaterialBuffer?.Dispose();
        var api = context.Device.Api;
        var generate = foliageGeneratePipeline;
        var draw = foliagePipeline;
        if (generate != VkPipeline.Null)
            context.Release(() => api.vkDestroyPipeline(generate, null));
        if (draw != VkPipeline.Null)
            context.Release(() => api.vkDestroyPipeline(draw, null));
    }
}
