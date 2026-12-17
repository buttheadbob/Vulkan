using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// B1 post-processing split:
// - RecordResolve: linear HDR scene resolve (IBL/SSR, SSAO, contact shadows, fog, volumetric, OIT) and the OIT
//   reactive mask. TAA/upscaling runs on this target before tonemapping.
// - RecordTonemap: bloom, exposure, tonemapping, stock grading and HDR output expansion into the display target.
// The display target is then copied to the backbuffer by FXAA.
internal sealed unsafe class CompositePass : IDisposable
{
    private const VkFormat HdrFormat = VkFormat.R16G16B16A16Sfloat;
    private const VkFormat ReactiveFormat = VkFormat.R8Unorm;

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
    private readonly VkPipeline resolvePipeline;
    private readonly VkPipeline tonemapPipeline;

    // Linear HDR resolve (scene resolution), sampled by TAA or directly by the tonemap pass.
    private GpuImage resolveTarget;
    private uint resolveSlot;
    private GpuImage reactiveTarget;
    private uint reactiveSlot;
    private GpuImage transparencyTarget; // glass coverage (FSR transparency & composition mask)
    private uint transparencySlot;
    private VkImageLayout transparencyLayout = VkImageLayout.Undefined;
    private VkExtent2D resolveExtent;
    private VkImageLayout resolveLayout = VkImageLayout.Undefined;
    private VkImageLayout reactiveLayout = VkImageLayout.Undefined;

    // Tonemapped display target (backbuffer resolution), copied to the backbuffer by FXAA.
    private GpuImage target;
    private uint targetSlot;
    private VkExtent2D extent;
    private VkImageLayout targetLayout = VkImageLayout.Undefined;

    public uint ResolveSlot => resolveSlot;
    public uint ReactiveSlot => reactiveSlot;
    public uint SourceSlot => targetSlot;

    public GpuImage ResolveImage => resolveTarget;
    public GpuImage ReactiveImage => reactiveTarget;
    public GpuImage TransparencyImage => transparencyTarget;

