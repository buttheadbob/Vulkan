using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using ClientPlugin.Render.Models;
using ClientPlugin.Render.Platform;
using ClientPlugin.Render.Scene;
using ClientPlugin.Render.Sprites;
using ClientPlugin.Render.Textures;
using ClientPlugin.Render.Vulkan;
using ClientPlugin.Testing;
using ClientPlugin.Settings;
using Vortice.Vulkan;
using VRage;
using VRage.FileSystem;
using VRage.Library.Utils;
using VRage.Profiler;
using VRage.Utils;
using VRageMath;
using VRageRender;
using VRageRender.Messages;
using VRageRender.Profiler;

namespace ClientPlugin.Render;

// The game's renderer interface, implemented on Vulkan. Replaces MyDX11Render.
// The game's own render thread (MyRenderThread) drives it:
// CreateDevice -> { ApplySettings on changes, Draw, Present } -> DisposeDevice.
public sealed class VulkanRender : IMyRender
{
    private readonly GameWindowBridge window;
    private readonly MySharedData sharedData = new();
    private readonly MyNullRenderProfiler profiler = new();
    private readonly MessageQueueProcessor messages;

    private VulkanInstance instance;
    private VkSurfaceKHR surface;
    private VulkanDevice device;
    private VulkanSwapchain swapchain;
    private FrameLoop frameLoop;
    private GpuContext gpu;
    private TextureCache textures;
    private GuiRenderer gui;
    private FrameCapture capture;
    private GameScreenshot screenshot;
    private HighlightPass highlightPass;
    private DecalPass decalPass;
    private SpotShadowMaps spotShadows;
    private int lastSpotShadowCount;
    private long lastParticleLightLog;
    private readonly Stopwatch animationClock = Stopwatch.StartNew();
    private static readonly bool flatAmbient = Environment.GetEnvironmentVariable("VULKAN_FLAT_AMBIENT") == "1";
    private static readonly float skyboxScale = ParseDebugFloat("VULKAN_SKYBOX_SCALE", 1f);
    private int loggedVoxelDebris;
    private GpuProfiler gpuProfiler;
    private SceneTargets sceneTargets;
    private ExposurePass exposurePass;
    private BloomPass bloomPass;
    private SkyboxPass skyboxPass;
    private ulong lastFrameConstants;
    private bool loggedCameraUp;
    private BillboardPass billboards;
    private ThrusterPass thrusters;
    private readonly ThrusterEffects thrusterEffects = new();
    private CompositePass composite;
    private SsaoPass ssaoPass;
    private HdrOutputPass hdrOutputPass;
    private VolumetricPass volumetricPass;
    private static readonly int? forcedVolumetric =
        int.TryParse(Environment.GetEnvironmentVariable("VULKAN_VOLUMETRIC"), out var volumetricLevel) ? volumetricLevel : null;
    private FxaaPass fxaa;
    private IUpscaler upscaler;
    private MotionFillPass motionFill;    private VkFormat compositeFormat;
    private GpuBuffer renderSettingsBuffer;
    private int renderSettingsDirty;
    private ModelCache models;
    private AccelerationStructures accelerationStructures;
    private RtShadowMaskPass rtShadowMask;
    private RtReflectionPass rtReflections;
    private RtGiPass rtGi;
    private RtGovernor rtGovernor;
    private int Governed(RtGovernor.Feature feature, int level) =>
        rtGovernor == null || !Config.Current.AdaptiveRayTracing ? level : rtGovernor.Apply(feature, level);
    private static readonly int? forcedRtGi =
        int.TryParse(Environment.GetEnvironmentVariable("VULKAN_RT_GI"), out var giLevel) ? giLevel : null;
    private int RtGiLevel => rtGi == null ? 0
        : Math.Clamp(forcedRtGi ?? Governed(RtGovernor.Feature.GlobalIllumination, (int)Config.Current.RayTracedGlobalIllumination), 0, 3);
    private static readonly float? forcedGiStrength =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_GI_STRENGTH"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var giStrength) ? giStrength : null;
    private static readonly int? forcedRtReflections =
        int.TryParse(Environment.GetEnvironmentVariable("VULKAN_RT_REFLECTIONS"), out var reflectionLevel) ? reflectionLevel : null;
    private int RtReflectionLevel => rtReflections == null ? 0
        : Math.Clamp(forcedRtReflections ?? Governed(RtGovernor.Feature.Reflections, (int)Config.Current.RayTracedReflections), 0, 3);
    private static readonly int? forcedRtAo =
        int.TryParse(Environment.GetEnvironmentVariable("VULKAN_RTAO"), out var aoLevel) ? aoLevel : null;
    private int RtAoLevel => accelerationStructures == null ? 0
        : Math.Clamp(forcedRtAo ?? Governed(RtGovernor.Feature.AmbientOcclusion, (int)Config.Current.RayTracedAmbientOcclusion), 0, 3);
    private static readonly bool rtNoTrace = Environment.GetEnvironmentVariable("VULKAN_RT_NO_TRACE") == "1";
    private static readonly bool debugRt = Environment.GetEnvironmentVariable("VULKAN_DEBUG_RT") == "1";
    private long debugRtFrames;
    private static readonly int? forcedRtShadows =
        int.TryParse(Environment.GetEnvironmentVariable("VULKAN_RT_SHADOWS"), out var level) ? level : null;
    private InstanceBuffers instanceBuffers;
    private ModelPass modelPass;
    private VoxelPass voxelPass;
    private DebugDrawPass debugDraw;
    private AtmospherePass atmospherePass;
    private CloudPass cloudPass;
    private ParticlePass particlePass;
    private SkyOcclusionMap skyOcclusion;
    private TerrainShadowMap terrainShadow;
    private static readonly bool noTerrainShadow = Environment.GetEnvironmentVariable("VULKAN_NO_TERRAIN_SHADOW") == "1";

    private readonly CameraState camera = new();
    private readonly SceneActors actors = new();
    private FrameConstants lastFrameConstantsData;
    private uint lastStaticIblSlot;
    private uint lastStaticIblMips;
    private ProbePass probePass;
    private readonly SceneLights sceneLights = new();
    private LightClusters lightClusters;
    private MyPostprocessSettings postprocessSettings = MyPostprocessSettings.Default;
    private readonly string debugLookAtModel = Environment.GetEnvironmentVariable("VULKAN_DEBUG_LOOKAT");
    private readonly bool debugVoxel = Environment.GetEnvironmentVariable("VULKAN_DEBUG_VOXEL") == "1";
    private readonly bool debugLookAtDark = Environment.GetEnvironmentVariable("VULKAN_DEBUG_DARK") == "1";
    private readonly bool debugLookAtTop = Environment.GetEnvironmentVariable("VULKAN_DEBUG_TOP") == "1";
    private readonly string debugTurn = Environment.GetEnvironmentVariable("VULKAN_DEBUG_TURN");
    private static readonly bool debugNoBloom = Environment.GetEnvironmentVariable("VULKAN_NO_BLOOM") == "1";
    private static readonly bool debugLights = Environment.GetEnvironmentVariable("VULKAN_DEBUG_LIGHTS") == "1";
    private static readonly bool debugNoTransparent = Environment.GetEnvironmentVariable("VULKAN_NO_TRANSPARENT") == "1";
    private readonly bool noSkyOcclusion = Environment.GetEnvironmentVariable("VULKAN_NO_SKY_OCCLUSION") == "1";
    // Test aid: VULKAN_DEBUG_WETNESS=<0..1> forces the rain wetness amount.
    private readonly float debugWetness =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_DEBUG_WETNESS"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var wet) ? Math.Clamp(wet, 0f, 1f) : -1f;
    private float rainWetness;
    private double lastWetnessTime;
    private bool skyOcclusionPrepared;
    private (ulong Address, uint Count) frameLights;
    private bool skyOcclusionRender;
    private int skyOcclusionAge;
    private readonly System.Diagnostics.Stopwatch debugTurnClock = System.Diagnostics.Stopwatch.StartNew();
    private readonly float debugLookAtDistance = ParseDebugFloat("VULKAN_DEBUG_DISTANCE", 9f);
    private readonly float debugDecalCamera = ParseDebugFloat("VULKAN_DEBUG_DECAL_CAMERA", 0f);
    private readonly float debugSpotCamera = ParseDebugFloat("VULKAN_DEBUG_SPOT_CAMERA", 0f);
    private static readonly int? spotShadowOverride =
        int.TryParse(Environment.GetEnvironmentVariable("VULKAN_SPOT_SHADOWS"), out var spots) ? spots : null;
    private readonly bool debugShadowMap = Environment.GetEnvironmentVariable("VULKAN_DEBUG_VIEW") == "9";
    // VULKAN_DEBUG_SPOT_MAP=1: the first spot-light shadow map instead of the scene (like VULKAN_DEBUG_VIEW=9).
    private readonly bool debugSpotMap = Environment.GetEnvironmentVariable("VULKAN_DEBUG_SPOT_MAP") == "1";
    private readonly bool debugSsr = Environment.GetEnvironmentVariable("VULKAN_DEBUG_VIEW") == "10";
    private readonly bool debugSsrColor = Environment.GetEnvironmentVariable("VULKAN_DEBUG_VIEW") == "11";
    private readonly bool probeDisabled = Environment.GetEnvironmentVariable("VULKAN_NO_PROBE") == "1";
    // TAA replaces MSAA (restart required for both).
    private readonly bool taaEnabled = Config.Current.Taa && Environment.GetEnvironmentVariable("VULKAN_NO_TAA") != "1";
    private readonly VkSampleCountFlags sceneSamples = Config.Current.Taa && Environment.GetEnvironmentVariable("VULKAN_NO_TAA") != "1"
        ? VkSampleCountFlags.Count1
        : ToSamples(Config.Current.MsaaLevel);
    private bool reportedDebugLookAt;
    private SceneActor debugTarget;
    private Vector3D debugTargetCenter;
    private bool hasDebugVoxel;
    private Vector3D debugVoxelCenter;
    private float debugVoxelRadius;
    private MyEnvironmentData environment;
    private bool hasEnvironment;
    private MyRenderFogSettings fogSettings;
    private MyRenderPlanetSettings planetSettings;
    private float weatherFogScale = Config.Current.WeatherFog;
    private bool cloudLayerFog;
    private int lastDrawnActors;
    private int reportedModelChanges;
    private int lastCulledActors;
    private long lastTlasLog;
    private int lastTlasBurst;
    private static readonly bool gpuProfileLog = Environment.GetEnvironmentVariable("VULKAN_GPU_PROFILE") == "1";
    private long lastInvalidMaterialLog;
    private long lastGenericInstanceLog;

    private double lastMessagesMs;
    private double lastUploadsMs;
    private double lastGuiMs;
    private long frameAllocStart;
    private MyNewLoddingSettings loddingSettings = new();
    private readonly Stopwatch frameClock = Stopwatch.StartNew();
    private readonly Stopwatch frameLimitClock = Stopwatch.StartNew();
    private double nextFrameTime;
    private double lastFrameTime;
    private double frameMilliseconds;
    private double rawFrameMilliseconds;
    private double framesPerSecond;

    // Set by the DrawScene message of the frame being drawn (MyRender11.m_drawScene): without it only the GUI is shown
    private bool drawScene;

    private MyAdapterInfo[] adapters = [];
    private MyRenderDeviceSettings settings = new() { AdapterOrdinal = -1 };
    private MyWindowModeEnum? lastForwardedWindowMode;
    private int lastForwardedAdapter = -1;
    private MyRenderSettings renderSettings;
    private MyRenderDebugOverrides debugOverrides = new();

    private VulkanRender(GameWindowBridge window, MyRenderSettings initialSettings)
    {
        this.window = window;
        renderSettings = initialSettings;
        messages = new MessageQueueProcessor(sharedData, ProcessMessage);
        if (cpuProfiler != null)
            cpuProfiler.ExtraReport = frames => "message alloc KB/frame: " + messages.TakeAllocationReport(6, frames);
        MyRenderProfiler.SetAutocommit(false);
    }

    // Checks whether Vulkan can run here at all, before the game commits to this renderer.
    // Device creation proper happens later on the render thread, once the window exists.
    public static VulkanRender TryCreate(MyRenderSettings initialSettings, out string reason)
    {
        var window = GameWindowBridge.Detect(out reason);
        if (window == null)
            return null;

        if (!VulkanInstance.TryInitializeLoader(out reason))
            return null;

        try
        {
            using var probe = VulkanInstance.Create([], validation: false);
            var devices = probe.EnumerateDevices();
            if (!devices.Any(d => d.Caps.MeetsRequirements(out _)))
            {
                reason = "No GPU meets the requirements: " + string.Join("; ", devices.Select(d =>
                    d.Caps.MeetsRequirements(out var missing) ? d.Caps.Name : $"{d.Caps.Name} lacks {missing}"));
                return null;
            }
        }
        catch (Exception e)
        {
            reason = "Vulkan probe failed: " + e.Message;
            return null;
        }

        RenderLog.Info($"Using window system: {window.Name}");
        reason = null;
        return new VulkanRender(window, initialSettings);
    }

    #region Device

    public MyRenderDeviceSettings CreateDevice(MyRenderDeviceSettings? settingsToTry, out MyAdapterInfo[] adaptersList)
    {
        try
        {
            // Display modes, desktop bounds and VRAM come from the platform's adapter enumeration.
            // TODO: enumerate displays through SDL / Win32 instead (see Docs/Roadmap.md)
            adapters = (MyAdapterInfo[])MyVRage.Platform.Render.GetRenderAdapterList().Clone();
            adaptersList = adapters;

            var requested = settingsToTry ?? DefaultSettings();
            if (requested.AdapterOrdinal < 0 || requested.AdapterOrdinal >= adapters.Length)
                requested.AdapterOrdinal = 0;

            instance = VulkanInstance.Create(window.GetSurfaceExtensions(), Config.Current.Validation);
            surface = window.CreateSurface(instance.Handle, instance.Api);
            device = VulkanDevice.Create(instance, surface, adapters.Length != 0 ? adapters[requested.AdapterOrdinal] : null);
            RendererStatus.SetDevice(device.Caps);
            device.CreatePipelineCache(Path.Combine(VRage.FileSystem.MyFileSystem.UserDataPath, "Storage",
                "VulkanPipelineCache.bin"));

            swapchain = new VulkanSwapchain(instance, device, surface);
            // HDR output (restart required): HDR10 when the surface offers it (VULKAN_HDR=0/1 overrides for tests).
            swapchain.PreferHdr = Environment.GetEnvironmentVariable("VULKAN_HDR") is { } hdrOverride
                ? hdrOverride == "1"
                : Config.Current.HdrOutput;
            swapchain.Recreate(new Vector2I(requested.BackBufferWidth, requested.BackBufferHeight), Config.Current.VSync);
            frameLoop = new FrameLoop(device, swapchain);

            // Temporal upscaling samples material textures at the output resolution's mip (restart to change).
            BindlessDescriptors.MaterialLodBias = (taaEnabled && Config.EffectiveUpscaling > 0
                ? MathF.Log2(Config.UpscaleFactor(Config.EffectiveUpscaling))
                : 0f) + LodBiasExtra;
            gpu = new GpuContext(instance, device);
            renderSettingsBuffer = GpuBuffer.Create(gpu, (ulong)GpuRenderSettings.Size,
                VkBufferUsageFlags.StorageBuffer, hostVisible: true);
            gpu.Bindless.SetSettingsBuffer(renderSettingsBuffer);
            UploadRenderSettings();
            Config.Current.PropertyChanged += OnConfigChanged;
            textures = new TextureCache(gpu);
            models = new ModelCache(gpu, textures);
            // Ray-tracing data (BLAS per model, ~600 MB compacted for the test world's 924 models, + per-frame TLAS)
            // only when a ray-traced feature is on: Graphics > Vulkan Renderer > Ray-traced shadows (restart), or
            // VULKAN_RT=1 / VULKAN_RT=0 to force it for tests.
            var rtOverride = Environment.GetEnvironmentVariable("VULKAN_RT");
            var rtWanted = rtOverride == "1" || (rtOverride != "0" &&
                (Config.Current.RayTracedShadows != RayTracedShadowQuality.Off ||
                 Config.Current.RayTracedReflections != RayTracedShadowQuality.Off ||
                 Config.Current.RayTracedAmbientOcclusion != RayTracedShadowQuality.Off ||
                 Config.Current.RayTracedGlobalIllumination != RayTracedShadowQuality.Off));
            if (device.RayTracing && rtWanted)
            {
                accelerationStructures = new AccelerationStructures(gpu) { ProfileMark = ProfileMark };
                // BLAS builds are on demand from ModelPass for models near the RT range (not every preloaded model).
                rtShadowMask = new RtShadowMaskPass(gpu);
                rtReflections = new RtReflectionPass(gpu);
                rtGi = new RtGiPass(gpu);
                // VULKAN_NO_GOVERNOR=1: measure the raw passes (the governor would lower them and skew every timing).
                if (Environment.GetEnvironmentVariable("VULKAN_NO_GOVERNOR") != "1")
                    rtGovernor = new RtGovernor();
            }
            instanceBuffers = new InstanceBuffers(gpu);
            modelPass = new ModelPass(gpu, models, instanceBuffers, textures, sceneSamples);
            voxelPass = new VoxelPass(gpu, textures, sceneSamples) { RayTracing = accelerationStructures };
            modelPass.VoxelMaterials = () => voxelPass?.Materials;
            debugDraw = new DebugDrawPass(gpu, sceneSamples);
            atmospherePass = new AtmospherePass(gpu, sceneSamples);
            lightClusters = new LightClusters(gpu);
            atmospherePass.IntensityMultiplier = planetSettings.AtmosphereIntensityMultiplier;
            if (planetSettings.AtmosphereIntensityAmbientMultiplier > 0f)
                atmospherePass.AmbientIntensityMultiplier = planetSettings.AtmosphereIntensityAmbientMultiplier;
            atmospherePass.ProbeDesaturation = planetSettings.AtmosphereDesaturationFactorForward;
            cloudPass = new CloudPass(gpu, textures, models, sceneSamples);
            cloudPass.IntensityMultiplier = planetSettings.CloudsIntensityMultiplier;
            particlePass = new ParticlePass(gpu, textures, sceneSamples) { Actors = actors };
            skyOcclusion = new SkyOcclusionMap(gpu);
            particlePass.Aerial = atmospherePass;
            gui = new GuiRenderer(gpu, textures, () => messages.FrameId);
            capture = FrameCapture.FromEnvironment(gpu);
            screenshot = new GameScreenshot(gpu);
            highlightPass = new HighlightPass(gpu);
            decalPass = new DecalPass(gpu, textures);
            spotShadows = new SpotShadowMaps(gpu);
            gpuProfiler = GpuProfiler.CreateIfEnabled(gpu, always: rtGovernor != null && Config.Current.AdaptiveRayTracing);
            sceneTargets = new SceneTargets(gpu);
            exposurePass = new ExposurePass(gpu);
            bloomPass = new BloomPass(gpu);
            skyboxPass = new SkyboxPass(gpu, sceneSamples);
            billboards = new BillboardPass(gpu, textures);
            sceneLights.Textures = textures;
            sceneLights.Models = models;
            actors.Textures = textures;
            billboards.ActorRecord = id => modelPass?.RecordIndexOf(id) ?? -1;
            thrusters = new ThrusterPass(gpu);
            thrusters.ActorRecord = id => modelPass?.RecordIndexOf(id) ?? -1;
            if (!probeDisabled)
            {
                probePass = new ProbePass(gpu, modelPass, skyboxPass, billboards, thrusters, voxelPass,
                    ProbeResolution(Config.Current.ReflectionProbeQuality));
                // Stock renders the atmosphere into the environment probe, so reflections (water, glossy
                // hulls) see the sky colour instead of black space.
                probePass.Atmosphere = atmospherePass;
                // A cubemap capture is sampled through blurred mips; MSAA would multiply the probe's
                // memory and bandwidth six times for no visible gain.
                probePass.SetSamples(VkSampleCountFlags.Count1);
            }

            settings = requested;
            ForwardWindowMode(force: true);

            RenderLog.Info($"Device created: {settings}");
            return settings;
        }
        catch (Exception e)
        {
            RenderLog.Error("Vulkan device creation failed", e);
            DisposeDevice();

            // Make sure the next start works: switch the configured renderer back to DirectX 11
            Config.Current.Renderer = RendererKind.DirectX11;
            ConfigStorage.Save(Config.Current);

            throw new MyRenderException(
                "The Vulkan renderer failed to start and has been switched back to DirectX 11 for the next start.\n" +
                "Please restart the game. Details are in the game log.\n\n" + e.Message,
                MyRenderExceptionEnum.GpuNotSupported);
        }
    }

    private MyRenderDeviceSettings DefaultSettings()
    {
        var adapter = adapters.Length != 0 ? adapters[0] : default;
        var size = adapter.DesktopBounds.Width > 0
            ? new Vector2I(adapter.DesktopBounds.Width, adapter.DesktopBounds.Height)
            : new Vector2I(1280, 720);
        return new MyRenderDeviceSettings(0, MyWindowModeEnum.FullscreenWindow, size.X, size.Y, 0, 1,
            settingsMandatory: false,
            drsSettingsPresets: [new MyDRSSettings(), new MyDRSSettings(), new MyDRSSettings()]);
    }

