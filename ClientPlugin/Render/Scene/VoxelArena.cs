using System;
using System.Collections.Generic;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Shared voxel geometry: cells sub-allocate their vertices and indices from a few large blocks instead of owning two
// buffers each, so a whole view's terrain is drawn with one indexed indirect draw per block (GPU-driven voxels).
// Indices stay cell-local; draws pass the cell's vertex base as vertexOffset. Freed ranges return to the block only
// after the frames that may still read them have completed (GpuContext.Release).
internal sealed class VoxelArena : IDisposable
{
    public const uint VertexStride = 24; // VoxelPass.VoxelVertex
    private const uint MinBlockVertices = 1u << 20; // 24 MB
    private const uint MinBlockIndices = 3u << 20;  // 12 MB

    internal sealed class Block
    {
        public int Index;
        public GpuBuffer Vertices;
        public GpuBuffer Indices;
        public RangeList VertexRanges;
        public RangeList IndexRanges;
        public int Allocations;
    }

    internal readonly struct Allocation
    {
        public readonly Block Block;
        public readonly uint VertexBase;
        public readonly uint VertexCount;
        public readonly uint IndexBase;
        public readonly uint IndexCount;

        public Allocation(Block block, uint vertexBase, uint vertexCount, uint indexBase, uint indexCount)
        {
            Block = block;
            VertexBase = vertexBase;
            VertexCount = vertexCount;
            IndexBase = indexBase;
            IndexCount = indexCount;
        }

        public bool IsValid => Block != null;
        public ulong VertexAddress => Block.Vertices.DeviceAddress + (ulong)VertexBase * VertexStride;
        public ulong IndexAddress => Block.Indices.DeviceAddress + (ulong)IndexBase * sizeof(uint);
    }

    private readonly GpuContext context;
    private readonly List<Block> blocks = new();

    public VoxelArena(GpuContext context)
    {
        this.context = context;
    }

    public IReadOnlyList<Block> Blocks => blocks;
    public ulong ReservedBytes { get; private set; }

    public Allocation Allocate(uint vertexCount, uint indexCount)
    {
        foreach (var block in blocks)
        {
            if (TryAllocate(block, vertexCount, indexCount, out var allocation))
                return allocation;
        }

        var created = CreateBlock(Math.Max(MinBlockVertices, vertexCount), Math.Max(MinBlockIndices, indexCount));
        TryAllocate(created, vertexCount, indexCount, out var result);
        return result;
    }

    // Returns the ranges once the GPU can no longer read them.
    public void Free(Allocation allocation)
    {
        if (!allocation.IsValid)
            return;
        context.Release(() =>
        {
            var block = allocation.Block;
            block.VertexRanges.Free(allocation.VertexBase, allocation.VertexCount);
            block.IndexRanges.Free(allocation.IndexBase, allocation.IndexCount);
            block.Allocations--;
        });
    }

    private static bool TryAllocate(Block block, uint vertexCount, uint indexCount, out Allocation allocation)
    {
        allocation = default;
        if (!block.VertexRanges.TryAllocate(vertexCount, out var vertexBase))
            return false;
        if (!block.IndexRanges.TryAllocate(indexCount, out var indexBase))
        {
            block.VertexRanges.Free(vertexBase, vertexCount);
            return false;
        }
        block.Allocations++;
        allocation = new Allocation(block, vertexBase, vertexCount, indexBase, indexCount);
        return true;
    }

    private Block CreateBlock(uint vertices, uint indices)
    {
        // Ray tracing (Phase 6): terrain cells are BLAS build inputs.
        var rtInput = context.Device.RayTracing ? VkBufferUsageFlags.AccelerationStructureBuildInputReadOnlyKHR : 0;
        var block = new Block
        {
            Index = blocks.Count,
            Vertices = GpuBuffer.Create(context, (ulong)vertices * VertexStride,
                VkBufferUsageFlags.VertexBuffer | VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | rtInput,
                hostVisible: false),
            Indices = GpuBuffer.Create(context, (ulong)indices * sizeof(uint),
                VkBufferUsageFlags.IndexBuffer | VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | rtInput,
                hostVisible: false),
            VertexRanges = new RangeList(vertices),
            IndexRanges = new RangeList(indices),
        };
        block.Vertices.DebugName = $"voxel arena vertices {block.Index}";
        block.Indices.DebugName = $"voxel arena indices {block.Index}";
        blocks.Add(block);
        ReservedBytes += (ulong)vertices * VertexStride + (ulong)indices * sizeof(uint);
        RenderLog.Info($"Voxel arena block {block.Index}: {vertices} vertices, {indices} indices " +
                       $"({ReservedBytes >> 20} MB reserved)");
        return block;
    }

    public void Dispose()
    {
        foreach (var block in blocks)
        {
            block.Vertices.Dispose();
            block.Indices.Dispose();
        }
        blocks.Clear();
        ReservedBytes = 0;
    }

    // First-fit free list over [0, capacity) with coalescing; ranges are sorted by offset.
    internal sealed class RangeList
    {
        private readonly List<(uint Offset, uint Count)> free = new();

        public RangeList(uint capacity)
        {
            free.Add((0, capacity));
        }

        public bool TryAllocate(uint count, out uint offset)
        {
            for (var i = 0; i < free.Count; i++)
            {
                var range = free[i];
                if (range.Count < count)
                    continue;
                offset = range.Offset;
                if (range.Count == count)
                    free.RemoveAt(i);
                else
                    free[i] = (range.Offset + count, range.Count - count);
                return true;
            }
            offset = 0;
            return false;
        }

        public void Free(uint offset, uint count)
        {
            if (count == 0)
                return;
            var index = 0;
            while (index < free.Count && free[index].Offset < offset)
                index++;
            free.Insert(index, (offset, count));
            // Merge with the next, then with the previous range.
            if (index + 1 < free.Count && free[index].Offset + free[index].Count == free[index + 1].Offset)
            {
                free[index] = (free[index].Offset, free[index].Count + free[index + 1].Count);
                free.RemoveAt(index + 1);
            }
            if (index > 0 && free[index - 1].Offset + free[index - 1].Count == free[index].Offset)
            {
                free[index - 1] = (free[index - 1].Offset, free[index - 1].Count + free[index].Count);
                free.RemoveAt(index);
            }
        }
    }
}
