using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;

namespace ClientPlugin.Render.Scene;

// Per-tree occlusion culling (Scene/InstanceCull.slang): two-phase like the per-block culling of grid blocks
// (ModelCubeCull), but on the frustum-compacted tree/bush instances. A forest sector is one actor whose bounding
// sphere is rarely hidden, so the actor-level test drew every tree in view behind a hull or a hill (6,400 trees in
// the user's under-the-ship view). Pass 1 (the frustum cull) lists the kept trees visible last frame; pass 2 (after
// the depth pyramid) tests every kept tree and lists the newly visible ones. Culling.slang draws the lists in the
// forward pass through the tree sector's cube-job fields (TreeJobFlag); shadows and probes keep the frustum list.
// Visibility persists per source instance (instance buffer id + index). VULKAN_NO_TREE_OCCLUSION=1 disables it.
internal sealed unsafe partial class ModelPass
{
    private const uint TreeJobFlag = 0x80000000u;

    // Must match Scene/InstanceCull.slang TreeOcclusionParams.
    [StructLayout(LayoutKind.Sequential)]
    private struct TreeOcclusionParams
    {
        public ulong Visibility;
        public ulong SourceSlot;
        public ulong Indices;
        public ulong Counts;
        public uint IndexTotal;
        public uint HizMipCount;
        public uint Pad0;
        public uint Pad1;
        public ulong Hiz;
        public Vector4 ViewProjection0;
        public Vector4 ViewProjection1;
        public Vector4 ViewProjection2;
        public Vector4 ViewProjection3;
        public fixed uint HizMips[64];
    }

    private static readonly bool treeCullRequested =
        Environment.GetEnvironmentVariable("VULKAN_NO_TREE_OCCLUSION") != "1";
    private static bool TreeOcclusionActive => occlusionRequested && treeCullRequested && !noGenericCull;

    // Persistent visibility: one uint per source instance, a region per instance buffer. 0 = test in pass 2, so a
    // reset (or a reused buffer id) never hides a tree, it only costs one pass-2 test.
    private const uint TreeVisibilityResetSlots = 8u << 20;
    private readonly Dictionary<uint, (uint Base, uint Capacity)> treeVisibilityRanges = new();
    private uint treeVisibilityUsed;
    private GpuBuffer treeVisibility;
    private uint treeVisibilityCapacity;
    private bool treeVisibilityNeedsClear;

    private ulong instanceJobsAddress;
    private uint instanceOutputTotal;
    private TransientAllocator.Allocation treeParams;
    private ulong treeIndices;
    private ulong treeCounts;
    private bool treeCullThisFrame;
    private VkPipeline treeOcclusionPipeline;

    private ulong TreeIndicesAddress => treeCullThisFrame ? treeIndices : 0;
    private ulong TreeCountsAddress => treeCullThisFrame ? treeCounts : 0;

    private uint TreeVisibilityBase(uint bufferId, int count)
    {
        if (treeVisibilityRanges.TryGetValue(bufferId, out var range) && range.Capacity >= (uint)count)
            return range.Base;
        if (treeVisibilityUsed > TreeVisibilityResetSlots)
        {
            // Regions of resized/removed buffers are not reused; start over once they add up.
            treeVisibilityRanges.Clear();
            treeVisibilityUsed = 0;
            treeVisibilityNeedsClear = true;
        }
        var capacity = (uint)count + (uint)count / 4u + 16u;
        range = (treeVisibilityUsed, capacity);
        treeVisibilityUsed += capacity;
        treeVisibilityRanges[bufferId] = range;
        return range.Base;
    }

