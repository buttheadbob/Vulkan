using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// HDR10 output (Shaders/Post/HdrOutput.slang): the frame is rendered into a linear RGBA16F display image (scene, LDR
// billboards, highlights and the game UI, paper white = 1.0); this pass converts it to BT.2020 PQ in the swapchain.
internal sealed unsafe class HdrOutputPass : IDisposable
{
    public const VkFormat DisplayFormat = VkFormat.R16G16B16A16Sfloat;

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public uint Source;
        public float PaperWhite;
        public float Peak;
        public float Pad;
    }

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    private GpuImage display;
    private uint displaySlot;

    public HdrOutputPass(GpuContext context, VkFormat swapchainFormat)
    {
        this.context = context;
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.HdrOutput.Code.ToArray(),
            VertexEntry = ShaderBytecode.HdrOutput.VertexMain,
            FragmentEntry = ShaderBytecode.HdrOutput.FragmentMain,
            ColorFormats = [swapchainFormat],
            DepthFormat = VkFormat.Undefined,
            Topology = VkPrimitiveTopology.TriangleList,
            CullMode = VkCullModeFlags.None,
            DepthTest = false,
            DepthWrite = false,
            Samples = VkSampleCountFlags.Count1,
        }.Build(context, "hdr output");
    }

    // The display image for this extent (recreated on resize; its old content is discarded).
    public GpuImage Display(VkExtent2D extent)
    {
        if (display != null && display.Width == extent.width && display.Height == extent.height)
            return display;
        if (display != null)
        {
            var old = display;
            var oldSlot = displaySlot;
            context.Release(() =>
            {
                old.Dispose();
                context.Bindless.FreeTextureSlot(oldSlot);
            });
        }
        display = GpuImage.Create2D(context, extent.width, extent.height, 1, 1, DisplayFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferSrc);
        displaySlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(displaySlot, display.View);
        return display;
    }

    // The display image is in ColorAttachmentOptimal (end of the frame's passes); the swapchain image is acquired.
    public void Record(VkCommandBuffer commands, FrameLoop frameLoop, VkExtent2D extent)
    {
        var api = context.Device.Api;
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
        frameLoop.Barrier(display.Handle, range,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkImageLayout.ShaderReadOnlyOptimal);
        frameLoop.Barrier(frameLoop.SwapchainImage, range,
            VkPipelineStageFlags2.AllCommands, VkAccessFlags2.None, VkImageLayout.Undefined,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal);

        var attachment = new VkRenderingAttachmentInfo
        {
            imageView = frameLoop.SwapchainView,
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
            Source = displaySlot,
            PaperWhite = Math.Clamp(Config.Current.HdrPaperWhite, 80f, 400f),
            Peak = Math.Clamp(Config.Current.HdrPeak, 400f, 10000f),
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdEndRendering(commands);
    }

    public void Dispose()
    {
        display?.Dispose();
        if (displaySlot != 0)
            context.Bindless.FreeTextureSlot(displaySlot);
        var handle = pipeline;
        context.Release(() => context.Device.Api.vkDestroyPipeline(handle, null));
    }
}
