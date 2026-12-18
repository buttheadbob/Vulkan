using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;

namespace ClientPlugin.Render.Scene;

// Clustered dynamic lights (Scene/LightClusters.slang): a 64x36 screen-tile x 48 depth-slice grid; each cluster
// gets a mask of the lights overlapping it (64 bits for the primary lights; lights 64..1023 in a second table of 32 words, word 0 = which words are not empty), and Common/Lighting.slang dynamicLights visits only those lights.
// Before this, every shaded pixel tested every light its actor/cell overlapped (~1.9 ms of the opaque pass at the
// user's close grid view). VULKAN_NO_LIGHT_CLUSTERS=1 disables it.
internal sealed unsafe class LightClusters : IDisposable
{
    private const uint TilesX = 64;
    private const uint TilesY = 36;
    private const uint Slices = 48;
    private const float NearDepth = 0.5f;
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("VULKAN_NO_LIGHT_CLUSTERS") == "1";

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public ulong Frame;
        public ulong Clusters;
    }

    private readonly GpuContext context;
    private readonly GpuBuffer clusters;
    private VkPipeline pipeline;
    private bool activeThisFrame;

    public LightClusters(GpuContext context)
    {
        this.context = context;
        clusters = GpuBuffer.Create(context, TilesX * TilesY * Slices * (8ul + 128ul), VkBufferUsageFlags.StorageBuffer,
            hostVisible: false);
        clusters.DebugName = "light clusters";
    }

    // Fills the cluster fields of this frame's constants (before they are uploaded).
    public void Configure(ref FrameConstants constants, CameraState camera, uint lightCount, float lightDistance)
    {
        activeThisFrame = !Disabled && lightCount > 0;
        if (!activeThisFrame)
        {
            constants.LightClusters = 0;
            return;
        }
        var far = Math.Max(lightDistance, 50f);
        var view = camera.ViewAt0;
        var forward = Vector3.Normalize(new Vector3(-view.M13, -view.M23, -view.M33));
        constants.ClusterGrid = new Vector4(TilesX, TilesY, Slices, 0f);
        constants.ClusterDepth = new Vector4(NearDepth, Slices / MathF.Log(far / NearDepth), 0f, 0f);
        constants.CameraForward = new Vector4(forward, 0f);
        constants.LightClusters = clusters.DeviceAddress;
    }

    // After the frame constants are uploaded, before any pass that shades with dynamic lights.
    public void Record(VkCommandBuffer commands, ulong frameConstants)
    {
        if (!activeThisFrame || frameConstants == 0)
            return;
        var api = context.Device.Api;
        if (pipeline == VkPipeline.Null)
            pipeline = CreatePipeline();

        // The previous frame's shading may still read the masks (write-after-read).
        Barrier(commands, VkPipelineStageFlags2.VertexShader | VkPipelineStageFlags2.FragmentShader,
            VkAccessFlags2.ShaderRead, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite);
        var push = new PushConstants { Frame = frameConstants, Clusters = clusters.DeviceAddress };
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, pipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Compute);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(PushConstants), &push);
        api.vkCmdDispatch(commands, TilesX, TilesY, 1); // one group per tile, one thread per slice (Slices <= 64)
        Barrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite,
            VkPipelineStageFlags2.VertexShader | VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader,
            VkAccessFlags2.ShaderRead);
    }

    private void Barrier(VkCommandBuffer commands, VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess,
        VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
    {
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = srcStage,
            srcAccessMask = srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private VkPipeline CreatePipeline()
    {
        var api = context.Device.Api;
        var module = ShaderModule.Create(context.Device, ShaderBytecode.LightClusters.Code);
        try
        {
            using var names = new VkStringArray([ShaderBytecode.LightClusters.ClusterMain]);
            var createInfo = new VkComputePipelineCreateInfo
            {
                stage = new VkPipelineShaderStageCreateInfo
                {
                    stage = VkShaderStageFlags.Compute,
                    module = module,
                    pName = ((byte**)names)[0],
                },
                layout = context.Bindless.PipelineLayout,
            };
            VkPipeline result;
            api.vkCreateComputePipelines(context.Device.PipelineCache, 1, &createInfo, null, &result)
                .CheckResult("vkCreateComputePipelines (light clusters)");
            return result;
        }
        finally
        {
            api.vkDestroyShaderModule(module, null);
        }
    }

    public void Dispose()
    {
        clusters.Dispose();
        var handle = pipeline;
        if (handle != VkPipeline.Null)
            context.Release(() => context.Device.Api.vkDestroyPipeline(handle, null));
    }
}
