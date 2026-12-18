using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Models;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;

namespace VulkanSmokeTest;

// --meshlets [--draws N] [--max-draws N] [--frames N] [--gpu]: draws one scene through the plugin's vertex depth pre-pass and
// through its task + mesh pre-pass (same SPIR-V, MeshletBuilder and buffer layouts as the game) and compares the depth
// images. Run with VULKAN_MESHLETS=1, FIRST on the software driver, where a mistake is a wrong picture or a CPU fault
// instead of a GPU hang:
//   VK_DRIVER_FILES=/usr/share/vulkan/icd.d/lvp_icd.json VULKAN_ALLOW_CPU=1 VULKAN_MESHLETS=1 VulkanSmokeTest --meshlets
internal static unsafe class MeshletTest
{
    private const uint Size = 1024;
    private const ulong FenceTimeout = 5_000_000_000; // 5 s

    // The layouts below mirror ModelPass.cs / GpuSceneDraws.cs / ModelCache.cs (those files need the whole game).
    [StructLayout(LayoutKind.Sequential)]
    private struct ModelVertex
    {
        public Vector4 Position;
        public Vector2 Texcoord;
        public uint Normal;
        public uint Tangent;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Material
    {
        public Vector4 ColorMulEmissive;
        public uint ColorMetal, NormalGloss, Extensions, Alphamask, Flags;
        public float DepthBias;
        public uint Pad0, Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DrawData
    {
        public Vector4 World0, World1, World2, World3, ColorMaskHsv;
        public Material Material;
        public ulong Vertices, Indices;
        public uint IndexStart, IndexCount, Pad0, Pad1;
        public ulong Instances;
        public uint InstanceStart, InstanceCount, Pad2, MeshletStart;
        public Vector4 PrevWorld0, PrevWorld1, PrevWorld2;
        public ulong InstanceIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GenericInstance
    {
        public Vector4 Row0, Row1, Row2, ColorMaskHsv;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public Vector4 World0, World1, World2, World3, ColorMaskHsv;
        public ulong Frame, Material, Vertices, Instances;
        public uint InstanceStart;
        public ulong DrawData;
    }

    private const uint NoCull = 1u << 31, NoCone = 1u << 30; // Model.slang MeshletNoCull / MeshletNoCone
    private const uint Instanced = 1u << 6, GenericInstanced = 1u << 10;

    private sealed class Mesh
    {
        public ModelVertex[] Vertices;
        public uint[] Indices;
        public uint VertexStart, IndexStart;
        public int MeshletCount;
        public uint DescriptorStart;
    }

    public static int Run(VulkanInstance instance, VulkanDevice device, string[] args)
    {
        if (sizeof(DrawData) != 240 || sizeof(Push) != 128 || sizeof(ModelVertex) != 32)
            return Fail($"struct sizes {sizeof(DrawData)} {sizeof(Push)} {sizeof(ModelVertex)}");
        if (!device.MeshShaders)
            return Fail("mesh shaders are not enabled (set VULKAN_MESHLETS=1)");
        int Arg(string name, int fallback)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 ? int.Parse(args[i + 1]) : fallback;
        }
        // Real hardware only on request: a mistake there can hang the GPU and take the desktop session down.
        VkPhysicalDeviceProperties properties;
        instance.Api.vkGetPhysicalDeviceProperties(device.PhysicalDevice, &properties);
        var software = properties.deviceType == VkPhysicalDeviceType.Cpu;
        if (!software && Array.IndexOf(args, "--gpu") < 0)
            return Fail("this is a real GPU: pass --gpu to run the task + mesh path on it");
        Console.WriteLine($"device type {properties.deviceType}");
        var timestampMs = properties.limits.timestampPeriod / 1e6;
        var drawCount = Arg("--draws", 64);
        var maxDraws = (uint)Arg("--max-draws", drawCount);
        var frames = Arg("--frames", 1);

        using var context = new GpuContext(instance, device);
        var api = device.Api;

        // Geometry: a box (6 small meshlets), a sphere under 32 meshlets and one well above (several task groups).
        Mesh[] meshes = [Box(), Sphere(24, 16), Sphere(96, 64)];
        var vertices = new List<ModelVertex>();
        var indices = new List<uint>();
        var pool = new List<uint>();
        foreach (var mesh in meshes)
        {
            mesh.VertexStart = (uint)vertices.Count;
            mesh.IndexStart = (uint)indices.Count;
            vertices.AddRange(mesh.Vertices);
            indices.AddRange(mesh.Indices);
            var positions = Array.ConvertAll(mesh.Vertices, v => v.Position);
            var built = MeshletBuilder.Build(mesh.Indices, positions, [(0, mesh.Indices.Length)]);
            mesh.MeshletCount = built.MeshletCount;
            mesh.DescriptorStart = (uint)pool.Count;
            var packed = built.Pack((uint)pool.Count);
            pool.AddRange(packed);
            var error = MeshletBuilder.Validate(packed, mesh.DescriptorStart, built, mesh.Vertices.Length);
            if (error != null)
                return Fail("meshlet validation: " + error);
            Console.WriteLine($"mesh: {mesh.Vertices.Length} vertices, {mesh.Indices.Length / 3} triangles, {mesh.MeshletCount} meshlets");
        }

        const VkBufferUsageFlags Storage = VkBufferUsageFlags.StorageBuffer;
        using var vertexBuffer = Upload(context, vertices.ToArray(), Storage);
        using var indexBuffer = Upload(context, indices.ToArray(), Storage | VkBufferUsageFlags.IndexBuffer);
        using var poolBuffer = Upload(context, pool.ToArray(), Storage);

        // Every draw gets its own transform, so a wrong draw index shows as a depth difference.
        var random = new Random(1234);
        var instances = new List<GenericInstance>();
        var draws = new DrawData[drawCount];
        for (var i = 0; i < drawCount; i++)
        {
            var world = Matrix.CreateFromYawPitchRoll(random.NextSingle() * 6f, random.NextSingle() * 6f, random.NextSingle() * 6f) *
                        Matrix.CreateScale(0.6f + random.NextSingle()) *
                        Matrix.CreateTranslation((random.NextSingle() - 0.5f) * 40f, (random.NextSingle() - 0.5f) * 40f, -12f - random.NextSingle() * 40f);
            var draw = new DrawData
            {
                World0 = new Vector4(world.M11, world.M21, world.M31, world.M41),
                World1 = new Vector4(world.M12, world.M22, world.M32, world.M42),
                World2 = new Vector4(world.M13, world.M23, world.M33, world.M43),
                World3 = new Vector4(0, 0, 0, 1),
                InstanceCount = 1,
            };
            draw.PrevWorld0 = draw.World0;
            draw.PrevWorld1 = draw.World1;
            draw.PrevWorld2 = draw.World2;
            if (i % 4 == 3)
            {
                draw.Material.Flags = Instanced | GenericInstanced;
                draw.InstanceStart = (uint)instances.Count;
                draw.InstanceCount = (uint)(2 + i % 5);
                for (var n = 0; n < draw.InstanceCount; n++)
                {
                    var local = Matrix.CreateFromYawPitchRoll(random.NextSingle() * 6f, 0.3f, 0f) *
                                Matrix.CreateTranslation(n * 3f, random.NextSingle() * 2f, 0f);
                    instances.Add(new GenericInstance
                    {
                        Row0 = new Vector4(local.M11, local.M21, local.M31, local.M41),
                        Row1 = new Vector4(local.M12, local.M22, local.M32, local.M42),
                        Row2 = new Vector4(local.M13, local.M23, local.M33, local.M43),
                    });
                }
            }
            draws[i] = draw;
        }
        using var instanceBuffer = Upload(context, instances.ToArray(), Storage);

        var indexedCommands = new uint[drawCount * 5];
        var meshCommands = new uint[drawCount * 3];
        for (var i = 0; i < drawCount; i++)
        {
            var mesh = meshes[i % meshes.Length];
            ref var draw = ref draws[i];
            draw.Vertices = vertexBuffer.DeviceAddress + mesh.VertexStart * (ulong)sizeof(ModelVertex);
            draw.Indices = indexBuffer.DeviceAddress;
            draw.IndexStart = mesh.IndexStart;
            draw.IndexCount = (uint)mesh.Indices.Length;
            draw.Instances = draw.Material.Flags != 0 ? instanceBuffer.DeviceAddress : 0;
            draw.MeshletStart = mesh.DescriptorStart | (draw.Material.Flags != 0 ? NoCone : 0u);
            indexedCommands[i * 5] = draw.IndexCount;
            indexedCommands[i * 5 + 1] = draw.InstanceCount;
            indexedCommands[i * 5 + 2] = draw.IndexStart;
            meshCommands[i * 3] = ((uint)mesh.MeshletCount + 31u) / 32u;
            meshCommands[i * 3 + 1] = draw.InstanceCount;
            meshCommands[i * 3 + 2] = 1u;
        }
        using var drawBuffer = Upload(context, draws, Storage);
        for (var i = 0; i < drawCount; i++)
            draws[i].MeshletStart |= NoCull;
        using var drawBufferNoCull = Upload(context, draws, Storage);
        using var indexedBuffer = Upload(context, indexedCommands, VkBufferUsageFlags.IndirectBuffer);
        using var meshBuffer = Upload(context, meshCommands, VkBufferUsageFlags.IndirectBuffer);
        using var countBuffer = Upload(context, new[] { (uint)drawCount }, VkBufferUsageFlags.IndirectBuffer);

        // Frame constants: only the view-projection matters for depth; reverse Z, infinite far, Y flipped (as CameraState).
        var frame = new float[1024];
        var f = 1f / MathF.Tan(0.6f);
        const float Near = 0.05f;
        frame[0] = f;       // clip.x = f x
        frame[5] = -f;      // clip.y = -f y
        frame[11] = Near;   // clip.z = near
        frame[14] = -1f;    // clip.w = -z
        using var frameBuffer = Upload(context, frame, Storage);
        frame[28 + 3] = 97f; // colorizeHsv.w: debug view 97 = cull every meshlet
        using var frameBufferCulled = Upload(context, frame, Storage);

        // --mesh-spirv <file>: an experimental build of the mesh module (bisecting driver crashes).
        var meshCode = ShaderBytecode.ModelMesh.Code.ToArray();
        var spirvIndex = Array.IndexOf(args, "--mesh-spirv");
        if (spirvIndex >= 0)
            meshCode = MemoryMarshal.Cast<byte, uint>(System.IO.File.ReadAllBytes(args[spirvIndex + 1])).ToArray();
        GraphicsPipelineBuilder Builder(bool mesh) => new()
        {
            Code = mesh ? meshCode : ShaderBytecode.Model.Code.ToArray(),
            VertexEntry = mesh ? ShaderBytecode.ModelMesh.MeshMain : ShaderBytecode.Model.VertexMain,
            MeshStage = mesh,
            TaskEntry = mesh ? ShaderBytecode.ModelMesh.TaskMain : null,
            FragmentEntry = mesh ? ShaderBytecode.ModelMesh.FragmentDepth : ShaderBytecode.Model.FragmentDepth,
            ColorFormats = [],
            DepthFormat = VkFormat.D32Sfloat,
            DepthTest = true,
            DepthWrite = true,
            DepthCompare = VkCompareOp.GreaterOrEqual,
            CullMode = VkCullModeFlags.Back,
            FrontFace = VkFrontFace.Clockwise,
        };
        var vertexPipeline = Builder(false).Build(context, "smoke-depth-vertex");
        var meshPipeline = Builder(true).Build(context, "smoke-depth-mesh");
        Console.WriteLine("pipelines created");

        using var depth = GpuImage.Create2D(context, Size, Size, 1, 1, VkFormat.D32Sfloat,
            VkImageUsageFlags.DepthStencilAttachment | VkImageUsageFlags.TransferSrc);
        using var readback = GpuBuffer.Create(context, Size * Size * 4, VkBufferUsageFlags.TransferDst, hostVisible: true,
            hostCached: true);

        var queryInfo = new VkQueryPoolCreateInfo { queryType = VkQueryType.Timestamp, queryCount = 2 };
        VkQueryPool queryPool;
        api.vkCreateQueryPool(&queryInfo, null, &queryPool).CheckResult("vkCreateQueryPool");
        var timestamps = queryPool; // the lambda below captures this copy
        var gpuTimes = new Dictionary<string, List<double>>(); // per path: GPU time of the draws alone

        float[] Render(string name, bool mesh, GpuBuffer drawData, GpuBuffer frameConstants, uint limit)
        {
            var poolInfo = new VkCommandPoolCreateInfo { queueFamilyIndex = device.QueueFamily };
            api.vkCreateCommandPool(&poolInfo, null, out var commandPool).CheckResult("vkCreateCommandPool");
            var allocateInfo = new VkCommandBufferAllocateInfo
            {
                commandPool = commandPool,
                level = VkCommandBufferLevel.Primary,
                commandBufferCount = 1,
            };
            VkCommandBuffer commands;
            api.vkAllocateCommandBuffers(&allocateInfo, &commands).CheckResult("vkAllocateCommandBuffers");
            var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
            api.vkBeginCommandBuffer(commands, &begin).CheckResult("vkBeginCommandBuffer");

            Transition(api, commands, depth, VkImageLayout.Undefined, VkImageLayout.DepthAttachmentOptimal,
                VkPipelineStageFlags2.None, VkAccessFlags2.None,
                VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
                VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite);
            var attachment = new VkRenderingAttachmentInfo
            {
                imageView = depth.View,
                imageLayout = VkImageLayout.DepthAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
            };
            var rendering = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, Size, Size),
                layerCount = 1,
                pDepthAttachment = &attachment,
            };
            api.vkCmdResetQueryPool(commands, timestamps, 0, 2);
            api.vkCmdWriteTimestamp2(commands, VkPipelineStageFlags2.AllCommands, timestamps, 0);
            api.vkCmdBeginRendering(commands, &rendering);
            var viewport = new VkViewport(0, 0, Size, Size, 0, 1);
            var scissor = new VkRect2D(0, 0, Size, Size);
            api.vkCmdSetViewport(commands, 0, 1, &viewport);
            api.vkCmdSetScissor(commands, 0, 1, &scissor);
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, mesh ? meshPipeline : vertexPipeline);
            context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
            var push = new Push
            {
                Frame = frameConstants.DeviceAddress,
                Vertices = mesh ? poolBuffer.DeviceAddress : 0,
                DrawData = drawData.DeviceAddress,
            };
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0, (uint)sizeof(Push), &push);
            if (mesh)
                api.vkCmdDrawMeshTasksIndirectCountEXT(commands, meshBuffer.Handle, 0, countBuffer.Handle, 0, limit, 12);
            else
            {
                api.vkCmdBindIndexBuffer(commands, indexBuffer.Handle, 0, VkIndexType.Uint32);
                api.vkCmdDrawIndexedIndirectCount(commands, indexedBuffer.Handle, 0, countBuffer.Handle, 0, limit, 20);
            }
            api.vkCmdEndRendering(commands);
            api.vkCmdWriteTimestamp2(commands, VkPipelineStageFlags2.AllCommands, timestamps, 1);

