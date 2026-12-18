using ClientPlugin.Render;
using ClientPlugin.Settings;
using ClientPlugin.Settings.Elements;
using ClientPlugin.Settings.Tools;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using VRage.Input;


namespace ClientPlugin;

public enum RendererKind
{
    Vulkan,
    DirectX11
}

public enum FrameLimitKind
{
    Unlimited,
    Fps30,
    Fps60,
    Fps120,
    Fps240
}

public enum UpscalerKind
{
    BuiltInTaau,
    AmdFsr,
}

public enum TonemapperKind
{
    Stock,
    Aces,
    AgX,
}

public enum RayTracedShadowQuality
{
    Off,
    Low,
    Medium,
    High,
}

public enum LightEmitterKind
{
    // The game's light position: the block's Offset in front of the fixture (stock look; shadows start in mid-air).
    GameOffset,
    // The glowing part of the light block's model is the emitter (position and shape); colour, intensity, range and
    // falloff stay the game's.
    Fixture,
}

public enum WeatherRenderingKind
{
    // Unmodified stock rain/snow/hail is drawn by the plugin's own shader weather; everything else
    // (modded or altered effects, sandstorms, spores, ...) uses the stock particle data.
    Shader,
    StockParticles
}

public class Config : INotifyPropertyChanged
{
    #region Options

