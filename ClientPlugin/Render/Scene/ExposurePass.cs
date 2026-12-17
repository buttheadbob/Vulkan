using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;
using VRageRender;

namespace ClientPlugin.Render.Scene;

// Auto exposure (Post/Exposure.slang): stock histogram eye adaptation from the world's MyPostprocessSettings.
// The compute pass keeps its state (adapted exposure) in a persistent buffer and copies the linear exposure into a
// 1x1 R32F image that the composite samples.
internal sealed unsafe class ExposurePass : IDisposable
{
    public const VkFormat Format = VkFormat.R32Sfloat;

    // Must match ExposureParams in Post/Exposure.slang.
    [StructLayout(LayoutKind.Sequential)]
    private struct ExposureParams
    {
        public Vector4 HistogramScaleOffset;
        public float MinBrightness;
        public float MaxBrightness;
        public float MinFilter;
        public float MaxFilter;
        public float SkyboxFactor;
        public float LuminanceExposure;
        public float ConstantLuminance;
        public float FrameTimeDelta;
        public float SpeedUp;
        public float SpeedDown;
        public float UserScale;
        public uint EyeAdaptation;
        public uint PrioritizeCenter;
        public uint SceneTexture;
        public uint DepthTexture;
        public uint OitAccum;  // weighted OIT targets (0 = none): stock measures the LBuffer after the transparency
        public uint OitReveal; // resolve, so bright effects (fireworks, explosions) drive the eye adaptation
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public ulong Params;
        public ulong State;
    }

    private static readonly bool DebugExposure = Environment.GetEnvironmentVariable("VULKAN_DEBUG_EXPOSURE") == "1";
    private long lastDebugLog;

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    private readonly GpuBuffer state;
    private readonly GpuImage image;
    private readonly uint slot;
    private VkImageLayout layout = VkImageLayout.Undefined;
    private long lastTimestamp;

    public uint Slot => slot;
    public GpuImage Image => image;

    public ExposurePass(GpuContext context)
    {
        this.context = context;
        pipeline = CreatePipeline();
        // Host-visible so VULKAN_DEBUG_EXPOSURE can log it; 16 bytes.
        state = GpuBuffer.Create(context, 16, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc,
            hostVisible: true);
        state.DebugName = "exposure state";
        new Span<byte>(state.Mapped, 16).Clear();
        image = GpuImage.Create2D(context, 1, 1, 1, 1, Format,
            VkImageUsageFlags.TransferDst | VkImageUsageFlags.Sampled);
        slot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(slot, image.View);
    }

