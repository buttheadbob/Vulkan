using System;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Render targets of the 3D scene: HDR color and reverse-Z depth. Kept separate from the swapchain so the scene
// can later render at a lower internal resolution (FSR) and go through post-processing.
internal sealed class SceneTargets : IDisposable
{
    public const VkFormat ColorFormat = VkFormat.R16G16B16A16Sfloat;
    public const VkFormat DepthFormat = VkFormat.D32Sfloat;
    public const VkFormat OitAccumFormat = VkFormat.R16G16B16A16Sfloat;
    public const VkFormat OitRevealFormat = VkFormat.R16Sfloat;
    // Revealage of glass/transparent models only (the first OIT pass): lets the resolve separate glass coverage
    // (the temporal upscaler keeps its history there) from particles/billboards (reactive, no usable motion).
    public const VkFormat GlassRevealFormat = VkFormat.R8Unorm;
    public const VkFormat GBufferFormat = VkFormat.R16G16B16A16Sfloat;
    // Screen-space motion (NDC delta, current - previous) written by models for TAA; cleared to VelocityUnset
    // (other geometry is reprojected from depth and the camera). Only allocated while TAA is on: the main scene
    // pass then binds it as the fourth colour attachment, otherwise that attachment has no view.
    public const VkFormat VelocityFormat = VkFormat.R16G16Sfloat;
    public const float VelocityUnset = -100f;

    // Colour attachments of the main scene pass (probe faces use the first three only).
    public static readonly VkFormat[] MainColorFormats = [ColorFormat, GBufferFormat, GBufferFormat, VelocityFormat];
    public static readonly VkPipelineColorBlendAttachmentState NoColorWrite = new() { colorWriteMask = 0 };

    private readonly GpuContext context;

    public GpuImage Color { get; private set; }
    public GpuImage ColorMs { get; private set; }
    public GpuImage Depth { get; private set; }
    public GpuImage DepthMs { get; private set; }
    public GpuImage GBuffer { get; private set; }
    public GpuImage GBufferMs { get; private set; }
    public GpuImage GBuffer2 { get; private set; }
    public GpuImage GBuffer2Ms { get; private set; }
    public GpuImage OitAccum { get; private set; }
    // TAA motion vectors (single-sample scenes only; MSAA scenes run without TAA).
    public GpuImage Velocity { get; private set; }
    public uint VelocitySlot { get; private set; }
    public VkImageLayout VelocityLayout = VkImageLayout.Undefined;
    public GpuImage OitReveal { get; private set; }
    public GpuImage GlassReveal { get; private set; }
    // Nearest glass (transparent model) depth, rendered only on frames with glass decals (stock "DsTheSecondLayer").
    public GpuImage GlassDepth { get; private set; }
    public uint GlassDepthSlot { get; private set; }
    public VkImageLayout GlassDepthLayout = VkImageLayout.Undefined;
    // Ray-traced sun mask (r visibility, g view depth), written after the opaque pass for the next frame.
    public const VkFormat RtShadowMaskFormat = VkFormat.R16G16Sfloat;
    public GpuImage RtShadowMask { get; private set; }
    public uint RtShadowMaskSlot { get; private set; }
    public VkImageLayout RtShadowMaskLayout = VkImageLayout.Undefined;
    // Ray-traced light shadows (one shadow-casting light per channel), same resolution as the matching sun mask.
    public const VkFormat RtLightMaskFormat = VkFormat.R16G16B16A16Unorm; // 64 light bits, 16 per channel (exact in Unorm)
    public GpuImage RtLightMask { get; private set; }
    public GpuImage RtLightMaskHalf { get; private set; }
    public uint RtLightMaskSlot { get; private set; }
    public uint RtLightMaskHalfSlot { get; private set; }
    public VkImageLayout RtLightMaskLayout = VkImageLayout.Undefined;
    public VkImageLayout RtLightMaskHalfLayout = VkImageLayout.Undefined;
    // Ray-traced reflections (rgb radiance, a = 1 where traced), full and half resolution.
    public const VkFormat RtReflectionFormat = VkFormat.R16G16B16A16Sfloat;
    public GpuImage RtReflections { get; private set; }
    public GpuImage RtReflectionsHalf { get; private set; }
    public uint RtReflectionsSlot { get; private set; }
    public uint RtReflectionsHalfSlot { get; private set; }
    public VkImageLayout RtReflectionsLayout = VkImageLayout.Undefined;
    public VkImageLayout RtReflectionsHalfLayout = VkImageLayout.Undefined;

