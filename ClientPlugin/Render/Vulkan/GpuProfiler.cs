using System;
using System.Collections.Generic;
using System.Text;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace ClientPlugin.Render.Vulkan;

// GPU timestamps between named marks in the frame's command buffer (VULKAN_GPU_PROFILE=1). Each frame
// slot has its own query pool; results are read when the slot comes around again (its fence has been
// waited), averaged and logged every 5 s as per-segment milliseconds ("segment" = time since the
// previous mark).
internal sealed unsafe class GpuProfiler : IDisposable
{
    private const int MaxMarks = 32;

    private readonly GpuContext context;
    private readonly VkQueryPool[] pools = new VkQueryPool[FrameLoop.FramesInFlight];
    private readonly string[][] names = new string[FrameLoop.FramesInFlight][];
    private readonly int[] counts = new int[FrameLoop.FramesInFlight];
    private readonly double periodMs;
    private readonly Dictionary<string, (double Sum, int Count)> totals = new();
    private readonly List<string> order = new();
    private VkCommandBuffer commands;
    private int slot = -1;
    private long lastLog = Environment.TickCount64;
    private int frames;

    public static GpuProfiler CreateIfEnabled(GpuContext context) =>
        Environment.GetEnvironmentVariable("VULKAN_GPU_PROFILE") == "1" ? new GpuProfiler(context) : null;

    private GpuProfiler(GpuContext context)
    {
        this.context = context;
        VkPhysicalDeviceProperties properties;
        context.Instance.Api.vkGetPhysicalDeviceProperties(context.Device.PhysicalDevice, &properties);
        periodMs = properties.limits.timestampPeriod / 1e6;
        var api = context.Device.Api;
        for (var i = 0; i < pools.Length; i++)
        {
            var info = new VkQueryPoolCreateInfo { queryType = VkQueryType.Timestamp, queryCount = MaxMarks };
            VkQueryPool pool;
            api.vkCreateQueryPool(&info, null, &pool).CheckResult("vkCreateQueryPool");
            pools[i] = pool;
            names[i] = new string[MaxMarks];
        }
        RenderLog.Info($"GPU profiler enabled (timestamp period {properties.limits.timestampPeriod} ns)");
    }

    // Start of the frame's command buffer for this slot: collect the slot's previous results, reset.
    public void Begin(VkCommandBuffer commandBuffer, int frameSlot)
    {
        commands = commandBuffer;
        slot = frameSlot;
        Collect(frameSlot);
        context.Device.Api.vkCmdResetQueryPool(commandBuffer, pools[frameSlot], 0, MaxMarks);
        counts[frameSlot] = 0;
        Mark("start");
    }

    public void Mark(string name)
    {
        if (slot < 0 || counts[slot] >= MaxMarks)
            return;
        var index = counts[slot]++;
        names[slot][index] = name;
        context.Device.Api.vkCmdWriteTimestamp2(commands, VkPipelineStageFlags2.AllCommands, pools[slot], (uint)index);
    }

    private void Collect(int frameSlot)
    {
        var count = counts[frameSlot];
        if (count < 2)
            return;
        var results = stackalloc ulong[MaxMarks];
        var result = context.Device.Api.vkGetQueryPoolResults(pools[frameSlot], 0, (uint)count,
            (nuint)(sizeof(ulong) * MaxMarks), results, sizeof(ulong), VkQueryResultFlags.Bit64);
        if (result != VkResult.Success)
            return;

        for (var i = 1; i < count; i++)
        {
            var name = names[frameSlot][i];
            var ms = (results[i] - results[i - 1]) * periodMs;
            if (!totals.TryGetValue(name, out var total))
                order.Add(name);
            totals[name] = (total.Sum + ms, total.Count + 1);
        }
        var frameMs = (results[count - 1] - results[0]) * periodMs;
        totals.TryGetValue("TOTAL", out var all);
        totals["TOTAL"] = (all.Sum + frameMs, all.Count + 1);
        frames++;

        if (Environment.TickCount64 - lastLog < 5000)
            return;
        lastLog = Environment.TickCount64;
        var text = new StringBuilder($"GPU ms ({frames} frames):");
        foreach (var name in order)
        {
            var (sum, n) = totals[name];
            if (n > 0)
                text.Append($" {name} {sum / n:F2}");
        }
        var (totalSum, totalCount) = totals["TOTAL"];
        text.Append($" | total {totalSum / Math.Max(totalCount, 1):F2}");
        RenderLog.Info(text.ToString());
        totals.Clear();
        order.Clear();
        frames = 0;
    }

    public void Dispose()
    {
        foreach (var pool in pools)
        {
            var handle = pool;
            context.Release(() => context.Device.Api.vkDestroyQueryPool(handle, null));
        }
    }
}
