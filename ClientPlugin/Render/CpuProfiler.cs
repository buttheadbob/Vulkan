using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace ClientPlugin.Render;

// Render-thread CPU time between named marks (VULKAN_CPU_PROFILE=1), averaged and logged every 5 s, using the same
// mark names as the GPU profiler so each section shows both costs. "segment" = time since the previous mark.
internal sealed class CpuProfiler
{
    private readonly Dictionary<string, (double Sum, double Max)> totals = new();
    private readonly Dictionary<string, long> allocations = new(); // bytes allocated per section (render thread)
    private long lastAlloc;
    private readonly List<string> order = new();
    private long last;
    private long frameStart;
    private long lastLog = Environment.TickCount64;
    private int frames;
    private double frameSum;
    private double frameMax;
    private long allocStart;
    private double allocSum;

    public static CpuProfiler CreateIfEnabled() =>
        Environment.GetEnvironmentVariable("VULKAN_CPU_PROFILE") == "1" ? new CpuProfiler() : null;

    public void BeginFrame()
    {
        frameStart = last = Stopwatch.GetTimestamp();
        allocStart = lastAlloc = GC.GetAllocatedBytesForCurrentThread();
    }

    public void Mark(string name)
    {
        if (frameStart == 0)
            return;
        var now = Stopwatch.GetTimestamp();
        var ms = (now - last) * 1000.0 / Stopwatch.Frequency;
        last = now;
        if (!totals.TryGetValue(name, out var total))
            order.Add(name);
        totals[name] = (total.Sum + ms, Math.Max(total.Max, ms));
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        allocations.TryGetValue(name, out var bytes);
        allocations[name] = bytes + (allocated - lastAlloc);
        lastAlloc = allocated;
    }

    // Extra text appended to the periodic log (per-frame values; receives the frame count).
    public Func<int, string> ExtraReport;

    public void EndFrame()
    {
        if (frameStart == 0)
            return;
        Mark("end-frame");
        var frameMs = (Stopwatch.GetTimestamp() - frameStart) * 1000.0 / Stopwatch.Frequency;
        frameSum += frameMs;
        frameMax = Math.Max(frameMax, frameMs);
        allocSum += GC.GetAllocatedBytesForCurrentThread() - allocStart;
        frames++;
        frameStart = 0;

        if (Environment.TickCount64 - lastLog < 5000 || frames == 0)
            return;
        lastLog = Environment.TickCount64;
        var text = new StringBuilder($"CPU ms ({frames} frames, avg/max):");
        foreach (var name in order)
        {
            var (sum, max) = totals[name];
            if (sum / frames >= 0.01 || max >= 1.0)
                text.Append($" {name} {sum / frames:F2}/{max:F1}");
        }
        text.Append($" | frame {frameSum / frames:F2}/{frameMax:F1}, alloc {allocSum / frames / 1024.0:F0} KB/frame:");
        foreach (var name in order)
        {
            if (allocations.TryGetValue(name, out var bytes) && bytes / frames >= 512)
                text.Append($" {name} {bytes / frames / 1024.0:F1}");
        }
        if (ExtraReport != null)
            text.Append(" | ").Append(ExtraReport(frames));
        RenderLog.Info(text.ToString());
        totals.Clear();
        allocations.Clear();
        order.Clear();
        frames = 0;
        frameSum = frameMax = allocSum = 0;
    }
}