    // Pass 1 setup (in RecordInstanceCull): lists, counts and parameters of this frame. Returns the parameter
    // address for the pass-1 push constants (0 = frustum only).
    private ulong PrepareTreeOcclusion(VkCommandBuffer commands)
    {
        treeCullThisFrame = false;
        if (!TreeOcclusionActive || instanceJobs.Count == 0 || instanceOutputTotal == 0)
            return 0;
        var api = context.Device.Api;
        if (treeVisibility == null || treeVisibilityCapacity < treeVisibilityUsed)
        {
            treeVisibility?.Dispose();
            treeVisibilityCapacity = Math.Max(treeVisibilityUsed + treeVisibilityUsed / 2u, 65536u);
            treeVisibility = GpuBuffer.Create(context, treeVisibilityCapacity * 4ul,
                VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst, hostVisible: false);
            treeVisibility.DebugName = "tree visibility";
            treeVisibilityNeedsClear = true;
        }
        if (treeVisibilityNeedsClear)
        {
            treeVisibilityNeedsClear = false;
            api.vkCmdFillBuffer(commands, treeVisibility.Handle, 0, VK_WHOLE_SIZE, 0u);
        }
        // The fill, and the previous frame's pass-2 visibility writes, before pass 1.
        CubeBarrier(commands, VkPipelineStageFlags2.Transfer | VkPipelineStageFlags2.ComputeShader,
            VkAccessFlags2.TransferWrite | VkAccessFlags2.ShaderWrite,
            VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite);

        var total = (int)instanceOutputTotal;
        var sourceSlots = context.Transient.Allocate<uint>(total);
        var indices = context.Transient.Allocate<uint>(total * 2);
        var counts = context.Transient.Allocate<uint>(instanceJobs.Count * 2);
        counts.AsSpan<uint>(instanceJobs.Count * 2).Clear();
        treeParams = context.Transient.Allocate<TreeOcclusionParams>();
        treeParams.As<TreeOcclusionParams>() = new TreeOcclusionParams
        {
            Visibility = treeVisibility.DeviceAddress,
            SourceSlot = sourceSlots.Address,
            Indices = indices.Address,
            Counts = counts.Address,
            IndexTotal = instanceOutputTotal,
        };
        treeIndices = indices.Address;
        treeCounts = counts.Address;
        treeCullThisFrame = true;
        return treeParams.Address;
    }

    // Pass 2, after the depth pyramid, before the actor-level phase 2 dispatch (which reads the counts).
    private void RecordTreeOcclusion(VkCommandBuffer commands)
    {
        if (!treeCullThisFrame)
            return;
        var api = context.Device.Api;
        if (treeOcclusionPipeline == VkPipeline.Null)
            treeOcclusionPipeline = BuildComputePipeline(context, ShaderBytecode.InstanceCull.Code,
                ShaderBytecode.InstanceCull.OcclusionMain, "tree-occlusion");

        // Host-written before submission; pass 1 does not read the pyramid fields.
        ref var p = ref treeParams.As<TreeOcclusionParams>();
        var vp = lastCullCamera.CullingViewProjection;
        p.ViewProjection0 = new Vector4(vp.M11, vp.M21, vp.M31, vp.M41);
        p.ViewProjection1 = new Vector4(vp.M12, vp.M22, vp.M32, vp.M42);
        p.ViewProjection2 = new Vector4(vp.M13, vp.M23, vp.M33, vp.M43);
        p.ViewProjection3 = new Vector4(vp.M14, vp.M24, vp.M34, vp.M44);
        p.Hiz = hizBuffer.DeviceAddress;
        p.HizMipCount = hizMipCount;
        for (var i = 0; i < Math.Min(hizMips.Length, 64); i++)
            p.HizMips[i] = hizMips[i];

        var push = new InstanceCullPush
        {
            Jobs = instanceJobsAddress,
            Output = instanceOutput,
            JobCount = (uint)instanceJobs.Count,
            Occlusion = treeParams.Address,
        };
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, treeOcclusionPipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Compute);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(InstanceCullPush), &push);
        api.vkCmdDispatch(commands, (instanceJobMaxCount + 63) / 64, (uint)instanceJobs.Count, 1);
        CubeBarrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite,
            VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.VertexShader, VkAccessFlags2.ShaderRead);
    }

    private void DisposeTreeCull()
    {
        treeVisibility?.Dispose();
        var handle = treeOcclusionPipeline;
        if (handle != VkPipeline.Null)
            context.Release(() => context.Device.Api.vkDestroyPipeline(handle, null));
    }
}
