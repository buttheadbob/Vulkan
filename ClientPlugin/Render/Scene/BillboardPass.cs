using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using ClientPlugin.Render;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Textures;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRage.Utils;
using VRageMath;
using VRageRender;

namespace ClientPlugin.Render.Scene;

// Camera-facing transparent billboards. The game's thruster animator and the shared particle
// billboards feed this pass; results are written into the existing OIT targets.
internal sealed unsafe class BillboardPass : IDisposable
{
    private const int MaxBillboards = 16384;
    private const uint FlagAlphaCutout = 1u;
    private const uint FlagSingleChannel = 2u;
    private const uint FlagPointGlow = 4u;
    private const uint FlagLine = 8u;
    // VULKAN_DEBUG_THRUSTERS=1: thruster billboards drawn solid magenta without the depth test (placement check).
    internal const uint FlagDebugNoDepth = 16u;
    // Stock AdditiveTop: drawn without the depth test.
    private const uint FlagNoDepth = 32u;
    // MyTriangleBillboard: explicit UVs, packed into UvRect (uv0, uv1) and P0.w/P1.w (uv2); see Billboard.slang.
    private const uint FlagTriangle = 64u;
    // Custom view projection (MyBillboard.CustomViewProjection): P0..P3 are clip-space positions computed on the CPU.
    private const uint FlagClipSpace = 128u;

    // Game viewport size in pixels (custom-projection viewports are given in it); set by the renderer.
    public Vector2 ViewportResolution { get; set; }

    // While appending a custom-projection billboard: its D3D->Vulkan clip matrix (null = main camera).
    private Matrix? customClip;
    internal static readonly bool DebugThrusters = Environment.GetEnvironmentVariable("VULKAN_DEBUG_THRUSTERS") == "1";

    [StructLayout(LayoutKind.Sequential)]
    private struct BillboardInstance
    {
        public Vector4 P0;
        public Vector4 P1;
        public Vector4 P2;
        public Vector4 P3;
        public Vector4 Color;
        public Vector4 UvRect;
        public uint Texture;
        public uint Flags;
        public float AlphaCutout;
        // Stock soft particles: MyBillboard.SoftParticleDistanceScale x material scale (fade distance near the
        // surface behind the billboard, x0.3 m).
        public float SoftScale;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public ulong Instances;
        public ulong Frame;
        public uint Count;
        public uint DepthTexture; // main view: resolved scene depth for the manual depth test + soft fade (0 = probe)
        public float NearPlane;
        public uint EncodeSrgb;   // direct pass into a UNORM swapchain
        public ulong Visibility;  // main view: per actor record visible this frame (occlusion); 0 = off
        public Vector2 DepthScale; // render-target pixel -> scene-depth pixel
    }

    // Thruster flames of occluded actors are not drawn (stock: Owner.OccludedState). VulkanRender supplies the
    // actor -> record lookup and the occlusion visibility of this frame.
    public Func<uint, int> ActorRecord { get; set; }
    public ulong OcclusionVisibility { get; set; }

    internal static readonly VkPipelineColorBlendAttachmentState OitAccumBlend = new()
    {
        blendEnable = true,
        srcColorBlendFactor = VkBlendFactor.One,
        dstColorBlendFactor = VkBlendFactor.One,
        colorBlendOp = VkBlendOp.Add,
        srcAlphaBlendFactor = VkBlendFactor.One,
        dstAlphaBlendFactor = VkBlendFactor.One,
        alphaBlendOp = VkBlendOp.Add,
        colorWriteMask = VkColorComponentFlags.All,
    };

    internal static readonly VkPipelineColorBlendAttachmentState OitRevealBlend = new()
    {
        blendEnable = true,
        srcColorBlendFactor = VkBlendFactor.Zero,
        dstColorBlendFactor = VkBlendFactor.OneMinusSrcColor,
        colorBlendOp = VkBlendOp.Add,
        srcAlphaBlendFactor = VkBlendFactor.Zero,
        dstAlphaBlendFactor = VkBlendFactor.One,
        alphaBlendOp = VkBlendOp.Add,
        colorWriteMask = VkColorComponentFlags.R,
    };

