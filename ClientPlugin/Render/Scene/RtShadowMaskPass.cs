using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Phase 6: ray-traced sun mask (Scene/RtShadowMask.slang), one ray per visible pixel after the opaque pass, for the
// next frame's forward pass to reproject (Medium/High ray-traced shadows). Only created on ray-tracing devices.
internal sealed unsafe class RtShadowMaskPass : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public ulong Frame;
        public uint DepthTexture;
        public uint GBufferTexture;
        public uint Soft;
        public uint Pad;
    }

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;

    // A mask was written this frame and can be read by the next frame's forward pass (its bindless slot).
    public bool ValidForNextFrame { get; private set; }
    public uint Slot { get; private set; }
    public uint LightSlot { get; private set; }

    public RtShadowMaskPass(GpuContext context)
    {
        this.context = context;
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.RtShadowMask.Code.ToArray(),
            VertexEntry = ShaderBytecode.RtShadowMask.VertexMain,
            FragmentEntry = ShaderBytecode.RtShadowMask.FragmentMain,
            ColorFormats = [SceneTargets.RtShadowMaskFormat, SceneTargets.RtLightMaskFormat],
            DepthFormat = VkFormat.Undefined,
            DepthTest = false,
            DepthWrite = false,
            CullMode = VkCullModeFlags.None,
            Topology = VkPrimitiveTopology.TriangleList,
        }.Build(context, "rt-shadow-mask");
    }

    // After the opaque pass: depth (DepthReadOnlyOptimal) and G-buffer are readable. quality: 0 off/low (no mask), 2 medium,
    // 3 high. Prepare, Draw and Finish are separate so that independent passes can run side by side between the barriers
    // (VulkanRender "side-by-side passes"); only Draw runs when Prepare returned true.
    public bool Prepare(FrameLoop frameLoop, SceneTargets targets, ulong frameConstants, uint quality)
    {
        ValidForNextFrame = false;
        prepared = quality is 2 or 3 && frameConstants != 0 && targets.RtShadowMask != null &&
                   targets.DepthLayout == VkImageLayout.DepthReadOnlyOptimal &&
                   targets.GBufferLayout == VkImageLayout.ShaderReadOnlyOptimal;
        if (!prepared)
            return false;
        // Medium: half resolution (a quarter of the rays); High: full resolution.
        half = quality == 2;
        ToAttachment(frameLoop, half ? targets.RtShadowMaskHalf : targets.RtShadowMask,
            half ? targets.RtShadowMaskHalfLayout : targets.RtShadowMaskLayout);
        ToAttachment(frameLoop, half ? targets.RtLightMaskHalf : targets.RtLightMask,
            half ? targets.RtLightMaskHalfLayout : targets.RtLightMaskLayout);
        return true;
    }

    private bool prepared, half;

    public void Draw(VkCommandBuffer commands, SceneTargets targets, ulong frameConstants)
    {
        if (!prepared)
            return;
        var api = context.Device.Api;
        var mask = half ? targets.RtShadowMaskHalf : targets.RtShadowMask;
        var lightMask = half ? targets.RtLightMaskHalf : targets.RtLightMask;
        var attachments = stackalloc VkRenderingAttachmentInfo[2];
        attachments[0] = new VkRenderingAttachmentInfo
        {
            imageView = mask.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.DontCare,
            storeOp = VkAttachmentStoreOp.Store,
        };
        attachments[1] = new VkRenderingAttachmentInfo
        {
            imageView = lightMask.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.DontCare,
            storeOp = VkAttachmentStoreOp.Store,
        };
        var extent = new VkExtent2D(mask.Width, mask.Height);
        var info = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, extent.width, extent.height),
            layerCount = 1,
            colorAttachmentCount = 2,
            pColorAttachments = attachments,
        };
        api.vkCmdBeginRendering(commands, &info);
        var viewport = new VkViewport(0, 0, extent.width, extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        var push = new Push
        {
            Frame = frameConstants,
            DepthTexture = targets.DepthReadOnlySlot,
            GBufferTexture = targets.GBufferSlot,
            Soft = half ? 0u : 1u,
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(Push), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdEndRendering(commands);
    }

    public void Finish(FrameLoop frameLoop, SceneTargets targets)
    {
        if (!prepared)
            return;
        prepared = false;
        ToSampled(frameLoop, half ? targets.RtShadowMaskHalf : targets.RtShadowMask);
        ToSampled(frameLoop, half ? targets.RtLightMaskHalf : targets.RtLightMask);
        if (half)
        {
            targets.RtShadowMaskHalfLayout = VkImageLayout.ShaderReadOnlyOptimal;
            targets.RtLightMaskHalfLayout = VkImageLayout.ShaderReadOnlyOptimal;
        }
        else
        {
            targets.RtShadowMaskLayout = VkImageLayout.ShaderReadOnlyOptimal;
            targets.RtLightMaskLayout = VkImageLayout.ShaderReadOnlyOptimal;
        }
        Slot = half ? targets.RtShadowMaskHalfSlot : targets.RtShadowMaskSlot;
        LightSlot = half ? targets.RtLightMaskHalfSlot : targets.RtLightMaskSlot;
        ValidForNextFrame = true;
    }

    private static void ToAttachment(FrameLoop frameLoop, GpuImage image, VkImageLayout layout)
    {
        var undefined = layout == VkImageLayout.Undefined;
        frameLoop.Barrier(image.Handle, image.FullRange,
            undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.FragmentShader,
            undefined ? VkAccessFlags2.None : VkAccessFlags2.ShaderSampledRead,
            layout,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkImageLayout.ColorAttachmentOptimal);
    }

    private static void ToSampled(FrameLoop frameLoop, GpuImage image) =>
        frameLoop.Barrier(image.Handle, image.FullRange,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkImageLayout.ShaderReadOnlyOptimal);

    public void Dispose()
    {
        var api = context.Device.Api;
        var handle = pipeline;
        context.Release(() => api.vkDestroyPipeline(handle, null));
    }
}
