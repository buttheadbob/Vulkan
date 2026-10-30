using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using VRageMath;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Half-resolution screen-space ambient occlusion (Shaders/Post/Ssao.slang). Stock Space Engineers enables
// HBAO by default (Environment.sbc HBAOSettings: radius 2 m, bias 0.2); without it shadowed and ambient-lit
// surfaces read clearly brighter than stock. Recorded after the opaque scene (depth and G-buffer already in a
// sampled layout) and before the composite, which blurs it depth-aware and applies it mostly to ambient light.
internal sealed unsafe class SsaoPass : IDisposable
{
    private const VkFormat Format = VkFormat.R16Sfloat;
    private const float Radius = 2.0f;     // stock HBAO Radius
    private const float Bias = 0.2f;       // stock HBAO Bias
    private const float Intensity = 1.6f;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PushConstants
    {
        public ulong Frame;
        public uint DepthTexture;
        public uint NormalTexture;
        public float Radius;
        public float Bias;
        public float Intensity;
        public float PixelScale;
        public Vector2 FullResolution;
    }

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    private GpuImage target;
    private VkImageLayout layout = VkImageLayout.Undefined;
    private VkExtent2D extent;

    public SsaoPass(GpuContext context)
    {
        this.context = context;
        Enabled = Environment.GetEnvironmentVariable("VULKAN_NO_SSAO") != "1";
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Ssao.Code.ToArray(),
            VertexEntry = ShaderBytecode.Ssao.VertexMain,
            FragmentEntry = ShaderBytecode.Ssao.FragmentMain,
            ColorFormats = [Format],
            DepthFormat = VkFormat.Undefined,
            Topology = VkPrimitiveTopology.TriangleList,
            CullMode = VkCullModeFlags.None,
            DepthTest = false,
            DepthWrite = false,
            Samples = VkSampleCountFlags.Count1,
        }.Build(context, "ssao");
    }

    public bool Enabled { get; }

    // Bindless slot of this frame's AO (0 when disabled or not recorded).
    public uint Slot { get; private set; }

    public void Record(VkCommandBuffer commands, SceneTargets targets, CameraState camera, ulong frameConstants)
    {
        if (!Enabled || frameConstants == 0 || !camera.HasValue)
            return;
        EnsureSize(targets.Extent);
        var api = context.Device.Api;

        Transition(commands, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
        var attachment = new VkRenderingAttachmentInfo
        {
            imageView = target.View,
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
            DepthTexture = targets.DepthSlot,
            NormalTexture = targets.GBufferSlot,
            Radius = Radius,
            Bias = Bias,
            Intensity = Intensity,
            PixelScale = camera.FovV > 0f ? 0.5f * targets.Extent.height / MathF.Tan(camera.FovV * 0.5f) : 0f,
            FullResolution = new Vector2(targets.Extent.width, targets.Extent.height),
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdEndRendering(commands);

        Transition(commands, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
    }

    private void EnsureSize(VkExtent2D full)
    {
        var width = Math.Max(1u, full.width / 2);
        var height = Math.Max(1u, full.height / 2);
        if (target != null && extent.width == width && extent.height == height)
            return;

        target?.Dispose();
        if (Slot != 0)
            context.Bindless.FreeTextureSlot(Slot);
        extent = new VkExtent2D(width, height);
        target = GpuImage.Create2D(context, width, height, 1, 1, Format,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        Slot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(Slot, target.View);
        layout = VkImageLayout.Undefined;
    }

    private void Transition(VkCommandBuffer commands, VkImageLayout newLayout, VkPipelineStageFlags2 srcStage,
        VkAccessFlags2 srcAccess, VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
    {
        if (layout == newLayout)
            return;
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = layout == VkImageLayout.Undefined ? VkPipelineStageFlags2.None : srcStage,
            srcAccessMask = layout == VkImageLayout.Undefined ? VkAccessFlags2.None : srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
            oldLayout = layout,
            newLayout = newLayout,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
            image = target.Handle,
            subresourceRange = target.FullRange,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
        layout = newLayout;
    }

    public void Dispose()
    {
        target?.Dispose();
        if (Slot != 0)
            context.Bindless.FreeTextureSlot(Slot);
        var handle = pipeline;
        context.Release(() => context.Device.Api.vkDestroyPipeline(handle, null));
    }
}