    public CompositePass(GpuContext context, bool hdr = false)
    {
        this.context = context;
        this.hdr = hdr;
        Format = FormatFor(hdr);
        resolvePipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Composite.Code.ToArray(),
            VertexEntry = ShaderBytecode.Composite.VertexMain,
            FragmentEntry = ShaderBytecode.Composite.ResolveMain,
            ColorFormats = [HdrFormat, ReactiveFormat, ReactiveFormat],
        }.Build(context, "composite-resolve");
        tonemapPipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Composite.Code.ToArray(),
            VertexEntry = ShaderBytecode.Composite.VertexMain,
            FragmentEntry = ShaderBytecode.Composite.TonemapMain,
            ColorFormats = [Format],
        }.Build(context, "composite-tonemap");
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

    // Resolves the scene into linear HDR + reactive mask; returns the bindless slot of the HDR colour.
    public uint RecordResolve(VkCommandBuffer commands, SceneTargets targets, VkExtent2D size, ulong frameConstants,
        uint exposureTexture, uint shadowMap, uint shadowDebug)
    {
        EnsureResolveSize(size);

        Transition(commands, resolveTarget, ref resolveLayout, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
        Transition(commands, reactiveTarget, ref reactiveLayout, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
        Transition(commands, transparencyTarget, ref transparencyLayout, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);

        var api = context.Device.Api;
        var attachments = stackalloc VkRenderingAttachmentInfo[3];
        attachments[0] = new VkRenderingAttachmentInfo
        {
            imageView = resolveTarget.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.DontCare,
            storeOp = VkAttachmentStoreOp.Store,
        };
        attachments[1] = new VkRenderingAttachmentInfo
        {
            imageView = reactiveTarget.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.DontCare,
            storeOp = VkAttachmentStoreOp.Store,
        };
        attachments[2] = new VkRenderingAttachmentInfo
        {
            imageView = transparencyTarget.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.DontCare,
            storeOp = VkAttachmentStoreOp.Store,
        };
        var renderingInfo = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, size.width, size.height),
            layerCount = 1,
            colorAttachmentCount = 3,
            pColorAttachments = attachments,
        };
        api.vkCmdBeginRendering(commands, &renderingInfo);

        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, resolvePipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);

        var viewport = new VkViewport(0, 0, size.width, size.height, 0, 1);
        var scissor = new VkRect2D(0, 0, size.width, size.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);

        var push = new PushConstants
        {
            SceneTexture = targets.ColorSlot,
            OitAccum = targets.OitAccumSlot,
            OitReveal = targets.OitRevealSlot,
            ExposureTexture = exposureTexture,
            BloomTexture = targets.GlassRevealSlot, // resolve: glass-only revealage (see glassRevealTexture())
            ShadowMap = shadowMap,
            ShadowDebug = shadowDebug,
            DepthTexture = targets.DepthSlot,
            GBufferTexture = targets.GBufferSlot,
            GBuffer2Texture = targets.GBuffer2Slot,
            AoTexture = AoTexture,
            VolumetricTexture = VolumetricTexture,
            Frame = frameConstants,
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdEndRendering(commands);

        // Read by the TAA fragment pass or by AMD FSR's compute passes.
        Transition(commands, resolveTarget, ref resolveLayout, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead);
        Transition(commands, reactiveTarget, ref reactiveLayout, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead);
        Transition(commands, transparencyTarget, ref transparencyLayout, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead);
        return resolveSlot;
    }

    // Tonemaps sourceSlot (TAA output or the raw HDR resolve) into the display target read by FXAA.
    // displayReferred: the source is already a display image (FSR's internal debug view); skip bloom/exposure/curve.
    public void RecordTonemap(VkCommandBuffer commands, uint sourceSlot, VkExtent2D size, uint exposureTexture,
        uint bloomTexture, float whitePoint, bool displayReferred = false)
    {
        EnsureTargetSize(size);

        Transition(commands, target, ref targetLayout, VkImageLayout.ColorAttachmentOptimal,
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

        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, tonemapPipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);

        var viewport = new VkViewport(0, 0, size.width, size.height, 0, 1);
        var scissor = new VkRect2D(0, 0, size.width, size.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);

        var push = new PushConstants
        {
            SceneTexture = sourceSlot,
            ExposureTexture = exposureTexture,
            BloomTexture = bloomTexture,
            WhitePoint = whitePoint,
            ShadowDebug = displayReferred ? 2u : 0u, // tonemapMain: 2 = display-referred passthrough
        };
        // Stock post filters from the world's postprocess settings (UpdatePostprocessSettings).
        var post = Postprocess;
        push.Grading0 = new VRageMath.Vector4(post.Contrast, post.Brightness, post.Saturation, post.Vibrance);
        push.BloomMult = post.BloomMult;
        push.Grading1 = new VRageMath.Vector4(post.BrightnessFactorR, post.BrightnessFactorG, post.BrightnessFactorB,
            post.SepiaStrength);
        push.SepiaDark = new VRageMath.Vector4(post.DarkColor, AoSunlitWeight);
        // w: HDR output headroom (peak / paper white; 0 = SDR) - the push block has no room for another field.
        push.SepiaLight = new VRageMath.Vector4(post.LightColor,
            hdr ? Math.Max(Config.Current.HdrPeak / Math.Max(Config.Current.HdrPaperWhite, 1f), 1f) : 0f);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdEndRendering(commands);

        Transition(commands, target, ref targetLayout, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
    }

    private void EnsureResolveSize(VkExtent2D size)
    {
        if (resolveTarget != null && resolveExtent.width == size.width && resolveExtent.height == size.height)
            return;

        resolveTarget?.Dispose();
        reactiveTarget?.Dispose();
        transparencyTarget?.Dispose();
        if (resolveTarget != null)
        {
            context.Bindless.FreeTextureSlot(resolveSlot);
            context.Bindless.FreeTextureSlot(reactiveSlot);
            context.Bindless.FreeTextureSlot(transparencySlot);
        }

        resolveExtent = size;
        resolveTarget = GpuImage.Create2D(context, size.width, size.height, 1, 1, HdrFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        reactiveTarget = GpuImage.Create2D(context, size.width, size.height, 1, 1, ReactiveFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        resolveSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(resolveSlot, resolveTarget.View);
        reactiveSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(reactiveSlot, reactiveTarget.View);
        transparencyTarget = GpuImage.Create2D(context, size.width, size.height, 1, 1, ReactiveFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        transparencySlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(transparencySlot, transparencyTarget.View);
        resolveLayout = VkImageLayout.Undefined;
        reactiveLayout = VkImageLayout.Undefined;
        transparencyLayout = VkImageLayout.Undefined;
    }

    private void EnsureTargetSize(VkExtent2D size)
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

    private void Transition(VkCommandBuffer commands, GpuImage image, ref VkImageLayout layout,
        VkImageLayout newLayout, VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess,
        VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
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
            image = image.Handle,
            subresourceRange = image.FullRange,
        };
        var dependency = new VkDependencyInfo
        {
            imageMemoryBarrierCount = 1,
            pImageMemoryBarriers = &barrier,
        };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
        layout = newLayout;
    }

    public void Dispose()
    {
        var api = context.Device.Api;
        var resolveHandle = resolvePipeline;
        var tonemapHandle = tonemapPipeline;
        context.Release(() =>
        {
            api.vkDestroyPipeline(resolveHandle, null);
            api.vkDestroyPipeline(tonemapHandle, null);
        });
        resolveTarget?.Dispose();
        reactiveTarget?.Dispose();
        transparencyTarget?.Dispose();
        target?.Dispose();
        if (resolveTarget != null)
        {
            context.Bindless.FreeTextureSlot(resolveSlot);
            context.Bindless.FreeTextureSlot(reactiveSlot);
            context.Bindless.FreeTextureSlot(transparencySlot);
        }
        if (target != null)
            context.Bindless.FreeTextureSlot(targetSlot);
        resolveTarget = null;
        reactiveTarget = null;
        transparencyTarget = null;
        target = null;
    }
}