    // After the scene pass: sceneTexture and depthTexture must be readable.
    public void Record(VkCommandBuffer commands, uint sceneTexture, uint depthTexture, uint oitAccum, uint oitReveal,
        MyPostprocessSettings settings)
    {
        var api = context.Device.Api;
        var data = settings.Data;
        var now = Stopwatch.GetTimestamp();
        var delta = lastTimestamp == 0 ? 0f
            : (float)Math.Min((now - lastTimestamp) / (double)Stopwatch.Frequency, 0.5);
        lastTimestamp = now;

        if (DebugExposure && Environment.TickCount64 - lastDebugLog > 5000)
        {
            lastDebugLog = Environment.TickCount64;
            var current = *(Vector4*)state.Mapped;
            RenderLog.Info($"Exposure: linear {current.X:F3} (log2 {current.Y:F2}), filtered luminance {current.W:F4}; " +
                           $"settings eyeAdaptation={settings.EnableEyeAdaptation} centre={settings.EyeAdaptationPrioritizeScreenCenter} " +
                           $"constantLuminance={data.ConstantLuminance} luminanceExposure={data.LuminanceExposure} " +
                           $"brightness log {settings.MinEyeAdaptationLogBrightness}..{settings.MaxEyeAdaptationLogBrightness} " +
                           $"histogram log {settings.HistogramLogMin}..{settings.HistogramLogMax} " +
                           $"filter {settings.HistogramFilterMin}..{settings.HistogramFilterMax} sky {settings.HistogramSkyboxFactor} " +
                           $"speed {data.EyeAdaptationSpeedUp}/{data.EyeAdaptationSpeedDown} whitePoint={data.WhitePoint} " +
                           $"bloomMult={data.BloomMult} contrast={data.Contrast} brightness={data.Brightness} " +
                           $"saturation={data.Saturation} vibrance={data.Vibrance} userScale={Config.Current.ExposureScale} " +
                           $"bloomEmissiveness={data.BloomEmissiveness} (default {MyPostprocessSettings.Default.Data.BloomEmissiveness}) " +
                           $"bloomExposure={data.BloomExposure} bloomLumaThreshold={data.BloomLumaThreshold} bloomDirt={data.BloomDirtRatio}");
        }

        var range = settings.HistogramLogMax - settings.HistogramLogMin;
        if (Math.Abs(range) < 1e-3f)
            range = 1f;
        var parameters = context.Transient.Allocate<ExposureParams>();
        parameters.As<ExposureParams>() = new ExposureParams
        {
            HistogramScaleOffset = new Vector4(1f / range, -settings.HistogramLogMin / range, range, settings.HistogramLogMin),
            MinBrightness = MathF.Pow(2f, settings.MinEyeAdaptationLogBrightness),
            MaxBrightness = MathF.Pow(2f, settings.MaxEyeAdaptationLogBrightness),
            MinFilter = settings.HistogramFilterMin * 0.01f,
            MaxFilter = settings.HistogramFilterMax * 0.01f,
            SkyboxFactor = settings.HistogramSkyboxFactor,
            LuminanceExposure = data.LuminanceExposure,
            ConstantLuminance = data.ConstantLuminance,
            FrameTimeDelta = delta,
            SpeedUp = data.EyeAdaptationSpeedUp,
            SpeedDown = data.EyeAdaptationSpeedDown,
            UserScale = Config.Current.ExposureScale,
            EyeAdaptation = settings.EnableEyeAdaptation ? 1u : 0u,
            PrioritizeCenter = settings.EyeAdaptationPrioritizeScreenCenter ? 1u : 0u,
            SceneTexture = sceneTexture,
            OitAccum = oitAccum,
            OitReveal = oitReveal,
            DepthTexture = depthTexture,
        };

        // The previous frame's copy must have read the state before it is rewritten.
        Barrier(commands, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead,
            VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
        var push = new PushConstants { Params = parameters.Address, State = state.DeviceAddress };
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, pipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Compute);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(PushConstants), &push);
        api.vkCmdDispatch(commands, 1, 1, 1);
        Barrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
            VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead);

        // state.x -> the 1x1 image the composite samples.
        TransitionImage(commands, VkImageLayout.TransferDstOptimal, VkPipelineStageFlags2.FragmentShader,
            VkAccessFlags2.ShaderSampledRead, VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferWrite);
        var region = new VkBufferImageCopy
        {
            bufferOffset = 0,
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(1, 1, 1),
        };
        api.vkCmdCopyBufferToImage(commands, state.Handle, image.Handle, VkImageLayout.TransferDstOptimal, 1, &region);
        TransitionImage(commands, VkImageLayout.ShaderReadOnlyOptimal, VkPipelineStageFlags2.Transfer,
            VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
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

    private void TransitionImage(VkCommandBuffer commands, VkImageLayout newLayout, VkPipelineStageFlags2 srcStage,
        VkAccessFlags2 srcAccess, VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
    {
        var undefined = layout == VkImageLayout.Undefined;
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = undefined ? VkPipelineStageFlags2.None : srcStage,
            srcAccessMask = undefined ? VkAccessFlags2.None : srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
            oldLayout = layout,
            newLayout = newLayout,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
            image = image.Handle,
            subresourceRange = image.FullRange,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
        layout = newLayout;
    }

    private VkPipeline CreatePipeline()
    {
        var api = context.Device.Api;
        var module = ShaderModule.Create(context.Device, ShaderBytecode.Exposure.Code);
        try
        {
            using var names = new VkStringArray([ShaderBytecode.Exposure.ExposureMain]);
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
                .CheckResult("vkCreateComputePipelines (exposure)");
            return result;
        }
        finally
        {
            api.vkDestroyShaderModule(module, null);
        }
    }

    public void Dispose()
    {
        var handle = pipeline;
        var api = context.Device.Api;
        context.Release(() => api.vkDestroyPipeline(handle, null));
        context.Bindless.FreeTextureSlot(slot);
        image.Dispose();
        state.Dispose();
    }
}
