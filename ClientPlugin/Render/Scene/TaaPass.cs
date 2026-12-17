using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using VRageMath;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Temporal anti-aliasing (Post/Taa.slang): resolves the linear HDR scene resolve against the reprojected history
// into one of two RGBA16F images (ping-pong) at output resolution. The written image is the frame's HDR colour;
// the tonemap pass then maps it to the display and FXAA copies it to the backbuffer.
internal sealed unsafe class TaaPass : IUpscaler
{
    private const VkFormat Format = VkFormat.R16G16B16A16Sfloat;
    // History blend: VULKAN_TAA_WEIGHT overrides for tuning (default 0.1 = 10 % current frame).
    private static readonly float CurrentWeight =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_TAA_WEIGHT"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var weight)
            ? Math.Clamp(weight, 0.01f, 0.5f)
            : 0.1f;

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public ulong Frame;
        public uint CurrentTexture;
        public uint HistoryTexture;
        public uint VelocityTexture;
        public uint DepthTexture;
        public Vector2 OutputSize;
        public Vector2 InputSize;
        public uint HistoryValid;
        public float CurrentWeight;
        public uint DebugMode;
        public uint ReactiveTexture;
        public uint ExposureTexture;
    }

    private static readonly uint DebugMode =
        uint.TryParse(Environment.GetEnvironmentVariable("VULKAN_TAA_DEBUG"), out var debugMode) ? debugMode : 0u;

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    private readonly GpuImage[] history = new GpuImage[2];
    private readonly uint[] slots = new uint[2];
    private readonly VkImageLayout[] layouts = new VkImageLayout[2];
    private VkExtent2D extent;
    private int write;
    private bool valid;

    public TaaPass(GpuContext context)
    {
        this.context = context;
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Taa.Code.ToArray(),
            VertexEntry = ShaderBytecode.Taa.VertexMain,
            FragmentEntry = ShaderBytecode.Taa.FragmentMain,
            ColorFormats = [Format],
            DepthFormat = VkFormat.Undefined,
            Topology = VkPrimitiveTopology.TriangleList,
            CullMode = VkCullModeFlags.None,
            DepthTest = false,
            DepthWrite = false,
            Samples = VkSampleCountFlags.Count1,
        }.Build(context, "taa");
    }

    public string Name => "TAAU";
    public bool ProvidesJitter => false;

    public void Reset() => valid = false;

    public int JitterPhaseCount(uint renderWidth, uint displayWidth) => 1;

    public Vector2 GetJitterOffset(int index, int phaseCount) => Vector2.Zero;

    // Records the resolve; returns the bindless slot of the anti-aliased HDR frame.
    // inputExtent: size of the current (HDR resolve) image; smaller than outputExtent = temporal upscaling.
    public uint Record(VkCommandBuffer commands, uint currentSlot, GpuImage currentImage, VkExtent2D inputExtent,
        SceneTargets targets, VkExtent2D outputExtent, ulong frameConstants, uint reactiveSlot,
        GpuImage reactiveImage, uint exposureSlot, GpuImage exposureImage, uint motionSlot, GpuImage motionImage)
    {
        EnsureSize(outputExtent);
        var api = context.Device.Api;
        var read = 1 - write;
        Transition(commands, write, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);

        var attachment = new VkRenderingAttachmentInfo
        {
            imageView = history[write].View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.DontCare,
            storeOp = VkAttachmentStoreOp.Store,
        };
        var info = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, extent.width, extent.height),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &attachment,
        };
        api.vkCmdBeginRendering(commands, &info);
        var viewport = new VkViewport(0, 0, extent.width, extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        var push = new PushConstants
        {
            Frame = frameConstants,
            CurrentTexture = currentSlot,
            HistoryTexture = slots[read],
            VelocityTexture = targets.VelocitySlot,
            DepthTexture = targets.DepthSlot,
            OutputSize = new Vector2(extent.width, extent.height),
            InputSize = new Vector2(inputExtent.width, inputExtent.height),
            HistoryValid = valid && layouts[read] == VkImageLayout.ShaderReadOnlyOptimal ? 1u : 0u,
            CurrentWeight = CurrentWeight,
            DebugMode = DebugMode,
            ReactiveTexture = reactiveSlot,
            ExposureTexture = exposureSlot,
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdEndRendering(commands);

        Transition(commands, write, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
        var output = slots[write];
        write = read;
        valid = true;
        return output;
    }

    private void EnsureSize(VkExtent2D size)
    {
        if (history[0] != null && extent.width == size.width && extent.height == size.height)
            return;
        for (var i = 0; i < 2; i++)
        {
            history[i]?.Dispose();
            if (slots[i] != 0)
                context.Bindless.FreeTextureSlot(slots[i]);
            history[i] = GpuImage.Create2D(context, size.width, size.height, 1, 1, Format,
                VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
            slots[i] = context.Bindless.AllocateTextureSlot();
            context.Bindless.WriteTexture(slots[i], history[i].View);
            layouts[i] = VkImageLayout.Undefined;
        }
        extent = size;
        valid = false;
    }

    private void Transition(VkCommandBuffer commands, int index, VkImageLayout layout, VkPipelineStageFlags2 srcStage,
        VkAccessFlags2 srcAccess, VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
    {
        var undefined = layouts[index] == VkImageLayout.Undefined;
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = undefined ? VkPipelineStageFlags2.None : srcStage,
            srcAccessMask = undefined ? VkAccessFlags2.None : srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
            oldLayout = layouts[index],
            newLayout = layout,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
            image = history[index].Handle,
            subresourceRange = history[index].FullRange,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
        layouts[index] = layout;
    }

    public void Dispose()
    {
        for (var i = 0; i < 2; i++)
        {
            history[i]?.Dispose();
            if (slots[i] != 0)
                context.Bindless.FreeTextureSlot(slots[i]);
        }
        var handle = pipeline;
        context.Release(() => context.Device.Api.vkDestroyPipeline(handle, null));
    }
}
