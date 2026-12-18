using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using ClientPlugin.Render.Models;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Textures;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;
using VRageRender;
using VRageRender.Import;
using VRageRender.Messages;

namespace ClientPlugin.Render.Scene;

// Per-part material data referenced by a pointer in the push constants (std430, 48 bytes).
[StructLayout(LayoutKind.Sequential)]
internal struct DrawMaterial
{
    public Vector4 ColorMulEmissive; // rgb: color multiplier, w: emissivity
    public uint ColorMetal;
    public uint NormalGloss;
    public uint Extensions;
    public uint Alphamask;
    public uint Flags;
    public float DepthBias;
    public uint Pad0;
    public uint Pad1;

    public const uint HasColorMetal = 1 << 0;
    public const uint HasNormalGloss = 1 << 1;
    public const uint HasExtensions = 1 << 2;
    public const uint HasAlphamask = 1 << 3;
    public const uint HasTangent = 1 << 4;
    public const uint AlphaMasked = 1 << 5;
    public const uint Instanced = 1 << 6;
    public const uint GenericInstanced = 1 << 10;
    public const uint MetalnessColorable = 1 << 7;
    public const uint Decal = 1 << 8;
    public const uint Screen = 1 << 9;
    public const uint VoxelDebris = 1 << 11; // Scene/Model.slang: voxel material triplanar (ore/stone floating objects)

    public const uint Size = 48;
}

// Stored in the transient allocator and read through a pointer (std430, 96 bytes).
[StructLayout(LayoutKind.Sequential)]
internal struct DrawTransparentMaterial
{
    public Vector4 Color;            // premultiplied linear
    public Vector4 ColorAdd;
    public Vector4 LightMultiplier;
    public Vector4 Params;           // x reflectivity, y fresnel, z glossTextureAdd, w specularColorFactor
    public Vector4 Params2;          // x gloss, y reflectionShadow, z alphaSaturation, w unused
    public uint ColorTexture;
    public uint GlossTexture;
    public uint Flags;               // 1: alpha cutout, 2: instanced
    public uint Pad0;
}

// Must match Shaders/Scene/Skinning.slang
[StructLayout(LayoutKind.Sequential)]
internal struct SkinningPushConstants
{
    public Vector4 World0;
    public Vector4 World1;
    public Vector4 World2;
    public Vector4 World3;
    public ulong Input;
    public ulong Output;
    public ulong Bones;
    public uint VertexCount;
    public uint BoneCount;
}

// Must match Shaders/Scene/BonePalette.slang
[StructLayout(LayoutKind.Sequential)]
internal struct PalettePushConstants
{
    public ulong SkinTransforms;
    public ulong BoneTransforms;
    public ulong Indices;
    public ulong Output;
    public uint IndexCount;
    public uint SkeletonCount;
}

// Must match Shaders/Scene/Transparent.slang
[StructLayout(LayoutKind.Sequential)]
internal struct TransparentPushConstants
{
    public Vector4 World0;
    public Vector4 World1;
    public Vector4 World2;
    public Vector4 World3;
    public ulong Frame;
    public ulong Material;
    public ulong Vertices;
    public ulong Instances;
    public uint InstanceStart;
    public uint DepthTexture; // scene depth, readable while it is the read-only depth attachment
    public ulong Draws; // GPU-driven path: TransparentDraw records (0 = the fields above)
}

// Must match Shaders/Scene/Model.slang (main and shadow entry points)
[StructLayout(LayoutKind.Sequential)]
internal struct ModelPushConstants
{
    public Vector4 World0;
    public Vector4 World1;
    public Vector4 World2;
    public Vector4 World3;
    public Vector4 ColorMaskHsv;
    public ulong Frame;
    public ulong Material;
    public ulong Vertices;
    public ulong Instances;
    public uint InstanceStart;
    public ulong DrawData; // 0 for direct draws; bucket draw data for the GPU-driven path
}

// Opaque world geometry (Phase 2): MWM meshes with the stock material channels and a forward sun + ambient.
internal sealed unsafe partial class ModelPass : IDisposable
{
    private struct TransparentDraw
    {
        public SceneActor Actor;
        public GpuLod Lod;
        public ModelPart Part;
        public Matrix World;
        public ulong Vertices;
        public InstanceBuffer Instances;
        public int InstanceStart;
        public int InstanceCount;
    }

    // Persistent opaque part data, rebuilt only when the actor list/model/properties change.
    private sealed class CachedTransparentPart
    {
        public GpuLod Lod;
        public ModelPart Part;
    }

    private sealed class CachedActor
    {
        public SceneActor Actor;
        public GpuModel Model;
        public uint RangeBase;
        public uint LodStateIndex;
        public int StaticIndex = -1;
        public List<CachedTransparentPart>[] TransparentByLod;
        // Texture-change table the GPU transparent records were built with (RefreshActorMaterial dirty check).
        public object TransparentTextureChanges;
        public int TransparentTextureChangeCount;
        public bool HasTransparent;
        public int PartStart;
        public int PartCount;
        public bool Skinned;
        public bool Dead;
        // Environment vegetation (trees/bushes), excluded from the reflection probe; cached so the probe does
        // not run three string searches per actor every frame.
        public bool Environment;
        public bool InstancedListed;
        // Block models carry bone data too (grid deformation), so Skinned is also set for instanced grid cells, which the
        // skinning pass never touches. Only these actors really get skinned vertices.
        public bool Deforms => Skinned && StaticIndex < 0 && !Actor.HasInstances;
        // Shadow caching: recently changed transform/visibility -> dynamic caster until it has been still for a while.
        public bool Dynamic;
        // Cascades whose static layer still lacks this actor after it stopped moving (GpuSceneActor.DemotePending).
        public uint DemotePendingMask;
        public long LastChangeFrame;
        // How often the actor went from still to moving (turrets, doors, rotors...): from the second time on it stays a
        // dynamic caster instead of being re-baked into the static shadow layers after every pause.
        public int MoveEpisodes;
        // Frame the actor became a dynamic caster (a record that stays dynamic for a long time moves constantly).
        public long DynamicSince;
        // Revision of the instance buffer the current GPU state was built from.
        public long InstanceRevision = -1;
        public long InstanceRevisionFrame;
        // Source range in that buffer. GpuSceneActor.InstanceStart/Count are replaced every frame
        // by the camera-culled compacted range, so the original range lives here.
        public int SourceInstanceStart;
        public int SourceInstanceCount;
    }

    // OIT accumulation (RGBA16F): additive premultiplied color and alpha.
    private static readonly VkPipelineColorBlendAttachmentState OitAccumBlend = new()
    {
        blendEnable = true,
        srcColorBlendFactor = VkBlendFactor.One,
        dstColorBlendFactor = VkBlendFactor.One,
        colorBlendOp = VkBlendOp.Add,
        srcAlphaBlendFactor = VkBlendFactor.One,
        dstAlphaBlendFactor = VkBlendFactor.One,
        alphaBlendOp = VkBlendOp.Add,
        colorWriteMask = VkColorComponentFlags.All,
    };

    // OIT revealage (R16F): started at 1, each layer multiplies it by (1 - alpha).
    // OneMinusSrcColor uses the shader's alpha output as the factor, so no alpha channel is needed.
    private static readonly VkPipelineColorBlendAttachmentState OitRevealBlend = new()
    {
        blendEnable = true,
        srcColorBlendFactor = VkBlendFactor.Zero,
        dstColorBlendFactor = VkBlendFactor.OneMinusSrcColor,
        colorBlendOp = VkBlendOp.Add,
        srcAlphaBlendFactor = VkBlendFactor.Zero,
        dstAlphaBlendFactor = VkBlendFactor.One,
        alphaBlendOp = VkBlendOp.Add,
        colorWriteMask = VkColorComponentFlags.R,
    };

    private readonly GpuContext context;
    private readonly ModelCache models;
    private readonly InstanceBuffers instanceBuffers;
    private readonly TextureCache textures;
    private readonly GpuSceneDraws gpuDraws;
    private readonly bool shadowsEnabled;
    private ulong currentFrameConstants;
    private readonly ShadowMap[] shadowMaps;
    private readonly VkPipeline shadowPipeline;
    private readonly VkPipeline shadowPipelineNoCull;
    private readonly VkPipeline skyOcclusionPipeline;
    private readonly Matrix[] shadowViewProjections = new Matrix[ShadowMap.Count];
    private readonly List<SceneActor> directActors = new();
    private readonly HashSet<SceneActor> directActorSet = new();
    private readonly List<SceneActor> drawActors = new();
    private readonly List<TransparentDraw> transparentDraws = new();
    private static readonly bool debugInstances =
        Environment.GetEnvironmentVariable("VULKAN_DEBUG_INSTANCES") == "1";
    private static readonly bool debugMerged =
        Environment.GetEnvironmentVariable("VULKAN_DEBUG_RT") == "1";
    private int loggedTreeBuilds;
    private int loggedTreeStates;

    private readonly List<CachedActor> cachedActors = new();
    // Indices of skinned records (UpdateSkinnedActorStates used to walk every record each frame).
    private readonly List<int> skinnedCached = new();
    // Records currently drawn as dynamic shadow casters (moved within DynamicHoldFrames).
    private readonly List<int> dynamicCached = new();
    private const long DynamicHoldFrames = 120;
    // Repeatedly moved casters that have been still this long return to the static layers, if there are many (a landed ship).
    private const long LandedFrames = 300;
    private const int LandedCasters = 256;
    private bool demoteLanded;
    private readonly List<GpuScenePart> cachedParts = new();
    private readonly List<GpuLodRange> cachedRanges = new();
    private readonly List<CachedActor> transparentActors = new();
    private static readonly List<CachedActor> EmptyCachedActors = new();
    private readonly Dictionary<uint, List<int>> cachedByActor = new();
    private readonly ActorStateBuffer actorStates = new();
    private Matrix[] actorWorlds = [];
    private long instanceRevisionSeen = -1;
    private long materialTextureGeneration;
    private long allMaterialTargetGeneration;
    private bool allMaterialRefresh;
    private int allMaterialRefreshIndex;
    private readonly GpuBuffer[] partBuffers = new GpuBuffer[FrameLoop.FramesInFlight];
    private readonly GpuBuffer[] rangeBuffers = new GpuBuffer[FrameLoop.FramesInFlight];
    private readonly GpuBuffer[] lodStateBuffers = new GpuBuffer[FrameLoop.FramesInFlight];
    private readonly long[] slotCacheVersion = new long[FrameLoop.FramesInFlight];
    private readonly long[] slotPartsVersion = new long[FrameLoop.FramesInFlight];
    private readonly int[] slotPartCount = new int[FrameLoop.FramesInFlight];
    private readonly int[] slotRangeCount = new int[FrameLoop.FramesInFlight];
    private readonly int[] slotActorCount = new int[FrameLoop.FramesInFlight];
    // Dirty part ranges per frame slot. A single min..max span made two status lights at opposite ends of a large ship
    // re-copy every part in between each frame (up to ~16 MB into write-combined memory, ~0.4 ms).
    private readonly List<(int Start, int End)>[] slotDirtyRanges = CreateDirtyRanges();
    private const int MaxDirtyRanges = 4096;

    private static List<(int Start, int End)>[] CreateDirtyRanges()
    {
        var lists = new List<(int Start, int End)>[FrameLoop.FramesInFlight];
        for (var i = 0; i < lists.Length; i++)
            lists[i] = new List<(int Start, int End)>();
        return lists;
    }
    private long cacheVersion;
    private long partsVersion;
    private bool forceCacheRebuild;
    private long cachedFullRevision = -1;
    private int lastTriedModelVersion = -1;
    private readonly List<SceneActor> deferredActors = new();
    private readonly HashSet<SceneActor> deferredActorSet = new();

    private int cachedPartCount;
    private bool gpuSubmitted;
    private readonly VkPipeline pipeline;
    private readonly VkPipeline pipelineNoCull;
    // Depth pre-pass (single-sample only): depth-only pipelines with the alpha/dither discards (Model.slang
    // fragmentDepth), and colour pipelines for the GPU buckets afterwards (no depth write, 2-ulp bias towards the camera
    // so a pre-pass depth equal up to rounding passes the GreaterOrEqual test; hidden fragments are rejected early).
    private readonly VkPipeline depthPrepassPipeline;
    private readonly VkPipeline depthPrepassPipelineNoCull;
    // Mesh-shader depth pre-pass (VULKAN_MESHLETS=1 on a mesh-shader device): Model.slang meshMain over the meshlets.
    private readonly VkPipeline meshPrepassPipeline;
    private readonly VkPipeline meshPrepassPipelineNoCull;
    // Staged use (the path has hung the GPU before): the first MeshletCheckFrames frames only generate the commands and
    // check them on the CPU; any problem turns the path off for good. VULKAN_MESHLETS_DRAWS=<n>: launch only the first n
    // draws per bucket and let the vertex path draw everything too (0 = check only); VULKAN_MESHLETS_FRAMES=<n>: back to the
    // vertex path after n frames.
    private const int MeshletCheckFrames = 240;
    private static readonly int MeshletDrawLimit = MeshletLimit("VULKAN_MESHLETS_DRAWS");
    private static readonly int MeshletFrameLimit = MeshletLimit("VULKAN_MESHLETS_FRAMES");
    // VULKAN_MESHLETS_AB=1: alternate every 120 frames between the mesh and the vertex path; the GPU profile then shows
    // both times of the same view ("depth-prepass-mesh" / "depth-prepass").
    private static readonly bool MeshletAlternate = Environment.GetEnvironmentVariable("VULKAN_MESHLETS_AB") == "1";
    public bool MeshletsThisFrame => meshletsAllowed;
    private double meshletCheckMs;
    private int meshletFrames;
    private bool meshletsFailed;

    // Present on disk while task shaders are being launched: found at start = the last run died with them (GPU hang,
    // session crash), and the path stays off until the file is deleted.
    private static readonly string MeshletMarker = Path.Combine(Path.GetTempPath(), "vulkan-meshlets-running");
    private const int MeshletSafeFrames = 1200; // launched without trouble for this long: the marker is removed
    private bool meshletMarkerSet;

    private void SetMeshletMarker(bool running)
    {
        if (running == meshletMarkerSet)
            return;
        meshletMarkerSet = running;
        try
        {
            if (running)
            {
                using var file = new FileStream(MeshletMarker, FileMode.Create);
                file.WriteByte((byte)'1');
                file.Flush(flushToDisk: true); // must survive a machine that stops a moment later
            }
            else
            {
                File.Delete(MeshletMarker);
            }
        }
        catch (Exception e)
        {
            RenderLog.Error($"Meshlets: marker file: {e.Message}; mesh path off");
            meshletsFailed = true;
        }
    }

    private static int MeshletLimit(string name) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value >= 0 ? value : int.MaxValue;

    // Once per frame, before the slot's buckets are reset. Returns whether this frame may launch task shaders.
    private bool meshletsAllowed;

    private void UpdateMeshletGuard()
    {
        meshletsAllowed = false;
        if (meshPrepassPipeline.IsNull || models.MeshletPool == null || meshletsFailed)
            return;
        // Every frame while checking, then every 60th (the buckets live in slow-to-read video memory).
        if (meshletFrames <= MeshletCheckFrames || meshletFrames % 60 == 0)
        {
            var started = Stopwatch.GetTimestamp();
            // While checking: every command in 8 frames spread over the phase, a sample in the others and later on.
            var full = meshletFrames <= MeshletCheckFrames && meshletFrames % 30 == 0;
            var problem = gpuDraws.CheckMeshCommands(full ? int.MaxValue : 128, out var stats);
            var commands = stats.Commands;
            meshletCheckMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (problem != null)
            {
                meshletsFailed = true;
                RenderLog.Error($"Meshlets: command check FAILED, mesh path off: {problem}");
                return;
            }
            if (commands == 0 && meshletFrames < MeshletCheckFrames)
                return; // nothing generated yet (loading): does not count as checked
            if (full && meshletFrames % 120 == 0)
                RenderLog.Info($"Meshlets: frame {meshletFrames}: {commands} commands valid, {stats.WithoutMeshlets} without meshlets, " +
                               $"largest {stats.LargestX} x {stats.LargestY}, {stats.Groups} task groups ({stats.PackedGroups} if packed), " +
                               $"{stats.Meshlets} meshlet instances; draw limit {MeshletDrawLimit}; check {meshletCheckMs:F2} ms CPU");
        }
        meshletFrames++;
        var launched = meshletFrames - MeshletCheckFrames;
        if (launched == 1 && MeshletDrawLimit > 0)
        {
            if (File.Exists(MeshletMarker))
            {
                meshletsFailed = true;
                RenderLog.Error($"Meshlets: the last run ended while task shaders were launched; mesh path off. Delete {MeshletMarker} to try again");
                return;
            }
            SetMeshletMarker(true);
            if (meshletsFailed)
                return;
            RenderLog.Info("Meshlets: checks passed, launching task shaders from this frame on");
        }
        meshletsAllowed = launched > 0 && launched <= MeshletFrameLimit && MeshletDrawLimit > 0 &&
                          !(MeshletAlternate && launched / 120 % 2 == 1);
        if (launched - 1 == MeshletFrameLimit)
            RenderLog.Info($"Meshlets: {MeshletFrameLimit} frames launched, back to the vertex path");
        // The marker goes once the launched frames have certainly finished (3 frames in flight) or the path proved stable.
        if (launched > 0 && (launched == MeshletSafeFrames || launched - 10 == MeshletFrameLimit))
            SetMeshletMarker(false);
    }
    private readonly VkPipeline afterPrepassPipeline;
    private readonly VkPipeline afterPrepassPipelineNoCull;
    public bool DepthPrepassAvailable => !depthPrepassPipeline.IsNull;
    // Set by the renderer for this frame: the GPU buckets were already drawn by RecordDepthPrepass.
    public bool DepthPrepassActive { get; set; }
    private readonly VkPipeline probePipeline;
    private readonly VkPipeline probePipelineNoCull;
    private readonly VkPipeline pipelineTransparent;
    private readonly VkPipeline pipelineTransparentNoCull;
    private readonly VkPipeline pipelineGlassDepth;
    private readonly VkPipeline pipelineGlassDepthNoCull;
    private readonly VkPipeline skinningPipeline;
    private readonly VkPipeline palettePipeline;

    public ModelPass(GpuContext context, ModelCache models, InstanceBuffers instanceBuffers, TextureCache textures,
        VkSampleCountFlags samples)
    {
        Array.Fill(slotCacheVersion, -1L);
        Array.Fill(slotPartsVersion, -1L);
        this.context = context;
        this.models = models;
        this.instanceBuffers = instanceBuffers;
        this.textures = textures;
        gpuDraws = new GpuSceneDraws(context);

        // Opt-in from the settings dialog (restart required). VULKAN_SHADOWS explicitly overrides it
        // for automated tests: "1" force on, "0" force off, unset use the settings dialog.
        // The lighting model changes (stock colourisation/IBL) are independent and always active.
        var shadowOverride = Environment.GetEnvironmentVariable("VULKAN_SHADOWS");
        shadowsEnabled = shadowOverride == "1"
                         || (shadowOverride != "0" && ClientPlugin.Config.Current.Shadows);
        if (shadowsEnabled)
        {
            shadowMaps = new ShadowMap[ShadowMap.Count];
            for (var i = 0; i < shadowMaps.Length; i++)
            {
                shadowMaps[i] = new ShadowMap(context, ShadowMap.Extents[i]);
                shadowMaps[i].Ensure();
            }

            GraphicsPipelineBuilder ShadowBuilder(VkCullModeFlags cullMode) => new()
            {
                Code = ShaderBytecode.Model.Code.ToArray(),
                VertexEntry = ShaderBytecode.Model.ShadowMain,
                FragmentEntry = ShaderBytecode.Model.ShadowFragment,
                ColorFormats = [],
                DepthFormat = SceneTargets.DepthFormat,
                DepthTest = true,
                DepthWrite = true,
                DepthCompare = VkCompareOp.GreaterOrEqual, // Reverse Z
                CullMode = cullMode,
                FrontFace = VkFrontFace.Clockwise,
            };
            shadowPipeline = ShadowBuilder(VkCullModeFlags.Back).Build(context, "shadow");
            shadowPipelineNoCull = ShadowBuilder(VkCullModeFlags.None).Build(context, "shadow-nocull");
        }

        // Depth-only grids/models for the weather sky-occlusion map (always built; shadows are opt-in).
        // The orthographic map has no Y flip, so both faces are drawn; alpha-tested parts keep their holes.
        skyOcclusionPipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Model.Code.ToArray(),
            VertexEntry = ShaderBytecode.Model.ShadowMain,
            FragmentEntry = ShaderBytecode.Model.ShadowFragment,
            ColorFormats = [],
            DepthFormat = SceneTargets.DepthFormat,
            DepthTest = true,
            DepthWrite = true,
            DepthCompare = VkCompareOp.GreaterOrEqual, // Reverse Z
            CullMode = VkCullModeFlags.None,
        }.Build(context, "sky-occlusion-models");

        // Main-pass pipelines also write the TAA velocity attachment; probe faces have the first three only.
        GraphicsPipelineBuilder Builder(VkCullModeFlags cullMode, VkSampleCountFlags sampleCount, bool mainPass = true,
            bool afterPrepass = false) => new()
        {
            // Ray-tracing GPUs use the RAY_TRACING variant (ray-traced shadows/debug views); same entry points.
            Code = mainPass && context.Device.RayTracing ? ShaderBytecode.ModelRt.Code.ToArray() : ShaderBytecode.Model.Code.ToArray(),
            VertexEntry = ShaderBytecode.Model.VertexMain,
            FragmentEntry = mainPass ? ShaderBytecode.Model.FragmentMain : ShaderBytecode.Model.FragmentProbe,
            ColorFormats = mainPass ? SceneTargets.MainColorFormats
                : [SceneTargets.ColorFormat, SceneTargets.GBufferFormat, SceneTargets.GBufferFormat],
            DepthFormat = SceneTargets.DepthFormat,
            Samples = sampleCount,
            DepthTest = true,
            DepthWrite = !afterPrepass,
            DepthBiasEnable = afterPrepass,
            DepthBiasConstant = afterPrepass ? 2f : 0f,
            DepthCompare = VkCompareOp.GreaterOrEqual, // Reverse Z
            CullMode = cullMode,

            // D3D's default rasterizer state treats clockwise as front (IsFrontCounterClockwise=false).
            // The projection Y flip cancels Vulkan's opposite framebuffer Y direction, so the final
            // screen-space winding is still clockwise and Vulkan must be told the same.
            FrontFace = VkFrontFace.Clockwise,
        };

        // Transparent parts render into the two OIT targets, not into the scene color.
        GraphicsPipelineBuilder TransparentBuilder(VkCullModeFlags cullMode) => new()
        {
            Code = context.Device.RayTracing ? ShaderBytecode.TransparentRt.Code.ToArray() : ShaderBytecode.Transparent.Code.ToArray(),
            VertexEntry = ShaderBytecode.Transparent.VertexMain,
            FragmentEntry = ShaderBytecode.Transparent.FragmentMain,
            // Third target: glass-only revealage (SceneTargets.GlassReveal), same multiplicative blend.
            ColorFormats = [SceneTargets.OitAccumFormat, SceneTargets.OitRevealFormat, SceneTargets.GlassRevealFormat],
            BlendStates = [OitAccumBlend, OitRevealBlend, OitRevealBlend],
            DepthFormat = SceneTargets.DepthFormat,
            DepthTest = true,
            DepthWrite = false,
            DepthCompare = VkCompareOp.GreaterOrEqual, // Reverse Z
            CullMode = cullMode,
            FrontFace = VkFrontFace.Clockwise,
        };

        // Depth-only glass layer for transparent decals (see RecordGlassDepth).
        GraphicsPipelineBuilder GlassDepthBuilder(VkCullModeFlags cullMode) => new()
        {
            Code = ShaderBytecode.Transparent.Code.ToArray(),
            VertexEntry = ShaderBytecode.Transparent.VertexMain,
            FragmentEntry = null,
            DepthFormat = SceneTargets.DepthFormat,
            DepthTest = true,
            DepthWrite = true,
            DepthCompare = VkCompareOp.GreaterOrEqual, // Reverse Z
            CullMode = cullMode,
            FrontFace = VkFrontFace.Clockwise,
        };
        pipelineGlassDepth = GlassDepthBuilder(VkCullModeFlags.Back).Build(context, "glass-depth");
        pipelineGlassDepthNoCull = GlassDepthBuilder(VkCullModeFlags.None).Build(context, "glass-depth-nocull");