    // Stock BlendAdditive (AdditiveBottom/AdditiveTop into the HDR scene) and BlendAlphaPremult (LDR/PostPP).
    private static readonly VkPipelineColorBlendAttachmentState AdditiveBlend = new()
    {
        blendEnable = true,
        srcColorBlendFactor = VkBlendFactor.One,
        dstColorBlendFactor = VkBlendFactor.One,
        colorBlendOp = VkBlendOp.Add,
        srcAlphaBlendFactor = VkBlendFactor.Zero,
        dstAlphaBlendFactor = VkBlendFactor.One,
        alphaBlendOp = VkBlendOp.Add,
        colorWriteMask = VkColorComponentFlags.All,
    };

    private static readonly VkPipelineColorBlendAttachmentState PremultipliedBlend = new()
    {
        blendEnable = true,
        srcColorBlendFactor = VkBlendFactor.One,
        dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
        colorBlendOp = VkBlendOp.Add,
        srcAlphaBlendFactor = VkBlendFactor.Zero,
        dstAlphaBlendFactor = VkBlendFactor.One,
        alphaBlendOp = VkBlendOp.Add,
        colorWriteMask = VkColorComponentFlags.All,
    };

    private static readonly VkPipelineColorBlendAttachmentState ProbeBlend = new()
    {
        blendEnable = true,
        srcColorBlendFactor = VkBlendFactor.One,
        dstColorBlendFactor = VkBlendFactor.One,
        colorBlendOp = VkBlendOp.Add,
        srcAlphaBlendFactor = VkBlendFactor.One,
        dstAlphaBlendFactor = VkBlendFactor.One,
        alphaBlendOp = VkBlendOp.Add,
        colorWriteMask = VkColorComponentFlags.All,
    };

    private readonly GpuContext context;
    private readonly TextureCache textures;
    private readonly VkPipeline pipeline;
    private readonly VkPipeline probePipeline;
    private readonly List<BillboardInstance> instances = new();
    // Stock blend buckets other than Standard (MyBillboard.BlendTypeEnum).
    private readonly List<BillboardInstance> additiveInstances = new(); // AdditiveBottom, AdditiveTop (no depth)
    private readonly List<BillboardInstance> ldrInstances = new();      // LDR, PostPP
    private readonly VkPipeline additivePipeline;
    private VkPipeline ldrPipeline;
    private VkFormat ldrFormat;
    // Where Append routes the current billboard (point/line helpers write there too) and its extra flags.
    private List<BillboardInstance> appendTarget;
    private uint appendFlags;
    private readonly Action<MyBillboard> appendPersistent;
    private CameraState appendCamera;
    private SceneActors appendActors;

    public BillboardPass(GpuContext context, TextureCache textures)
    {
        this.context = context;
        this.textures = textures;
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Billboard.Code.ToArray(),
            VertexEntry = ShaderBytecode.Billboard.VertexMain,
            FragmentEntry = ShaderBytecode.Billboard.FragmentMain,
            ColorFormats = [SceneTargets.OitAccumFormat, SceneTargets.OitRevealFormat],
            BlendStates = [OitAccumBlend, OitRevealBlend],
            // No depth attachment: like stock's SOFT_PARTICLE variant the fragment shader reads the scene depth,
            // rejects hidden fragments and fades the billboard near the surface behind it (thruster glows no
            // longer show as slivers through/at hull plates).
            DepthFormat = VkFormat.Undefined,
            DepthTest = false,
            DepthWrite = false,
            CullMode = VkCullModeFlags.None,
            Topology = VkPrimitiveTopology.TriangleList,
        }.Build(context, "billboard");

        additivePipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Billboard.Code.ToArray(),
            VertexEntry = ShaderBytecode.Billboard.VertexMain,
            FragmentEntry = ShaderBytecode.Billboard.FragmentDirect,
            ColorFormats = [SceneTargets.ColorFormat],
            BlendStates = [AdditiveBlend],
            DepthFormat = VkFormat.Undefined,
            DepthTest = false,
            DepthWrite = false,
            CullMode = VkCullModeFlags.None,
            Topology = VkPrimitiveTopology.TriangleList,
        }.Build(context, "billboard-additive");
        appendTarget = instances;
        appendPersistent = billboard => Append(billboard, appendCamera, appendActors);

        probePipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Billboard.Code.ToArray(),
            VertexEntry = ShaderBytecode.Billboard.VertexMain,
            FragmentEntry = ShaderBytecode.Billboard.FragmentProbe,
            // The probe face pass has the scene's three colour attachments; only colour is written (validation:
            // the pipeline's attachment count must match the rendering pass).
            ColorFormats = [SceneTargets.ColorFormat, SceneTargets.GBufferFormat, SceneTargets.GBufferFormat],
            BlendStates = [ProbeBlend, ProbeNoWrite, ProbeNoWrite],
            DepthFormat = SceneTargets.DepthFormat,
            DepthTest = true,
            DepthWrite = false,
            DepthCompare = VkCompareOp.GreaterOrEqual, // Reverse Z
            CullMode = VkCullModeFlags.None,
            Topology = VkPrimitiveTopology.TriangleList,
        }.Build(context, "billboard-probe");
    }

    private static readonly VkPipelineColorBlendAttachmentState ProbeNoWrite = new() { colorWriteMask = 0 };

    public void Record(VkCommandBuffer commands, SceneTargets targets, CameraState camera, SceneActors actors,
        ulong frameConstants, MySharedData sharedData, ThrusterEffects thrusterEffects)
    {
        BuildInstances(camera, actors, sharedData, thrusterEffects, includeSharedBillboards: true);
        DrawList(commands, targets.Extent, pipeline, instances, frameConstants, targets.DepthSlot, camera.Near,
            OcclusionVisibility);
    }

    // Renders the same billboards into one face of the reflection probe. Camera-facing quads are
    // rebuilt for the probe camera, and only the HDR color target is written.
    public void RecordProbe(VkCommandBuffer commands, SceneTargets targets, CameraState camera,
        SceneActors actors, ulong frameConstants, MySharedData sharedData, ThrusterEffects thrusterEffects)
    {
        // The probe only needs the thruster/emissive billboards. Generic space dust and tiny
        // particles turned into sparkle when reflected by the low-resolution cube.
        BuildInstances(camera, actors, sharedData, thrusterEffects, includeSharedBillboards: false);
        DrawList(commands, targets.Extent, probePipeline, instances, frameConstants, 0, 0f, 0);
    }

    private void BuildInstances(CameraState camera, SceneActors actors, MySharedData sharedData,
        ThrusterEffects thrusterEffects, bool includeSharedBillboards)
    {
        instances.Clear();
        additiveInstances.Clear();
        ldrInstances.Clear();
        cameraPosition = camera.Position;

        if (includeSharedBillboards)
        {
            var batch = sharedData?.Billboards.Read;
            if (batch?.Billboards != null)
            {
                foreach (var billboard in batch.Billboards)
                    Append(billboard, camera, actors);
            }
            // Stock MyBillboardRenderer also draws the persistent billboards (MyRenderProxy.AddPersistentBillboard).
            if (sharedData != null && sharedData.PersistentBillboardsCount > 0)
            {
                appendCamera = camera;
                appendActors = actors;
                sharedData.ApplyActionOnPersistentBillboards(appendPersistent);
                appendCamera = null;
                appendActors = null;
            }
        }

        thrusterEffects?.Append(this, camera, actors);

        // VULKAN_DEBUG_BILLBOARDS=1: bucket counts every 5 s (main view).
        if (DebugBillboards && includeSharedBillboards && Environment.TickCount64 - debugBillboardsLog > 5000)
        {
            debugBillboardsLog = Environment.TickCount64;
            RenderLog.Info($"Billboards: standard {instances.Count}, additive {additiveInstances.Count}, " +
                           $"LDR/PostPP {ldrInstances.Count}, persistent {sharedData?.PersistentBillboardsCount ?? 0}, " +
                           $"custom-view {customBillboards} (skipped {skippedBillboards})");
        }
        skippedBillboards = 0;
        customBillboards = 0;
    }

    private static readonly bool DebugBillboards = Environment.GetEnvironmentVariable("VULKAN_DEBUG_BILLBOARDS") == "1";
    private long debugBillboardsLog;
    private int skippedBillboards;
    private int customBillboards;

    // Stock AdditiveBottom/AdditiveTop: additive into the resolved HDR scene colour, after the particles (the scene
    // colour and depth are shader-readable then). Uses this frame's lists from Record.
    public void RecordAdditive(VkCommandBuffer commands, SceneTargets targets, CameraState camera, ulong frameConstants)
    {
        if (additiveInstances.Count == 0)
            return;
        var api = context.Device.Api;
        TransitionColor(commands, targets, VkImageLayout.ColorAttachmentOptimal);
        var attachment = new VkRenderingAttachmentInfo
        {
            imageView = targets.Color.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Load,
            storeOp = VkAttachmentStoreOp.Store,
        };
        var info = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, targets.Extent.width, targets.Extent.height),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &attachment,
        };
        api.vkCmdBeginRendering(commands, &info);
        DrawList(commands, targets.Extent, additivePipeline, additiveInstances, frameConstants,
            targets.DepthLayout == VkImageLayout.ShaderReadOnlyOptimal ? targets.DepthSlot : 0u, camera.Near, 0);
        api.vkCmdEndRendering(commands);
        TransitionColor(commands, targets, VkImageLayout.ShaderReadOnlyOptimal);
    }

    private void TransitionColor(VkCommandBuffer commands, SceneTargets targets, VkImageLayout layout)
    {
        var old = targets.ColorLayout;
        if (old == layout)
            return;
        var toAttachment = layout == VkImageLayout.ColorAttachmentOptimal;
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = toAttachment ? VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ColorAttachmentOutput
                : VkPipelineStageFlags2.ColorAttachmentOutput,
            srcAccessMask = toAttachment ? VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.ColorAttachmentWrite
                : VkAccessFlags2.ColorAttachmentWrite,
            dstStageMask = toAttachment ? VkPipelineStageFlags2.ColorAttachmentOutput
                : VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader,
            dstAccessMask = toAttachment ? VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite
                : VkAccessFlags2.ShaderSampledRead,
            oldLayout = old,
            newLayout = layout,
            image = targets.Color.Handle,
            subresourceRange = targets.Color.FullRange,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
        targets.ColorLayout = layout;
    }

    // Stock LDR/PostPP: premultiplied over the tonemapped image, inside the caller's swapchain rendering pass (after
    // FXAA, before the GUI). Depth-tested against the scene depth (scaled when the scene is supersampled).
    public void RecordLdr(VkCommandBuffer commands, VkFormat format, VkExtent2D extent, SceneTargets targets,
        CameraState camera, ulong frameConstants, bool srgbTarget)
    {
        if (ldrInstances.Count == 0 || frameConstants == 0)
            return;
        if (ldrPipeline == VkPipeline.Null || ldrFormat != format)
        {
            var old = ldrPipeline;
            if (old != VkPipeline.Null)
                context.Release(() => context.Device.Api.vkDestroyPipeline(old, null));
            ldrPipeline = new GraphicsPipelineBuilder
            {
                Code = ShaderBytecode.Billboard.Code.ToArray(),
                VertexEntry = ShaderBytecode.Billboard.VertexMain,
                FragmentEntry = ShaderBytecode.Billboard.FragmentDirect,
                ColorFormats = [format],
                BlendStates = [PremultipliedBlend],
                DepthFormat = VkFormat.Undefined,
                DepthTest = false,
                DepthWrite = false,
                CullMode = VkCullModeFlags.None,
                Topology = VkPrimitiveTopology.TriangleList,
            }.Build(context, "billboard-ldr");
            ldrFormat = format;
        }
        var depthScale = new Vector2(targets.Extent.width / (float)Math.Max(extent.width, 1u),
            targets.Extent.height / (float)Math.Max(extent.height, 1u));
        DrawList(commands, extent, ldrPipeline, ldrInstances, frameConstants,
            targets.DepthLayout == VkImageLayout.ShaderReadOnlyOptimal ? targets.DepthSlot : 0u, camera.Near, 0,
            srgbTarget ? 0u : 1u, depthScale);
    }

    private void DrawList(VkCommandBuffer commands, VkExtent2D extent, VkPipeline pipeline,
        List<BillboardInstance> source, ulong frameConstants, uint depthTexture, float nearPlane, ulong visibility,
        uint encodeSrgb = 0, Vector2? depthScale = null)
    {
        if (source.Count == 0)
            return;

        var count = Math.Min(source.Count, MaxBillboards);
        var allocation = context.Transient.Allocate<BillboardInstance>(count);
        var output = allocation.AsSpan<BillboardInstance>(count);
        for (var i = 0; i < count; i++)
            output[i] = source[i];

        var api = context.Device.Api;
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);

        var viewport = new VkViewport(0, 0, extent.width, extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);

        var push = new PushConstants
        {
            Instances = allocation.Address,
            Frame = frameConstants,
            Count = (uint)count,
            DepthTexture = depthTexture,
            NearPlane = nearPlane,
            Visibility = visibility,
            EncodeSrgb = encodeSrgb,
            DepthScale = depthScale ?? Vector2.One,
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 6, (uint)count, 0, 0);
    }

    // AddPointBillboard/AddLineBillboard mirror MyBillboardsHelper11, including material colour.
    // actorRecord: record index of the owning actor (flames of occluded actors are skipped), -1 = none.
    public void AddPointBillboard(MyStringId materialId, Vector4 color, float intensity, Vector3D origin,
        float radius, float angle, int actorRecord = -1)
    {
        if (appendTarget.Count >= MaxBillboards || radius <= 0f)
            return;

        var view = (Vector3)(cameraPosition - origin);
        if (view.LengthSquared() < 1e-12f)
            return;
        view.Normalize();

        var right = Vector3.Cross(Vector3.Up, view);
        if (right.LengthSquared() < 1e-8f)
            right = Vector3.Cross(Vector3.Forward, view);
        right.Normalize();
        var up = Vector3.Cross(view, right);

        var c = MathF.Cos(angle);
        var s = MathF.Sin(angle);
        var rx = right * c + up * s;
        var ry = up * c - right * s;

        var p0 = origin - rx * radius - ry * radius;
        var p1 = origin + rx * radius - ry * radius;
        var p2 = origin + rx * radius + ry * radius;
        var p3 = origin - rx * radius + ry * radius;
        AddWorld(appendTarget, materialId, DebugThrusters ? new Vector4(1f, 0f, 1f, 1f) : color,
            DebugThrusters ? 50f : intensity, p0, p1, p2, p3, Vector2.Zero, Vector2.One, 0f,
            FlagPointGlow | appendFlags | (DebugThrusters ? FlagDebugNoDepth : 0u) | RecordFlags(actorRecord));
    }

    public void AddLineBillboard(MyStringId materialId, Vector4 color, float intensity, Vector3D origin,
        Vector3 direction, float length, float thickness, int actorRecord = -1)
    {
        if (appendTarget.Count >= MaxBillboards || length <= 0f || thickness <= 0f)
            return;

        var dir = direction;
        if (dir.LengthSquared() < 1e-12f)
            return;
        dir.Normalize();

        var view = (Vector3)(cameraPosition - origin);
        if (view.LengthSquared() < 1e-12f)
            return;
        view.Normalize();

        var side = Vector3.Cross(dir, view);
        if (side.LengthSquared() < 1e-8f)
            side = Vector3.Cross(Vector3.Up, view);
        if (side.LengthSquared() < 1e-8f)
            side = Vector3.Right;
        side.Normalize();
        side *= thickness;

        var toCamera = cameraPosition - origin;
        toCamera.Normalize();
        var alignment = Math.Abs(Vector3.Dot(toCamera, dir));
        var attenuation = (1f - MathF.Pow(1f - alignment, 30f)) * 0.5f;
        color = new Vector4(color.X * attenuation, color.Y * attenuation, color.Z * attenuation, color.W);

        var end = origin + dir * length;
        var p0 = origin - side;
        var p1 = origin + side;
        var p2 = end + side;
        var p3 = end - side;
        AddWorld(appendTarget, materialId, color, intensity, p0, p1, p2, p3, Vector2.Zero, Vector2.One, 0f,
            FlagLine | appendFlags); // no record: a long flame from a hidden thruster still shows past the hull (depth-tested per pixel)
    }

    // Flags bits 8..31: owning actor record + 1 (Billboard.slang skips the quad when that record is occluded).
    private static uint RecordFlags(int actorRecord) =>
        actorRecord >= 0 && actorRecord < (1 << 24) - 1 ? (uint)(actorRecord + 1) << 8 : 0u;

    // Absolute world position at the time of the call; the camera position is assigned by Record.
    private Vector3D cameraPosition;

    private void AddWorld(List<BillboardInstance> target, MyStringId materialId, Vector4 color, float intensity,
        Vector3D p0, Vector3D p1, Vector3D p2, Vector3D p3, Vector2 uvOffset, Vector2 uvSize, float alphaCutout,
        uint extraFlags = 0, float billboardSoftScale = 1f)
    {
        if (target.Count >= MaxBillboards)
            return;

        var material = MyTransparentMaterials.GetMaterial(materialId);
        var texture = GetTexture(material);
        var singleChannel = texture is { Status: TextureCache.State.Ready } &&
                            texture.Image.Format is VkFormat.Bc4UnormBlock or VkFormat.Bc4SnormBlock or VkFormat.R8Unorm;

        var c = color;
        c.X *= intensity;
        c.Y *= intensity;
        c.Z *= intensity;

        var flags = extraFlags;
        if (material.AlphaCutout)
            flags |= FlagAlphaCutout;
        if (singleChannel)
            flags |= FlagSingleChannel;

        var camera = cameraPosition;
        Vector4 c0, c1, c2, c3;
        if (customClip is { } clip)
        {
            c0 = Vector4.Transform(new Vector4((Vector3)p0, 1f), clip);
            c1 = Vector4.Transform(new Vector4((Vector3)p1, 1f), clip);
            c2 = Vector4.Transform(new Vector4((Vector3)p2, 1f), clip);
            c3 = Vector4.Transform(new Vector4((Vector3)p3, 1f), clip);
            flags |= FlagClipSpace | FlagNoDepth;
        }
        else
        {
            c0 = new Vector4((Vector3)(p0 - camera), 1f);
            c1 = new Vector4((Vector3)(p1 - camera), 1f);
            c2 = new Vector4((Vector3)(p2 - camera), 1f);
            c3 = new Vector4((Vector3)(p3 - camera), 1f);
        }
        target.Add(new BillboardInstance
        {
            P0 = c0,
            P1 = c1,
            P2 = c2,
            P3 = c3,
            Color = c,
            UvRect = new Vector4(
                material.UVOffset.X + uvOffset.X,
                material.UVOffset.Y + uvOffset.Y,
                material.UVSize.X * uvSize.X,
                material.UVSize.Y * uvSize.Y),
            Texture = TextureCache.SlotOf(texture),
            Flags = flags,
            AlphaCutout = alphaCutout,
            SoftScale = billboardSoftScale * material.SoftParticleDistanceScale,
        });
    }

    private void Append(MyBillboard billboard, CameraState camera, SceneActors actors)
    {
        if (billboard == null)
            return;
        // Stock MyBillboardRenderer: CustomViewProjection indexes MyRenderProxy.BillboardsViewProjectionRead
        // (block-builder rotation hints: a small cube in a corner viewport). Positions are not camera-relative;
        // they go through ViewAtZero * Projection, remapped into the viewport rectangle.
        var savedCamera = cameraPosition;
        if (billboard.CustomViewProjection != -1)
        {
            if (billboard is MyTriangleBillboard || !TryCustomClip(billboard.CustomViewProjection, out var clip,
                    out var projectionCamera))
            {
                skippedBillboards++;
                return;
            }
            customClip = clip;
            cameraPosition = projectionCamera;
            customBillboards++;
        }
        switch (billboard.BlendType)
        {
            case MyBillboard.BlendTypeEnum.Standard:
                appendTarget = instances;
                appendFlags = 0u;
                break;
            case MyBillboard.BlendTypeEnum.AdditiveBottom:
                appendTarget = additiveInstances;
                appendFlags = 0u;
                break;
            case MyBillboard.BlendTypeEnum.AdditiveTop:
                appendTarget = additiveInstances;
                appendFlags = FlagNoDepth;
                break;
            default: // LDR (= SDR), PostPP
                appendTarget = ldrInstances;
                appendFlags = 0u;
                break;
        }
        try
        {
            AppendRouted(billboard, actors);
        }
        finally
        {
            appendTarget = instances;
            appendFlags = 0u;
            customClip = null;
            cameraPosition = savedCamera;
        }
    }

    private bool TryCustomClip(int id, out Matrix clip, out Vector3D projectionCamera)
    {
        clip = default;
        projectionCamera = default;
        var matrices = MyRenderProxy.BillboardsViewProjectionRead;
        if (matrices == null || !matrices.TryGetValue(id, out var vp) || ViewportResolution.X <= 0f ||
            ViewportResolution.Y <= 0f)
            return false;

        // Stock TransferDataCustomProjections: scale/offset NDC into the viewport rectangle (D3D, y up).
        var res = ViewportResolution;
        var viewport = new Matrix(
            vp.Viewport.Width / res.X, 0f, 0f, 0f,
            0f, vp.Viewport.Height / res.Y, 0f, 0f,
            0f, 0f, 1f, 0f,
            vp.Viewport.OffsetX / res.X, (res.Y - vp.Viewport.OffsetY - vp.Viewport.Height) / res.Y, 0f, 1f);
        clip = vp.ViewAtZero * vp.Projection * viewport;
        // D3D -> Vulkan: clip y points down.
        clip.M12 = -clip.M12;
        clip.M22 = -clip.M22;
        clip.M32 = -clip.M32;
        clip.M42 = -clip.M42;
        projectionCamera = vp.CameraPosition;
        return true;
    }

    private void AppendRouted(MyBillboard billboard, SceneActors actors)
    {

        var p0 = billboard.Position0;
        var p1 = billboard.Position1;
        var p2 = billboard.Position2;
        var p3 = billboard.Position3;
        var direction = billboard.Position1;

        if (billboard.ParentID != uint.MaxValue)
        {
            var parent = actors.Find(billboard.ParentID);
            if (parent != null)
            {
                var world = actors.GetWorldMatrix(parent);
                if (billboard.LocalType == MyBillboard.LocalTypeEnum.Line)
                {
                    p0 = Vector3D.Transform(p0, world);
                    direction = Vector3D.TransformNormal(direction, world);
                }
                else if (billboard.LocalType == MyBillboard.LocalTypeEnum.Point)
                {
                    p0 = Vector3D.Transform(p0, world);
                }
                else
                {
                    p0 = Vector3D.Transform(p0, world);
                    p1 = Vector3D.Transform(p1, world);
                    p2 = Vector3D.Transform(p2, world);
                    p3 = Vector3D.Transform(p3, world);
                }
            }
        }

        var color = billboard.Color;
        color.X *= billboard.ColorIntensity;
        color.Y *= billboard.ColorIntensity;
        color.Z *= billboard.ColorIntensity;

        if (billboard.LocalType == MyBillboard.LocalTypeEnum.Point)
        {
            AddPointBillboard(billboard.Material, color, 1f, p0, (float)p2.X, (float)p2.Y);
            return;
        }

        if (billboard.LocalType == MyBillboard.LocalTypeEnum.Line)
        {
            AddLineBillboard(billboard.Material, color, 1f, p0, direction, (float)p2.X, (float)p2.Y);
            return;
        }

        var before = appendTarget.Count;
        AddWorld(appendTarget, billboard.Material, color, 1f, p0, p1, p2, p3, billboard.UVOffset, billboard.UVSize,
            billboard.AlphaCutout, appendFlags, billboard.SoftParticleDistanceScale);

        // Stock MyBillboardRenderer: a triangle billboard replaces the quad texcoords with UV0..UV2 (no material
        // UV rect or atlas) and repeats P0 as the fourth corner.
        if (billboard is MyTriangleBillboard triangle && appendTarget.Count > before)
        {
            var last = appendTarget.Count - 1;
            var instance = appendTarget[last];
            instance.UvRect = new Vector4(triangle.UV0.X, triangle.UV0.Y, triangle.UV1.X, triangle.UV1.Y);
            instance.P0.W = triangle.UV2.X;
            instance.P1.W = triangle.UV2.Y;
            instance.Flags |= FlagTriangle;
            appendTarget[last] = instance;
        }
    }

    // Per material: the normalized path was rebuilt (two string.Replace) and looked up for every billboard every frame
    // (~38 KB/frame of garbage at 280 billboards). Kept until the entry is unloaded or the material's texture changes.
    private readonly Dictionary<MyTransparentMaterial, (string Texture, TextureCache.Entry Entry)> materialTextures =
        new(ReferenceEqualityComparer.Instance);

    private TextureCache.Entry GetTexture(MyTransparentMaterial material)
    {
        if (material == null)
            return LoadTexture(null);
        if (materialTextures.TryGetValue(material, out var cached) && !cached.Entry.Unloaded &&
            ReferenceEquals(cached.Texture, material.Texture))
            return cached.Entry;
        var entry = LoadTexture(material);
        if (entry != null)
            materialTextures[material] = (material.Texture, entry);
        return entry;
    }

    private TextureCache.Entry LoadTexture(MyTransparentMaterial material)
    {
        var path = material?.Texture;
        if (string.IsNullOrEmpty(path) || path.EndsWith("FAKE.dds", StringComparison.OrdinalIgnoreCase))
            path = "Textures\\Particles\\EngineThrustMiddle.dds";

        return textures.Get(path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar),
            waitTillLoaded: false, TextureCache.TextureKind.ColorMetal);
    }

    // Camera is set by Record before appending shared/generated billboards.
    public void SetCamera(Vector3D position) => cameraPosition = position;

    public void Dispose()
    {
        var api = context.Device.Api;
        var handle = pipeline;
        var probe = probePipeline;
        var additive = additivePipeline;
        var ldr = ldrPipeline;
        context.Release(() =>
        {
            api.vkDestroyPipeline(handle, null);
            api.vkDestroyPipeline(probe, null);
            api.vkDestroyPipeline(additive, null);
            if (ldr != VkPipeline.Null)
                api.vkDestroyPipeline(ldr, null);
        });
    }
}