    public void DisposeDevice()
    {
        Config.Current.PropertyChanged -= OnConfigChanged;
        device?.WaitIdle();

        renderSettingsBuffer?.Dispose();
        renderSettingsBuffer = null;

        gui?.Dispose();
        gui = null;

        capture?.Dispose();
        capture = null;
        screenshot?.Dispose();
        screenshot = null;
        highlightPass?.Dispose();
        highlightPass = null;
        decalPass?.Dispose();
        decalPass = null;
        spotShadows?.Dispose();
        spotShadows = null;
        gpuProfiler?.Dispose();
        gpuProfiler = null;

        composite?.Dispose();
        hdrOutputPass?.Dispose();
        hdrOutputPass = null;
        composite = null;
        ssaoPass?.Dispose();
        ssaoPass = null;
        volumetricPass?.Dispose();
        volumetricPass = null;

        fxaa?.Dispose();
        fxaa = null;
        upscaler?.Dispose();
        upscaler = null;
        motionFill?.Dispose();
        motionFill = null;

        bloomPass?.Dispose();
        bloomPass = null;

        billboards?.Dispose();
        if (!opaqueStatsPool.IsNull)
        {
            unsafe
            {
                device.Api.vkDestroyQueryPool(opaqueStatsPool, null);
            }
            opaqueStatsPool = default;
        }
        thrusters?.Dispose();
        thrusters = null;
        billboards = null;

        probePass?.Dispose();
        probePass = null;

        skyboxPass?.Dispose();
        skyboxPass = null;

        sceneTargets?.Dispose();
        sceneTargets = null;

        voxelPass?.Dispose();
        voxelPass = null;

        debugDraw?.Dispose();
        debugDraw = null;

        atmospherePass?.Dispose();
        atmospherePass = null;

        cloudPass?.Dispose();
        lightClusters?.Dispose();
        lightClusters = null;
        cloudPass = null;

        particlePass?.Dispose();
        particlePass = null;
        skyOcclusion?.Dispose();
        skyOcclusion = null;
        terrainShadow?.Dispose();
        terrainShadow = null;

        modelPass?.Dispose();
        modelPass = null;

        instanceBuffers?.Dispose();
        instanceBuffers = null;

        rtShadowMask?.Dispose();
        rtReflections?.Dispose();
        rtGi?.Dispose();
        accelerationStructures?.Dispose();
        models?.Dispose();
        models = null;

        actors.Clear();
        textures?.Dispose();
        textures = null;

        gpu?.Dispose();
        gpu = null;

        frameLoop?.Dispose();
        frameLoop = null;

        swapchain?.Dispose();
        swapchain = null;

        device?.Dispose();
        device = null;

        if (surface.IsNotNull)
        {
            unsafe { instance.Api.vkDestroySurfaceKHR(surface, null); }
            surface = VkSurfaceKHR.Null;
        }

        instance?.Dispose();
        instance = null;
    }

    public bool SettingsChanged(MyRenderDeviceSettings newSettings) => !settings.Equals(ref newSettings);

    public void ApplySettings(MyRenderDeviceSettings newSettings)
    {
        RenderLog.Info($"ApplySettings: {newSettings}");

        var resize = newSettings.BackBufferWidth != settings.BackBufferWidth
                     || newSettings.BackBufferHeight != settings.BackBufferHeight;

        settings = newSettings;
        ForwardWindowMode(force: false);

        if (resize)
            RecreateSwapchain();
    }

    // Same-mode size changes flow from the window to the backbuffer only (LinuxCompat reports SDL window
    // resizes through the game's SwitchSettings). Forwarding them back to the window would create a
    // HiDPI resize feedback loop, so only window mode transitions are forwarded.
    private void ForwardWindowMode(bool force)
    {
        // The adapter is the game's monitor/output choice: changing it must retarget the window
        // even when the window mode and resolution stay the same.
        if (!force && lastForwardedWindowMode == settings.WindowMode && lastForwardedAdapter == settings.AdapterOrdinal)
            return;

        if (settings.AdapterOrdinal < 0 || settings.AdapterOrdinal >= adapters.Length)
            return;

        lastForwardedWindowMode = settings.WindowMode;
        lastForwardedAdapter = settings.AdapterOrdinal;
        try
        {
            RenderLog.Info($"Forwarding window mode {settings.WindowMode} on adapter {settings.AdapterOrdinal}: " +
                           $"{adapters[settings.AdapterOrdinal].Name}, desktop {adapters[settings.AdapterOrdinal].DesktopBounds}");
            window.OnModeChanged(settings, adapters[settings.AdapterOrdinal]);
        }
        catch (Exception e)
        {
            RenderLog.Error("Forwarding the window mode change failed", e);
        }
    }

    private void RecreateSwapchain()
    {
        if (swapchain == null)
            return;

        swapchain.Recreate(new Vector2I(settings.BackBufferWidth, settings.BackBufferHeight), Config.Current.VSync);
        frameLoop.OnSwapchainRecreated();
    }

    public long GetAvailableTextureMemory() =>
        settings.AdapterOrdinal >= 0 && settings.AdapterOrdinal < adapters.Length
            ? (long)adapters[settings.AdapterOrdinal].VRAM
            : 0;

    #endregion

    private static float ParseDebugFloat(string name, float fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return float.TryParse(value, out var result) && result > 0f ? result : fallback;
    }

    // VULKAN_SERIAL_PASSES=1: the side-by-side passes run one after the other (true per-pass times). =ab: both orders in turn,
    // 120 frames each, with one GPU profile label per order for the whole group (the time stamps between the passes keep the
    // GPU from overlapping them, so the single passes have no label then).
    private static readonly string SerialPasses = Environment.GetEnvironmentVariable("VULKAN_SERIAL_PASSES");
    private static readonly bool SerialPassesAb = SerialPasses == "ab";
    private uint serialPassesFrame;
    private bool serialPassesNow = SerialPasses == "1";

    private void MarkGrouped(string name)
    {
        if (!SerialPassesAb)
            ProfileMark(name);
    }

