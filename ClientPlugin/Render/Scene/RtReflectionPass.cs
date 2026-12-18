using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Phase 6: ray-traced reflections (Scene/RtReflections.slang), one reflection ray per glossy pixel after the opaque
// pass; the same frame's composite blends it over the probe reflection. Only created on ray-tracing devices.
internal sealed unsafe class RtReflectionPass : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public ulong Frame;
        public uint DepthTexture;
        public uint GBufferTexture;
        public uint ShadowRays;
        public float MinGloss;
    }

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;

    public RtReflectionPass(GpuContext context)
    {
        this.context = context;
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.RtReflections.Code.ToArray(),
            VertexEntry = ShaderBytecode.RtReflections.VertexMain,
            FragmentEntry = ShaderBytecode.RtReflections.FragmentMain,
            ColorFormats = [SceneTargets.RtReflectionFormat],
            DepthFormat = VkFormat.Undefined,
            DepthTest = false,
            DepthWrite = false,
            CullMode = VkCullModeFlags.None,
            Topology = VkPrimitiveTopology.TriangleList,
        }.Build(context, "rt-reflections");
    }

    // The bindless slot the composite reads this frame for a quality level (0 = none).
    public static uint SlotFor(SceneTargets targets, int quality) =>
        quality <= 0 || targets.RtReflections == null ? 0u
        : quality <= 2 ? targets.RtReflectionsHalfSlot : targets.RtReflectionsSlot;

    // After the opaque pass (depth + G-buffer readable). quality: 1 low (half resolution, gloss >= 0.85 only),
    // 2 medium (half resolution), 3 high (full resolution + a shadow ray at each hit). Measured at 4K: full
    // resolution 6.3 ms, so the default (Medium) traces a quarter of the rays.
    // Prepare / Draw / Finish: see RtShadowMaskPass.Prepare.
    public bool Prepare(FrameLoop frameLoop, SceneTargets targets, ulong frameConstants, int level)
    {
        prepared = level > 0 && frameConstants != 0 && targets.RtReflections != null &&
                   targets.DepthLayout == VkImageLayout.DepthReadOnlyOptimal &&
                   targets.GBufferLayout == VkImageLayout.ShaderReadOnlyOptimal;
        if (!prepared)
            return false;
        quality = level;
        half = level <= 2;
        var image = half ? targets.RtReflectionsHalf : targets.RtReflections;
        var layout = half ? targets.RtReflectionsHalfLayout : targets.RtReflectionsLayout;
        var undefined = layout == VkImageLayout.Undefined;
        frameLoop.Barrier(image.Handle, image.FullRange,
            undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.FragmentShader,
            undefined ? VkAccessFlags2.None : VkAccessFlags2.ShaderSampledRead,
            layout,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkImageLayout.ColorAttachmentOptimal);
        return true;
    }

    private bool prepared, half;
    private int quality;

    public void Draw(VkCommandBuffer commands, SceneTargets targets, ulong frameConstants)
    {
        if (!prepared)
            return;
        var api = context.Device.Api;
        var image = half ? targets.RtReflectionsHalf : targets.RtReflections;
        var attachment = new VkRenderingAttachmentInfo
        {
            imageView = image.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.DontCare,
            storeOp = VkAttachmentStoreOp.Store,
        };
        var extent = new VkExtent2D(image.Width, image.Height);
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
        var push = new Push
        {
            Frame = frameConstants,
            DepthTexture = targets.DepthReadOnlySlot,
            GBufferTexture = targets.GBufferSlot,
            ShadowRays = quality >= 3 ? 1u : 0u,
            MinGloss = quality == 1 ? 0.85f : quality == 2 ? 0.78f : 0.72f,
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
        var image = half ? targets.RtReflectionsHalf : targets.RtReflections;
        frameLoop.Barrier(image.Handle, image.FullRange,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkImageLayout.ShaderReadOnlyOptimal);
        if (half)
            targets.RtReflectionsHalfLayout = VkImageLayout.ShaderReadOnlyOptimal;
        else
            targets.RtReflectionsLayout = VkImageLayout.ShaderReadOnlyOptimal;
    }

    public void Dispose()
    {
        var api = context.Device.Api;
        var handle = pipeline;
        context.Release(() => api.vkDestroyPipeline(handle, null));
    }
}
