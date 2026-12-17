using System;
using System.Collections.Generic;

namespace ClientPlugin.Render.Models;

// Triangle reordering for vertex reuse ("Tipsify", Sander, Nehab, Barczak 2007: linear time, cache-size aware).
// GPUs shade a vertex once per small batch of consecutive triangles (AMD NGG: one subgroup of up to ~128 vertices and
// primitives), so the post-transform reuse depends on how local the triangle order is. Stock MWM index buffers measured
// 1.58 vertex-shader invocations per triangle in the dense ship view (2026-12-17).
//
// Only the triangle order changes (each triangle keeps its winding and vertices) and only inside segments bounded by
// every part and section start/end, so every index range of the model keeps exactly the same triangles. The vertex
// buffer is untouched. VULKAN_VCACHE=0 disables it; VULKAN_VCACHE_SIZE=<k> sets the target cache size (default 16).
internal static class VertexCacheOptimizer
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("VULKAN_VCACHE") != "0";
    private static readonly int CacheSize =
        int.TryParse(Environment.GetEnvironmentVariable("VULKAN_VCACHE_SIZE"), out var size) && size >= 4 ? size : 16;

    // Reorders the triangles of indices in place. boundaries: index positions where a range starts or ends (any order,
    // duplicates allowed); every segment between two consecutive boundaries is optimized on its own.
    public static void Optimize(uint[] indices, int vertexCount, List<int> boundaries)
    {
        if (!Enabled || indices == null || indices.Length < 6 || vertexCount <= 0)
            return;
        boundaries.Add(0);
        boundaries.Add(indices.Length);
        boundaries.Sort();
        var scratch = new Scratch(vertexCount);
        var previous = 0;
        foreach (var boundary in boundaries)
        {
            var end = Math.Clamp(boundary, 0, indices.Length);
            if (end <= previous)
                continue;
            // Ranges always hold whole triangles; a misaligned range (never seen) is left as is.
            if (previous % 3 == 0 && (end - previous) % 3 == 0 && end - previous >= 6)
                OptimizeSegment(indices.AsSpan(previous, end - previous), vertexCount, scratch);
            previous = end;
        }
    }

    private sealed class Scratch
    {
        public readonly int[] Local;     // global vertex -> local index + 1 (0 = not in this segment)
        public Scratch(int vertexCount) => Local = new int[vertexCount];
    }

    private static void OptimizeSegment(Span<uint> segment, int vertexCount, Scratch scratch)
    {
        var triangleCount = segment.Length / 3;
        // Local vertex numbering (segments usually reference a small part of the vertex buffer).
        var localToGlobal = new List<uint>(Math.Min(segment.Length, 1 << 16));
        var local = new int[segment.Length];
        for (var i = 0; i < segment.Length; i++)
        {
            var v = segment[i];
            if (v >= (uint)vertexCount)
            {
                ClearLocal(scratch, localToGlobal);
                return; // out-of-range index: leave this segment untouched
            }
            var id = scratch.Local[v];
            if (id == 0)
            {
                localToGlobal.Add(v);
                id = localToGlobal.Count;
                scratch.Local[v] = id;
            }
            local[i] = id - 1;
        }
        ClearLocal(scratch, localToGlobal);
        var n = localToGlobal.Count;

        // Vertex -> triangle adjacency (CSR).
        var live = new int[n];
        foreach (var v in local)
            live[v]++;
        var offsets = new int[n + 1];
        for (var v = 0; v < n; v++)
            offsets[v + 1] = offsets[v] + live[v];
        var fill = new int[n];
        var adjacency = new int[local.Length];
        for (var t = 0; t < triangleCount; t++)
        {
            for (var c = 0; c < 3; c++)
            {
                var v = local[t * 3 + c];
                adjacency[offsets[v] + fill[v]++] = t;
            }
        }

        var cachingTime = new int[n];
        var emitted = new bool[triangleCount];
        var deadEnd = new Stack<int>();
        var candidates = new List<int>(32);
        var output = new int[triangleCount];
        var written = 0;
        var time = CacheSize + 1;
        var cursor = 0;
        var fanning = 0;
        while (fanning >= 0)
        {
            candidates.Clear();
            for (var a = offsets[fanning]; a < offsets[fanning + 1]; a++)
            {
                var t = adjacency[a];
                if (emitted[t])
                    continue;
                emitted[t] = true;
                output[written++] = t;
                for (var c = 0; c < 3; c++)
                {
                    var v = local[t * 3 + c];
                    deadEnd.Push(v);
                    candidates.Add(v);
                    live[v]--;
                    if (time - cachingTime[v] > CacheSize)
                        cachingTime[v] = time++;
                }
            }
            fanning = NextVertex(candidates, live, cachingTime, time, deadEnd, ref cursor, n);
        }

        // Write the triangles back in the new order (original vertex ids and winding).
        Span<uint> copy = segment.ToArray();
        for (var i = 0; i < written; i++)
        {
            var t = output[i];
            segment[i * 3] = copy[t * 3];
            segment[i * 3 + 1] = copy[t * 3 + 1];
            segment[i * 3 + 2] = copy[t * 3 + 2];
        }
    }

    private static void ClearLocal(Scratch scratch, List<uint> localToGlobal)
    {
        foreach (var v in localToGlobal)
            scratch.Local[v] = 0;
    }

    private static int NextVertex(List<int> candidates, int[] live, int[] cachingTime, int time, Stack<int> deadEnd,
        ref int cursor, int vertexCount)
    {
        // The candidate that stays in the cache for all its remaining triangles and has been there longest.
        var best = -1;
        var bestPriority = -1;
        foreach (var v in candidates)
        {
            if (live[v] <= 0)
                continue;
            var priority = 0;
            if (time - cachingTime[v] + 2 * live[v] <= CacheSize)
                priority = time - cachingTime[v];
            if (priority > bestPriority)
            {
                bestPriority = priority;
                best = v;
            }
        }
        if (best >= 0)
            return best;
        // Dead end: the most recently referenced vertex with triangles left, else the next one in input order.
        while (deadEnd.Count > 0)
        {
            var v = deadEnd.Pop();
            if (live[v] > 0)
                return v;
        }
        while (cursor < vertexCount)
        {
            if (live[cursor] > 0)
                return cursor;
            cursor++;
        }
        return -1;
    }
}
