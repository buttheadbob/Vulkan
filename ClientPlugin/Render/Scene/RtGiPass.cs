using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Phase 6: ray-traced diffuse global illumination (Scene/RtGi.slang). Quarter (Low) / half-resolution (Medium, High) cosine rays after the opaque
// pass, accumulated over frames; the NEXT frame's forward pass reads the result (Common/Lighting.slang sampleRtGi) and
// adds albedo * value to its ambient. Two targets alternate: the one written last frame is both the history and the
// forward pass input while this frame writes the other. Only created on ray-tracing devices.
internal sealed unsafe class RtGiPass : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public ulong Frame;
        public uint DepthTexture;
        public uint GBufferTexture;
        public uint Checkerboard;   // 1: half of the texels per frame (Scene/RtGi.slang, Scene/Denoise.slang)
        public uint Rays;
        public uint FrameIndex;
        public float MaxRadiance;
        public float Blend;         // unused
        public uint Step;           // full-resolution pixels per target texel (2 half, 4 quarter)
        public ulong Output;        // compute: buffer of Width x Height texels, four half floats each
        public uint Width;
        public uint Height;
    }

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    private VkPipeline computePipeline;
    private readonly GpuBuffer[] raw = new GpuBuffer[FrameLoop.FramesInFlight]; // compute: one per frame slot, no waits between frames
    private readonly SvgfDenoiser denoiser;
    private int lastBase = -1;
    private uint frameIndex;

    // A target was written this frame and can be read by the next frame's forward pass.
    public bool ValidForNextFrame { get; private set; }
    public uint Slot { get; private set; }

    public RtGiPass(GpuContext context)
    {
        this.context = context;
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.RtGi.Code.ToArray(),
            VertexEntry = ShaderBytecode.RtGi.VertexMain,
            FragmentEntry = ShaderBytecode.RtGi.FragmentMain,
            ColorFormats = [SceneTargets.RtGiFormat],
            DepthFormat = VkFormat.Undefined,
            DepthTest = false,
            DepthWrite = false,
            CullMode = VkCullModeFlags.None,
            Topology = VkPrimitiveTopology.TriangleList,
        }.Build(context, "rt-gi");
        denoiser = new SvgfDenoiser(context, "rt-gi");
    }

    // VULKAN_GI_CHECKER=0: trace every texel every frame (A/B for the checkerboard).
    private static readonly bool Checkerboard = Environment.GetEnvironmentVariable("VULKAN_GI_CHECKER") != "0";

    // The trace is a compute dispatch: with the checkerboard only every other texel traces, and a compute thread can take the
    // next traced texel instead of idling. It is recorded in the group of side-by-side passes (VulkanRender); running it
    // beside the passes after the group gains nothing. VULKAN_GI_COMPUTE=0: the pixel pass; "ab": alternates every 120 frames.
    private static readonly string ComputeMode = Environment.GetEnvironmentVariable("VULKAN_GI_COMPUTE");
    public static bool ComputeAb => ComputeMode == "ab";
    private long abFrame;
    public bool Compute { get; private set; }

    // The slot the forward pass of the next frame reads (0 = none); only valid when the denoiser wrote it.
    public uint SlotForNextFrame(SceneTargets targets) => ValidForNextFrame && denoiser.OutputReadable ? Slot : 0u;

    // After the opaque pass (depth + G-buffer readable). quality: 1 low (quarter resolution, 1 ray), 2 medium (half
    // resolution, 1 ray), 3 high (half resolution, 2 rays). Quarter-resolution GI upsampled to 4K showed 4 px stair-steps / dashed
    // lines along bevels and grooves (2026-11-04), so only Low keeps it. The raw estimate is denoised (SvgfDenoiser).
    // Prepare / Draw / Finish: see RtShadowMaskPass.Prepare; Denoise runs after Finish, with the depth in
    // ShaderReadOnlyOptimal.
    public bool Prepare(FrameLoop frameLoop, SceneTargets targets, ulong frameConstants, int level)
    {
        ValidForNextFrame = false;
        prepared = level > 0 && frameConstants != 0 && targets.RtGi[0] != null &&
                   targets.DepthLayout == VkImageLayout.DepthReadOnlyOptimal &&
                   targets.GBufferLayout == VkImageLayout.ShaderReadOnlyOptimal;
        if (!prepared)
            return false;
        quality = level;
        quarter = level <= 1;
        baseIndex = quarter ? 2 : 0;
        if (lastBase != baseIndex)
        {
            denoiser.Reset(); // another resolution: the history does not match
            lastBase = baseIndex;
        }
        Compute = ComputeMode != "0" && (!ComputeAb || abFrame++ / 120 % 2 == 0);
        if (Compute)
            return true;
        // The raw estimate lives in the first target of the resolution's pair (the second is not needed any more).
        var image = targets.RtGi[baseIndex];
        var layout = targets.RtGiLayout[baseIndex];
        var undefined = layout == VkImageLayout.Undefined;
        frameLoop.Barrier(image.Handle, image.FullRange,
            undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.FragmentShader,
            undefined ? VkAccessFlags2.None : VkAccessFlags2.ShaderSampledRead,
            layout,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkImageLayout.ColorAttachmentOptimal);
        return true;
    }

    private bool prepared, quarter;
    private int quality, baseIndex;

    public void Draw(VkCommandBuffer commands, SceneTargets targets, ulong frameConstants)
    {
        if (!prepared || Compute)
            return;
        var api = context.Device.Api;
        var image = targets.RtGi[baseIndex];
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
        var push = CreatePush(targets, frameConstants);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(Push), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdEndRendering(commands);
    }

    private Push CreatePush(SceneTargets targets, ulong frameConstants) => new()
    {
        Frame = frameConstants,
        DepthTexture = targets.DepthReadOnlySlot,
        GBufferTexture = targets.GBufferSlot,
        Rays = quality == 3 ? 2u : 1u,
        Step = quarter ? 4u : 2u,
        FrameIndex = frameIndex++,
        Checkerboard = Checkerboard ? 1u : 0u,
        MaxRadiance = 3f,
        Width = targets.RtGi[baseIndex].Width,
        Height = targets.RtGi[baseIndex].Height,
    };

    // Compute version of Draw. Everything the rays read (TLAS, depth, shadow maps, probe, vertex data) must be visible to the
    // compute stage.
    public void Dispatch(VkCommandBuffer commands, int frameSlot, SceneTargets targets, ulong frameConstants)
    {
        if (!prepared || !Compute)
            return;
        var api = context.Device.Api;
        var push = CreatePush(targets, frameConstants);
        var size = (ulong)push.Width * push.Height * 8ul;
        if (raw[frameSlot] == null || raw[frameSlot].Size < size)
        {
            raw[frameSlot]?.Dispose();
            raw[frameSlot] = GpuBuffer.Create(context, size, VkBufferUsageFlags.StorageBuffer, hostVisible: false);
            raw[frameSlot].DebugName = "rt gi estimate";
        }
        push.Output = raw[frameSlot].DeviceAddress;
        if (computePipeline == VkPipeline.Null)
            computePipeline = ComputePipeline.Create(context, ShaderBytecode.RtGi.Code, ShaderBytecode.RtGi.ComputeMain, "rt-gi");
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, computePipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Compute);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(Push), &push);
        // Checkerboard: one thread per pair of texels.
        var columns = Checkerboard ? (push.Width + 1) / 2 : push.Width;
        api.vkCmdDispatch(commands, (columns + 7) / 8, (push.Height + 7) / 8, 1);
        rawAddress = push.Output;
    }

    private ulong rawAddress; // this frame's estimate when it is in a buffer

    public void Finish(FrameLoop frameLoop, SceneTargets targets)
    {
        if (!prepared)
            return;
        if (Compute)
        {
            frameLoop.MemoryBarrier(VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderStorageRead);
            return;
        }
        var image = targets.RtGi[baseIndex];
        frameLoop.Barrier(image.Handle, image.FullRange,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkImageLayout.ShaderReadOnlyOptimal);
        targets.RtGiLayout[baseIndex] = VkImageLayout.ShaderReadOnlyOptimal;
    }

    public void Denoise(VkCommandBuffer commands, FrameLoop frameLoop, SceneTargets targets, ulong frameConstants)
    {
        if (!prepared)
            return;
        prepared = false;
        var image = targets.RtGi[baseIndex];
        // Temporal accumulation + variance-guided filtering. The correction is smooth, low-frequency light: a long
        // averaging window (alphaMin 0.04 ~ 25 frames) is fine.
        if (!denoiser.Record(commands, frameLoop, targets, frameConstants, targets.RtGiSlot[baseIndex], image.Width,
                image.Height, quarter ? 4u : 2u, alphaMin: 0.04f, sigmaLuma: 4f, maxRadiance: 3f,
                rawBuffer: Compute ? rawAddress : 0))
            return;
        Slot = denoiser.OutputSlot;
        ValidForNextFrame = true;
    }

    public void Dispose()
    {
        denoiser.Dispose();
        var api = context.Device.Api;
        foreach (var buffer in raw)
            buffer?.Dispose();
        var handle = pipeline;
        var computeHandle = computePipeline;
        context.Release(() =>
        {
            api.vkDestroyPipeline(handle, null);
            if (computeHandle != VkPipeline.Null)
                api.vkDestroyPipeline(computeHandle, null);
        });
    }
}
