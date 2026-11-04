using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;
using VRageRender.Messages;

namespace ClientPlugin.Render.Scene;

// Object highlights (MyRenderMessageUpdateModelHighlight), stock MyHighlight: the outline around the block or
// section the player aims at (buttons, doors, terminals; yellow, red when access is denied), around a grid in some
// tools, and mod highlights (MyVisualScriptLogicProvider.SetHighlight). The highlighted actors are drawn as solid
// colour without depth test into a mask at the output size, blurred with the stock exponential kernel (radius =
// thickness in pixels) and blended over the final image before the GUI: additive glow outside the silhouette,
// colour * alpha inside (Post/Highlight.slang). Not ported: stock "overlapping models" stencil exclusion.
internal sealed unsafe class HighlightPass : IDisposable
{
    private const VkFormat MaskFormat = VkFormat.R16G16B16A16Sfloat;
    private const float BlurRate = 0.25f; // stock MyHighlight.Run: MyBlur.Run(..., Exponential, 0.25f)

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public uint Source;
        public uint Mask;
        public int Radius;
        public float Rate;
        public uint Vertical;
        public uint EncodeSrgb;
    }

    private readonly record struct Highlight(string Section, Color Color, float Thickness, float PulseSeconds, int Instance);

    private readonly GpuContext context;
    private readonly Dictionary<uint, List<Highlight>> highlights = new();
    private readonly List<uint> stale = new();
    private readonly Stopwatch time = Stopwatch.StartNew();
    private readonly VkPipeline maskPipeline;
    private readonly VkPipeline blurPipeline;
    private VkPipeline blendPipeline;
    private VkFormat blendFormat;
    private readonly GpuImage[] images = new GpuImage[2]; // 0: mask, 1: horizontal blur
    private readonly uint[] slots = new uint[2];
    private readonly VkImageLayout[] layouts = new VkImageLayout[2];
    private VkExtent2D extent;
    private int radius;
    private bool recorded;

    public bool HasHighlights => highlights.Count > 0;

    public HighlightPass(GpuContext context)
    {
        this.context = context;
        maskPipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Model.Code.ToArray(),
            VertexEntry = ShaderBytecode.Model.VertexMain,
            FragmentEntry = ShaderBytecode.Model.FragmentHighlight,
            ColorFormats = [MaskFormat],
            CullMode = VkCullModeFlags.None,
        }.Build(context, "highlight-mask");
        blurPipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Highlight.Code.ToArray(),
            VertexEntry = ShaderBytecode.Highlight.VertexMain,
            FragmentEntry = ShaderBytecode.Highlight.FragmentMain,
            ColorFormats = [MaskFormat],
        }.Build(context, "highlight-blur");
    }

    // Stock MyRender11 UpdateModelHighlight: thickness > 0 adds (per section, plus the subpart actors with the
    // whole model), otherwise removes those sections (null = everything) of the actor and its subparts.
    public void Update(MyRenderMessageUpdateModelHighlight message, SceneActors actors)
    {
        if (actors.Find(message.ID) == null)
            return;

        if (message.Thickness > 0f)
        {
            var color = message.OutlineColor ?? Color.White;
            if (message.SectionNames == null)
                Add(message.ID, new Highlight(null, color, message.Thickness, message.PulseTimeInSeconds, message.InstanceIndex));
            else
                foreach (var section in message.SectionNames)
                    Add(message.ID, new Highlight(section, color, message.Thickness, message.PulseTimeInSeconds,
                        message.InstanceIndex));

            if (message.SubpartIndices != null)
                foreach (var subpart in message.SubpartIndices)
                    if (actors.Find(subpart) != null)
                        Add(subpart, new Highlight(null, color, message.Thickness, message.PulseTimeInSeconds, -1));
            return;
        }

        Remove(message.ID, message.SectionNames);
        if (message.SubpartIndices != null)
            foreach (var subpart in message.SubpartIndices)
                Remove(subpart, null);
    }

    public void Clear() => highlights.Clear();

    private void Add(uint id, Highlight highlight)
    {
        if (!highlights.TryGetValue(id, out var list))
            highlights[id] = list = new List<Highlight>();
        if (!list.Contains(highlight))
            list.Add(highlight);
    }

    public void Remove(uint id, string[] sections = null)
    {
        if (sections == null)
        {
            highlights.Remove(id);
            return;
        }
        if (!highlights.TryGetValue(id, out var list))
            return;
        list.RemoveAll(h => Array.IndexOf(sections, h.Section) >= 0);
        if (list.Count == 0)
            highlights.Remove(id);
    }

    // Before the backbuffer pass: draws the mask and the horizontal blur at the output size.
    public void RecordMask(VkCommandBuffer commands, VkExtent2D outputExtent, ModelPass modelPass, SceneActors actors,
        Vector3D cameraPosition, ulong frameConstants, float sepiaStrength)
    {
        recorded = false;
        if (highlights.Count == 0 || frameConstants == 0 || modelPass == null)
            return;

        EnsureSize(outputExtent);
        var api = context.Device.Api;
        Transition(commands, 0, VkImageLayout.ColorAttachmentOptimal);
        Begin(commands, 0);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, maskPipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);

        var maxThickness = 0f;
        var draws = 0;
        stale.Clear();
        foreach (var (id, list) in highlights)
        {
            var actor = actors.Find(id);
            if (actor == null)
            {
                stale.Add(id);
                continue;
            }
            foreach (var highlight in list)
            {
                // Stock WriteHighlightConstants: colour faded by the sepia filter; pulsing alpha.
                var color = highlight.Color.ToVector4() * (1f - sepiaStrength);
                if (highlight.PulseSeconds > 0f)
                    color.W *= (float)Math.Pow(Math.Cos(Math.PI * 2.0 * time.Elapsed.TotalSeconds / highlight.PulseSeconds), 2.0);
                draws += modelPass.DrawHighlight(commands, actors, actor, highlight.Section, highlight.Instance, color,
                    cameraPosition, frameConstants);
                maxThickness = Math.Max(maxThickness, highlight.Thickness);
            }
        }
        foreach (var id in stale)
            highlights.Remove(id);
        api.vkCmdEndRendering(commands);
        Transition(commands, 0, VkImageLayout.ShaderReadOnlyOptimal);
        if (draws == 0)
            return;

        radius = Math.Clamp((int)Math.Round(maxThickness), 1, 32);
        Transition(commands, 1, VkImageLayout.ColorAttachmentOptimal);
        Begin(commands, 1);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, blurPipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        var push = new PushConstants { Source = slots[0], Mask = slots[0], Radius = radius, Rate = BlurRate };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdEndRendering(commands);
        Transition(commands, 1, VkImageLayout.ShaderReadOnlyOptimal);
        recorded = true;
    }

    // Inside the backbuffer pass (after FXAA and the LDR billboards, before the GUI): vertical blur + blend.
    public void RecordBlend(VkCommandBuffer commands, VkFormat backbufferFormat, VkExtent2D backbufferExtent, bool srgb)
    {
        if (!recorded || backbufferExtent.width != extent.width || backbufferExtent.height != extent.height)
            return;

        if (blendPipeline == VkPipeline.Null || blendFormat != backbufferFormat)
        {
            if (blendPipeline != VkPipeline.Null)
            {
                var api0 = context.Device.Api;
                var old = blendPipeline;
                context.Release(() => api0.vkDestroyPipeline(old, null));
            }
            blendPipeline = new GraphicsPipelineBuilder
            {
                Code = ShaderBytecode.Highlight.Code.ToArray(),
                VertexEntry = ShaderBytecode.Highlight.VertexMain,
                FragmentEntry = ShaderBytecode.Highlight.FragmentMain,
                ColorFormats = [backbufferFormat],
                Blend = new VkPipelineColorBlendAttachmentState
                {
                    blendEnable = true,
                    srcColorBlendFactor = VkBlendFactor.One,
                    dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                    colorBlendOp = VkBlendOp.Add,
                    srcAlphaBlendFactor = VkBlendFactor.Zero,
                    dstAlphaBlendFactor = VkBlendFactor.One,
                    alphaBlendOp = VkBlendOp.Add,
                    colorWriteMask = VkColorComponentFlags.All,
                },
            }.Build(context, "highlight-blend");
            blendFormat = backbufferFormat;
        }

        var api = context.Device.Api;
        var viewport = new VkViewport(0, 0, extent.width, extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, blendPipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        var push = new PushConstants
        {
            Source = slots[1],
            Mask = slots[0],
            Radius = radius,
            Rate = BlurRate,
            Vertical = 1,
            EncodeSrgb = srgb ? 0u : 1u,
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        recorded = false;
    }

    private void Begin(VkCommandBuffer commands, int index)
    {
        var attachment = new VkRenderingAttachmentInfo
        {
            imageView = images[index].View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue { color = new VkClearColorValue(0f, 0f, 0f, 0f) },
        };
        var info = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, extent.width, extent.height),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &attachment,
        };
        var api = context.Device.Api;
        api.vkCmdBeginRendering(commands, &info);
        var viewport = new VkViewport(0, 0, extent.width, extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
    }

    private void EnsureSize(VkExtent2D size)
    {
        if (images[0] != null && extent.width == size.width && extent.height == size.height)
            return;
        for (var i = 0; i < 2; i++)
        {
            images[i]?.Dispose();
            if (slots[i] != 0)
                context.Bindless.FreeTextureSlot(slots[i]);
            images[i] = GpuImage.Create2D(context, size.width, size.height, 1, 1, MaskFormat,
                VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled);
            slots[i] = context.Bindless.AllocateTextureSlot();
            context.Bindless.WriteTexture(slots[i], images[i].View);
            layouts[i] = VkImageLayout.Undefined;
        }
        extent = size;
    }

    private void Transition(VkCommandBuffer commands, int index, VkImageLayout layout)
    {
        var toAttachment = layout == VkImageLayout.ColorAttachmentOptimal;
        var undefined = layouts[index] == VkImageLayout.Undefined || toAttachment;
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = toAttachment ? VkPipelineStageFlags2.FragmentShader : VkPipelineStageFlags2.ColorAttachmentOutput,
            srcAccessMask = toAttachment ? VkAccessFlags2.None : VkAccessFlags2.ColorAttachmentWrite,
            dstStageMask = toAttachment ? VkPipelineStageFlags2.ColorAttachmentOutput : VkPipelineStageFlags2.FragmentShader,
            dstAccessMask = toAttachment ? VkAccessFlags2.ColorAttachmentWrite : VkAccessFlags2.ShaderSampledRead,
            // Cleared on load: the old contents are not needed.
            oldLayout = undefined ? VkImageLayout.Undefined : layouts[index],
            newLayout = layout,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
            image = images[index].Handle,
            subresourceRange = images[index].FullRange,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
        layouts[index] = layout;
    }

    public void Dispose()
    {
        var api = context.Device.Api;
        var mask = maskPipeline;
        var blur = blurPipeline;
        var blend = blendPipeline;
        context.Release(() =>
        {
            api.vkDestroyPipeline(mask, null);
            api.vkDestroyPipeline(blur, null);
            if (blend != VkPipeline.Null)
                api.vkDestroyPipeline(blend, null);
        });
        for (var i = 0; i < 2; i++)
        {
            images[i]?.Dispose();
            if (slots[i] != 0)
                context.Bindless.FreeTextureSlot(slots[i]);
        }
    }
}
