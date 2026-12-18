using System;
using System.Collections.Generic;

namespace ClientPlugin.Render.Scene;

// CPU copy of the GPU actor records (GpuSceneActor, ~290 bytes each) with per-record dirty tracking, so that ModelPass
// uploads only the records that changed into its persistent device-local array instead of copying every record of every
// actor (12+ MB for a big ship) into transient memory each frame (and again for each reflection-probe face).
//
// The indexer returns a ref and marks the record dirty: any by-ref access counts as a write, so a missed mutation site
// can only cause an extra upload, never a stale record. Use Peek for read-only access (does not mark).
internal sealed class ActorStateBuffer
{
    private GpuSceneActor[] data = [];
    private ulong[] dirty = [];
    private bool allDirty = true;

    public int Length => data.Length;

    public ref GpuSceneActor this[int index]
    {
        get
        {
            dirty[index >> 6] |= 1UL << (index & 63);
            return ref data[index];
        }
    }

    public ref readonly GpuSceneActor Peek(int index) => ref data[index];

    // For parallel writers (each record by one thread only): marks the record like the indexer.
    public ref GpuSceneActor Shared(int index)
    {
        System.Threading.Interlocked.Or(ref dirty[index >> 6], 1UL << (index & 63));
        return ref data[index];
    }

    public void Resize(int capacity)
    {
        Array.Resize(ref data, capacity);
        Array.Resize(ref dirty, (capacity + 63) >> 6);
        allDirty = true;
    }

    public void Clear()
    {
        Array.Clear(data);
        allDirty = true;
    }

    public void MarkAllDirty() => allDirty = true;

    // Records marked since the last upload (diagnostics: VULKAN_DEBUG_ACTOR_DIRTY=1 logs it between the prepare steps).
    public int DirtyCount()
    {
        var count = 0;
        foreach (var word in dirty)
            count += System.Numerics.BitOperations.PopCount(word);
        return count;
    }

    public ReadOnlySpan<GpuSceneActor> Records(int count) => data.AsSpan(0, count);

    // Appends the runs of dirty records among the first `count` to `ranges` (runs closer than `mergeGap` records are
    // merged: one copy region is cheaper than two) and clears the dirty state. Returns the number of records covered.
    // After MarkAllDirty / Resize / Clear (or when `forceAll`) the whole [0, count) range is returned.
    public int TakeDirtyRanges(int count, List<(int Start, int Count)> ranges, bool forceAll = false, int mergeGap = 16)
    {
        ranges.Clear();
        if (count <= 0)
            return 0;
        if (allDirty || forceAll)
        {
            allDirty = false;
            Array.Clear(dirty);
            ranges.Add((0, count));
            return count;
        }

        var covered = 0;
        var runStart = -1;
        var runEnd = -1; // exclusive end of the last dirty record seen
        var words = (count + 63) >> 6;
        for (var w = 0; w < words; w++)
        {
            var bits = dirty[w];
            if (bits == 0)
                continue;
            dirty[w] = 0;
            while (bits != 0)
            {
                var index = (w << 6) + System.Numerics.BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                if (index >= count)
                    break;
                if (runStart >= 0 && index - runEnd <= mergeGap)
                {
                    runEnd = index + 1;
                    continue;
                }
                if (runStart >= 0)
                {
                    ranges.Add((runStart, runEnd - runStart));
                    covered += runEnd - runStart;
                }
                runStart = index;
                runEnd = index + 1;
            }
        }
        if (runStart >= 0)
        {
            ranges.Add((runStart, runEnd - runStart));
            covered += runEnd - runStart;
        }
        return covered;
    }
}
