using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Spatiotemporal variance-guided denoiser (Scene/Denoise.slang) for the stochastic ray-traced terms. One instance per
// effect (GI, AO); it owns the history (accumulated colour, moments, guide: ping-pong) and the filter targets, sized to the
// raw estimate it is given. Per frame: temporal accumulation + variance estimate, then five variance-guided a-trous
// iterations; the first iteration's output is the next frame's history, the last is the consumer's texture
// (rgb, a = view depth of the texel).
internal sealed unsafe class SvgfDenoiser : IDisposable
{
    private const VkFormat Format = VkFormat.R16G16B16A16Sfloat;
    private readonly int Iterations; // a-trous iterations (sample distances 1, 2, 4, ... texels), at least 2

    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public ulong Frame;
        public ulong RawBuffer;
        public uint Raw;
        public uint Input;
        public uint History;
        public uint Moments;
        public uint Guide;
        public uint Depth;
        public uint GBuffer;
        public uint Step;
        public uint Iteration;
        public uint FinalPass;
        public uint RawWidth;
        public uint RawHeight;
        public float AlphaMin;
        public float SigmaLuma;
        public float MaxRadiance;
        public float VarianceFloor;
    }

    private sealed class Target
    {
        public GpuImage Image;
        public uint Slot;
        public VkImageLayout Layout = VkImageLayout.Undefined;
    }

    private readonly GpuContext context;
    private readonly VkPipeline temporalPipeline;
    private readonly VkPipeline atrousPipeline;
    private readonly string name;
    private Target accumulated, temp, temp2, output;
    private readonly Target[] history = new Target[2];
    private readonly Target[] moments = new Target[2];
    private readonly Target[] guide = new Target[2];
    private uint width, height;
    private int current;
    private bool historyValid;

    public SvgfDenoiser(GpuContext context, string name, int iterations = 5)
    {
        this.context = context;
        Iterations = Math.Max(2, iterations);
        this.name = name;
        var code = ShaderBytecode.Denoise.Code.ToArray();
        temporalPipeline = new GraphicsPipelineBuilder
        {
            Code = code,
            VertexEntry = ShaderBytecode.Denoise.VertexMain,
            FragmentEntry = ShaderBytecode.Denoise.TemporalMain,
            ColorFormats = [Format, Format, Format],
            DepthFormat = VkFormat.Undefined,
            DepthTest = false,
            DepthWrite = false,
            CullMode = VkCullModeFlags.None,
            Topology = VkPrimitiveTopology.TriangleList,
        }.Build(context, name + "-temporal");
        atrousPipeline = new GraphicsPipelineBuilder
        {
            Code = code,
            VertexEntry = ShaderBytecode.Denoise.VertexMain,
            FragmentEntry = ShaderBytecode.Denoise.AtrousMain,
            ColorFormats = [Format],
            DepthFormat = VkFormat.Undefined,
            DepthTest = false,
            DepthWrite = false,
            CullMode = VkCullModeFlags.None,
            Topology = VkPrimitiveTopology.TriangleList,
        }.Build(context, name + "-atrous");
    }

    // The consumer's texture of this frame (rgb, a = view depth); valid after Record returned true.
    public uint OutputSlot => output?.Slot ?? 0u;
    public bool OutputReadable => output is { Layout: VkImageLayout.ShaderReadOnlyOptimal };

    // Forget the history (quality change, camera cut): the next frame starts from its raw sample.
    public void Reset() => historyValid = false;

    private Target CreateTarget(uint w, uint h)
    {
        var image = GpuImage.Create2D(context, w, h, 1, 1, Format,
            VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
        var slot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(slot, image.View);
        return new Target { Image = image, Slot = slot };
    }

    private void Free(Target target)
    {
        if (target == null)
            return;
        target.Image.Dispose();
        context.Bindless.FreeTextureSlot(target.Slot);
    }

    private void EnsureSize(uint w, uint h)
    {
        if (accumulated != null && width == w && height == h)
            return;
        FreeAll();
        width = w;
        height = h;
        accumulated = CreateTarget(w, h);
        temp = CreateTarget(w, h);
        temp2 = CreateTarget(w, h);
        output = CreateTarget(w, h);
        for (var i = 0; i < 2; i++)
        {
            history[i] = CreateTarget(w, h);
            moments[i] = CreateTarget(w, h);
            guide[i] = CreateTarget(w, h);
        }
        historyValid = false;
    }

    private void FreeAll()
    {
        Free(accumulated);
        Free(temp);
        Free(temp2);
        Free(output);
        accumulated = temp = temp2 = output = null;
        for (var i = 0; i < 2; i++)
        {
            Free(history[i]);
            Free(moments[i]);
            Free(guide[i]);
            history[i] = moments[i] = guide[i] = null;
        }
    }

    private void ToAttachment(FrameLoop frameLoop, Target target)
    {
        var undefined = target.Layout == VkImageLayout.Undefined;
        frameLoop.Barrier(target.Image.Handle, target.Image.FullRange,
            undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.FragmentShader,
            undefined ? VkAccessFlags2.None : VkAccessFlags2.ShaderSampledRead,
            target.Layout,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkImageLayout.ColorAttachmentOptimal);
    }

    private void ToSampled(FrameLoop frameLoop, Target target)
    {
        frameLoop.Barrier(target.Image.Handle, target.Image.FullRange,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
            VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead,
            VkImageLayout.ShaderReadOnlyOptimal);
        target.Layout = VkImageLayout.ShaderReadOnlyOptimal;
    }

    private void Draw(FrameLoop frameLoop, VkPipeline pipeline, in Push push, params Target[] outputs)
    {
        var api = context.Device.Api;
        foreach (var target in outputs)
            ToAttachment(frameLoop, target);
        var attachments = stackalloc VkRenderingAttachmentInfo[3];
        for (var i = 0; i < outputs.Length; i++)
        {
            attachments[i] = new VkRenderingAttachmentInfo
            {
                imageView = outputs[i].Image.View,
                imageLayout = VkImageLayout.ColorAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.DontCare,
                storeOp = VkAttachmentStoreOp.Store,
            };
        }
        var info = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, width, height),
            layerCount = 1,
            colorAttachmentCount = (uint)outputs.Length,
            pColorAttachments = attachments,
        };
        api.vkCmdBeginRendering(frameLoopCommands, &info);
        var viewport = new VkViewport(0, 0, width, height, 0, 1);
        var scissor = new VkRect2D(0, 0, width, height);
        api.vkCmdSetViewport(frameLoopCommands, 0, 1, &viewport);
        api.vkCmdSetScissor(frameLoopCommands, 0, 1, &scissor);
        api.vkCmdBindPipeline(frameLoopCommands, VkPipelineBindPoint.Graphics, pipeline);
        context.Bindless.Bind(frameLoopCommands, VkPipelineBindPoint.Graphics);
        fixed (Push* p = &push)
            api.vkCmdPushConstants(frameLoopCommands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
                (uint)sizeof(Push), p);
        api.vkCmdDraw(frameLoopCommands, 3, 1, 0, 0);
        api.vkCmdEndRendering(frameLoopCommands);
        foreach (var target in outputs)
            ToSampled(frameLoop, target);
    }

    private VkCommandBuffer frameLoopCommands;

    // rawSlot: the noisy estimate (rgb), width x height, ShaderReadOnly; or rawBuffer: the same as four half floats per texel
    // in a buffer the fragment stage can read. step: full-resolution pixels per texel (the
    // texel's centre pixel is what the trace used). Returns false when nothing was recorded.
    public bool Record(VkCommandBuffer commands, FrameLoop frameLoop, SceneTargets targets, ulong frameConstants,
        uint rawSlot, uint rawWidth, uint rawHeight, uint step, float alphaMin, float sigmaLuma, float maxRadiance,
        ulong rawBuffer = 0)
    {
        if (frameConstants == 0 || (rawSlot == 0 && rawBuffer == 0) || targets.DepthLayout != VkImageLayout.ShaderReadOnlyOptimal ||
            targets.GBufferLayout != VkImageLayout.ShaderReadOnlyOptimal)
            return false;
        frameLoopCommands = commands;
        EnsureSize(rawWidth, rawHeight);
        var previous = 1 - current;
        var hasHistory = historyValid && history[previous].Layout == VkImageLayout.ShaderReadOnlyOptimal;
        var basePush = new Push
        {
            Frame = frameConstants,
            RawBuffer = rawBuffer,
            Raw = rawSlot,
            RawWidth = rawWidth,
            RawHeight = rawHeight,
            Depth = targets.DepthSlot,
            GBuffer = targets.GBufferSlot,
            Step = step,
            AlphaMin = alphaMin,
            SigmaLuma = sigmaLuma,
            MaxRadiance = maxRadiance,
            VarianceFloor = 1e-6f,
        };

        // 1. temporal accumulation, variance, guide
        var temporal = basePush;
        temporal.History = hasHistory ? history[previous].Slot : 0u;
        temporal.Moments = hasHistory ? moments[previous].Slot : 0u;
        temporal.Guide = hasHistory ? guide[previous].Slot : 0u;
        Draw(frameLoop, temporalPipeline, temporal, accumulated, moments[current], guide[current]);

        // 2. a-trous, `Iterations` iterations (sample distances 1, 2, 4, 8, 16 texels): iteration 0's output is the next frame's
        // history, the last one the consumer's texture. Texels without history (disocclusion, fast motion) have one ray
        // of information; the wide later iterations are what make them smooth.
        var iteration = basePush;
        iteration.Input = accumulated.Slot;
        iteration.Guide = guide[current].Slot;
        iteration.Iteration = 0;
        Draw(frameLoop, atrousPipeline, iteration, history[current]);
        var source = history[current];
        for (var i = 1; i < Iterations; i++)
        {
            var destination = i == Iterations - 1 ? output : (i % 2 == 1 ? temp : temp2);
            iteration.Input = source.Slot;
            iteration.Iteration = (uint)i;
            iteration.FinalPass = i == Iterations - 1 ? 1u : 0u;
            Draw(frameLoop, atrousPipeline, iteration, destination);
            source = destination;
        }

        current = previous;
        historyValid = true;
        return true;
    }

    public void Dispose()
    {
        FreeAll();
        var api = context.Device.Api;
        var temporalHandle = temporalPipeline;
        var atrousHandle = atrousPipeline;
        context.Release(() =>
        {
            api.vkDestroyPipeline(temporalHandle, null);
            api.vkDestroyPipeline(atrousHandle, null);
        });
    }
}
