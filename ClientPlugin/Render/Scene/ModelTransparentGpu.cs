using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Models;
using ClientPlugin.Render.Textures;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;

namespace ClientPlugin.Render.Scene;

// GPU-driven transparent model parts (glass, holo, shield). The old path looped over every actor with transparent
// parts on the render thread each frame (CPU frustum test + LOD) and recorded one direct draw per part: ~900 actors /
// ~745 draws = ~1.1 ms of render-thread CPU at the user's ship, with no occlusion (windows inside the hull drawn).
// Now the part records (material inline) and per-actor LOD ranges live in GPU buffers rebuilt only when the
// transparent set, its materials or texture readiness change; Scene/Culling.slang appends the visible parts (same LOD,
// frustum, occlusion phases and per-block lists as the actor's opaque parts) to four indirect buckets, and
// RecordTransparent draws them with vkCmdDrawIndexedIndirectCount. VULKAN_CPU_TRANSPARENT=1 keeps the old path.
internal sealed unsafe partial class ModelPass
{
    // Must match Scene/Culling.slang TransparentPart (128 bytes, material first).
    [StructLayout(LayoutKind.Sequential)]
    private struct GpuTransparentPart
    {
        public DrawTransparentMaterial Material;
        public ulong Vertices;
        public uint IndexStart;
        public uint IndexCount;
        public uint NoCull;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    private static readonly bool cpuTransparent = Environment.GetEnvironmentVariable("VULKAN_CPU_TRANSPARENT") == "1";
    private bool transparentGpuDirty = true;
    private long transparentGpuTextureGeneration = -1;
    private int transparentGpuAge;
    private readonly List<GpuTransparentPart> transparentGpuParts = new();
    private readonly List<GpuLodRange> transparentGpuRanges = new();
    // Per cached actor (by LodStateIndex): LOD range base + 1 (0 = none).
    private uint[] transparentRangeOf = Array.Empty<uint>();
    private GpuBuffer transparentPartBuffer;
    private GpuBuffer transparentRangeBuffer;

    private static bool TransparentOnGpu => !cpuTransparent;

    // Per frame, before gpuDraws.Begin and the actor-state copy: rebuilds the records when needed and writes each
    // transparent actor's range into its GPU actor state.
    private void PrepareTransparentGpu()
    {
        if (!TransparentOnGpu)
        {
            gpuDraws.TransparentParts = 0;
            return;
        }

        transparentGpuAge++;
        var generation = textures.ReadyGeneration;
        if (generation != transparentGpuTextureGeneration && transparentGpuAge >= 30)
            transparentGpuDirty = true;
        if (transparentGpuDirty)
            RebuildTransparentGpu(generation);

        gpuDraws.TransparentParts = transparentPartBuffer?.DeviceAddress ?? 0;
        gpuDraws.TransparentRanges = transparentRangeBuffer?.DeviceAddress ?? 0;
        gpuDraws.TransparentPartCount = transparentGpuParts.Count;
        foreach (var cached in transparentActors)
        {
            var index = (int)cached.LodStateIndex;
            // Written only when it changes: every by-ref access marks the record for upload.
            if (index < transparentRangeOf.Length && actorStates.Peek(index).TransparentRange != transparentRangeOf[index])
                actorStates[index].TransparentRange = transparentRangeOf[index];
        }
    }

