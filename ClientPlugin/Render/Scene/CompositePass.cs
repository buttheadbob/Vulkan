using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Tonemaps the HDR scene into the tonemapped target. The FXAA pass then resolves that target onto
// the backbuffer, so post AA runs on LDR values like the stock renderer's tonemapping/FXAA chain.
internal sealed unsafe class CompositePass : IDisposable
{
    // SDR: tonemapped 8-bit sRGB. HDR output: RGBA16F, highlights above paper white (1.0).
    public static VkFormat FormatFor(bool hdr) => hdr ? VkFormat.R16G16B16A16Sfloat : VkFormat.R8G8B8A8Srgb;
    private readonly VkFormat Format;
    private readonly bool hdr;

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public uint SceneTexture;
        public uint OitAccum;
        public uint OitReveal;
        public uint ExposureTexture;
        public uint BloomTexture;
        public uint ShadowMap;
        public uint ShadowDebug;
        public uint DepthTexture;
        public uint GBufferTexture;
        public uint GBuffer2Texture;
        public float WhitePoint;
        public uint AoTexture;
        public ulong Frame;
        public VRageMath.Vector4 Grading0;   // contrast, brightness, saturation, vibrance
        public VRageMath.Vector4 Grading1;   // brightness factor RGB, sepia strength
        public VRageMath.Vector4 SepiaDark;
        public VRageMath.Vector4 SepiaLight;
        public float BloomMult;
        public uint VolumetricTexture; // last field: the push block is exactly 128 bytes (the layout's limit)
    }

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;

    private GpuImage target;
    private uint targetSlot;
    private VkExtent2D extent;
    private VkImageLayout targetLayout = VkImageLayout.Undefined;

    public uint SourceSlot => targetSlot;

    public CompositePass(GpuContext context, bool hdr = false)
    {
        this.context = context;
        this.hdr = hdr;
        Format = FormatFor(hdr);
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Composite.Code.ToArray(),
            VertexEntry = ShaderBytecode.Composite.VertexMain,
            FragmentEntry = ShaderBytecode.Composite.FragmentMain,
            ColorFormats = [Format],
        }.Build(context, "composite");
    }

    // Half-resolution SSAO slot for this frame (0 = none).
    public uint AoTexture { get; set; }

    // Share of the AO applied to sunlit pixels (shadowed pixels always get all of it). Stock applies the AO fully to
    // the sun too (Environment.sbc AODirLight = AOIndirectLight = 1; LightDir.hlsl); measured against stock DX11
    // captures 2026-10-31 (deck/hull/grass). VULKAN_AO_SUNLIT=<x> test override (former value 0.35).
    public static float AoSunlitWeight =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_AO_SUNLIT"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var weight) ? weight : 1f;

    // Half-resolution volumetric in-scattering slot for this frame (0 = none).
    public uint VolumetricTexture { get; set; }

    // The world's postprocess settings for this frame (grading filters).
    public VRageRender.MyPostprocessSettings.Layout Postprocess { get; set; } = VRageRender.MyPostprocessSettings.Default.Data;

    public void Record(VkCommandBuffer commands, SceneTargets targets, VkExtent2D backbuffer,
        ulong frameConstants, uint exposureTexture, uint bloomTexture, uint shadowMap, uint shadowDebug,
        float whitePoint)
    {
        EnsureSize(backbuffer);

        Transition(commands, targetLayout, VkImageLayout.ColorAttachmentOptimal,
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
            renderArea = new VkRect2D(0, 0, extent.width, extent.height),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &attachment,
        };
        api.vkCmdBeginRendering(commands, &renderingInfo);

        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);

        var viewport = new VkViewport(0, 0, extent.width, extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);

        var push = new PushConstants
        {
            SceneTexture = targets.ColorSlot,
            OitAccum = targets.OitAccumSlot,
            OitReveal = targets.OitRevealSlot,
            ExposureTexture = exposureTexture,
            BloomTexture = bloomTexture,
            ShadowMap = shadowMap,
            ShadowDebug = shadowDebug,
            DepthTexture = targets.DepthSlot,
            GBufferTexture = targets.GBufferSlot,
            GBuffer2Texture = targets.GBuffer2Slot,
            WhitePoint = whitePoint,
            AoTexture = AoTexture,
            VolumetricTexture = VolumetricTexture,
            Frame = frameConstants,
        };
        // Stock post filters from the world's postprocess settings (UpdatePostprocessSettings).
        var post = Postprocess;
        push.Grading0 = new VRageMath.Vector4(post.Contrast, post.Brightness, post.Saturation, post.Vibrance);
        push.BloomMult = post.BloomMult;
        push.Grading1 = new VRageMath.Vector4(post.BrightnessFactorR, post.BrightnessFactorG, post.BrightnessFactorB,
            post.SepiaStrength);
        // w: how much of the AO applies to sunlit pixels (the push block has no room for another field).
        push.SepiaDark = new VRageMath.Vector4(post.DarkColor, AoSunlitWeight);
        // w: HDR output headroom (peak / paper white; 0 = SDR) - the push block has no room for another field.
        push.SepiaLight = new VRageMath.Vector4(post.LightColor,
            hdr ? Math.Max(Config.Current.HdrPeak / Math.Max(Config.Current.HdrPaperWhite, 1f), 1f) : 0f);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0, (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdEndRendering(commands);

        Transition(commands, targetLayout, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
    }

    private void EnsureSize(VkExtent2D size)
    {
        if (target != null && extent.width == size.width && extent.height == size.height)
            return;

        target?.Dispose();
        if (target != null)
            context.Bindless.FreeTextureSlot(targetSlot);

        extent = size;
        target = GpuImage.Create2D(context, size.width, size.height, 1, 1, Format,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        targetSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(targetSlot, target.View);
        targetLayout = VkImageLayout.Undefined;
    }

    private void Transition(VkCommandBuffer commands, VkImageLayout oldLayout, VkImageLayout newLayout,
        VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess,
        VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
    {
        if (oldLayout == newLayout)
            return;

        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = oldLayout == VkImageLayout.Undefined ? VkPipelineStageFlags2.None : srcStage,
            srcAccessMask = oldLayout == VkImageLayout.Undefined ? VkAccessFlags2.None : srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
            oldLayout = oldLayout,
            newLayout = newLayout,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
            image = target.Handle,
            subresourceRange = target.FullRange,
        };
        var dependency = new VkDependencyInfo
        {
            imageMemoryBarrierCount = 1,
            pImageMemoryBarriers = &barrier,
        };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
        targetLayout = newLayout;
    }

    public void Dispose()
    {
        var api = context.Device.Api;
        var handle = pipeline;
        context.Release(() => api.vkDestroyPipeline(handle, null));
        target?.Dispose();
        if (target != null)
            context.Bindless.FreeTextureSlot(targetSlot);
        target = null;
    }
}