        pipeline = Builder(VkCullModeFlags.Back, samples).Build(context, "model");
        pipelineNoCull = Builder(VkCullModeFlags.None, samples).Build(context, "model-nocull");
        if (samples == VkSampleCountFlags.Count1)
        {
            GraphicsPipelineBuilder DepthBuilder(VkCullModeFlags cullMode) => new()
            {
                Code = context.Device.RayTracing ? ShaderBytecode.ModelRt.Code.ToArray() : ShaderBytecode.Model.Code.ToArray(),
                VertexEntry = ShaderBytecode.Model.VertexMain,
                FragmentEntry = ShaderBytecode.Model.FragmentDepth,
                ColorFormats = [],
                DepthFormat = SceneTargets.DepthFormat,
                DepthTest = true,
                DepthWrite = true,
                DepthCompare = VkCompareOp.GreaterOrEqual, // Reverse Z
                CullMode = cullMode,
                FrontFace = VkFrontFace.Clockwise,
            };
            depthPrepassPipeline = DepthBuilder(VkCullModeFlags.Back).Build(context, "model-depth");
            depthPrepassPipelineNoCull = DepthBuilder(VkCullModeFlags.None).Build(context, "model-depth-nocull");
            if (context.Device.MeshShaders && MeshletBuilder.Enabled)
            {
                GraphicsPipelineBuilder MeshDepthBuilder(VkCullModeFlags cullMode) => new()
                {
                    Code = ShaderBytecode.ModelMesh.Code.ToArray(),
                    VertexEntry = ShaderBytecode.ModelMesh.MeshMain,
                    MeshStage = true,
                    TaskEntry = ShaderBytecode.ModelMesh.TaskMain,
                    FragmentEntry = ShaderBytecode.ModelMesh.FragmentDepth,
                    ColorFormats = [],
                    DepthFormat = SceneTargets.DepthFormat,
                    DepthTest = true,
                    DepthWrite = true,
                    DepthCompare = VkCompareOp.GreaterOrEqual, // Reverse Z
                    CullMode = cullMode,
                    FrontFace = VkFrontFace.Clockwise,
                };
                meshPrepassPipeline = MeshDepthBuilder(VkCullModeFlags.Back).Build(context, "model-depth-mesh");
                meshPrepassPipelineNoCull = MeshDepthBuilder(VkCullModeFlags.None).Build(context, "model-depth-mesh-nocull");
                gpuDraws.MeshletsActive = true;
                gpuDraws.BeforeSlotReuse = UpdateMeshletGuard;
                RenderLog.Info("Meshlets: mesh-shader depth pre-pass enabled (VULKAN_MESHLETS=1). The GPU hang " +
                               "is fixed, but the task stage is ~12x slower than the vertex path (Docs/Roadmap.md A3): tests only");
            }
            afterPrepassPipeline = Builder(VkCullModeFlags.Back, samples, afterPrepass: true).Build(context, "model-after-depth");
            afterPrepassPipelineNoCull = Builder(VkCullModeFlags.None, samples, afterPrepass: true)
                .Build(context, "model-after-depth-nocull");
        }
        // Probe faces are single-sample, so they cannot use the main MSAA pipelines.
        probePipeline = Builder(VkCullModeFlags.Back, VkSampleCountFlags.Count1, mainPass: false).Build(context, "model-probe");
        probePipelineNoCull = Builder(VkCullModeFlags.None, VkSampleCountFlags.Count1, mainPass: false)
            .Build(context, "model-probe-nocull");
        pipelineTransparent = TransparentBuilder(VkCullModeFlags.Back).Build(context, "transparent");
        pipelineTransparentNoCull = TransparentBuilder(VkCullModeFlags.None).Build(context, "transparent-nocull");
        skinningPipeline = BuildComputePipeline(context, ShaderBytecode.Skinning.Code,
            ShaderBytecode.Skinning.Main, "skinning");
        palettePipeline = BuildComputePipeline(context, ShaderBytecode.BonePalette.Code,
            ShaderBytecode.BonePalette.Main, "bone-palette");
    }

    private static VkPipeline BuildComputePipeline(GpuContext context, ReadOnlySpan<uint> code,
        string entry, string name)
    {
        var api = context.Device.Api;
        var module = ShaderModule.Create(context.Device, code);
        try
        {
            using var names = new VkStringArray([entry]);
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

            VkPipeline pipeline;
            api.vkCreateComputePipelines(context.Device.PipelineCache, 1, &createInfo, null, &pipeline)
                .CheckResult($"vkCreateComputePipelines ({name})");
            return pipeline;
        }
        finally
        {
            api.vkDestroyShaderModule(module, null);
        }
    }

    // GPU skinning pre-pass: deform every visible skinned actor into a static vertex buffer that the
    // forward pass reads. Must be recorded before the dynamic rendering pass begins.
    public void RecordSkinning(VkCommandBuffer commands, CameraState camera, MyNewLoddingSettings lodding,
        SceneActors actors)
    {
        var profile = Stopwatch.StartNew();
        var api = context.Device.Api;
        var settings = MyGlobalLoddingSettings.Default;
        var any = false;

        foreach (var actor in actors.Skinned)
            actor.SkinnedVertexAddress = 0;

        foreach (var actor in actors.Skinned)
        {
            if (!actor.Visible || (actor.Flags & (RenderFlags.SkipInMainView | RenderFlags.SkipInForward)) != 0)
                continue;
            if (actor.HasInstances || actor.StaticMatrices != null)
                continue;

            var model = models.Get(actor.Model);
            if (model == null || !model.Lods[0].Skinned)
                continue;

            var worldD = actors.GetWorldMatrix(actor);
            var distance = (float)(worldD.Translation - camera.Position).Length();
            var lod = SelectLod(model, distance, actor.Scale, camera, settings, ref actor.Lod);
            if (!lod.Skinned || lod.SkinnedVertices == null || lod.VertexCount == 0)
                continue;

            var skinTransforms = actor.SkinTransforms;
            var indexUInts = actor.SkeletonIndexUInts;
            var transforms = actor.BoneTransforms;
            if (skinTransforms == null || indexUInts == null || transforms == null || indexUInts.Length == 0)
            {
                // Armor plates carry blend data but have no skeleton: they render from the static
                // stream through the GPU path.
                continue;
            }

            var indexCount = indexUInts.Length;
            var skeletonCount = Math.Min(skinTransforms.Length, transforms.Length);
            if (skeletonCount == 0)
                continue;

            // Upload the inputs and let the GPU assemble the palette (skin * absolute per model bone)
            var skinAllocation = context.Transient.Allocate<Matrix>(skinTransforms.Length);
            skinTransforms.AsSpan().CopyTo(skinAllocation.AsSpan<Matrix>(skinTransforms.Length));
            var transformAllocation = context.Transient.Allocate<Matrix>(transforms.Length);
            transforms.AsSpan(0, transforms.Length).CopyTo(transformAllocation.AsSpan<Matrix>(transforms.Length));
            var indexAllocation = context.Transient.Allocate((ulong)indexUInts.Length * sizeof(uint), 4);
            indexUInts.AsSpan().CopyTo(indexAllocation.AsSpan<uint>(indexUInts.Length));
            var paletteAllocation = context.Transient.Allocate<Matrix>(indexCount);

            var palettePush = new PalettePushConstants
            {
                SkinTransforms = skinAllocation.Address,
                BoneTransforms = transformAllocation.Address,
                Indices = indexAllocation.Address,
                Output = paletteAllocation.Address,
                IndexCount = (uint)indexCount,
                SkeletonCount = (uint)skeletonCount,
            };

            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, palettePipeline);
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, (uint)sizeof(PalettePushConstants), &palettePush);
            api.vkCmdDispatch(commands, (uint)((indexCount + 63) / 64), 1, 1);

            var paletteBarrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader,
                srcAccessMask = VkAccessFlags2.ShaderWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderRead,
            };
            var paletteDependency = new VkDependencyInfo
            {
                memoryBarrierCount = 1,
                pMemoryBarriers = &paletteBarrier,
            };
            api.vkCmdPipelineBarrier2(commands, &paletteDependency);

            var outputAllocation = context.Transient.Allocate((ulong)lod.VertexCount * 32, 16);

            var world = BuildWorld(worldD, actor.Scale, camera.Position);
            var worldT = Matrix.Transpose(world);
            var push = new SkinningPushConstants
            {
                World0 = new Vector4(worldT.M11, worldT.M12, worldT.M13, worldT.M14),
                World1 = new Vector4(worldT.M21, worldT.M22, worldT.M23, worldT.M24),
                World2 = new Vector4(worldT.M31, worldT.M32, worldT.M33, worldT.M34),
                World3 = new Vector4(worldT.M41, worldT.M42, worldT.M43, worldT.M44),
                Input = lod.SkinnedVertices.DeviceAddress,
                Output = outputAllocation.Address,
                Bones = paletteAllocation.Address,
                VertexCount = lod.VertexCount,
                BoneCount = (uint)indexCount,
            };

            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, skinningPipeline);
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, (uint)sizeof(SkinningPushConstants), &push);
            api.vkCmdDispatch(commands, (lod.VertexCount + 63) / 64, 1, 1);

            actor.SkinnedVertexAddress = outputAllocation.Address;
            any = true;
        }

        if (!any)
        {
            LastSkinningMs = profile.Elapsed.TotalMilliseconds;
            return;
        }

        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ComputeShader,
            srcAccessMask = VkAccessFlags2.ShaderWrite,
            dstStageMask = context.Device.GeometryStages,
            dstAccessMask = VkAccessFlags2.ShaderRead,
        };
        var dependency = new VkDependencyInfo
        {
            memoryBarrierCount = 1,
            pMemoryBarriers = &barrier,
        };
        api.vkCmdPipelineBarrier2(commands, &dependency);
        LastSkinningMs = profile.Elapsed.TotalMilliseconds;
    }

    public int GpuPartCount => cachedPartCount;
    public static int ShadowCascadeCount => ShadowMap.Count;
    public static float[] ShadowSplitEnds => ShadowMap.SplitEnds;
    public uint ShadowSlot => shadowMaps?[0].Slot ?? 0;
    public uint ShadowSlotAt(int cascade) => shadowMaps?[cascade].Slot ?? 0;
    // Cascades rendered this frame use the fresh matrix; a cascade reused from an earlier frame (interleaved
    // Camera-relative cascade view-projections for this frame: the static layer's matrix, shifted by the camera
    // movement since it was rendered (identical to a fresh matrix on frames that re-render it).
    public Matrix ShadowViewProjectionAt(int cascade) => shadowViewProjections[cascade];

    public float ShadowExtentAt(int cascade) => staticShadowExtents[cascade];

    // Shadow caching (VULKAN_SHADOW_CACHE=0 disables): each cascade keeps a static layer (unmoving grids, voxels)
    // that is re-rendered only when the camera leaves the cascade's margin, the sun turns or the static scene
    // changes; every frame it is copied into the sampled map and only dynamic casters are drawn on top.
    private readonly bool shadowCacheRequested = Environment.GetEnvironmentVariable("VULKAN_SHADOW_CACHE") != "0";
    private ShadowMap[] staticShadowMaps;
    private readonly Matrix[] staticShadowViewProjections = new Matrix[ShadowMap.Count];
    private readonly Vector3D[] staticShadowCamera = new Vector3D[ShadowMap.Count];
    private readonly float[] staticShadowExtents = new float[ShadowMap.Count];
    private readonly bool[] staticShadowValid = new bool[ShadowMap.Count];
    private readonly bool[] staticShadowRender = new bool[ShadowMap.Count];
    private uint staticCascadeMask = 0xFu;
    private uint staticShadowDirtyMask = 0xFu;
    private Vector3D shadowCameraNow;
    private bool shadowCachingThisFrame;
    private Vector3D staticShadowSun;
    private long seenExternalStaticRevision = -1;
    private long frameIndex;

    // Bumped by the caller when non-model static casters change (voxel cells).
    public long ExternalStaticShadowRevision { get; set; }

    // Statistics: static cascade layers re-rendered this frame.
    public int StaticShadowRenders { get; private set; }

    private bool ShadowCachingAvailable => shadowCacheRequested && gpuDraws.CascadeListsEnabled;

    // Bumped on every static-scene change that invalidates cached shadows (cascades and SpotShadowMaps' cache).
    public long StaticSceneVersion { get; private set; }
    public long FrameIndex => frameIndex;

    // SpotShadowMaps cache: did an actor that moved after sinceFrame (or any skinned actor: animation does not move
    // its record) overlap the light cone (absolute apex, unit direction, cosine of the half angle, range)? A caster
    // outside the cone cannot shadow anything the light reaches (every lit ray stays inside the cone). Only the dynamic
    // actor list is scanned; sphere-cone test (W. Wronski, "Cull that cone").
    public bool DynamicChangedInCone(Vector3D apex, Vector3 direction, float cosHalfAngle, float range, long sinceFrame)
    {
        var relativeApex = (Vector3)(apex - renderOrigin);
        var cos = Math.Clamp(cosHalfAngle, 0f, 1f);
        var sin = MathF.Sqrt(1f - cos * cos);
        foreach (var index in dynamicCached)
        {
            var cached = cachedActors[index];
            if (cached.Dead || (cached.LastChangeFrame <= sinceFrame && !cached.Deforms))
                continue;
            // Depth views skip environment models (trees, sky helpers such as the camera-following 438 km
            // ShadowHelperSphere, which otherwise "moved" inside every cone every frame).
            if (cached.Environment && !probeEnvironment)
                continue;
            var bounds = actorStates.Peek(index).Bounds;
            var v = new Vector3(bounds.X, bounds.Y, bounds.Z) - relativeApex;
            var along = Vector3.Dot(v, direction);
            if (along > range + bounds.W || along < -bounds.W)
                continue;
            var across = MathF.Sqrt(Math.Max(v.LengthSquared() - along * along, 0f));
            if (cos * across - along * sin > bounds.W)
                continue;
            if (shadowStats)
                LastConeMover = $"{Path.GetFileNameWithoutExtension(cached.Model?.Name ?? "?")} r={bounds.W:F1} " +
                                $"changed {frameIndex - cached.LastChangeFrame} frames ago, skinned {cached.Skinned}";
            return true;
        }
        return false;
    }

    public string LastConeMover { get; private set; }

    private void InvalidateStaticShadows([System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        StaticSceneVersion++;
        staticShadowDirtyMask = 0xFu;
        if (shadowStats)
            invalidationLines[line] = invalidationLines.GetValueOrDefault(line) + 1;
    }

    private readonly Dictionary<int, int> invalidationLines = new();

    // Only the cascades whose light-space footprint overlaps the actor (absolute bounding sphere) are re-rendered.
    private void InvalidateStaticShadows(Vector4 bounds, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        StaticSceneVersion++;
        if (!shadowsEnabled)
            return;
        staticShadowDirtyMask |= CascadeOverlapMask(bounds);
        if (shadowStats)
            invalidationLines[line] = invalidationLines.GetValueOrDefault(line) + 1;
    }

    private readonly List<int> demotePending = new();

    // Cascades whose light-space footprint overlaps an actor's bounding sphere (record space: relative to renderOrigin).
    // Fixed 2026-12-17: the centre used to subtract the absolute camera position from the origin-relative bounds, so
    // away from the world origin (every planet scene) no cascade ever matched - built, ground or stopped blocks did
    // not re-bake the cached static shadow layers (stale/missing sun shadows until the camera moved far).
    private uint CascadeOverlapMask(Vector4 bounds)
    {
        var mask = 0u;
        var center = new Vector3(bounds.X, bounds.Y, bounds.Z) - (Vector3)(shadowCameraNow - renderOrigin);
        for (var cascade = 0; cascade < ShadowMap.Count; cascade++)
        {
            var m = shadowViewProjections[cascade];
            var x = center.X * m.M11 + center.Y * m.M21 + center.Z * m.M31 + m.M41;
            var y = center.X * m.M12 + center.Y * m.M22 + center.Z * m.M32 + m.M42;
            var rx = bounds.W * new Vector3(m.M11, m.M21, m.M31).Length();
            var ry = bounds.W * new Vector3(m.M12, m.M22, m.M32).Length();
            if (MathF.Abs(x) <= 1f + rx && MathF.Abs(y) <= 1f + ry)
                mask |= 1u << cascade;
        }
        return mask;
    }

    // Actors that have been still for DynamicHoldFrames go back into the static layers (re-baked once).
    private void DemoteStillActors()
    {
        // Pending demotions: the cascades re-baked this frame (staticCascadeMask) include the actor (Scene/Culling.slang
        // draws a DemotePending actor into their static lists); once all of its cascades are re-baked it is static.
        for (var i = demotePending.Count - 1; i >= 0; i--)
        {
            var pendingIndex = demotePending[i];
            var pending = cachedActors[pendingIndex];
            if (pending == null || pending.Dead || pending.Dynamic || pending.DemotePendingMask == 0)
            {
                demotePending.RemoveAt(i);
                continue;
            }
            pending.DemotePendingMask &= ~staticCascadeMask;
            if (pending.DemotePendingMask != 0)
                continue;
            actorStates[pendingIndex].Flags &= ~GpuSceneActor.DemotePending;
            demotePending.RemoveAt(i);
        }

        var landed = 0;
        for (var i = dynamicCached.Count - 1; i >= 0; i--)
        {
            var index = dynamicCached[i];
            var cached = cachedActors[index];
            // Not moved this frame: no motion for TAA (previous = current). Written only when it differs: a by-ref access
            // marks the record for upload, and hundreds of idle turret parts stay in this list.
            if (cached.LastChangeFrame != frameIndex)
            {
                ref readonly var current = ref actorStates.Peek(index);
                if (current.PrevWorld0 != current.World0 || current.PrevWorld1 != current.World1 ||
                    current.PrevWorld2 != current.World2)
                {
                    ref var state = ref actorStates[index];
                    state.PrevWorld0 = state.World0;
                    state.PrevWorld1 = state.World1;
                    state.PrevWorld2 = state.World2;
                }
            }
            if (!cached.Dead && frameIndex - cached.LastChangeFrame < DynamicHoldFrames)
                continue;
            // Moved again and again (turrets idling, rotors): stay a dynamic caster; every pause would re-bake the static
            // shadow layers it is part of twice (once to put it in, once when it starts moving again). But not a landed
            // ship: drawing thousands of casters in every frame costs far more than one re-bake.
            if (!cached.Dead && cached.MoveEpisodes >= 2)
            {
                if (frameIndex - cached.LastChangeFrame < LandedFrames)
                    continue;
                landed++;
                if (!demoteLanded)
                    continue;
                cached.MoveEpisodes = 1;
            }
            cached.Dynamic = false;
            dynamicCached.RemoveAt(i);
            if (cached.Dead)
                continue;
            var bounds = actorStates.Peek(index).Bounds;
            InvalidateStaticShadows(bounds);
            // Cascades not re-baked this frame keep drawing it as a dynamic caster until they are (no shadow gap).
            cached.DemotePendingMask = shadowsEnabled ? CascadeOverlapMask(bounds) & ~staticCascadeMask : 0u;
            ref var demoted = ref actorStates[index];
            demoted.Flags &= ~GpuSceneActor.Dynamic;
            if (cached.DemotePendingMask != 0)
            {
                demoted.Flags |= GpuSceneActor.DemotePending;
                demotePending.Add(index);
            }
        }
        demoteLanded = landed >= LandedCasters;
    }
    public bool ShadowsReady
    {
        get
        {
            if (!shadowsEnabled || shadowMaps == null)
                return false;
            foreach (var map in shadowMaps)
            {
                if (!map.Ready)
                    return false;
            }
            return true;
        }
    }

    // True only when the depth map was actually recorded this frame. The frame constants must not
    // enable shadow sampling on frames where the map is still in an undefined/unwritten state
    // (for example before the first opaque actor exists).
    public bool ShadowPassRecorded { get; private set; }

    public GpuDiagnosticsCounters Diagnostics => gpuDraws.Counters;
    public GpuDiagnosticsCounters OcclusionDiagnostics => gpuDraws.OcclusionCounters;
    public GpuDiagnosticsCounters ProbeDiagnostics => gpuDraws.ProbeCounters;

    public void DumpDrawBuckets(int frameSlot)
    {
        for (var i = 0; i < FrameLoop.FramesInFlight; i++)
            gpuDraws.DumpFrame(i, context.Bindless.WrittenTextureSlotCount);
    }

    // CPU profiling for the diagnostics log.
    public double LastSkinningMs { get; private set; }
    public double LastPrepareMs { get; private set; }
    private (double Cache, double States, double Materials, double Generic, double Upload) lastPrepareParts;

    // For the frame-hitch log: where RecordPrepare's CPU time went (the rest is shadows/transparent/setup).
    public string LastPrepareBreakdown =>
        $"cache {lastPrepareParts.Cache:0.0}, dirty states {lastPrepareParts.States:0.0}, " +
        $"materials {lastPrepareParts.Materials:0.0}, generic cull {lastPrepareParts.Generic:0.0}, " +
        $"part upload {lastPrepareParts.Upload:0.0}";
    public double LastEnsureMs { get; private set; }
    public double LastActorLoopMs { get; private set; }
    public double LastRecordMs { get; private set; }
    public double LastTransparentMs { get; private set; }
    public uint LastDirectTriangles { get; private set; }

    // Generic (environment/tree) instance culling counters for the diagnostics overlay.
    public int GenericInstancesVisible { get; private set; }
    public int GenericInstancesCulled { get; private set; }

    // Keeps the persistent opaque parts in sync with actors/models/materials. The per-frame path then
    // uploads only actor world/colour/visibility state; the GPU selects the LOD and appends part draws.
    // A world change (SceneActors.Clear) or first use resets the cache and re-adds every live actor through
    // the time-budgeted incremental path: a 10.9k-actor world used to block one frame for 0.8-1.7 s.
    // Only a forced rebuild (part layout of a cached actor changed) still rebuilds synchronously.
    private void EnsureCache(SceneActors actors)
    {
        var forced = forceCacheRebuild;
        forceCacheRebuild = false;

        if (!forced)
        {
            if (actors.FullRevision != cachedFullRevision)
                ResetCache(actors);

            var start = Stopwatch.GetTimestamp();
            var gcStart = GC.GetTotalPauseDuration();
            var removedCount = actors.RemovedActorIds.Count;
            var recreatedCount = actors.RecreatedActors.Count;
            ProcessRemovedActors(actors);
            var removedTicks = Stopwatch.GetTimestamp() - start;
            ProcessRecreatedActors(actors);
            var recreatedTicks = Stopwatch.GetTimestamp() - start - removedTicks;
            ProcessCreatedActors(actors);
            var totalMs = TicksToMs(Stopwatch.GetTimestamp() - start);
            // The steps are time-budgeted between actors; a long frame means one item was expensive.
            if (totalMs > 30)
                RenderLog.Warning($"Part cache update took {totalMs:0.0} ms: removed {TicksToMs(removedTicks):0.0} " +
                                  $"({removedCount} queued), recreated {TicksToMs(recreatedTicks):0.0} ({recreatedCount} queued), " +
                                  $"gc pause {(GC.GetTotalPauseDuration() - gcStart).TotalMilliseconds:0.0}");
            return;
        }

        cachedFullRevision = actors.FullRevision;
        var rebuildWatch = Stopwatch.StartNew();
        rebuildPartTicks = rebuildStateTicks = rebuildBoundsTicks = rebuildTextureTicks = 0;
        ClearCacheLists();

        foreach (var actor in actors.All)
        {
            if (AddActorToCache(actors, actor))
                continue;

            if (!string.IsNullOrEmpty(actor.Model) && models.Get(actor.Model) == null)
                AddDeferredActor(actor);
        }

        cachedPartCount = cachedParts.Count;
        cacheVersion++;
        partsVersion++;
        instanceRevisionSeen = instanceBuffers.Revision;
        actors.ClearDirty();
        actors.ClearMaterialDirty();
        actors.ClearCreatedActors();
        actors.ClearRemovedActors();
        actors.ClearRecreatedActors();

        if (rebuildWatch.Elapsed.TotalMilliseconds > 50)
            RenderLog.Warning($"Part cache rebuild took {rebuildWatch.Elapsed.TotalMilliseconds:F1} ms " +
                              $"({cachedActors.Count} actors, {cachedPartCount} parts; " +
                              $"parts {TicksToMs(rebuildPartTicks):F1} ms (textures {TicksToMs(rebuildTextureTicks):F1} ms), " +
                              $"actor states {TicksToMs(rebuildStateTicks):F1} ms (instance bounds {TicksToMs(rebuildBoundsTicks):F1} ms); " +
                              $"{actors.RevisionCounters})");
    }

    private void ClearCacheLists()
    {
        rtManager?.RemoveAllMerged();
        removedMerged.Clear();
        blasTableCacheVersion = -1;
        blasTableRtVersion = -1;
        visibilityNeedsClear = true;
        actorStates.Clear(); // reused indices must not inherit another actor's previous world (TAA)
        cubeJobsDirty = true;
        cachedActors.Clear();
        skinnedCached.Clear();
        dynamicCached.Clear();
        demotePending.Clear();
        InvalidateStaticShadows();
        instancedCached.Clear();
        cachedParts.Clear();
        cachedRanges.Clear();
        directActors.Clear();
        directActorSet.Clear();
        transparentActors.Clear();
        transparentGpuDirty = true;
        cachedByActor.Clear();
        deferredActors.Clear();
        deferredActorSet.Clear();
        lastTriedModelVersion = models.Version;
    }

    // Empties the cache and queues every live actor as newly created. Actor records are built from the
    // actor's current state when it is added, so pending dirty/material/removal lists are dropped.
    private void ResetCache(SceneActors actors)
    {
        cachedFullRevision = actors.FullRevision;
        ClearCacheLists();
        cachedPartCount = 0;
        cacheVersion++;
        partsVersion++;
        instanceRevisionSeen = instanceBuffers.Revision;
        actors.ClearDirty();
        actors.ClearMaterialDirty();
        actors.ClearRemovedActors();
        actors.ClearRecreatedActors();
        actors.RequeueAllAsCreated();
        if (actors.CreatedActors.Count > 0)
        {
            RenderLog.Info($"Part cache reset: {actors.CreatedActors.Count} actors queued for incremental build");
            resetStarted = Stopwatch.GetTimestamp();
        }
    }

    // Start of the incremental build after a reset (0 = none in progress); logged when the backlog is empty.
    private long resetStarted;
    private int slowActorReports;

    // Rebuild profiling (logged with the "Part cache rebuild took" warning).
    private long rebuildPartTicks, rebuildStateTicks, rebuildBoundsTicks, rebuildTextureTicks;

    private static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private GpuScenePart BuildGpuPart(SceneActor actor, ModelPart part, GpuLod lod, bool instanced,
        RenderFlags materialFlags, bool visible)
    {
        var start = Stopwatch.GetTimestamp();
        var result = BuildGpuPartCore(actor, part, lod, instanced, materialFlags, visible);
        rebuildPartTicks += Stopwatch.GetTimestamp() - start;
        return result;
    }

    private GpuScenePart BuildGpuPartCore(SceneActor actor, ModelPart part, GpuLod lod, bool instanced,
        RenderFlags materialFlags, bool visible)
    {
        var textureStart = Stopwatch.GetTimestamp();
        ResolveTextures(actor, part, out var cm, out var ng, out var ext, out var alpha);
        rebuildTextureTicks += Stopwatch.GetTimestamp() - textureStart;

        var material = BuildMaterial(actor, part, lod, instanced, cm, ng, ext, alpha,
            (materialFlags & RenderFlags.MetalnessColorable) != 0);

        // The GPU-driven buckets draw indexed from the shared model index pool; a LOD that did not fit
        // in the pool draws nothing here (logged by the pool).
        var hasBuffers = lod.Vertices is { DeviceAddress: not 0 } && lod.IndexPoolFirst >= 0 &&
                         lod.IndexPool != null;
        return new GpuScenePart
        {
            Material = material,
            Vertices = hasBuffers ? lod.Vertices.DeviceAddress : 0,
            Indices = hasBuffers ? lod.IndexPool.Buffer.DeviceAddress : 0,
            IndexStart = hasBuffers ? (uint)(lod.IndexPoolFirst + part.IndexStart) : 0u,
            // Hidden/empty parts keep their slot but draw nothing.
            IndexCount = visible && hasBuffers ? (uint)part.IndexCount : 0u,
            // Mesh-shader path (VULKAN_MESHLETS=1): first meshlet descriptor (uint offset in the meshlet pool), count.
            MeshletStart = hasBuffers ? part.MeshletStart : 0u,
            MeshletCount = visible && hasBuffers ? part.MeshletCount : 0u,
        };
    }

    private readonly List<ModelPart> transparentSignature = new();

    // True when the actor's rebuilt transparent lists hold the same parts as before (transparentSignature).
    private bool TransparentListsMatch(CachedActor cached)
    {
        var index = 0;
        foreach (var list in cached.TransparentByLod)
        {
            foreach (var entry in list)
            {
                if (index >= transparentSignature.Count || !ReferenceEquals(transparentSignature[index++], entry.Part))
                    return false;
            }
            if (index >= transparentSignature.Count || transparentSignature[index++] != null)
                return false;
        }
        return index == transparentSignature.Count;
    }

    // Rebuilds one actor's cached part/materials in place. Part count/order must stay unchanged;
    // otherwise the cache is rebuilt structurally on the next frame.
    private void RefreshActorMaterial(CachedActor cached)
    {
        if (cached.Dead)
            return;

        var actor = cached.Actor;
        var model = cached.Model;
        var partIndex = cached.PartStart;
        var end = cached.PartStart + cached.PartCount;
        var instanced = actor.HasInstances;

        // Colour/emissive refreshes (status lights, screens) run every frame and do not change transparent materials;
        // the GPU transparent records are rebuilt only when this actor's transparent parts or texture changes do.
        transparentSignature.Clear();
        foreach (var list in cached.TransparentByLod)
        {
            foreach (var entry in list)
                transparentSignature.Add(entry.Part);
            transparentSignature.Add(null);
            list.Clear();
        }
        var shadowRelevantChange = false;

        for (var lodIndex = 0; lodIndex < model.LodCount; lodIndex++)
        {
            var lod = model.Lods[lodIndex];
            var transparent = cached.TransparentByLod[lodIndex];
            foreach (var part in lod.Parts)
            {
                if (part.IndexCount == 0)
                    continue;

                var materialFlags = SceneActors.GetMaterialFlags(actor, part.MaterialName);
                var visible = (materialFlags & RenderFlags.Visible) != 0;

                if (part.Technique.IsTransparent())
                {
                    if (visible && part.Transparent != null && !cached.Skinned &&
                        lod.Vertices is { DeviceAddress: not 0 } &&
                        lod.Indices is { DeviceAddress: not 0 })
                        transparent.Add(new CachedTransparentPart { Lod = lod, Part = part });
                    continue;
                }

                if (!IsOpaque(part.Technique))
                    continue;

                if (partIndex >= end)
                {
                    forceCacheRebuild = true;
                    return;
                }

                var previous = cachedParts[partIndex];
                var rebuilt = BuildGpuPart(actor, part, lod, instanced, materialFlags, visible);
                // Shadow casters only change with visibility or the alpha mask (colour/emissive updates of status
                // lights and screens happen every frame and must not re-render the cached static shadows).
                if (previous.IndexCount != rebuilt.IndexCount || previous.Material.Alphamask != rebuilt.Material.Alphamask ||
                    ((previous.Material.Flags ^ rebuilt.Material.Flags) & DrawMaterial.AlphaMasked) != 0)
                    shadowRelevantChange = true;
                cachedParts[partIndex++] = rebuilt;
            }
        }

        if (partIndex != end)
        {
            forceCacheRebuild = true;
            return;
        }

        var transparentListsChanged = !TransparentListsMatch(cached);
        var transparentTexturesChanged = !ReferenceEquals(cached.TransparentTextureChanges, actor.TextureChanges) ||
                                         cached.TransparentTextureChangeCount != (actor.TextureChanges?.Count ?? 0);
        cached.TransparentTextureChanges = actor.TextureChanges;
        cached.TransparentTextureChangeCount = actor.TextureChanges?.Count ?? 0;
        // (The signature holds one null per LOD, so a longer one means the actor had transparent parts.)
        if (transparentListsChanged ||
            (transparentTexturesChanged && transparentSignature.Count > cached.TransparentByLod.Length))
            transparentGpuDirty = true;

        var hasTransparent = false;
        foreach (var list in cached.TransparentByLod)
        {
            if (list.Count > 0)
            {
                hasTransparent = true;
                break;
            }
        }

        if (hasTransparent != cached.HasTransparent)
        {
            cached.HasTransparent = hasTransparent;
            if (hasTransparent)
            {
                if (!transparentActors.Contains(cached))
                    transparentActors.Add(cached);
            }
            else
            {
                transparentActors.Remove(cached);
            }
        }

        MarkPartsDirty(cached.PartStart, end);
        if (shadowRelevantChange)
            InvalidateStaticShadows();
    }

    // In-place part changes: each slot re-copies only the touched range on its next upload.
    private void MarkPartsDirty(int start, int end)
    {
        if (start >= end)
            return;
        foreach (var ranges in slotDirtyRanges)
        {
            if (ranges.Count > 0)
            {
                var last = ranges[ranges.Count - 1];
                if (start <= last.End && end >= last.Start)
                {
                    ranges[ranges.Count - 1] = (Math.Min(start, last.Start), Math.Max(end, last.End));
                    continue;
                }
            }
            if (ranges.Count >= MaxDirtyRanges)
            {
                // Too many scattered changes: collapse to one span (the old behaviour).
                var min = start;
                var max = end;
                foreach (var range in ranges)
                {
                    min = Math.Min(min, range.Start);
                    max = Math.Max(max, range.End);
                }
                ranges.Clear();
                ranges.Add((min, max));
                continue;
            }
            ranges.Add((start, end));
        }
    }

    private void UpdateDirtyMaterials(SceneActors actors)
    {
        if (cachedActors.Count == 0)
        {
            actors.ClearMaterialDirty();
            return;
        }

        var watch = Stopwatch.StartNew();

        // Textures finish decoding asynchronously. Part records store bindless slot indices, so a
        // part built while a texture was still loading keeps the placeholder forever unless the
        // material is rebuilt. Refresh all cached materials (budgeted) when new textures appear.
        if (!allMaterialRefresh && textures.ReadyGeneration != materialTextureGeneration)
        {
            allMaterialRefresh = true;
            allMaterialRefreshIndex = 0;
            allMaterialTargetGeneration = textures.ReadyGeneration;
        }

        if (allMaterialRefresh)
        {
            while (allMaterialRefreshIndex < cachedActors.Count &&
                   watch.Elapsed.TotalMilliseconds < 2.0)
            {
                RefreshActorMaterial(cachedActors[allMaterialRefreshIndex++]);
            }

            if (allMaterialRefreshIndex >= cachedActors.Count)
            {
                allMaterialRefresh = false;
                allMaterialRefreshIndex = 0;
                materialTextureGeneration = allMaterialTargetGeneration;
            }
        }

        var processed = 0;
        foreach (var actor in actors.MaterialDirtyActorSpan)
        {
            if (forceCacheRebuild || watch.Elapsed.TotalMilliseconds >= 2.0)
                break;

            processed++;
            if (!cachedByActor.TryGetValue(actor.Id, out var indices))
                continue;

            foreach (var index in indices)
            {
                RefreshActorMaterial(cachedActors[index]);
                // Ray-traced reflection hits read the actor's emissive state from the BLAS table: refresh the entry
                // here (event-driven) instead of re-reading every actor's overrides every frame.
                if (index < blasTable.Length && blasTable[index].Blas != 0)
                {
                    blasTable[index].Emissive = ActorEmissive(cachedActors[index].Actor);
                    blasTableVersion++;
                    // Texture overrides may have changed (screens, skins): re-resolve its RT material variant at the
                    // next periodic refresh (actors with final overrides leave that list).
                    if (cachedActors[index].Actor.TextureChanges is { Count: > 0 } && !rtVariantActors.Contains(index))
                        rtVariantActors.Add(index);
                }
            }
        }

        actors.TrimMaterialDirty(processed);
    }

    // Marks an actor's cached records invisible without touching the part buffer. The parts stay
    // until a compaction pass; this makes removals and model replacements O(1).
    private void KillCachedActor(SceneActor actor)
    {
        removedMerged.Add(actor.Id);
        if (!cachedByActor.TryGetValue(actor.Id, out var indices))
            return;

        foreach (var index in indices)
        {
            if (HasBlockCubeJob(index))
                cubeJobsDirty = true;
            actorStates[index].Flags &= ~GpuSceneActor.Visible;
            cachedActors[index].Dead = true;
            transparentActors.Remove(cachedActors[index]);
            transparentGpuDirty = true;
        }

        cachedByActor.Remove(actor.Id);
    }

    private void ProcessRemovedActors(SceneActors actors)
    {
        var removed = actors.RemovedActorIds;
        if (removed.Count == 0)
            return;

        var watch = Stopwatch.StartNew();
        var processed = 0;
        foreach (var id in removed)
        {
            if (watch.Elapsed.TotalMilliseconds >= 2.0)
                break;

            processed++;
            removedMerged.Add(id);
            if (cachedByActor.TryGetValue(id, out var indices))
            {
                foreach (var index in indices)
                {
                    // A dynamic record is not in the static shadow layers: nothing to re-bake when it goes away.
                    if (!cachedActors[index].Dynamic)
                        InvalidateStaticShadows(actorStates.Peek(index).Bounds);
                    if (HasBlockCubeJob(index))
                        cubeJobsDirty = true;
                    actorStates[index].Flags &= ~GpuSceneActor.Visible;
                    cachedActors[index].Dead = true;
                    transparentActors.Remove(cachedActors[index]);
                    transparentGpuDirty = true;
                }
                cachedByActor.Remove(id);
            }

            RemoveById(directActors, directActorSet, id);
            RemoveById(deferredActors, deferredActorSet, id);
        }

        actors.TrimRemovedActors(processed);
    }

    private void ProcessRecreatedActors(SceneActors actors)
    {
        var recreated = actors.RecreatedActors;
        if (recreated.Count == 0)
            return;

        var watch = Stopwatch.StartNew();
        var processed = 0;
        var changed = false;
        foreach (var actor in recreated)
        {
            if (watch.Elapsed.TotalMilliseconds >= 3.0)
                break;

            processed++;
            KillCachedActor(actor);
            if (AddActorToCache(actors, actor))
            {
                changed = true;
            }
            else if (!string.IsNullOrEmpty(actor.Model) && models.Get(actor.Model) == null)
            {
                // The replacement model is still loading; retry when the model version changes.
                AddDeferredActor(actor);
            }
        }

        actors.TrimRecreatedActors(processed);
        // Killed records only change actor state; new records are appended (see UploadPartData).
        if (changed)
            cachedPartCount = cachedParts.Count;
        if (processed > 0)
            InvalidateStaticShadows();
    }

    // Uploads the persistent part/range/LOD-state data to the current frame slot's buffers. Only
    // the slot whose fence was waited on is written, so the other in-flight slot is untouched.
    // cacheVersion (reset/rebuild) and partsVersion (in-place material refresh) force a full copy;
    // otherwise records appended since the slot's last upload are copied (incremental world loads
    // append every frame, and a full copy of ~200k parts would cost several ms each time).
    private void UploadPartData(int frameSlot)
    {
        if (cachedPartCount == 0)
            return;

        var full = slotCacheVersion[frameSlot] != cacheVersion;
        var partsFull = full || slotPartsVersion[frameSlot] != partsVersion;
        var dirtyRanges = slotDirtyRanges[frameSlot];
        if (!partsFull && slotPartCount[frameSlot] == cachedPartCount && dirtyRanges.Count == 0 &&
            slotRangeCount[frameSlot] == cachedRanges.Count && slotActorCount[frameSlot] == cachedActors.Count)
            return;

        var partFrom = partsFull ? 0 : slotPartCount[frameSlot];
        if (EnsureSlotBuffer(partBuffers, frameSlot, (ulong)cachedPartCount * GpuScenePart.Size))
            partFrom = 0;
        var parts = CollectionsMarshal.AsSpan(cachedParts);
        var mapped = new Span<GpuScenePart>(partBuffers[frameSlot].Mapped, cachedPartCount);
        parts.Slice(partFrom, cachedPartCount - partFrom).CopyTo(mapped.Slice(partFrom));
        foreach (var (rangeStart, rangeEnd) in dirtyRanges)
        {
            var copyEnd = Math.Min(Math.Min(rangeEnd, partFrom), cachedPartCount);
            if (rangeStart < copyEnd)
                parts.Slice(rangeStart, copyEnd - rangeStart).CopyTo(mapped.Slice(rangeStart));
        }
        dirtyRanges.Clear();

        var rangeFrom = full ? 0 : slotRangeCount[frameSlot];
        if (EnsureSlotBuffer(rangeBuffers, frameSlot, (ulong)(cachedRanges.Count * sizeof(GpuLodRange))))
            rangeFrom = 0;
        CollectionsMarshal.AsSpan(cachedRanges).Slice(rangeFrom, cachedRanges.Count - rangeFrom).CopyTo(
            new Span<GpuLodRange>(rangeBuffers[frameSlot].Mapped, cachedRanges.Count).Slice(rangeFrom));

        var actorFrom = full ? 0 : slotActorCount[frameSlot];
        if (EnsureSlotBuffer(lodStateBuffers, frameSlot, (ulong)(cachedActors.Count * sizeof(uint))))
            actorFrom = 0;
        var states = new Span<uint>(lodStateBuffers[frameSlot].Mapped, cachedActors.Count);
        for (var i = actorFrom; i < cachedActors.Count; i++)
            states[i] = (uint)Math.Clamp(cachedActors[i].Actor.Lod, 0, cachedActors[i].Model.LodCount - 1);

        slotCacheVersion[frameSlot] = cacheVersion;
        slotPartsVersion[frameSlot] = partsVersion;
        slotPartCount[frameSlot] = cachedPartCount;
        slotRangeCount[frameSlot] = cachedRanges.Count;
        slotActorCount[frameSlot] = cachedActors.Count;
    }

    // Grows a per-slot host-visible buffer with 50% headroom (incremental loads grow it every frame).
    // Returns true when a new buffer was created, i.e. its contents must be written from the start.
    private bool EnsureSlotBuffer(GpuBuffer[] buffers, int frameSlot, ulong bytes)
    {
        bytes = Math.Max(bytes, 256);
        if (buffers[frameSlot] != null && buffers[frameSlot].Size >= bytes)
            return false;

        buffers[frameSlot]?.Dispose();
        buffers[frameSlot] = GpuBuffer.Create(context, bytes + bytes / 2, VkBufferUsageFlags.StorageBuffer,
            hostVisible: true, deviceLocalPreferred: true);
        return true;
    }

    private void EnsureActorStateCapacity(int count)
    {
        if (actorStates.Length >= count)
            return;

        var capacity = Math.Max(count, Math.Max(1024, actorStates.Length * 2));
        actorStates.Resize(capacity);
        Array.Resize(ref actorWorlds, capacity);
    }

    // Set by ProcessCreatedActors while a few actors appear in an already populated scene.
    private bool addAsDynamic;

    private void AddCachedActor(SceneActors actors, SceneActor actor, GpuModel model, uint rangeBase,
        int staticIndex, List<CachedTransparentPart>[] transparentByLod, bool hasTransparent,
        int partStart, int partCount, bool skinned)
    {
        var index = cachedActors.Count;
        var cached = new CachedActor
        {
            Actor = actor,
            Model = model,
            RangeBase = rangeBase,
            LodStateIndex = (uint)index,
            StaticIndex = staticIndex,
            TransparentByLod = transparentByLod,
            HasTransparent = hasTransparent,
            PartStart = partStart,
            PartCount = partCount,
            Skinned = skinned,
        };

        cached.Environment = IsEnvironmentModel(actor.Model);
        if (addAsDynamic)
        {
            // Created while the scene is running (missiles, debris, a block just built): it will move or vanish soon;
            // baking it into the static shadow layers would re-render them twice (on creation, on removal).
            cached.Dynamic = true;
            cached.DynamicSince = frameIndex;
            cached.LastChangeFrame = frameIndex;
            dynamicCached.Add(index);
        }
        cachedActors.Add(cached);
        if (skinned)
            skinnedCached.Add(index);
        EnsureActorStateCapacity(index + 1);
        var stateStart = Stopwatch.GetTimestamp();
        BuildActorState(actors, cached, index);
        rebuildStateTicks += Stopwatch.GetTimestamp() - stateStart;

        if (hasTransparent)
        {
            transparentActors.Add(cached);
            transparentGpuDirty = true;
        }

        if (!cachedByActor.TryGetValue(actor.Id, out var indices))
            cachedByActor[actor.Id] = indices = new List<int>(1);
        indices.Add(index);
    }

    // Appends one actor to the persistent cache. Skinned actors are cached too; the culling
    // shader overrides their vertex pointer with the skinning pass output.
    private bool AddActorToCache(SceneActors actors, SceneActor actor)
    {
        // A queued actor can be removed before the budgeted created list reaches it; caching it would
        // leave a ghost record and block a new actor that reuses the ID.
        if (actor.Removed || cachedByActor.ContainsKey(actor.Id))
            return false;

        // VULKAN_TEST_NO_TURRETS=1 (measurement only): leave turret models out of the scene to cost the set of
        // continuously updated actors.
        if (testNoTurrets && actor.Model != null && actor.Model.Contains("Turret", StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrEmpty(actor.Model))
        {
            AddDirectActor(actor);
            return false;
        }

        var model = models.Get(actor.Model);
        if (model == null || model.LodCount == 0)
        {
            AddDirectActor(actor);
            return false;
        }

        var skinnedModel = false;
        foreach (var lod in model.Lods)
            skinnedModel |= lod.Skinned;

        // Keep skinned actors hidden from the forward/main view on the direct path so the
        // first-person self actor is not resurrected by the static fallback.
        if (skinnedModel &&
            (actor.Flags & (RenderFlags.SkipInMainView | RenderFlags.SkipInForward)) != 0)
        {
            AddDirectActor(actor);
            return false;
        }

        var rangeBase = (uint)cachedRanges.Count;
        var partStart = cachedParts.Count;
        var transparentByLod = new List<CachedTransparentPart>[model.LodCount];

        for (var lodIndex = 0; lodIndex < model.LodCount; lodIndex++)
        {
            var lod = model.Lods[lodIndex];
            var transparent = new List<CachedTransparentPart>();
            transparentByLod[lodIndex] = transparent;
            var firstPart = cachedParts.Count;

            foreach (var part in lod.Parts)
            {
                if (part.IndexCount == 0)
                    continue;

                var materialFlags = SceneActors.GetMaterialFlags(actor, part.MaterialName);
                var visible = (materialFlags & RenderFlags.Visible) != 0;

                if (part.Technique.IsTransparent())
                {
                    // Skinned transparent parts are not supported by the CPU transparent path yet;
                    // keep the previous behavior of not drawing them rather than drawing bind pose.
                    if (visible && part.Transparent != null && !skinnedModel)
                        transparent.Add(new CachedTransparentPart { Lod = lod, Part = part });
                    continue;
                }

                if (debugModelFilter != null && actor.Model != null &&
                    actor.Model.Contains(debugModelFilter, StringComparison.OrdinalIgnoreCase) &&
                    debugModelLogged.Add($"{actor.Model}|{lodIndex}|{part.MaterialName}"))
                    RenderLog.Info($"Model parts: {actor.Model} LOD {lodIndex}/{model.LodCount} material " +
                                   $"{part.MaterialName} technique {part.Technique} indices {part.IndexCount} " +
                                   $"visible {visible} drawn {IsOpaque(part.Technique)} alphamask " +
                                   $"{part.Alphamask?.Status.ToString() ?? "none"}");

                if (!IsOpaque(part.Technique))
                    continue;

                cachedParts.Add(BuildGpuPart(actor, part, lod, actor.HasInstances, materialFlags, visible));
            }

            cachedRanges.Add(new GpuLodRange
            {
                Start = (uint)firstPart,
                Count = (uint)(cachedParts.Count - firstPart),
            });
        }

        var hasTransparent = false;
        foreach (var list in transparentByLod)
        {
            if (list.Count > 0)
            {
                hasTransparent = true;
                break;
            }
        }

        var partCount = cachedParts.Count - partStart;
        var staticCount = actor.StaticMatrices?.Length ?? 0;
        if (debugInstances && loggedTreeBuilds < 4 && IsEnvironmentModel(actor.Model))
        {
            loggedTreeBuilds++;
            var parts = $"LOD0 parts {model.Lods[0].Parts.Length}";
            foreach (var part in model.Lods[0].Parts)
                parts += $" [{part.Technique} {part.IndexCount} idx]";
            RenderLog.Info($"Tree cache {actor.Model} ({actor.Id}): HasInstances {actor.HasInstances}, " +
                           $"instance buffer {actor.InstanceBufferId}, range {actor.InstanceStart}+{actor.InstanceCount}, " +
                           $"static {staticCount}, skinned {skinnedModel}, lods {model.LodCount}, {parts}");
        }
        if (staticCount > 0)
        {
            for (var staticIndex = 0; staticIndex < staticCount; staticIndex++)
            {
                AddCachedActor(actors, actor, model, rangeBase, staticIndex, transparentByLod,
                    hasTransparent, partStart, partCount, false);
            }
        }
        else
        {
            AddCachedActor(actors, actor, model, rangeBase, -1, transparentByLod,
                hasTransparent, partStart, partCount, skinnedModel);
        }

        if (directActorSet.Remove(actor))
            directActors.Remove(actor);
        return true;
    }

    // directActors/deferredActors keep their order (draw order, retry order) in the lists; the sets make
    // membership tests O(1). A full rebuild of a large world used to spend most of its time in List.Contains.
    private void AddDirectActor(SceneActor actor)
    {
        if (!actor.Removed && directActorSet.Add(actor))
            directActors.Add(actor);
    }

    private void AddDeferredActor(SceneActor actor)
    {
        if (!actor.Removed && deferredActorSet.Add(actor))
            deferredActors.Add(actor);
    }

    private static void RemoveById(List<SceneActor> list, HashSet<SceneActor> set, uint id)
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].Id != id)
                continue;
            set.Remove(list[i]);
            list.RemoveAt(i);
        }
    }

    private void ProcessCreatedActors(SceneActors actors)
    {
        var created = actors.CreatedActors;
        var modelsChanged = lastTriedModelVersion != models.Version;
        if (created.Count == 0 && deferredActors.Count == 0 && !modelsChanged)
            return;

        var changed = false;
        var staticAdded = false;
        var watch = Stopwatch.StartNew();
        addAsDynamic = resetStarted == 0 && created.Count <= 64 && cachedActors.Count > 256;
        // A world load queues thousands of actors at once; spend more per frame until the backlog is gone.
        var budgetMs = created.Count > 1000 ? 8.0 : 4.0;
        var processed = 0;
        for (var i = 0; i < created.Count; i++)
        {
            if (watch.Elapsed.TotalMilliseconds >= budgetMs)
                break;

            var actor = created[i];
            processed++;
            if (actor.Removed || cachedByActor.ContainsKey(actor.Id))
                continue;

            if (string.IsNullOrEmpty(actor.Model))
            {
                AddDirectActor(actor);
                continue;
            }

            var addStart = Stopwatch.GetTimestamp();
            if (AddActorToCache(actors, actor))
            {
                changed = true;
                staticAdded |= !addAsDynamic;
                var addMs = TicksToMs(Stopwatch.GetTimestamp() - addStart);
                if (addMs > 20 && slowActorReports++ < 10)
                    RenderLog.Warning($"Slow part-cache add: {addMs:0.0} ms for {actor.Model} ({actor.Id}): " +
                                      $"static {actor.StaticMatrices?.Length ?? 0}, instances {actor.InstanceCount} " +
                                      $"(buffer {actor.InstanceBufferId}), parts {cachedByActor[actor.Id].Count} records");
            }
            else if (models.Get(actor.Model) == null)
            {
                AddDeferredActor(actor);
            }
        }
        actors.TrimCreatedActors(processed);

        // Deferred models can become ready at any time; retry under the same budget.
        if (watch.Elapsed.TotalMilliseconds < budgetMs)
        {
            for (var i = deferredActors.Count - 1; i >= 0 && watch.Elapsed.TotalMilliseconds < budgetMs; i--)
            {
                var actor = deferredActors[i];
                if (actor.Removed || cachedByActor.ContainsKey(actor.Id))
                {
                    deferredActors.RemoveAt(i);
                    deferredActorSet.Remove(actor);
                    continue;
                }
                if (models.Get(actor.Model) == null)
                    continue;

                if (AddActorToCache(actors, actor))
                {
                    deferredActors.RemoveAt(i);
                    deferredActorSet.Remove(actor);
                    changed = true;
                    staticAdded |= !addAsDynamic;
                }
            }
        }
        lastTriedModelVersion = models.Version;

        // Appended records are uploaded incrementally by UploadPartData (count comparison).
        addAsDynamic = false;
        if (changed)
        {
            cachedPartCount = cachedParts.Count;
            if (staticAdded)
                InvalidateStaticShadows();
        }

        if (resetStarted != 0 && created.Count == 0)
        {
            RenderLog.Info($"Part cache incremental build finished in " +
                           $"{TicksToMs(Stopwatch.GetTimestamp() - resetStarted):F0} ms ({cachedActors.Count} actor records, " +
                           $"{cachedPartCount} parts, {deferredActors.Count} waiting for models)");
            resetStarted = 0;
        }
    }

    // Absolute (world-space) actor state. The culling compute subtracts the camera position, so
    // camera movement does not invalidate any record.
    private void BuildActorState(SceneActors actors, CachedActor cached, int index)
    {
        var actor = cached.Actor;
        var model = cached.Model;
        if (actor.HasInstances && !cached.InstancedListed)
        {
            cached.InstancedListed = true;
            instancedCached.Add(index);
        }

        // Translations relative to the render origin, subtracted in double (RenderOrigin): absolute float positions
        // ~280 km from the world origin step in 3 cm, so moving grids visibly vibrated.
        Matrix world;
        if (cached.StaticIndex >= 0)
        {
            world = actor.StaticMatrices[cached.StaticIndex];
            world.Translation += (Vector3)(actor.StaticTranslation - renderOrigin);
        }
        else
        {
            world = BuildWorld(actors.GetWorldMatrix(actor), actor.Scale, renderOrigin);
        }
        actorWorlds[index] = world;

        var worldT = Matrix.Transpose(world);
        var localBounds = actor.LocalAabb ?? model.Bounds;

        var visible = actor.Visible && (actor.Flags & (RenderFlags.SkipInMainView | RenderFlags.SkipInForward)) == 0;
        var instances = (InstanceBuffer)null;
        var instanceStart = 0;
        var instanceCount = 1;
        var instanceAddress = 0ul;
        if (actor.HasInstances)
        {
            instances = instanceBuffers.Get(actor.InstanceBufferId);
            if (instances?.Buffer == null ||
                (instances.Type != MyRenderInstanceBufferType.Cube &&
                 instances.Type != MyRenderInstanceBufferType.Generic))
            {
                visible = false;
            }
            else
            {
                instanceStart = actor.InstanceStart;
                instanceCount = Math.Min(actor.InstanceCount, instances.Count - instanceStart);
                if (instanceCount <= 0)
                    visible = false;
                else
                    instanceAddress = instances.Buffer.DeviceAddress;
            }
        }

        var instanceRevision = instances?.Revision ?? -1;
        if (cached.InstanceRevision != instanceRevision)
        {
            cached.InstanceRevision = instanceRevision;
            cached.InstanceRevisionFrame = frameIndex;
        }
        cached.SourceInstanceStart = instanceStart;
        cached.SourceInstanceCount = instanceCount;

        // Environment sectors: derive the bounds from the actual instance matrices. The bounds in
        // SetInstanceBuffer are not updated for every tree model, and the fallback model bounds sit
        // at the sector origin, so the whole sector would vanish when that origin is off-screen.
        var boundsStart = Stopwatch.GetTimestamp();
        if (instances?.Type == MyRenderInstanceBufferType.Generic && instanceCount > 0 &&
            instanceBuffers.TryGetGenericBounds(actor.InstanceBufferId, instanceStart, instanceCount,
                model.Bounds, out var instanceBounds))
        {
            localBounds = instanceBounds;
        }
        rebuildBoundsTicks += Stopwatch.GetTimestamp() - boundsStart;

        // Single rigid models are tested with their exact box (Culling.slang actorBoxAxes).
        var hasBox = !actor.HasInstances && !cached.Deforms;
        if (hasBox)
            localBounds = model.GeometryBounds;
        var center = Vector3.Transform(localBounds.Center, world);
        var half = (localBounds.Max - localBounds.Min) * 0.5f;
        var radius = BoxRadius(half, world);

        var lodCount = Math.Min(model.LodCount, 8);
        Vector4 lodDistances0 = default;
        Vector4 lodDistances1 = default;
        for (var i = 0; i < lodCount - 1 && i < 8; i++)
        {
            var threshold = i < model.LodDistances.Length ? model.LodDistances[i] : 0f;
            if (i < 4)
                lodDistances0[i] = threshold;
            else
                lodDistances1[i - 4] = threshold;
        }

        var flags = (actor.Flags & RenderFlags.NoBackFaceCulling) != 0 || (!NoTwoSidedMask && model.HasTwoSidedMaskedPart)
            ? GpuSceneActor.NoBackFaceCulling : 0u;
        if (instances?.Type == MyRenderInstanceBufferType.Generic)
            flags |= GpuSceneActor.GenericInstances;
        if ((actor.Flags & RenderFlags.DrawOutsideViewDistance) != 0)
            flags |= GpuSceneActor.DrawOutsideViewDistance;
        if (visible)
            flags |= GpuSceneActor.Visible;
        // Not for grid cells (2026-12-17): with the flag set here they did not count as block actors (CarryCubeJob), so
        // per-block culling depended on a lucky job rebuild while loading and every moving cell rebuilt all jobs.
        if (cached.Deforms)
            flags |= GpuSceneActor.Skinned;
        if (cached.Dynamic)
            flags |= GpuSceneActor.Dynamic;
        else if (cached.DemotePendingMask != 0)
            flags |= GpuSceneActor.DemotePending;
        if (cached.Environment)
            flags |= GpuSceneActor.Environment;

        if (debugInstances && loggedTreeStates < 30 && IsEnvironmentModel(actor.Model))
        {
            loggedTreeStates++;
            RenderLog.Info($"Tree state {actor.Model} ({actor.Id}): visible {visible}, flags 0x{flags:X}, " +
                           $"instances {instanceAddress:X} {instanceStart}+{instanceCount}, " +
                           $"buffer {instances?.Id}/{instances?.Type}/{instances?.Count}, " +
                           $"world {world.Translation}, bounds {center} r {radius}");
            // Tree orientation check: decoded instance up (local Y through the instance and sector
            // rotation) against the planet up at the instance. The shader must not need re-levelling.
            if (instances?.Type == MyRenderInstanceBufferType.Generic && instanceCount > 0)
            {
                for (var k = 0; k < Math.Min(instanceCount, 3); k++)
                {
                    if (!instanceBuffers.TryGetGenericInstanceMatrix(actor.InstanceBufferId, instanceStart + k,
                            out var local))
                        continue;
                    var instanceWorld = local * world;
                    var gravity = Sandbox.Game.GameSystems.MyGravityProviderSystem
                        .CalculateNaturalGravityInPoint((Vector3D)instanceWorld.Translation + renderOrigin);
                    if (gravity.LengthSquared() < 1e-6f)
                        continue;
                    var planetUp = -Vector3.Normalize(gravity);
                    var up = Vector3.Normalize(instanceWorld.Up);
                    var angle = MathHelper.ToDegrees(MathF.Acos(Math.Clamp(Vector3.Dot(up, planetUp), -1f, 1f)));
                    RenderLog.Info($"Tree tilt {actor.Model} instance {instanceStart + k}: {angle:F1} deg " +
                                   $"(instance up {up}, planet up {planetUp}, scale {instanceWorld.Up.Length():F2})");
                }
            }
        }

        // TAA motion: the record's previous world is what it had before this rebuild (new records: current).
        var oldState = actorStates.Peek(index);
        // After a render-origin shift the old rows are in the previous origin's space: no motion for that frame.
        var hadState = !rebasingOrigin && (oldState.World0 != Vector4.Zero || oldState.World1 != Vector4.Zero);
        var newWorld0 = new Vector4(worldT.M11, worldT.M12, worldT.M13, worldT.M14);
        var newWorld1 = new Vector4(worldT.M21, worldT.M22, worldT.M23, worldT.M24);
        var newWorld2 = new Vector4(worldT.M31, worldT.M32, worldT.M33, worldT.M34);
        actorStates[index] = new GpuSceneActor
        {
            PrevWorld0 = hadState ? oldState.World0 : newWorld0,
            PrevWorld1 = hadState ? oldState.World1 : newWorld1,
            PrevWorld2 = hadState ? oldState.World2 : newWorld2,
            World0 = new Vector4(worldT.M11, worldT.M12, worldT.M13, worldT.M14),
            World1 = new Vector4(worldT.M21, worldT.M22, worldT.M23, worldT.M24),
            World2 = new Vector4(worldT.M31, worldT.M32, worldT.M33, worldT.M34),
            BoxHalf = hasBox ? new Vector4(half, 0f) : default,
            ColorMaskHsv = new Vector4(actor.ColorMaskHsv, actor.Dithering), // w: dithering/hologram (Model.slang)
            Bounds = new Vector4(center, radius),
            Origin = new Vector4(world.Translation, actor.Scale),
            LodDistances0 = lodDistances0,
            LodDistances1 = lodDistances1,
            Instances = instanceAddress,
            SkinnedVertices = 0,
            InstanceStart = (uint)instanceStart,
            InstanceCount = (uint)instanceCount,
            Flags = flags,
            RangeBase = cached.RangeBase,
            LodStateIndex = cached.LodStateIndex,
            LodCount = (uint)lodCount,
            ForcedLod = 0,
            MaxViewDistance = (actor.Flags & RenderFlags.DrawOutsideViewDistance) != 0
                ? float.MaxValue
                : actor.MaxViewDistance,
        };
        CarryCubeJob(oldState, ref actorStates[index]);
    }

    // Distance from the centre of a transformed box to its farthest corner. (The half diagonal of the world-aligned box
    // around it, used until 2026-12-17, is up to 1.7x larger for a rotated grid.)
    private static float BoxRadius(Vector3 half, in Matrix world)
    {
        var x = new Vector3(world.M11, world.M12, world.M13) * half.X;
        var y = new Vector3(world.M21, world.M22, world.M23) * half.Y;
        var z = new Vector3(world.M31, world.M32, world.M33) * half.Z;
        var squared = Math.Max(Math.Max((x + y + z).LengthSquared(), (x + y - z).LengthSquared()),
            Math.Max((x - y + z).LengthSquared(), (x - y - z).LengthSquared()));
        return MathF.Sqrt(squared);
    }

    // VULKAN_DEBUG_INSTANCES=1 (at capture time): environment instances as the GPU records place them (cached
    // world + instance data), flagged when the record no longer matches the live actor for its ID.
    public void LogCachedGenericNear(SceneActors actors, Vector3D cameraPosition, float maxDistance)
    {
        var lines = 0;
        var stale = 0;
        for (var i = 0; i < cachedActors.Count; i++)
        {
            var cached = cachedActors[i];
            if (cached.Dead || !cached.Actor.HasInstances)
                continue;
            var actor = cached.Actor;
            var live = actors.Find(actor.Id);
            var isStale = actor.Removed || !ReferenceEquals(live, actor);
            if (isStale)
                stale++;
            var buffer = instanceBuffers.Get(actor.InstanceBufferId);
            if (buffer?.GenericData == null)
                continue;
            var world = actorWorlds[i];
            var end = Math.Min(cached.SourceInstanceStart + cached.SourceInstanceCount, buffer.GenericData.Length);
            for (var k = cached.SourceInstanceStart; k < end; k++)
            {
                if (!instanceBuffers.TryGetGenericInstanceMatrix(actor.InstanceBufferId, k, out var local) ||
                    local.Up.LengthSquared() < 1e-6f)
                    continue;
                var position = (Vector3D)Vector3.Transform(local.Translation, world) + renderOrigin;
                var distance = (position - cameraPosition).Length();
                if (distance > maxDistance || lines++ > 100)
                    continue;
                RenderLog.Info($"GPU record instance: {actor.Model} record {i} actor {actor.Id} stale {isStale} " +
                               $"(removed {actor.Removed}, live {(live == null ? "none" : live.Model)}) visible " +
                               $"{(actorStates.Peek(i).Flags & GpuSceneActor.Visible) != 0} buffer {actor.InstanceBufferId} [{k}] " +
                               $"distance {distance:F1} record world {world.Translation}");
            }
        }
        RenderLog.Info($"GPU records: {cachedActors.Count}, stale alive records {stale}");
    }

    // Refreshes only records the game changed plus actors whose instance buffer was replaced.
    // ---- Occlusion feedback for the update throttle ----------------------------------------------------------------
    // The GPU occlusion pass leaves one visibility word per actor record. A copy of it is read back (3 frames late, per
    // frame slot) so the CPU knows which actors have not been seen for a while (behind the hull, outside the frustum).
    private readonly GpuBuffer[] visibilityReadback = new GpuBuffer[FrameLoop.FramesInFlight];
    private readonly uint[] readbackCount = new uint[FrameLoop.FramesInFlight];
    private readonly long[] readbackCacheVersion = new long[FrameLoop.FramesInFlight];
    private long[] actorLastSeen = [];
    private long lastSeenCacheVersion = -1;
    private const long SeenWindowFrames = 20;

    private void ReadVisibilityFeedback(int frameSlot)
    {
        if (lastSeenCacheVersion != cacheVersion || actorLastSeen.Length < cachedActors.Count)
        {
            // Records were rebuilt (or added): nothing is known yet, treat them as just seen.
            var grown = new long[Math.Max(cachedActors.Count + cachedActors.Count / 4, 1024)];
            Array.Fill(grown, frameIndex);
            if (lastSeenCacheVersion == cacheVersion)
                actorLastSeen.AsSpan().CopyTo(grown);
            actorLastSeen = grown;
            lastSeenCacheVersion = cacheVersion;
        }
        var buffer = visibilityReadback[frameSlot];
        var count = readbackCount[frameSlot];
        readbackCount[frameSlot] = 0;
        if (buffer == null || count == 0 || readbackCacheVersion[frameSlot] != cacheVersion)
            return;
        var visible = new ReadOnlySpan<uint>(buffer.Mapped, (int)Math.Min(count, (uint)actorLastSeen.Length));
        for (var i = 0; i < visible.Length; i++)
        {
            if (visible[i] != 0)
                actorLastSeen[i] = frameIndex;
        }
    }

    // VULKAN_TRI_REPORT=1: every 5 s, the models with the most forward triangles among the actors seen last frame
    // (GPU-selected LOD x instances; grid-cell block lists excluded, they are culled per block). Finds which models
    // dominate the opaque pass's triangle count.
    private static readonly bool TriangleReport = Environment.GetEnvironmentVariable("VULKAN_TRI_REPORT") == "1";
    private long triangleReportTime;

    private void LogTriangleReport(int frameSlot)
    {
        if (Environment.TickCount64 - triangleReportTime < 5000 || lodStateBuffers[frameSlot] == null)
            return;
        triangleReportTime = Environment.TickCount64;
        var count = Math.Min(cachedActors.Count, (int)(lodStateBuffers[frameSlot].Size / sizeof(uint)));
        var states = new ReadOnlySpan<uint>(lodStateBuffers[frameSlot].Mapped, count);
        var byModel = new Dictionary<string, (long Triangles, int Actors, long Lod0)>();
        var lodTriangles = new long[8];
        long total = 0;
        for (var i = 0; i < count && i < actorLastSeen.Length; i++)
        {
            var cached = cachedActors[i];
            if (cached.Dead || cached.Model == null || frameIndex - actorLastSeen[i] > 1)
                continue;
            ref readonly var state = ref actorStates.Peek(i);
            if (state.CubeJob != 0)
                continue;
            var lod = (int)Math.Min(states[i], (uint)Math.Max(cached.Model.LodCount - 1, 0));
            var gpuLod = cached.Model.Lods[lod];
            if (gpuLod?.Parts == null)
                continue;
            long triangles = 0;
            foreach (var part in gpuLod.Parts)
                triangles += part.IndexCount / 3;
            triangles *= Math.Max(state.InstanceCount, 1u);
            total += triangles;
            lodTriangles[Math.Min(lod, 7)] += triangles;
            var name = Path.GetFileNameWithoutExtension(cached.Model.Name ?? "?");
            byModel.TryGetValue(name, out var entry);
            byModel[name] = (entry.Triangles + triangles, entry.Actors + 1, entry.Lod0 + (lod == 0 ? triangles : 0));
        }
        var top = byModel.OrderByDescending(e => e.Value.Triangles).Take(12)
            .Select(e => $"{e.Key} {e.Value.Triangles / 1000:N0}k ({e.Value.Actors} actors, LOD0 {e.Value.Lod0 / 1000:N0}k)");
        RenderLog.Info($"Triangle report (seen actors, no grid cells): {total / 1000:N0}k; by LOD " +
                       string.Join(" ", lodTriangles.Select((t, l) => $"{l}:{t / 1000:N0}k")) + "; top: " + string.Join(", ", top));
    }

    private void RecordVisibilityReadback(VkCommandBuffer commands)
    {
        if (lastActorCount == 0 || visibilityBuffer == null || noUpdateThrottle)
            return;
        var bytes = (ulong)lastActorCount * 4;
        var buffer = visibilityReadback[lastFrameSlot];
        if (buffer == null || buffer.Size < bytes)
        {
            buffer?.Dispose();
            buffer = visibilityReadback[lastFrameSlot] = GpuBuffer.Create(context, bytes + bytes / 2,
                VkBufferUsageFlags.TransferDst, hostVisible: true, hostCached: true);
        }
        var api = context.Device.Api;
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ComputeShader,
            srcAccessMask = VkAccessFlags2.ShaderWrite,
            dstStageMask = VkPipelineStageFlags2.Transfer,
            dstAccessMask = VkAccessFlags2.TransferRead,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        api.vkCmdPipelineBarrier2(commands, &dependency);
        var region = new VkBufferCopy { size = bytes };
        api.vkCmdCopyBuffer(commands, visibilityBuffer.Handle, buffer.Handle, 1, &region);
        readbackCount[lastFrameSlot] = lastActorCount;
        readbackCacheVersion[lastFrameSlot] = cacheVersion;
    }

    private const long ThrottleFrames = 4;
    private const long ThrottleAfterFrames = 90; // continuously dynamic this long = constantly moving
    private const float ThrottleMinDistance = 30f;
    private static readonly bool noUpdateThrottle = Environment.GetEnvironmentVariable("VULKAN_NO_UPDATE_THROTTLE") == "1";
    private readonly Dictionary<SceneActor, long> throttledDirty = new();
    private readonly List<SceneActor> dueScratch = [];
    private readonly int[] throttleStats = new int[4]; // near/unseen, far/unseen, near/seen, far/seen (debug)

    // Rebuilds the cached GPU records of one changed actor (and demotes it into the dynamic shadow set when needed).
    private void ApplyDirtyActor(SceneActors actors, SceneActor actor)
    {
        if (actor.Removed || !cachedByActor.TryGetValue(actor.Id, out var indices))
            return;

        foreach (var index in indices)
        {
            var cached = cachedActors[index];
            if (debugActorDirty)
            {
                var name = actor.Model ?? "?";
                dirtyModelCounts[name] = dirtyModelCounts.GetValueOrDefault(name) + 1;
            }
            cached.LastChangeFrame = frameIndex;
            if (!cached.Dynamic)
            {
                BecomeDynamic(cached, index, actorStates.Peek(index).Bounds);
                BuildActorState(actors, cached, index);
                continue;
            }
            var buildStart = debugActorDirty ? Stopwatch.GetTimestamp() : 0;
            BuildActorState(actors, cached, index);
            if (debugActorDirty)
            {
                buildTicks += Stopwatch.GetTimestamp() - buildStart;
                buildCalls++;
            }
        }
    }

    // VULKAN_TEST_MOVING_CELLS=<n> (measurement only): the first n grid cells count as moved every frame, as in a flying
    // ship, without needing somebody at the controls.
    private static readonly int testMovingCells =
        int.TryParse(Environment.GetEnvironmentVariable("VULKAN_TEST_MOVING_CELLS"), out var movingCells) ? movingCells : 0;

    private void UpdateDirtyActorStates(SceneActors actors)
    {
        if (testMovingCells > 0 && frameIndex > 600)
        {
            var left = testMovingCells;
            foreach (var index in instancedCached)
            {
                var cached = cachedActors[index];
                if (cached.Dead || (actorStates.Peek(index).Flags & GpuSceneActor.GenericInstances) != 0)
                    continue;
                ApplyDirtyActor(actors, cached.Actor);
                if (--left == 0)
                    break;
            }
        }
        if (cachedActors.Count == 0)
        {
            actors.ClearDirty();
            actors.ClearMovedRoots();
            return;
        }

        if (instanceRevisionSeen != instanceBuffers.Revision)
        {
            instanceRevisionSeen = instanceBuffers.Revision;
            instanceRescans++;
            for (var i = 0; i < cachedActors.Count; i++)
            {
                var cached = cachedActors[i];
                if (cached.Dead || !cached.Actor.HasInstances)
                    continue;
                // Rebuilding every instanced actor for any instance buffer upload is expensive:
                // tree sectors alone hold tens of thousands of instances. Only rebuild actors
                // whose own buffer changed.
                var buffer = instanceBuffers.Get(cached.Actor.InstanceBufferId);
                if (buffer?.Revision == cached.InstanceRevision)
                    continue;
                BuildActorState(actors, cached, i);
                // Block added/removed/damaged (cube instance buffers) changes static casters; environment
                // instances are dynamic casters anyway.
                if ((actorStates.Peek(i).Flags & GpuSceneActor.GenericInstances) == 0)
                    InvalidateStaticShadows();
            }
        }

        if (SceneActors.TestFlight && frameIndex > 600)
            actors.SimulateFlight();
        var watch = Stopwatch.StartNew();
        // Updates held back for far, off-screen, constantly moving actors (below) come due every few frames.
        if (throttledDirty.Count > 0)
        {
            dueScratch.Clear();
            foreach (var (held, due) in throttledDirty)
            {
                if (due <= frameIndex)
                    dueScratch.Add(held);
            }
            foreach (var held in dueScratch)
            {
                throttledDirty.Remove(held);
                ApplyDirtyActor(actors, held);
            }
        }

        // Relevance test for the throttle: last frame's camera position (render-origin relative) and the GPU occlusion
        // feedback (ReadVisibilityFeedback).
        var throttleActive = !noUpdateThrottle && lastCullCamera != null && lastCullCamera.HasValue;
        var throttleCamera = Vector3.Zero;
        if (throttleActive)
            throttleCamera = (Vector3)(lastCullCamera.Position - renderOrigin);

        movedRecordCount = slowMoveCount = 0;
        MoveSubtrees(actors);
        var subtreeMs = watch.Elapsed.TotalMilliseconds;
        postponedActors.Clear();
        foreach (var actor in actors.DirtyActorSpan)
        {
            if (actor.Removed || !cachedByActor.TryGetValue(actor.Id, out var indices))
                continue;
            // Anything that moves all the time (idle turrets, rotors) and is neither in view nor near cannot change a
            // visible pixel directly; its shadow and its ray-traced reflection/shadow contribution tolerate a few frames
            // of lag. Rebuild such records every ThrottleFrames instead of every frame (the game updates ~450 turret parts
            // per frame in the user's base).
            if (throttleActive && indices.Count > 0)
            {
                var first = cachedActors[indices[0]];
                // Only plain model actors: the occlusion feedback is not maintained for block-culled grids (their
                // visibility is decided per block) or instanced sectors, and a moving ship must never be throttled.
                ref readonly var firstState = ref actorStates.Peek(indices[0]);
                if (first.Dynamic && !first.Dead && firstState.Instances == 0 && firstState.CubeJob == 0 &&
                    (firstState.Flags & (GpuSceneActor.GenericInstances | GpuSceneActor.Skinned)) == 0 &&
                    (first.MoveEpisodes >= 2 || frameIndex - first.DynamicSince > ThrottleAfterFrames))
                {
                    var bounds = actorStates.Peek(indices[0]).Bounds;
                    var center = new Vector3(bounds.X, bounds.Y, bounds.Z) - throttleCamera;
                    var far = center.Length() - bounds.W > ThrottleMinDistance;
                    var seen = indices[0] >= actorLastSeen.Length || frameIndex - actorLastSeen[indices[0]] <= SeenWindowFrames;
                    if (debugActorDirty)
                        throttleStats[(far ? 1 : 0) + (seen ? 2 : 0)]++;
                    if (far && !seen)
                    {
                        throttledDirty.TryAdd(actor, frameIndex + ThrottleFrames);
                        continue;
                    }
                }
            }

            if (actor.OnlyMoved)
            {
                MoveSlowly(actors, actor);
                continue;
            }
            // Everything else (new visibility, colour, instances) may wait for a frame; the movement has no budget.
            if (watch.Elapsed.TotalMilliseconds - subtreeMs >= 2.0)
            {
                if (actor.AlsoMoved)
                    MoveSlowly(actors, actor);
                postponedActors.Add(actor);
                continue;
            }
            ApplyDirtyActor(actors, actor);
        }

        if (SceneActors.TestFlight)
            LogFlightStats(movedRecordCount, postponedActors.Count, watch.Elapsed.TotalMilliseconds, subtreeMs);
        actors.KeepDirty(postponedActors);
    }

    private readonly List<SceneActor> postponedActors = new();
    private readonly List<SceneActor> slowMoves = new(); // moved, but not by a worker (locked while the workers run)
    private int movedRecordCount, slowMoveCount;

    // Few threads: the game's own simulation and physics run beside the renderer.
    private static readonly System.Threading.Tasks.ParallelOptions MoveParallelism =
        new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 4, 1, 8) };

    // A moving ship moves all its blocks at once (the user's: ~21,000 records), in parallel and always in the same frame.
    // Until 2026-12-17 every block went through the full rebuild (ApplyDirtyActor) with its 2 ms budget: ~18,000 of them
    // stayed behind in every frame of a flight.
    private void MoveSubtrees(SceneActors actors)
    {
        if (actors.MovedRoots.Count == 0)
            return;
        // One work list over all moved grids: waiting for each grid in turn left most threads idle.
        const int batch = 128;
        slowMoves.Clear();
        moveBatches.Clear();
        foreach (var root in actors.MovedRoots)
        {
            if (actors.AncestorMoved(root))
                continue; // part of another moved subtree: every record must have one writer
            actors.GetWorldMatrix(root); // cached now: the workers below only read it
            MoveUnlessRebuilt(actors, root);
            var childIds = actors.ChildIds(root.Id);
            for (var from = 0; from < (childIds?.Count ?? 0); from += batch)
                moveBatches.Add((childIds, from, Math.Min(from + batch, childIds.Count)));
        }
        System.Threading.Tasks.Parallel.For(0, moveBatches.Count, MoveParallelism, i =>
        {
            var (childIds, from, to) = moveBatches[i];
            var moved = 0;
            for (var c = from; c < to; c++)
                moved += MoveActorTree(actors, childIds[c], 1);
            System.Threading.Interlocked.Add(ref movedRecordCount, moved);
        });
        slowMoveCount = slowMoves.Count;
        foreach (var actor in slowMoves)
            MoveSlowly(actors, actor);
        actors.ClearMovedRoots();
    }

    private readonly List<(List<uint> ChildIds, int From, int To)> moveBatches = new();

    // Actors with other changes are rebuilt from the dirty list; moving them here too would lose their previous position.
    private int MoveUnlessRebuilt(SceneActors actors, SceneActor actor)
    {
        if (!actor.StateDirty || actor.OnlyMoved)
            return MoveActor(actors, actor);
        actor.AlsoMoved = true;
        return 0;
    }

    // Returns the number of records moved.
    private int MoveActorTree(SceneActors actors, uint id, int depth)
    {
        var actor = actors.Find(id);
        if (actor == null || depth > 8)
            return 0;
        var moved = MoveUnlessRebuilt(actors, actor);
        var childIds = actors.ChildIds(id);
        if (childIds == null)
            return moved;
        foreach (var child in childIds)
            moved += MoveActorTree(actors, child, depth + 1);
        return moved;
    }

    private int MoveActor(SceneActors actors, SceneActor actor)
    {
        if (actor.Removed || !cachedByActor.TryGetValue(actor.Id, out var indices))
            return 0;
        foreach (var index in indices)
        {
            var cached = cachedActors[index];
            if (cached.Dynamic && CanMoveRecord(cached, index))
                continue;
            lock (slowMoves)
                slowMoves.Add(actor);
            return 0;
        }
        foreach (var index in indices)
            MoveRecord(actors, index);
        return indices.Count;
    }

    // First frame of a movement, or a record that has to be rebuilt to move.
    private void MoveSlowly(SceneActors actors, SceneActor actor)
    {
        if (!cachedByActor.TryGetValue(actor.Id, out var indices))
            return;
        foreach (var index in indices)
        {
            if (CanMoveRecord(cachedActors[index], index))
                continue;
            ApplyDirtyActor(actors, actor);
            return;
        }
        foreach (var index in indices)
        {
            var cached = cachedActors[index];
            if (!cached.Dynamic && !cached.Dead)
                BecomeDynamic(cached, index, actorStates.Peek(index).Bounds);
            MoveRecord(actors, index);
        }
    }

    // Not instanced vegetation (bounds from the instances), characters (skinning), static groups or records never built.
    private bool CanMoveRecord(CachedActor cached, int index)
    {
        ref readonly var state = ref actorStates.Peek(index);
        return cached.StaticIndex < 0 && !cached.Deforms && (state.Flags & GpuSceneActor.GenericInstances) == 0 &&
               (state.World0 != Vector4.Zero || state.World1 != Vector4.Zero);
    }

    // The transform-dependent part of BuildActorState. Once per frame: a second call would lose the previous position.
    private void MoveRecord(SceneActors actors, int index)
    {
        var cached = cachedActors[index];
        if (cached.Dead || cached.LastChangeFrame == frameIndex)
            return;
        cached.LastChangeFrame = frameIndex;
        var actor = cached.Actor;
        var world = BuildWorld(actors.GetWorldMatrix(actor), actor.Scale, renderOrigin);
        actorWorlds[index] = world;
        var localBounds = actor.HasInstances ? actor.LocalAabb ?? cached.Model.Bounds : cached.Model.GeometryBounds;
        var center = Vector3.Transform(localBounds.Center, world);
        ref var state = ref actorStates.Shared(index);
        var world0 = new Vector4(world.M11, world.M21, world.M31, world.M41);
        var world1 = new Vector4(world.M12, world.M22, world.M32, world.M42);
        var world2 = new Vector4(world.M13, world.M23, world.M33, world.M43);
        // After a render-origin shift the old rows are in the previous origin's space: no motion for that frame.
        state.PrevWorld0 = rebasingOrigin ? world0 : state.World0;
        state.PrevWorld1 = rebasingOrigin ? world1 : state.World1;
        state.PrevWorld2 = rebasingOrigin ? world2 : state.World2;
        state.World0 = world0;
        state.World1 = world1;
        state.World2 = world2;
        // A rigid motion keeps the radius; it is computed again in case the matrix also scales.
        state.Bounds = new Vector4(center, BoxRadius((localBounds.Max - localBounds.Min) * 0.5f, world));
        state.Origin = new Vector4(world.Translation, actor.Scale);
        state.Flags = state.Flags & ~GpuSceneActor.DemotePending | GpuSceneActor.Dynamic;
    }

    // Its old position is baked into the static shadow layers: rebuild them without it.
    private void BecomeDynamic(CachedActor cached, int index, Vector4 oldBounds)
    {
        cached.Dynamic = true;
        cached.DemotePendingMask = 0;
        cached.DynamicSince = frameIndex;
        cached.MoveEpisodes++;
        dynamicCached.Add(index);
        InvalidateStaticShadows(oldBounds);
    }

    private long flightLogTime;
    private int flightFrames, flightLate, flightLateMax;
    private double flightMs, flightSubtreeMs;

    private void LogFlightStats(int processed, int late, double ms, double subtreeMs)
    {
        flightFrames++;
        flightMs += ms;
        flightSubtreeMs += subtreeMs;
        if (late > 0)
            flightLate++;
        flightLateMax = Math.Max(flightLateMax, late);
        if (Environment.TickCount64 - flightLogTime < 5000)
            return;
        flightLogTime = Environment.TickCount64;
        RenderLog.Info($"Flight test: {processed:N0} moved actors applied in {flightMs / flightFrames:F2} ms per frame " +
                       $"(workers {flightSubtreeMs / flightFrames:F2}; {slowMoveCount} one by one), " +
                       $"frames with blocks left behind {flightLate} of {flightFrames} (most {flightLateMax:N0})");
        flightFrames = flightLate = flightLateMax = 0;
        flightMs = flightSubtreeMs = 0.0;
    }

    // The skinning pass runs before this: point cached skinned actors at their deformed vertex
    // buffer and force the LOD that buffer was built for. The GPU cull shader then handles them
    // exactly like static actors, for both the main view and the reflection probe.
    private void UpdateSkinnedActorStates()
    {
        foreach (var i in CollectionsMarshal.AsSpan(skinnedCached))
        {
            var cached = cachedActors[i];
            if (cached.Dead || !cached.Deforms)
                continue; // grid cells: BuildActorState already wrote everything

            var actor = cached.Actor;
            var stateIndex = (int)cached.LodStateIndex;
            // Compute the new values from the current record (Peek does not mark it) and write only what changed: ~5,600
            // skinned records were marked for upload every frame by an unconditional rewrite of identical values.
            ref readonly var current = ref actorStates.Peek(stateIndex);
            var flags = current.Flags;
            var skip = (actor.Flags & (RenderFlags.SkipInMainView | RenderFlags.SkipInForward)) != 0;
            // BuildActorState leaves Instances 0 when the actor's instance range is missing or not a
            // cube buffer. Do not re-enable it here: parts carry the Instanced material flag from
            // HasInstances, and drawing them without an instance buffer fetches from address 0.
            var instancesValid = !actor.HasInstances || current.Instances != 0;
            if (!actor.Visible || skip || !instancesValid)
                flags &= ~GpuSceneActor.Visible;
            else
                flags |= GpuSceneActor.Visible;

            var lod = Math.Clamp(actor.Lod, 0, cached.Model.LodCount - 1);
            var lodModel = cached.Model.Lods[lod];
            ulong skinnedVertices;
            uint forcedLod;
            if (lodModel.Skinned && actor.SkinnedVertexAddress != 0)
            {
                flags |= GpuSceneActor.Skinned;
                skinnedVertices = actor.SkinnedVertexAddress;
                forcedLod = (uint)lod;
            }
            else
            {
                flags &= ~GpuSceneActor.Skinned;
                skinnedVertices = 0;
                forcedLod = 0;
            }

            if (flags == current.Flags && skinnedVertices == current.SkinnedVertices && forcedLod == current.ForcedLod)
                continue;
            ref var state = ref actorStates[stateIndex];
            state.Flags = flags;
            state.SkinnedVertices = skinnedVertices;
            state.ForcedLod = forcedLod;
        }
    }

    // Per-instance frustum culling for generic environment instances (trees/bushes), on the GPU. The game submits a
    // whole tree sector as one object; culling it by the sector bounds draws every tree in it. The CPU only rejects
    // whole sectors and builds one job per remaining sector; Scene/InstanceCull.slang tests every instance and
    // compacts the visible ones into this frame's buffer, counting them straight into the GPU actor record. (The
    // previous CPU loop over every instance cost ~2.2 ms per frame in the user's world.)
    [StructLayout(LayoutKind.Sequential)]
    private struct InstanceCullJob
    {
        public Vector4 World0;
        public Vector4 World1;
        public Vector4 World2;
        public Vector3 BoundsCenter;
        public float Radius;
        public ulong Source;
        public ulong Count;
        public uint SourceStart;
        public uint SourceCount;
        public uint OutputOffset;
        public uint VisibilityBase; // persistent tree visibility slot of SourceStart (ModelTreeCull)
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InstanceCullPush
    {
        public Vector4 Plane0;
        public Vector4 Plane1;
        public Vector4 Plane2;
        public Vector4 Plane3;
        public Vector4 Plane4;
        public ulong Jobs;
        public ulong Output;
        public uint JobCount;
        public uint Pad;
        public ulong Occlusion; // TreeOcclusionParams, 0 = frustum only
    }

    private static readonly bool noGenericCull =
        Environment.GetEnvironmentVariable("VULKAN_NO_GENERIC_CULL") == "1";
    private static readonly uint InstanceCountOffset =
        (uint)Marshal.OffsetOf<GpuSceneActor>(nameof(GpuSceneActor.InstanceCount));
    private readonly List<(int Index, InstanceCullJob Job)> instanceJobs = new();
    private readonly List<int> instancedCached = new();
    private uint instanceJobMaxCount;
    private VkPipeline instanceCullPipeline;

    private void CullGenericInstances(CameraState camera)
    {
        GenericInstancesVisible = 0;
        GenericInstancesCulled = 0;
        instanceJobs.Clear();
        instanceJobMaxCount = 0;
        genericCasters.Clear();
        genericCastersUnknown = noGenericCull && instancedCached.Count > 0;
        // VULKAN_NO_GENERIC_CULL=1: draw the game's instance ranges unmodified (A/B for the compaction).
        if (instancedCached.Count == 0 || noGenericCull)
            return;

        var frustum = new Frustum(camera.CullingViewProjection);
        var cameraPosition = (Vector3)(camera.Position - renderOrigin);
        var total = 0u;
        foreach (var i in CollectionsMarshal.AsSpan(instancedCached))
        {
            var cached = cachedActors[i];
            var actor = cached.Actor;
            // Peek first: this list also holds the block grids, which this loop does not touch (a by-ref access marks
            // the record for upload).
            if (cached.Dead || (actorStates.Peek(i).Flags & GpuSceneActor.GenericInstances) == 0)
                continue;
            ref var state = ref actorStates[i];
            genericCasters.Add(i);
            var instances = instanceBuffers.Get(actor.InstanceBufferId);
            if (instances?.Buffer == null)
                continue;

            var gameVisible = actor.Visible &&
                              (actor.Flags & (RenderFlags.SkipInMainView | RenderFlags.SkipInForward)) == 0;
            var start = cached.SourceInstanceStart;
            var count = cached.SourceInstanceCount;
            if (!gameVisible || start < 0 || count <= 0 || start + count > instances.Count)
            {
                state.Flags &= ~GpuSceneActor.Visible;
                continue;
            }

            // Cheap sector-level reject first: most sectors are behind the camera.
            var sectorCenter = new Vector3(state.Bounds.X, state.Bounds.Y, state.Bounds.Z) - cameraPosition;
            if (!frustum.Intersects(new BoundingSphere(sectorCenter, state.Bounds.W)))
            {
                GenericInstancesCulled += count;
                state.Flags &= ~GpuSceneActor.Visible;
                continue;
            }

            var visibilityBase = TreeVisibilityBase(actor.InstanceBufferId, instances.Count) + (uint)start;
            var world = actorWorlds[i];
            world.Translation -= cameraPosition;
            var t = Matrix.Transpose(world);
            var bounds = cached.Model.Bounds;
            instanceJobs.Add((i, new InstanceCullJob
            {
                World0 = new Vector4(t.M11, t.M12, t.M13, t.M14),
                World1 = new Vector4(t.M21, t.M22, t.M23, t.M24),
                World2 = new Vector4(t.M31, t.M32, t.M33, t.M34),
                BoundsCenter = bounds.Center,
                Radius = (bounds.Max - bounds.Min).Length() * 0.5f * MathF.Max(actor.Scale, 1e-3f),
                Source = instances.Buffer.DeviceAddress,
                SourceStart = (uint)start,
                SourceCount = (uint)count,
                OutputOffset = total,
                VisibilityBase = visibilityBase,
            }));
            instanceJobMaxCount = Math.Max(instanceJobMaxCount, (uint)count);
            total += (uint)count;
        }

        if (instanceJobs.Count == 0)
            return;
        var output = context.Transient.Allocate<GenericInstanceGpu>((int)total);
        var treeOcclusion = TreeOcclusionActive;
        var jobs = CollectionsMarshal.AsSpan(instanceJobs);
        for (var j = 0; j < jobs.Length; j++)
        {
            var (index, job) = jobs[j];
            ref var state = ref actorStates[index];
            state.Flags |= GpuSceneActor.Visible;
            state.Instances = output.Address;
            state.InstanceStart = job.OutputOffset;
            state.InstanceCount = 0; // filled by Scene/InstanceCull.slang
            // Per-tree occlusion lists: same draw path as the per-block lists (Culling.slang cubeCulled).
            state.CubeJob = treeOcclusion ? (uint)(j + 1) | TreeJobFlag : 0u;
            state.CubeIndexOffset = job.OutputOffset;
            state.CubeIndexTotal = total;
        }
        instanceOutput = output.Address;
        instanceOutputTotal = total;
    }

    private ulong instanceOutput;

    // Records the per-instance cull after the actor array was copied to transient memory (the shader counts into it).
    private void RecordInstanceCull(VkCommandBuffer commands, CameraState camera, ulong actorArray)
    {
        if (instanceJobs.Count == 0)
            return;
        var api = context.Device.Api;
        if (instanceCullPipeline == VkPipeline.Null)
            instanceCullPipeline = BuildComputePipeline(context, ShaderBytecode.InstanceCull.Code,
                ShaderBytecode.InstanceCull.CullMain, "instance-cull");

        var jobs = context.Transient.Allocate<InstanceCullJob>(instanceJobs.Count);
        var destination = jobs.AsSpan<InstanceCullJob>(instanceJobs.Count);
        for (var j = 0; j < instanceJobs.Count; j++)
        {
            var (index, job) = instanceJobs[j];
            job.Count = actorArray + (ulong)index * (ulong)sizeof(GpuSceneActor) + InstanceCountOffset;
            destination[j] = job;
        }

        Span<Vector4> planes = stackalloc Vector4[5];
        new Frustum(camera.CullingViewProjection).WritePlanes(planes);
        instanceJobsAddress = jobs.Address;
        var push = new InstanceCullPush
        {
            Plane0 = planes[0], Plane1 = planes[1], Plane2 = planes[2], Plane3 = planes[3], Plane4 = planes[4],
            Jobs = jobs.Address,
            Output = instanceOutput,
            JobCount = (uint)instanceJobs.Count,
            Occlusion = PrepareTreeOcclusion(commands),
        };
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, instanceCullPipeline);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(InstanceCullPush), &push);
        api.vkCmdDispatch(commands, (instanceJobMaxCount + 63) / 64, (uint)instanceJobs.Count, 1);

        // The scene cull reads the counts; the vertex shaders read the compacted instances.
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ComputeShader,
            srcAccessMask = VkAccessFlags2.ShaderWrite,
            dstStageMask = VkPipelineStageFlags2.ComputeShader | context.Device.GeometryStages,
            dstAccessMask = VkAccessFlags2.ShaderRead,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    // Two-phase occlusion culling (VULKAN_NO_OCCLUSION=1 disables). Phase 1 (the main cull dispatch) forward-draws
    // only the records that were visible last frame; after the opaque models and voxels the frame builds a depth
    // pyramid (Scene/HiZ.slang) and phase 2 (GpuSceneDraws.DispatchOcclusion) tests the remaining frustum-visible
    // records against it, appends the newly visible ones to buckets 6/7 and records every record's visibility.
    private static readonly bool occlusionRequested = Environment.GetEnvironmentVariable("VULKAN_NO_OCCLUSION") != "1";
    private GpuBuffer visibilityBuffer;
    private uint visibilityCapacity;
    private bool visibilityNeedsClear = true;
    private GpuBuffer hizBuffer;
    private VkExtent2D hizExtent;
    private readonly uint[] hizMips = new uint[64];
    private uint hizMipCount;
    private VkPipeline hizPipeline;
    private ulong lastActorArray;
    private uint lastActorCount;
    private int lastFrameSlot;

    // Phase 6 TLAS inputs: per actor record, the LOD0 BLAS address of its model (0 = none); rebuilt when the part
    // cache or the BLAS set changes. The instance capacity (upper bound of TLAS instances) is summed every frame.
    [StructLayout(LayoutKind.Sequential)]
    private struct BlasEntry // Scene/TlasInstances.slang BlasEntry (32 bytes)
    {
        public ulong Blas;
        public uint GeometryBase;
        public uint Flags;       // 1: merged BLAS (one TLAS instance for all block instances)
        public Vector4 Emissive; // rgb: ColorMul, w: emissivity (RT reflection hits; written every frame)
    }

    private BlasEntry[] blasTable = [];
    // VULKAN_CPU_PROFILE=1: PrepareTlasInputs split (table rebuilds and their cause, periodic scans).
    private static readonly bool tlasInputStats = Environment.GetEnvironmentVariable("VULKAN_CPU_PROFILE") == "1";
    private long tlasTicksTable, tlasTicksNear, tlasTicksMerged, tlasStatLog;
    private int tlasStatFrames, tlasRebuilds, tlasRebuildsCache, tlasRebuildsRt;
    // Persistent per-slot GPU copies of blasTable, rewritten only when blasTableVersion changed (2026-12-17: the whole
    // table, ~22k x 32 B, was copied into transient memory every frame).
    private readonly GpuBuffer[] blasTableBuffers = new GpuBuffer[FrameLoop.FramesInFlight];
    private readonly long[] blasTableSlotVersion = [.. System.Linq.Enumerable.Repeat(-1L, FrameLoop.FramesInFlight)];
    private readonly int[] blasTableSlotCount = new int[FrameLoop.FramesInFlight];
    private long blasTableVersion;
    private long blasTableCacheVersion = -1;
    private long blasTableRtVersion = -1;
    private AccelerationStructures rtManager;
    private readonly List<uint> removedMerged = [];
    private long lastMergedScanFrame = -1000;
    private long lastMergedPruneFrame = -10000;
    private bool mergedDistanceLogged;
    private bool rtMemoryLogged;
    private long lastBlasScanFrame = -1000;

    public bool PrepareTlasInputs(AccelerationStructures rt, int frameSlot, out ulong actors, out uint actorCount,
        out ulong table, out uint capacity)
    {
        actors = 0;
        actorCount = 0;
        table = 0;
        capacity = 0;
        if (rt == null || lastActorArray == 0 || lastFrameSlot != frameSlot || lastActorCount == 0)
            return false;
        rtManager = rt;
        if (removedMerged.Count > 0)
        {
            foreach (var id in removedMerged)
                rt.RemoveMerged(id);
            removedMerged.Clear();
        }
        // Merged entries are touched by the periodic scan; prune actors that have been gone for a while.
        if (frameIndex - lastMergedPruneFrame >= 600)
        {
            lastMergedPruneFrame = frameIndex;
            rt.PruneMerged(frameIndex, 1200);
        }
        var count = (int)lastActorCount;
        var tlasT0 = Stopwatch.GetTimestamp();
        if (blasTable.Length < count || blasTableCacheVersion != cacheVersion || blasTableRtVersion != rt.Version)
        {
            if (tlasInputStats)
            {
                tlasRebuilds++;
                if (blasTableCacheVersion != cacheVersion) tlasRebuildsCache++;
                if (blasTableRtVersion != rt.Version) tlasRebuildsRt++;
            }
            if (blasTable.Length < count)
                blasTable = new BlasEntry[Math.Max(count, blasTable.Length * 2)];
            rtVariantActors.Clear();
            for (var i = 0; i < count; i++)
            {
                var cached = i < cachedActors.Count ? cachedActors[i] : null;
                var model = cached?.Model;
                var actor = cached?.Actor;
                var lod = model?.Lods is { Length: > 0 } ? model.Lods[0] : null;
                var entry = default(BlasEntry);
                if (lod != null && actor != null)
                {
                    if (IsMergedEligible(cached, lod, out var instances) &&
                        rt.TryGetMerged(actor.Id, instances.Id, cached.InstanceRevision, lod, out var merged))
                    {
                        entry = new BlasEntry
                        {
                            Blas = merged.Address,
                            GeometryBase = merged.GeometryBase,
                            Flags = 1,
                            Emissive = ActorEmissive(actor),
                        };
                    }
                    else if (rt.TryGet(lod, out var blas))
                    {
                        entry = new BlasEntry
                        {
                            Blas = blas.Address,
                            GeometryBase = RtGeometryFor(rt, actor, blas, i),
                            // Emissive afterwards follows material changes (UpdateDirtyMaterials).
                            Emissive = ActorEmissive(actor),
                        };
                    }
                }
                blasTable[i] = entry;
            }
            blasTableCacheVersion = cacheVersion;
            blasTableRtVersion = rt.Version;
            blasTableVersion++;
            rtVariantRefreshFrame = frameIndex;
        }
        else if (rtVariantActors.Count > 0 && frameIndex - rtVariantRefreshFrame >= 20)
        {
            // Screens that were not ready (generated target created later, resized) and override textures still
            // loading pick up their slot. Actors whose overrides are all loaded and not generated screens leave the
            // list (2026-12-17: every skinned/textured actor was re-resolved every 20 frames, ~10 ms CPU spikes).
            rtVariantRefreshFrame = frameIndex;
            var write = 0;
            for (var read = 0; read < rtVariantActors.Count; read++)
            {
                var index = rtVariantActors[read];
                if (index >= count || index >= cachedActors.Count)
                    continue;
                var model = cachedActors[index].Model;
                if (model?.Lods is { Length: > 0 } lods && lods[0] != null && rt.TryGet(lods[0], out var blas))
                {
                    var geometryBase = RtGeometryFor(rt, cachedActors[index].Actor, blas);
                    if (blasTable[index].GeometryBase != geometryBase)
                    {
                        blasTable[index].GeometryBase = geometryBase;
                        blasTableVersion++;
                    }
                    if (rtResolveNeedsRefresh)
                        rtVariantActors[write++] = index;
                }
            }
            rtVariantActors.RemoveRange(write, rtVariantActors.Count - write);
        }
        // On-demand BLAS builds: only models used by actors near the RT range need acceleration structures. This
        // avoids building (and keeping in VRAM) every preloaded world model; a new near actor is picked up here.
        var tlasT1 = Stopwatch.GetTimestamp();
        if (frameIndex - lastBlasScanFrame >= 15)
        {
            lastBlasScanFrame = frameIndex;
            EnqueueNearModels(rt, count);
        }
        var tlasT2 = Stopwatch.GetTimestamp();
        // Merged-BLAS opportunities are checked independently of the cached table: an actor may enter the build range
        // or become stable while neither the cache version nor the BLAS set changes.
        if (frameIndex - lastMergedScanFrame >= 15)
        {
            lastMergedScanFrame = frameIndex;
            EnqueueMergedCandidates(rt, count);
        }
        if (tlasInputStats)
        {
            var tlasT3 = Stopwatch.GetTimestamp();
            tlasTicksTable += tlasT1 - tlasT0;
            tlasTicksNear += tlasT2 - tlasT1;
            tlasTicksMerged += tlasT3 - tlasT2;
            tlasStatFrames++;
            if (Environment.TickCount64 - tlasStatLog > 5000)
            {
                tlasStatLog = Environment.TickCount64;
                double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency / Math.Max(tlasStatFrames, 1);
                RenderLog.Info($"TLAS inputs CPU over {tlasStatFrames} frames (avg ms): table {Ms(tlasTicksTable):F3} " +
                               $"({tlasRebuilds} rebuilds: cache version {tlasRebuildsCache}, RT version {tlasRebuildsRt}), " +
                               $"near-model scan {Ms(tlasTicksNear):F3}, merged scan {Ms(tlasTicksMerged):F3}");
                tlasTicksTable = tlasTicksNear = tlasTicksMerged = 0;
                tlasStatFrames = tlasRebuilds = tlasRebuildsCache = tlasRebuildsRt = 0;
            }
        }
        // TLAS capacity from last frames' real demand (the instance shader counts every instance it wants to write),
        // not from a scan of every actor record (~13 MB of GpuSceneActor per frame). Too small for a frame or two after
        // a surge (a big grid appears): the surplus is dropped and counted, then the capacity follows.
        if (debugMerged && !rtMemoryLogged && lastCullCamera != null)
        {
            rtMemoryLogged = true;
            var used = new HashSet<GpuModel>();
            var camera = lastCullCamera.Position - renderOrigin;
            int withBlas = 0, withinRange = 0;
            for (var i = 0; i < count && i < cachedActors.Count; i++)
            {
                var model = cachedActors[i].Model;
                if (model == null)
                    continue;
                used.Add(model);
                var lod = model.Lods is { Length: > 0 } ? model.Lods[0] : null;
                if (lod != null && rt.TryGet(lod, out _))
                    withBlas++;
                var bounds = actorStates.Peek(i).Bounds;
                if (Vector3D.Distance(new Vector3D(bounds.X, bounds.Y, bounds.Z), camera) - bounds.W <=
                    AccelerationStructures.InstanceRange)
                    withinRange++;
            }
            RenderLog.Info($"RT memory audit: {used.Count} used models, {rt.Count} BLAS, {rt.Bytes >> 20} MB; " +
                           $"{withBlas}/{count} actors have a BLAS; {withinRange} actors within {AccelerationStructures.InstanceRange:F0} m");
        }
        var instanceCapacityHint = rt.SuggestedCapacity;
        if (EnsureSlotBuffer(blasTableBuffers, frameSlot, (ulong)(count * sizeof(BlasEntry))) ||
            blasTableSlotVersion[frameSlot] != blasTableVersion || blasTableSlotCount[frameSlot] != count)
        {
            blasTable.AsSpan(0, count).CopyTo(new Span<BlasEntry>(blasTableBuffers[frameSlot].Mapped, count));
            blasTableSlotVersion[frameSlot] = blasTableVersion;
            blasTableSlotCount[frameSlot] = count;
        }
        actors = lastActorArray;
        actorCount = (uint)count;
        table = blasTableBuffers[frameSlot].DeviceAddress;
        capacity = instanceCapacityHint;
        return true;
    }

    private void EnqueueNearModels(AccelerationStructures rt, int count)
    {
        if (lastCullCamera == null)
            return;
        var camera = lastCullCamera.Position - renderOrigin;
        for (var i = 0; i < count && i < cachedActors.Count; i++)
        {
            var cached = cachedActors[i];
            if (cached.Dead)
                continue;
            var model = cached.Model;
            var lod = model?.Lods is { Length: > 0 } ? model.Lods[0] : null;
            if (lod == null || lod.Disposed || lod.Vertices == null || lod.Indices == null)
                continue;
            var bounds = actorStates.Peek(i).Bounds;
            if (Vector3D.Distance(new Vector3D(bounds.X, bounds.Y, bounds.Z), camera) - bounds.W >
                AccelerationStructures.BlasPrefetchRange)
                continue;
            if (rt.TryGet(lod, out _))
                rt.Touch(lod);
            else
                rt.Enqueue(model);
        }
    }

    private bool IsMergedEligible(CachedActor cached, GpuLod lod, out InstanceBuffer instances)
    {
        instances = cached.Actor.HasInstances ? instanceBuffers.Get(cached.Actor.InstanceBufferId) : null;
        return AccelerationStructures.MergedEnabled &&
               lod != null && !lod.Disposed && lod.Vertices != null && lod.Indices != null &&
               instances?.Type == MyRenderInstanceBufferType.Cube &&
               instances.CubeData != null &&
               cached.SourceInstanceCount >= AccelerationStructures.MergedMinInstances &&
               cached.Actor.VoxelDebrisMaterial < 0;
    }

    private void EnqueueMergedCandidates(AccelerationStructures rt, int count)
    {
        if (!AccelerationStructures.MergedEnabled || lastCullCamera == null)
            return;
        var cubeActors = 0;
        var eligible = 0;
        var stable = 0;
        var inRange = 0;
        var queued = 0;
        var youngestAge = long.MaxValue;
        for (var i = 0; i < count && i < cachedActors.Count; i++)
        {
            var cached = cachedActors[i];
            if (cached.Dead)
                continue;
            var state = actorStates.Peek(i);
            if ((state.Flags & GpuSceneActor.Visible) == 0)
                continue;
            var model = cached.Model;
            var lod = model?.Lods is { Length: > 0 } ? model.Lods[0] : null;
            if (lod == null || !IsMergedEligible(cached, lod, out var instances))
                continue;
            cubeActors++;
            if (rt.TryGetMerged(cached.Actor.Id, instances.Id, cached.InstanceRevision, lod, out _))
                continue;
            eligible++;
            var age = frameIndex - cached.InstanceRevisionFrame;
            youngestAge = Math.Min(youngestAge, age);
            if (age < AccelerationStructures.MergedStableFrames)
                continue;
            stable++;
            var bounds = state.Bounds;
            var center = new Vector3D(bounds.X, bounds.Y, bounds.Z);
            var cameraRelative = lastCullCamera.Position - renderOrigin;
            // Bounds are camera-relative in the GPU records; accept either space while this is being verified.
            var absoluteDistance = Vector3D.Distance(center, lastCullCamera.Position);
            var relativeDistance = Vector3D.Distance(center, cameraRelative);
            var distance = Math.Min(absoluteDistance, relativeDistance) - bounds.W;
            if (debugMerged && !mergedDistanceLogged)
            {
                mergedDistanceLogged = true;
                RenderLog.Info($"Ray tracing: merged distance: bounds {center}, camera {lastCullCamera.Position}, " +
                               $"origin {renderOrigin}, absolute {absoluteDistance:F1} m, relative {relativeDistance:F1} m, " +
                               $"radius {bounds.W:F1} m");
            }
            if (distance > AccelerationStructures.MergedBuildRange)
                continue;
            inRange++;
            rt.EnqueueMerged(cached.Actor.Id, instances.Id, lod, instances, cached.SourceInstanceStart,
                cached.SourceInstanceCount, cached.InstanceRevision, frameIndex,
                part => ResolveMergedPart(cached.Actor, part));
            queued++;
        }
        if (debugMerged)
            RenderLog.Info($"Ray tracing: merged scan: cube actors {cubeActors}, eligible {eligible}, " +
                           $"stable {stable}/{AccelerationStructures.MergedStableFrames} frames, in range {inRange}, " +
                           $"queued {queued}, youngest age {(youngestAge == long.MaxValue ? -1 : youngestAge)}");
    }
    // RT geometry records of an actor: the model's own, or (ChangeMaterialTexture: LCD / cockpit screens, skins) its
    // private copy with the swapped textures, so reflections show the screen's content, not the model's default image.
    // Skins share one converted change table between many actors: those share one variant per (table, model).
    private readonly Dictionary<(object Key, uint Blas), uint> rtVariants = new();
    private readonly List<int> rtVariantActors = [];
    private long rtVariantRefreshFrame;

    private uint RtGeometryFor(AccelerationStructures rt, SceneActor actor, AccelerationStructures.Blas blas, int index = -1)
    {
        if (actor == null || actor.TextureChanges is not { Count: > 0 } || actor.VoxelDebrisMaterial >= 0)
            return blas.GeometryBase;
        object key = actor.TextureChangesShared ? actor.TextureChanges : actor;
        rtVariants.TryGetValue((key, blas.GeometryBase), out var variant);
        rtResolveNeedsRefresh = false;
        variant = rt.ResolveVariant(blas, variant, part => ResolveMergedPart(actor, part));
        rtVariants[(key, blas.GeometryBase)] = variant;
        if (index >= 0 && rtResolveNeedsRefresh)
            rtVariantActors.Add(index);
        return variant;
    }

    // Per-actor texture swaps (ChangeMaterialTexture: LCD/cockpit screens, skins) for an RT geometry record.
    // 0 = keep the model's slot; Screen marks a generated screen target (its alpha is not metalness).
    // Set by ResolveMergedPart during RtGeometryFor: an override texture is still loading or is a generated screen
    // (its slot can change), so the actor stays in rtVariantActors for the periodic refresh.
    private bool rtResolveNeedsRefresh;

    private (uint ColorMetal, uint Extensions, bool Screen) ResolveMergedPart(SceneActor actor, ModelPart part)
    {
        ResolveTextures(actor, part, out var colorMetal, out _, out var extensions, out _);
        if ((colorMetal != null && !ReferenceEquals(colorMetal, part.ColorMetal) &&
             (colorMetal.Status != TextureCache.State.Ready || colorMetal.IsGenerated)) ||
            (extensions != null && !ReferenceEquals(extensions, part.Extensions) &&
             (extensions.Status != TextureCache.State.Ready || extensions.IsGenerated)))
            rtResolveNeedsRefresh = true;
        var cm = colorMetal != null && !ReferenceEquals(colorMetal, part.ColorMetal) &&
                 colorMetal.Status == TextureCache.State.Ready
            ? colorMetal.Slot
            : 0u;
        var ext = extensions != null && !ReferenceEquals(extensions, part.Extensions) &&
                  extensions.Status == TextureCache.State.Ready
            ? extensions.Slot
            : 0u;
        return (cm, ext, cm != 0 && colorMetal.IsGenerated);
    }

    // One emissive state per actor for RT reflection hits (the BLAS is shared per model, so per-part overrides are
    // folded): the strongest material override that sets emissivity (light blocks drive their "Emissive" material
    // this way: colour + on/off), else the actor's own ColorMul/Emissivity.
    private static Vector4 ActorEmissive(SceneActor actor)
    {
        if (actor == null)
            return new Vector4(1f, 1f, 1f, 1f);
        var colorMul = actor.ColorMul;
        var emissivity = actor.Emissivity;
        if (actor.MaterialOverrides != null)
        {
            var best = -1f;
            foreach (var material in actor.MaterialOverrides.Values)
            {
                if (!material.Emissivity.HasValue || material.Emissivity.Value <= best)
                    continue;
                best = material.Emissivity.Value;
                emissivity = best;
                colorMul = material.ColorMul ?? actor.ColorMul;
            }
        }
        return new Vector4(colorMul, emissivity);
    }

    private CameraState lastCullCamera;
    private MyNewLoddingSettings lastLodding;
    private bool occlusionThisFrame;

    // True when this frame's main dispatch ran as occlusion phase 1 (the caller must run phase 2).
    public bool OcclusionPending => occlusionThisFrame;

    // Thruster flames (stock MyThrustFlameAnimator skips actors whose occlusion query says occluded): the actor's
    // record index and this frame's per-record visibility (written by occlusion phase 2; 0 = no occlusion).
    public int RecordIndexOf(uint actorId) =>
        cachedByActor.TryGetValue(actorId, out var records) && records.Count > 0 ? records[0] : -1;

    // Phase 2 clears occlusionThisFrame once its draws are recorded, so keep whether this frame's visibility is valid.
    public ulong OcclusionVisibility => occlusionVisibilityValid && visibilityBuffer != null ? visibilityBuffer.DeviceAddress : 0;
    private bool occlusionVisibilityValid;

    private ulong PrepareVisibility(VkCommandBuffer commands, uint actorCount)
    {
        if (!occlusionRequested || actorCount == 0)
            return 0;
        if (visibilityBuffer == null || visibilityCapacity < actorCount)
        {
            visibilityBuffer?.Dispose();
            visibilityCapacity = Math.Max(actorCount + actorCount / 2, 4096u);
            visibilityBuffer = GpuBuffer.Create(context, visibilityCapacity * 4ul,
                VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc,
                hostVisible: false);
            visibilityBuffer.DebugName = "occlusion visibility";
            visibilityNeedsClear = true;
        }
        if (visibilityNeedsClear)
        {
            // Unknown visibility: everything goes through phase 2 once.
            var api = context.Device.Api;
            api.vkCmdFillBuffer(commands, visibilityBuffer.Handle, 0, visibilityCapacity * 4ul, 0);
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.Transfer,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite,
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(commands, &dependency);
            visibilityNeedsClear = false;
        }
        return visibilityBuffer.DeviceAddress;
    }

    // Between the two halves of the opaque pass: depth pyramid from the (resolved, sampled-layout) scene depth,
    // then the phase-2 cull. depthSlot must be readable by compute.
    public void RecordOcclusionPhase2(VkCommandBuffer commands, SceneTargets targets)
    {
        if (!occlusionThisFrame)
            return;
        var api = context.Device.Api;
        EnsureHiZ(targets.Extent);
        if (hizPipeline == VkPipeline.Null)
            hizPipeline = BuildComputePipeline(context, ShaderBytecode.HiZ.Code, ShaderBytecode.HiZ.BuildMain, "hiz");

        var depthBarrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.LateFragmentTests | VkPipelineStageFlags2.ColorAttachmentOutput,
            srcAccessMask = VkAccessFlags2.DepthStencilAttachmentWrite | VkAccessFlags2.ColorAttachmentWrite,
            dstStageMask = VkPipelineStageFlags2.ComputeShader,
            dstAccessMask = VkAccessFlags2.ShaderRead,
        };
        var depthDependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &depthBarrier };
        api.vkCmdPipelineBarrier2(commands, &depthDependency);

        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, hizPipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Compute);
        var sourceWidth = targets.Extent.width;
        var sourceHeight = targets.Extent.height;
        ulong source = 0;
        for (var mip = 0; mip < hizMipCount; mip++)
        {
            var width = hizMips[mip * 4 + 1];
            var height = hizMips[mip * 4 + 2];
            var destination = hizBuffer.DeviceAddress + hizMips[mip * 4] * 4ul;
            var push = new HiZPush
            {
                Source = source,
                Destination = destination,
                DepthSlot = targets.DepthSlot,
                SourceWidth = sourceWidth,
                SourceHeight = sourceHeight,
                Width = width,
                Height = height,
            };
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
                (uint)sizeof(HiZPush), &push);
            api.vkCmdDispatch(commands, (width + 7) / 8, (height + 7) / 8, 1);
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader,
                srcAccessMask = VkAccessFlags2.ShaderWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderRead,
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(commands, &dependency);
            source = destination;
            sourceWidth = width;
            sourceHeight = height;
        }

        RecordCubeCullPhase2(commands);
        RecordTreeOcclusion(commands);
        gpuDraws.DispatchOcclusion(commands, lastCullCamera.CullingViewProjection, lastCullCamera.Position - renderOrigin,
            lastCullCamera.LodCoefficient / Math.Max(Config.EffectiveModelDetail, 0.01f), lastActorArray, lastActorCount,
            partBuffers[lastFrameSlot].DeviceAddress, rangeBuffers[lastFrameSlot].DeviceAddress,
            lodStateBuffers[lastFrameSlot].DeviceAddress, lastLodding, context.Bindless.WrittenTextureSlotCount,
            visibilityBuffer.DeviceAddress, hizBuffer.DeviceAddress, hizMips, hizMipCount, CubeIndicesAddress,
            CubeCountsAddress, TreeIndicesAddress, TreeCountsAddress);
        occlusionVisibilityValid = true;
        RecordVisibilityReadback(commands);
    }

    // Second half of the opaque pass: the actors phase 2 found newly visible (buckets 6/7).
    public void RecordOcclusionDraws(VkCommandBuffer commands, SceneTargets targets, ulong frameConstants)
    {
        if (!occlusionThisFrame)
            return;
        occlusionThisFrame = false;
        var api = context.Device.Api;
        var viewport = new VkViewport(0, 0, targets.Extent.width, targets.Extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, targets.Extent.width, targets.Extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
        for (var bucket = 6; bucket < 8; bucket++)
        {
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, bucket == 6 ? pipeline : pipelineNoCull);
            context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
            var push = new ModelPushConstants { Frame = frameConstants, DrawData = gpuDraws.DrawDataAddress(bucket) };
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
                (uint)sizeof(ModelPushConstants), &push);
            api.vkCmdBindIndexBuffer(commands, models.IndexPool.Buffer.Handle, 0, VkIndexType.Uint32);
            api.vkCmdDrawIndexedIndirectCount(commands, gpuDraws.BucketBuffer(bucket),
                (ulong)GpuSceneDraws.CommandOffset, gpuDraws.BucketBuffer(bucket), 0,
                gpuDraws.MaxParts, (uint)GpuSceneDraws.CommandStride);
        }
    }

    private void EnsureHiZ(VkExtent2D extent)
    {
        if (hizBuffer != null && hizExtent.width == extent.width && hizExtent.height == extent.height)
            return;
        hizExtent = extent;
        var width = Math.Max(1u, (extent.width + 1) / 2);
        var height = Math.Max(1u, (extent.height + 1) / 2);
        var total = 0u;
        hizMipCount = 0;
        while (hizMipCount < 16)
        {
            hizMips[hizMipCount * 4] = total;
            hizMips[hizMipCount * 4 + 1] = width;
            hizMips[hizMipCount * 4 + 2] = height;
            hizMips[hizMipCount * 4 + 3] = 0;
            total += width * height;
            hizMipCount++;
            if (width == 1 && height == 1)
                break;
            width = Math.Max(1u, (width + 1) / 2);
            height = Math.Max(1u, (height + 1) / 2);
        }
        hizBuffer?.Dispose();
        hizBuffer = GpuBuffer.Create(context, total * 4ul, VkBufferUsageFlags.StorageBuffer, hostVisible: false);
        hizBuffer.DebugName = "depth pyramid";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HiZPush
    {
        public ulong Source;
        public ulong Destination;
        public uint DepthSlot;
        public uint SourceWidth;
        public uint SourceHeight;
        public uint Width;
        public uint Height;
    }

    // Builds per-frame actor state and dispatches the GPU culling/LOD compute. Parts/materials are persistent.
    // Frame light list for the per-draw light masks (set before RecordPrepare).
    public void SetFrameLights(ulong address, uint count)
    {
        gpuDraws.FrameLights = address;
        gpuDraws.FrameLightCount = count;
    }

    public void RecordPrepare(VkCommandBuffer commands, int frameSlot, CameraState camera,
        MyNewLoddingSettings lodding, SceneActors actors, Vector3D sunDirection,
        bool publishVisibility = true, Action<string> mark = null)
    {
        ShadowPassRecorded = false;
        var profile = Stopwatch.StartNew();
        EnsureCache(actors);
        LastEnsureMs = profile.Elapsed.TotalMilliseconds;
        mark?.Invoke("prep-cache");
        frameIndex++;
        ReadVisibilityFeedback(frameSlot);
        if (TriangleReport)
            LogTriangleReport(frameSlot);
        if (shadowsEnabled)
        {
            ShadowMap.Configure(ClientPlugin.Config.Current.ShadowDistance);
            shadowCameraNow = camera.Position;
            var sun = sunDirection.LengthSquared() > 1e-12 ? Vector3D.Normalize(sunDirection) : Vector3D.Down;
            var sunMoved = Vector3D.Dot(sun, staticShadowSun) < 0.99999;
            if (ExternalStaticShadowRevision != seenExternalStaticRevision)
            {
                seenExternalStaticRevision = ExternalStaticShadowRevision;
                InvalidateStaticShadows();
            }

            shadowCachingThisFrame = ShadowCachingAvailable;
            if (shadowCachingThisFrame && staticShadowMaps == null)
            {
                staticShadowMaps = new ShadowMap[ShadowMap.Count];
                for (var i = 0; i < staticShadowMaps.Length; i++)
                {
                    staticShadowMaps[i] = new ShadowMap(context, ShadowMap.Extents[i]);
                    staticShadowMaps[i].Ensure();
                }
            }

            staticCascadeMask = 0;
            StaticShadowRenders = 0;
            if (sunMoved)
            {
                // The sun turns slowly; re-bake the cascades one per frame like any other scene change.
                staticShadowDirtyMask = 0xFu;
                staticShadowSun = sun;
            }
            var optionalRendered = false;
            for (var i = 0; i < ShadowMap.Count; i++)
            {
                // Round-robin start so the optional re-renders cycle through the cascades.
                var cascade = (int)((i + frameIndex) % ShadowMap.Count);
                var extent = ShadowMap.StableExtent(cascade);
                var movedSq = Vector3D.DistanceSquared(camera.Position, staticShadowCamera[cascade]);
                var limit = ShadowMap.CacheMargin * ShadowMap.SplitEnds[cascade] * 0.9;
                // Mandatory: no valid layer or the camera left its coverage. Optional (scene/sun changes): at most
                // one cascade per frame, so a change does not re-render every cascade in one frame.
                var mandatory = !shadowCachingThisFrame || !staticShadowValid[cascade] || movedSq > limit * limit ||
                                extent != staticShadowExtents[cascade];
                var optional = !mandatory && (staticShadowDirtyMask & (1u << cascade)) != 0 && !optionalRendered;
                var render = mandatory || optional;
                if (optional)
                    optionalRendered = true;
                if (render)
                {
                    staticShadowViewProjections[cascade] =
                        ShadowMap.BuildStableViewProjection(staticShadowSun, camera.Position, extent);
                    staticShadowCamera[cascade] = camera.Position;
                    staticShadowExtents[cascade] = extent;
                    staticShadowValid[cascade] = true;
                    staticCascadeMask |= 1u << cascade;
                    staticShadowDirtyMask &= ~(1u << cascade);
                    StaticShadowRenders++;
                }
                staticShadowRender[cascade] = render;
                ShadowMap.Extents[cascade] = extent;
                shadowViewProjections[cascade] =
                    Matrix.CreateTranslation((Vector3)(camera.Position - staticShadowCamera[cascade])) *
                    staticShadowViewProjections[cascade];
            }
            if (!shadowCachingThisFrame)
                staticCascadeMask = 0xFu;
        }
        var dirtyDebug = debugActorDirty ? new System.Text.StringBuilder() : null;
        dirtyDebug?.Append($"start {actorStates.DirtyCount()}");
        UpdateRenderOrigin(actors, camera.Position);
        dirtyDebug?.Append($", origin {actorStates.DirtyCount()}");
        var loopStart = profile.Elapsed;
        UpdateDirtyActorStates(actors);
        dirtyDebug?.Append($", dirty-states {actorStates.DirtyCount()}");
        DemoteStillActors();
        dirtyDebug?.Append($", demote {actorStates.DirtyCount()}");
        var statesMs = (profile.Elapsed - loopStart).TotalMilliseconds;
        mark?.Invoke("prep-dirty-states");
        UpdateDirtyMaterials(actors);
        var materialsMs = (profile.Elapsed - loopStart).TotalMilliseconds - statesMs;
        mark?.Invoke("prep-materials");
        if (forceCacheRebuild)
        {
            EnsureCache(actors);
            UpdateDirtyActorStates(actors);
        }
        UpdateSkinnedActorStates();
        dirtyDebug?.Append($", skinned {actorStates.DirtyCount()}");
        mark?.Invoke("prep-skinned-states");
        var genericStart = profile.Elapsed;
        CullGenericInstances(camera);
        dirtyDebug?.Append($", generic {actorStates.DirtyCount()}");
        var genericMs = (profile.Elapsed - genericStart).TotalMilliseconds;
        mark?.Invoke("prep-tree-cull");

        var settings = MyGlobalLoddingSettings.Default;
        var frustum = new Frustum(camera.CullingViewProjection);
        transparentDraws.Clear();
        gpuSubmitted = false;
        PrepareTransparentGpu();
        dirtyDebug?.Append($", transparent {actorStates.DirtyCount()}");
        if (dirtyDebug != null && Environment.TickCount64 - lastDirtyDebug > 5000)
        {
            lastDirtyDebug = Environment.TickCount64;
            var (updateMessagesSeen, updatesRedundant) = actors.TakeUpdateStats();
            RenderLog.Info($"BuildActorState (last 5 s): {buildCalls:N0} calls, {TicksToMs(buildTicks):F1} ms total ({(buildCalls > 0 ? TicksToMs(buildTicks) * 1000 / buildCalls : 0):F2} us each)");
            buildTicks = 0;
            buildCalls = 0;
            RenderLog.Info($"Instance-revision rescans of all cached actors (last 5 s): {instanceRescans}");
            instanceRescans = 0;
            RenderLog.Info($"Transform updates (last 5 s): {updateMessagesSeen:N0}, identical to the stored matrix {updatesRedundant:N0}");
            RenderLog.Info($"Update throttle (near-unseen/far-unseen/near-seen/far-seen, last 5 s): {throttleStats[0]}/{throttleStats[1]}/{throttleStats[2]}/{throttleStats[3]}");
            Array.Clear(throttleStats);
            RenderLog.Info("Actor dirty records: " + dirtyDebug + "; by model: " +
                           string.Join(", ", dirtyModelCounts.OrderByDescending(p => p.Value).Take(8).Select(p => $"{System.IO.Path.GetFileNameWithoutExtension(p.Key)} {p.Value}")));
            dirtyModelCounts.Clear();
        }
        gpuDraws.Begin(frameSlot, Math.Max(cachedPartCount, 1));
        mark?.Invoke("prep-gpu-begin");

        // The game calls Render.Draw only for IDs reported visible; publish them once per frame.
        if (publishVisibility)
        {
            foreach (var actor in actors.VisibilityUpdates)
            {
                if (actor.Visible && (actor.Flags & (RenderFlags.SkipInMainView | RenderFlags.SkipInForward)) == 0)
                    MyRenderProxy.VisibleObjectsWrite.Add(actor.Id);
            }
        }
        mark?.Invoke("prep-publish-visibility");

        // Direct path only (VULKAN_CPU_TRANSPARENT=1): CPU LOD/cull selection per transparent actor. The GPU path
        // (ModelTransparentGpu) culls them with the actor's opaque parts.
        foreach (var cached in TransparentOnGpu ? EmptyCachedActors : transparentActors)
        {
            var actor = cached.Actor;
            if (!actor.Visible || (actor.Flags & (RenderFlags.SkipInMainView | RenderFlags.SkipInForward)) != 0)
                continue;

            var model = cached.Model;
            var instances = (InstanceBuffer)null;
            var instanceStart = 0;
            var instanceCount = 1;
            if (actor.HasInstances)
            {
                instances = instanceBuffers.Get(actor.InstanceBufferId);
                if (instances?.Buffer == null || instances.Type != MyRenderInstanceBufferType.Cube)
                    continue;

                instanceStart = actor.InstanceStart;
                instanceCount = Math.Min(actor.InstanceCount, instances.Count - instanceStart);
                if (instanceCount <= 0)
                    continue;
            }

            var world = actorWorlds[cached.LodStateIndex];
            world.Translation -= (Vector3)(camera.Position - renderOrigin);
            var distance = world.Translation.Length();
            var localBounds = actor.LocalAabb ?? model.Bounds;
            var worldBounds = localBounds.Transform(world);
            var center = (worldBounds.Min + worldBounds.Max) * 0.5f;
            var radius = (worldBounds.Max - worldBounds.Min).Length() * 0.5f;
            var maxViewDistance = (actor.Flags & RenderFlags.DrawOutsideViewDistance) != 0
                ? float.MaxValue
                : actor.MaxViewDistance;
            var cpuVisible = distance - radius <= maxViewDistance && frustum.Intersects(worldBounds);

            var lodModel = SelectLod(model, distance, actor.Scale, camera, settings, ref actor.Lod);
            if (!cpuVisible)
                continue;

            var lodIndex = Math.Clamp(actor.Lod, 0, cached.TransparentByLod.Length - 1);
            foreach (var transparent in cached.TransparentByLod[lodIndex])
            {
                transparentDraws.Add(new TransparentDraw
                {
                    Actor = actor,
                    Lod = transparent.Lod,
                    Part = transparent.Part,
                    World = world,
                    Vertices = transparent.Lod.Vertices.DeviceAddress,
                    Instances = instances,
                    InstanceStart = instanceStart,
                    InstanceCount = instances != null ? instanceCount : 1,
                });
            }
        }

        LastActorLoopMs = (profile.Elapsed - loopStart).TotalMilliseconds;
        mark?.Invoke("prep-transparent-loop");
        var uploadStart = profile.Elapsed;
        UploadPartData(frameSlot);
        mark?.Invoke("prep-part-upload");
        LastPrepareMs = profile.Elapsed.TotalMilliseconds;
        lastPrepareParts = (LastEnsureMs, statesMs, materialsMs, genericMs,
            (profile.Elapsed - uploadStart).TotalMilliseconds);

        if (cachedActors.Count == 0 || cachedPartCount == 0 || partBuffers[frameSlot] == null ||
            rangeBuffers[frameSlot] == null || lodStateBuffers[frameSlot] == null)
            return;

        UpdateCubeJobs();
        var actorCount = cachedActors.Count;
        var actorArray = UploadActorStates(commands, actorCount);
        mark?.Invoke("prep-actor-copy");
        RecordInstanceCull(commands, camera, actorArray);
        var visibility = PrepareVisibility(commands, (uint)actorCount);
        if (visibility != 0)
            RecordCubeCullPhase1(commands, camera, actorArray);
        else
            cubeCullThisFrame = false;

        gpuDraws.Dispatch(commands, camera.CullingViewProjection, camera.Position - renderOrigin,
            camera.LodCoefficient / Math.Max(Config.EffectiveModelDetail, 0.01f),
            actorArray, (uint)actorCount, partBuffers[frameSlot].DeviceAddress,
            rangeBuffers[frameSlot].DeviceAddress, lodStateBuffers[frameSlot].DeviceAddress, lodding,
            context.Bindless.WrittenTextureSlotCount, shadowsEnabled ? shadowViewProjections : null,
            staticCascadeMask, visibility, CubeIndicesAddress, CubeCountsAddress, TreeIndicesAddress,
            TreeCountsAddress);
        occlusionThisFrame = visibility != 0;
        occlusionVisibilityValid = false; // set once phase 2 has written this frame's visibility
        lastActorArray = actorArray;
        lastActorCount = (uint)actorCount;
        lastFrameSlot = frameSlot;
        lastCullCamera = camera;
        lastLodding = lodding;
        gpuSubmitted = true;
    }

    private static bool IsEnvironmentModel(string model) =>
        !string.IsNullOrEmpty(model) &&
        (model.Contains("Models\\Environment", StringComparison.OrdinalIgnoreCase) ||
         model.Contains("Models/Environment", StringComparison.OrdinalIgnoreCase) ||
         model.Contains("Tree", StringComparison.OrdinalIgnoreCase));

    // Probe faces skip actors smaller than this many radians as seen from the probe (~4 texels of a 512 px face).
    // VULKAN_PROBE_MIN_ANGULAR=<rad> overrides (0 = off).
    private static readonly float probeMinAngular =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_PROBE_MIN_ANGULAR"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var minAngular) ? minAngular : 0.012f;
    private static readonly bool probeEnvironment =
        Environment.GetEnvironmentVariable("VULKAN_PROBE_ENVIRONMENT") == "1";

    // ---- Persistent GPU actor array ----------------------------------------------------------------------------------
    // The actor records live in one device-local buffer for all frames; each frame only the records that changed are
    // copied in (ActorStateBuffer tracks them). Before, every record of every actor (~12 MB for a big ship) was copied
    // into transient memory each frame, and the reflection probe built a second compacted copy for every face.
    // VULKAN_FULL_ACTOR_UPLOAD=1 uploads everything every frame (A/B).
    private static readonly bool debugActorDirty = Environment.GetEnvironmentVariable("VULKAN_DEBUG_ACTOR_DIRTY") == "1";
    private long lastDirtyDebug;
    private int instanceRescans;
    private long buildTicks;
    private int buildCalls;
    private static readonly bool testNoTurrets = Environment.GetEnvironmentVariable("VULKAN_TEST_NO_TURRETS") == "1";
    private readonly Dictionary<string, int> dirtyModelCounts = new();
    private static readonly bool fullActorUpload = Environment.GetEnvironmentVariable("VULKAN_FULL_ACTOR_UPLOAD") == "1";
    private GpuBuffer actorGpu;
    private int actorGpuCapacity;
    private uint actorGpuCount;
    private readonly List<(int Start, int Count)> actorUploadRanges = [];
    private VkBufferCopy[] actorUploadRegions = new VkBufferCopy[64];
    public int LastActorUploadRecords { get; private set; }
    public int LastActorUploadRegions { get; private set; }

    private ulong UploadActorStates(VkCommandBuffer commands, int count)
    {
        var api = context.Device.Api;
        var stride = (ulong)sizeof(GpuSceneActor);
        if (actorGpu == null || actorGpuCapacity < count)
        {
            actorGpu?.Dispose(); // frames in flight may still read it: Dispose defers
            actorGpuCapacity = Math.Max(count + count / 4, 4096);
            actorGpu = GpuBuffer.Create(context, (ulong)actorGpuCapacity * stride,
                VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst, hostVisible: false);
            actorGpu.DebugName = "actor records";
            actorStates.MarkAllDirty();
        }

        var covered = actorStates.TakeDirtyRanges(count, actorUploadRanges, fullActorUpload);
        LastActorUploadRecords = covered;
        LastActorUploadRegions = actorUploadRanges.Count;
        actorGpuCount = (uint)count;
        if (covered == 0)
            return actorGpu.DeviceAddress;

        var staging = context.Transient.Allocate(stride * (ulong)covered);
        if (actorUploadRegions.Length < actorUploadRanges.Count)
            actorUploadRegions = new VkBufferCopy[Math.Max(actorUploadRanges.Count, actorUploadRegions.Length * 2)];
        var records = actorStates.Records(count);
        var destination = (GpuSceneActor*)staging.Pointer;
        var written = 0;
        var ranges = CollectionsMarshal.AsSpan(actorUploadRanges);
        for (var r = 0; r < ranges.Length; r++)
        {
            var (start, length) = ranges[r];
            records.Slice(start, length).CopyTo(new Span<GpuSceneActor>(destination + written, length));
            actorUploadRegions[r] = new VkBufferCopy
            {
                srcOffset = staging.Offset + (ulong)written * stride,
                dstOffset = (ulong)start * stride,
                size = (ulong)length * stride,
            };
            written += length;
        }

        // Earlier frames' compute passes read (and InstanceCull writes) the array: order the copy after them, and the
        // passes of this frame after the copy.
        var before = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.Transfer,
            srcAccessMask = VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite | VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.Transfer,
            dstAccessMask = VkAccessFlags2.TransferWrite,
        };
        var beforeInfo = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &before };
        api.vkCmdPipelineBarrier2(commands, &beforeInfo);
        fixed (VkBufferCopy* regions = actorUploadRegions)
            api.vkCmdCopyBuffer(commands, staging.Buffer, actorGpu.Handle, (uint)ranges.Length, regions);
        var after = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.Transfer,
            srcAccessMask = VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.ComputeShader,
            dstAccessMask = VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite,
        };
        var afterInfo = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &after };
        api.vkCmdPipelineBarrier2(commands, &afterInfo);
        return actorGpu.DeviceAddress;
    }

    // The probe-view actor list is the main array itself (same records, same indices): records flagged Environment are
    // skipped by the cull shader (CullParams.SkipEnvironment). Valid after RecordPrepare of the same frame, which runs
    // before every probe-bucket view (sky-occlusion map, spot-light shadows, reflection probe).
    public ulong PrepareProbeActorStates(int frameSlot, out uint actorCount)
    {
        actorCount = 0;
        if (actorGpu == null || actorGpuCount == 0 || cachedActors.Count == 0 || cachedPartCount == 0 ||
            partBuffers[frameSlot] == null || rangeBuffers[frameSlot] == null || lodStateBuffers[frameSlot] == null)
            return 0;
        actorCount = actorGpuCount;
        return actorGpu.DeviceAddress;
    }

    // Builds a small, independent cull list for a reflection-probe face. It deliberately skips
    // shadow/extent/material maintenance; the main view did those earlier this frame.
    public void RecordProbePrepare(VkCommandBuffer commands, int frameSlot, CameraState camera,
        MyNewLoddingSettings lodding, ulong actors, uint actorCount, Vector3 skinnedOffset)
    {
        if (actorCount == 0)
            return;

        gpuDraws.DispatchProbe(commands, camera.CullingViewProjection, camera.Position - renderOrigin,
            camera.LodCoefficient / Math.Max(Config.EffectiveModelDetail, 0.01f),
            actors, actorCount, partBuffers[frameSlot].DeviceAddress,
            rangeBuffers[frameSlot].DeviceAddress, lodStateBuffers[frameSlot].DeviceAddress, lodding,
            skinnedOffset, context.Bindless.WrittenTextureSlotCount,
            // Stock probes use the Forward pass lodding (Environment.sbc: MinLod/LodShift 10 = coarsest LOD).
            // VULKAN_PROBE_FULL_LOD=1 keeps the main view's LODs (A/B).
            lodMode: probeFullLod || lodding == null ? 0u : 3u, passLodding: lodding?.Forward ?? default,
            skipEnvironment: !probeEnvironment, probeMinAngular: probeMinAngular);
        gpuSubmitted = true;
    }

    public int RecordProbe(VkCommandBuffer commands, SceneTargets targets, ulong frameConstants)
    {
        if (!gpuSubmitted)
            return 0;

        var api = context.Device.Api;
        var viewport = new VkViewport(0, 0, targets.Extent.width, targets.Extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, targets.Extent.width, targets.Extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);

        var draws = 0;
        for (var bucket = 4; bucket < 6; bucket++)
        {
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics,
                bucket == 4 ? probePipeline : probePipelineNoCull);
            context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
            var push = new ModelPushConstants
            {
                Frame = frameConstants,
                DrawData = gpuDraws.DrawDataAddress(bucket),
            };
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, (uint)sizeof(ModelPushConstants), &push);
            api.vkCmdBindIndexBuffer(commands, models.IndexPool.Buffer.Handle, 0, VkIndexType.Uint32);
            api.vkCmdDrawIndexedIndirectCount(commands, gpuDraws.BucketBuffer(bucket),
                (ulong)GpuSceneDraws.CommandOffset, gpuDraws.BucketBuffer(bucket), 0,
                gpuDraws.MaxParts, (uint)GpuSceneDraws.CommandStride);
            draws++;
        }

        return draws;
    }

    // Culls the cached opaque actors (trees excluded, as for the probe) for the sky-occlusion map view
    // into the probe buckets. Must be recorded outside a rendering pass; the probe re-culls later.
    private static readonly bool probeFullLod = Environment.GetEnvironmentVariable("VULKAN_PROBE_FULL_LOD") == "1";

    public bool DispatchSkyOcclusion(VkCommandBuffer commands, int frameSlot, CameraState camera,
        MyNewLoddingSettings lodding) => DispatchDepthView(commands, frameSlot, camera, lodding, 2u);

    // Probe-bucket cull for a depth-only view (sky-occlusion map: coarsest LODs = lodMode 2; spot-light shadows:
    // the main view's LODs = 0). Drawn with DrawSkyOcclusion.
    public bool DispatchDepthView(VkCommandBuffer commands, int frameSlot, CameraState camera,
        MyNewLoddingSettings lodding, uint lodMode)
    {
        if (!gpuSubmitted)
            return false;
        var actors = PrepareProbeActorStates(frameSlot, out var actorCount);
        if (actorCount == 0)
            return false;
        gpuDraws.DispatchProbe(commands, camera.CullingViewProjection, camera.Position - renderOrigin,
            camera.LodCoefficient / Math.Max(Config.EffectiveModelDetail, 0.01f),
            actors, actorCount, partBuffers[frameSlot].DeviceAddress,
            rangeBuffers[frameSlot].DeviceAddress, lodStateBuffers[frameSlot].DeviceAddress, lodding,
            Vector3.Zero, context.Bindless.WrittenTextureSlotCount, lodMode: lodMode, skipEnvironment: !probeEnvironment);
        return true;
    }

    // Draws the culled models depth-only into the sky-occlusion map (inside SkyOcclusionMap.Begin/End).
    public unsafe void DrawSkyOcclusion(VkCommandBuffer commands, Matrix viewProjectionAt0, uint size)
    {
        var api = context.Device.Api;
        var viewport = new VkViewport(0, 0, size, size, 0, 1);
        var scissor = new VkRect2D(0, 0, size, size);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, skyOcclusionPipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        var vp = Matrix.Transpose(viewProjectionAt0);
        for (var bucket = 4; bucket < 6; bucket++)
        {
            var push = new ModelPushConstants
            {
                World0 = new Vector4(vp.M11, vp.M12, vp.M13, vp.M14),
                World1 = new Vector4(vp.M21, vp.M22, vp.M23, vp.M24),
                World2 = new Vector4(vp.M31, vp.M32, vp.M33, vp.M34),
                World3 = new Vector4(vp.M41, vp.M42, vp.M43, vp.M44),
                Frame = currentFrameConstants,
                DrawData = gpuDraws.DrawDataAddress(bucket),
            };
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, (uint)sizeof(ModelPushConstants), &push);
            api.vkCmdBindIndexBuffer(commands, models.IndexPool.Buffer.Handle, 0, VkIndexType.Uint32);
            api.vkCmdDrawIndexedIndirectCount(commands, gpuDraws.BucketBuffer(bucket),
                (ulong)GpuSceneDraws.CommandOffset, gpuDraws.BucketBuffer(bucket), 0,
                gpuDraws.MaxParts, (uint)GpuSceneDraws.CommandStride);
        }
    }

    // Records the sun depth map. Reuses the opaque pass draw data (same culled set, LOD0 caster
    // bucket), so it costs one extra vertex-only pass per cascade and no CPU-side draw loop.
    // extraCasters draws additional depth-only casters (voxel terrain) into a cascade's static content:
    // (commands, cascade, camera-relative light view-projection).
    public unsafe void RecordShadow(VkCommandBuffer commands, CameraState camera, Action<string> mark = null,
        Action<VkCommandBuffer, int, Matrix> extraCasters = null)
    {
        if (!shadowsEnabled || !gpuSubmitted || !ShadowsReady)
            return;

        var caching = shadowCachingThisFrame && staticShadowMaps != null;
        if (caching)
            CollectShadowTiles();
        for (var cascade = 0; cascade < shadowMaps.Length; cascade++)
        {
            var map = shadowMaps[cascade];
            if (caching)
            {
                // Static layer: unmoving models (list kinds 0/1) and voxels, only when it is stale.
                var staticMap = staticShadowMaps[cascade];
                if (staticShadowRender[cascade])
                {
                    BeginShadowLayer(commands, staticMap, clear: true);
                    DrawShadowCasters(commands, cascade, 0, 1);
                    extraCasters?.Invoke(commands, cascade, shadowViewProjections[cascade]);
                    context.Device.Api.vkCmdEndRendering(commands);
                }
                // Static layer -> sampled map, then the dynamic casters (kinds 2/3) on top. The map keeps its content
                // between re-bakes (same light-space projection), so only the tiles a dynamic caster covers in this
                // frame or covered in the last one are restored; none = the map is already right. (Full copies cost
                // 0.50 ms every frame, 4 x 4096^2; two-layer cascades, tried 2026-12-17, cost 0.62 ms in shading.)
                var full = shadowFullCopy || staticShadowRender[cascade] || !shadowMapCurrent[cascade];
                var tiles = full ? ShadowTileCount * ShadowTileCount : MergeShadowTiles(cascade);
                shadowTileStats[cascade] += tiles;
                shadowMapCurrent[cascade] = true;
                if (tiles == 0)
                {
                    mark?.Invoke($"shadow{cascade}");
                    continue;
                }
                CopyShadowLayer(commands, staticMap, map, full);
                BeginShadowLayer(commands, map, clear: false);
                DrawShadowCasters(commands, cascade, 2, 3);
                context.Device.Api.vkCmdEndRendering(commands);
            }
            else
            {
                shadowMapCurrent[cascade] = false;
                BeginShadowLayer(commands, map, clear: true);
                DrawShadowCasters(commands, cascade, 0, 1);
                extraCasters?.Invoke(commands, cascade, shadowViewProjections[cascade]);
                context.Device.Api.vkCmdEndRendering(commands);
            }

            TransitionShadow(commands, map, VkImageLayout.ShaderReadOnlyOptimal,
                VkPipelineStageFlags2.LateFragmentTests, VkAccessFlags2.DepthStencilAttachmentWrite,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
            mark?.Invoke($"shadow{cascade}");
        }

        if (caching)
            Array.Copy(shadowTilesNow, shadowTilesLast, shadowTilesNow.Length);
        ShadowPassRecorded = true;
        if (shadowStats)
        {
            shadowStatFrames++;
            shadowStatRenders += StaticShadowRenders;
            if (Environment.TickCount64 - shadowStatTime > 5000)
            {
                RenderLog.Info($"Shadow cache: {shadowStatRenders} static cascade renders in {shadowStatFrames} frames " +
                               $"(caching {(caching ? "on" : "off")}, {dynamicCached.Count} dynamic records, {demotePending.Count} demote-pending; invalidations by line: " +
                               string.Join(", ", invalidationLines.Select(p => $"{p.Key}:{p.Value}")) + "); restored tiles per frame " +
                               string.Join("/", shadowTileStats.Select(t => (t / Math.Max(shadowStatFrames, 1)).ToString())) +
                               $" of {ShadowTileCount * ShadowTileCount}; casters: {shadowTileCasters}");
                Array.Clear(shadowTileStats);
                invalidationLines.Clear();
                shadowStatTime = Environment.TickCount64;
                shadowStatFrames = shadowStatRenders = 0;
            }
        }
    }

    private static readonly bool shadowStats = Environment.GetEnvironmentVariable("VULKAN_SHADOW_STATS") == "1";

    // ---- Dirty-tile restore of the sampled cascades (2026-12-17) ----
    // One bit per 128x128-texel tile (a uint per tile row) a dynamic caster can touch, this frame and in the frame the
    // map was last drawn. VULKAN_SHADOW_FULL_COPY=1 copies the whole static layer every frame (the old way) for A/B.
    private const int ShadowTileSize = 128;
    private const int ShadowTileCount = (int)ShadowMap.Size / ShadowTileSize; // 32
    private static readonly bool shadowFullCopy = Environment.GetEnvironmentVariable("VULKAN_SHADOW_FULL_COPY") == "1";
    private readonly uint[] shadowTilesNow = new uint[ShadowMap.Count * ShadowTileCount];
    private readonly uint[] shadowTilesLast = new uint[ShadowMap.Count * ShadowTileCount];
    private readonly uint[] shadowTilesRestore = new uint[ShadowTileCount];
    private readonly bool[] shadowMapCurrent = new bool[ShadowMap.Count]; // sampled map = static layer + last casters
    private readonly long[] shadowTileStats = new long[ShadowMap.Count];
    private string shadowTileCasters = "";
    private readonly List<int> genericCasters = new(); // instanced vegetation records (CullGenericInstances)
    private bool genericCastersUnknown;

    // Must cover every record Scene/Culling.slang lists as a dynamic caster (kinds 2/3): moving, skinned, generic
    // instances, pending demotions - with the same bounding spheres and cascade matrices as its overlap test.
    private void CollectShadowTiles()
    {
        Array.Clear(shadowTilesNow);
        if (shadowFullCopy)
            return;
        if (genericCastersUnknown)
        {
            Array.Fill(shadowTilesNow, uint.MaxValue);
            return;
        }
        var largest = 0f;
        var largestIndex = -1;
        var count = 0;
        var started = shadowStats ? Stopwatch.GetTimestamp() : 0;
        PrepareShadowTileMath();
        void Add(List<int> list, float scale, float margin, bool perInstance = false, bool animatedOnly = false)
        {
            foreach (var index in CollectionsMarshal.AsSpan(list))
            {
                // Grid cells carry bone data too but are never animated (2026-12-17: 5,588 parked cells restored their
                // tiles every frame).
                if (animatedOnly && !cachedActors[index].Deforms)
                    continue;
                ref readonly var state = ref actorStates.Peek(index);
                if (cachedActors[index].Dead || (state.Flags & GpuSceneActor.Visible) == 0)
                    continue;
                var bounds = state.Bounds;
                bounds.W = bounds.W * scale + margin;
                count++;
                // Plant groups span up to 2 km for a handful of plants: mark the plants, not the group.
                if (perInstance && bounds.W > 50f && AddInstanceShadowTiles(index))
                    continue;
                AddShadowTiles(bounds);
                if (bounds.W > largest)
                    (largest, largestIndex) = (bounds.W, index);
            }
        }
        if (dynamicCached.Count > 2048)
            count = AddMovingShadowTiles();
        else
            Add(dynamicCached, 1f, 0f);
        var moving = count;
        Add(demotePending, 1f, 0f);
        Add(genericCasters, 1f, 0f, perInstance: true);
        var vegetation = count - moving;
        Add(skinnedCached, 1.5f, 1f, animatedOnly: true); // animated limbs can leave the bind-pose sphere
        if (shadowStats)
            shadowTileCasters = $"{count} ({moving} moving of {dynamicCached.Count}, {vegetation} vegetation groups of " +
                                $"{genericCasters.Count}, {count - moving - vegetation} skinned of {skinnedCached.Count}; " +
                                $"{Stopwatch.GetElapsedTime(started).TotalMilliseconds:F3} ms CPU), largest r={largest:F0} m " +
                                (largestIndex >= 0 ? Path.GetFileNameWithoutExtension(cachedActors[largestIndex].Model?.Name ?? "?") : "-");
    }

    // Light-space transform of all four cascades, one cascade per lane: ~6000 casters are tested every frame.
    private Vector128<float> tileXx, tileXy, tileXz, tileXw, tileYx, tileYy, tileYz, tileYw, tileScaleX, tileScaleY;
    private Vector3 tileOrigin;

    private void PrepareShadowTileMath()
    {
        tileOrigin = (Vector3)(shadowCameraNow - renderOrigin);
        var m = shadowViewProjections;
        tileXx = Vector128.Create(m[0].M11, m[1].M11, m[2].M11, m[3].M11);
        tileXy = Vector128.Create(m[0].M21, m[1].M21, m[2].M21, m[3].M21);
        tileXz = Vector128.Create(m[0].M31, m[1].M31, m[2].M31, m[3].M31);
        tileXw = Vector128.Create(m[0].M41, m[1].M41, m[2].M41, m[3].M41);
        tileYx = Vector128.Create(m[0].M12, m[1].M12, m[2].M12, m[3].M12);
        tileYy = Vector128.Create(m[0].M22, m[1].M22, m[2].M22, m[3].M22);
        tileYz = Vector128.Create(m[0].M32, m[1].M32, m[2].M32, m[3].M32);
        tileYw = Vector128.Create(m[0].M42, m[1].M42, m[2].M42, m[3].M42);
        tileScaleX = Vector128.Sqrt(tileXx * tileXx + tileXy * tileXy + tileXz * tileXz);
        tileScaleY = Vector128.Sqrt(tileYx * tileYx + tileYy * tileYy + tileYz * tileYz);
    }

    // A flying ship: its thousands of casters in parallel, one tile mask per worker.
    private int AddMovingShadowTiles()
    {
        const int batch = 512;
        var count = 0;
        System.Threading.Tasks.Parallel.For(0, (dynamicCached.Count + batch - 1) / batch, MoveParallelism,
            () => (Tiles: new uint[shadowTilesNow.Length], Count: 0),
            (b, _, local) =>
            {
                for (var i = b * batch; i < Math.Min((b + 1) * batch, dynamicCached.Count); i++)
                {
                    var index = dynamicCached[i];
                    ref readonly var state = ref actorStates.Peek(index);
                    if ((state.Flags & GpuSceneActor.Visible) == 0 || cachedActors[index].Dead)
                        continue;
                    AddShadowTiles(state.Bounds, local.Tiles);
                    local.Count++;
                }
                return local;
            },
            local =>
            {
                lock (shadowTilesNow)
                {
                    for (var i = 0; i < local.Tiles.Length; i++)
                        shadowTilesNow[i] |= local.Tiles[i];
                    count += local.Count;
                }
            });
        return count;
    }

    private void AddShadowTiles(Vector4 bounds) => AddShadowTiles(bounds, shadowTilesNow);

    private void AddShadowTiles(Vector4 bounds, uint[] target)
    {
        var cx = Vector128.Create(bounds.X - tileOrigin.X);
        var cy = Vector128.Create(bounds.Y - tileOrigin.Y);
        var cz = Vector128.Create(bounds.Z - tileOrigin.Z);
        var x = cx * tileXx + cy * tileXy + cz * tileXz + tileXw;
        var y = cx * tileYx + cy * tileYy + cz * tileYz + tileYw;
        var rx = tileScaleX * bounds.W;
        var ry = tileScaleY * bounds.W;
        var edge = Vector128.Create(1.01f);
        // "Not outside" instead of "inside": broken (NaN) bounds reach the loop below, which restores the whole cascade.
        var outside = Vector128.GreaterThan(Vector128.Abs(x), edge + rx) | Vector128.GreaterThan(Vector128.Abs(y), edge + ry);
        var bits4 = ~outside.ExtractMostSignificantBits() & 0xFu;
        while (bits4 != 0)
        {
            var cascade = System.Numerics.BitOperations.TrailingZeroCount(bits4);
            bits4 &= bits4 - 1;
            MarkShadowTiles(target, cascade, x.GetElement(cascade), y.GetElement(cascade), rx.GetElement(cascade), ry.GetElement(cascade));
        }
    }

    private static void MarkShadowTiles(uint[] target, int cascade, float x, float y, float rx, float ry)
    {
        if (float.IsNaN(x + y + rx + ry))
        {
            Array.Fill(target, uint.MaxValue, cascade * ShadowTileCount, ShadowTileCount);
            return;
        }
        // NDC -> tiles, two texels of slack for rasterisation and rounding.
        const float scale = ShadowTileCount * 0.5f;
        const float slack = 2f / ShadowTileSize;
        var x0 = (int)Math.Clamp((x - rx + 1f) * scale - slack, 0f, ShadowTileCount - 1);
        var x1 = (int)Math.Clamp((x + rx + 1f) * scale + slack, 0f, ShadowTileCount - 1);
        var y0 = (int)Math.Clamp((y - ry + 1f) * scale - slack, 0f, ShadowTileCount - 1);
        var y1 = (int)Math.Clamp((y + ry + 1f) * scale + slack, 0f, ShadowTileCount - 1);
        var bits = (uint.MaxValue >> (31 - (x1 - x0))) << x0;
        for (var row = y0; row <= y1; row++)
            target[cascade * ShadowTileCount + row] |= bits;
    }

    // Marks every plant of a group with the sphere Scene/InstanceCull.slang uses. False: no CPU copy of the instances.
    private bool AddInstanceShadowTiles(int index)
    {
        var cached = cachedActors[index];
        var data = instanceBuffers.Get(cached.Actor.InstanceBufferId)?.GenericData;
        var start = cached.SourceInstanceStart;
        var end = start + cached.SourceInstanceCount;
        if (data == null || cached.Model == null || start < 0 || end > data.Length)
            return false;
        var world = actorWorlds[index];
        var bounds = cached.Model.Bounds;
        var radius = (bounds.Max - bounds.Min).Length() * 0.5f * MathF.Max(cached.Actor.Scale, 1e-3f);
        for (var k = start; k < end; k++)
        {
            if (!instanceBuffers.TryGetGenericInstanceMatrix(cached.Actor.InstanceBufferId, k, out var local))
                return false;
            var center = Vector3.Transform(Vector3.Transform(bounds.Center, local), world);
            var scale = MathF.Max(local.Right.Length(), MathF.Max(local.Up.Length(), local.Backward.Length()));
            AddShadowTiles(new Vector4(center, radius * scale));
        }
        return true;
    }

    // Tiles to restore in this cascade (now | last drawn) -> shadowTilesRestore; returns their number.
    private int MergeShadowTiles(int cascade)
    {
        var tiles = 0;
        for (var row = 0; row < ShadowTileCount; row++)
        {
            var index = cascade * ShadowTileCount + row;
            var bits = shadowTilesNow[index] | shadowTilesLast[index];
            shadowTilesRestore[row] = bits;
            tiles += System.Numerics.BitOperations.PopCount(bits);
        }
        return tiles;
    }
    private long shadowStatTime;
    private int shadowStatFrames;
    private int shadowStatRenders;

    private unsafe void TransitionShadow(VkCommandBuffer commands, ShadowMap map, VkImageLayout layout,
        VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess, VkPipelineStageFlags2 dstStage,
        VkAccessFlags2 dstAccess)
    {
        var firstUse = map.Layout == VkImageLayout.Undefined;
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = firstUse ? VkPipelineStageFlags2.None : srcStage,
            srcAccessMask = firstUse ? VkAccessFlags2.None : srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
            oldLayout = map.Layout,
            newLayout = layout,
            image = map.Image.Handle,
            subresourceRange = map.Image.FullRange,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
        map.Layout = layout;
    }

    // Any previous use (sampling, copy) -> depth attachment, then begins rendering into it.
    private unsafe void BeginShadowLayer(VkCommandBuffer commands, ShadowMap map, bool clear)
    {
        TransitionShadow(commands, map, VkImageLayout.DepthAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.Transfer,
            VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite,
            VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
            VkAccessFlags2.DepthStencilAttachmentWrite | VkAccessFlags2.DepthStencilAttachmentRead);
        var depthAttachment = new VkRenderingAttachmentInfo
        {
            imageView = map.Image.View,
            imageLayout = VkImageLayout.DepthAttachmentOptimal,
            loadOp = clear ? VkAttachmentLoadOp.Clear : VkAttachmentLoadOp.Load,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue { depthStencil = new VkClearDepthStencilValue(0f, 0) },
        };
        var renderingInfo = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, ShadowMap.Size, ShadowMap.Size),
            layerCount = 1,
            pDepthAttachment = &depthAttachment,
        };
        var api = context.Device.Api;
        api.vkCmdBeginRendering(commands, &renderingInfo);
        var viewport = new VkViewport(0, 0, ShadowMap.Size, ShadowMap.Size, 0, 1);
        var scissor = new VkRect2D(0, 0, ShadowMap.Size, ShadowMap.Size);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
    }

    // full: the whole layer, otherwise the tiles in shadowTilesRestore (runs of a row, merged over equal rows).
    private unsafe void CopyShadowLayer(VkCommandBuffer commands, ShadowMap source, ShadowMap destination, bool full)
    {
        if (source.Layout != VkImageLayout.TransferSrcOptimal)
            TransitionShadow(commands, source, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.LateFragmentTests, VkAccessFlags2.DepthStencilAttachmentWrite,
                VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead);
        TransitionShadow(commands, destination, VkImageLayout.TransferDstOptimal,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
            VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferWrite);
        var regions = stackalloc VkImageCopy[ShadowTileCount * ShadowTileCount / 2];
        var count = 0u;
        void Region(int x, int y, int width, int height)
        {
            var offset = new VkOffset3D(x * ShadowTileSize, y * ShadowTileSize, 0);
            regions[count++] = new VkImageCopy
            {
                srcSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Depth, 0, 0, 1),
                srcOffset = offset,
                dstSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Depth, 0, 0, 1),
                dstOffset = offset,
                extent = new VkExtent3D((uint)(width * ShadowTileSize), (uint)(height * ShadowTileSize), 1),
            };
        }
        if (full)
            Region(0, 0, ShadowTileCount, ShadowTileCount);
        else
        {
            for (var row = 0; row < ShadowTileCount;)
            {
                var bits = shadowTilesRestore[row];
                var end = row + 1;
                while (end < ShadowTileCount && shadowTilesRestore[end] == bits)
                    end++;
                while (bits != 0)
                {
                    var start = System.Numerics.BitOperations.TrailingZeroCount(bits);
                    var length = System.Numerics.BitOperations.TrailingZeroCount(~(bits >> start)); // 32 when all set
                    length = Math.Min(length, ShadowTileCount - start);
                    Region(start, row, length, end - row);
                    bits &= length + start >= 32 ? (1u << start) - 1u : ~(((1u << length) - 1u) << start);
                }
                row = end;
            }
        }
        context.Device.Api.vkCmdCopyImage(commands, source.Image.Handle, VkImageLayout.TransferSrcOptimal,
            destination.Image.Handle, VkImageLayout.TransferDstOptimal, count, regions);
    }

    // Model casters of one cascade: list kinds firstKind..lastKind (0/1 static culled/no-cull, 2/3 dynamic) when
    // per-cascade lists exist, otherwise the shadow buckets with the cascade mask.
    private unsafe void DrawShadowCasters(VkCommandBuffer commands, int cascade, int firstKind, int lastKind)
    {
        if (GpuSceneDraws.ShadowCheckDry)
            return;
        var api = context.Device.Api;
        var vp = Matrix.Transpose(shadowViewProjections[cascade]);
        var cascadeLists = gpuDraws.CascadeListsEnabled;
        for (var kind = firstKind; kind <= lastKind; kind++)
        {
            var noCull = (kind & 1) != 0;
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, noCull ? shadowPipelineNoCull : shadowPipeline);
            context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
            var bucket = noCull ? 3 : 2;
            var push = new ModelPushConstants
            {
                World0 = new Vector4(vp.M11, vp.M12, vp.M13, vp.M14),
                World1 = new Vector4(vp.M21, vp.M22, vp.M23, vp.M24),
                World2 = new Vector4(vp.M31, vp.M32, vp.M33, vp.M34),
                World3 = new Vector4(vp.M41, vp.M42, vp.M43, vp.M44),
                // x = 1: the draw-data slot comes from firstInstance (per-cascade lists)
                ColorMaskHsv = new Vector4(cascadeLists ? 1f : 0f, 0f, 0f, 0f),
                Frame = currentFrameConstants,
                DrawData = gpuDraws.DrawDataAddress(bucket),
                InstanceStart = (uint)cascade, // cascade index for the caster mask in shadowMain
            };
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, (uint)sizeof(ModelPushConstants), &push);
            api.vkCmdBindIndexBuffer(commands, models.IndexPool.Buffer.Handle, 0, VkIndexType.Uint32);
            if (cascadeLists)
            {
                api.vkCmdDrawIndexedIndirectCount(commands, gpuDraws.CascadeListBuffer,
                    gpuDraws.CascadeListCommandOffset(kind, cascade), gpuDraws.CascadeListBuffer,
                    GpuSceneDraws.CascadeListCountOffset(kind, cascade), gpuDraws.MaxParts,
                    (uint)GpuSceneDraws.CommandStride);
            }
            else if (kind < 2)
            {
                api.vkCmdDrawIndexedIndirectCount(commands, gpuDraws.BucketBuffer(bucket),
                    (ulong)GpuSceneDraws.CommandOffset, gpuDraws.BucketBuffer(bucket), 0,
                    gpuDraws.MaxParts, (uint)GpuSceneDraws.CommandStride);
            }
        }
    }

    // Skinned actors are normally in directActors, but a character can receive its skeleton after
    // the actor cache pass; include any visible skinned actor that is not already GPU-cached.
    private void CollectDrawActors(SceneActors actors)
    {
        drawActors.Clear();
        drawActors.AddRange(directActors);
        foreach (var actor in actors.Skinned)
        {
            if (cachedByActor.ContainsKey(actor.Id))
                continue;
            if (!drawActors.Contains(actor))
                drawActors.Add(actor);
        }
    }

    // Records all opaque actors into the scene targets. Returns the number of draws recorded.
    // Depth pre-pass of the GPU-driven opaque buckets (phase 1 of the occlusion culling). Recorded inside a depth-only
    // rendering scope before the main pass; Record then shades only the visible surface of each pixel.
    public void RecordDepthPrepass(VkCommandBuffer commands, SceneTargets targets, ulong frameConstants)
    {
        if (!gpuSubmitted || depthPrepassPipeline.IsNull)
            return;
        currentFrameConstants = frameConstants;
        var api = context.Device.Api;
        var viewport = new VkViewport(0, 0, targets.Extent.width, targets.Extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, targets.Extent.width, targets.Extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
        for (var bucket = 0; bucket < 2; bucket++)
        {
            if (meshletsAllowed)
            {
                api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics,
                    bucket == 0 ? meshPrepassPipeline : meshPrepassPipelineNoCull);
                context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
                var meshPush = new ModelPushConstants
                {
                    Frame = frameConstants,
                    Vertices = models.MeshletPool.Buffer.DeviceAddress, // Model.slang meshMain: the meshlet pool
                    DrawData = gpuDraws.DrawDataAddress(bucket),
                };
                api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                    0, (uint)sizeof(ModelPushConstants), &meshPush);
                api.vkCmdDrawMeshTasksIndirectCountEXT(commands, gpuDraws.BucketBuffer(bucket), gpuDraws.MeshCommandOffset,
                    gpuDraws.BucketBuffer(bucket), 0, Math.Min(gpuDraws.MaxParts, (uint)MeshletDrawLimit),
                    (uint)GpuSceneDraws.MeshCommandStride);
                if (MeshletDrawLimit == int.MaxValue)
                    continue;
                // Limited: the vertex path below still draws everything, so the picture stays complete.
            }
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics,
                bucket == 0 ? depthPrepassPipeline : depthPrepassPipelineNoCull);
            context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
            var push = new ModelPushConstants
            {
                Frame = frameConstants,
                DrawData = gpuDraws.DrawDataAddress(bucket),
            };
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, (uint)sizeof(ModelPushConstants), &push);
            api.vkCmdBindIndexBuffer(commands, models.IndexPool.Buffer.Handle, 0, VkIndexType.Uint32);
            api.vkCmdDrawIndexedIndirectCount(commands, gpuDraws.BucketBuffer(bucket),
                (ulong)GpuSceneDraws.CommandOffset, gpuDraws.BucketBuffer(bucket), 0,
                gpuDraws.MaxParts, (uint)GpuSceneDraws.CommandStride);
        }
    }

    private static readonly bool debugGeometryOnly = Environment.GetEnvironmentVariable("VULKAN_DEBUG_GEOMETRY_ONLY") == "1";

    public int Record(VkCommandBuffer commands, SceneTargets targets, CameraState camera,
        MyNewLoddingSettings lodding, SceneActors actors, ulong frameConstants, out int culled,
        bool publishVisibility = true)
    {
        currentFrameConstants = frameConstants;
        var profile = Stopwatch.StartNew();
        var frustum = new Frustum(camera.CullingViewProjection);
        var loddingSettings = MyGlobalLoddingSettings.Default;

        var api = context.Device.Api;
        VkPipeline boundPipeline = VkPipeline.Null;

        var viewport = new VkViewport(0, 0, targets.Extent.width, targets.Extent.height, 0, 1);
        // VULKAN_DEBUG_GEOMETRY_ONLY=1: shade one pixel, so the pass time is its geometry cost (broken picture, measuring only;
        // the depth pre-pass is untouched, so culling and triangle counts stay as they are).
        var scissor = debugGeometryOnly
            ? new VkRect2D(0, 0, 1, 1)
            : new VkRect2D(0, 0, targets.Extent.width, targets.Extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);

        var draws = 0;
        culled = 0;
        LastDirectTriangles = 0;

        // GPU-driven opaque buckets: the culling compute already appended the visible parts, so the
        // CPU issues one indirect draw per bucket (cull/no-cull) instead of one per part.
        if (gpuSubmitted)
        {
            for (var bucket = 0; bucket < 2; bucket++)
            {
                var bucketPipeline = DepthPrepassActive
                    ? (bucket == 0 ? afterPrepassPipeline : afterPrepassPipelineNoCull)
                    : (bucket == 0 ? pipeline : pipelineNoCull);
                api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, bucketPipeline);
                context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);

                var push = new ModelPushConstants
                {
                    Frame = frameConstants,
                    DrawData = gpuDraws.DrawDataAddress(bucket),
                };
                api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                    0, (uint)sizeof(ModelPushConstants), &push);
                api.vkCmdBindIndexBuffer(commands, models.IndexPool.Buffer.Handle, 0, VkIndexType.Uint32);
                api.vkCmdDrawIndexedIndirectCount(commands, gpuDraws.BucketBuffer(bucket),
                    (ulong)GpuSceneDraws.CommandOffset, gpuDraws.BucketBuffer(bucket), 0,
                    gpuDraws.MaxParts, (uint)GpuSceneDraws.CommandStride);
                draws++;
            }

            boundPipeline = pipelineNoCull;
        }

        foreach (var actor in directActors)
        {
            if (!actor.Visible || (actor.Flags & (RenderFlags.SkipInMainView | RenderFlags.SkipInForward)) != 0)
                continue;

            var model = models.Get(actor.Model);
            if (model == null)
                continue;

            var instances = (InstanceBuffer)null;
            var instanceStart = 0;
            var instanceCount = 1;
            if (actor.HasInstances)
            {
                instances = instanceBuffers.Get(actor.InstanceBufferId);
                if (instances?.Buffer == null ||
                    (instances.Type != MyRenderInstanceBufferType.Cube &&
                     instances.Type != MyRenderInstanceBufferType.Generic))
                    continue;

                instanceStart = actor.InstanceStart;
                instanceCount = Math.Min(actor.InstanceCount, instances.Count - instanceStart);
                if (instanceCount <= 0)
                    continue;
            }

            var staticCount = 1;
            var world = default(Matrix);
            if (actor.StaticMatrices != null)
                staticCount = actor.StaticMatrices.Length;
            else
                world = BuildWorld(actors.GetWorldMatrix(actor), actor.Scale, camera.Position);

            // Camera-relative distance to the object origin, as MyLodStrategy uses it
            var cameraRelative = actor.StaticMatrices != null
                ? (Vector3)(actor.StaticTranslation - camera.Position)
                : world.Translation;
            var distance = cameraRelative.Length();

            // Local bounds: the instance range's AABB for cube grids, otherwise the model's union bounds
            var localBounds = actor.LocalAabb ?? model.Bounds;
            var worldBounds = actor.StaticMatrices == null ? localBounds.Transform(world) : localBounds;
            var radius = (worldBounds.Max - worldBounds.Min).Length() * 0.5f;

            if ((actor.Flags & RenderFlags.DrawOutsideViewDistance) == 0 &&
                actor.MaxViewDistance < float.MaxValue && distance - radius > actor.MaxViewDistance)
            {
                culled++;
                continue;
            }

            if (actor.StaticMatrices == null && !frustum.Intersects(worldBounds))
            {
                culled++;
                continue;
            }

            var lodModel = SelectLod(model, distance, actor.Scale, camera, loddingSettings, ref actor.Lod);
            if (lodModel.Vertices is not { DeviceAddress: not 0 } ||
                lodModel.Indices is not { DeviceAddress: not 0 })
                continue;

            // The game calls Render.Draw only for IDs reported visible; this is what makes skinned
            // entities send SetCharacterTransforms (and other per-frame render logic run).
            if (publishVisibility && actor.VisibilityUpdates)
                MyRenderProxy.VisibleObjectsWrite.Add(actor.Id);

            var actorPipeline = (actor.Flags & RenderFlags.NoBackFaceCulling) != 0 || (!NoTwoSidedMask && model.HasTwoSidedMaskedPart)
                ? pipelineNoCull : pipeline;
            if (actorPipeline != boundPipeline)
            {
                api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, actorPipeline);
                context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
                boundPipeline = actorPipeline;
            }

            api.vkCmdBindIndexBuffer(commands, lodModel.Indices.Handle, 0, VkIndexType.Uint32);

            for (var instance = 0; instance < staticCount; instance++)
            {
                var matrix = staticCount == 1 ? world : BuildStaticWorld(actor, camera.Position, instance);
                var colorMask = new Vector4(actor.ColorMaskHsv, actor.Dithering);

                foreach (var part in lodModel.Parts)
                {
                    if (part.IndexCount == 0)
                        continue;

                    // Screen areas and similar can hide/show a single material through UpdateModelProperties
                    var materialFlags = SceneActors.GetMaterialFlags(actor, part.MaterialName);
                    if ((materialFlags & RenderFlags.Visible) == 0)
                        continue;

                    // The skinning compute pass already applied the entity world matrix; a skinned
                    // model with a skeleton uses the deformed stream for all of its parts (the stock
                    // astronaut's parts are MESH too). Without skeleton data the static stream is
                    // used instead (armor plates).
                    var drawMatrix = matrix;
                    var verticesAddress = lodModel.Vertices.DeviceAddress;
                    if (lodModel.Skinned && actor.SkinnedVertexAddress != 0)
                    {
                        drawMatrix = Matrix.Identity;
                        verticesAddress = actor.SkinnedVertexAddress;
                    }

                    if (part.Technique.IsTransparent())
                    {
                        if (part.Transparent != null)
                        {
                            transparentDraws.Add(new TransparentDraw
                            {
                                Actor = actor,
                                Lod = lodModel,
                                Part = part,
                                World = drawMatrix,
                                Vertices = verticesAddress,
                                Instances = instances,
                                InstanceStart = instanceStart,
                                InstanceCount = instances != null ? instanceCount : 1,
                            });
                        }

                        continue;
                    }

                    if (!IsOpaque(part.Technique))
                        continue;

                    ResolveTextures(actor, part, out var cm, out var ng, out var ext, out var alpha);
                    var material = BuildMaterial(actor, part, lodModel, instances != null, cm, ng, ext, alpha,
                        (materialFlags & RenderFlags.MetalnessColorable) != 0);
                    if (instances?.Type == MyRenderInstanceBufferType.Generic)
                        material.Flags |= DrawMaterial.GenericInstanced;
                    var materialAllocation = context.Transient.Allocate<DrawMaterial>();
                    materialAllocation.As<DrawMaterial>() = material;

                    // Shader uses dot(position, row), so each float4 is a column of the XNA matrix
                    var worldT = Matrix.Transpose(drawMatrix);
                    var push = new ModelPushConstants
                    {
                        World0 = new Vector4(worldT.M11, worldT.M12, worldT.M13, worldT.M14),
                        World1 = new Vector4(worldT.M21, worldT.M22, worldT.M23, worldT.M24),
                        World2 = new Vector4(worldT.M31, worldT.M32, worldT.M33, worldT.M34),
                        World3 = new Vector4(worldT.M41, worldT.M42, worldT.M43, worldT.M44),
                        ColorMaskHsv = colorMask,
                        Frame = frameConstants,
                        Material = materialAllocation.Address,
                        Vertices = verticesAddress,
                        Instances = instances?.Buffer.DeviceAddress ?? 0,
                        InstanceStart = (uint)instanceStart,
                    };

                    api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                        0, (uint)sizeof(ModelPushConstants), &push);
                    api.vkCmdDrawIndexed(commands, (uint)part.IndexCount, (uint)instanceCount,
                        (uint)part.IndexStart, 0, 0);
                    LastDirectTriangles += (uint)(part.IndexCount / 3 * instanceCount);
                    draws++;
                }
            }
        }

        return draws;
    }

    // Direct (skinned/model-less) actors are not in the GPU opaque buckets, so they need an explicit
    // draw into the reflection probe. Skinned vertices were deformed relative to the current camera;
    // shift them to the probe's captured position.
    public int RecordProbeActors(VkCommandBuffer commands, SceneTargets targets, CameraState camera,
        CameraState currentCamera, SceneActors actors, MyNewLoddingSettings lodding, ulong frameConstants)
    {
        CollectDrawActors(actors);
        if (drawActors.Count == 0)
            return 0;

        var api = context.Device.Api;
        var frustum = new Frustum(camera.CullingViewProjection);
        var delta = (Vector3)(currentCamera.Position - camera.Position);
        var boundPipeline = VkPipeline.Null;
        var draws = 0;

        foreach (var actor in drawActors)
        {
            if (!actor.Visible || (actor.Flags & RenderFlags.SkipInForward) != 0)
                continue;

            var model = models.Get(actor.Model);
            if (model == null)
                continue;

            var instances = (InstanceBuffer)null;
            var instanceStart = 0;
            var instanceCount = 1;
            if (actor.HasInstances)
            {
                instances = instanceBuffers.Get(actor.InstanceBufferId);
                if (instances?.Buffer == null ||
                    (instances.Type != MyRenderInstanceBufferType.Cube &&
                     instances.Type != MyRenderInstanceBufferType.Generic))
                    continue;

                instanceStart = actor.InstanceStart;
                instanceCount = Math.Min(actor.InstanceCount, instances.Count - instanceStart);
                if (instanceCount <= 0)
                    continue;
            }

            var staticCount = 1;
            var world = default(Matrix);
            if (actor.StaticMatrices != null)
                staticCount = actor.StaticMatrices.Length;
            else
                world = BuildWorld(actors.GetWorldMatrix(actor), actor.Scale, camera.Position);

            var cameraRelative = actor.StaticMatrices != null
                ? (Vector3)(actor.StaticTranslation - camera.Position)
                : world.Translation;
            var distance = cameraRelative.Length();

            var localBounds = actor.LocalAabb ?? model.Bounds;
            var worldBounds = actor.StaticMatrices == null ? localBounds.Transform(world) : localBounds;
            var radius = (worldBounds.Max - worldBounds.Min).Length() * 0.5f;

            if ((actor.Flags & RenderFlags.DrawOutsideViewDistance) == 0 &&
                actor.MaxViewDistance < float.MaxValue && distance - radius > actor.MaxViewDistance)
                continue;

            if (actor.StaticMatrices == null && !frustum.Intersects(worldBounds))
                continue;

            // The local astronaut surrounds a first-person probe; rendering it would fill the
            // reflection with the inside of the helmet. Keep it for third-person distances.
            if ((actor.SkeletonBones != null || actor.SkinTransforms != null) && distance - radius < 0.5f)
                continue;

            var lodModel = SelectLod(model, distance, actor.Scale, camera,
                MyGlobalLoddingSettings.Default, ref actor.Lod);
            if (lodModel.Vertices is not { DeviceAddress: not 0 } ||
                lodModel.Indices is not { DeviceAddress: not 0 })
                continue;
            var actorPipeline = (actor.Flags & RenderFlags.NoBackFaceCulling) != 0 || (!NoTwoSidedMask && model.HasTwoSidedMaskedPart)
                ? probePipelineNoCull
                : probePipeline;
            if (actorPipeline != boundPipeline)
            {
                api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, actorPipeline);
                context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
                boundPipeline = actorPipeline;
            }

            api.vkCmdBindIndexBuffer(commands, lodModel.Indices.Handle, 0, VkIndexType.Uint32);

            for (var instance = 0; instance < staticCount; instance++)
            {
                var matrix = staticCount == 1 ? world : BuildStaticWorld(actor, camera.Position, instance);
                var colorMask = new Vector4(actor.ColorMaskHsv, actor.Dithering);

                foreach (var part in lodModel.Parts)
                {
                    if (part.IndexCount == 0)
                        continue;

                    var materialFlags = SceneActors.GetMaterialFlags(actor, part.MaterialName);
                    if ((materialFlags & RenderFlags.Visible) == 0)
                        continue;

                    var drawMatrix = matrix;
                    var verticesAddress = lodModel.Vertices.DeviceAddress;
                    if (lodModel.Skinned && actor.SkinnedVertexAddress != 0)
                    {
                        drawMatrix = Matrix.CreateTranslation(delta);
                        verticesAddress = actor.SkinnedVertexAddress;
                    }

                    if (!IsOpaque(part.Technique))
                        continue;

                    ResolveTextures(actor, part, out var cm, out var ng, out var ext, out var alpha);
                    var material = BuildMaterial(actor, part, lodModel, instances != null, cm, ng, ext, alpha,
                        (materialFlags & RenderFlags.MetalnessColorable) != 0);
                    if (instances?.Type == MyRenderInstanceBufferType.Generic)
                        material.Flags |= DrawMaterial.GenericInstanced;
                    var materialAllocation = context.Transient.Allocate<DrawMaterial>();
                    materialAllocation.As<DrawMaterial>() = material;

                    var worldT = Matrix.Transpose(drawMatrix);
                    var push = new ModelPushConstants
                    {
                        World0 = new Vector4(worldT.M11, worldT.M12, worldT.M13, worldT.M14),
                        World1 = new Vector4(worldT.M21, worldT.M22, worldT.M23, worldT.M24),
                        World2 = new Vector4(worldT.M31, worldT.M32, worldT.M33, worldT.M34),
                        World3 = new Vector4(worldT.M41, worldT.M42, worldT.M43, worldT.M44),
                        ColorMaskHsv = colorMask,
                        Frame = frameConstants,
                        Material = materialAllocation.Address,
                        Vertices = verticesAddress,
                        Instances = instances?.Buffer.DeviceAddress ?? 0,
                        InstanceStart = (uint)instanceStart,
                    };

                    api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                        0, (uint)sizeof(ModelPushConstants), &push);
                    api.vkCmdDrawIndexed(commands, (uint)part.IndexCount, (uint)instanceCount,
                        (uint)part.IndexStart, 0, 0);
                    draws++;
                }
            }
        }

        return draws;
    }

    // Transparent pass into the OIT accumulation/reveal targets. Order-independent, so the CPU no
    // longer sorts; the composite pass resolves it over the opaque color.
    private static readonly bool debugTransparent = Environment.GetEnvironmentVariable("VULKAN_DEBUG_TRANSPARENT") == "1";
    private long debugTransparentLog;

    public int RecordTransparent(VkCommandBuffer commands, SceneTargets targets, ulong frameConstants)
    {
        if (TransparentOnGpu)
        {
            var viewportGpu = new VkViewport(0, 0, targets.Extent.width, targets.Extent.height, 0, 1);
            var scissorGpu = debugGeometryOnly
                ? new VkRect2D(0, 0, 1, 1)
                : new VkRect2D(0, 0, targets.Extent.width, targets.Extent.height);
            context.Device.Api.vkCmdSetViewport(commands, 0, 1, &viewportGpu);
            context.Device.Api.vkCmdSetScissor(commands, 0, 1, &scissorGpu);
            RecordTransparentGpu(commands, frameConstants, targets.DepthReadOnlySlot);
            LastTransparentMs = 0;
            return 0;
        }

        if (transparentDraws.Count == 0)
        {
            LastTransparentMs = 0;
            return 0;
        }

        var profile = Stopwatch.StartNew();
        var api = context.Device.Api;
        var viewport = new VkViewport(0, 0, targets.Extent.width, targets.Extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, targets.Extent.width, targets.Extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);

        var draws = 0;
        var boundTransparent = VkPipeline.Null;

        foreach (var draw in transparentDraws)
        {
            if (draw.Lod.Indices == null || draw.Lod.Indices.Handle == VkBuffer.Null ||
                draw.Vertices == 0)
                continue;
            var transparent = draw.Part.Transparent;
            var actorPipeline = transparent.TriangleFaceCulling
                ? pipelineTransparent
                : pipelineTransparentNoCull;
            if (actorPipeline != boundTransparent)
            {
                api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, actorPipeline);
                context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
                boundTransparent = actorPipeline;
            }

            api.vkCmdBindIndexBuffer(commands, draw.Lod.Indices.Handle, 0, VkIndexType.Uint32);

            var colorTexture = draw.Part.TransparentColorTexture;
            var glossTexture = draw.Part.TransparentGlossTexture;
            if (SceneActors.TryGetTextureChange(draw.Actor, draw.Part.MaterialName, out var textureChange))
            {
                if (!string.IsNullOrEmpty(textureChange.ColorMetalFileName))
                    colorTexture = GetChangedTexture(textureChange.ColorMetalFileName,
                        TextureCache.TextureKind.ColorMetal);
                if (!string.IsNullOrEmpty(textureChange.NormalGlossFileName))
                    glossTexture = GetChangedTexture(textureChange.NormalGlossFileName,
                        TextureCache.TextureKind.NormalGloss);
            }

            var materialData = new DrawTransparentMaterial
            {
                Color = transparent.Color,
                ColorAdd = transparent.ColorAdd,
                LightMultiplier = transparent.LightMultiplier,
                Params = new Vector4(transparent.Reflectivity, transparent.Fresnel,
                    transparent.GlossTextureAdd, transparent.SpecularColorFactor),
                Params2 = new Vector4(transparent.Gloss, transparent.ReflectionShadow,
                    transparent.AlphaSaturation, 0f),
                ColorTexture = TextureCache.SlotOf(colorTexture),
                GlossTexture = TextureCache.SlotOf(glossTexture),
                Flags = (transparent.AlphaCutout ? 1u : 0u) | (draw.Instances != null ? 2u : 0u),
            };
            var materialAllocation = context.Transient.Allocate<DrawTransparentMaterial>();
            materialAllocation.As<DrawTransparentMaterial>() = materialData;

            var worldT = Matrix.Transpose(draw.World);
            var push = new TransparentPushConstants
            {
                World0 = new Vector4(worldT.M11, worldT.M12, worldT.M13, worldT.M14),
                World1 = new Vector4(worldT.M21, worldT.M22, worldT.M23, worldT.M24),
                World2 = new Vector4(worldT.M31, worldT.M32, worldT.M33, worldT.M34),
                World3 = new Vector4(worldT.M41, worldT.M42, worldT.M43, worldT.M44),
                Frame = frameConstants,
                Material = materialAllocation.Address,
                Vertices = draw.Vertices,
                Instances = draw.Instances?.Buffer.DeviceAddress ?? 0,
                InstanceStart = (uint)draw.InstanceStart,
                DepthTexture = targets.DepthReadOnlySlot,
            };

            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, (uint)sizeof(TransparentPushConstants), &push);
            api.vkCmdDrawIndexed(commands, (uint)draw.Part.IndexCount, (uint)draw.InstanceCount,
                (uint)draw.Part.IndexStart, 0, 0);
            draws++;
        }

        // VULKAN_DEBUG_TRANSPARENT=1: transparent path counts every 5 s.
        if (debugTransparent && Environment.TickCount64 - debugTransparentLog > 5000)
        {
            debugTransparentLog = Environment.TickCount64;
            RenderLog.Info($"Transparent: {transparentActors.Count} actors, {transparentDraws.Count} draws listed, " +
                           $"{draws} recorded");
        }
        transparentDraws.Clear();
        LastTransparentMs = profile.Elapsed.TotalMilliseconds;
        return draws;
    }

    private static GpuLod SelectLod(GpuModel model, float distance, float scale, CameraState camera,
        MyGlobalLoddingSettings settings, ref int actorLod)
    {
        var normalizedScale = scale > 0f ? scale : 1f;
        var lodDistance = (distance / normalizedScale * camera.LodCoefficient /
                           Math.Max(Config.EffectiveModelDetail, 0.01f) + settings.ObjectDistanceAdd)
                          * settings.ObjectDistanceMult;

        GpuLod lod;
        if (settings.EnableLodSelection)
        {
            actorLod = Math.Clamp(settings.LodSelection, 0, model.LodCount - 1);
            lod = model.Lods[actorLod];
        }
        else if (settings.IsUpdateEnabled)
        {
            lod = model.SelectLod(lodDistance, ref actorLod, settings.HisteresisRatio);
        }
        else
        {
            actorLod = Math.Clamp(actorLod, 0, model.LodCount - 1);
            lod = model.Lods[actorLod];
        }

        return lod;
    }

    // Render origin: GPU actor records store translations relative to this double-precision point near the camera;
    // every camera position handed to the GPU culling / record consumers is made relative to it as well. It moves
    // (and every record is rebuilt once) when the camera is more than RebaseDistance away: 8 km keeps float steps
    // under 0.5 mm. VULKAN_ABSOLUTE_RECORDS=1 keeps the origin at zero (old behaviour, for comparison).
    private const double RebaseDistance = 8000.0;
    private static readonly bool absoluteRecords = Environment.GetEnvironmentVariable("VULKAN_ABSOLUTE_RECORDS") == "1";
    private Vector3D renderOrigin;
    private bool renderOriginSet;
    private bool rebasingOrigin;

    public Vector3D RenderOrigin => renderOrigin;

    private void UpdateRenderOrigin(SceneActors actors, Vector3D cameraPosition)
    {
        if (absoluteRecords)
            return;
        if (renderOriginSet && Vector3D.DistanceSquared(cameraPosition, renderOrigin) <= RebaseDistance * RebaseDistance)
            return;
        var start = Stopwatch.GetTimestamp();
        renderOrigin = cameraPosition;
        renderOriginSet = true;
        rebasingOrigin = true;
        try
        {
            for (var i = 0; i < cachedActors.Count; i++)
            {
                if (!cachedActors[i].Dead)
                    BuildActorState(actors, cachedActors[i], i);
            }
        }
        finally
        {
            rebasingOrigin = false;
        }
        RenderLog.Info($"Render origin moved to {renderOrigin}: {cachedActors.Count} records rebuilt in " +
                       $"{(Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency:F1} ms");
    }

    private static Matrix BuildWorld(MatrixD worldD, float scale, Vector3D cameraPosition)
    {
        var world = (Matrix)worldD;
        world.Translation = (Vector3)(worldD.Translation - cameraPosition);

        if (scale != 1f)
        {
            world.M11 *= scale;
            world.M12 *= scale;
            world.M13 *= scale;
            world.M21 *= scale;
            world.M22 *= scale;
            world.M23 *= scale;
            world.M31 *= scale;
            world.M32 *= scale;
            world.M33 *= scale;
        }

        return world;
    }

    // MyStaticGroupComponent: the group matrix is the translation, local matrices are relative to it
    private static Matrix BuildStaticWorld(SceneActor actor, Vector3D cameraPosition, int index)
    {
        var world = actor.StaticMatrices[index];
        world.Translation += (Vector3)(actor.StaticTranslation - cameraPosition);
        return world;
    }

    // Texture slots including ChangeMaterialTexture replacements (cockpit/LCD screens).
    private void ResolveTextures(SceneActor actor, ModelPart part,
        out TextureCache.Entry colorMetal, out TextureCache.Entry normalGloss,
        out TextureCache.Entry extensions, out TextureCache.Entry alphamask)
    {
        colorMetal = part.ColorMetal;
        normalGloss = part.NormalGloss;
        extensions = part.Extensions;
        alphamask = part.Alphamask;

        // Voxel debris (ore/stone floating objects): the voxel material's near texture set, side (XZnY) maps for
        // colour/normal/extensions and the top (Y) colour map in the alphamask slot (Scene/Model.slang).
        if (actor.VoxelDebrisMaterial >= 0)
        {
            var materials = VoxelMaterials?.Invoke();
            if (materials != null && actor.VoxelDebrisMaterial < materials.Length &&
                materials[actor.VoxelDebrisMaterial].TextureSets is { Length: > 0 } sets)
            {
                var set = sets[0];
                // Stock near texture scale (Voxel.slang sampleMaterial: DistanceAndScale.x x TilingMultiplier 2).
                var tiling = materials[actor.VoxelDebrisMaterial].StandardTilingSetup;
                if (tiling.DistanceAndScale.X <= 0f)
                    tiling = materials[actor.VoxelDebrisMaterial].SimpleTilingSetup;
                actor.VoxelDebrisScale = tiling.DistanceAndScale.X > 0f ? tiling.DistanceAndScale.X * 2f : 4f;
                colorMetal = DebrisTexture(set.ColorMetalXZnY, TextureCache.TextureKind.ColorMetal);
                normalGloss = DebrisTexture(set.NormalGlossXZnY, TextureCache.TextureKind.NormalGloss);
                extensions = DebrisTexture(set.ExtXZnY, TextureCache.TextureKind.Extensions);
                alphamask = DebrisTexture(set.ColorMetalY, TextureCache.TextureKind.ColorMetal) ?? colorMetal;
            }
            return;
        }

        if (!SceneActors.TryGetTextureChange(actor, part.MaterialName, out var change))
            return;

        if (!string.IsNullOrEmpty(change.ColorMetalFileName))
            colorMetal = GetChangedTexture(change.ColorMetalFileName, TextureCache.TextureKind.ColorMetal);
        if (!string.IsNullOrEmpty(change.NormalGlossFileName))
            normalGloss = GetChangedTexture(change.NormalGlossFileName, TextureCache.TextureKind.NormalGloss);
        if (!string.IsNullOrEmpty(change.ExtensionsFileName))
            extensions = GetChangedTexture(change.ExtensionsFileName, TextureCache.TextureKind.Extensions);
        if (!string.IsNullOrEmpty(change.AlphamaskFileName))
            alphamask = GetChangedTexture(change.AlphamaskFileName, TextureCache.TextureKind.Alphamask);
    }

    // ChangeMaterialTexture (skins, LCDs) resolves the same few file names for thousands of parts; the
    // TextureCache lookup normalizes the path and builds a key string every time (measured: ~0.7 s of a
    // 10.9k-actor part-cache rebuild). File-backed entries are memoized by raw name; generated targets and
    // misses are not cached (a generated name can be created later), and unloaded entries are re-resolved.
    private readonly Dictionary<(string Name, TextureCache.TextureKind Kind), TextureCache.Entry> changedTextures = new();

    private TextureCache.Entry GetChangedTexture(string fileName, TextureCache.TextureKind kind)
    {
        if (changedTextures.TryGetValue((fileName, kind), out var cachedEntry) && !cachedEntry.Unloaded)
            return cachedEntry;

        var entry = textures.Get(NormalizeAssetPath(fileName), waitTillLoaded: false, kind);
        if (entry is { IsGenerated: false })
            changedTextures[(fileName, kind)] = entry;
        else
            changedTextures.Remove((fileName, kind));
        return entry;
    }

    private static string NormalizeAssetPath(string path) =>
        path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

    // The game's voxel materials (VoxelPass.Materials), for voxel-debris actors.
    public Func<VRage.MyRenderVoxelMaterialData[]> VoxelMaterials { get; set; }

    private TextureCache.Entry DebrisTexture(string path, TextureCache.TextureKind kind) =>
        string.IsNullOrWhiteSpace(path) ? null : GetChangedTexture(path, kind);

    private static DrawMaterial BuildMaterial(SceneActor actor, ModelPart part, GpuLod lod, bool instanced,
        TextureCache.Entry colorMetal, TextureCache.Entry normalGloss,
        TextureCache.Entry extensions, TextureCache.Entry alphamask, bool metalnessColorable)
    {
        var flags = 0u;
        if (colorMetal != null) flags |= DrawMaterial.HasColorMetal;
        if (normalGloss != null) flags |= DrawMaterial.HasNormalGloss;
        if (extensions != null) flags |= DrawMaterial.HasExtensions;
        if (alphamask != null) flags |= DrawMaterial.HasAlphamask;
        if (lod.HasTangents) flags |= DrawMaterial.HasTangent;
        if (part.Technique is MyMeshDrawTechnique.ALPHA_MASKED
            or MyMeshDrawTechnique.ALPHA_MASKED_SINGLE_SIDED
            or MyMeshDrawTechnique.DECAL_CUTOUT)
            flags |= DrawMaterial.AlphaMasked;
        if (part.Technique == MyMeshDrawTechnique.DECAL_CUTOUT)
            flags |= DrawMaterial.Decal;
        if (instanced)
            flags |= DrawMaterial.Instanced;
        if (metalnessColorable)
            flags |= DrawMaterial.MetalnessColorable;
        // LCD/offscreen targets are written without an alpha channel we control (their alpha is the
        // panel background alpha). Never use that as metalness; stock screen materials are non-metal
        // and rely on their emissive add map, which is what keeps the display readable in shadow.
        if (colorMetal is { IsGenerated: true })
            flags |= DrawMaterial.Screen;
        if (actor.VoxelDebrisMaterial >= 0)
        {
            // Triplanar voxel material: no model tangents, no alpha test; the emissive slot carries the tiling.
            flags = (flags & ~(DrawMaterial.HasTangent | DrawMaterial.AlphaMasked | DrawMaterial.HasAlphamask)) |
                    DrawMaterial.VoxelDebris;
            return new DrawMaterial
            {
                ColorMulEmissive = new Vector4(Vector3.One, actor.VoxelDebrisScale),
                ColorMetal = TextureCache.SlotOf(colorMetal),
                NormalGloss = TextureCache.SlotOf(normalGloss),
                Extensions = TextureCache.SlotOf(extensions),
                Alphamask = TextureCache.SlotOf(alphamask),
                Flags = flags,
                DepthBias = actor.DepthBias,
            };
        }

        var colorMul = actor.ColorMul;
        var emissivity = actor.Emissivity;
        if (actor.MaterialOverrides != null && !string.IsNullOrEmpty(part.MaterialName) &&
            actor.MaterialOverrides.TryGetValue(part.MaterialName, out var materialOverride))
        {
            if (materialOverride.ColorMul.HasValue)
                colorMul = materialOverride.ColorMul.Value;
            if (materialOverride.Emissivity.HasValue)
                emissivity = materialOverride.Emissivity.Value;
        }

        return new DrawMaterial
        {
            ColorMulEmissive = new Vector4(colorMul, emissivity),
            ColorMetal = TextureCache.SlotOf(colorMetal),
            NormalGloss = TextureCache.SlotOf(normalGloss),
            Extensions = TextureCache.SlotOf(extensions),
            Alphamask = TextureCache.SlotOf(alphamask),
            Flags = flags,
            DepthBias = actor.DepthBias,
        };
    }

    // VULKAN_DEBUG_MODEL=<substring>: logs every part (material, technique, drawn) of matching models once.
    private static readonly string debugModelFilter =
        Environment.GetEnvironmentVariable("VULKAN_DEBUG_MODEL") is { Length: > 0 } filter ? filter : null;
    private static readonly HashSet<string> debugModelLogged = new();

    // VULKAN_NO_TWO_SIDED_MASK=1: the old behaviour (ALPHA_MASKED parts culled unless the actor has NoBackFaceCulling).
    private static readonly bool NoTwoSidedMask = Environment.GetEnvironmentVariable("VULKAN_NO_TWO_SIDED_MASK") == "1";

    private static bool IsOpaque(MyMeshDrawTechnique technique) =>
        technique is MyMeshDrawTechnique.MESH
            or MyMeshDrawTechnique.ALPHA_MASKED
            or MyMeshDrawTechnique.ALPHA_MASKED_SINGLE_SIDED
            or MyMeshDrawTechnique.DECAL_CUTOUT
            or MyMeshDrawTechnique.MESH_INSTANCED
            or MyMeshDrawTechnique.MESH_INSTANCED_GENERIC;

    public void Dispose()
    {
        foreach (var buffer in partBuffers)
            buffer?.Dispose();
        foreach (var buffer in rangeBuffers)
            buffer?.Dispose();
        foreach (var buffer in lodStateBuffers)
            buffer?.Dispose();
        foreach (var buffer in blasTableBuffers)
            buffer?.Dispose();

        var api = context.Device.Api;
        gpuDraws.Dispose();
        if (shadowMaps != null)
        {
            foreach (var map in shadowMaps)
                map.Dispose();
        }
        if (staticShadowMaps != null)
        {
            foreach (var map in staticShadowMaps)
                map.Dispose();
        }
        if (shadowPipeline != VkPipeline.Null)
            context.Release(() => context.Device.Api.vkDestroyPipeline(shadowPipeline, null));
        if (shadowPipelineNoCull != VkPipeline.Null)
            context.Release(() => context.Device.Api.vkDestroyPipeline(shadowPipelineNoCull, null));
        foreach (var prepassPipeline in new[] { depthPrepassPipeline, depthPrepassPipelineNoCull, meshPrepassPipeline,
                     meshPrepassPipelineNoCull, afterPrepassPipeline,
                     afterPrepassPipelineNoCull })
        {
            if (prepassPipeline != VkPipeline.Null)
                context.Release(() => context.Device.Api.vkDestroyPipeline(prepassPipeline, null));
        }
        visibilityBuffer?.Dispose();
        foreach (var readback in visibilityReadback)
            readback?.Dispose();
        hizBuffer?.Dispose();
        DisposeCubeCull();
        DisposeTransparentGpu();
        DisposeTreeCull();
        var hizHandle = hizPipeline;
        if (hizHandle != VkPipeline.Null)
            context.Release(() => context.Device.Api.vkDestroyPipeline(hizHandle, null));
        var instanceCullHandle = instanceCullPipeline;
        if (instanceCullHandle != VkPipeline.Null)
            context.Release(() => context.Device.Api.vkDestroyPipeline(instanceCullHandle, null));
        var skyOcclusionHandle = skyOcclusionPipeline;
        context.Release(() => context.Device.Api.vkDestroyPipeline(skyOcclusionHandle, null));
        var cullHandle = pipeline;
        var noCullHandle = pipelineNoCull;
        var probeHandle = probePipeline;
        var probeNoCullHandle = probePipelineNoCull;
        var transparentCull = pipelineTransparent;
        var transparentNoCull = pipelineTransparentNoCull;
        var glassDepth = pipelineGlassDepth;
        var glassDepthNoCull = pipelineGlassDepthNoCull;
        var skinning = skinningPipeline;
        var palette = palettePipeline;
        context.Release(() =>
        {
            api.vkDestroyPipeline(cullHandle, null);
            api.vkDestroyPipeline(noCullHandle, null);
            api.vkDestroyPipeline(probeHandle, null);
            api.vkDestroyPipeline(probeNoCullHandle, null);
            api.vkDestroyPipeline(transparentCull, null);
            api.vkDestroyPipeline(transparentNoCull, null);
            api.vkDestroyPipeline(glassDepth, null);
            api.vkDestroyPipeline(glassDepthNoCull, null);
            api.vkDestroyPipeline(skinning, null);
            api.vkDestroyPipeline(palette, null);
        });
    }
}
