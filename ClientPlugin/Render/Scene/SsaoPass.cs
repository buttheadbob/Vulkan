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
    // Optional profiler section boundary between the AO trace and its denoiser (VULKAN_GPU_PROFILE).
    public Action<string> ProfileMark { get; set; }

    private const VkFormat Format = VkFormat.R16G16B16A16Sfloat; // occlusion in rgb (the denoiser filters rgb)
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
        public uint RtRays;
        public float RtRadius;
        public float Power;
        public uint FrameIndex;     // ray-traced AO: low-discrepancy sample sequence position
        public uint Checkerboard;   // ray-traced AO: half of the texels per frame (Post/Ssao.slang)
    }

    // VULKAN_AO_CHECKER=1: ray-traced AO on every other texel per frame. Off by default: 2026-12-17 it saved only
    // 0.09 ms (0.77 -> 0.68) but raised the AO edge noise in a pan by 72 % (short rays, cheap per texel).
    private static readonly bool Checkerboard = Environment.GetEnvironmentVariable("VULKAN_AO_CHECKER") == "1";

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    // The raw AO of this frame; with ray-traced AO the SvgfDenoiser turns it into the texture the composite reads.
    private GpuImage target;
    private uint rawSlot;
    private VkImageLayout layout = VkImageLayout.Undefined;
    private SvgfDenoiser denoiser;
    private bool denoised;
    private uint frameIndex;
    private bool? wasDenoised;
    private VkExtent2D extent;

    public SsaoPass(GpuContext context)
    {
        this.context = context;
        Enabled = Environment.GetEnvironmentVariable("VULKAN_NO_SSAO") != "1";
        pipeline = new GraphicsPipelineBuilder
        {
            // Ray-tracing GPUs use the RAY_TRACING variant (ray-traced AO when RtLevel > 0; same entry points).
            Code = context.Device.RayTracing ? ShaderBytecode.SsaoRt.Code.ToArray() : ShaderBytecode.Ssao.Code.ToArray(),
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

    // AO exponent. Stock HBAO+ uses PowerExponent 4 on its own estimator; with this SSAO estimator 2 matched the
    // stock captures best (deck exact, hull -2, grass closer; 4 made hull/deck darker than stock). VULKAN_AO_POWER=<x>.
    public static float Power =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_AO_POWER"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var power) ? power : 2f;

    // Ray-traced AO level for this frame (0 off = screen-space AO, 1/2/3 = 2/4/8 rays per half-res pixel); only used
    // when the frame constants carry a TLAS.
    public int RtLevel { get; set; }

    // Bindless slot of the AO target (only valid on frames where Record returned true).
    public uint Slot => denoised && denoiser != null ? denoiser.OutputSlot : rawSlot;

    // Returns false when nothing was recorded this frame; the composite must then not apply AO (the target
    // would hold an older frame's result, or be undefined right after a resize).
    public bool Record(VkCommandBuffer commands, FrameLoop frameLoop, SceneTargets targets, CameraState camera,
        ulong frameConstants)
    {
        if (!Enabled || frameConstants == 0 || !camera.HasValue)
            return false;
        EnsureSize(targets.Extent);
        var api = context.Device.Api;
        var rtRays = context.Device.RayTracing && RtLevel > 0 ? (RtLevel >= 3 ? 2u : 1u) : 0u;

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
            // 1/1/2 rays (Low/Medium/High) per half-resolution texel; the denoiser accumulates and filters them.
            RtRays = rtRays,
            FrameIndex = frameIndex++,
            Checkerboard = Checkerboard ? 1u : 0u,
            RtRadius = Radius,
            Power = Power,
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdEndRendering(commands);

        Transition(commands, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
        denoised = false;
        ProfileMark?.Invoke("ssao-trace");
        if (rtRays > 0)
        {
            denoiser ??= new SvgfDenoiser(context, "ssao", iterations: 4);
            if (wasDenoised != true)
                denoiser.Reset();
            denoised = denoiser.Record(commands, frameLoop, targets, frameConstants, rawSlot, extent.width, extent.height,
                2u, alphaMin: 0.06f, sigmaLuma: 4f, maxRadiance: 2f);
        }
        wasDenoised = denoised;
        return true;
    }

    private void EnsureSize(VkExtent2D full)
    {
        var width = Math.Max(1u, full.width / 2);
        var height = Math.Max(1u, full.height / 2);
        if (target != null && extent.width == width && extent.height == height)
            return;

        target?.Dispose();
        if (rawSlot != 0)
            context.Bindless.FreeTextureSlot(rawSlot);
        extent = new VkExtent2D(width, height);
        target = GpuImage.Create2D(context, width, height, 1, 1, Format,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        rawSlot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(rawSlot, target.View);
        layout = VkImageLayout.Undefined;
        wasDenoised = false;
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
        denoiser?.Dispose();
        target?.Dispose();
        if (rawSlot != 0)
            context.Bindless.FreeTextureSlot(rawSlot);
        var handle = pipeline;
        context.Release(() => context.Device.Api.vkDestroyPipeline(handle, null));
    }
}
