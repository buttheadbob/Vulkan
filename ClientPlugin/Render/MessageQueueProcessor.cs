using System;
using System.Diagnostics;
using System.Linq;
using VRageRender;
using VRageRender.Messages;

namespace ClientPlugin.Render;

// Drains the render messages the game queued through MyRenderProxy, with the same frame
// semantics as the stock renderer (MyRender11.ProcessMessageQueue):
// - frames the renderer fell behind on ("pre-frames") only get their state changes applied,
// - Draw/DebugDraw messages are only processed for the frame actually drawn,
// - StateChangeOnce messages are applied once even if a frame is drawn again,
// - non-persistent messages are disposed (returned to the pool) once their frame is done.
internal sealed class MessageQueueProcessor
{
    private readonly MySharedData sharedData;
    private readonly Action<MyRenderMessageBase> handle;

    public FrameProcessStatusEnum Status { get; private set; }

    // Increments for every batch of messages processed together, like MyRender11.m_messageFrameCounter.
    // Offscreen sprite messages of a newer batch replace the older ones of the same target.
    public int FrameId { get; private set; }

    // Per-type handling time of the last Process call, for the frame-hitch log.
    private readonly long[] typeTicks = new long[Enum.GetValues<MyRenderMessageEnum>().Max(v => (int)v) + 1];
    private readonly int[] typeCounts = new int[Enum.GetValues<MyRenderMessageEnum>().Max(v => (int)v) + 1];
    private readonly long[] typeGcTicks = new long[Enum.GetValues<MyRenderMessageEnum>().Max(v => (int)v) + 1];
    // VULKAN_CPU_PROFILE: render-thread bytes allocated per message type, accumulated until read.
    private readonly long[] typeAllocations = new long[Enum.GetValues<MyRenderMessageEnum>().Max(v => (int)v) + 1];
    private static readonly bool TrackAllocations = Environment.GetEnvironmentVariable("VULKAN_CPU_PROFILE") == "1";

    // Top allocating message types since the last call, "Type KB, ..."; resets the counters.
    public string TakeAllocationReport(int top, int frames)
    {
        var text = string.Join(", ", Enumerable.Range(0, typeAllocations.Length)
            .Where(i => typeAllocations[i] > 0)
            .OrderByDescending(i => typeAllocations[i])
            .Take(top)
            .Select(i => $"{(MyRenderMessageEnum)i} {typeAllocations[i] / Math.Max(frames, 1) / 1024.0:0.0}"));
        Array.Clear(typeAllocations);
        return text;
    }

    public MessageQueueProcessor(MySharedData sharedData, Action<MyRenderMessageBase> handle)
    {
        this.sharedData = sharedData;
        this.handle = handle;
    }

    // The slowest message types of the last Process call: "Type count x ms, ...".
    public string SlowestMessageTypes(int top)
    {
        var order = Enumerable.Range(0, typeTicks.Length)
            .Where(i => typeTicks[i] > 0)
            .OrderByDescending(i => typeTicks[i])
            .Take(top)
            .Select(i => $"{(MyRenderMessageEnum)i} {typeCounts[i]}x {typeTicks[i] * 1000.0 / Stopwatch.Frequency:0.0}" +
                         (typeGcTicks[i] > 0 ? $" (gc pause {TimeSpan.FromTicks(typeGcTicks[i]).TotalMilliseconds:0.0})" : ""));
        return string.Join(", ", order);
    }

    private void Handle(MyRenderMessageBase message)
    {
        var start = Stopwatch.GetTimestamp();
        var gcStart = GC.GetTotalPauseDuration().Ticks;
        var allocStart = TrackAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0;
        handle(message);
        var type = (int)message.MessageType;
        if (TrackAllocations && (uint)type < (uint)typeAllocations.Length)
            typeAllocations[type] += GC.GetAllocatedBytesForCurrentThread() - allocStart;
        if ((uint)type < (uint)typeTicks.Length)
        {
            typeTicks[type] += Stopwatch.GetTimestamp() - start;
            typeGcTicks[type] += GC.GetTotalPauseDuration().Ticks - gcStart;
            typeCounts[type]++;
        }
    }

    public void Process(bool draw)
    {
        Array.Clear(typeTicks);
        Array.Clear(typeCounts);
        Array.Clear(typeGcTicks);
        Status = FrameProcessStatusEnum.NoProcess;
        while (true)
        {
            var frame = sharedData.GetRenderFrame(out bool isPreFrame);
            if (frame == null)
            {
                Status = FrameProcessStatusEnum.NoFrame;
                break;
            }

            if (isPreFrame)
            {
                if (!frame.Processed)
                    Status = FrameProcessStatusEnum.Skipped;

                ProcessPreFrame(frame, returnShared: true);
                continue;
            }

            if (frame.Processed)
                Status = FrameProcessStatusEnum.AlreadyProcessed;
            else if (Status == FrameProcessStatusEnum.NoProcess)
                Status = FrameProcessStatusEnum.Success;

            ProcessRenderFrame(frame, draw);
            break;
        }

        // Messages sent from the render thread itself are applied after the frame
        ProcessRenderFrame(sharedData.MessagesForNextFrame, draw);
        ProcessPreFrame(sharedData.MessagesForNextFrame);
    }

    private void ProcessRenderFrame(MyUpdateFrame frame, bool draw)
    {
        FrameId++;
        foreach (var message in frame.RenderInput)
        {
            if (!draw && IsDraw(message))
                continue;

            if (frame.Processed && message.MessageClass == MyRenderMessageType.StateChangeOnce)
                continue;

            Handle(message);
        }

        frame.Processed = true;
    }

    private void ProcessPreFrame(MyUpdateFrame frame, bool returnShared = false)
    {
        FrameId++;
        if (!frame.Processed)
        {
            foreach (var message in frame.RenderInput)
            {
                if (!IsDraw(message))
                    Handle(message);
            }
        }

        lock (frame)
        {
            frame.Cleared = true;
            foreach (var message in frame.RenderInput)
            {
                if (!message.IsPersistent)
                    message.Dispose();
            }

            frame.RenderInput.Clear();
            if (returnShared)
                sharedData.ReturnPreFrame(frame);
        }
    }

    private static bool IsDraw(MyRenderMessageBase message) =>
        message.MessageClass == MyRenderMessageType.Draw || message.MessageClass == MyRenderMessageType.DebugDraw;
}