            Transition(api, commands, depth, VkImageLayout.DepthAttachmentOptimal, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.LateFragmentTests, VkAccessFlags2.DepthStencilAttachmentWrite,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferRead);
            var region = new VkBufferImageCopy
            {
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Depth, 0, 0, 1),
                imageExtent = new VkExtent3D(Size, Size, 1),
            };
            api.vkCmdCopyImageToBuffer(commands, depth.Handle, VkImageLayout.TransferSrcOptimal, readback.Handle, 1, &region);
            var hostBarrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.Copy,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.Host,
                dstAccessMask = VkAccessFlags2.HostRead,
            };
            var hostDependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &hostBarrier };
            api.vkCmdPipelineBarrier2(commands, &hostDependency);
            api.vkEndCommandBuffer(commands).CheckResult("vkEndCommandBuffer");

            var fenceInfo = new VkFenceCreateInfo();
            VkFence fence;
            api.vkCreateFence(&fenceInfo, null, &fence).CheckResult("vkCreateFence");
            var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &commands };
            var stopwatch = Stopwatch.StartNew();
            api.vkQueueSubmit(device.Queue, 1, &submit, fence).CheckResult("vkQueueSubmit");
            // A hang must stop the test here: never submit more work to a GPU that did not finish the last one.
            api.vkWaitForFences(1, &fence, true, FenceTimeout).CheckResult($"GPU did not finish '{name}'");
            var milliseconds = stopwatch.Elapsed.TotalMilliseconds;
            api.vkDestroyFence(fence, null);
            api.vkDestroyCommandPool(commandPool, null);

            var result = new float[Size * Size];
            new ReadOnlySpan<float>(readback.Mapped, result.Length).CopyTo(result);
            var covered = 0;
            foreach (var d in result)
                covered += d > 0f ? 1 : 0;
            var ticks = stackalloc ulong[2];
            api.vkGetQueryPoolResults(timestamps, 0, 2, 16, ticks, 8, VkQueryResultFlags.Bit64 | VkQueryResultFlags.Wait)
                .CheckResult("vkGetQueryPoolResults");
            var gpu = (ticks[1] - ticks[0]) * timestampMs;
            if (!gpuTimes.TryGetValue(name, out var list))
                gpuTimes[name] = list = [];
            list.Add(gpu);
            if (list.Count == 1)
                Console.WriteLine($"{name}: {covered} covered pixels, GPU {gpu:0.000} ms, {milliseconds:0.00} ms submit to fence");
            return result;
        }

        try
        {
            var failures = 0;
            var reported = new HashSet<string>(); // a comparison is printed once, then only when it fails
            void Compare(string name, float[] expected, float[] actual)
            {
                int different = 0, missing = 0, extra = 0;
                for (var i = 0; i < expected.Length; i++)
                {
                    if (BitConverter.SingleToInt32Bits(expected[i]) == BitConverter.SingleToInt32Bits(actual[i]))
                        continue;
                    different++;
                    if (actual[i] == 0f) missing++;
                    else if (expected[i] == 0f) extra++;
                }
                if (different != 0 || !reported.Contains(name))
                    Console.WriteLine($"  {name}: {(different == 0 ? "IDENTICAL" : $"{different} pixels differ ({missing} missing, {extra} extra)")}");
                reported.Add(name);
                if (different != 0)
                    failures++;
            }

            for (var n = 0; n < frames && failures == 0; n++)
            {
                var reference = Render("vertex path", mesh: false, drawBuffer, frameBuffer, maxDraws);
                var culled = Render("task + mesh, everything culled", mesh: true, drawBuffer, frameBufferCulled, maxDraws);
                Compare("nothing drawn", new float[culled.Length], culled);
                Compare("no culling", reference, Render("task + mesh, no culling", mesh: true, drawBufferNoCull, frameBuffer, maxDraws));
                Compare("with culling", reference, Render("task + mesh, frustum + cone culling", mesh: true, drawBuffer, frameBuffer, maxDraws));
            }
            foreach (var (name, list) in gpuTimes)
            {
                list.Sort();
                Console.WriteLine($"GPU time {name}: median {list[list.Count / 2]:0.000} ms, min {list[0]:0.000}, max {list[^1]:0.000} ({list.Count} runs)");
            }
            Console.WriteLine(failures == 0 ? "OK: mesh path matches the vertex path" : $"FAILED: {failures} comparisons differ");
            return failures == 0 ? 0 : 1;
        }
        finally
        {
            api.vkDestroyQueryPool(timestamps, null);
            api.vkDestroyPipeline(vertexPipeline, null);
            api.vkDestroyPipeline(meshPipeline, null);
        }
    }

    private static void Transition(VkDeviceApi api, VkCommandBuffer commands, GpuImage image, VkImageLayout from, VkImageLayout to,
        VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess, VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = srcStage,
            srcAccessMask = srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
            oldLayout = from,
            newLayout = to,
            srcQueueFamilyIndex = Vortice.Vulkan.Vulkan.VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = Vortice.Vulkan.Vulkan.VK_QUEUE_FAMILY_IGNORED,
            image = image.Handle,
            subresourceRange = image.FullRange,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private static GpuBuffer Upload<T>(GpuContext context, T[] data, VkBufferUsageFlags usage) where T : unmanaged
    {
        var buffer = GpuBuffer.Create(context, (ulong)Math.Max(data.Length, 1) * (ulong)sizeof(T), usage, hostVisible: true,
            deviceLocalPreferred: true); // video memory, like the game's buckets: over PCIe the command reads dominate every time
        data.AsSpan().CopyTo(new Span<T>(buffer.Mapped, data.Length));
        return buffer;
    }

    private static Mesh Box()
    {
        var mesh = new Mesh { Vertices = new ModelVertex[24], Indices = new uint[36] };
        Vector3[] axes = [Vector3.Right, Vector3.Left, Vector3.Up, Vector3.Down, Vector3.Backward, Vector3.Forward];
        for (var side = 0; side < 6; side++)
        {
            var n = axes[side];
            var u = Vector3.CalculatePerpendicularVector(n);
            var v = Vector3.Cross(n, u);
            for (var c = 0; c < 4; c++)
            {
                var p = n + u * ((c & 1) == 0 ? -1f : 1f) + v * ((c & 2) == 0 ? -1f : 1f);
                mesh.Vertices[side * 4 + c].Position = new Vector4(p, 1f);
            }
            uint b = (uint)side * 4;
            uint[] quad = [b, b + 1, b + 3, b, b + 3, b + 2];
            for (var i = 0; i < 6; i += 3)
                AddOutward(mesh, side * 6 + i, quad[i], quad[i + 1], quad[i + 2]);
        }
        return mesh;
    }

    private static Mesh Sphere(int segments, int rings)
    {
        var vertices = new List<ModelVertex>();
        for (var r = 0; r <= rings; r++)
        for (var s = 0; s <= segments; s++)
        {
            var theta = MathF.PI * r / rings;
            var phi = 2f * MathF.PI * s / segments;
            vertices.Add(new ModelVertex
            {
                Position = new Vector4(MathF.Sin(theta) * MathF.Cos(phi), MathF.Cos(theta), MathF.Sin(theta) * MathF.Sin(phi), 1f),
            });
        }
        var mesh = new Mesh { Vertices = vertices.ToArray(), Indices = new uint[segments * rings * 6] };
        var at = 0;
        for (var r = 0; r < rings; r++)
        for (var s = 0; s < segments; s++)
        {
            uint a = (uint)(r * (segments + 1) + s), b = a + 1, c = a + (uint)segments + 1, d = c + 1;
            AddOutward(mesh, at, a, b, c);
            AddOutward(mesh, at + 3, b, d, c);
            at += 6;
        }
        return mesh;
    }

    // SE winding: the outward normal is -cross(b - a, c - a) (see MeshletBuilder).
    private static void AddOutward(Mesh mesh, int at, uint a, uint b, uint c)
    {
        Vector3 P(uint i) => new(mesh.Vertices[i].Position.X, mesh.Vertices[i].Position.Y, mesh.Vertices[i].Position.Z);
        var normal = -Vector3.Cross(P(b) - P(a), P(c) - P(a));
        var outward = P(a) + P(b) + P(c);
        (mesh.Indices[at], mesh.Indices[at + 1], mesh.Indices[at + 2]) =
            Vector3.Dot(normal, outward) >= 0f ? (a, b, c) : (a, c, b);
    }

    private static int Fail(string message)
    {
        Console.WriteLine("FAILED: " + message);
        return 1;
    }
}