    private unsafe void SerialPassBarrier(VkCommandBuffer commands)
    {
        if (!serialPassesNow)
            return;
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllCommands,
            srcAccessMask = VkAccessFlags2.MemoryWrite,
            dstStageMask = VkPipelineStageFlags2.AllCommands,
            dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        device.Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private unsafe void RecordGlassDepth(VkCommandBuffer commands)
    {
        var glass = sceneTargets.GlassDepth;
        if (glass == null)
            return;
        var api = device.Api;
        var undefined = sceneTargets.GlassDepthLayout == VkImageLayout.Undefined;
        frameLoop.Barrier(glass.Handle, glass.FullRange,
            undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.FragmentShader,
            undefined ? VkAccessFlags2.None : VkAccessFlags2.ShaderSampledRead,
            sceneTargets.GlassDepthLayout,
            VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
            VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite,
            VkImageLayout.DepthAttachmentOptimal);
        var depthAttachment = new VkRenderingAttachmentInfo
        {
            imageView = glass.View,
            imageLayout = VkImageLayout.DepthAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue { depthStencil = new VkClearDepthStencilValue(0f, 0) }, // reverse-Z far
        };
        var info = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, sceneTargets.Extent.width, sceneTargets.Extent.height),
            layerCount = 1,
            pDepthAttachment = &depthAttachment,
        };
        api.vkCmdBeginRendering(commands, &info);
        modelPass.RecordGlassDepth(commands, sceneTargets, lastFrameConstants);
        api.vkCmdEndRendering(commands);
        frameLoop.Barrier(glass.Handle, glass.FullRange,
            VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
            VkAccessFlags2.DepthStencilAttachmentWrite, VkImageLayout.DepthAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkImageLayout.ShaderReadOnlyOptimal);
        sceneTargets.GlassDepthLayout = VkImageLayout.ShaderReadOnlyOptimal;
        ProfileMark("glass-depth");
    }

    // Development/test helper for visual verification without user input: VULKAN_DEBUG_LOOKAT=<model
    // substring> frames the matching actor nearest to the current camera from the sunlit (or
    // VULKAN_DEBUG_DARK=1 shadowed) side. VULKAN_DEBUG_DISTANCE scales the framing distance and
    // VULKAN_DEBUG_TOP=1 looks straight down instead.
    private void ApplyDebugCamera()
    {
        if (!hasEnvironment)
            return;

        // VULKAN_DEBUG_TURN="<yaw deg/s>,<pitch amplitude deg>[,<eye height m>[,<east offset m>]]": keeps
        // the game's camera position (optionally raised along planet up and moved along the local "east"
        // tangent, which is also the sky-occlusion map's +X axis) but turns the view around planet up
        // (pitch oscillates), for weather orientation and occlusion checks.
        if (debugTurn is { Length: > 0 })
        {
            var parts = debugTurn.Split(',');
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            double.TryParse(parts[0], System.Globalization.NumberStyles.Float, culture, out var yawRate);
            var pitchAmplitude = 0.0;
            if (parts.Length > 1)
                double.TryParse(parts[1], System.Globalization.NumberStyles.Float, culture, out pitchAmplitude);
            var eyeHeight = 0.0;
            if (parts.Length > 2)
                double.TryParse(parts[2], System.Globalization.NumberStyles.Float, culture, out eyeHeight);
            var eastOffset = 0.0;
            if (parts.Length > 3)
                double.TryParse(parts[3], System.Globalization.NumberStyles.Float, culture, out eastOffset);
            var gravity = (Vector3D)Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(camera.Position);
            if (gravity.LengthSquared() < 1e-8)
                return;
            var planetUp = -Vector3D.Normalize(gravity);
            var east = Vector3D.Normalize(Vector3D.CalculatePerpendicularVector(planetUp));
            var north = Vector3D.Cross(planetUp, east);
            var t = debugTurnClock.Elapsed.TotalSeconds;
            var yaw = MathHelper.ToRadians(yawRate * t);
            // VULKAN_DEBUG_PITCH=<deg> holds the pitch fixed (e.g. -35 to look down at the ground ahead).
            var pitch = float.TryParse(Environment.GetEnvironmentVariable("VULKAN_DEBUG_PITCH"),
                System.Globalization.NumberStyles.Float, culture, out var fixedPitch)
                ? MathHelper.ToRadians(fixedPitch)
                : MathHelper.ToRadians(pitchAmplitude * Math.Sin(t * 0.7));
            var horizontal = east * Math.Cos(yaw) + north * Math.Sin(yaw);
            var turnDirection = horizontal * Math.Cos(pitch) + planetUp * Math.Sin(pitch);
            var turnEye = camera.Position + planetUp * eyeHeight + east * eastOffset;
            camera.SetDebugLookAt(turnEye, turnEye + turnDirection, planetUp, BackBufferResolution);
            return;
        }

        // VULKAN_DEBUG_SPOT_CAMERA=<m>: stand m metres beside the first shadowed spot light (along its right axis)
        // and look at the middle of its cone, so its shadows are visible (from the light itself they are hidden).
        if (debugSpotCamera > 0f && spotShadows is { HasFirst: true })
        {
            var forward = (Vector3D)Vector3.Normalize(spotShadows.FirstForward);
            var right = Vector3D.Normalize(Vector3D.Cross(forward, spotShadows.FirstUp));
            var spotTarget = spotShadows.FirstPosition + forward * Math.Min(spotShadows.FirstRange * 0.4, 12.0);
            var spotEye = spotShadows.FirstPosition + right * debugSpotCamera;
            camera.SetDebugLookAt(spotEye, spotTarget, spotShadows.FirstUp, BackBufferResolution);
            return;
        }

        // VULKAN_DEBUG_DECAL_CAMERA=<m>: look at the newest decal from that distance along its normal (decal tests).
        if (debugDecalCamera > 0f && decalPass != null && decalPass.TryGetNewest(actors, out var decalPosition, out var decalNormal))
        {
            var side = Vector3D.Normalize(Vector3D.CalculatePerpendicularVector(decalNormal));
            var decalEye = decalPosition + decalNormal * debugDecalCamera + side * debugDecalCamera * 0.3;
            camera.SetDebugLookAt(decalEye, decalPosition, Vector3D.Cross(side, decalNormal), BackBufferResolution);
            return;
        }

        if (debugVoxel)
        {
            if (!hasDebugVoxel)
            {
                if (voxelPass == null || !voxelPass.TryGetNearestActor(camera.Position,
                        out debugVoxelCenter, out debugVoxelRadius))
                    return;
                hasDebugVoxel = true;
            }
            var distance = Math.Max(40f, debugVoxelRadius * 2.5f * debugLookAtDistance);
            var voxelEye = debugVoxelCenter + Vector3D.Up * distance +
                           new Vector3D(0, 0, -1) * distance * 0.25;
            camera.SetDebugLookAt(voxelEye, debugVoxelCenter, BackBufferResolution);
            if (!reportedDebugLookAt)
            {
                reportedDebugLookAt = true;
                RenderLog.Info($"Debug voxel camera: eye {voxelEye}, target {debugVoxelCenter}, radius {debugVoxelRadius}");
            }
            return;
        }

        if (string.IsNullOrEmpty(debugLookAtModel))
            return;

        // Choose the target once, using the game's saved camera position; later frames run with the
        // debug camera and would otherwise pick a different block every frame.
        if (debugTarget == null)
        {
            var bestDistance = double.MaxValue;
            foreach (var actor in actors.All)
            {
                if (actor.Model == null)
                    continue;
                if (debugLookAtModel == "*")
                {
                    // Wildcard picks the nearest non-character mesh, normally the platform block
                    // under the player; characters would otherwise win and fill the frame.
                    if (actor.SkeletonBones != null)
                        continue;
                }
                else if (!actor.Model.Contains(debugLookAtModel, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var model = models.Get(actor.Model);
                if (model == null)
                    continue;

                var world = actors.GetWorldMatrix(actor);
                var localBounds = actor.LocalAabb ?? model.Bounds;
                var localCenter = (localBounds.Min + localBounds.Max) * 0.5f;
                // Generic sectors hold many trees; frame the first instance (a real tree) instead
                // of the center of the whole sector.
                if (actor.HasInstances && actor.InstanceBufferId != 0 &&
                    instanceBuffers.TryGetGenericInstanceMatrix(actor.InstanceBufferId,
                        actor.InstanceStart, out var instanceMatrix))
                    localCenter = Vector3.Transform(localCenter, instanceMatrix);
                var center = (Vector3D)Vector3.Transform(localCenter, (Matrix)world);
                var distance = (center - camera.Position).LengthSquared();
                if (distance >= bestDistance)
                    continue;

                bestDistance = distance;
                debugTarget = actor;
                debugTargetCenter = center;
            }
        }

        if (debugTarget == null)
            return;

        var target = debugTarget;
        var targetCenter = debugTargetCenter;
        var sun = (Vector3)environment.EnvironmentLight.SunLightDirection;
        if (sun.LengthSquared() < 1e-6f)
            sun = new Vector3(0.4f, 0.8f, 0.2f);
        sun.Normalize();
        var direction = debugLookAtDark ? sun : -sun;
        // On a planet, "up" is the local planet up: framing with the world Y axis rolled the view and
        // could put the eye inside the terrain. The sun direction is flattened onto the horizon so the
        // target is seen from the side.
        var up = Vector3D.Up;
        var targetGravity = (Vector3D)Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(targetCenter);
        if (targetGravity.LengthSquared() > 1e-8)
        {
            up = -Vector3D.Normalize(targetGravity);
            var horizontal = (Vector3D)direction - up * Vector3D.Dot((Vector3D)direction, up);
            if (horizontal.LengthSquared() > 1e-6)
                direction = (Vector3)Vector3D.Normalize(horizontal);
        }
        var eye = debugLookAtTop
            ? targetCenter + up * debugLookAtDistance
            : targetCenter + (Vector3D)direction * debugLookAtDistance + up * 1.5;
        var cameraUp = debugLookAtTop ? Vector3D.CalculatePerpendicularVector(up) : up;
        camera.SetDebugLookAt(eye, targetCenter, cameraUp, BackBufferResolution);

        if (!reportedDebugLookAt)
        {
            reportedDebugLookAt = true;
            RenderLog.Info($"Debug camera: model '{target.Model}' actor {target.Id}, eye {eye}, target {targetCenter}, " +
                           $"{(debugLookAtTop ? "top" : debugLookAtDark ? "dark" : "sun")} side, distance {debugLookAtDistance}");
        }
    }

    // VULKAN_DEBUG_TREE_MARKERS=1: wire rings at every environment instance origin (game data, CPU transform)
    // within maxDistance, red for trees and yellow for others, to compare against the drawn meshes.
    private static readonly bool debugTreeMarkers =
        Environment.GetEnvironmentVariable("VULKAN_DEBUG_TREE_MARKERS") == "1";

    private static readonly bool debugLightMarkers =
        Environment.GetEnvironmentVariable("VULKAN_DEBUG_LIGHT_MARKERS") == "1";

    private void AddTreeMarkers(float maxDistance)
    {
        foreach (var actor in actors.All)
        {
            if (!actor.HasInstances || string.IsNullOrEmpty(actor.Model))
                continue;
            var buffer = instanceBuffers.Get(actor.InstanceBufferId);
            if (buffer?.Type != MyRenderInstanceBufferType.Generic || buffer.GenericData == null)
                continue;
            var world = actors.GetWorldMatrix(actor);
            var tree = actor.Model.Contains("Trees", StringComparison.OrdinalIgnoreCase);
            if ((world.Translation - camera.Position).Length() <= maxDistance)
                debugDraw.AddMarker(world.Translation, 2.5f, new Vector4(0.2f, 0.4f, 1f, 1f)); // sector origin
            var end = Math.Min(actor.InstanceStart + actor.InstanceCount, buffer.GenericData.Length);
            for (var i = actor.InstanceStart; i < end; i++)
            {
                if (!instanceBuffers.TryGetGenericInstanceMatrix(actor.InstanceBufferId, i, out var local) ||
                    local.Up.LengthSquared() < 1e-6f)
                    continue;
                var position = Vector3D.Transform((Vector3D)local.Translation, world);
                if ((position - camera.Position).Length() > maxDistance)
                    continue;
                debugDraw.AddMarker(position, tree ? 1.5f : 0.75f,
                    tree ? new Vector4(1f, 0.1f, 0.1f, 1f) : new Vector4(1f, 0.9f, 0.1f, 1f));
            }
        }
    }

    // VULKAN_DEBUG_INSTANCES=1: every environment instance (trees/bushes) within maxDistance of the camera at
    // capture time, with its sector actor, so the drawn set can be compared with the stock renderer.
    private void LogNearbyGenericInstances(float maxDistance)
    {
        var lines = 0;
        foreach (var actor in actors.All)
        {
            if (string.IsNullOrEmpty(actor.Model))
                continue;
            if (actor.StaticMatrices != null)
            {
                for (var i = 0; i < actor.StaticMatrices.Length; i++)
                {
                    var p = (Vector3D)actor.StaticMatrices[i].Translation + actor.StaticTranslation;
                    var d = (p - camera.Position).Length();
                    if (d <= maxDistance && lines++ <= 200)
                        RenderLog.Info($"Nearby static: {actor.Model} actor {actor.Id} [{i}] visible {actor.Visible} " +
                                       $"distance {d:F1} offset {(Vector3)(p - camera.Position)}");
                }
                continue;
            }
            if (!actor.HasInstances)
            {
                var p = actors.GetWorldMatrix(actor).Translation;
                var d = (p - camera.Position).Length();
                if (d <= maxDistance && !actor.Model.Contains("Character", StringComparison.OrdinalIgnoreCase) &&
                    lines++ <= 200)
                    RenderLog.Info($"Nearby entity: {actor.Model} actor {actor.Id} visible {actor.Visible} " +
                                   $"flags {actor.Flags} distance {d:F1} offset {(Vector3)(p - camera.Position)}");
                continue;
            }
            var buffer = instanceBuffers.Get(actor.InstanceBufferId);
            if (buffer?.Type != MyRenderInstanceBufferType.Generic || buffer.GenericData == null)
                continue;
            var world = actors.GetWorldMatrix(actor);
            var end = Math.Min(actor.InstanceStart + actor.InstanceCount, buffer.GenericData.Length);
            for (var i = actor.InstanceStart; i < end; i++)
            {
                if (!instanceBuffers.TryGetGenericInstanceMatrix(actor.InstanceBufferId, i, out var local))
                    continue;
                var position = Vector3D.Transform((Vector3D)local.Translation, world);
                var offset = position - camera.Position;
                if (offset.Length() > maxDistance || local.Up.LengthSquared() < 1e-6f)
                    continue;
                // Camera space (x right, y up, z forward) and approximate screen position for matching
                // instances to the capture.
                var v = camera.ViewAt0;
                var o = (Vector3)offset;
                var cx = o.X * v.M11 + o.Y * v.M21 + o.Z * v.M31;
                var cy = o.X * v.M12 + o.Y * v.M22 + o.Z * v.M32;
                var cz = -(o.X * v.M13 + o.Y * v.M23 + o.Z * v.M33);
                if (cz <= 0f)
                    continue;
                // The game's FOV is vertical (CreatePerspectiveFov: M22 = 1/tan(fov/2), M11 = M22/aspect).
                var tanV = MathF.Tan(camera.FovV * 0.5f);
                var aspect = (float)BackBufferResolution.X / BackBufferResolution.Y;
                var sx = 0.5f + 0.5f * cx / (cz * tanV * aspect);
                var sy = 0.5f - 0.5f * cy / (cz * tanV);
                if (lines++ > 200)
                    return;
                RenderLog.Info($"Nearby instance screen ({sx:F2},{sy:F2}) camera ({cx:F1},{cy:F1},{cz:F1}): " +
                               $"{actor.Model} actor {actor.Id} visible {actor.Visible} " +
                               $"flags {actor.Flags} buffer {actor.InstanceBufferId} [{i}/{actor.InstanceStart}+" +
                               $"{actor.InstanceCount} of {buffer.GenericData.Length}] distance {offset.Length():F1} " +
                               $"offset {(Vector3)offset} sector {world.Translation}");
            }
        }
        RenderLog.Info($"Nearby instances logged: {lines} (camera fov {MathHelper.ToDegrees(camera.FovV):F1} deg " +
                       $"vertical / {MathHelper.ToDegrees(camera.FovH):F1} deg horizontal, position {camera.Position})");
    }

    // Sum of the instance ranges the environment sectors actually reference (Generic buffers hold
    // trees/vegetation). Buffer capacity can exceed the used range, so summing buffer counts
    // over-reports what should be on screen.
    // Overlay figure only: walking every actor each frame cost ~0.5 ms of render-thread CPU, so it refreshes twice a second.
    private int genericInstanceCount;
    private long genericInstanceCountTick;

    private int CountGenericInstances()
    {
        var now = Environment.TickCount64;
        if (now - genericInstanceCountTick < 500)
            return genericInstanceCount;
        genericInstanceCountTick = now;
        var total = 0;
        foreach (var actor in actors.All)
        {
            if (!actor.HasInstances)
                continue;
            var buffer = instanceBuffers.Get(actor.InstanceBufferId);
            if (buffer?.Type != MyRenderInstanceBufferType.Generic || buffer.Count <= 0)
                continue;
            var count = Math.Min(actor.InstanceCount, buffer.Count - actor.InstanceStart);
            if (count > 0)
                total += count;
        }
        return genericInstanceCount = total;
    }

    #region Frame

    public void Draw(bool draw = true)
    {
        // The frame slot must be free (fence waited) before messages run: texture uploads issued while
        // processing them are written into this slot's staging memory.
        var frameStarted = false;
        var workStart = 0L;
        if (draw && frameLoop != null)
        {
            LimitFrameRate();
            if (frameLoop.SwapchainOutdated)
                RecreateSwapchain();

            frameStarted = frameLoop.TryBeginFrame();
            if (frameStarted)
            {
                var now = frameClock.Elapsed.TotalSeconds;
                var delta = now - lastFrameTime;
                lastFrameTime = now;
                if (delta > 0 && delta < 1)
                    framesPerSecond = framesPerSecond * 0.9 + (1 / delta) * 0.1;

                workStart = Stopwatch.GetTimestamp();
                frameAllocStart = GC.GetAllocatedBytesForCurrentThread();
                cpuProfiler?.BeginFrame();
                gpu.BeginFrame(frameLoop.FrameSlot);
                gui.BeginFrame(frameLoop.FrameSlot);
                drawScene = false;
            }
        }

        // Without a frame to draw into, only state changes are applied; the draw messages of this
        // update frame are processed with the next frame that is drawn.
        var stageStart = Stopwatch.GetTimestamp();
        cpuProfiler?.Mark("frame-begin");
        messages.Process(frameStarted);

        if (!frameStarted)
            return;
        cpuProfiler?.Mark("messages");

        if (drawScene)
            TestNotification.ShowIfRequested();

        textures.ProcessDecoded();
        cpuProfiler?.Mark("textures");
        models.ProcessReady();
        cpuProfiler?.Mark("models");
        instanceBuffers.ProcessPending();
        cpuProfiler?.Mark("instance-buffers");
        ApplyDebugCamera();
        // Voxel clipmaps must keep loading even while the game shows the loading/spawn GUI and
        // drawScene is false. Run before Uploads.Record so this frame's cell buffers are uploaded
        // before the opaque pass consumes them.
        if (camera.HasValue)
            voxelPass?.Update(camera);
        cpuProfiler?.Mark("voxel-update");
        lastMessagesMs = Ms(stageStart);

        stageStart = Stopwatch.GetTimestamp();

        // Slider changes only mark a flag; the GPU buffer is refreshed on the render thread and the
        // shaders read it directly. No per-frame Config reads or tuning uploads.
        if (Interlocked.Exchange(ref renderSettingsDirty, 0) != 0)
            UploadRenderSettings();

        var commands = frameLoop.Commands;
        ulong transferValue;
        try
        {
            transferValue = gpu.Transfer.Submit(commands);
        }
        catch
        {
            modelPass?.DumpDrawBuckets(frameLoop.FrameSlot);
            throw;
        }
        gpuProfiler?.Begin(commands, frameLoop.FrameSlot);
        if (rtGovernor != null && Config.Current.AdaptiveRayTracing)
            rtGovernor.Update(gpuProfiler, Config.Current.FrameLimit == FrameLimitKind.Fps30 ? 33.3 : 16.7);
        atmospherePass?.Update();
        gpu.Uploads.Record(commands);
        accelerationStructures?.RecordBuilds(commands, frameLoop.FrameSlot);
        ProfileMark("uploads");
        lastUploadsMs = Ms(stageStart);
        stageStart = Stopwatch.GetTimestamp();
        gui.RecordOffscreen(commands);
        ProfileMark("offscreen");
        if (drawScene)
            RecordScene(commands);
        commands = frameLoop.Commands; // RecordScene may have split the frame (async compute)
        if (drawScene)
        {
            // The world's postprocess settings (UpdatePostprocessSettings), not the shipped defaults.
            exposurePass.Record(commands, sceneTargets.ColorSlot,
                sceneTargets.DepthLayout == VkImageLayout.ShaderReadOnlyOptimal ? sceneTargets.DepthSlot : 0u,
                sceneTargets.OitAccumLayout == VkImageLayout.ShaderReadOnlyOptimal ? sceneTargets.OitAccumSlot : 0u,
                sceneTargets.OitRevealSlot, postprocessSettings);
            bloomPass.Record(commands, sceneTargets.ColorSlot, sceneTargets.OitAccumSlot,
                sceneTargets.OitRevealSlot, sceneTargets.Extent, postprocessSettings.Data.BloomLumaThreshold,
                exposurePass.Slot);
            ProfileMark("exposure+bloom");
        }
        var counters = modelPass?.Diagnostics ?? default;
        if (gpuProfileLog && lastTlasBurst == 0 && Environment.TickCount64 - lastTlasLog > 5000)
            lastTlasBurst = 6; // six consecutive frames: the counters differ from frame to frame (probe face, occlusion)
        if (lastTlasBurst > 0)
        {
            lastTlasBurst--;
            lastTlasLog = Environment.TickCount64;
            RenderLog.Info($"Scene counts: TLAS {accelerationStructures?.TlasInstances ?? 0:N0} / " +
                           $"{accelerationStructures?.TlasCapacity ?? 0:N0} instances, culled actors {counters.CulledActors:N0}, " +
                           $"visible actors {counters.VisibleActors:N0}, parts {counters.Parts:N0}, triangles {counters.Triangles:N0}");
            RenderLog.Info($"Actor upload: {modelPass?.LastActorUploadRecords:N0} records in {modelPass?.LastActorUploadRegions:N0} regions this frame");
            RenderLog.Info($"Host-visible VRAM in use: {gpu.Memory.HostVramBytes >> 20} MB of {gpu.Memory.HostVramBudget >> 20} MB budget");
            if (modelPass != null)
            {
                var o = modelPass.OcclusionDiagnostics;
                var pr = modelPass.ProbeDiagnostics;
                RenderLog.Info($"Cull dispatches: main {counters.VisibleActors:N0} visible / {counters.CulledActors:N0} culled, " +
                               $"{counters.Parts:N0} parts, {counters.Triangles:N0} tris | occlusion {o.VisibleActors:N0} / {o.CulledActors:N0}, " +
                               $"{o.Parts:N0} parts, {o.Triangles:N0} tris | probe {pr.VisibleActors:N0} / {pr.CulledActors:N0}, " +
                               $"{pr.Parts:N0} parts, {pr.Triangles:N0} tris");
                RenderLog.Info($"Main triangles: grid-cell blocks {counters.BlockTriangles:N0} (LOD0 {counters.BlockLod0Triangles:N0}), " +
                               $"other actors {counters.Triangles - counters.BlockTriangles:N0} " +
                               $"(LOD0 {counters.Lod0Triangles - counters.BlockLod0Triangles:N0})");
            }
            if (accelerationStructures != null)
            {
                var b = accelerationStructures.Breakdown;
                RenderLog.Info($"TLAS instances: trees/generic {b[0]:N0}, blocks {b[1]:N0}, plain {b[2]:N0}; " +
                               $"within 50 m {b[3]:N0}, 150 m {b[4]:N0}, 500 m {b[5]:N0}, 1500 m {b[6]:N0}");
            }
        }
        if (counters.GenericInstancesDrawn != 0 &&
            Environment.TickCount64 - lastGenericInstanceLog > 5000)
        {
            lastGenericInstanceLog = Environment.TickCount64;
            RenderLog.Info($"GPU generic instances drawn: {counters.GenericInstancesDrawn}");
        }
        if ((counters.InvalidMaterials != 0 || counters.InvalidDrawData != 0) &&
            Environment.TickCount64 - lastInvalidMaterialLog > 1000)
        {
            lastInvalidMaterialLog = Environment.TickCount64;
            RenderLog.Warning($"GPU draw validation: {counters.InvalidMaterials} invalid material part(s) " +
                              $"(first part {counters.FirstInvalidPart}, slot {counters.FirstInvalidSlot}), " +
                              $"{counters.InvalidDrawData} invalid pointer draw(s) " +
                              $"(first part {counters.FirstInvalidDrawPart}, field {counters.FirstInvalidDrawKind}); " +
                              $"written slot count {gpu.Bindless.WrittenTextureSlotCount}");
        }
        cpuProfiler?.Mark("scene-done");
        gui.SetDiagnostics(new DiagnosticsStats
        {
            Visible = Config.Current.Diagnostics,
            FrameMilliseconds = frameMilliseconds,
            RawFrameMilliseconds = rawFrameMilliseconds,
            ProbeCpuMs = probePass?.LastCpuMs ?? 0,
            Fps = framesPerSecond,
            // Main view (phase 1 + occlusion phase 2); the probe face and the occlusion pass visit the actors again and
            // used to be summed in, which made every counter jump with the probe's cycle.
            Triangles = counters.Triangles + (modelPass?.OcclusionDiagnostics.Triangles ?? 0),
            Parts = counters.Parts + (modelPass?.OcclusionDiagnostics.Parts ?? 0),
            Instances = counters.Instances + (modelPass?.OcclusionDiagnostics.Instances ?? 0),
            Culled = counters.CulledActors,
            GpuVisible = counters.VisibleActors,
            ProbeTriangles = modelPass?.ProbeDiagnostics.Triangles ?? 0,
            ProbeParts = modelPass?.ProbeDiagnostics.Parts ?? 0,
            DrawnActors = lastDrawnActors,
            CulledActors = lastCulledActors,
            GpuParts = modelPass?.GpuPartCount ?? 0,
            DirectTriangles = modelPass?.LastDirectTriangles ?? 0,
            TextRuns = gui.GpuTextRuns,
            TextGlyphs = gui.GpuTextGlyphs,
            GpuMemoryBytes = gpu.Memory.DeviceLocalAllocatedBytes,
            GpuMemoryTotalBytes = gpu.Memory.DeviceLocalTotalBytes,
            GenericBuffers = instanceBuffers.GenericBufferCount,
            GenericInstances = Config.Current.Diagnostics ? CountGenericInstances() : 0,
            GenericInstancesDrawn = counters.GenericInstancesDrawn,
            GenericInstancesCulled = modelPass?.GenericInstancesCulled ?? 0,
            GrassDrawDistance = renderSettings.User.GrassDrawDistance,
            VoxelActors = voxelPass?.ActorCount ?? 0,
            VoxelCells = voxelPass?.Cells ?? 0,
            VoxelDrawnParts = voxelPass?.DrawnParts ?? 0,
            VoxelPeakParts = voxelPass?.PeakDraws ?? 0,
            VoxelCapHits = voxelPass?.CapHits ?? 0,
            VoxelBytes = voxelPass?.AllocatedBytes ?? 0,
            GrassCells = voxelPass?.FoliageCells ?? 0,
            GrassBytes = voxelPass?.FoliageMemory ?? 0,
            GpuFrameMs = gpuProfiler?.SmoothedFrameMs ?? 0,
            TlasInstances = accelerationStructures?.TlasInstances ?? 0,
            AdaptiveSummary = rtGovernor is { Reduced: true } ? rtGovernor.Summary : null,
        });
        // GPU text layout must run outside the backbuffer rendering pass, after all runs are queued.
        gui.RecordTextLayout(commands);
        RecordFrame(commands);
        ProfileMark("composite+gui+probe");
        lastGuiMs = Ms(stageStart);
        try
        {
            frameLoop.EndFrame(transferValue, gpu.Transfer.Timeline);
        }
        catch
        {
            modelPass?.DumpDrawBuckets(frameLoop.FrameSlot);
            throw;
        }
        cpuProfiler?.EndFrame();
        var workMs = (Stopwatch.GetTimestamp() - workStart) * 1000.0 / Stopwatch.Frequency;
        rawFrameMilliseconds = workMs;
        frameMilliseconds = frameMilliseconds * 0.9 + workMs * 0.1;

        var allocBytes = GC.GetAllocatedBytesForCurrentThread() - frameAllocStart;
        if (workMs > 20)
        {
            RenderLog.Warning($"Frame hitch {workMs:0.0} ms: msg {lastMessagesMs:0.0}, upload {lastUploadsMs:0.0}, " +
                              $"skin {modelPass?.LastSkinningMs ?? 0:0.0}, prepare {modelPass?.LastPrepareMs ?? 0:0.0} " +
                              $"(cache {modelPass?.LastEnsureMs ?? 0:0.0}), " +
                              $"record {modelPass?.LastRecordMs ?? 0:0.0}, transparent {modelPass?.LastTransparentMs ?? 0:0.0}, " +
                              $"probe {probePass?.LastCpuMs ?? 0:0.0}, " +
                              $"gui {lastGuiMs:0.0}; alloc {allocBytes / 1024.0:0.0} KB, " +
                              $"gc {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}" +
                              (modelPass != null && modelPass.LastPrepareMs > 10
                                  ? $"; prepare: {modelPass.LastPrepareBreakdown}"
                                  : "") +
                              (lastMessagesMs > 10 ? $"; slowest messages: {messages.SlowestMessageTypes(4)}" : ""));
        }
    }

    private readonly CpuProfiler cpuProfiler = CpuProfiler.CreateIfEnabled();

    // Section boundary for both profilers (VULKAN_GPU_PROFILE / VULKAN_CPU_PROFILE).
    private void ProfileMark(string name)
    {
        gpuProfiler?.Mark(name);
        cpuProfiler?.Mark(name);
    }

    private int taaFrame;
    private bool taaReset = true;
    private Vector2 lastUpscalerJitter;
    private UpscalerKind activeUpscalerKind = (UpscalerKind)(-1);
    private bool hasPreviousCamera;
    private Matrix previousViewProjection;
    private Vector2 previousJitter; // NDC jitter of the previous frame (FrameConstants.PrevJitterX/Y)
    private Vector3D previousCameraPosition;

    // Scene resolution per axis relative to the backbuffer: temporal upscaling (< 1, needs TAA) or supersampling.
    private float SceneRenderScale => taaEnabled && Config.EffectiveUpscaling > 0
        ? Config.UpscaleFactor(Config.EffectiveUpscaling)
        : Math.Clamp(Config.Current.RenderScale, 1f, 2f);

    // Test aid: VULKAN_TEST_UPSCALERS=1 cycles the live upscaler matrix with an on-screen banner.
    private static readonly bool TestUpscalers =
        Environment.GetEnvironmentVariable("VULKAN_TEST_UPSCALERS") is { Length: > 0 };

    private static readonly double TestStepSeconds =
        double.TryParse(Environment.GetEnvironmentVariable("VULKAN_TEST_STEP"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var step)
            ? Math.Clamp(step, 5, 120)
            : 20;
    private static readonly (UpscalerKind Kind, int Level, string Title, string Hint)[] UpscalerTests =
    [
        (UpscalerKind.BuiltInTaau, 0, "Built-in TAA at native resolution",
            "Reference: crisp edges, thin grid lines, no upscaling softness."),
        (UpscalerKind.BuiltInTaau, 1, "Built-in TAAU Quality (67 %)",
            "Look at thin grid lines and far blocks: sharpness and edge shimmer."),
        (UpscalerKind.BuiltInTaau, 2, "Built-in TAAU Balanced (59 %)",
            "Look at thin grid lines and far blocks: sharpness and edge shimmer."),
        (UpscalerKind.BuiltInTaau, 3, "Built-in TAAU Performance (50 %)",
            "Most aggressive: check aliasing and softness on the hull grid."),
        (UpscalerKind.AmdFsr, 0, "AMD FSR Native AA",
            "FSR's temporal AA at full resolution: edges and thin lines."),
        (UpscalerKind.AmdFsr, 1, "AMD FSR Quality (67 %)",
            "Compare hull grid lines and distant blocks against native."),
        (UpscalerKind.AmdFsr, 2, "AMD FSR Balanced (59 %)",
            "Recommended quality/performance mode: check grid lines and motion."),
        (UpscalerKind.AmdFsr, 3, "AMD FSR Performance (50 %)",
            "Most aggressive FSR mode: check aliasing, ghosting and softness."),
    ];
    private int upscalerTestStep = -1;
    private long upscalerTestStart;

    private void UpdateUpscalerTest()
    {
        if (!TestUpscalers || !taaEnabled)
            return;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (upscalerTestStep >= 0 &&
            (now - upscalerTestStart) / (double)System.Diagnostics.Stopwatch.Frequency < TestStepSeconds)
            return;

        upscalerTestStep = (upscalerTestStep + 1) % UpscalerTests.Length;
        upscalerTestStart = now;
        var test = UpscalerTests[upscalerTestStep];
        // Test overrides, not the saved config: the sequence must not change (or save) the user's settings.
        Config.TestUpscaler = test.Kind;
        Config.TestUpscaling = test.Level;
        taaReset = true;
        var pan = Environment.GetEnvironmentVariable("VULKAN_TEST_PAN") is { Length: > 0 };
        gui.SetTestBanner($"TEST {upscalerTestStep + 1}/{UpscalerTests.Length}: {test.Title}",
            $"{test.Hint} {(pan ? "The camera pans automatically. " : "")}Next in {TestStepSeconds:0} s.");
        RenderLog.Info($"Upscaler test {upscalerTestStep + 1}/{UpscalerTests.Length}: {test.Title} " +
                       $"(Upscaling={test.Level}, backend={test.Kind})");
    }

    // The HDR TAA/upscaler backend. VULKAN_UPSCALER=fsr selects the native AMD FSR provider when its bridge library
    // is deployed next to the plugin; otherwise the built-in TAAU is used.
    private IUpscaler EnsureUpscaler()
    {
        var requested = Config.EffectiveUpscaler;
        if (upscaler != null && activeUpscalerKind == requested)
            return upscaler;

        if (upscaler != null)
        {
            // Live backend switch (settings dropdown or the test matrix): the old history images may still be read
            // by in-flight frames.
            device.Api.vkDeviceWaitIdle();
            upscaler.Dispose();
            upscaler = null;
        }

        activeUpscalerKind = requested;
        if (requested == UpscalerKind.AmdFsr && AmdFsrUpscaler.TryCreate(gpu, out var fsr))
        {
            upscaler = fsr;
            RenderLog.Info("Upscaler: AMD FSR 3.1 (FidelityFX Vulkan)");
        }
        else
        {
            if (requested == UpscalerKind.AmdFsr)
                RenderLog.Warning("AMD FSR requested, but libamdfidelityfx_fsr3_vk.so is not deployed; " +
                                  "using the built-in TAAU");
            upscaler = new TaaPass(gpu);
            RenderLog.Info("Upscaler: built-in TAAU");
        }
        return upscaler;
    }

    // VULKAN_GPU_PROFILE=1 (device with pipelineStatisticsQuery): fragment-shader invocations and input primitives of
    // the opaque model pass (phase 1), logged every 5 s as an overdraw estimate (invocations / render pixels).
    private static readonly bool StatsVoxels = Environment.GetEnvironmentVariable("VULKAN_STATS_PASS") == "voxels";
    // VULKAN_STATS_PASS=transparent: the pass statistics count the glass pass instead.
    private static readonly bool StatsTransparent = Environment.GetEnvironmentVariable("VULKAN_STATS_PASS") == "transparent";
    // VULKAN_STATS_PASS=shadow: the sun cascades.
    private static readonly bool StatsShadow = Environment.GetEnvironmentVariable("VULKAN_STATS_PASS") == "shadow";
    // VULKAN_STATS_PASS=occlusion: samples that pass the depth test in the second occlusion phase (see
    // CullParams.ActorBoxMode). An occlusion query: shader invocations also count fragments the late depth test rejects.
    private static readonly bool StatsOcclusion = Environment.GetEnvironmentVariable("VULKAN_STATS_PASS") == "occlusion";
    private static readonly bool SpotStats = Environment.GetEnvironmentVariable("VULKAN_SHADOW_STATS") == "1";
    private long spotStatsLog;
    private static readonly bool DepthPrepassEnabled = Environment.GetEnvironmentVariable("VULKAN_DEPTH_PREPASS") != "0";
    private static readonly bool OpaqueStatistics = Environment.GetEnvironmentVariable("VULKAN_GPU_PROFILE") == "1";
    private VkQueryPool opaqueStatsPool;
    private bool opaqueStatsWritten0, opaqueStatsWritten1, opaqueStatsWritten2;
    private long opaqueStatsLog;
    private double opaqueStatsFragments, opaqueStatsPrimitives, opaqueStatsVertices, opaqueStatsClipIn, opaqueStatsClipOut;
    private int opaqueStatsSamples;

    private unsafe bool BeginOpaqueStatistics(VkCommandBuffer commands)
    {
        if (!OpaqueStatistics || gpuProfiler == null || !device.Caps.PipelineStatisticsQuery || FrameLoop.FramesInFlight > 3)
            return false;
        var api = device.Api;
        var slotIndex = (uint)frameLoop.FrameSlot;
        if (opaqueStatsPool.IsNull)
        {
            var info = new VkQueryPoolCreateInfo
            {
                queryType = StatsOcclusion ? VkQueryType.Occlusion : VkQueryType.PipelineStatistics,
                queryCount = (uint)FrameLoop.FramesInFlight,
                pipelineStatistics = StatsOcclusion ? VkQueryPipelineStatisticFlags.None : VkQueryPipelineStatisticFlags.FragmentShaderInvocations |
                                     VkQueryPipelineStatisticFlags.InputAssemblyPrimitives |
                                     VkQueryPipelineStatisticFlags.VertexShaderInvocations |
                                     VkQueryPipelineStatisticFlags.ClippingInvocations |
                                     VkQueryPipelineStatisticFlags.ClippingPrimitives,
            };
            VkQueryPool pool;
            if (api.vkCreateQueryPool(&info, null, &pool) != VkResult.Success)
                return false;
            opaqueStatsPool = pool;
        }
        // This slot's previous result (written FramesInFlight frames ago, its fence has completed).
        var written = slotIndex switch { 0 => opaqueStatsWritten0, 1 => opaqueStatsWritten1, _ => opaqueStatsWritten2 };
        if (written)
        {
            var results = stackalloc ulong[5];
            if (api.vkGetQueryPoolResults(opaqueStatsPool, slotIndex, 1, 40, results, 40,
                    VkQueryResultFlags.Bit64) == VkResult.Success)
            {
                if (StatsOcclusion)
                {
                    results[4] = results[0];
                    results[0] = 0;
                }
                // Statistics are reported in bit order: input-assembly primitives, vertex-shader invocations,
                // clipping invocations, clipping primitives, fragment invocations.
                opaqueStatsPrimitives += results[0];
                opaqueStatsVertices += results[1];
                opaqueStatsClipIn += results[2];
                opaqueStatsClipOut += results[3];
                opaqueStatsFragments += results[4];
                opaqueStatsSamples++;
            }
        }
        if (opaqueStatsSamples > 0 && Environment.TickCount64 - opaqueStatsLog > 5000)
        {
            opaqueStatsLog = Environment.TickCount64;
            var pixels = (double)sceneTargets.Extent.width * sceneTargets.Extent.height;
            RenderLog.Info($"{(StatsOcclusion ? "Occlusion phase 2" : StatsTransparent ? "Glass" : StatsShadow ? "Shadow" : StatsVoxels ? "Voxel" : "Opaque")} pass statistics ({opaqueStatsSamples} frames): {opaqueStatsFragments / opaqueStatsSamples / 1e6:F6}M " +
                           $"fragment invocations = {opaqueStatsFragments / opaqueStatsSamples / pixels:F2} x the render pixels, " +
                           $"{opaqueStatsPrimitives / opaqueStatsSamples / 1e6:F2}M input primitives, " +
                           $"{opaqueStatsVertices / opaqueStatsSamples / 1e6:F2}M vertex invocations " +
                           $"({opaqueStatsVertices / Math.Max(opaqueStatsPrimitives, 1):F2} per triangle), clipping " +
                           $"{opaqueStatsClipIn / opaqueStatsSamples / 1e6:F2}M in / {opaqueStatsClipOut / opaqueStatsSamples / 1e6:F2}M out");
            opaqueStatsFragments = opaqueStatsPrimitives = opaqueStatsVertices = opaqueStatsClipIn = opaqueStatsClipOut = 0;
            opaqueStatsSamples = 0;
        }
        api.vkCmdResetQueryPool(commands, opaqueStatsPool, slotIndex, 1);
        api.vkCmdBeginQuery(commands, opaqueStatsPool, slotIndex,
            StatsOcclusion ? VkQueryControlFlags.Precise : VkQueryControlFlags.None);
        switch (slotIndex)
        {
            case 0: opaqueStatsWritten0 = true; break;
            case 1: opaqueStatsWritten1 = true; break;
            default: opaqueStatsWritten2 = true; break;
        }
        return true;
    }

    private static readonly bool ProbeFullLights = Environment.GetEnvironmentVariable("VULKAN_PROBE_FULL_LIGHTS") == "1";

    // VULKAN_LOD_BIAS_EXTRA=<x>: added to the material texture LOD bias (AMD's FSR guideline is log2(ratio) - 1).
    private static readonly float LodBiasExtra =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_LOD_BIAS_EXTRA"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var lodExtra) ? Math.Clamp(lodExtra, -2f, 1f) : 0f;

    // VULKAN_SHARPENING=<0..1> overrides the Sharpening setting for comparison captures.
    private static readonly float? SharpnessOverride =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_SHARPENING"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var sharpening) ? sharpening : null;

    private static float Halton(int index, int radix)
    {
        var result = 0f;
        var fraction = 1f / radix;
        while (index > 0)
        {
            result += (index % radix) * fraction;
            index /= radix;
            fraction /= radix;
        }
        return result;
    }

    private static double Ms(long start) =>
        (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

    private void LimitFrameRate()
    {
        var fps = Config.Current.FrameLimit switch
        {
            FrameLimitKind.Fps30 => 30.0,
            FrameLimitKind.Fps60 => 60.0,
            FrameLimitKind.Fps120 => 120.0,
            FrameLimitKind.Fps240 => 240.0,
            _ => 0.0,
        };
        if (fps <= 0)
        {
            nextFrameTime = 0;
            return;
        }

        var now = frameLimitClock.Elapsed.TotalSeconds;
        if (nextFrameTime == 0 || nextFrameTime < now - 1)
            nextFrameTime = now;
        nextFrameTime += 1.0 / fps;

        if (nextFrameTime <= now)
        {
            nextFrameTime = now + 1.0 / fps;
            return;
        }

        var wait = nextFrameTime - now;
        if (wait > 0.0015)
            Thread.Sleep((int)((wait - 0.001) * 1000));
        while (frameLimitClock.Elapsed.TotalSeconds < nextFrameTime)
            Thread.SpinWait(100);
    }

    // The 3D scene into the HDR targets. No geometry yet: clears to the space background.
    private static VkSampleCountFlags ToSamples(int level) => level switch
    {
        <= 0 => VkSampleCountFlags.Count1,
        1 => VkSampleCountFlags.Count2,
        2 => VkSampleCountFlags.Count4,
        _ => VkSampleCountFlags.Count8,
    };

    private static uint ProbeResolution(int quality) => quality switch
    {
        <= 0 => 128,
        1 => 256,
        _ => 512,
    };

    // The TLAS is filled and built on the compute queue while the graphics queue draws shadows, the depth pre-pass and the
    // opaque scene (roadmap A4; 0.2 ms less per frame). VULKAN_ASYNC_TLAS=0 keeps it on the graphics queue, "ab" alternates every 120 frames inside one run and reports the frame
    // time of both variants (the profiler's total mixes them).
    private static readonly string asyncTlasMode = Environment.GetEnvironmentVariable("VULKAN_ASYNC_TLAS");
    private long asyncTlasFrame;
    private bool AsyncTlasNow()
    {
        if (asyncTlasMode == "0" || !frameLoop.AsyncComputeAvailable)
            return false;
        var now = asyncTlasMode != "ab" || asyncTlasFrame++ / 120 % 2 == 0;
        if (asyncTlasMode == "ab")
            gpuProfiler?.Variant(now ? "async" : "graphics-queue");
        return now;
    }

    // A new graphics command buffer starts without state: bind the descriptor sets again.
    private VkCommandBuffer ContinueFrame()
    {
        var commands = frameLoop.Commands;
        gpu.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        gpu.Bindless.Bind(commands, VkPipelineBindPoint.Compute);
        gpuProfiler?.Continue(commands);
        return commands;
    }

    private unsafe void RecordScene(VkCommandBuffer commands)
    {
        UpdateUpscalerTest();
        var api = device.Api;
        var resolution = BackBufferResolution;
        var renderScale = SceneRenderScale;
        var targetWidth = (uint)Math.Max(1, resolution.X * renderScale);
        var targetHeight = (uint)Math.Max(1, resolution.Y * renderScale);
        if (sceneTargets.Color != null &&
            (sceneTargets.Extent.width != targetWidth || sceneTargets.Extent.height != targetHeight ||
             sceneTargets.Samples != sceneSamples))
        {
            // Resolution/preset changes recycle scene targets and may also rebuild the upscaler context. Drain first
            // so no in-flight frame still references the images or the old FSR context (GPUVM faults were observed
            // when switching Quality/Balanced/Performance while the previous frame was executing).
            device.WaitIdle();
        }
        sceneTargets.EnsureSize(targetWidth, targetHeight, sceneSamples);
        var extent = sceneTargets.Extent;

        frameLoop.Barrier(sceneTargets.Color.Handle, sceneTargets.Color.FullRange,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, sceneTargets.ColorLayout,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal);
        frameLoop.Barrier(sceneTargets.GBuffer.Handle, sceneTargets.GBuffer.FullRange,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.None, sceneTargets.GBufferLayout,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal);
        frameLoop.Barrier(sceneTargets.GBuffer2.Handle, sceneTargets.GBuffer2.FullRange,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.None, sceneTargets.GBuffer2Layout,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal);
        if (sceneSamples != VkSampleCountFlags.Count1)
        {
            frameLoop.Barrier(sceneTargets.ColorMs.Handle, sceneTargets.ColorMs.FullRange,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.None, VkImageLayout.Undefined,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal);
            frameLoop.Barrier(sceneTargets.GBufferMs.Handle, sceneTargets.GBufferMs.FullRange,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.None, VkImageLayout.Undefined,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal);
            frameLoop.Barrier(sceneTargets.GBuffer2Ms.Handle, sceneTargets.GBuffer2Ms.FullRange,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.None, VkImageLayout.Undefined,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal);
            frameLoop.Barrier(sceneTargets.DepthMs.Handle, sceneTargets.DepthMs.FullRange,
                VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.LateFragmentTests, VkAccessFlags2.None, VkImageLayout.Undefined,
                VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests, VkAccessFlags2.DepthStencilAttachmentWrite, VkImageLayout.DepthAttachmentOptimal);
        }
        frameLoop.Barrier(sceneTargets.Depth.Handle, sceneTargets.Depth.FullRange,
            VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.LateFragmentTests, VkAccessFlags2.None, VkImageLayout.Undefined,
            VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests, VkAccessFlags2.DepthStencilAttachmentWrite, VkImageLayout.DepthAttachmentOptimal);
        sceneTargets.DepthLayout = VkImageLayout.DepthAttachmentOptimal;

        var colorAttachments = stackalloc VkRenderingAttachmentInfo[4];
        var multisampled = sceneSamples != VkSampleCountFlags.Count1;
        colorAttachments[0] = new VkRenderingAttachmentInfo
        {
            imageView = multisampled ? sceneTargets.ColorMs.View : sceneTargets.Color.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            resolveMode = multisampled ? VkResolveModeFlags.Average : VkResolveModeFlags.None,
            resolveImageView = multisampled ? sceneTargets.Color.View : default,
            resolveImageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue { color = new VkClearColorValue(0.004f, 0.005f, 0.009f, 1f) },
        };
        colorAttachments[1] = new VkRenderingAttachmentInfo
        {
            imageView = multisampled ? sceneTargets.GBufferMs.View : sceneTargets.GBuffer.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            resolveMode = multisampled ? VkResolveModeFlags.Average : VkResolveModeFlags.None,
            resolveImageView = multisampled ? sceneTargets.GBuffer.View : default,
            resolveImageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue { color = new VkClearColorValue(0f, 0f, 0f, 0f) },
        };
        colorAttachments[2] = new VkRenderingAttachmentInfo
        {
            imageView = multisampled ? sceneTargets.GBuffer2Ms.View : sceneTargets.GBuffer2.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            resolveMode = multisampled ? VkResolveModeFlags.Average : VkResolveModeFlags.None,
            resolveImageView = multisampled ? sceneTargets.GBuffer2.View : default,
            resolveImageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue { color = new VkClearColorValue(0f, 0f, 0f, 0f) },
        };
        // TAA motion vectors: models write their motion, everything else stays "unset" (reprojected from depth).
        // Without TAA (or with MSAA) the attachment has no view and writes are discarded.
        var velocity = taaEnabled && sceneTargets.Velocity != null;
        if (velocity)
        {
            frameLoop.Barrier(sceneTargets.Velocity.Handle, sceneTargets.Velocity.FullRange,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.None, VkImageLayout.Undefined,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkImageLayout.ColorAttachmentOptimal);
            sceneTargets.VelocityLayout = VkImageLayout.ColorAttachmentOptimal;
        }
        colorAttachments[3] = new VkRenderingAttachmentInfo
        {
            imageView = velocity ? sceneTargets.Velocity.View : VkImageView.Null,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue
            {
                color = new VkClearColorValue(SceneTargets.VelocityUnset, SceneTargets.VelocityUnset, 0f, 0f),
            },
        };
        sceneTargets.ColorLayout = VkImageLayout.ColorAttachmentOptimal;
        sceneTargets.GBufferLayout = VkImageLayout.ColorAttachmentOptimal;
        sceneTargets.GBuffer2Layout = VkImageLayout.ColorAttachmentOptimal;
        var depthAttachment = new VkRenderingAttachmentInfo
        {
            imageView = multisampled ? sceneTargets.DepthMs.View : sceneTargets.Depth.View,
            imageLayout = VkImageLayout.DepthAttachmentOptimal,
            resolveMode = multisampled ? VkResolveModeFlags.SampleZero : VkResolveModeFlags.None,
            resolveImageView = multisampled ? sceneTargets.Depth.View : default,
            resolveImageLayout = VkImageLayout.DepthAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue { depthStencil = new VkClearDepthStencilValue(0f, 0) }, // Reverse Z: far = 0
        };
        var renderingInfo = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, extent.width, extent.height),
            layerCount = 1,
            colorAttachmentCount = 4,
            pColorAttachments = colorAttachments,
            pDepthAttachment = &depthAttachment,
        };

        lastCulledActors = 0;
        lastDrawnActors = 0;
        var sceneReady = camera.HasValue && hasEnvironment;
        var frameConstants = 0ul;
        if (sceneReady)
        {
            // Compute skinning, GPU culling and the shadow depth pass must run outside dynamic rendering.
            ProfileMark("scene-setup");
            BuildFrameLights();
            modelPass.SetFrameLights(frameLights.Address, frameLights.Count);
            ProfileMark("frame-lights");
            modelPass.RecordSkinning(commands, camera, loddingSettings, actors);
            ProfileMark("skinning");
            if (voxelPass != null)
                modelPass.ExternalStaticShadowRevision = voxelPass.StaticRevision;
            modelPass.RecordPrepare(commands, frameLoop.FrameSlot, camera, loddingSettings, actors,
                environment.EnvironmentLight.SunLightDirection, mark: cpuProfiler != null ? cpuProfiler.Mark : null);
            ProfileMark("cull");
            // Phase 6: TLAS from this frame's actor records plus the near terrain cells (camera-relative instances).
            accelerationStructures?.ExtraInstances.Clear();
            accelerationStructures?.ExtraInstanceData.Clear();
            if (accelerationStructures != null)
                voxelPass?.AppendRtInstances(accelerationStructures.ExtraInstances,
                    accelerationStructures.ExtraInstanceData, camera.Position);
            cpuProfiler?.Mark("tlas-terrain");
            if (accelerationStructures != null && (modelPass.PrepareTlasInputs(accelerationStructures, frameLoop.FrameSlot,
                    out var tlasActors, out var tlasActorCount, out var tlasTable, out var tlasCapacity) |
                    accelerationStructures.ExtraInstances.Count > 0))
            {
                cpuProfiler?.Mark("tlas-inputs");
                var tlasAsync = AsyncTlasNow() && modelPass.CubeAgeAddress == 0; // block ages are written later this frame
                var tlasCommands = commands;
                if (tlasAsync)
                {
                    tlasCommands = frameLoop.BeginAsyncCompute();
                    commands = ContinueFrame();
                    gpuProfiler?.BeginAsync(tlasCommands, "async-tlas");
                }
                accelerationStructures.RecordTlas(tlasCommands, frameLoop.FrameSlot, tlasActors, tlasActorCount, tlasTable,
                    tlasCapacity, (Vector3)(camera.Position - modelPass.RenderOrigin),
                    modelPass.CubeAgeAddress, ModelPass.RtCullAge, tlasAsync);
                if (tlasAsync)
                    gpuProfiler?.EndAsync(tlasCommands);
                ProfileMark("tlas");
            }
            var shadowStats = StatsShadow && BeginOpaqueStatistics(commands);
            modelPass.RecordShadow(commands, camera, gpuProfiler != null || cpuProfiler != null ? ProfileMark : null,
                voxelPass == null ? null : RecordVoxelShadowCasters);
            if (shadowStats)
                device.Api.vkCmdEndQuery(commands, opaqueStatsPool, (uint)frameLoop.FrameSlot);
            // Long-range voxel terrain shadows (mountains over valleys at low sun), voxels only.
            if (modelPass.ShadowsReady && voxelPass != null && !noTerrainShadow)
            {
                terrainShadow ??= new TerrainShadowMap(gpu);
                terrainShadow.Record(commands, camera.Position, environment.EnvironmentLight.SunLightDirection,
                    RecordTerrainShadowCasters, voxelPass.StaticRevision);
                ProfileMark("terrain-shadow");
            }
            PrepareSkyOcclusion();
            frameConstants = PrepareFrameConstants(environment);
            lastFrameConstants = frameConstants;
            lightClusters?.Record(commands, frameConstants);
            ProfileMark("light-clusters");
            RecordSkyOcclusion(commands);
            ProfileMark("sky-occlusion");
            if (spotShadows != null && spotShadows.Active.Count != lastSpotShadowCount)
            {
                lastSpotShadowCount = spotShadows.Active.Count;
                RenderLog.Info($"Shadowed spot lights: {lastSpotShadowCount}");
            }
            if (spotShadows is { Active.Count: > 0 })
            {
                spotShadows.Render(commands, frameLoop.FrameSlot, modelPass, voxelPass, camera, loddingSettings,
                    lastFrameConstantsData);
                if (SpotStats && Environment.TickCount64 - spotStatsLog > 5000)
                {
                    spotStatsLog = Environment.TickCount64;
                    var s = spotShadows;
                    RenderLog.Info($"Spot shadow maps over {s.StatFrames} frames: skipped {s.StatSkipped}, re-rendered: new {s.StatNew}, " +
                                   $"pose {s.StatPose}, scene {s.StatScene}, moved actor {s.StatMoved} (last: {modelPass?.LastConeMover}), age {s.StatAge}; " +
                                   $"CPU per frame: model cull {s.StatModelTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / Math.Max(s.StatFrames, 1):F3} ms, " +
                                   $"terrain {s.StatVoxelTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / Math.Max(s.StatFrames, 1):F3} ms " +
                                   $"(shadow-type terrain views: {voxelPass?.ShadowCellsPassed / Math.Max(s.StatFrames, 1)} cells, " +
                                   $"{voxelPass?.ShadowDraws / Math.Max(s.StatFrames, 1)} draws per frame)");
                    if (voxelPass != null)
                        voxelPass.ShadowCellsPassed = voxelPass.ShadowDraws = 0;
                    s.StatFrames = s.StatSkipped = s.StatNew = s.StatPose = s.StatScene = s.StatMoved = s.StatAge = 0;
                    s.StatModelTicks = s.StatVoxelTicks = 0;
                }
                ProfileMark("spot-shadows");
            }
            particlePass?.RecordCompute(commands, camera, sceneTargets, frameConstants);
            ProfileMark("particle-sim");
            if (voxelPass != null)
            {
                // Stock grass settings: user draw distance/density and the MyCommon wind vector.
                voxelPass.GrassDrawDistance = renderSettings.User.GrassDrawDistance;
                voxelPass.GrassDensityFactor = renderSettings.User.GrassDensityFactor;
                var azimuth = renderSettings.WindAzimuth * MathF.PI / 180f;
                voxelPass.WindVector = new Vector3(MathF.Cos(azimuth), 0f, MathF.Sin(azimuth)) * renderSettings.WindStrength;
                voxelPass.RecordFoliageGeneration(commands, camera);
                ProfileMark("foliage-generate");
                voxelPass.FrameLights = frameLights;
                voxelPass.RecordMainCull(commands, camera);
                ProfileMark("voxel-cull");
            }
        }

        // Two-phase occlusion culling splits the opaque pass: part 1 draws last frame's visible models and the
        // voxels (MSAA colour is stored without resolving, depth is resolved for the pyramid), then the depth
        // pyramid and the phase-2 cull run, and part 2 continues with everything loaded.
        var occlusion = sceneReady && modelPass.OcclusionPending;
        if (occlusion && multisampled)
        {
            for (var i = 0; i < 3; i++)
            {
                colorAttachments[i].resolveMode = VkResolveModeFlags.None;
                colorAttachments[i].resolveImageView = default;
            }
        }
        // Depth pre-pass of the GPU-driven opaque buckets (2026-12-17: the opaque pass shaded 1.5x the render pixels,
        // ~3x on the ship): the colour pass then shades only visible fragments. Single-sample (TAA) only;
        // VULKAN_DEPTH_PREPASS=0 disables it for A/B comparisons.
        modelPass.DepthPrepassActive = false;
        if (sceneReady && !multisampled && DepthPrepassEnabled && modelPass.DepthPrepassAvailable)
        {
            var prepassDepth = depthAttachment;
            var prepassInfo = new VkRenderingInfo
            {
                renderArea = renderingInfo.renderArea,
                layerCount = 1,
                pDepthAttachment = &prepassDepth,
            };
            api.vkCmdBeginRendering(commands, &prepassInfo);
            modelPass.RecordDepthPrepass(commands, sceneTargets, frameConstants);
            api.vkCmdEndRendering(commands);
            var prepassBarrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
                srcAccessMask = VkAccessFlags2.DepthStencilAttachmentWrite,
                dstStageMask = VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
                dstAccessMask = VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite,
            };
            var prepassDependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &prepassBarrier };
            api.vkCmdPipelineBarrier2(commands, &prepassDependency);
            depthAttachment.loadOp = VkAttachmentLoadOp.Load;
            modelPass.DepthPrepassActive = true;
            ProfileMark(modelPass.MeshletsThisFrame ? "depth-prepass-mesh" : "depth-prepass");
        }
        api.vkCmdBeginRendering(commands, &renderingInfo);
        if (sceneReady)
        {
            skyboxPass.Record(commands, sceneTargets, frameConstants);
            // VULKAN_STATS_PASS=voxels: the statistics query wraps the voxel pass instead of the opaque models.
            var statsQuery = !StatsVoxels && !StatsTransparent && !StatsOcclusion && !StatsShadow && BeginOpaqueStatistics(commands);
            lastDrawnActors = modelPass.Record(commands, sceneTargets, camera, loddingSettings, actors,
                frameConstants, out lastCulledActors);
            modelPass.DepthPrepassActive = false;
            if (statsQuery)
                api.vkCmdEndQuery(commands, opaqueStatsPool, (uint)frameLoop.FrameSlot);
            ProfileMark("opaque-models");
            var voxelStats = StatsVoxels && !StatsTransparent && BeginOpaqueStatistics(commands);
            voxelPass?.Record(commands, sceneTargets, camera, frameConstants);
            if (voxelStats)
                api.vkCmdEndQuery(commands, opaqueStatsPool, (uint)frameLoop.FrameSlot);
            ProfileMark("voxels");
            if (occlusion)
            {
                api.vkCmdEndRendering(commands);
                // The MSAA depth resolve is a colour-attachment-output write: wait for it too, or the pyramid can
                // read a partially resolved depth buffer (random false occlusion: flickering turret barrels).
                frameLoop.Barrier(sceneTargets.Depth.Handle, sceneTargets.Depth.FullRange,
                    VkPipelineStageFlags2.LateFragmentTests | VkPipelineStageFlags2.ColorAttachmentOutput,
                    VkAccessFlags2.DepthStencilAttachmentWrite | VkAccessFlags2.ColorAttachmentWrite,
                    VkImageLayout.DepthAttachmentOptimal,
                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead,
                    VkImageLayout.ShaderReadOnlyOptimal);
                modelPass.RecordOcclusionPhase2(commands, sceneTargets);
                frameLoop.Barrier(sceneTargets.Depth.Handle, sceneTargets.Depth.FullRange,
                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead,
                    VkImageLayout.ShaderReadOnlyOptimal,
                    VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
                    VkAccessFlags2.DepthStencilAttachmentWrite | VkAccessFlags2.DepthStencilAttachmentRead,
                    VkImageLayout.DepthAttachmentOptimal);
                ProfileMark("occlusion-cull");

                for (var i = 0; i < 4; i++)
                {
                    colorAttachments[i].loadOp = VkAttachmentLoadOp.Load;
                    if (i == 3)
                        continue;
                    if (multisampled)
                    {
                        colorAttachments[i].resolveMode = VkResolveModeFlags.Average;
                    }
                }
                if (multisampled)
                {
                    colorAttachments[0].resolveImageView = sceneTargets.Color.View;
                    colorAttachments[1].resolveImageView = sceneTargets.GBuffer.View;
                    colorAttachments[2].resolveImageView = sceneTargets.GBuffer2.View;
                }
                depthAttachment.loadOp = VkAttachmentLoadOp.Load;
                // Part 2 loads the colour attachments part 1 wrote (colour, G-buffers, velocity).
                var colorDependency = new VkMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.ColorAttachmentOutput,
                    srcAccessMask = VkAccessFlags2.ColorAttachmentWrite,
                    dstStageMask = VkPipelineStageFlags2.ColorAttachmentOutput,
                    dstAccessMask = VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite,
                };
                var colorDependencyInfo = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &colorDependency };
                api.vkCmdPipelineBarrier2(commands, &colorDependencyInfo);
                api.vkCmdBeginRendering(commands, &renderingInfo);
                var occlusionStats = StatsOcclusion && BeginOpaqueStatistics(commands);
                modelPass.RecordOcclusionDraws(commands, sceneTargets, frameConstants);
                if (occlusionStats)
                    api.vkCmdEndQuery(commands, opaqueStatsPool, (uint)frameLoop.FrameSlot);
                ProfileMark("occlusion-draws");
            }
            voxelPass?.RecordFoliage(commands, sceneTargets.Extent, frameConstants);
            ProfileMark("foliage");
            atmospherePass?.Record(commands, camera, frameConstants);
            cloudPass?.Record(commands, camera, frameConstants);
            if (debugTreeMarkers && debugDraw != null)
                AddTreeMarkers(150f);
            // VULKAN_DEBUG_LIGHT_MARKERS=1: a marker at the shading position of the nearest lights (green: ray-traced
            // shadow channel, red: none), to see where a lamp's light really sits (point offset).
            if (debugLightMarkers && debugDraw != null)
                sceneLights.AddMarkers(debugDraw, camera.Position, 8);
            debugDraw?.Record(commands, camera);
        }

        api.vkCmdEndRendering(commands);
        debugDraw?.Clear();

        // The opaque scene is the source for screen-space reflections in transparent materials and
        // in the composite pass; move it to a sampled layout before the OIT pass.
        if (sceneReady)
        {
            frameLoop.Barrier(sceneTargets.Color.Handle, sceneTargets.Color.FullRange,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
                VkImageLayout.ShaderReadOnlyOptimal);
            frameLoop.Barrier(sceneTargets.GBuffer.Handle, sceneTargets.GBuffer.FullRange,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
                VkImageLayout.ShaderReadOnlyOptimal);
            frameLoop.Barrier(sceneTargets.GBuffer2.Handle, sceneTargets.GBuffer2.FullRange,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
                VkImageLayout.ShaderReadOnlyOptimal);
            sceneTargets.ColorLayout = VkImageLayout.ShaderReadOnlyOptimal;
            sceneTargets.GBufferLayout = VkImageLayout.ShaderReadOnlyOptimal;
            sceneTargets.GBuffer2Layout = VkImageLayout.ShaderReadOnlyOptimal;
            if (sceneTargets.VelocityLayout == VkImageLayout.ColorAttachmentOptimal)
            {
                frameLoop.Barrier(sceneTargets.Velocity.Handle, sceneTargets.Velocity.FullRange,
                    VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                    VkImageLayout.ColorAttachmentOptimal,
                    VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
                    VkImageLayout.ShaderReadOnlyOptimal);
                sceneTargets.VelocityLayout = VkImageLayout.ShaderReadOnlyOptimal;
            }

            // First TLAS readers: wait for the compute queue here.
            if (frameLoop.AsyncComputeOpen)
            {
                ProfileMark("before-async-wait");
                frameLoop.WaitForAsyncCompute();
                commands = ContinueFrame();
                ProfileMark("async-wait");
            }

            if (SerialPassesAb)
            {
                serialPassesNow = serialPassesFrame++ / 120 % 2 == 0;
                ProfileMark("before-group");
            }
            // Side-by-side passes: the glass, the ray-traced reflections, the sun/lamp mask and the GI trace only read the
            // finished depth, G-buffer and TLAS and write their own targets. All barriers are recorded before and after the
            // group, none inside, so the GPU overlaps them. One after the other, every pass waited for the last slow rays of
            // the pass before it (1,000 glass pixels cost 0.3 ms). See SerialPasses for the A/B switch.
            // DepthReadOnlyOptimal: depth test and shader reads at the same time.
            frameLoop.Barrier(sceneTargets.Depth.Handle, sceneTargets.Depth.FullRange,
                VkPipelineStageFlags2.LateFragmentTests | VkPipelineStageFlags2.EarlyFragmentTests,
                VkAccessFlags2.DepthStencilAttachmentWrite, VkImageLayout.DepthAttachmentOptimal,
                VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests |
                VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader,
                VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.ShaderSampledRead,
                VkImageLayout.DepthReadOnlyOptimal);
            sceneTargets.DepthLayout = VkImageLayout.DepthReadOnlyOptimal;
            var drawMask = sceneReady && rtShadowMask != null && rtShadowMask.Prepare(frameLoop, sceneTargets, frameConstants,
                lastFrameConstantsData.Tlas != 0 ? lastFrameConstantsData.RtShadowQuality : 0u);
            var drawReflections = sceneReady && rtReflections != null && lastFrameConstantsData.RtReflections != 0 &&
                                  rtReflections.Prepare(frameLoop, sceneTargets, frameConstants, RtReflectionLevel);
            var drawGi = sceneReady && rtGi != null && lastFrameConstantsData.Tlas != 0 &&
                         rtGi.Prepare(frameLoop, sceneTargets, frameConstants, RtGiLevel);

            // The GI rays are a compute dispatch (RtGiPass): the barriers of what they read (G-buffer, shadow maps, skinned
            // vertices) name the fragment or geometry stages only.
            if (drawGi)
                frameLoop.MemoryBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite,
                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.MemoryRead);

            frameLoop.Barrier(sceneTargets.OitAccum.Handle, sceneTargets.OitAccum.FullRange,
                sceneTargets.OitAccumLayout == VkImageLayout.Undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.FragmentShader,
                sceneTargets.OitAccumLayout == VkImageLayout.Undefined ? VkAccessFlags2.None : VkAccessFlags2.ShaderSampledRead,
                sceneTargets.OitAccumLayout,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkImageLayout.ColorAttachmentOptimal);
            frameLoop.Barrier(sceneTargets.OitReveal.Handle, sceneTargets.OitReveal.FullRange,
                sceneTargets.OitRevealLayout == VkImageLayout.Undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.FragmentShader,
                sceneTargets.OitRevealLayout == VkImageLayout.Undefined ? VkAccessFlags2.None : VkAccessFlags2.ShaderSampledRead,
                sceneTargets.OitRevealLayout,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkImageLayout.ColorAttachmentOptimal);
            frameLoop.Barrier(sceneTargets.GlassReveal.Handle, sceneTargets.GlassReveal.FullRange,
                sceneTargets.GlassRevealLayout == VkImageLayout.Undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.FragmentShader,
                sceneTargets.GlassRevealLayout == VkImageLayout.Undefined ? VkAccessFlags2.None : VkAccessFlags2.ShaderSampledRead,
                sceneTargets.GlassRevealLayout,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkImageLayout.ColorAttachmentOptimal);
            sceneTargets.OitAccumLayout = VkImageLayout.ColorAttachmentOptimal;
            sceneTargets.OitRevealLayout = VkImageLayout.ColorAttachmentOptimal;
            sceneTargets.GlassRevealLayout = VkImageLayout.ColorAttachmentOptimal;

            // Attachment 2 (glass-only revealage) belongs to the glass pass only; the billboard/particle pass below
            // renders with the first two.
            var oitAttachments = stackalloc VkRenderingAttachmentInfo[3];
            oitAttachments[0] = new VkRenderingAttachmentInfo
            {
                imageView = sceneTargets.OitAccum.View,
                imageLayout = VkImageLayout.ColorAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue { color = new VkClearColorValue(0f, 0f, 0f, 0f) },
            };
            oitAttachments[1] = new VkRenderingAttachmentInfo
            {
                imageView = sceneTargets.OitReveal.View,
                imageLayout = VkImageLayout.ColorAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue { color = new VkClearColorValue(1f, 0f, 0f, 0f) },
            };
            oitAttachments[2] = new VkRenderingAttachmentInfo
            {
                imageView = sceneTargets.GlassReveal.View,
                imageLayout = VkImageLayout.ColorAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue { color = new VkClearColorValue(1f, 0f, 0f, 0f) },
            };
            var oitDepth = new VkRenderingAttachmentInfo
            {
                imageView = sceneTargets.Depth.View,
                imageLayout = VkImageLayout.DepthReadOnlyOptimal,
                loadOp = VkAttachmentLoadOp.Load,
                storeOp = VkAttachmentStoreOp.None, // never written
            };
            var oitInfo = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, extent.width, extent.height),
                layerCount = 1,
                colorAttachmentCount = 3,
                pColorAttachments = oitAttachments,
                pDepthAttachment = &oitDepth,
            };

            // Decals are collected before the transparent pass: visible glass decals need the glass depth layer.
            decalPass?.Prepare(camera, actors, frameConstants);
            var transparentStats = StatsTransparent && BeginOpaqueStatistics(commands);
            api.vkCmdBeginRendering(commands, &oitInfo);
            if (!debugNoTransparent)
                lastDrawnActors += modelPass.RecordTransparent(commands, sceneTargets, frameConstants);
            api.vkCmdEndRendering(commands);
            if (transparentStats)
                api.vkCmdEndQuery(commands, opaqueStatsPool, (uint)frameLoop.FrameSlot);
            MarkGrouped("transparent-models");
            SerialPassBarrier(commands);
            if (drawReflections)
            {
                rtReflections.Draw(commands, sceneTargets, frameConstants);
                MarkGrouped("rt-reflections");
                SerialPassBarrier(commands);
            }
            // Ray-traced sun and lamp mask for the next frame's forward pass (Medium/High).
            if (drawMask)
            {
                rtShadowMask.Draw(commands, sceneTargets, frameConstants);
                MarkGrouped("rt-shadow-mask");
                SerialPassBarrier(commands);
            }
            if (CullParams.ActorBoxAb)
                gpuProfiler?.Variant(CullParams.ActorBoxMode != 0 ? "box" : "sphere");
            if (CullParams.ShadowTexelAb)
                gpuProfiler?.Variant(CullParams.ShadowTexelFactor != 0f ? "texel-lod" : "view-lod");
            if (RtGiPass.ComputeAb)
                gpuProfiler?.Variant(drawGi && rtGi.Compute ? "gi-compute" : "gi-pixel");
            if (drawGi)
            {
                rtGi.Draw(commands, sceneTargets, frameConstants);
                rtGi.Dispatch(commands, frameLoop.FrameSlot, sceneTargets, frameConstants);
                MarkGrouped("rt-gi-trace"); // the group's passes overlap: only the sum of its marks is meaningful
            }
            if (SerialPassesAb)
                ProfileMark(serialPassesNow ? "group-serial" : "group-side-by-side");
            if (drawReflections)
                rtReflections.Finish(frameLoop, sceneTargets);
            if (drawMask)
                rtShadowMask.Finish(frameLoop, sceneTargets);
            if (drawGi)
                rtGi.Finish(frameLoop, sceneTargets);

            // Billboards read the scene depth themselves (stock SOFT_PARTICLE: manual depth test + soft fade), so
            // they draw into the OIT targets without a depth attachment.
            frameLoop.Barrier(sceneTargets.Depth.Handle, sceneTargets.Depth.FullRange,
                VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests |
                VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader,
                VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.ShaderSampledRead,
                VkImageLayout.DepthReadOnlyOptimal,
                VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead,
                VkImageLayout.ShaderReadOnlyOptimal);
            sceneTargets.DepthLayout = VkImageLayout.ShaderReadOnlyOptimal;
            // The billboards below blend onto the glass in the same two targets.
            foreach (var image in (ReadOnlySpan<GpuImage>)[sceneTargets.OitAccum, sceneTargets.OitReveal])
                frameLoop.Barrier(image.Handle, image.FullRange,
                    VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                    VkImageLayout.ColorAttachmentOptimal,
                    VkPipelineStageFlags2.ColorAttachmentOutput,
                    VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite,
                    VkImageLayout.ColorAttachmentOptimal);

            // Glass decals (bullet holes in windows): nearest-glass depth layer, only on frames that need it
            // (stock renders its "second layer" depth only when transparent decals are visible).
            if (!debugNoTransparent && decalPass is { HasGlassDecals: true })
                RecordGlassDepth(commands);
            if (sceneReady && !debugNoTransparent)
                particlePass?.RecordCollide(commands);
            if (drawGi)
            {
                rtGi.Denoise(commands, frameLoop, sceneTargets, frameConstants);
                ProfileMark("rt-gi-denoise");
            }
            oitAttachments[0].loadOp = VkAttachmentLoadOp.Load;
            oitAttachments[1].loadOp = VkAttachmentLoadOp.Load;
            oitInfo.colorAttachmentCount = 2;
            oitInfo.pDepthAttachment = null;
            api.vkCmdBeginRendering(commands, &oitInfo);
            if (!debugNoTransparent)
            {
                billboards.OcclusionVisibility = modelPass.OcclusionVisibility;
                billboards.ViewportResolution = new Vector2(BackBufferResolution.X, BackBufferResolution.Y);
                billboards.Record(commands, sceneTargets, camera, actors, frameConstants, sharedData);
                // Procedural thruster plumes (Shaders/Scene/Thruster.slang), clipped against the readable scene depth.
                thrusters.OcclusionVisibility = modelPass.OcclusionVisibility;
                thrusters.Record(commands, sceneTargets, camera, actors, frameConstants, thrusterEffects);
            }
            if (!debugNoTransparent)
                decalPass?.RecordGlass(commands, sceneTargets, frameConstants);
            // Particles are composited with glass in the OIT targets like stock (sparks in front of a window stay in
            // front of it).
            if (sceneReady)
                particlePass?.RecordOit(commands);
            api.vkCmdEndRendering(commands);

            ProfileMark("transparent+billboards");

            // Decals change the opaque colour only (transparents are in the OIT targets, composited later). Before
            // the particles and additive billboards, which draw into the same colour; the depth is readable here.
            decalPass?.Record(commands, frameLoop, sceneTargets, camera, actors, frameConstants);
            ProfileMark("decals");
            if (sceneReady)
                particlePass?.RecordDraw(commands, camera, sceneTargets);
            if (!debugNoTransparent)
                billboards.RecordAdditive(commands, sceneTargets, camera, frameConstants);
            ProfileMark("particles+weather");

            frameLoop.Barrier(sceneTargets.OitAccum.Handle, sceneTargets.OitAccum.FullRange,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
                VkImageLayout.ShaderReadOnlyOptimal);
            frameLoop.Barrier(sceneTargets.OitReveal.Handle, sceneTargets.OitReveal.FullRange,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
                VkImageLayout.ShaderReadOnlyOptimal);
            frameLoop.Barrier(sceneTargets.GlassReveal.Handle, sceneTargets.GlassReveal.FullRange,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
                VkImageLayout.ShaderReadOnlyOptimal);
            sceneTargets.OitAccumLayout = VkImageLayout.ShaderReadOnlyOptimal;
            sceneTargets.OitRevealLayout = VkImageLayout.ShaderReadOnlyOptimal;
            sceneTargets.GlassRevealLayout = VkImageLayout.ShaderReadOnlyOptimal;
        }

    }

    // Top-down voxel and grid depth around the camera, so weather particles need open sky (no rain in
    // caves, under overhangs or under grid roofs). Only rendered while particle effects exist; VULKAN_NO_SKY_OCCLUSION=1 disables.
    // The nearest point/spot/thruster lights of the frame (transient, camera-relative). Built before the
    // GPU culling, which writes per-draw light masks from it.
    private long lastLightCountLog;

    private void BuildFrameLights()
    {
        var thrusterLights = thrusterEffects.BuildLights(camera.Position, actors);
        cpuProfiler?.Mark("thruster-lights");
        // Particle lights (explosion flashes, welding glow) from the last particle update.
        var beforeParticleLights = thrusterLights.Count;
        particlePass?.AppendLights(thrusterLights, camera.Position);
        cpuProfiler?.Mark("particle-lights");
        if (debugLights && Environment.TickCount64 - lastParticleLightLog > 5000)
        {
            lastParticleLightLog = Environment.TickCount64;
            RenderLog.Info($"Particle lights: {thrusterLights.Count - beforeParticleLights}, thruster lights {beforeParticleLights}");
        }
        if (debugLights && thrusterLights.Count > 0)
        {
            var l = thrusterLights[0];
            RenderLog.Info($"Thruster lights: {thrusterLights.Count}, first pos={l.PositionRange.X:F1},{l.PositionRange.Y:F1},{l.PositionRange.Z:F1} range={l.PositionRange.W:F2} color={l.ColorFalloff.X:F2},{l.ColorFalloff.Y:F2},{l.ColorFalloff.Z:F2} falloff={l.ColorFalloff.W:F2}");
        }
        // VULKAN_SPOT_SHADOWS=<n> overrides the Spotlight shadows setting (tests).
        spotShadows?.Begin(spotShadowOverride ?? Config.Current.SpotShadows, camera.Position);
        sceneLights.RtLightShadowsActive = accelerationStructures != null && lastFrameConstantsData.Tlas != 0 &&
                                           lastFrameConstantsData.RtShadowQuality >= 2 && lastFrameConstantsData.RtLightMask != 0;
        cpuProfiler?.Mark("spot-begin");
        var effectsDistance = Config.Current.EffectsDistance;
        cpuProfiler?.Mark("lights-config");
        frameLights = sceneLights.Build(gpu, camera.Position, actors, effectsDistance, thrusterLights, spotShadows,
            thrusterEffects.LightKeys, camera);
        cpuProfiler?.Mark("scene-lights");
        if (debugLights && Environment.TickCount64 - lastLightCountLog > 5000)
        {
            lastLightCountLog = Environment.TickCount64;
            RenderLog.Info($"Lights used: {sceneLights.UsedLights} of {sceneLights.CandidateCount} in range, farthest {sceneLights.FarthestUsedDistance:F0} m, " +
                           $"{sceneLights.ShadowCastingCandidates} with ray-traced shadows");
        }
    }

    // CPU part, before the frame constants are built (they carry the map matrix and the rain wetness).
    // The map is needed while weather particles exist or surfaces are still wet.
    private void PrepareSkyOcclusion()
    {
        UpdateRainWetness();
        skyOcclusionPrepared = false;
        if (particlePass == null)
            return;
        particlePass.SkyOcclusion = null;
        if (!particlePass.Enabled || (!particlePass.HasWeatherEffects && rainWetness <= 0f) || voxelPass == null ||
            skyOcclusion == null || noSkyOcclusion)
            return;

        // The map is world-anchored, so it is re-rendered only every 8 frames or when the camera moved more
        // than 2 m (inside a moving ship the roof moves with the camera); otherwise the stored map is
        // re-anchored to the current camera.
        var moved = (camera.Position - skyOcclusion.MapCameraPosition).LengthSquared() > 4.0;
        if (skyOcclusion.Valid && !moved && ++skyOcclusionAge < 8)
        {
            skyOcclusion.Reanchor(camera.Position);
            skyOcclusionPrepared = true;
            skyOcclusionRender = false;
            return;
        }

        var gravity = (Vector3D)Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(camera.Position);
        skyOcclusionPrepared = skyOcclusion.Prepare(camera.Position, gravity);
        skyOcclusionRender = skyOcclusionPrepared;
        skyOcclusionAge = 0;
    }

    // Wetness ramps up while unmodified stock rain/hail falls (faster in heavy rain) and dries slowly.
    private void UpdateRainWetness()
    {
        var now = Environment.TickCount64 / 1000.0;
        var delta = lastWetnessTime > 0 ? (float)Math.Clamp(now - lastWetnessTime, 0.0, 0.5) : 0f;
        lastWetnessTime = now;
        var weather = Scene.WeatherSnapshot.Current;
        var raining = weather.Kind is Scene.ProceduralWeatherKind.Rain or Scene.ProceduralWeatherKind.Hail;
        if (raining && weather.Intensity > 0.01f)
            rainWetness = Math.Min(1f, rainWetness + delta * weather.Intensity / (weather.Heavy ? 25f : 60f));
        else
            rainWetness = Math.Max(0f, rainWetness - delta / 180f);
        if (debugWetness >= 0f)
            rainWetness = debugWetness;
    }

    // Voxel terrain casts sun shadows: drawn into each cascade with the cascade's light view-projection (the voxel
    // vertex shader only reads the view-projection rows of the frame constants).
    private void RecordTerrainShadowCasters(VkCommandBuffer commands, Matrix lightViewProjection) =>
        RecordVoxelShadowCasters(commands, -1, lightViewProjection);

    private void RecordVoxelShadowCasters(VkCommandBuffer commands, int cascade, Matrix lightViewProjection)
    {
        var allocation = gpu.Transient.Allocate<FrameConstants>();
        allocation.As<FrameConstants>() = CameraState.WithViewProjection(lastFrameConstantsData, lightViewProjection);
        voxelPass.RecordShadowCascade(commands, lightViewProjection, camera.Position, allocation.Address);
    }

    private void RecordSkyOcclusion(VkCommandBuffer commands)
    {
        if (!skyOcclusionPrepared)
            return;
        if (!skyOcclusionRender)
        {
            particlePass.SkyOcclusion = skyOcclusion;
            return;
        }

        var allocation = gpu.Transient.Allocate<FrameConstants>();
        allocation.As<FrameConstants>() = CameraState.WithViewProjection(lastFrameConstantsData, skyOcclusion.MapViewProjection);
        // Grids/models (roofs, hangars) are culled for the map view before the depth pass begins.
        var models = modelPass != null &&
                     modelPass.DispatchSkyOcclusion(commands, frameLoop.FrameSlot, skyOcclusion.Camera, loddingSettings);
        skyOcclusion.Begin(commands);
        voxelPass.RecordSkyOcclusion(commands, skyOcclusion, allocation.Address);
        if (models)
            modelPass.DrawSkyOcclusion(commands, skyOcclusion.MapViewProjection, SkyOcclusionMap.Size);
        skyOcclusion.End(commands);
        particlePass.SkyOcclusion = skyOcclusion;
    }

    private void OnConfigChanged(object sender, PropertyChangedEventArgs e)
    {
        if (renderSettingsBuffer != null)
            Interlocked.Exchange(ref renderSettingsDirty, 1);
    }

    private unsafe void UploadRenderSettings()
    {
        if (renderSettingsBuffer == null)
            return;

        weatherFogScale = Math.Clamp(Config.Current.WeatherFog, 0f, 1f);
        var noReflections = Environment.GetEnvironmentVariable("VULKAN_NO_REFLECTIONS") == "1";
        var noSsr = Environment.GetEnvironmentVariable("VULKAN_NO_SSR") == "1" ||
                    !Config.Current.ScreenSpaceReflections;
        var settings = new GpuRenderSettings
        {
            Tuning0 = new Vector4(Config.Current.SunScale, Config.Current.AmbientScale,
                Config.Current.SpecularScale, Config.Current.MetalnessScale),
            Tuning1 = new Vector4(Config.Current.EmissiveScale, Config.Current.LightScale,
                noReflections ? 0f : Config.Current.ReflectionScale, Config.Current.ScreenScale),
            // Test aid: VULKAN_NO_BLOOM=1 removes bloom (brightness/haze comparisons against stock).
            Post = new Vector4(Config.Current.ExposureScale, debugNoBloom ? 0f : Config.Current.BloomScale,
                noSsr ? -1f : 0f, Config.Current.ReflectionQuality),
            // VULKAN_TONEMAPPER=0/1/2 overrides (comparisons).
            Post2 = new Vector4(int.TryParse(Environment.GetEnvironmentVariable("VULKAN_TONEMAPPER"), out var tm)
                ? tm : (int)Config.Current.Tonemapper,
                float.TryParse(Environment.GetEnvironmentVariable("VULKAN_CONTACT"), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var contact)
                    ? contact : Config.Current.ContactShadows, 0f, 0f),
        };
        tonemapKind = (int)settings.Post2.X;
        tonemapScaleWhitePoint = float.NaN; // recomputed by UpdateTonemapInputScale
        *(GpuRenderSettings*)renderSettingsBuffer.Mapped = settings;
    }

    // ACES/AgX keep the stock Hable mid-grey: the input scale that maps 0.18 to where Hable(white point) puts it.
    // Depends only on the white point, so it is computed here once per change instead of per pixel (Composite.slang
    // tonemap; the AgX bisection was 16 AgX evaluations per 4K pixel). Same math as the shader (float).
    private int tonemapKind;
    private float tonemapScaleWhitePoint = float.NaN;

    private unsafe void UpdateTonemapInputScale(float whitePoint)
    {
        if (renderSettingsBuffer == null || whitePoint == tonemapScaleWhitePoint)
            return;
        tonemapScaleWhitePoint = whitePoint;
        var scale = 0f;
        if (tonemapKind is 1 or 2)
        {
            var target = HableCurve(0.18f) / HableCurve(Math.Max(whitePoint, 0.01f));
            if (tonemapKind == 1)
            {
                var a = 2.51f - 2.43f * target;
                var b = 0.03f - 0.59f * target;
                var c = -0.14f * target;
                scale = (-b + MathF.Sqrt(Math.Max(b * b - 4f * a * c, 0f))) / (2f * Math.Max(a, 1e-4f)) / 0.18f;
            }
            else
            {
                float lo = 1e-4f, hi = 16f;
                for (var i = 0; i < 16; i++)
                {
                    var mid = MathF.Sqrt(lo * hi);
                    if (AgxGrey(mid) < target)
                        lo = mid;
                    else
                        hi = mid;
                }
                scale = MathF.Sqrt(lo * hi) / 0.18f;
            }
        }
        ((GpuRenderSettings*)renderSettingsBuffer.Mapped)->Post2.Z = scale;
    }

    private static float HableCurve(float x)
    {
        const float A = 0.15f, B = 0.50f, C = 0.10f, D = 0.20f, E = 0.02f, F = 0.30f;
        return (x * (A * x + C * B) + D * E) / (x * (A * x + B) + D * F) - E / F;
    }

    // Composite.slang agx() for a grey input, green channel.
    private static float AgxGrey(float x)
    {
        x = Math.Max(x, 1e-10f);
        var v = new Vector3(
            x * (0.842479062253094f + 0.0784335999999992f + 0.0792237451477643f),
            x * (0.0423282422610123f + 0.878468636469772f + 0.0791661274605434f),
            x * (0.0423756549057051f + 0.0784336f + 0.879142973793104f));
        static float Encode(float c)
        {
            const float minEv = -12.47393f, maxEv = 4.026069f;
            var e = (Math.Clamp(MathF.Log2(Math.Max(c, 1e-10f)), minEv, maxEv) - minEv) / (maxEv - minEv);
            e = Math.Clamp(e, 0f, 1f);
            var e2 = e * e;
            var e4 = e2 * e2;
            return 15.5f * e4 * e2 - 40.14f * e4 * e + 31.96f * e4 - 6.868f * e2 * e + 0.4298f * e2 + 0.1191f * e - 0.00232f;
        }
        var r = Encode(v.X);
        var g = Encode(v.Y);
        var b = Encode(v.Z);
        var o = -0.0528968517574562f * r + 1.15190312990417f * g - 0.0989611768448433f * b; // outset matrix, green row
        return MathF.Pow(Math.Clamp(o, 0f, 1f), 2.2f);
    }

    // Resolves the environment cubemaps and writes this frame's constants. The indirect (prefiltered)
    // skybox is the IBL source; until it is ready the direct skybox's mips are used as a fallback.
    // Skybox names resolved once per environment skybox (the per-frame path combine + FileExists allocated and hit
    // the file system every frame).
    private string environmentSkyboxSource;
    private string environmentSkyboxName;
    private string environmentIndirectName;

    private void ResolveEnvironmentNames(MyEnvironmentData environment)
    {
        if (ReferenceEquals(environment.Skybox, environmentSkyboxSource) && environmentSkyboxSource != null)
            return;
        environmentSkyboxSource = environment.Skybox;
        environmentSkyboxName = string.IsNullOrEmpty(environment.Skybox) ? null : NormalizeAssetPath(environment.Skybox);
        environmentIndirectName = null;
        if (environmentSkyboxName != null)
        {
            var indirectName = Path.Combine(MyFileSystem.ContentPath, IndirectSkyboxPath(environmentSkyboxName));
            if (MyFileSystem.FileExists(indirectName))
                environmentIndirectName = indirectName;
        }
    }

    // UpdateRenderEnvironment (sent during world load): start the environment textures in the background so the
    // first world frame does not wait for them (they were first requested by that frame).
    private void PreloadEnvironmentTextures(MyEnvironmentData environment)
    {
        if (textures == null)
            return;
        ResolveEnvironmentNames(environment);
        if (environmentSkyboxName != null)
            textures.Get(environmentSkyboxName, waitTillLoaded: false, TextureCache.TextureKind.Skybox);
        if (environmentIndirectName != null)
            textures.Get(environmentIndirectName, waitTillLoaded: false, TextureCache.TextureKind.Skybox);
        textures.Get(BrdfLutName, waitTillLoaded: false, TextureCache.TextureKind.Data);
    }

    private const string BrdfLutName = "Textures/Miscellaneous/ambient_brdf.dds";

    private ulong PrepareFrameConstants(MyEnvironmentData environment)
    {
        ResolveEnvironmentNames(environment);
        var skyboxName = environmentSkyboxName;
        var skyboxEntry = skyboxName != null
            ? textures.Get(skyboxName, waitTillLoaded: false, TextureCache.TextureKind.Skybox)
            : null;

        TextureCache.Entry iblEntry = null;
        if (skyboxName != null)
        {
            if (environmentIndirectName != null)
                iblEntry = textures.Get(environmentIndirectName, waitTillLoaded: false, TextureCache.TextureKind.Skybox);
            if (iblEntry is not { Status: TextureCache.State.Ready })
                iblEntry = skyboxEntry;
        }

        var brdf = textures.Get(BrdfLutName, waitTillLoaded: false, TextureCache.TextureKind.Data);

        var skyboxSlot = TextureCache.CubeSlotOf(skyboxEntry);
        var iblSlot = TextureCache.CubeSlotOf(iblEntry);
        var iblMips = TextureCache.MipLevelsOf(iblEntry);
        var brdfSlot = TextureCache.SlotOf(brdf);
        lastStaticIblSlot = iblSlot;
        lastStaticIblMips = iblMips;

        // The plugin's Weather fog slider scales the game's distance fog (0 = off; it hides rain and snow).
        // FogSkybox/FogAtmo are left alone: they are the planet's sky haze (they hide the stars in daylight
        // and tint the atmosphere), not fog over the scene.
        var fog = fogSettings;
        fog.FogMultiplier *= weatherFogScale;
        // TAA/upscaler: use the backend's jitter sequence when it owns one (AMD FSR), otherwise Halton(2,3).
        // The sequence covers every output pixel over time; FSR 2/3's phase count is ceil(8 x ratio^2)
        // (18 at Quality, 23 at Balanced, 32 at Performance).
        if (taaEnabled && sceneTargets.Extent.width > 0)
        {
            var activeUpscaler = EnsureUpscaler();
            if (activeUpscaler.ProvidesJitter)
            {
                var phaseCount = Math.Max(activeUpscaler.JitterPhaseCount(sceneTargets.Extent.width,
                    frameLoop.BackbufferExtent.width), 1);
                taaFrame = (taaFrame + 1) % phaseCount;
                lastUpscalerJitter = activeUpscaler.GetJitterOffset(taaFrame, phaseCount);
                if (Environment.GetEnvironmentVariable("VULKAN_FSR_NO_JITTER") == "1")
                {
                    // Diagnostic: isolate spatial FSR from its jitter reconstruction.
                    lastUpscalerJitter = Vector2.Zero;
                    camera.Jitter = Vector2.Zero;
                }
                else
                {
                    // Vulkan clip/UV space is Y-down here (the projection's M22 is negated): FSR's pixel jitter
                    // maps to +2*jy/height, not the D3D-style -2*jy/height.
                    camera.Jitter = new Vector2(2f * lastUpscalerJitter.X / sceneTargets.Extent.width,
                        2f * lastUpscalerJitter.Y / sceneTargets.Extent.height);
                }
            }
            else
            {
                var scale = Math.Min(SceneRenderScale, 1f);
                var phases = Math.Clamp((int)MathF.Ceiling(8f / (scale * scale)), 8, 32);
                taaFrame = (taaFrame + 1) % phases;
                var jx = Halton(taaFrame + 1, 2) - 0.5f;
                var jy = Halton(taaFrame + 1, 3) - 0.5f;
                camera.Jitter = new Vector2(2f * jx / sceneTargets.Extent.width,
                    2f * jy / sceneTargets.Extent.height);
            }
        }
        else
        {
            camera.Jitter = Vector2.Zero;
        }
        var constants = camera.BuildFrameConstants(environment, fog, skyboxSlot, iblSlot, brdfSlot, iblMips);
        // jitter.z: seconds (wrapped) for shader animation (hologram scanlines, Scene/Model.slang).
        constants.PixelToNdc = new Vector2(2f / sceneTargets.Extent.width, 2f / sceneTargets.Extent.height);
        constants.Jitter.Z = (float)(animationClock.Elapsed.TotalSeconds % 3600.0);
        // Nearest planet (camera-relative centre, radius) for the planet's occlusion of a set sun.
        constants.PlanetCenter = Vector4.Zero;
        // VULKAN_RT_NO_TRACE=1: build the ray-tracing data but trace nothing (cost split: variant vs rays).
        constants.Tlas = rtNoTrace ? 0 : accelerationStructures?.TlasAddress ?? 0;
        // Ray-traced shadow level (live): VULKAN_RT_SHADOWS=<0..3> overrides the setting for tests; with the data
        // forced on by VULKAN_RT=1 while the setting is Off, Medium is used.
        var rtLevel = forcedRtShadows ?? (int)Config.Current.RayTracedShadows;
        if (rtLevel == 0 && forcedRtShadows == null && accelerationStructures != null)
            rtLevel = (int)RayTracedShadowQuality.Medium;
        if (forcedRtShadows == null && rtLevel > 0)
            rtLevel = Governed(RtGovernor.Feature.Shadows, rtLevel);
        constants.RtShadowQuality = (uint)Math.Clamp(rtLevel, 0, 4); // 4: diagnostic (mask only)
        // Previous frame's ray-traced sun mask (written after its opaque pass), reprojected by the forward pass.
        constants.RtShadowMask = rtShadowMask is { ValidForNextFrame: true } &&
                                 (rtShadowMask.Slot == sceneTargets.RtShadowMaskSlot
                                     ? sceneTargets.RtShadowMaskLayout
                                     : sceneTargets.RtShadowMaskHalfLayout) == VkImageLayout.ShaderReadOnlyOptimal
            ? rtShadowMask.Slot
            : 0u;
        // Ray-traced light shadow channels (SceneLights.AssignRtChannels): read only when last frame's mask exists.
        var lightMaskValid = constants.RtShadowMask != 0 && accelerationStructures != null;
        // Bit i = light i (slot in the uploaded array): read = the light kept its slot, so last frame's mask bit is its own.
        var readBits = lightMaskValid ? sceneLights.RtReadBits : 0ul;
        constants.RtLight0 = (uint)readBits;
        constants.RtLight1 = (uint)(readBits >> 32);
        var traceBits = accelerationStructures != null ? sceneLights.RtTraceBits : 0ul;
        constants.RtLightTrace0 = (uint)traceBits;
        constants.RtLightTrace1 = (uint)(traceBits >> 32);
        constants.RtLightMask = lightMaskValid ? rtShadowMask.LightSlot : 0u;
        constants.RtGeometry = accelerationStructures?.GeometryInfoAddress ?? 0;
        constants.RtInstanceColors = accelerationStructures?.InstanceColorsAddress ?? 0;
        constants.RtVoxelMaterials = voxelPass?.MaterialBufferAddress ?? 0;
        // This frame's ray-traced reflections (written after the opaque pass, read by the composite).
        constants.RtReflections = constants.Tlas != 0 ? RtReflectionPass.SlotFor(sceneTargets, RtReflectionLevel) : 0u;
        // Previous frame's ray-traced GI (written after its opaque pass), read by this frame's forward pass.
        constants.RtGi = constants.Tlas != 0 && RtGiLevel > 0 && rtGi != null ? rtGi.SlotForNextFrame(sceneTargets) : 0u;
        constants.RtGiStrength = Math.Clamp(forcedGiStrength ?? Config.Current.GlobalIlluminationStrength, 0f, 4f);
        if (debugRt && accelerationStructures != null && ++debugRtFrames % 300 == 0)
            RenderLog.Info($"Ray tracing lights: {frameLights.Count} lights of {sceneLights.CandidateCount} in range (cut at {sceneLights.FarthestUsedDistance:F1} m), {sceneLights.ShadowCastingCandidates} " +
                           $"shadow-casting within {SceneLights.RtLightRange} m; trace {sceneLights.RtTraceBits:x16} " +
                           $"read {sceneLights.RtReadBits:x16}" +
                           sceneLights.DescribeNearest(10));
        // Camera forward (camera-relative): light clustering and the RT mask's view depth use it.
        var forwardView = camera.ViewAt0;
        constants.CameraForward = new Vector4(Vector3.Normalize(new Vector3(-forwardView.M13, -forwardView.M23,
            -forwardView.M33)), 0f);
        if (Sandbox.Game.Entities.MyGamePruningStructure.GetClosestPlanet(camera.Position) is { } planet &&
            planet.AverageRadius > 0f)
        {
            var center = planet.PositionComp.GetPosition() - camera.Position;
            if (center.Length() < planet.AverageRadius * 4.0)
                constants.PlanetCenter = new Vector4((Vector3)center, planet.AverageRadius);
        }
        // backgroundParams.yz: render resolution (hologram screen pattern).
        constants.BackgroundParams.Y = sceneTargets.Extent.width;
        constants.BackgroundParams.Z = sceneTargets.Extent.height;
        // VULKAN_SKYBOX_SCALE=<x>: test multiplier on the skybox brightness (stock comparisons).
        constants.BackgroundParams.X *= skyboxScale;
        // backgroundParams.w: VULKAN_FLAT_AMBIENT=1 uses the old constant ambient floor (Common/Lighting.slang).
        constants.BackgroundParams.W = flatAmbient ? 1f : 0f;
        if (!hasPreviousCamera)
        {
            previousViewProjection = camera.ViewProjectionAt0;
            previousCameraPosition = camera.Position;
            hasPreviousCamera = true;
        }
        var previous = Matrix.Transpose(previousViewProjection);
        constants.PrevViewProjection0 = new Vector4(previous.M11, previous.M12, previous.M13, previous.M14);
        constants.PrevViewProjection1 = new Vector4(previous.M21, previous.M22, previous.M23, previous.M24);
        constants.PrevViewProjection2 = new Vector4(previous.M31, previous.M32, previous.M33, previous.M34);
        constants.PrevViewProjection3 = new Vector4(previous.M41, previous.M42, previous.M43, previous.M44);
        constants.CameraDelta = new Vector4((Vector3)(camera.Position - previousCameraPosition), 0f);
        static float Wrap(double v) => (float)(v - Math.Floor(v / 4096.0) * 4096.0);
        constants.CameraWrapped = new Vector4(Wrap(camera.Position.X), Wrap(camera.Position.Y), Wrap(camera.Position.Z), 0f);
        if (Vector3D.DistanceSquared(camera.Position, previousCameraPosition) > 100.0 * 100.0)
            taaReset = true; // teleport / camera switch: the history shows another place
        previousViewProjection = camera.ViewProjectionAt0;
        previousCameraPosition = camera.Position;
        constants.PrevJitterX = previousJitter.X;
        constants.PrevJitterY = previousJitter.Y;
        previousJitter = camera.Jitter;
        if (rainWetness > 0f)
        {
            var gravity = (Vector3D)Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(camera.Position);
            if (gravity.LengthSquared() > 1e-8)
            {
                constants.Wetness = new Vector4(-(Vector3)Vector3D.Normalize(gravity), rainWetness);
                if (skyOcclusionPrepared)
                {
                    var vp = Matrix.Transpose(skyOcclusion.ViewProjection);
                    constants.SkyOcclusion0 = new Vector4(vp.M11, vp.M12, vp.M13, vp.M14);
                    constants.SkyOcclusion1 = new Vector4(vp.M21, vp.M22, vp.M23, vp.M24);
                    constants.SkyOcclusion2 = new Vector4(vp.M31, vp.M32, vp.M33, vp.M34);
                    constants.SkyOcclusion3 = new Vector4(vp.M41, vp.M42, vp.M43, vp.M44);
                    constants.SkyOcclusionTexture = skyOcclusion.Slot;
                    constants.SkyOcclusionBias = 1f / (2f * SkyOcclusionMap.Height);
                }
            }
        }
        // Live reflection quality blend. The probe stores a full close cube; distant receivers
        // sample progressively blurrier mips instead of switching to a separate sky-only cube.
        var blendStart = Math.Max(1f, Config.Current.ReflectionBlendStart);
        var blendEnd = Math.Max(blendStart + 1f, Config.Current.ReflectionBlendEnd);
        constants.ReflectionParams = new Vector4(blendStart, blendEnd,
            Math.Clamp(Config.Current.ReflectionFarMipBias, 0f, 4f),
            Math.Clamp(Config.Current.ReflectionMinMip, 0f, 4f));
        constants.EmissiveScale = postprocessSettings.Data.BloomEmissiveness;
        constants.Lights = frameLights.Address;
        constants.LightCount = frameLights.Count;
        lightClusters?.Configure(ref constants, camera, frameLights.Count, Config.Current.EffectsDistance);
        // y: metres -> cascade depth units (orthographic near 0.1 / far 1200, ShadowMap.cs); the bias itself is
        // receiver- and texel-dependent (Common/Lighting.slang sampleShadowCascade).
        constants.ShadowParams = new Vector4(1f, 1f / 1199.9f, 1f, 4f);
        constants.SceneColor = sceneTargets.ColorSlot;
        constants.SceneDepth = sceneTargets.DepthSlot;
        constants.SceneGBuffer = sceneTargets.GBufferSlot;
        // Bindless 2D slots below this value were written at least once. The model/culling shaders
        // use it to reject corrupted material slots before they can sample an unbound descriptor.
        constants.ScenePad = gpu.Bindless.WrittenTextureSlotCount;

        // The static skybox IBL cube for rough surfaces (low 24 bits: slot, high 8 bits: mip count); see Composite.slang.
        constants.IblPad = lastStaticIblSlot != 0 ? (lastStaticIblSlot & 0xffffffu) | (Math.Min(lastStaticIblMips, 255u) << 24) : 0u;
        if (!probeDisabled && probePass is { HasActive: true })
        {
            constants.IblCube = probePass.ActiveSlot;
            constants.IblCubePrev = probePass.PreviousSlot;
            constants.IblBlend = probePass.Blend;
            constants.IblProbe = 1;
            constants.SkyboxParams = new Vector4(constants.SkyboxParams.X, probePass.MipLevels,
                constants.SkyboxParams.Z, constants.SkyboxParams.W);
        }

        if (modelPass.ShadowsReady && modelPass.ShadowPassRecorded)
        {
            var shadow0 = Matrix.Transpose(modelPass.ShadowViewProjectionAt(0));
            var shadow1 = Matrix.Transpose(modelPass.ShadowViewProjectionAt(1));
            var shadow2 = Matrix.Transpose(modelPass.ShadowViewProjectionAt(2));
            var shadow3 = Matrix.Transpose(modelPass.ShadowViewProjectionAt(3));
            constants.ShadowMatrix0 = new Vector4(shadow0.M11, shadow0.M12, shadow0.M13, shadow0.M14);
            constants.ShadowMatrix1 = new Vector4(shadow0.M21, shadow0.M22, shadow0.M23, shadow0.M24);
            constants.ShadowMatrix2 = new Vector4(shadow0.M31, shadow0.M32, shadow0.M33, shadow0.M34);
            constants.ShadowMatrix3 = new Vector4(shadow0.M41, shadow0.M42, shadow0.M43, shadow0.M44);
            constants.ShadowMatrix1_0 = new Vector4(shadow1.M11, shadow1.M12, shadow1.M13, shadow1.M14);
            constants.ShadowMatrix1_1 = new Vector4(shadow1.M21, shadow1.M22, shadow1.M23, shadow1.M24);
            constants.ShadowMatrix1_2 = new Vector4(shadow1.M31, shadow1.M32, shadow1.M33, shadow1.M34);
            constants.ShadowMatrix1_3 = new Vector4(shadow1.M41, shadow1.M42, shadow1.M43, shadow1.M44);
            constants.ShadowMatrix2_0 = new Vector4(shadow2.M11, shadow2.M12, shadow2.M13, shadow2.M14);
            constants.ShadowMatrix2_1 = new Vector4(shadow2.M21, shadow2.M22, shadow2.M23, shadow2.M24);
            constants.ShadowMatrix2_2 = new Vector4(shadow2.M31, shadow2.M32, shadow2.M33, shadow2.M34);
            constants.ShadowMatrix2_3 = new Vector4(shadow2.M41, shadow2.M42, shadow2.M43, shadow2.M44);
            constants.ShadowMatrix3_0 = new Vector4(shadow3.M11, shadow3.M12, shadow3.M13, shadow3.M14);
            constants.ShadowMatrix3_1 = new Vector4(shadow3.M21, shadow3.M22, shadow3.M23, shadow3.M24);
            constants.ShadowMatrix3_2 = new Vector4(shadow3.M31, shadow3.M32, shadow3.M33, shadow3.M34);
            constants.ShadowMatrix3_3 = new Vector4(shadow3.M41, shadow3.M42, shadow3.M43, shadow3.M44);
            constants.ShadowMap = modelPass.ShadowSlotAt(0);
            constants.ShadowMap1 = modelPass.ShadowSlotAt(1);
            constants.ShadowMap2 = modelPass.ShadowSlotAt(2);
            constants.ShadowMap3 = modelPass.ShadowSlotAt(3);
            constants.ShadowSize = ShadowMap.Size;
            constants.ShadowEnabled = 1;
            var splits = ModelPass.ShadowSplitEnds;
            constants.ShadowSplits = new Vector4(splits[0], splits[1], splits[2], splits[3]);
            constants.ShadowCascadeParams = new Vector4(
                modelPass.ShadowExtentAt(0), modelPass.ShadowExtentAt(1), modelPass.ShadowExtentAt(2),
                modelPass.ShadowExtentAt(3));
        }

        if (terrainShadow is { Slot: not 0 } && constants.ShadowEnabled != 0)
        {
            var t = Matrix.Transpose(terrainShadow.ViewProjection(camera.Position));
            constants.TerrainShadow0 = new Vector4(t.M11, t.M12, t.M13, t.M14);
            constants.TerrainShadow1 = new Vector4(t.M21, t.M22, t.M23, t.M24);
            constants.TerrainShadow2 = new Vector4(t.M31, t.M32, t.M33, t.M34);
            constants.TerrainShadow3 = new Vector4(t.M41, t.M42, t.M43, t.M44);
            constants.TerrainShadowMap = terrainShadow.Slot;
            constants.TerrainShadowTexel = terrainShadow.TexelWorld;
            constants.TerrainShadowBias = TerrainShadowMap.DepthBias;
        }

        lastFrameConstantsData = constants;
        if (!loggedCameraUp)
        {
            loggedCameraUp = true;
            RenderLog.Info($"Frame camera up: {constants.CameraUp}");
        }
        var allocation = gpu.Transient.Allocate<FrameConstants>();
        allocation.As<FrameConstants>() = constants;

        return allocation.Address;
    }

    // Stock Extensions.ToFileTextureEnum priority: Alphamask, ColorMetal, Extensions, NormalGloss,
    // then the GUI/particle kinds. Particles and GUI-without-premultiply are plain sRGB here.
    private static TextureCache.TextureKind TextureKindOf(TextureType type)
    {
        if ((type & TextureType.AlphaMask) != 0) return TextureCache.TextureKind.Alphamask;
        if ((type & TextureType.ColorMetal) != 0) return TextureCache.TextureKind.ColorMetal;
        if ((type & TextureType.Extensions) != 0) return TextureCache.TextureKind.Extensions;
        if ((type & TextureType.NormalGloss) != 0) return TextureCache.TextureKind.NormalGloss;
        if ((type & TextureType.CubeMap) != 0) return TextureCache.TextureKind.Skybox;
        if ((type & TextureType.GUI) != 0) return TextureCache.TextureKind.Gui;
        return TextureCache.TextureKind.ColorMetal;
    }

    private static string NormalizeAssetPath(string path) =>
        path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

    // MyRender11: the prefiltered companion of BackgroundCube.dds is BackgroundCubeIndirect.dds
    private static string IndirectSkyboxPath(string skybox)
    {
        var path = NormalizeAssetPath(skybox);
        var directory = Path.GetDirectoryName(path);
        var name = Path.GetFileNameWithoutExtension(path) + "Indirect" + Path.GetExtension(path);
        return string.IsNullOrEmpty(directory) ? name : Path.Combine(directory, name);
    }

    // Targets that store linear colour (hardware sRGB encode, or the linear float HDR display image): passes write
    // linear values into them instead of encoding sRGB themselves.
    private static bool IsSrgb(VkFormat format) =>
        format is VkFormat.B8G8R8A8Srgb or VkFormat.R8G8B8A8Srgb or HdrOutputPass.DisplayFormat;

    private unsafe void RecordFrame(VkCommandBuffer commands)
    {
        cpuProfiler?.Mark("pre-frame");
        probePass?.BeginFrame();
        var api = device.Api;
        // HDR output: every pass draws into the linear display image; HdrOutputPass PQ-encodes it at the end.
        if (swapchain.IsHdr)
        {
            hdrOutputPass ??= new HdrOutputPass(gpu, swapchain.Format);
            frameLoop.Display = hdrOutputPass.Display(frameLoop.BackbufferExtent);
        }
        else
            frameLoop.Display = null;
        var outputFormat = swapchain.IsHdr ? HdrOutputPass.DisplayFormat : swapchain.Format;
        var image = frameLoop.BackbufferImage;
        var extent = frameLoop.BackbufferExtent;
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);

        // The acquired swapchain image was read by vkAcquireNextImageKHR; the layout transition
        // is a write, so it must be ordered after both the graphics and transfer stages included
        // in the acquire semaphore wait.
        frameLoop.Barrier(image, range,
            VkPipelineStageFlags2.AllCommands, VkAccessFlags2.None, VkImageLayout.Undefined,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal);

        // No world rendering yet: the GUI goes over a black screen, like the stock renderer without a scene
        var colorAttachment = new VkRenderingAttachmentInfo
        {
            imageView = frameLoop.BackbufferView,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue { color = new VkClearColorValue(0f, 0f, 0f, 1f) },
        };
        var renderingInfo = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, extent.width, extent.height),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &colorAttachment,
        };

        var finalSlot = 0u;
        cpuProfiler?.Mark("frame-setup");
        if (drawScene)
        {
            composite ??= new CompositePass(gpu, swapchain.IsHdr);
            composite.Postprocess = postprocessSettings.Data;
            ssaoPass ??= new SsaoPass(gpu);
            ssaoPass.RtLevel = RtAoLevel;
            ssaoPass.ProfileMark = gpuProfiler != null ? ProfileMark : null;
            composite.AoTexture = ssaoPass.Record(commands, frameLoop, sceneTargets, camera, lastFrameConstants)
                ? ssaoPass.Slot
                : 0u;
            ProfileMark("ssao-denoise");
            volumetricPass ??= new VolumetricPass(gpu);
            volumetricPass.Level = Math.Clamp(
                forcedVolumetric ?? Governed(RtGovernor.Feature.Volumetric, (int)Config.Current.VolumetricLighting), 0, 3);
            composite.VolumetricTexture = volumetricPass.Record(commands, sceneTargets, camera, lastFrameConstants)
                ? volumetricPass.Slot
                : 0u;
            ProfileMark("volumetric");
            // B1: resolve the scene into linear HDR, run TAA/upscaling on that, then tonemap for display.
            // Temporal upscaling: the resolve stays at the scene resolution and TAA reconstructs the output size.
            var taaThisFrame = taaEnabled && sceneTargets.VelocityLayout == VkImageLayout.ShaderReadOnlyOptimal;
            var shadowSlot = debugSpotMap && spotShadows is { HasFirst: true }
                ? spotShadows.FirstSlot
                : modelPass.ShadowSlot;
            var shadowDebug = debugShadowMap || (debugSpotMap && spotShadows is { HasFirst: true })
                ? 1u
                : (debugSsr ? 2u : (debugSsrColor ? 3u : 0u));
            var hdrSlot = composite.RecordResolve(commands, sceneTargets, sceneTargets.Extent, lastFrameConstants,
                exposurePass.Slot, shadowSlot, shadowDebug);
            ProfileMark("resolve");

            // TAA/FSR resolves the HDR scene against its history (and upscales when configured).
            if (taaThisFrame)
            {
                var activeUpscaler = EnsureUpscaler();
                var motionSlot = sceneTargets.VelocitySlot;
                var motionImage = sceneTargets.Velocity;
                if (activeUpscaler is AmdFsrUpscaler)
                {
                    // FSR reads motion vectors directly; bake the depth/camera reprojection for static geometry and
                    // sky (the scene leaves the -100 sentinel there, which only the TAA shader understands).
                    motionFill ??= new MotionFillPass(gpu);
                    motionSlot = motionFill.Record(commands, sceneTargets, sceneTargets.Extent, lastFrameConstants);
                    motionImage = motionFill.Image;
                    ProfileMark("motion-fill");
                }
                if (taaReset)
                {
                    activeUpscaler.Reset();
                    taaReset = false;
                }
                if (activeUpscaler is AmdFsrUpscaler fsr)
                {
                    fsr.JitterPixels = lastUpscalerJitter;
                    fsr.CameraNearPlane = camera.Near;
                    fsr.CameraFovVertical = camera.FovV;
                    // Upscaling: FSR's own RCAS setting (default 0.8; measured 2026-12-17: at Quality it brings FSR's
                    // in-motion sharpness to within 2.4 % of the built-in TAAU at equal stability). Native AA: the
                    // general Sharpening setting (FSR native is already as sharp as TAA).
                    fsr.Sharpness = SharpnessOverride ?? (Config.EffectiveUpscaling > 0
                        ? Math.Max(Config.Current.FsrSharpening, Config.Current.Sharpening)
                        : Config.Current.Sharpening);
                    fsr.TransparencyImage = composite.TransparencyImage;
                }
                hdrSlot = activeUpscaler.Record(commands, hdrSlot, composite.ResolveImage, sceneTargets.Extent,
                    sceneTargets, extent, lastFrameConstants, composite.ReactiveSlot, composite.ReactiveImage,
                    exposurePass.Slot, exposurePass.Image, motionSlot, motionImage);
                ProfileMark(activeUpscaler is AmdFsrUpscaler ? "fsr" : "taa");
            }

            // Tonemap/bloom/grading at output resolution; FXAA then reads the display target.
            UpdateTonemapInputScale(postprocessSettings.Data.WhitePoint);
            composite.RecordTonemap(commands, hdrSlot, extent, exposurePass.Slot, bloomPass.Slot,
                postprocessSettings.Data.WhitePoint, displayReferred: AmdFsrUpscaler.DebugViewEnabled && upscaler is AmdFsrUpscaler);
            finalSlot = composite.SourceSlot;
            ProfileMark("tonemap");

            if (fxaa == null || compositeFormat != outputFormat)
            {
                fxaa?.Dispose();
                fxaa = new FxaaPass(gpu, outputFormat);
                compositeFormat = outputFormat;
            }
        }

        if (drawScene && highlightPass.HasHighlights)
        {
            highlightPass.RecordMask(commands, extent, modelPass, actors, camera.Position, lastFrameConstants,
                postprocessSettings.Data.SepiaStrength);
            ProfileMark("highlight");
        }

        api.vkCmdBeginRendering(commands, &renderingInfo);
        if (drawScene)
        {
            // FSR reconstructs and anti-aliases the image itself (AMD recommends no second AA pass on its output).
            // The pass still runs for the stock chromatic aberration/vignette and, for TAA/TAAU, CAS sharpening.
            var antialiasing = Config.Current.Fxaa && upscaler is not AmdFsrUpscaler;
            var fxaaQuality = Math.Clamp(Config.Current.FxaaQuality, 1, 4) - 1;
            // Stock chromatic aberration / vignette (MyRender11: run when ChromaticFactor or VignetteStart != 0).
            fxaa.ChromaticFactor = Config.Current.ChromaticAberration ? postprocessSettings.Data.ChromaticFactor : 0f;
            fxaa.VignetteStart = postprocessSettings.Data.VignetteStart;
            fxaa.VignetteLength = postprocessSettings.Data.VignetteLength;
            // FSR's own RCAS is part of its pipeline; do not apply the FXAA CAS on top of it.
            var sharpening = upscaler is AmdFsrUpscaler ? 0f : SharpnessOverride ?? Config.Current.Sharpening;
            fxaa.Record(commands, finalSlot, extent, antialiasing, IsSrgb(outputFormat), fxaaQuality,
                sharpening);
            if (!debugNoTransparent)
                billboards.RecordLdr(commands, outputFormat, extent, sceneTargets, camera, lastFrameConstants,
                    IsSrgb(outputFormat));
            highlightPass.RecordBlend(commands, outputFormat, extent, IsSrgb(outputFormat));
        }

        if (screenshot.WantsSceneOnly)
        {
            // Game screenshots with IgnoreSprites (thumbnails): the scene without HUD/GUI, like stock.
            api.vkCmdEndRendering(commands);
            screenshot.Record(commands, frameLoop, outputFormat);
            colorAttachment.loadOp = VkAttachmentLoadOp.Load;
            api.vkCmdBeginRendering(commands, &renderingInfo);
        }

        gui.RecordMain(commands, outputFormat, BackBufferResolution, extent);
        api.vkCmdEndRendering(commands);
        if (screenshot.WantsWithSprites)
            screenshot.Record(commands, frameLoop, outputFormat);

        if (drawScene && lastFrameConstants != 0)
        {
            // Whole-cube updates every frame keep reflections live (moving ships, thrusters, lights)
            // without the old 2/4/8 Hz stepping. The lower default resolution and single-sample,
            // shadow-less capture keep the per-frame cost bounded.
            ProfileMark("composite+gui");
            // Probe faces use the light list with effect lights clamped (SceneLights.ProbeLights): the probe is the
            // ambient of every pixel, and a firework light at full strength washed the whole screen out.
            var probeSource = lastFrameConstantsData;
            if (!ProbeFullLights) // VULKAN_PROBE_FULL_LIGHTS=1: the old uncapped list (A/B for the wash-out fix)
            {
                probeSource.Lights = sceneLights.ProbeLights.Address;
                probeSource.LightCount = sceneLights.ProbeLights.Count;
            }
            probePass?.RecordCube(commands, frameLoop.FrameSlot, camera, loddingSettings, actors,
                probeSource, sharedData, thrusterEffects, lastStaticIblSlot, lastStaticIblMips);
            ProfileMark("probe");
        }

        if (capture != null && capture.ShouldCapture)
        {
            if (Environment.GetEnvironmentVariable("VULKAN_DEBUG_WEATHER") == "1")
            {
                // Orientation record for each capture: lets weather captures be compared against the
                // planet-down direction projected into the same view.
                var v = camera.ViewAt0;
                var forward = new Vector3(-v.M13, -v.M23, -v.M33);
                var up = new Vector3(v.M12, v.M22, v.M32);
                var gravity = Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(camera.Position);
                var down = gravity.LengthSquared() > 1e-8f ? Vector3.Normalize(gravity) : Vector3.Zero;
                RenderLog.Info($"Capture camera: forward={forward} up={up} down={down} " +
                               $"pitch={MathHelper.ToDegrees(Math.Asin(Math.Clamp(-Vector3.Dot(forward, down), -1f, 1f))):F1} deg");
                // Direction to the sun in camera space (x right, y up, z forward) for lighting checks.
                var right = new Vector3(v.M11, v.M21, v.M31);
                var toSun = -Vector3.Normalize((Vector3)environment.EnvironmentLight.SunLightDirection);
                RenderLog.Info($"Capture sun elevation: {MathHelper.ToDegrees(Math.Asin(Math.Clamp(-Vector3.Dot(toSun, down), -1f, 1f))):F1} deg " +
                               $"(sun color raw {environment.EnvironmentLight.SunColorRaw}, diffuse {environment.EnvironmentLight.SunDiffuseFactor})");
                RenderLog.Info($"Capture sun: toSun camera-space right={Vector3.Dot(toSun, right):F2} " +
                               $"up={Vector3.Dot(toSun, up):F2} forward={Vector3.Dot(toSun, forward):F2}");
            }
            if (Environment.GetEnvironmentVariable("VULKAN_DEBUG_INSTANCES") == "1")
            {
                LogNearbyGenericInstances(150f);
                modelPass?.LogCachedGenericNear(actors, camera.Position, 150f);
            }
            capture.Record(commands, frameLoop, outputFormat);
        }

        if (swapchain.IsHdr)
        {
            hdrOutputPass.Record(commands, frameLoop, extent);
            image = frameLoop.SwapchainImage;
        }
        frameLoop.Barrier(image, range,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.None, VkAccessFlags2.None, VkImageLayout.PresentSrcKHR);
    }

    public void Present()
    {
        frameLoop?.Present();
        capture?.Complete();
        screenshot?.Complete(path => textures.Unload(NormalizeAssetPath(path)));
        device?.Pipelines?.SaveIfGrown();
    }

    #endregion

    #region Messages

    public void EnqueueMessage(MyRenderMessageBase message, bool limitMaxQueueSize)
    {
        if (System.Threading.Thread.CurrentThread == MyRenderProxy.RenderSystemThread)
            sharedData.MessagesForNextFrame.Enqueue(message);
        else
            sharedData.CurrentUpdateFrame.Enqueue(message);
    }

    public void EnqueueOutputMessage(MyRenderMessageBase message)
    {
        sharedData.RenderOutputMessageQueue.Enqueue(message);
    }

    private void ProcessMessage(MyRenderMessageBase message)
    {
        if (gui != null && gui.ProcessMessage(message))
            return;

        switch (message.MessageType)
        {
            // The game preloads block/mod assets during the loading screen. Starting the background
            // decode/parse here lets the GPU-side creation happen before the world becomes interactive.
            case MyRenderMessageEnum.PreloadTextures:
            {
                var m = (MyRenderMessagePreloadTextures)message;
                var kind = TextureKindOf(m.TextureType);
                foreach (var file in m.Files)
                    textures.Get(NormalizeAssetPath(file), waitTillLoaded: false, kind);
                break;
            }

            case MyRenderMessageEnum.PreloadModels:
            {
                var m = (MyRenderMessagePreloadModels)message;
                foreach (var model in m.Models)
                    models?.StartLoading(model);
                break;
            }

            case MyRenderMessageEnum.PreloadModel:
                models?.StartLoading(((MyRenderMessagePreloadModel)message).Name);
                break;

            case MyRenderMessageEnum.PreloadMaterials:
                models?.StartLoading(((MyRenderMessagePreloadMaterials)message).Name);
                break;

            case MyRenderMessageEnum.CreateRenderLight:
                sceneLights.Create(((MyRenderMessageCreateRenderLight)message).ID);
                break;

            case MyRenderMessageEnum.CreateRenderVoxelMaterials:
            {
                var m = (MyRenderMessageCreateRenderVoxelMaterials)message;
                voxelPass?.SetMaterials(m.Materials);
                m.Materials = null;
                break;
            }

            case MyRenderMessageEnum.UpdateRenderVoxelMaterials:
            {
                var m = (MyRenderMessageUpdateRenderVoxelMaterials)message;
                voxelPass?.SetMaterials(m.Materials);
                m.Materials = null;
                break;
            }

            case MyRenderMessageEnum.PreloadVoxelMaterials:
                // Materials are uploaded when Create/UpdateRenderVoxelMaterials arrives.
                break;

            case MyRenderMessageEnum.VoxelCreate:
                voxelPass?.Create((MyRenderMessageVoxelCreate)message);
                break;

            case MyRenderMessageEnum.InvalidateClipmapRange:
            {
                var m = (MyRenderMessageInvalidateClipmapRange)message;
                voxelPass?.InvalidateRange(m.ClipmapId, m.MinCellLod0, m.MaxCellLod0);
                break;
            }

            case MyRenderMessageEnum.ClipmapsReady:
                break;

            case MyRenderMessageEnum.UpdatePostprocessSettings:
            {
                postprocessSettings = ((MyRenderMessageUpdatePostprocessSettings)message).Settings;
                break;
            }

            case MyRenderMessageEnum.UpdateRenderLight:
                sceneLights.Update(((MyRenderMessageUpdateRenderLight)message).Data);
                break;

            case MyRenderMessageEnum.UpdateRenderComponent:
                thrusterEffects.Process((MyRenderMessageUpdateComponent)message);
                break;

            case MyRenderMessageEnum.AddRuntimeModel:
                models?.AddRuntime((MyRenderMessageAddRuntimeModel)message);
                break;

            case MyRenderMessageEnum.UnloadTextures:
                foreach (var file in ((MyRenderMessageUnloadTextures)message).Files)
                    textures.Unload(NormalizeAssetPath(file));
                break;

            case MyRenderMessageEnum.DeprioritizeTextures:
                // No streaming priority: all textures use one unified cache; nothing to do.
                break;

            case MyRenderMessageEnum.CreateGeneratedTexture:
            {
                var m = (MyRenderMessageCreateGeneratedTexture)message;
                textures.CreateGenerated(m.TextureName, m.Width, m.Height, m.Type, m.GenerateMipMaps, m.Data, m.ImmediatelyReady);
                break;
            }

            case MyRenderMessageEnum.ResetGeneratedTexture:
            {
                var m = (MyRenderMessageResetGeneratedTexture)message;
                textures.ResetGenerated(m.TextureName, m.Data);
                break;
            }

            case MyRenderMessageEnum.DestroyGeneratedTexture:
                textures.DestroyGenerated(((MyRenderMessageDestroyGeneratedTexture)message).TextureName);
                break;

            case MyRenderMessageEnum.DrawCommands:
                foreach (var inner in ((MyRenderMessageDrawCommands)message).Messages)
                    ProcessMessage(inner);
                break;

            case MyRenderMessageEnum.VideoAdaptersRequest:
                MyRenderProxy.SendVideoAdapters(adapters);
                break;

            case MyRenderMessageEnum.SwitchDeviceSettings:
                MyRenderProxy.RenderThread.SwitchSettings(((MyRenderMessageSwitchDeviceSettings)message).Settings);
                break;

            case MyRenderMessageEnum.SwitchRenderSettings:
                renderSettings = ((MyRenderMessageSwitchRenderSettings)message).Settings;
                break;

            case MyRenderMessageEnum.UpdateNewLoddingSettings:
                loddingSettings = ((MyRenderMessageUpdateNewLoddingSettings)message).Settings;
                break;

            case MyRenderMessageEnum.UpdateDebugOverrides:
                debugOverrides = ((MyRenderMessageUpdateDebugOverrides)message).Overrides;
                break;

            case MyRenderMessageEnum.DrawScene:
                drawScene = true;
                break;

            case MyRenderMessageEnum.SetCameraViewMatrix:
            {
                var m = (MyRenderMessageSetCameraViewMatrix)message;
                camera.Set(m, BackBufferResolution);
                break;
            }

            case MyRenderMessageEnum.UpdateRenderEnvironment:
                environment = ((MyRenderMessageUpdateRenderEnvironment)message).Data;
                hasEnvironment = true;
                PreloadEnvironmentTextures(environment);
                break;

            case MyRenderMessageEnum.UpdateFogSettings:
                fogSettings = ((MyRenderMessageUpdateFogSettings)message).Settings;
                // VULKAN_DEBUG_FOG=1: log every fog update the game sends (compare with the stock renderer's fog zeroing
                // when the debug override is off).
                if (Environment.GetEnvironmentVariable("VULKAN_DEBUG_FOG") == "1")
                    RenderLog.Info($"Fog update: density {fogSettings.FogDensity:0.####} multiplier {fogSettings.FogMultiplier:0.###} " +
                                   $"skybox {fogSettings.FogSkybox:0.###} atmo {fogSettings.FogAtmo:0.###} color {fogSettings.FogColor}");
                break;

            case MyRenderMessageEnum.UpdatePlanetSettings:
                // MyRender11: Environment.Planet. AtmosphereIntensityMultiplier (17 in the shipped
                // Environment.sbc) scales every atmosphere's in-scattering.
                planetSettings = ((MyRenderMessageUpdatePlanetSettings)message).Settings;
                if (cloudPass != null)
                    cloudPass.IntensityMultiplier = planetSettings.CloudsIntensityMultiplier;
                if (atmospherePass != null)
                {
                    atmospherePass.IntensityMultiplier = planetSettings.AtmosphereIntensityMultiplier;
                    if (planetSettings.AtmosphereIntensityAmbientMultiplier > 0f)
                        atmospherePass.AmbientIntensityMultiplier = planetSettings.AtmosphereIntensityAmbientMultiplier;
                    atmospherePass.ProbeDesaturation = planetSettings.AtmosphereDesaturationFactorForward;
                }
                break;

            case MyRenderMessageEnum.UpdateCloudLayerFogFlag:
                cloudLayerFog = ((MyRenderMessageUpdateCloudLayerFogFlag)message).ShouldDrawFog;
                break;

            case MyRenderMessageEnum.CreateRenderEntity:
            {
                var m = (MyRenderMessageCreateRenderEntity)message;
                actors.Create(m);
                models?.StartLoading(m.Model);
                break;
            }

            case MyRenderMessageEnum.CreateRenderVoxelDebris:
            {
                var m = (MyRenderMessageCreateRenderVoxelDebris)message;
                if (loggedVoxelDebris++ < 3)
                    RenderLog.Info($"Voxel debris {m.ID}: {m.Model}, voxel material {m.VoxelMaterialIndex} at {m.WorldMatrix.Translation}");
                actors.CreateVoxelDebris(m);
                models?.StartLoading(m.Model);
                break;
            }

            case MyRenderMessageEnum.CreateRenderCharacter:
            {
                var m = (MyRenderMessageCreateRenderCharacter)message;
                actors.CreateCharacter(m);
                models?.StartLoading(m.Model);
                break;
            }

            case MyRenderMessageEnum.SetVisibilityUpdates:
            {
                var m = (MyRenderMessageSetVisibilityUpdates)message;
                actors.SetVisibilityUpdates(m.ID, m.State);
                break;
            }

            case MyRenderMessageEnum.SetCharacterSkeleton:
                actors.SetCharacterSkeleton((MyRenderMessageSetCharacterSkeleton)message);
                break;

            case MyRenderMessageEnum.SetCharacterTransforms:
            {
                var m = (MyRenderMessageSetCharacterTransforms)message;
                actors.SetCharacterTransforms(m);
                break;
            }

            case MyRenderMessageEnum.CreateStaticGroup:
            {
                var m = (MyRenderMessageCreateStaticGroup)message;
                actors.CreateStaticGroup(m);
                models?.StartLoading(m.Model);
                break;
            }

            case MyRenderMessageEnum.CreateManualCullObject:
                actors.CreateManualCullObject((MyRenderMessageCreateManualCullObject)message);
                break;

            case MyRenderMessageEnum.SetParentCullObject:
            {
                var m = (MyRenderMessageSetParentCullObject)message;
                sceneLights.SetParent(m.ID, m.CullObjectID);
                actors.SetParentCullObject(m);
                break;
            }

            case MyRenderMessageEnum.UpdateRenderObject:
            {
                var update = (MyRenderMessageUpdateRenderObject)message;
                actors.Update(update);
                voxelPass?.UpdateObject(update);
                break;
            }

            case MyRenderMessageEnum.UpdateRenderObjectVisibility:
            {
                var m = (MyRenderMessageUpdateRenderObjectVisibility)message;
                actors.SetVisible(m.ID, m.Visible, m.NearFlag);
                voxelPass?.SetVisible(m.ID, m.Visible);
                break;
            }

            case MyRenderMessageEnum.DebugDrawSphere:
                debugDraw?.Add((MyRenderMessageDebugDrawSphere)message);
                break;

            case MyRenderMessageEnum.CreateRenderEntityAtmosphere:
                atmospherePass?.Create((MyRenderMessageCreateRenderEntityAtmosphere)message);
                break;

            case MyRenderMessageEnum.UpdateAtmosphereSettings:
                atmospherePass?.UpdateSettings((MyRenderMessageUpdateAtmosphereSettings)message);
                break;

            case MyRenderMessageEnum.EnableAtmosphere:
                if (atmospherePass != null)
                    atmospherePass.Enabled = ((MyRenderMessageEnableAtmosphere)message).Enabled;
                break;

            case MyRenderMessageEnum.CreateRenderEntityClouds:
                cloudPass?.Create((MyRenderMessageCreateRenderEntityClouds)message);
                break;

            case MyRenderMessageEnum.CreateParticleEffect:
                particlePass?.Create((MyRenderMessageCreateParticleEffect)message);
                break;

            case MyRenderMessageEnum.UpdateParticleEffect:
                particlePass?.Update((MyRenderMessageUpdateParticleEffect)message);
                break;

            case MyRenderMessageEnum.ParticleEffectRemoved:
                particlePass?.Remove((MyRenderMessageParticleEffectRemoved)message);
                break;

            case MyRenderMessageEnum.AddToParticleTextureArray:
                particlePass?.AddTextures(((MyRenderMessageAddToParticleTextureArray)message).Files);
                break;

            case MyRenderMessageEnum.UpdateRenderEntity:
            {
                var m = (MyRenderMessageUpdateRenderEntity)message;
                actors.UpdateEntity(m);
                // Dithering is used by the game while voxel LOD cells fade in/out. The basic pass
                // doesn't alpha-test, but acknowledging the message keeps the state coherent.
                break;
            }

            case MyRenderMessageEnum.UpdateModelProperties:
                actors.SetModelProperties((MyRenderMessageUpdateModelProperties)message);
                break;

            case MyRenderMessageEnum.ChangeMaterialTexture:
            {
                actors.ChangeMaterialTexture((MyRenderMessageChangeMaterialTexture)message);
                break;
            }

            case MyRenderMessageEnum.UpdateColorEmissivity:
                actors.SetColorEmissivity((MyRenderMessageUpdateColorEmissivity)message);
                break;

            case MyRenderMessageEnum.ChangeModel:
            {
                var m = (MyRenderMessageChangeModel)message;
                if (reportedModelChanges++ < 30)
                    RenderLog.Info($"ChangeModel: actor {m.ID} -> {m.Model}");
                actors.ChangeModel(m);
                models?.StartLoading(m.Model);
                break;
            }

            case MyRenderMessageEnum.CreateRenderInstanceBuffer:
                instanceBuffers.Create((MyRenderMessageCreateRenderInstanceBuffer)message);
                break;

            case MyRenderMessageEnum.UpdateRenderCubeInstanceBuffer:
                instanceBuffers.UpdateCube((MyRenderMessageUpdateRenderCubeInstanceBuffer)message);
                break;

            case MyRenderMessageEnum.UpdateRenderInstanceBufferRange:
                instanceBuffers.UpdateGeneric((MyRenderMessageUpdateRenderInstanceBufferRange)message);
                break;

            case MyRenderMessageEnum.SetInstanceBuffer:
                actors.SetInstanceBuffer((MyRenderMessageSetInstanceBuffer)message);
                break;

            case MyRenderMessageEnum.CollectGarbage:
            {
                var gcWatch = Stopwatch.StartNew();
                MyVRage.Platform.System.CollectGC();
                if (gcWatch.Elapsed.TotalMilliseconds > 2)
                    RenderLog.Warning($"CollectGarbage took {gcWatch.Elapsed.TotalMilliseconds:0.0} ms");
                break;
            }

            // The game tracks the IDs of render objects; release them like the stock renderer does
            case MyRenderMessageEnum.RemoveRenderObject:
            {
                var removal = (MyRenderMessageRemoveRenderObject)message;
                var id = removal.ID;
                actors.Remove(id);
                highlightPass?.Remove(id);
                decalPass?.RemoveParent(id);
                voxelPass?.Remove(id);
                atmospherePass?.Remove(id);
                cloudPass?.Remove(id);
                instanceBuffers.Remove(id);
                sceneLights.Remove(id);
                thrusterEffects.Remove(id);
                var type = MyRenderProxy.GetObjectType(id);
                // Stock: ParticleEffectsManager.Remove(id, forceInstant: !FadeOut, output: false).
                if (type == MyRenderProxy.ObjectType.ParticleEffect)
                    particlePass?.RemoveEffect(id, !removal.FadeOut);
                if (type != MyRenderProxy.ObjectType.Invalid)
                    MyRenderProxy.RemoveMessageId(id, type);
                break;
            }

            case MyRenderMessageEnum.UnloadTexture:
                textures.Unload(NormalizeAssetPath(((MyRenderMessageUnloadTexture)message).Texture ?? ""));
                break;

            case MyRenderMessageEnum.PauseTimer:
                if (particlePass != null)
                    particlePass.Paused = ((MyRenderMessagePauseTimer)message).pause;
                break;

            // Stock OnSessionEnd/OnSessionStart: session state of the effect systems is dropped (objects are
            // removed individually by RemoveRenderObject).
            case MyRenderMessageEnum.UnloadData:
                particlePass?.Reset();
                decalPass?.Clear();
                highlightPass?.Clear();
                break;

            case MyRenderMessageEnum.UpdateGameplayFrame:
                decalPass?.SetGameplayFrame(((MyRenderMessageUpdateGameplayFrame)message).GameplayFrame);
                break;

            case MyRenderMessageEnum.RegisterDecalsMaterials:
                decalPass?.RegisterMaterials(((MyRenderMessageRegisterScreenDecalsMaterials)message).MaterialDescriptions);
                break;

            case MyRenderMessageEnum.SetDecalGlobals:
                decalPass?.SetGlobals(((MyRenderMessageSetDecalGlobals)message).Globals);
                break;

            case MyRenderMessageEnum.CreateScreenDecal:
                decalPass?.Create((MyRenderMessageCreateScreenDecal)message, actors, camera.Position);
                break;

            case MyRenderMessageEnum.UpdateScreenDecal:
                decalPass?.Update(((MyRenderMessageUpdateScreenDecal)message).Decals, actors);
                break;

            case MyRenderMessageEnum.RemoveDecal:
            {
                var remove = (MyRenderMessageRemoveDecal)message;
                decalPass?.Remove(remove.ID, remove.Immediately);
                break;
            }

            case MyRenderMessageEnum.ClearDecals:
                decalPass?.Clear();
                break;

            case MyRenderMessageEnum.UpdateModelHighlight:
                highlightPass?.Update((MyRenderMessageUpdateModelHighlight)message, actors);
                break;

            case MyRenderMessageEnum.TakeScreenshot:
                screenshot?.Take((MyRenderMessageTakeScreenshot)message);
                break;

            case MyRenderMessageEnum.CloseVideo:
                MyRenderProxy.RemoveMessageId(((MyRenderMessageCloseVideo)message).ID, MyRenderProxy.ObjectType.Video);
                break;

            // Everything else is not implemented yet. Ignoring is safe: the message is
            // disposed by MessageQueueProcessor once its frame is done.
        }
    }

    #endregion

    #region IMyRender members

    public bool IsSupported => true;
    public bool MessageProcessingSupported => true;

    public string RootDirectory { get; set; }
    public string RootDirectoryEffects { get; set; }
    public string RootDirectoryDebug { get; set; }

    public MySharedData SharedData => sharedData;
    public MyMessageQueue OutputQueue => sharedData.RenderOutputMessageQueue;
    public MyLog Log => MyLog.Default;
    public FrameProcessStatusEnum FrameProcessStatus => messages.Status;
    public uint GlobalMessageCounter { get; set; } = 1;

    private MyTimeSpan currentDrawTime;

    public MyTimeSpan CurrentDrawTime
    {
        get => currentDrawTime;
        set => currentDrawTime = value;
    }

    public Vector2I BackBufferResolution => new(settings.BackBufferWidth, settings.BackBufferHeight);
    public MyViewport MainViewport => new(settings.BackBufferWidth, settings.BackBufferHeight);

    public MyRenderProfiler GetRenderProfiler() => profiler;
    public MyTimeSpan GetDrawCpuNOPGap() => MyTimeSpan.Zero;
    public void UpdateDRSScale() { }
    public void UpdateScreenDeviceState() { }
    public void Ansel_DrawScene() { }
    public void SetTimings(MyTimeSpan cpuDraw, MyTimeSpan cpuWait) { }
    public float GetDRSDebugData() => 1f;
    public string GetLastExecutedAnnotation() => "";
    public string GetStatistics() => "";

    // Shader cache generation belongs to the D3D11 shader compiler; our shaders are precompiled SPIR-V
    public void GenerateShaderCache(bool clean, bool fastBuild, OnShaderCacheProgressDelegate onShaderCacheProgress) { }

    // Video playback is not implemented yet (Phase 7). Reporting no video lets the game skip it.
    public bool IsVideoValid(uint id) => false;
    public VideoState GetVideoState(uint id) => VideoState.Stopped;

    public Vector2 GetTextureSize(string name) => textures?.GetSize(name) ?? Vector2.Zero;
    public bool IsTextureLoaded(string name) => textures?.IsLoaded(name) ?? false;

    #endregion
}
