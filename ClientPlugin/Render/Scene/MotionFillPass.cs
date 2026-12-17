using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Bakes a complete NDC motion-vector texture at scene resolution for FSR. Model pixels keep their written motion
// (without projection jitter); all other pixels are camera-reprojected from depth. FSR reads the texture directly,
// so it must not contain the -100 "unset" sentinel used by the TAA shader.
internal sealed unsafe class MotionFillPass : IDisposable
{
    private const VkFormat Format = VkFormat.R16G16Sfloat;

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public uint DepthTexture;
        public uint VelocityTexture;
        public ulong Frame;
        public float DeadzonePixels;
    }

    // Sub-pixel depth/jitter reprojection noise makes FSR reject the history and shimmer on block seams.
    private static readonly float DeadzonePixels =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_FSR_MOTION_DEADZONE"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var deadzone)
            ? Math.Clamp(deadzone, 0f, 4f)
            : 0.25f;

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    private GpuImage target;
    private uint slot;
    private VkExtent2D extent;
    private VkImageLayout layout = VkImageLayout.Undefined;

    public uint Slot => slot;
    public GpuImage Image => target;

    public MotionFillPass(GpuContext context)
    {
        this.context = context;
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.MotionFill.Code.ToArray(),
            VertexEntry = ShaderBytecode.MotionFill.VertexMain,
            FragmentEntry = ShaderBytecode.MotionFill.FragmentMain,
            ColorFormats = [Format],
        }.Build(context, "motion-fill");
    }

    public uint Record(VkCommandBuffer commands, SceneTargets targets, VkExtent2D size, ulong frameConstants)
    {
        EnsureSize(size);
        Transition(commands, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);

        var api = context.Device.Api;
        var attachment = new VkRenderingAttachmentInfo
        {
            imageView = target.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.DontCare,
            storeOp = VkAttachmentStoreOp.Store,
        };
        var renderingInfo = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, size.width, size.height),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &attachment,
        };
        api.vkCmdBeginRendering(commands, &renderingInfo);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);

        var viewport = new VkViewport(0, 0, size.width, size.height, 0, 1);
        var scissor = new VkRect2D(0, 0, size.width, size.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);

        var push = new PushConstants
        {
            DepthTexture = targets.DepthSlot,
            VelocityTexture = targets.VelocitySlot,
            Frame = frameConstants,
            DeadzonePixels = DeadzonePixels,
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdEndRendering(commands);

        // Consumed by AMD FSR's compute passes.
        Transition(commands, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead);
        return slot;
    }

    private void EnsureSize(VkExtent2D size)
    {
        if (target != null && extent.width == size.width && extent.height == size.height)
            return;

        if (target != null)
        {
            // Bindless descriptors and in-flight frames may still reference the old image; the upscaling preset can
            // change at any time, so drain once before freeing it (a GPUVM fault was observed without this).
            context.Device.Api.vkDeviceWaitIdle();
            target.Dispose();
        }
        if (target != null)
            context.Bindless.FreeTextureSlot(slot);

        extent = size;
        target = GpuImage.Create2D(context, size.width, size.height, 1, 1, Format,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        slot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(slot, target.View);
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
        var api = context.Device.Api;
        var handle = pipeline;
        context.Release(() => api.vkDestroyPipeline(handle, null));
        target?.Dispose();
        if (target != null)
            context.Bindless.FreeTextureSlot(slot);
        target = null;
    }
}