    // Ray-traced GI (Scene/RtGi.slang): RGBA16F targets in two ping-pong pairs, written alternately (one is the history
    // and the next frame's forward-pass input while the other is written): indices 0/1 half resolution, 2/3 quarter.
    public const VkFormat RtGiFormat = VkFormat.R16G16B16A16Sfloat;
    public GpuImage[] RtGi { get; } = new GpuImage[4];
    public uint[] RtGiSlot { get; } = new uint[4];
    public VkImageLayout[] RtGiLayout { get; } =
        [VkImageLayout.Undefined, VkImageLayout.Undefined, VkImageLayout.Undefined, VkImageLayout.Undefined];

    // Half-resolution variant (Medium: a quarter of the rays).
    public GpuImage RtShadowMaskHalf { get; private set; }
    public uint RtShadowMaskHalfSlot { get; private set; }
    public VkImageLayout RtShadowMaskHalfLayout = VkImageLayout.Undefined;
    public uint ColorSlot { get; private set; }
    public uint DepthSlot { get; private set; }
    // The same depth in DepthReadOnlyOptimal: readable while it is also the (read-only) depth attachment.
    public uint DepthReadOnlySlot { get; private set; }
    public uint GBufferSlot { get; private set; }
    public uint GBuffer2Slot { get; private set; }
    public uint OitAccumSlot { get; private set; }
    public uint OitRevealSlot { get; private set; }
    public uint GlassRevealSlot { get; private set; }
    public VkExtent2D Extent { get; private set; }
    public VkSampleCountFlags Samples { get; private set; } = VkSampleCountFlags.Count1;

    // Layouts the targets were left in by the last frame (Undefined after creation)
    public VkImageLayout ColorLayout = VkImageLayout.Undefined;
    public VkImageLayout DepthLayout = VkImageLayout.Undefined;
    public VkImageLayout GBufferLayout = VkImageLayout.Undefined;
    public VkImageLayout GBuffer2Layout = VkImageLayout.Undefined;
    public VkImageLayout OitAccumLayout = VkImageLayout.Undefined;
    public VkImageLayout OitRevealLayout = VkImageLayout.Undefined;
    public VkImageLayout GlassRevealLayout = VkImageLayout.Undefined;

    public SceneTargets(GpuContext context)
    {
        this.context = context;
    }

