using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using VRageMath;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Phase 6 volumetric lighting (Shaders/Post/Volumetric.slang): half-resolution sun in-scattering along the view rays,
// shadowed by the cascaded/terrain shadow maps (light shafts). Recorded after the opaque scene (depth sampled) and
// before the composite, which adds it after the stock fog. Setting "Volumetric lighting" (Off/Low/Medium/High).
internal sealed unsafe class VolumetricPass : IDisposable
{
    private const VkFormat Format = VkFormat.R16G16B16A16Sfloat;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PushConstants
    {
        public ulong Frame;
        public uint DepthTexture;
        public uint Steps;
        public float MaxDistance;
        public float Haze;
        public float FogShare;
        public float Anisotropy;
        public float Strength;
        public float Pad;
    }

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    private GpuImage target;
    private VkImageLayout layout = VkImageLayout.Undefined;
    private VkExtent2D extent;

    public VolumetricPass(GpuContext context)
    {
        this.context = context;
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Volumetric.Code.ToArray(),
            VertexEntry = ShaderBytecode.Volumetric.VertexMain,
            FragmentEntry = ShaderBytecode.Volumetric.FragmentMain,
            ColorFormats = [Format],
            DepthFormat = VkFormat.Undefined,
            Topology = VkPrimitiveTopology.TriangleList,
            CullMode = VkCullModeFlags.None,
            DepthTest = false,
            DepthWrite = false,
            Samples = VkSampleCountFlags.Count1,
        }.Build(context, "volumetric");
    }

    // 0 off, 1/2/3 = Low/Medium/High (12/24/48 march steps).
    public int Level { get; set; }

    // VULKAN_VOLUMETRIC_STRENGTH=<x>: test multiplier on top of the setting's strength.
    private static readonly float strengthOverride =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_VOLUMETRIC_STRENGTH"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 1f;

    // Bindless slot of the in-scattering target (only valid on frames where Record returned true).
    public uint Slot { get; private set; }

    // Returns false when nothing was recorded this frame; the composite must then not apply AO (the target
    // would hold an older frame's result, or be undefined right after a resize).
    public bool Record(VkCommandBuffer commands, SceneTargets targets, CameraState camera, ulong frameConstants)
    {
        if (Level <= 0 || frameConstants == 0 || !camera.HasValue)
            return false;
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
            Steps = 12u << (Level - 1),
            MaxDistance = 200f,
            Haze = 2.0e-4f,      // clear-air Mie haze at sea level (visibility tens of km)
            FogShare = 0.5f,
            Anisotropy = 0.6f,
            Strength = Config.Current.VolumetricStrength * strengthOverride,
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdEndRendering(commands);

        Transition(commands, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
        return true;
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
