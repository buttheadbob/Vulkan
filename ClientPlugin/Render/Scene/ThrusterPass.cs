using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;

namespace ClientPlugin.Render.Scene;

// Procedural volumetric thruster exhaust (Shaders/Scene/Thruster.slang). ThrusterEffects turns the game's flame
// layout into one plume instance and one nozzle-glow instance per flame dummy; this pass uploads them to transient
// memory and draws one screen-space bounding quad per instance. The fragment shader does the rest (ray clipping,
// density integration, soft intersection with the scene depth). Main view: weighted-blended OIT targets, drawn in
// the same depth-less OIT scope as the billboards (scene depth readable). Probe: additive emission into the face.
internal sealed unsafe class ThrusterPass : IDisposable
{
    public const int MaxInstances = 8192;

    // Must match Shaders/Scene/Thruster.slang (ThrusterInstance, 112 bytes)
    [StructLayout(LayoutKind.Sequential)]
    internal struct Instance
    {
        public Vector4 Origin;    // xyz: camera-relative nozzle exit centre, w: nozzle radius r0 (m)
        public Vector4 Direction; // xyz: unit exhaust direction (away from the block), w: plume length (m), 0 = none
        public Vector4 Side;      // xyz: unit vector perpendicular to Direction (turbulence frame), w: noise scroll
        public Vector4 Color;     // rgb: linear radiance of the flame body, w: thrust 0..1
        public Vector4 Shape;     // x: tip width - 1, y: turbulence, z: shock diamonds, w: optical density per radius
        public uint Kind;         // ThrusterEffects.Kind
        public uint Flags;        // FlagDisc, FlagDebug
        public uint Record;       // owning actor record + 1 (0 = none) for the per-actor occlusion result
        public float Glow;        // nozzle glow radiance at the disc centre (linear)
        public Vector4 Extent;    // xy: half extents (m) of a wide nozzle along Side / its perpendicular, beyond the radius
    }

    internal const uint FlagDisc = 1u;
    internal const uint FlagDebug = 16u;

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public ulong Instances;
        public ulong Frame;
        public ulong Visibility;
        public uint Count;
        public uint DepthTexture;
        public float NearPlane;
        public float Time;
        public float PixelAngle;
        public uint Probe;
        public Vector2 Resolution;
    }

    // Thruster flames of occluded actors are not drawn (stock: Owner.OccludedState). VulkanRender supplies the
    // actor -> record lookup and the occlusion visibility of this frame (same values as BillboardPass).
    public Func<uint, int> ActorRecord { get; set; }
    public ulong OcclusionVisibility { get; set; }

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    private readonly VkPipeline probePipeline;
    private readonly List<Instance> instances = new();

    private static readonly VkPipelineColorBlendAttachmentState ProbeAdditive = new()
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

    public ThrusterPass(GpuContext context)
    {
        this.context = context;
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Thruster.Code.ToArray(),
            VertexEntry = ShaderBytecode.Thruster.VertexMain,
            FragmentEntry = ShaderBytecode.Thruster.FragmentMain,
            ColorFormats = [SceneTargets.OitAccumFormat, SceneTargets.OitRevealFormat],
            BlendStates = [BillboardPass.OitAccumBlend, BillboardPass.OitRevealBlend],
            // No depth attachment: the fragment shader clips the plume against the resolved scene depth per pixel.
            DepthFormat = VkFormat.Undefined,
            DepthTest = false,
            DepthWrite = false,
            CullMode = VkCullModeFlags.None,
            Topology = VkPrimitiveTopology.TriangleList,
        }.Build(context, "thruster");

        probePipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Thruster.Code.ToArray(),
            VertexEntry = ShaderBytecode.Thruster.VertexMain,
            FragmentEntry = ShaderBytecode.Thruster.FragmentProbe,
            // The probe face pass has the scene's three colour attachments; only colour is written.
            ColorFormats = [SceneTargets.ColorFormat, SceneTargets.GBufferFormat, SceneTargets.GBufferFormat],
            BlendStates = [ProbeAdditive, SceneTargets.NoColorWrite, SceneTargets.NoColorWrite],
            DepthFormat = SceneTargets.DepthFormat,
            DepthTest = true, // quad depth = nearest point of the plume's bounding volume (coarse, probe only)
            DepthWrite = false,
            DepthCompare = VkCompareOp.GreaterOrEqual, // reverse Z
            CullMode = VkCullModeFlags.None,
            Topology = VkPrimitiveTopology.TriangleList,
        }.Build(context, "thruster-probe");
    }

    // Main view. Must be recorded inside the depth-less OIT rendering scope (after the scene depth became
    // shader-readable), e.g. right after BillboardPass.Record.
    public void Record(VkCommandBuffer commands, SceneTargets targets, CameraState camera, SceneActors actors,
        ulong frameConstants, ThrusterEffects thrusterEffects)
    {
        instances.Clear();
        thrusterEffects?.Append(this, camera, actors);
        Draw(commands, targets.Extent, pipeline, frameConstants, targets.DepthSlot, camera, OcclusionVisibility,
            thrusterEffects?.Time ?? 0f, probe: false);
    }

    // One face of the reflection probe (inside the face's rendering scope, after the opaque scene and the
    // billboards). No scene depth is readable there; the hardware depth test uses the quad's conservative depth.
    public void RecordProbe(VkCommandBuffer commands, SceneTargets targets, CameraState probeCamera,
        SceneActors actors, ulong frameConstants, ThrusterEffects thrusterEffects)
    {
        instances.Clear();
        thrusterEffects?.Append(this, probeCamera, actors);
        Draw(commands, targets.Extent, probePipeline, frameConstants, 0, probeCamera, 0, thrusterEffects?.Time ?? 0f,
            probe: true);
    }

    internal void Add(in Instance instance)
    {
        if (instances.Count < MaxInstances)
            instances.Add(instance);
    }

    private void Draw(VkCommandBuffer commands, VkExtent2D extent, VkPipeline drawPipeline, ulong frameConstants,
        uint depthTexture, CameraState camera, ulong visibility, float time, bool probe)
    {
        if (instances.Count == 0 || frameConstants == 0)
            return;

        var count = instances.Count;
        var allocation = context.Transient.Allocate<Instance>(count);
        var output = allocation.AsSpan<Instance>(count);
        for (var i = 0; i < count; i++)
            output[i] = instances[i];

        var api = context.Device.Api;
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, drawPipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);

        var viewport = new VkViewport(0, 0, extent.width, extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);

        var fov = camera.FovV > 0f ? camera.FovV : MathF.PI / 2f;
        var push = new PushConstants
        {
            Instances = allocation.Address,
            Frame = frameConstants,
            Visibility = visibility,
            Count = (uint)count,
            DepthTexture = depthTexture,
            NearPlane = camera.Near > 0f ? camera.Near : 0.05f,
            Time = time,
            PixelAngle = 2f * MathF.Tan(fov * 0.5f) / Math.Max(extent.height, 1u),
            Probe = probe ? 1u : 0u,
            Resolution = new Vector2(extent.width, extent.height),
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 6, (uint)count, 0, 0);
    }

    public void Dispose()
    {
        var api = context.Device.Api;
        var main = pipeline;
        var probe = probePipeline;
        context.Release(() =>
        {
            api.vkDestroyPipeline(main, null);
            api.vkDestroyPipeline(probe, null);
        });
    }
}