    // (Re)creates the targets if the size changed. Old images and slots are released once no frame uses them.
    public void EnsureSize(uint width, uint height, VkSampleCountFlags samples)
    {
        if (Color != null && Extent.width == width && Extent.height == height && Samples == samples)
            return;

        Release();

        Extent = new VkExtent2D(width, height);
        Samples = samples;
        Color = GpuImage.Create2D(context, width, height, 1, 1, ColorFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled | VkImageUsageFlags.Storage | VkImageUsageFlags.TransferSrc);
        Depth = GpuImage.Create2D(context, width, height, 1, 1, DepthFormat,
            VkImageUsageFlags.DepthStencilAttachment | VkImageUsageFlags.Sampled);
        GBuffer = GpuImage.Create2D(context, width, height, 1, 1, GBufferFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        GBuffer2 = GpuImage.Create2D(context, width, height, 1, 1, GBufferFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        if (samples != VkSampleCountFlags.Count1)
        {
            ColorMs = GpuImage.Create2D(context, width, height, 1, 1, ColorFormat,
                VkImageUsageFlags.ColorAttachment, samples: samples);
            DepthMs = GpuImage.Create2D(context, width, height, 1, 1, DepthFormat,
                VkImageUsageFlags.DepthStencilAttachment, samples: samples);
            GBufferMs = GpuImage.Create2D(context, width, height, 1, 1, GBufferFormat,
                VkImageUsageFlags.ColorAttachment, samples: samples);
            GBuffer2Ms = GpuImage.Create2D(context, width, height, 1, 1, GBufferFormat,
                VkImageUsageFlags.ColorAttachment, samples: samples);
        }
        if (samples == VkSampleCountFlags.Count1)
        {
            Velocity = GpuImage.Create2D(context, width, height, 1, 1, VelocityFormat,
                VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
            VelocitySlot = context.Bindless.AllocateTextureSlot();
            context.Bindless.WriteTexture(VelocitySlot, Velocity.View);
            VelocityLayout = VkImageLayout.Undefined;
        }
        OitAccum = GpuImage.Create2D(context, width, height, 1, 1, OitAccumFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        OitReveal = GpuImage.Create2D(context, width, height, 1, 1, OitRevealFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        GlassReveal = GpuImage.Create2D(context, width, height, 1, 1, GlassRevealFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);

        GlassDepth = GpuImage.Create2D(context, width, height, 1, 1, DepthFormat,
            VkImageUsageFlags.DepthStencilAttachment | VkImageUsageFlags.Sampled);
        GlassDepthSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(GlassDepthSlot, GlassDepth.View);
        GlassDepthLayout = VkImageLayout.Undefined;
        RtShadowMask = GpuImage.Create2D(context, width, height, 1, 1, RtShadowMaskFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        RtShadowMaskSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(RtShadowMaskSlot, RtShadowMask.View);
        RtShadowMaskLayout = VkImageLayout.Undefined;
        RtShadowMaskHalf = GpuImage.Create2D(context, Math.Max(width / 2, 1u), Math.Max(height / 2, 1u), 1, 1,
            RtShadowMaskFormat, VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        RtShadowMaskHalfSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(RtShadowMaskHalfSlot, RtShadowMaskHalf.View);
        RtShadowMaskHalfLayout = VkImageLayout.Undefined;
        RtLightMask = GpuImage.Create2D(context, width, height, 1, 1, RtLightMaskFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        RtLightMaskSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(RtLightMaskSlot, RtLightMask.View);
        RtLightMaskLayout = VkImageLayout.Undefined;
        RtLightMaskHalf = GpuImage.Create2D(context, Math.Max(width / 2, 1u), Math.Max(height / 2, 1u), 1, 1,
            RtLightMaskFormat, VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        RtLightMaskHalfSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(RtLightMaskHalfSlot, RtLightMaskHalf.View);
        RtLightMaskHalfLayout = VkImageLayout.Undefined;
        RtReflections = GpuImage.Create2D(context, width, height, 1, 1, RtReflectionFormat,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        RtReflectionsSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(RtReflectionsSlot, RtReflections.View);
        RtReflectionsLayout = VkImageLayout.Undefined;
        RtReflectionsHalf = GpuImage.Create2D(context, Math.Max(width / 2, 1u), Math.Max(height / 2, 1u), 1, 1,
            RtReflectionFormat, VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        RtReflectionsHalfSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(RtReflectionsHalfSlot, RtReflectionsHalf.View);
        RtReflectionsHalfLayout = VkImageLayout.Undefined;
        for (var i = 0; i < 4; i++)
        {
            var divisor = i < 2 ? 2u : 4u;
            RtGi[i] = GpuImage.Create2D(context, Math.Max(width / divisor, 1u), Math.Max(height / divisor, 1u), 1, 1, RtGiFormat,
                VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
            RtGiSlot[i] = context.Bindless.AllocateTextureSlot();
            context.Bindless.WriteTexture(RtGiSlot[i], RtGi[i].View);
            RtGiLayout[i] = VkImageLayout.Undefined;
        }

        ColorSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(ColorSlot, Color.View);
        DepthSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(DepthSlot, Depth.View);
        DepthReadOnlySlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(DepthReadOnlySlot, Depth.View, VkImageLayout.DepthReadOnlyOptimal);
        GBufferSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(GBufferSlot, GBuffer.View);
        GBuffer2Slot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(GBuffer2Slot, GBuffer2.View);
        OitAccumSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(OitAccumSlot, OitAccum.View);
        OitRevealSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(OitRevealSlot, OitReveal.View);
        GlassRevealSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(GlassRevealSlot, GlassReveal.View);

        ColorLayout = VkImageLayout.Undefined;
        DepthLayout = VkImageLayout.Undefined;
        GBufferLayout = VkImageLayout.Undefined;
        GBuffer2Layout = VkImageLayout.Undefined;
        OitAccumLayout = VkImageLayout.Undefined;
        OitRevealLayout = VkImageLayout.Undefined;
        GlassRevealLayout = VkImageLayout.Undefined;
    }

    private void Release()
    {
        if (Color == null)
            return;

        Color.Dispose();
        ColorMs?.Dispose();
        Depth.Dispose();
        DepthMs?.Dispose();
        GBuffer.Dispose();
        GBufferMs?.Dispose();
        GBuffer2.Dispose();
        GBuffer2Ms?.Dispose();
        OitAccum.Dispose();
        OitReveal.Dispose();
        GlassReveal.Dispose();
        GlassDepth?.Dispose();
        if (GlassDepth != null)
            context.Bindless.FreeTextureSlot(GlassDepthSlot);
        GlassDepth = null;
        RtShadowMask?.Dispose();
        if (RtShadowMask != null)
            context.Bindless.FreeTextureSlot(RtShadowMaskSlot);
        RtShadowMask = null;
        RtShadowMaskHalf?.Dispose();
        if (RtShadowMaskHalf != null)
            context.Bindless.FreeTextureSlot(RtShadowMaskHalfSlot);
        RtShadowMaskHalf = null;
        for (var i = 0; i < 4; i++)
        {
            if (RtGi[i] == null)
                continue;
            RtGi[i].Dispose();
            context.Bindless.FreeTextureSlot(RtGiSlot[i]);
            RtGi[i] = null;
        }
        if (RtReflections != null)
        {
            RtReflections.Dispose();
            RtReflectionsHalf.Dispose();
            context.Bindless.FreeTextureSlot(RtReflectionsSlot);
            context.Bindless.FreeTextureSlot(RtReflectionsHalfSlot);
            RtReflections = null;
            RtReflectionsHalf = null;
        }
        if (RtLightMask != null)
        {
            RtLightMask.Dispose();
            RtLightMaskHalf.Dispose();
            context.Bindless.FreeTextureSlot(RtLightMaskSlot);
            context.Bindless.FreeTextureSlot(RtLightMaskHalfSlot);
            RtLightMask = null;
            RtLightMaskHalf = null;
        }
        if (Velocity != null)
        {
            Velocity.Dispose();
            context.Bindless.FreeTextureSlot(VelocitySlot);
            Velocity = null;
            VelocitySlot = 0;
        }
        context.Bindless.FreeTextureSlot(ColorSlot);
        context.Bindless.FreeTextureSlot(DepthSlot);
        context.Bindless.FreeTextureSlot(DepthReadOnlySlot);
        context.Bindless.FreeTextureSlot(GBufferSlot);
        context.Bindless.FreeTextureSlot(GBuffer2Slot);
        context.Bindless.FreeTextureSlot(OitAccumSlot);
        context.Bindless.FreeTextureSlot(OitRevealSlot);
        context.Bindless.FreeTextureSlot(GlassRevealSlot);
        Color = null;
        ColorMs = null;
        Depth = null;
        DepthMs = null;
        GBuffer = null;
        GBufferMs = null;
        GBuffer2 = null;
        GBuffer2Ms = null;
        OitAccum = null;
        OitReveal = null;
        GlassReveal = null;
    }

    public void Dispose() => Release();
}
