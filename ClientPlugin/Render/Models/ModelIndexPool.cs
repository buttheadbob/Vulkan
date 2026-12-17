using System;
using System.Collections.Generic;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Models;

// One shared device-local index buffer for every model LOD, so the GPU-driven buckets can be drawn with
// vkCmdDrawIndexedIndirectCount and a single bound index buffer (indexed draws keep the hardware vertex
// cache; the old non-indexed path ran the vertex shader three times per triangle). Ranges are allocated
// first-fit from worker threads (locked) and freed through GpuContext.Release, so frames in flight never
// see a reused range. When the pool is full, a model keeps only its own index buffer and its parts are
// left out of the GPU-driven path (logged).
internal sealed class ModelIndexPool : IDisposable
{
    private const ulong CapacityBytes = 256ul << 20; // 64M indices

    private readonly GpuContext context;
    private readonly object sync = new();
    private readonly List<(uint Start, uint Count)> free = new(); // sorted by start, coalesced
    private bool reportedFull;

    public ModelIndexPool(GpuContext context, string name = "model index pool")
    {
        this.context = context;
        Buffer = GpuBuffer.Create(context, CapacityBytes,
            VkBufferUsageFlags.IndexBuffer | VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst,
            hostVisible: false);
        Buffer.DebugName = name;
        free.Add((0, (uint)(CapacityBytes / sizeof(uint))));
    }

    public GpuBuffer Buffer { get; }

    public uint UsedIndices { get; private set; }

    public bool TryAllocate(uint count, out uint start)
    {
        lock (sync)
        {
            for (var i = 0; i < free.Count; i++)
            {
                var range = free[i];
                if (range.Count < count)
                    continue;
                start = range.Start;
                if (range.Count == count)
                    free.RemoveAt(i);
                else
                    free[i] = (range.Start + count, range.Count - count);
                UsedIndices += count;
                return true;
            }

            if (!reportedFull)
            {
                reportedFull = true;
                RenderLog.Warning($"Model index pool full ({UsedIndices} indices used); further models use the direct path");
            }
            start = 0;
            return false;
        }
    }

    // Returns a range once no frame in flight can still read it.
    public void Release(uint start, uint count)
    {
        context.Release(() => Free(start, count));
    }

    private void Free(uint start, uint count)
    {
        lock (sync)
        {
            UsedIndices -= count;
            var index = 0;
            while (index < free.Count && free[index].Start < start)
                index++;
            free.Insert(index, (start, count));
            // Coalesce with the next and previous neighbours.
            if (index + 1 < free.Count && free[index].Start + free[index].Count == free[index + 1].Start)
            {
                free[index] = (free[index].Start, free[index].Count + free[index + 1].Count);
                free.RemoveAt(index + 1);
            }
            if (index > 0 && free[index - 1].Start + free[index - 1].Count == free[index].Start)
            {
                free[index - 1] = (free[index - 1].Start, free[index - 1].Count + free[index].Count);
                free.RemoveAt(index);
            }
        }
    }

    public void Dispose()
    {
        Buffer.Dispose();
    }
}
