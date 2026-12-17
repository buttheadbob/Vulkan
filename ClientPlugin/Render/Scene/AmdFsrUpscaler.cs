using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Vulkan;
using VRageMath;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// AMD FSR 3.1 (FidelityFX SDK) temporal upscaler through a small native bridge.
//
// The dispatch contract follows AMD's FSR 3.1 sample:
// - color: linear HDR at render resolution (jittered projection);
// - depth: 32-bit reverse-Z with an infinite far plane (flags DEPTH_INVERTED | DEPTH_INFINITE);
// - motion: previous UV minus current UV at render resolution (jitter excluded), scaled by the render
//   size as FSR's `motionVectorScale` (see MotionFill.slang);
// - exposure: the 1x1 linear auto-exposure multiplier;
// - reactive: OIT/transparency coverage;
// - jitter: FSR's own Halton(2,3) phase, applied to the projection and passed back unchanged.
//
// One context is created for the backbuffer (maximum render size = maximum upscale size) and reused while
// the render ratio changes. The SDK supports per-dispatch render sizes (dynamic resolution), so changing
// Quality/Balanced/Performance does not recreate the effect. The context is rebuilt only when the
// backbuffer or the maximum render size grows.
internal sealed unsafe class AmdFsrUpscaler : IUpscaler
{
    private const int FfxUsageReadOnly = 0;
    private const int FfxUsageUav = 1 << 1;
    private const int FfxUsageDepthTarget = 1 << 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Fsr3ImageInfo
    {
        public ulong Image;
        public uint Width;
        public uint Height;
        public int Format; // VkFormat; the bridge translates it with the SDK's ffxGetSurfaceFormatVK
        public int Usage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Fsr3CreateInfo
    {
        public ulong Device;
        public ulong PhysicalDevice;
        public ulong GetDeviceProcAddr;
        public uint RenderWidth;
        public uint RenderHeight;
        public uint UpscaleWidth;
        public uint UpscaleHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Fsr3DispatchInfo
    {
        public ulong CommandBuffer;
        public Fsr3ImageInfo Color;
        public Fsr3ImageInfo Depth;
        public Fsr3ImageInfo MotionVectors;
        public Fsr3ImageInfo Exposure;
        public Fsr3ImageInfo Reactive;
        public Fsr3ImageInfo Output;
        public float JitterX;
        public float JitterY;
        public float MotionScaleX;
        public float MotionScaleY;
        public float Sharpness;
        public float FrameTimeMilliseconds;
        public float PreExposure;
        public float CameraNear;
        public float CameraFar;
        public float CameraFovVertical;
        public int Reset;
        public uint ViewSpaceToMeters;
        public uint RenderWidth;
        public uint RenderHeight;
        public uint UpscaleWidth;
        public uint UpscaleHeight;
        public int DebugView;
        public Fsr3ImageInfo TransparencyAndComposition; // Image == 0: not supplied
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CreateDelegate(ref Fsr3CreateInfo info);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DestroyDelegate(int handle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DispatchDelegate(int handle, ref Fsr3DispatchInfo info);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int JitterPhaseCountDelegate(int renderWidth, int displayWidth);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int JitterOffsetDelegate(ref float x, ref float y, int index, int phaseCount);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetConstantDelegate(int handle, int key, float value);

    // FfxFsr3UpscalerConfigureKey.
    private const int KeyVelocityFactor = 0;
    private const int KeyReactivenessScale = 1;
    private const int KeyShadingChangeScale = 2;
    private const int KeyAccumulationAddedPerFrame = 3;
    private const int KeyMinDisocclusionAccumulation = 4;


    private readonly GpuContext context;
    private readonly IntPtr library;
    private readonly CreateDelegate create;
    private readonly DestroyDelegate destroy;
    private readonly DispatchDelegate dispatch;
    private readonly JitterPhaseCountDelegate jitterPhaseCount;
    private readonly JitterOffsetDelegate jitterOffset;
    private readonly SetConstantDelegate setConstant; // null with an older bridge

    private GpuImage output;
    private uint outputSlot;
    private VkExtent2D outputExtent;
    private int contextHandle;
    private uint contextMaxRenderWidth;
    private uint contextMaxRenderHeight;
    private uint contextUpscaleWidth;
    private uint contextUpscaleHeight;
    private bool contextValid;
    private VkExtent2D lastRenderExtent;
    private VkExtent2D loggedRenderExtent;
    private VkExtent2D loggedOutputExtent;
    private bool reset = true;
    private bool failureLogged;
    private long lastFrameTimestamp;
    private float frameTimeMilliseconds = 16.7f;

    // Set by the renderer before Record.
    public Vector2 JitterPixels;      // render pixels, +Y down (FSR convention)
    public float CameraNearPlane = 0.05f;
    public float CameraFovVertical = 1.2f;
    public float Sharpness;
    // Optional transparency & composition mask (glass): FSR tightens the history there instead of resetting it.
    public GpuImage TransparencyImage;
    public static readonly bool DebugViewEnabled =
        Environment.GetEnvironmentVariable("VULKAN_FSR_DEBUG") == "1";

    public string Name => "AMD FSR 3.1";
    public bool ProvidesJitter => true;

    private AmdFsrUpscaler(GpuContext context, IntPtr library, CreateDelegate create, DestroyDelegate destroy,
        DispatchDelegate dispatch, JitterPhaseCountDelegate jitterPhaseCount, JitterOffsetDelegate jitterOffset,
        SetConstantDelegate setConstant)
    {
        this.setConstant = setConstant;
        this.context = context;
        this.library = library;
        this.create = create;
        this.destroy = destroy;
        this.dispatch = dispatch;
        this.jitterPhaseCount = jitterPhaseCount;
        this.jitterOffset = jitterOffset;
    }

    // The game's plugin loader rebuilds its Bin folder and removes unknown files, so the native bridge lives in the
    // plugin data folder (Local/<PluginName>). Search next to the plugin DLL first, then walk up the Pulsar tree.
    private static string FindLibrary()
    {
        const string name = "libamdfidelityfx_fsr3_vk.so";
        var directory = Path.GetDirectoryName(typeof(AmdFsrUpscaler).Assembly.Location);
        if (string.IsNullOrEmpty(directory))
            return null;
        var beside = Path.Combine(directory, name);
        if (File.Exists(beside))
            return beside;
        var current = directory;
        for (var i = 0; i < 8 && !string.IsNullOrEmpty(current); i++)
        {
            var candidate = Path.Combine(current, "Local", "Vulkan", name);
            if (File.Exists(candidate))
                return candidate;
            current = Path.GetDirectoryName(current);
        }
        return null;
    }

    public static bool TryCreate(GpuContext context, out AmdFsrUpscaler upscaler)
    {
        upscaler = null;
        RenderLog.Info($"AMD FSR bridge: linux={OperatingSystem.IsLinux()} shaderFloat16={context.Device.Caps.ShaderFloat16}");
        if (!OperatingSystem.IsLinux())
            return false;

        var path = FindLibrary();
        RenderLog.Info($"AMD FSR bridge: {path ?? "(not found)"}");
        if (path == null)
            return false;
        if (!NativeLibrary.TryLoad(path, out var library))
        {
            RenderLog.Warning($"AMD FSR bridge load failed: {path} (errno {Marshal.GetLastWin32Error()})");
            return false;
        }
        RenderLog.Info("AMD FSR bridge loaded");
        try
        {
            var create = Marshal.GetDelegateForFunctionPointer<CreateDelegate>(NativeLibrary.GetExport(library, "fsr3_create"));
            var destroy = Marshal.GetDelegateForFunctionPointer<DestroyDelegate>(NativeLibrary.GetExport(library, "fsr3_destroy"));
            var dispatch = Marshal.GetDelegateForFunctionPointer<DispatchDelegate>(NativeLibrary.GetExport(library, "fsr3_dispatch"));
            var phaseCount = Marshal.GetDelegateForFunctionPointer<JitterPhaseCountDelegate>(
                NativeLibrary.GetExport(library, "fsr3_get_jitter_phase_count"));
            var offset = Marshal.GetDelegateForFunctionPointer<JitterOffsetDelegate>(
                NativeLibrary.GetExport(library, "fsr3_get_jitter_offset"));
            var setConstant = NativeLibrary.TryGetExport(library, "fsr3_set_constant", out var setConstantExport)
                ? Marshal.GetDelegateForFunctionPointer<SetConstantDelegate>(setConstantExport)
                : null;
            if (setConstant == null)
                RenderLog.Warning("AMD FSR bridge has no fsr3_set_constant (old build): FSR tuning constants stay at the SDK defaults");
            upscaler = new AmdFsrUpscaler(context, library, create, destroy, dispatch, phaseCount, offset, setConstant);
            RenderLog.Info("AMD FSR bridge exports resolved");
            return true;
        }
        catch (Exception exception)
        {
            RenderLog.Warning($"AMD FSR bridge setup failed: {exception.GetType().Name}: {exception.Message}");
            NativeLibrary.Free(library);
            return false;
        }
    }

    public void Reset() => reset = true;

    public int JitterPhaseCount(uint renderWidth, uint displayWidth) =>
        jitterPhaseCount((int)renderWidth, (int)displayWidth);

    public Vector2 GetJitterOffset(int index, int phaseCount)
    {
        float x = 0, y = 0;
        return jitterOffset(ref x, ref y, index, phaseCount) == 0 ? new Vector2(x, y) : Vector2.Zero;
    }

    public uint Record(VkCommandBuffer commands, uint currentSlot, GpuImage currentImage, VkExtent2D inputExtent,
        SceneTargets targets, VkExtent2D outputExtent, ulong frameConstants, uint reactiveSlot,
        GpuImage reactiveImage, uint exposureSlot, GpuImage exposureImage, uint motionSlot, GpuImage motionImage)
    {
        if (currentImage == null || targets.Depth == null || motionImage == null || exposureImage == null)
            return currentSlot;
        if (!EnsureContext(inputExtent, outputExtent))
            return currentSlot;
        EnsureOutput(outputExtent);

        var now = Stopwatch.GetTimestamp();
        if (lastFrameTimestamp != 0)
        {
            var delta = (now - lastFrameTimestamp) * 1000.0 / Stopwatch.Frequency;
            frameTimeMilliseconds = (float)Math.Clamp(delta, 1.0, 250.0);
        }
        lastFrameTimestamp = now;

        var info = new Fsr3DispatchInfo
        {
            CommandBuffer = (ulong)commands.Handle,
            Color = ImageInfo(currentImage, FfxUsageReadOnly),
            Depth = ImageInfo(targets.Depth, FfxUsageDepthTarget),
            MotionVectors = ImageInfo(motionImage, FfxUsageReadOnly),
            Exposure = ImageInfo(exposureImage, FfxUsageReadOnly),
            Reactive = ImageInfo(reactiveImage, FfxUsageReadOnly),
            Output = ImageInfo(output, FfxUsageUav),
            JitterX = JitterPixels.X * JitterSignX,
            JitterY = JitterPixels.Y * JitterSignY,
            // MotionFill writes previous-UV minus current-UV, so the sample's motion scale is the render size.
            MotionScaleX = inputExtent.width,
            MotionScaleY = inputExtent.height,
            Sharpness = Math.Clamp(Sharpness, 0f, 1f),
            FrameTimeMilliseconds = frameTimeMilliseconds,
            PreExposure = 1f,
            // Reverse-Z infinite projection: AMD's sample passes the near plane as "far" and FLT_MAX as
            // "near" for DEPTH_INVERTED | DEPTH_INFINITE (the host only uses their min/max).
            CameraNear = float.MaxValue,
            CameraFar = CameraNearPlane,
            CameraFovVertical = CameraFovVertical,
            Reset = reset ? 1 : 0,
            ViewSpaceToMeters = 1,
            RenderWidth = inputExtent.width,
            RenderHeight = inputExtent.height,
            UpscaleWidth = outputExtent.width,
            UpscaleHeight = outputExtent.height,
            DebugView = DebugViewEnabled ? 1 : 0,
            TransparencyAndComposition = TransparencyImage != null
                ? ImageInfo(TransparencyImage, FfxUsageReadOnly)
                : default,
        };
        reset = false;
        if (loggedRenderExtent.width != inputExtent.width || loggedRenderExtent.height != inputExtent.height ||
            loggedOutputExtent.width != outputExtent.width)
        {
            loggedRenderExtent = inputExtent;
            loggedOutputExtent = outputExtent;
            RenderLog.Info($"AMD FSR dispatch: render {inputExtent.width}x{inputExtent.height} -> {outputExtent.width}x{outputExtent.height}; " +
                           $"color {currentImage.Width}x{currentImage.Height} {currentImage.Format}, depth {targets.Depth.Width}x{targets.Depth.Height} {targets.Depth.Format}, " +
                           $"motion {motionImage.Width}x{motionImage.Height} {motionImage.Format}, reactive {reactiveImage?.Width}x{reactiveImage?.Height} {reactiveImage?.Format}, " +
                           $"exposure {exposureImage.Format}, output {output.Width}x{output.Height} {output.Format}");
        }

        var result = dispatch(contextHandle, ref info);
        if (result != 0)
        {
            if (!failureLogged)
            {
                failureLogged = true;
                RenderLog.Warning($"AMD FSR dispatch failed ({result}); the HDR resolve is used directly");
            }
            return currentSlot;
        }

        // The FSR backend owns the output barrier (it registers the image as undefined and transitions it to
        // GENERAL for the UAV write). Make it samplable for the tonemap pass.
        TransitionOutput(commands);
        return outputSlot;
    }

    private bool EnsureContext(VkExtent2D inputExtent, VkExtent2D outputExtent)
    {
        // FSR is dispatched at the current render size; its internal resources are allocated for the maximum
        // sizes supplied here. Creating the context for the backbuffer keeps one context alive across the
        // upscaling preset changes (the SDK's dynamic-resolution dispatch path).
        var maxRenderWidth = Math.Max(inputExtent.width, outputExtent.width);
        var maxRenderHeight = Math.Max(inputExtent.height, outputExtent.height);
        if (contextValid &&
            contextUpscaleWidth == outputExtent.width && contextUpscaleHeight == outputExtent.height &&
            contextMaxRenderWidth >= maxRenderWidth && contextMaxRenderHeight >= maxRenderHeight)
        {
            if (lastRenderExtent.width != inputExtent.width || lastRenderExtent.height != inputExtent.height)
            {
                // A different render ratio starts a new history; the old one was reconstructed from other samples.
                reset = true;
                lastRenderExtent = inputExtent;
            }
            return true;
        }

        if (contextValid)
        {
            // The old context and its history may still be referenced by in-flight frames.
            context.Device.Api.vkDeviceWaitIdle();
            destroy(contextHandle);
            contextValid = false;
        }

        var createInfo = new Fsr3CreateInfo
        {
            Device = (ulong)context.Device.Handle.Handle,
            PhysicalDevice = (ulong)context.Device.PhysicalDevice.Handle,
            GetDeviceProcAddr = 0,
            RenderWidth = maxRenderWidth,
            RenderHeight = maxRenderHeight,
            UpscaleWidth = outputExtent.width,
            UpscaleHeight = outputExtent.height,
        };
        var created = create(ref createInfo);
        if (created <= 0)
        {
            if (!failureLogged)
            {
                failureLogged = true;
                RenderLog.Warning($"AMD FSR context creation failed ({created}); the HDR resolve is used directly");
            }
            return false;
        }

        contextHandle = created;
        contextMaxRenderWidth = maxRenderWidth;
        contextMaxRenderHeight = maxRenderHeight;
        contextUpscaleWidth = outputExtent.width;
        contextUpscaleHeight = outputExtent.height;
        contextValid = true;
        reset = true;
        lastRenderExtent = inputExtent;
        RenderLog.Info($"AMD FSR context: max render {maxRenderWidth}x{maxRenderHeight} -> " +
                       $"{outputExtent.width}x{outputExtent.height} (handle {created})");
        ApplyTuning();
        return true;
    }

    // FSR 3.1's accumulation tuning (FfxFsr3UpscalerConfigureKey). The SDK default velocity factor of 1 cuts the
    // history weight from 1 to 0.15 as soon as a pixel moves more than half a 4K pixel per frame (the current frame
    // then carries ~24 % instead of ~4 %): any camera motion turns the accumulation (and the anti-aliasing of block
    // seams and glass edges) almost off, which is the in-motion shimmer FSR showed against TAA (10 % fixed). The
    // history rectification (variance box, tightened with velocity, disocclusion and reactivity) still rejects
    // stale history, so a low velocity factor does not ghost on valid motion vectors.
    private static float EnvFloat(string name, float fallback) =>
        float.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;

    // Test hook: VULKAN_FSR_JITTER_SIGN=<sx>,<sy> scales the dispatch jitter (registration check: a wrong sign blurs
    // every accumulated sample by up to one pixel).
    private static readonly float JitterSignX = ParseSign(0);
    private static readonly float JitterSignY = ParseSign(1);
    private static float ParseSign(int index) =>
        Environment.GetEnvironmentVariable("VULKAN_FSR_JITTER_SIGN") is { } text && text.Split(',') is { } parts &&
        parts.Length > index && float.TryParse(parts[index], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var sign) ? sign : 1f;

    // Measured 2026-12-17 (4K grid view, 2 deg/s pan, motion-compensated frame-to-frame residual): factor 1 = 2.99,
    // 0.3 = 2.87, 0 = 2.02 (TAA 2.24); at rest FSR is unaffected. 0 keeps the full accumulation under motion.
    public static readonly float VelocityFactor = EnvFloat("VULKAN_FSR_VELOCITY_FACTOR", 0f);
    public static readonly float ReactivenessScale = EnvFloat("VULKAN_FSR_REACTIVENESS", 1f);
    public static readonly float ShadingChangeScale = EnvFloat("VULKAN_FSR_SHADING_CHANGE", 1f);
    public static readonly float AccumulationAddedPerFrame = EnvFloat("VULKAN_FSR_ACCUMULATION", 1f / 3f);
    public static readonly float MinDisocclusionAccumulation = EnvFloat("VULKAN_FSR_MIN_DISOCCLUSION", -1f / 3f);

    private void ApplyTuning()
    {
        if (setConstant == null)
            return;
        var failed = setConstant(contextHandle, KeyVelocityFactor, VelocityFactor) |
                     setConstant(contextHandle, KeyReactivenessScale, ReactivenessScale) |
                     setConstant(contextHandle, KeyShadingChangeScale, ShadingChangeScale) |
                     setConstant(contextHandle, KeyAccumulationAddedPerFrame, AccumulationAddedPerFrame) |
                     setConstant(contextHandle, KeyMinDisocclusionAccumulation, MinDisocclusionAccumulation);
        RenderLog.Info($"AMD FSR tuning: velocity factor {VelocityFactor}, reactiveness {ReactivenessScale}, " +
                       $"shading change {ShadingChangeScale}, accumulation/frame {AccumulationAddedPerFrame:0.###}, " +
                       $"min disocclusion {MinDisocclusionAccumulation:0.###}{(failed != 0 ? " (a constant was rejected)" : "")}");
    }

    private void EnsureOutput(VkExtent2D size)
    {
        if (output != null && outputExtent.width == size.width && outputExtent.height == size.height)
            return;

        if (output != null)
        {
            // The image may still be sampled by in-flight frames.
            context.Device.Api.vkDeviceWaitIdle();
            output.Dispose();
            context.Bindless.FreeTextureSlot(outputSlot);
        }

        outputExtent = size;
        output = GpuImage.Create2D(context, size.width, size.height, 1, 1, CompositePass.FormatFor(hdr: true),
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled | VkImageUsageFlags.Storage);
        outputSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(outputSlot, output.View);
    }

    private static Fsr3ImageInfo ImageInfo(GpuImage image, int usage) => new()
    {
        Image = (ulong)image.Handle.Handle,
        Width = image.Width,
        Height = image.Height,
        Format = (int)image.Format,
        Usage = usage,
    };

    private void TransitionOutput(VkCommandBuffer commands)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ComputeShader,
            srcAccessMask = VkAccessFlags2.ShaderWrite,
            dstStageMask = VkPipelineStageFlags2.FragmentShader,
            dstAccessMask = VkAccessFlags2.ShaderSampledRead,
            oldLayout = VkImageLayout.General,
            newLayout = VkImageLayout.ShaderReadOnlyOptimal,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
            image = output.Handle,
            subresourceRange = output.FullRange,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    public void Dispose()
    {
        if (contextValid)
        {
            context.Device.Api.vkDeviceWaitIdle();
            destroy(contextHandle);
            contextValid = false;
        }
        output?.Dispose();
        if (output != null)
            context.Bindless.FreeTextureSlot(outputSlot);
        output = null;
        NativeLibrary.Free(library);
    }
}
