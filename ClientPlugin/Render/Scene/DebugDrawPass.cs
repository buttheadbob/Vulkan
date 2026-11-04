using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using VRageMath;
using VRageRender.Messages;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Minimal debug overlay pass. The voxel clipboard draws the planet placement preview as a
// DebugDrawSphere; without this the preview is invisible and a planet cannot be positioned.
// Spheres are rendered as three great circles with depth testing off so the preview stays visible.
internal sealed class DebugDrawPass : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DebugVertex
    {
        public Vector4 Position; // camera-relative, w = 1
        public Vector4 Color;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DebugPush
    {
        public Vector4 ViewProjection0;
        public Vector4 ViewProjection1;
        public Vector4 ViewProjection2;
        public Vector4 ViewProjection3;
        public ulong Vertices;
    }

    private const int Segments = 48;

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    private readonly List<MyRenderMessageDebugDrawSphere> spheres = new();
    private readonly List<DebugVertex> vertices = new();
    private readonly bool testSphere;

    public DebugDrawPass(GpuContext context, VkSampleCountFlags samples)
    {
        this.context = context;
        testSphere = Environment.GetEnvironmentVariable("VULKAN_TEST_DEBUG_SPHERE") == "1";

        var blend = new VkPipelineColorBlendAttachmentState
        {
            blendEnable = true,
            srcColorBlendFactor = VkBlendFactor.SrcAlpha,
            dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            colorBlendOp = VkBlendOp.Add,
            srcAlphaBlendFactor = VkBlendFactor.One,
            dstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            alphaBlendOp = VkBlendOp.Add,
            colorWriteMask = VkColorComponentFlags.All,
        };
        var noWrite = new VkPipelineColorBlendAttachmentState
        {
            blendEnable = false,
            colorWriteMask = VkColorComponentFlags.None,
        };

        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.DebugDraw.Code.ToArray(),
            VertexEntry = ShaderBytecode.DebugDraw.VertexMain,
            FragmentEntry = ShaderBytecode.DebugDraw.FragmentMain,
            ColorFormats = SceneTargets.MainColorFormats,
            DepthFormat = SceneTargets.DepthFormat,
            Topology = VkPrimitiveTopology.LineList,
            CullMode = VkCullModeFlags.None,
            DepthTest = false,
            DepthWrite = false,
            Samples = samples,
            BlendStates = [blend, noWrite, noWrite, noWrite],
        }.Build(context, "debug-draw");
    }

    public void Add(MyRenderMessageDebugDrawSphere message) => spheres.Add(message);

    // Renderer-side markers (world position, radius, colour), cleared with the game's spheres each frame.
    private readonly List<(Vector3D Position, float Radius, Vector4 Color)> markers = new();

    public void AddMarker(Vector3D position, float radius, Vector4 color) => markers.Add((position, radius, color));

    public void Clear()
    {
        spheres.Clear();
        markers.Clear();
    }

    public unsafe void Record(VkCommandBuffer commands, CameraState camera)
    {
        if (spheres.Count == 0 && markers.Count == 0)
            return;

        vertices.Clear();
        foreach (var marker in markers)
        {
            var center = (Vector3)(marker.Position - camera.Position);
            AddCircle(center, marker.Radius, marker.Color, 0);
            AddCircle(center, marker.Radius, marker.Color, 1);
            AddCircle(center, marker.Radius, marker.Color, 2);
        }
        foreach (var sphere in spheres)
        {
            var center = (Vector3)(sphere.Position - camera.Position);
            var color = new Vector4(
                sphere.Color.R / 255f, sphere.Color.G / 255f, sphere.Color.B / 255f, sphere.Alpha);
            AddCircle(center, sphere.Radius, color, 0); // XY
            AddCircle(center, sphere.Radius, color, 1); // XZ
            AddCircle(center, sphere.Radius, color, 2); // YZ
        }

        if (spheres.Count == 0 && testSphere)
        {
            // Development test: a small wireframe sphere in front of the camera.
            var forward = -new Vector3(camera.ViewAt0.M31, camera.ViewAt0.M32, camera.ViewAt0.M33);
            var center = new Vector3(0f, 0f, 0f) + forward * 30f;
            AddCircle(center, 10f, new Vector4(0.2f, 1f, 0.2f, 1f), 0);
            AddCircle(center, 10f, new Vector4(0.2f, 1f, 0.2f, 1f), 1);
            AddCircle(center, 10f, new Vector4(0.2f, 1f, 0.2f, 1f), 2);
        }

        if (vertices.Count == 0)
            return;

        var allocation = context.Transient.Allocate<DebugVertex>(vertices.Count);
        var destination = allocation.AsSpan<DebugVertex>(vertices.Count);
        for (var i = 0; i < vertices.Count; i++)
            destination[i] = vertices[i];

        var vp = Matrix.Transpose(camera.JitteredViewProjectionAt0);
        var push = new DebugPush
        {
            ViewProjection0 = new Vector4(vp.M11, vp.M12, vp.M13, vp.M14),
            ViewProjection1 = new Vector4(vp.M21, vp.M22, vp.M23, vp.M24),
            ViewProjection2 = new Vector4(vp.M31, vp.M32, vp.M33, vp.M34),
            ViewProjection3 = new Vector4(vp.M41, vp.M42, vp.M43, vp.M44),
            Vertices = allocation.Address,
        };

        var api = context.Device.Api;
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(DebugPush), &push);
        api.vkCmdDraw(commands, (uint)vertices.Count, 1, 0, 0);
    }

    private void AddCircle(Vector3 center, float radius, Vector4 color, int plane)
    {
        var previous = Point(center, radius, 0, plane);
        for (var i = 1; i <= Segments; i++)
        {
            var current = Point(center, radius, i, plane);
            vertices.Add(new DebugVertex { Position = new Vector4(previous, 1f), Color = color });
            vertices.Add(new DebugVertex { Position = new Vector4(current, 1f), Color = color });
            previous = current;
        }
    }

    private static Vector3 Point(Vector3 center, float radius, int index, int plane)
    {
        var angle = MathF.PI * 2f * index / Segments;
        var c = MathF.Cos(angle) * radius;
        var s = MathF.Sin(angle) * radius;
        return plane switch
        {
            1 => center + new Vector3(c, 0f, s),
            2 => center + new Vector3(0f, c, s),
            _ => center + new Vector3(c, s, 0f),
        };
    }

    public unsafe void Dispose()
    {
        var api = context.Device.Api;
        var handle = pipeline;
        context.Release(() => api.vkDestroyPipeline(handle, null));
    }
}
