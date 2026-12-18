using System;
using ClientPlugin.Render.Vulkan;

namespace ClientPlugin.Render.Scene;

// Adaptive ray-tracing quality. Ray cost depends on the scene (measured 2026-11-03: the same settings took 39 ms in one
// view and 146 ms when the acceleration structure held ~175k block instances), so fixed presets can leave a GPU at 7 fps.
// The governor reads the smoothed GPU time of the frame and of each ray-traced pass (GpuProfiler) and lowers the most
// expensive feature one level at a time while the frame misses its budget; after a long stretch with headroom it raises
// a lowered feature again (with a growing hold-off if that pushes the frame over budget again). Configured levels are
// the ceiling. Every change is logged; Config.AdaptiveRayTracing = false disables it.
internal sealed class RtGovernor
{
    public enum Feature
    {
        Shadows,
        Reflections,
        GlobalIllumination,
        AmbientOcclusion,
        Volumetric,
    }

    private const int FeatureCount = 5;
    private static readonly string[][] SegmentNames = // the GpuProfiler marks of each feature
        [[], [], ["rt-gi-denoise"], ["ssao-trace", "ssao-denoise"], ["volumetric"]];
    // The shadow mask, the reflections and the GI trace run side by side (VulkanRender): only the sum of their marks means
    // something. It is shared out by what the features cost on their own at Medium (ms at 4K, 2026-12-17).
    private static readonly string[] GroupNames = ["rt-shadow-mask", "rt-reflections", "rt-gi-trace"];
    private static readonly double[] GroupWeights = [0.4, 0.25, 1.0, 0.0, 0.0];
    private static readonly string[] DisplayNames =
        ["ray-traced shadows", "ray-traced reflections", "ray-traced GI", "ray-traced AO", "volumetric lighting"];
    // Ray-traced shadows never drop below Low (the shadow-map result stays); the others can switch off.
    private static readonly int[] Floors = [1, 0, 0, 0, 0];

    private const int LowerEveryFrames = 45;     // settle time after a change (the smoothed values lag ~12 frames)
    private const int RaiseAfterFrames = 900;    // sustained headroom before a feature is raised again
    private const double LowerAbove = 1.12;      // x budget
    private const double RaiseBelow = 0.62;      // x budget, measured with the feature raised by one level in mind

    private readonly int[] caps = [3, 3, 3, 3, 3];
    private readonly int[] configured = new int[FeatureCount];
    private readonly long[] holdUntilFrame = new long[FeatureCount];
    private readonly int[] holdFrames = [1800, 1800, 1800, 1800, 1800];
    private readonly long[] raisedAtFrame = new long[FeatureCount];
    private long frame;
    private long lastChangeFrame;
    private int headroomFrames;

    // Ray-traced shadows aside, a cap below the configured level means the feature is currently reduced.
    public bool Reduced { get; private set; }
    public string Summary { get; private set; } = "";

    public int Cap(Feature feature) => caps[(int)feature];

    // The level to use this frame: the configured one limited by the cap.
    public int Apply(Feature feature, int configuredLevel)
    {
        configured[(int)feature] = configuredLevel;
        return Math.Min(configuredLevel, caps[(int)feature]);
    }

    public void Update(GpuProfiler profiler, double budgetMs)
    {
        frame++;
        if (profiler == null || profiler.CollectedFrames < 60)
            return;
        var total = profiler.SmoothedFrameMs;

        if (total > budgetMs * LowerAbove)
        {
            headroomFrames = 0;
            if (frame - lastChangeFrame >= LowerEveryFrames)
                Lower(profiler, total, budgetMs);
        }
        else if (total < budgetMs * RaiseBelow)
        {
            if (++headroomFrames >= RaiseAfterFrames && frame - lastChangeFrame >= LowerEveryFrames)
                Raise(total, budgetMs);
        }
        else
        {
            headroomFrames = 0;
        }
    }

    private void Lower(GpuProfiler profiler, double total, double budgetMs)
    {
        var best = -1;
        var bestMs = 0.25; // ignore passes that cost next to nothing
        var groupMs = 0.0;
        foreach (var name in GroupNames)
            groupMs += profiler.SmoothedMs(name);
        var activeWeight = 0.0;
        for (var i = 0; i < FeatureCount; i++)
            if (Math.Min(configured[i], caps[i]) > 0)
                activeWeight += GroupWeights[i];
        for (var i = 0; i < FeatureCount; i++)
        {
            var effective = Math.Min(configured[i], caps[i]);
            if (effective <= Floors[i])
                continue;
            var ms = activeWeight > 0.0 ? groupMs * GroupWeights[i] / activeWeight : 0.0;
            foreach (var name in SegmentNames[i])
                ms += profiler.SmoothedMs(name);
            if (ms > bestMs)
            {
                best = i;
                bestMs = ms;
            }
        }
        if (best < 0)
            return;
        var previous = Math.Min(configured[best], caps[best]);
        caps[best] = previous - 1;
        lastChangeFrame = frame;
        // Lowered again soon after a raise: the raise was too optimistic, wait longer before the next attempt.
        if (raisedAtFrame[best] != 0 && frame - raisedAtFrame[best] < 1800)
            holdFrames[best] = Math.Min(holdFrames[best] * 2, 60 * 60 * 10);
        holdUntilFrame[best] = frame + holdFrames[best];
        raisedAtFrame[best] = 0;
        UpdateSummary();
        RenderLog.Info($"Adaptive ray tracing: {DisplayNames[best]} {previous} -> {caps[best]} " +
                       $"(GPU {total:F1} ms vs budget {budgetMs:F1} ms, that pass {bestMs:F1} ms)");
    }

    private void Raise(double total, double budgetMs)
    {
        var best = -1;
        for (var i = 0; i < FeatureCount; i++)
        {
            if (caps[i] >= configured[i] || frame < holdUntilFrame[i])
                continue;
            if (best < 0 || caps[i] < caps[best])
                best = i;
        }
        if (best < 0)
            return;
        caps[best]++;
        lastChangeFrame = frame;
        raisedAtFrame[best] = frame;
        headroomFrames = 0;
        UpdateSummary();
        RenderLog.Info($"Adaptive ray tracing: {DisplayNames[best]} raised to {caps[best]} " +
                       $"(GPU {total:F1} ms vs budget {budgetMs:F1} ms)");
    }

    private void UpdateSummary()
    {
        var reduced = false;
        var text = "";
        for (var i = 0; i < FeatureCount; i++)
        {
            if (caps[i] >= configured[i])
                continue;
            reduced = true;
            text += (text.Length > 0 ? ", " : "") + $"{DisplayNames[i]} {caps[i]}";
        }
        Reduced = reduced;
        Summary = text;
    }
}