    private RendererKind renderer = RendererKind.Vulkan;
    private bool validation = false;
    private bool diagnostics = true;
    private bool adaptiveRayTracing = true;
    private FrameLimitKind frameLimit = FrameLimitKind.Unlimited;
    private bool vsync = true;
    private float exposureScale = 1f;
    private float sunScale = 1f;
    private float ambientScale = 1f;
    private float specularScale = 1f;
    private float reflectionScale = 1f;
    private float metalnessScale = 1f;
    private float emissiveScale = 1f;
    private float screenScale = 4f;
    private float lightScale = 1f;
    private float suitLightScale = 1f;
    private LightEmitterKind lightEmitters = LightEmitterKind.GameOffset;
    private float bloomScale = 1f;
    private float weatherFog = 0f;
    private WeatherRenderingKind weatherRendering = WeatherRenderingKind.Shader;
    private float weatherDensity = 1f;
    private float particleWeatherDensity = 1f;
    private float particleWeatherRange = 1f;
    private float effectsDistance = 150f;
    private float shadowDistance = 250f;
    private float renderScale = 1f;
    private bool fxaa = true;
    private bool taa = true;
    private int upscaling;
    private UpscalerKind upscalerChoice;
    private float sharpening;
    private float fsrSharpening = 0.8f;
    private static readonly float? ModelDetailOverride =
        float.TryParse(System.Environment.GetEnvironmentVariable("VULKAN_MODEL_DETAIL"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var modelDetailOverride) ? modelDetailOverride : null;
    private int spotShadows = 4;
    private float contactShadows = 1f;
    private bool enhancedFoliage = true;
    private int fxaaQuality = 2;
    private float modelDetail = 1f;
    private int reflectionQuality = 2;
    private int reflectionProbeQuality = 1;
    private bool screenSpaceReflections = false;
    private float reflectionBlendStart = 40f;
    private float reflectionBlendEnd = 250f;
    private float reflectionFarMipBias = 2f;
    private float reflectionMinMip = 2f;
    private float reflectionProbeBlendSeconds = 0.25f;
    private bool shadows = false;
    private RayTracedShadowQuality rayTracedShadows = RayTracedShadowQuality.Medium;
    private RayTracedShadowQuality rayTracedReflections = RayTracedShadowQuality.Low;
    private RayTracedShadowQuality rayTracedGlobalIllumination = RayTracedShadowQuality.Off;
    private float globalIlluminationStrength = 1f;
    private RayTracedShadowQuality rayTracedAmbientOcclusion = RayTracedShadowQuality.Low;
    private RayTracedShadowQuality volumetricLighting = RayTracedShadowQuality.Off; // opt-in: its haze/shafts are beyond stock (it veiled geometry at 60-100 m)
    private float volumetricStrength = 1f;
    private bool hdrOutput;
    private TonemapperKind tonemapper = TonemapperKind.Stock;
    private bool chromaticAberration = true;
    private float hdrPaperWhite = 203f;
    private float hdrPeak = 1000f;
    private int msaaLevel = 2;
    private Binding adminMenuKey = new(MyKeys.F11, alt: true);
    private Binding spawnMenuKey = new(MyKeys.F11, ctrl: true, alt: true);

    #endregion

    #region User interface

    public readonly string Title = "Vulkan Renderer";

    [Separator("Status", tab: "General")]

    [Info("Active renderer", "The renderer running now. Changing the renderer below takes effect after a restart.")]
    public string ActiveRenderer => RendererStatus.ActiveRenderer;

    [Info("GPU")]
    public string Gpu => RendererStatus.Gpu;

    [Info("Features", "Hardware features available for the modern effects (ray traced lighting needs ray tracing support)")]
    public string Features => RendererStatus.Features;

    [Separator("Renderer (restart required)")]

    [Dropdown(description: "Renderer used on the next start. Falls back to DirectX 11 automatically if Vulkan cannot start.")]
    public RendererKind Renderer
    {
        get => renderer;
        set => SetField(ref renderer, value);
    }

    [Dropdown(description: "Caps the frame rate. Unlimited does not add a cap; the plugin's own VSync option can still limit it to the monitor refresh rate.")]
    public FrameLimitKind FrameLimit
    {
        get => frameLimit;
        set => SetField(ref frameLimit, value);
    }

    [Checkbox(label: "VSync (restart required)", description: "Plugin-owned vertical sync, independent of the game's video settings. Restart required.")]
    public bool VSync
    {
        get => vsync;
        set => SetField(ref vsync, value);
    }

    [Checkbox(label: "HDR output (restart required)", description: "HDR10 (BT.2020, PQ) output when the display/compositor offers it; otherwise SDR as before. Highlights (sun, lamps, emissives, explosions) go above paper white up to the peak brightness below. Restart required.")]
    public bool HdrOutput
    {
        get => hdrOutput;
        set => SetField(ref hdrOutput, value);
    }

    [Slider(80f, 400f, 1f, label: "HDR paper white (nits)", description: "Brightness of SDR white (UI, white surfaces) in HDR output. 203 nits is the ITU-R BT.2408 reference.")]
    public float HdrPaperWhite
    {
        get => hdrPaperWhite;
        set => SetField(ref hdrPaperWhite, value);
    }

    [Slider(400f, 4000f, 10f, label: "HDR peak brightness (nits)", description: "The brightest highlight the HDR output produces; set it to your display's peak brightness.")]
    public float HdrPeak
    {
        get => hdrPeak;
        set => SetField(ref hdrPeak, value);
    }

    [Checkbox(description: "Enables the Vulkan validation layers if installed. Slow, for diagnosing renderer problems only.")]
    public bool Validation
    {
        get => validation;
        set => SetField(ref validation, value);
    }

    [Separator("Diagnostics")]

    [Checkbox(label: "Diagnostics overlay", description: "Shows the Vulkan renderer's own frame statistics: GPU triangle/object/cull counts, frame time, FPS and graphs over time.")]
    public bool Diagnostics
    {
        get => diagnostics;
        set => SetField(ref diagnostics, value);
    }

    [Separator("Shadows", tab: "Quality")]

    [Checkbox(label: "Sun shadows (restart required)", description: "Cascaded sun shadows with soft filtering, alpha-tested casters and a long-range terrain shadow. On ray-tracing GPUs the Ray-traced shadows setting below replaces them near the camera. Restart required.")]
    public bool Shadows
    {
        get => shadows;
        set => SetField(ref shadows, value);
    }

    [Checkbox(label: "Adaptive ray tracing", description: "Keeps the frame rate playable: when the GPU frame time stays above the target (60 fps, 30 fps with the 30 fps limit) the most expensive ray-traced or volumetric effect is lowered one level at a time, and raised again after a long stretch with headroom. The levels below are the maximum. Ray cost depends on the scene (a large ship with ~100k blocks can cost several times more than open ground). Changes are written to the log and shown on the diagnostics overlay.")]
    public bool AdaptiveRayTracing
    {
        get => adaptiveRayTracing;
        set => SetField(ref adaptiveRayTracing, value);
    }

    [Dropdown(label: "Ray-traced shadows", description: "Hardware ray-traced sun shadows for grids, blocks and models (needs a GPU with Vulkan ray tracing, e.g. RX 6000+/RTX 2000+); terrain keeps the cascades. Low: only beyond the shadow distance (distant ships and stations get shadows). Medium: pixel-exact everywhere, hard edges. High: also soft sun-disc penumbrae (best with TAA). Switching between Off and the other levels needs a restart (builds ray-tracing data for every model: several hundred MB of video memory in large worlds); between Low/Medium/High it is live.")]
    public RayTracedShadowQuality RayTracedShadows
    {
        get => rayTracedShadows;
        set => SetField(ref rayTracedShadows, value);
    }

    [Dropdown(label: "Ray-traced reflections", description: "Hardware ray-traced reflections on glossy surfaces (metal, polished blocks, glass-like paint) instead of the blurry environment probe: exact, also of off-screen objects (needs Vulkan ray tracing). Low: half resolution, mirror-like surfaces only. Medium: half resolution. High: full resolution, also shadows in the reflections. Rough surfaces keep the probe. Off and on need a restart only if ray-traced shadows are Off.")]
    public RayTracedShadowQuality RayTracedReflections
    {
        get => rayTracedReflections;
        set => SetField(ref rayTracedReflections, value);
    }

    [Dropdown(label: "Ray-traced global illumination", description: "Hardware ray-traced light bounce (needs Vulkan ray tracing): sunlit walls and the ground tint nearby surfaces, emissive panels, screens and lamp blocks light their surroundings, and ambient that real geometry blocks is removed. It corrects the environment probe's ambient light instead of adding a second one. Low: 1 ray per 4x4 pixels (about 2 ms at 4K, soft edges), Medium: 1 ray per 2x2 pixels (clean edges), High: 2 rays per 2x2 pixels (about 7 ms at 4K or more); accumulated over frames. Off by default (new). Off and on need a restart only if the other ray-traced features are Off.")]
    public RayTracedShadowQuality RayTracedGlobalIllumination
    {
        get => rayTracedGlobalIllumination;
        set => SetField(ref rayTracedGlobalIllumination, value);
    }

    [Slider(0f, 2f, 0.05f, label: "Global illumination strength", description: "Multiplier on the ray-traced global illumination correction (1 = physically estimated, 0 = none).")]
    public float GlobalIlluminationStrength
    {
        get => globalIlluminationStrength;
        set => SetField(ref globalIlluminationStrength, value < 0f ? 0f : value > 4f ? 4f : value);
    }

    [Dropdown(label: "Ray-traced ambient occlusion", description: "Hardware ray-traced ambient occlusion instead of the screen-space AO: contact darkening in corners, under overhangs and between blocks, also from geometry off screen or hidden behind other surfaces (needs Vulkan ray tracing). Low/Medium/High: 1/2/4 rays per pixel at half resolution. Off: screen-space AO.")]
    public RayTracedShadowQuality RayTracedAmbientOcclusion
    {
        get => rayTracedAmbientOcclusion;
        set => SetField(ref rayTracedAmbientOcclusion, value);
    }

    [Dropdown(label: "Volumetric lighting", description: "Beyond-vanilla effect, off by default: sun light scattered by the air and weather fog, shadowed like surfaces: light shafts through trees, between hulls and under overhangs, stronger in fog and towards the sun (it also adds a light haze over distant geometry, which vanilla does not have). Only inside a planet's atmosphere. Low/Medium/High: 12/24/48 samples per ray at half resolution.")]
    public RayTracedShadowQuality VolumetricLighting
    {
        get => volumetricLighting;
        set => SetField(ref volumetricLighting, value);
    }

    [Slider(0f, 4f, 0.05f, label: "Volumetric strength", description: "Multiplier on the volumetric light scattering. 1.0: physically based clear-air haze plus half of the weather fog density.")]
    public float VolumetricStrength
    {
        get => volumetricStrength;
        set => SetField(ref volumetricStrength, value);
    }

    [Slider(50f, 1000f, 10f, label: "Shadow distance", description: "Sun shadows keep their full cascade quality out to this distance and stop beyond it. Higher values cover more of the scene at a higher shadow-map cost. 250 m is the default.")]
    public float ShadowDistance
    {
        get => shadowDistance;
        set => SetField(ref shadowDistance, value);
    }

    [Slider(0f, 8f, 1f, SliderAttribute.SliderType.Integer, label: "Spotlight shadows",
        description: "How many of the nearest shadow-casting spotlights (reflectors, spotlights, vehicle and helmet lamps) get a shadow map, rendered every frame. Vanilla High uses 4. 0 turns spotlight shadows off. Each map costs a depth pass of the geometry in the light's cone.")]
    public int SpotShadows
    {
        get => spotShadows;
        set => SetField(ref spotShadows, value < 0 ? 0 : value > 8 ? 8 : value);
    }

    [Slider(0f, 1f, 0.05f, label: "Contact shadows",
        description: "Screen-space shadows from fine detail near the surface (junctions, small parts, blades against walls) that the sun shadow maps lose. 0 turns them off. Cheap; works on every GPU.")]
    public float ContactShadows
    {
        get => contactShadows;
        set => SetField(ref contactShadows, value < 0f ? 0f : value > 1f ? 1f : value);
    }

    [Separator("Rendering quality")]

    [Slider(150f, 1000f, 10f, label: "Light distance", description: "Maximum distance for dynamic point and spot lights. Sun shadow distance is set separately above.")]
    public float EffectsDistance
    {
        get => effectsDistance;
        set => SetField(ref effectsDistance, value);
    }

    [Checkbox(label: "TAA (restart required)", description: "Temporal anti-aliasing: smooths geometry edges, thin lines, alpha-tested foliage and shimmering highlights by accumulating jittered frames. Replaces MSAA while enabled (MSAA is ignored). Applies after a restart.")]
    public bool Taa
    {
        get => taa;
        set => SetField(ref taa, value);
    }

    [Slider(0f, 3f, 1f, SliderAttribute.SliderType.Integer, label: "Upscaling",
        description: "Temporal upscaling (requires TAA): the 3D scene renders at a lower resolution and TAA rebuilds full-resolution detail from its jittered frames. Quality = 67 %, Balanced = 59 %, Performance = 50 % of the screen resolution per axis. Large GPU savings at 1440p and 4K; HUD, text and menus stay at full resolution. Ignored while TAA is off. Texture sharpness for the new level applies after a restart.",
        valueLabels: ["Off", "Quality", "Balanced", "Performance"])]
    public int Upscaling
    {
        get => upscaling;
        set => SetField(ref upscaling, value < 0 ? 0 : value > 3 ? 3 : value);
    }

    // Test-only overrides used by the VULKAN_TEST_UPSCALERS matrix; they never touch the saved config.
    public static int? TestUpscaling;
    public static UpscalerKind? TestUpscaler;

    // The Upscaling level in effect; VULKAN_UPSCALING=<0..3> overrides the saved value for tests.
    // VULKAN_MODEL_DETAIL=<x>: test override of Model detail distance (profiling the LOD/triangle trade-off without
    // touching the user's config; never saved).
    public static float EffectiveModelDetail => ModelDetailOverride ?? Current.ModelDetail;

    public static int EffectiveUpscaling =>
        TestUpscaling ?? (int.TryParse(System.Environment.GetEnvironmentVariable("VULKAN_UPSCALING"), out var level)
            ? System.Math.Clamp(level, 0, 3)
            : Current.Upscaling);

    [Dropdown(label: "Upscaler", description: "Backend used when Upscaling is above Off. Built-in TAAU runs everywhere; AMD FSR uses the FidelityFX runtime deployed with the plugin (the open FSR 3.1 Vulkan provider on Linux, the unified AMD FSR loader/provider on Windows when present). Falls back to the built-in TAAU if the native runtime is missing.")]
    public UpscalerKind Upscaler
    {
        get => upscalerChoice;
        set => SetField(ref upscalerChoice, value);
    }

    // The upscaler backend in effect; VULKAN_UPSCALER=taau|fsr overrides the saved value for tests.
    public static UpscalerKind EffectiveUpscaler =>
        TestUpscaler ?? (System.Environment.GetEnvironmentVariable("VULKAN_UPSCALER") is { Length: > 0 } value
            ? (string.Equals(value, "fsr", System.StringComparison.OrdinalIgnoreCase)
                ? UpscalerKind.AmdFsr
                : UpscalerKind.BuiltInTaau)
            : Current.Upscaler);

    // Render resolution per axis for an Upscaling level (FSR 2 ratios: 1.5x / 1.7x / 2.0x).
    public static float UpscaleFactor(int level) => level switch
    {
        1 => 1f / 1.5f,
        2 => 1f / 1.7f,
        3 => 0.5f,
        _ => 1f,
    };

    [Slider(0f, 1f, 0.05f, label: "Sharpening",
        description: "Contrast-adaptive sharpening (AMD CAS) of the final image. Restores detail softened by TAA and upscaling; edges that are already crisp are left alone. 0 = off, 0.3-0.5 suits Upscaling, higher values can add halos.")]
    public float Sharpening
    {
        get => sharpening;
        set => SetField(ref sharpening, value < 0f ? 0f : value > 1f ? 1f : value);
    }

    [Slider(0f, 1f, 0.05f, label: "FSR upscaling sharpening",
        description: "AMD FSR's own sharpening (RCAS) when FSR upscales (Quality/Balanced/Performance). FSR's reconstruction is softer than the built-in upscaler while the camera moves; 0.8 (AMD's recommendation) restores it. Native AA uses the Sharpening setting above.")]
    public float FsrSharpening
    {
        get => fsrSharpening;
        set => SetField(ref fsrSharpening, value < 0f ? 0f : value > 1f ? 1f : value);
    }

    [Checkbox(label: "Enhanced foliage", description: "More natural grass: sunlight glows through backlit blades, blades darken towards their base, colour varies per blade and across larger patches, and the sun glint is broken up. Off: stock grass shading. Small GPU cost.")]
    public bool EnhancedFoliage
    {
        get => enhancedFoliage;
        set => SetField(ref enhancedFoliage, value);
    }

    [Checkbox(label: "FXAA", description: "Plugin-owned anti-aliasing. Independent of the game's Graphics > Anti-aliasing setting. FXAA runs after tonemapping, like the stock renderer.")]
    public bool Fxaa
    {
        get => fxaa;
        set => SetField(ref fxaa, value);
    }

    [Slider(1f, 4f, 1f, SliderAttribute.SliderType.Integer, label: "FXAA quality",
        description: "FXAA edge-search quality, Low for weak GPUs, Medium for stock quality, High and Very high for stronger GPUs. Very high exceeds stock. Used when FXAA is enabled.",
        valueLabels: ["Low", "Medium", "High", "Very high"])]
    public int FxaaQuality
    {
        get => fxaaQuality;
        set => SetField(ref fxaaQuality, value < 1 ? 1 : value > 4 ? 4 : value);
    }

    [Slider(0.5f, 4f, 0.05f, label: "Model detail distance", description: "Scales the distance at which block models switch to lower LODs. Above 1.0 keeps full-detail geometry farther away; 1.0 matches stock.")]
    public float ModelDetail
    {
        get => modelDetail;
        set => SetField(ref modelDetail, value);
    }

    [Checkbox(label: "Screen-space reflections",
        description: "Optional sharp screen-space ship reflections on metal and high-gloss surfaces. Off by default: stock has no SSR and the close/far environment probe handles most reflective surfaces at a much lower cost. Enabling it can add detail but costs GPU time.")]
    public bool ScreenSpaceReflections
    {
        get => screenSpaceReflections;
        set => SetField(ref screenSpaceReflections, value);
    }

    [Slider(0f, 2f, 1f, SliderAttribute.SliderType.Integer, label: "SSR quality",
        description: "Screen-space reflection trace quality, used only when Screen-space reflections is enabled. Low is cheapest, High traces farther.",
        valueLabels: ["Low", "Medium", "High"])]
    public int ReflectionQuality
    {
        get => reflectionQuality;
        set => SetField(ref reflectionQuality, value < 0 ? 0 : value > 2 ? 2 : value);
    }

    [Slider(1f, 300f, 1f, label: "Reflection close distance",
        description: "Surfaces closer than this use the sharpest reflection mip. Increase for crisper reflections on nearby blocks; the live probe quality blend is evaluated every frame without a restart.")]
    public float ReflectionBlendStart
    {
        get => reflectionBlendStart;
        set => SetField(ref reflectionBlendStart, value < 1f ? 1f : value);
    }

    [Slider(2f, 2000f, 1f, label: "Reflection far distance",
        description: "At this distance reflections use the coarsest (far) quality mip. The interval between the close and far distance is blended smoothly, so distant objects contribute only colour/blobs without sharp detail. Evaluated live.")]
    public float ReflectionBlendEnd
    {
        get => reflectionBlendEnd;
        set => SetField(ref reflectionBlendEnd, value < ReflectionBlendStart ? ReflectionBlendStart : value);
    }

    [Slider(0f, 4f, 0.1f, label: "Reflection far blur",
        description: "Extra mip levels added to distant reflections. Higher values make far reflections softer and cheaper-looking. Evaluated live.")]
    public float ReflectionFarMipBias
    {
        get => reflectionFarMipBias;
        set => SetField(ref reflectionFarMipBias, value < 0f ? 0f : value > 4f ? 4f : value);
    }

    [Slider(0f, 4f, 1f, label: "Reflection minimum blur",
        description: "Minimum probe mip used even on close surfaces. 0 is sharpest, 2 removes star/edge glitter, 3 or 4 is intentionally soft. Evaluated live.")]
    public float ReflectionMinMip
    {
        get => reflectionMinMip;
        set => SetField(ref reflectionMinMip, value < 0f ? 0f : value > 4f ? 4f : value);
    }

    [Slider(0.05f, 1f, 0.05f, label: "Reflection update blend",
        description: "Time over which one completed probe face cycle fades in. 0.25 s is responsive; larger values are smoother but lag more. The probe still captures one face per frame; this only controls the live blend. Evaluated live.")]
    public float ReflectionProbeBlendSeconds
    {
        get => reflectionProbeBlendSeconds;
        set => SetField(ref reflectionProbeBlendSeconds, value < 0.05f ? 0.05f : value > 1f ? 1f : value);
    }

    [Slider(0f, 2f, 1f, SliderAttribute.SliderType.Integer, label: "Reflection probe (restart required)",
        description: "Dynamic reflection cubemap resolution. Capture is one face per frame. 256 is the default; 512 is sharper but much more expensive, 128 is the cheapest. Applies after a restart.",
        valueLabels: ["Low (128)", "Medium (256)", "High (512)"])]
    public int ReflectionProbeQuality
    {
        get => reflectionProbeQuality;
        set => SetField(ref reflectionProbeQuality, value < 0 ? 0 : value > 2 ? 2 : value);
    }

    [Separator("Advanced")]

    [Slider(0f, 3f, 1f, SliderAttribute.SliderType.Integer, label: "MSAA (restart required)",
        description: "Multi-sample anti-aliasing for the 3D scene, which smooths block silhouettes and round objects. 4x is a good quality/cost balance. Ignored while TAA is enabled. Applies after a restart.",
        valueLabels: ["Off", "2x", "4x", "8x"])]
    public int MsaaLevel
    {
        get => msaaLevel;
        set => SetField(ref msaaLevel, value < 0 ? 0 : value > 3 ? 3 : value);
    }

    [Slider(1f, 2f, 0.05f, label: "Supersampling", description: "Optional SSAA factor for the 3D scene. Values above 1.0 render at a higher internal resolution and downsample, at a large GPU cost. This is not a substitute for native resolution or FXAA.")]
    public float RenderScale
    {
        get => renderScale;
        set => SetField(ref renderScale, value);
    }

    [Separator("World lighting tuning", tab: "Lighting")]

    [Dropdown(label: "Tonemapper", description: "How HDR scene light is mapped to the screen. Stock: the game's filmic curve (Hable). ACES: film-like, punchier contrast and saturated highlights. AgX: natural highlight desaturation (bright lights and the sun roll off towards white instead of oversaturated colours).")]
    public TonemapperKind Tonemapper
    {
        get => tonemapper;
        set => SetField(ref tonemapper, value);
    }

    [Checkbox(label: "Chromatic aberration", description: "The stock lens effect: slight colour fringing towards the screen edges (the world's ChromaticFactor; vanilla has it on). Off: a clean image.")]
    public bool ChromaticAberration
    {
        get => chromaticAberration;
        set => SetField(ref chromaticAberration, value);
    }

    [Slider(0.05f, 2f, 0.01f, label: "Exposure", description: "Multiplier on the stock eye adaptation of the world: 1.0 matches the vanilla game. Raise if the world is too dark; lower if it is overexposed.")]
    public float ExposureScale
    {
        get => exposureScale;
        set => SetField(ref exposureScale, value);
    }

    [Slider(0f, 4f, 0.05f, label: "Sun", description: "Direct sunlight intensity (diffuse + specular).")]
    public float SunScale
    {
        get => sunScale;
        set => SetField(ref sunScale, value);
    }

    [Slider(0f, 4f, 0.05f, label: "Ambient", description: "Diffuse ambient/IBL irradiance on blocks.")]
    public float AmbientScale
    {
        get => ambientScale;
        set => SetField(ref ambientScale, value);
    }

    [Slider(0f, 4f, 0.05f, label: "Specular", description: "Direct sun highlights on blocks.")]
    public float SpecularScale
    {
        get => specularScale;
        set => SetField(ref specularScale, value);
    }

    [Slider(0f, 4f, 0.05f, label: "Reflections", description: "Specular reflection strength for the skybox IBL and screen-space ship reflections.")]
    public float ReflectionScale
    {
        get => reflectionScale;
        set => SetField(ref reflectionScale, value);
    }

    [Slider(0f, 2f, 0.01f, label: "Metalness", description: "Scales the ColorMetal alpha metalness on block materials.")]
    public float MetalnessScale
    {
        get => metalnessScale;
        set => SetField(ref metalnessScale, value);
    }

    [Slider(0f, 8f, 0.05f, label: "Emissive strength", description: "Scales emissive maps (indicators, light fixtures, screens) after BloomEmissiveness.")]
    public float EmissiveScale
    {
        get => emissiveScale;
        set => SetField(ref emissiveScale, value);
    }

    [Slider(0f, 4f, 0.05f, label: "Screen", description: "Additional emissive multiplier for generated LCD/cockpit screens only.")]
    public float ScreenScale
    {
        get => screenScale;
        set => SetField(ref screenScale, value);
    }

    [Slider(0f, 4f, 0.05f, label: "Dynamic lights", description: "Point/spot light intensity on blocks.")]
    public float LightScale
    {
        get => lightScale;
        set => SetField(ref lightScale, value);
    }

    [Slider(0f, 4f, 0.05f, label: "Suit lamps", description: "Brightness of the character suit spotlights (helmet lamps), on top of Dynamic lights. 1.0 is the vanilla brightness; 0 turns them off.")]
    public float SuitLightScale
    {
        get => suitLightScale;
        set => SetField(ref suitLightScale, value);
    }

    [Dropdown(label: "Light emitters", description: "Where the point light of a light block sits. Game offset: the vanilla position, the block's Offset setting in front of the lamp (ray-traced shadows then start in mid-air). Fixture: the glowing part of the lamp itself is the emitter, with its shape (soft shadows that start at the lamp; recessed lamps light less of the room). Colour, intensity, radius and falloff are always the block's own settings.")]
    public LightEmitterKind LightEmitters
    {
        get => lightEmitters;
        set => SetField(ref lightEmitters, value);
    }

    [Slider(0f, 4f, 0.05f, label: "Bloom", description: "Multiplier on the stock bloom of the world (its BloomMult and threshold): 1.0 matches the vanilla game, lower is subtler, higher glows more.")]
    public float BloomScale
    {
        get => bloomScale;
        set => SetField(ref bloomScale, value);
    }

    [Separator("Weather", tab: "Environment")]

    [Dropdown(label: "Weather rendering", description: "Shader: unmodified stock rain, snow and hail are drawn by the plugin's own weather shader (dense, sky-occluded). Stock particles: always use the game's particle effects. Modded weather always uses its own particle effects.")]
    public WeatherRenderingKind WeatherRendering
    {
        get => weatherRendering;
        set => SetField(ref weatherRendering, value);
    }

    [Slider(0.25f, 3f, 0.05f, label: "Weather density", description: "Shader weather: drop/flake count relative to the plugin default for each weather type. Higher is denser and costs more GPU time.")]
    public float WeatherDensity
    {
        get => weatherDensity;
        set => SetField(ref weatherDensity, value);
    }

    [Slider(0.25f, 4f, 0.05f, label: "Particle weather density", description: "Stock-particle weather (Weather rendering = Stock particles, and modded weather): emission multiplier on the game's rain/snow/hail effects. 1.0 is vanilla; higher gives a heavier storm and costs more GPU time.")]
    public float ParticleWeatherDensity
    {
        get => particleWeatherDensity;
        set => SetField(ref particleWeatherDensity, value);
    }

    [Slider(0.1f, 1f, 0.05f, label: "Particle weather range", description: "Stock-particle weather: how far around you the game's weather emitters are spread, as a fraction of the vanilla 500 m. Lower concentrates the same flakes and drops close to you for a denser look (1.0 = vanilla).")]
    public float ParticleWeatherRange
    {
        get => particleWeatherRange;
        set => SetField(ref particleWeatherRange, value);
    }

    [Slider(0f, 1f, 0.05f, label: "Weather fog", description: "Strength of the game's distance fog. 0 turns it off so rain and snow stay visible; 1 is the stock fog. The planet's sky haze is not affected.")]
    public float WeatherFog
    {
        get => weatherFog;
        set => SetField(ref weatherFog, value);
    }

    [Separator("Testing / admin (offline)", tab: "Testing")]

    [Keybind(label: "Admin menu", description: "Opens the game's admin menu directly. Works in offline single-player even when Steam is not connected.")]
    public Binding AdminMenuKey
    {
        get => adminMenuKey;
        set => SetField(ref adminMenuKey, value);
    }

    [Keybind(label: "Spawn menu", description: "Opens the debug spawn menu (voxel map editing / planet and asteroid spawning). Works in offline single-player even when Steam is not connected.")]
    public Binding SpawnMenuKey
    {
        get => spawnMenuKey;
        set => SetField(ref spawnMenuKey, value);
    }

    #endregion

    #region Property change notification boilerplate

    public static readonly Config Default = new Config();
    public static readonly Config Current = ConfigStorage.Load();

    public event PropertyChangedEventHandler PropertyChanged;

    protected virtual void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    #endregion
}