    private void RebuildTransparentGpu(long generation)
    {
        transparentGpuDirty = false;
        transparentGpuTextureGeneration = generation;
        transparentGpuAge = 0;
        transparentGpuParts.Clear();
        transparentGpuRanges.Clear();
        if (transparentRangeOf.Length < cachedActors.Count)
            Array.Resize(ref transparentRangeOf, Math.Max(cachedActors.Count, transparentRangeOf.Length * 2));
        Array.Clear(transparentRangeOf, 0, transparentRangeOf.Length);
        // Actors that lost their transparent parts must not keep a range into the new buffers.
        for (var i = 0; i < cachedActors.Count; i++)
        {
            if (actorStates.Peek(i).TransparentRange != 0)
                actorStates[i].TransparentRange = 0;
        }

        foreach (var cached in transparentActors)
        {
            if (cached.Dead || cached.Skinned)
                continue;
            var actor = cached.Actor;
            var rangeBase = transparentGpuRanges.Count;
            var any = false;
            for (var lodIndex = 0; lodIndex < cached.TransparentByLod.Length; lodIndex++)
            {
                var start = transparentGpuParts.Count;
                foreach (var transparentPart in cached.TransparentByLod[lodIndex])
                {
                    var lod = transparentPart.Lod;
                    var part = transparentPart.Part;
                    if (lod.Vertices is not { DeviceAddress: not 0 } || lod.IndexPoolFirst < 0)
                        continue;
                    transparentGpuParts.Add(new GpuTransparentPart
                    {
                        Material = BuildTransparentMaterial(actor, part, actor.HasInstances),
                        Vertices = lod.Vertices.DeviceAddress,
                        IndexStart = (uint)(lod.IndexPoolFirst + part.IndexStart),
                        IndexCount = (uint)part.IndexCount,
                        NoCull = part.Transparent.TriangleFaceCulling ? 0u : 1u,
                    });
                }
                transparentGpuRanges.Add(new GpuLodRange
                {
                    Start = (uint)start,
                    Count = (uint)(transparentGpuParts.Count - start),
                });
                any |= transparentGpuParts.Count > start;
            }
            // The cull shader reads lodCount ranges from the base; pad actors whose model has more LODs than
            // transparent lists (never expected, but an out-of-range read would draw garbage).
            for (var lodIndex = cached.TransparentByLod.Length; lodIndex < cached.Model.LodCount; lodIndex++)
                transparentGpuRanges.Add(default);
            if (any && cached.LodStateIndex < transparentRangeOf.Length)
                transparentRangeOf[cached.LodStateIndex] = (uint)rangeBase + 1u;
        }

        // New buffers per rebuild (frames in flight may still read the old ones; Dispose defers).
        transparentPartBuffer?.Dispose();
        transparentRangeBuffer?.Dispose();
        transparentPartBuffer = null;
        transparentRangeBuffer = null;
        if (transparentGpuParts.Count == 0)
            return;
        transparentPartBuffer = GpuBuffer.Create(context, (ulong)(transparentGpuParts.Count * sizeof(GpuTransparentPart)),
            VkBufferUsageFlags.StorageBuffer, hostVisible: true, deviceLocalPreferred: true);
        transparentPartBuffer.DebugName = "transparent parts";
        CollectionsMarshal.AsSpan(transparentGpuParts).CopyTo(
            new Span<GpuTransparentPart>(transparentPartBuffer.Mapped, transparentGpuParts.Count));
        transparentRangeBuffer = GpuBuffer.Create(context,
            (ulong)(Math.Max(transparentGpuRanges.Count, 1) * sizeof(GpuLodRange)), VkBufferUsageFlags.StorageBuffer,
            hostVisible: true, deviceLocalPreferred: true);
        transparentRangeBuffer.DebugName = "transparent ranges";
        CollectionsMarshal.AsSpan(transparentGpuRanges).CopyTo(
            new Span<GpuLodRange>(transparentRangeBuffer.Mapped, transparentGpuRanges.Count));
    }

    // Same material as the direct path in RecordTransparent (skins/screens through the actor's texture changes).
    private DrawTransparentMaterial BuildTransparentMaterial(SceneActor actor, ModelPart part, bool instanced)
    {
        var transparent = part.Transparent;
        var colorTexture = part.TransparentColorTexture;
        var glossTexture = part.TransparentGlossTexture;
        if (SceneActors.TryGetTextureChange(actor, part.MaterialName, out var textureChange))
        {
            if (!string.IsNullOrEmpty(textureChange.ColorMetalFileName))
                colorTexture = GetChangedTexture(textureChange.ColorMetalFileName, TextureCache.TextureKind.ColorMetal);
            if (!string.IsNullOrEmpty(textureChange.NormalGlossFileName))
                glossTexture = GetChangedTexture(textureChange.NormalGlossFileName, TextureCache.TextureKind.NormalGloss);
        }

        return new DrawTransparentMaterial
        {
            Color = transparent.Color,
            ColorAdd = transparent.ColorAdd,
            LightMultiplier = transparent.LightMultiplier,
            Params = new Vector4(transparent.Reflectivity, transparent.Fresnel,
                transparent.GlossTextureAdd, transparent.SpecularColorFactor),
            Params2 = new Vector4(transparent.Gloss, transparent.ReflectionShadow,
                transparent.AlphaSaturation, 0f),
            ColorTexture = TextureCache.SlotOf(colorTexture),
            GlossTexture = TextureCache.SlotOf(glossTexture),
            Flags = (transparent.AlphaCutout ? 1u : 0u) | (instanced ? 2u : 0u),
        };
    }

    // Draws the four transparent buckets (inside the caller's OIT rendering pass). Returns false when the GPU path
    // is not active this frame (the caller uses the direct path).
    private bool RecordTransparentGpu(VkCommandBuffer commands, ulong frameConstants, uint depthTexture)
    {
        if (!TransparentOnGpu || !gpuDraws.TransparentActive)
            return false;
        var api = context.Device.Api;
        api.vkCmdBindIndexBuffer(commands, models.IndexPool.Buffer.Handle, 0, VkIndexType.Uint32);
        var capacity = gpuDraws.TransparentCapacity;
        for (var bucket = 0; bucket < 4; bucket++)
        {
            var pipeline = (bucket & 1) == 0 ? pipelineTransparent : pipelineTransparentNoCull;
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
            context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
            var push = new TransparentPushConstants
            {
                Frame = frameConstants,
                DepthTexture = depthTexture,
                Draws = gpuDraws.TransparentDrawsAddress(bucket),
            };
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
                (uint)sizeof(TransparentPushConstants), &push);
            var buffer = gpuDraws.TransparentBucketBuffer(bucket);
            api.vkCmdDrawIndexedIndirectCount(commands, buffer, (ulong)GpuSceneDraws.CommandOffset, buffer, 0,
                capacity, (uint)GpuSceneDraws.CommandStride);
        }
        return true;
    }

    // Depth-only glass layer (stock RenderDepthOnly for transparent decals): the same four buckets with depth-only
    // pipelines into SceneTargets.GlassDepth, nearest glass wins (reverse-Z GreaterOrEqual). Inside the caller's
    // depth-only rendering scope.
    public bool RecordGlassDepth(VkCommandBuffer commands, SceneTargets targets, ulong frameConstants)
    {
        if (!TransparentOnGpu || !gpuDraws.TransparentActive)
            return false;
        var api = context.Device.Api;
        var viewport = new VkViewport(0, 0, targets.Extent.width, targets.Extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, targets.Extent.width, targets.Extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
        api.vkCmdBindIndexBuffer(commands, models.IndexPool.Buffer.Handle, 0, VkIndexType.Uint32);
        var capacity = gpuDraws.TransparentCapacity;
        for (var bucket = 0; bucket < 4; bucket++)
        {
            var pipeline = (bucket & 1) == 0 ? pipelineGlassDepth : pipelineGlassDepthNoCull;
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
            context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
            var push = new TransparentPushConstants
            {
                Frame = frameConstants,
                Draws = gpuDraws.TransparentDrawsAddress(bucket),
            };
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
                (uint)sizeof(TransparentPushConstants), &push);
            var buffer = gpuDraws.TransparentBucketBuffer(bucket);
            api.vkCmdDrawIndexedIndirectCount(commands, buffer, (ulong)GpuSceneDraws.CommandOffset, buffer, 0,
                capacity, (uint)GpuSceneDraws.CommandStride);
        }
        return true;
    }

    private void DisposeTransparentGpu()
    {
        transparentPartBuffer?.Dispose();
        transparentRangeBuffer?.Dispose();
    }
}
