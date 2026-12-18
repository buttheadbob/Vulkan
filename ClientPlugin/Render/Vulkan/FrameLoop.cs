using System;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace ClientPlugin.Render.Vulkan;

// Frames in flight: per-frame command buffer, fence and acquire semaphore, swapchain image
// acquisition, submission and presentation. IMyRender splits a frame into Draw and Present,
// so recording/submission and presentation are separate calls here too.
//
// Async compute: BeginAsyncCompute() splits the frame. What was recorded before it (part 0) runs first, then the returned
// command buffer on the compute queue, while the graphics queue goes on with part 1; WaitForAsyncCompute() starts part 2,
// which waits for the compute queue. Everything is submitted in EndFrame, so host memory written while recording is still
// complete before the GPU starts.
internal sealed unsafe class FrameLoop : IDisposable
{
    public const int FramesInFlight = 2;

    private struct Frame
    {
        public VkCommandPool Pool;
        public VkCommandBuffer[] Commands; // one per part
        public VkCommandPool AsyncPool;
        public VkCommandBuffer AsyncCommands;
        public VkFence Fence;
        public VkSemaphore ImageAvailable;
    }

    private const int MaxParts = 3;

    private readonly VulkanDevice device;
    private readonly VulkanSwapchain swapchain;
    private readonly VkSemaphore asyncTimeline;
    private ulong asyncValue;
    private int part;
    private bool asyncOpen;
    private readonly Frame[] frames = new Frame[FramesInFlight];

    private int frameIndex;
    private uint imageIndex;
    private bool recording;
    private bool submitted;

    // Set when the swapchain no longer matches the surface (resize, mode change)
    public bool SwapchainOutdated { get; private set; }

    // The part being recorded: fetch it again after BeginAsyncCompute and WaitForAsyncCompute.
    public VkCommandBuffer Commands => frames[frameIndex].Commands[part];
    public bool AsyncComputeAvailable => device.HasAsyncCompute;
    public bool AsyncComputeOpen => asyncOpen && part == 1; // started, nothing has waited for it yet
    public int FrameSlot => frameIndex;
    // HDR output: the frame renders into this linear display image (the "backbuffer" for every pass, capture and
    // screenshot); HdrOutputPass then PQ-encodes it into the swapchain image. Null: render into the swapchain.
    public GpuImage Display { get; set; }
    public VkImage BackbufferImage => Display?.Handle ?? swapchain.Images[imageIndex];
    public VkImageView BackbufferView => Display?.View ?? swapchain.Views[imageIndex];
    public VkImage SwapchainImage => swapchain.Images[imageIndex];
    public VkImageView SwapchainView => swapchain.Views[imageIndex];
    public VkExtent2D BackbufferExtent => swapchain.Extent;
    public ulong FrameNumber { get; private set; }

    public FrameLoop(VulkanDevice device, VulkanSwapchain swapchain)
    {
        this.device = device;
        this.swapchain = swapchain;

        for (var i = 0; i < FramesInFlight; i++)
        {
            var poolInfo = new VkCommandPoolCreateInfo
            {
                flags = VkCommandPoolCreateFlags.Transient,
                queueFamilyIndex = device.QueueFamily,
            };
            device.Api.vkCreateCommandPool(&poolInfo, null, out frames[i].Pool).CheckResult("vkCreateCommandPool");

            var allocInfo = new VkCommandBufferAllocateInfo
            {
                commandPool = frames[i].Pool,
                level = VkCommandBufferLevel.Primary,
                commandBufferCount = MaxParts,
            };
            frames[i].Commands = new VkCommandBuffer[MaxParts];
            fixed (VkCommandBuffer* commands = frames[i].Commands)
                device.Api.vkAllocateCommandBuffers(&allocInfo, commands).CheckResult("vkAllocateCommandBuffers");

            if (device.HasAsyncCompute)
            {
                var asyncPoolInfo = new VkCommandPoolCreateInfo
                {
                    flags = VkCommandPoolCreateFlags.Transient,
                    queueFamilyIndex = device.TransferQueueFamily,
                };
                device.Api.vkCreateCommandPool(&asyncPoolInfo, null, out frames[i].AsyncPool)
                    .CheckResult("vkCreateCommandPool (async compute)");
                var asyncAllocInfo = new VkCommandBufferAllocateInfo
                {
                    commandPool = frames[i].AsyncPool,
                    level = VkCommandBufferLevel.Primary,
                    commandBufferCount = 1,
                };
                VkCommandBuffer asyncCommands;
                device.Api.vkAllocateCommandBuffers(&asyncAllocInfo, &asyncCommands)
                    .CheckResult("vkAllocateCommandBuffers (async compute)");
                frames[i].AsyncCommands = asyncCommands;
            }

            var fenceInfo = new VkFenceCreateInfo { flags = VkFenceCreateFlags.Signaled };
            device.Api.vkCreateFence(&fenceInfo, null, out frames[i].Fence).CheckResult("vkCreateFence");

            var semaphoreInfo = new VkSemaphoreCreateInfo();
            device.Api.vkCreateSemaphore(&semaphoreInfo, null, out frames[i].ImageAvailable).CheckResult("vkCreateSemaphore");
        }

        if (device.HasAsyncCompute)
        {
            var typeInfo = new VkSemaphoreTypeCreateInfo { semaphoreType = VkSemaphoreType.Timeline, initialValue = 0 };
            var timelineInfo = new VkSemaphoreCreateInfo { pNext = &typeInfo };
            device.Api.vkCreateSemaphore(&timelineInfo, null, out asyncTimeline)
                .CheckResult("vkCreateSemaphore (async compute timeline)");
        }
    }

    private void BeginCommands(VkCommandBuffer commands)
    {
        var beginInfo = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        device.Api.vkBeginCommandBuffer(commands, &beginInfo).CheckResult("vkBeginCommandBuffer");
    }

    // Outside rendering scopes and queries. Once per frame; returns the compute queue's command buffer. The new graphics
    // part starts without any bound state.
    public VkCommandBuffer BeginAsyncCompute()
    {
        if (!recording || part != 0 || !device.HasAsyncCompute)
            throw new InvalidOperationException("Async compute can start once per recorded frame");
        ref var frame = ref frames[frameIndex];
        device.Api.vkEndCommandBuffer(frame.Commands[part]).CheckResult("vkEndCommandBuffer");
        device.Api.vkResetCommandPool(frame.AsyncPool, VkCommandPoolResetFlags.None).CheckResult("vkResetCommandPool (async compute)");
        BeginCommands(frame.AsyncCommands);
        part = 1;
        BeginCommands(frame.Commands[part]);
        asyncOpen = true;
        return frame.AsyncCommands;
    }

    // Everything recorded from here on waits for the compute queue's work of this frame.
    public void WaitForAsyncCompute()
    {
        if (!asyncOpen || part != 1)
            return;
        ref var frame = ref frames[frameIndex];
        device.Api.vkEndCommandBuffer(frame.Commands[part]).CheckResult("vkEndCommandBuffer");
        part = 2;
        BeginCommands(frame.Commands[part]);
    }

    // Waits for the frame slot, acquires a backbuffer image and starts recording.
    // Returns false if no image is available this frame (swapchain outdated or minimized).
    public bool TryBeginFrame()
    {
        if (swapchain.Handle.IsNull || SwapchainOutdated)
            return false;

        ref var frame = ref frames[frameIndex];
        var fence = frame.Fence;
        device.Api.vkWaitForFences(1, &fence, true, ulong.MaxValue).CheckResult("vkWaitForFences");

        uint index;
        var result = device.Api.vkAcquireNextImageKHR(swapchain.Handle, ulong.MaxValue, frame.ImageAvailable, VkFence.Null, &index);
        if (result == VkResult.ErrorOutOfDateKHR)
        {
            SwapchainOutdated = true;
            return false;
        }

        if (result == VkResult.SuboptimalKHR)
            SwapchainOutdated = true; // Still usable for this frame, recreate afterwards
        else
            result.CheckResult("vkAcquireNextImageKHR");

        imageIndex = index;
        device.Api.vkResetFences(1, &fence).CheckResult("vkResetFences");
        device.Api.vkResetCommandPool(frame.Pool, VkCommandPoolResetFlags.None).CheckResult("vkResetCommandPool");

        part = 0;
        asyncOpen = false;
        BeginCommands(frame.Commands[0]);

        recording = true;
        return true;
    }

    // Ends recording and submits. The backbuffer must already be in PresentSrcKHR layout.
    // transferValue > 0 makes the graphics queue wait for that timeline value, so uploads
    // recorded on the transfer queue are visible before any command in this frame runs.
    public void EndFrame(ulong transferValue = 0, VkSemaphore transferTimeline = default)
    {
        if (!recording)
            return;

        recording = false;
        ref var frame = ref frames[frameIndex];
        device.Api.vkEndCommandBuffer(frame.Commands[part]).CheckResult("vkEndCommandBuffer");
        if (asyncOpen)
        {
            device.Api.vkEndCommandBuffer(frame.AsyncCommands).CheckResult("vkEndCommandBuffer (async compute)");
            SubmitAsyncFrame(ref frame, transferValue, transferTimeline);
            submitted = true;
            return;
        }

        var waits = stackalloc VkSemaphoreSubmitInfo[2];
        waits[0] = new VkSemaphoreSubmitInfo
        {
            semaphore = frame.ImageAvailable,
            // The swapchain image is read by the presentation engine; wait on all subsequent
            // commands before the image-layout transition and first use.
            stageMask = VkPipelineStageFlags2.AllCommands,
        };

        var waitCount = 1u;
        if (transferValue > 0)
        {
            waits[1] = new VkSemaphoreSubmitInfo
            {
                semaphore = transferTimeline,
                value = transferValue,
                stageMask = VkPipelineStageFlags2.AllCommands,
            };
            waitCount = 2;
        }

        var signal = new VkSemaphoreSubmitInfo
        {
            semaphore = swapchain.RenderFinished[imageIndex],
            stageMask = VkPipelineStageFlags2.AllCommands,
        };
        var commands = new VkCommandBufferSubmitInfo { commandBuffer = frame.Commands[0] };
        var submit = new VkSubmitInfo2
        {
            waitSemaphoreInfoCount = waitCount,
            pWaitSemaphoreInfos = waits,
            commandBufferInfoCount = 1,
            pCommandBufferInfos = &commands,
            signalSemaphoreInfoCount = 1,
            pSignalSemaphoreInfos = &signal,
        };

        lock (device.QueueLock)
        {
            var submitResult = device.Api.vkQueueSubmit2(device.Queue, 1, &submit, frame.Fence);
            if (submitResult == VkResult.ErrorDeviceLost)
                device.LogDeviceFault();
            submitResult.CheckResult("vkQueueSubmit2");
        }

        submitted = true;
    }

    // Part 0 -> compute queue -> last part; the part in between only follows part 0 in queue order. The signal after part 0
    // also covers all earlier frames on the graphics queue (their last readers of what the compute work overwrites), and the
    // last part's wait covers everything submitted after it, so the next frame cannot overwrite the compute work's inputs.
    private void SubmitAsyncFrame(ref Frame frame, ulong transferValue, VkSemaphore transferTimeline)
    {
        var partsDone = ++asyncValue;
        var asyncDone = ++asyncValue;
        VkSemaphoreSubmitInfo Semaphore(VkSemaphore semaphore, ulong value) => new()
        {
            semaphore = semaphore,
            value = value,
            stageMask = VkPipelineStageFlags2.AllCommands,
        };
        var transferWait = Semaphore(transferTimeline, transferValue);
        var firstSignal = Semaphore(asyncTimeline, partsDone);
        var asyncSignal = Semaphore(asyncTimeline, asyncDone);
        var lastWaits = stackalloc VkSemaphoreSubmitInfo[2] { Semaphore(frame.ImageAvailable, 0), asyncSignal };
        var lastSignal = Semaphore(swapchain.RenderFinished[imageIndex], 0);

        var commandInfos = stackalloc VkCommandBufferSubmitInfo[MaxParts];
        for (var i = 0; i <= part; i++)
            commandInfos[i] = new VkCommandBufferSubmitInfo { commandBuffer = frame.Commands[i] };
        var asyncInfo = new VkCommandBufferSubmitInfo { commandBuffer = frame.AsyncCommands };

        // Graphics submissions: part 0 signals, the last part waits. Everything but the last part goes in before the compute
        // work, so the graphics queue never runs dry between the parts while the CPU is still submitting.
        var graphics = stackalloc VkSubmitInfo2[MaxParts];
        for (var i = 0; i <= part; i++)
        {
            var last = i == part;
            graphics[i] = new VkSubmitInfo2
            {
                waitSemaphoreInfoCount = last ? 2u : i == 0 && transferValue > 0 ? 1u : 0u,
                pWaitSemaphoreInfos = last ? lastWaits : &transferWait,
                commandBufferInfoCount = 1,
                pCommandBufferInfos = &commandInfos[i],
                signalSemaphoreInfoCount = last || i == 0 ? 1u : 0u,
                pSignalSemaphoreInfos = last ? &lastSignal : &firstSignal,
            };
        }
        var async = new VkSubmitInfo2
        {
            waitSemaphoreInfoCount = 1,
            pWaitSemaphoreInfos = &firstSignal,
            commandBufferInfoCount = 1,
            pCommandBufferInfos = &asyncInfo,
            signalSemaphoreInfoCount = 1,
            pSignalSemaphoreInfos = &asyncSignal,
        };

        lock (device.QueueLock)
        {
            CheckSubmit(device.Api.vkQueueSubmit2(device.Queue, (uint)part, graphics, VkFence.Null));
            CheckSubmit(device.Api.vkQueueSubmit2(device.AsyncComputeQueue, 1, &async, VkFence.Null));
            CheckSubmit(device.Api.vkQueueSubmit2(device.Queue, 1, &graphics[part], frame.Fence));
        }
    }

    private void CheckSubmit(VkResult result)
    {
        if (result == VkResult.ErrorDeviceLost)
            device.LogDeviceFault();
        result.CheckResult("vkQueueSubmit2");
    }

    public void Present()
    {
        if (!submitted)
            return;

        submitted = false;
        var swapchainHandle = swapchain.Handle;
        var waitSemaphore = swapchain.RenderFinished[imageIndex];
        var index = imageIndex;
        var presentInfo = new VkPresentInfoKHR
        {
            waitSemaphoreCount = 1,
            pWaitSemaphores = &waitSemaphore,
            swapchainCount = 1,
            pSwapchains = &swapchainHandle,
            pImageIndices = &index,
        };

        VkResult result;
        lock (device.QueueLock)
            result = device.Api.vkQueuePresentKHR(device.Queue, &presentInfo);

        if (result == VkResult.ErrorOutOfDateKHR || result == VkResult.SuboptimalKHR)
            SwapchainOutdated = true;
        else
        {
            if (result == VkResult.ErrorDeviceLost)
                device.LogDeviceFault();
            result.CheckResult("vkQueuePresentKHR");
        }

        frameIndex = (frameIndex + 1) % FramesInFlight;
        FrameNumber++;
    }

    // Call after the swapchain was recreated
    public void OnSwapchainRecreated()
    {
        SwapchainOutdated = false;
    }

    // Transitions the acquired backbuffer to TransferDst, clears it, then transitions it to PresentSrcKHR
    public void ClearBackbuffer(VkClearColorValue color)
    {
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);

        Barrier(SwapchainImage, range,
            VkPipelineStageFlags2.None, VkAccessFlags2.None, VkImageLayout.Undefined,
            VkPipelineStageFlags2.Clear, VkAccessFlags2.TransferWrite, VkImageLayout.TransferDstOptimal);

        device.Api.vkCmdClearColorImage(Commands, SwapchainImage, VkImageLayout.TransferDstOptimal, &color, 1, &range);

        Barrier(SwapchainImage, range,
            VkPipelineStageFlags2.Clear, VkAccessFlags2.TransferWrite, VkImageLayout.TransferDstOptimal,
            VkPipelineStageFlags2.None, VkAccessFlags2.None, VkImageLayout.PresentSrcKHR);
    }

    public void MemoryBarrier(VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess, VkPipelineStageFlags2 dstStage,
        VkAccessFlags2 dstAccess)
    {
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = srcStage,
            srcAccessMask = srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        device.Api.vkCmdPipelineBarrier2(Commands, &dependency);
    }

    public void Barrier(
        VkImage image, VkImageSubresourceRange range,
        VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess, VkImageLayout oldLayout,
        VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess, VkImageLayout newLayout)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = srcStage,
            srcAccessMask = srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
            oldLayout = oldLayout,
            newLayout = newLayout,
            srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            image = image,
            subresourceRange = range,
        };
        var dependency = new VkDependencyInfo
        {
            imageMemoryBarrierCount = 1,
            pImageMemoryBarriers = &barrier,
        };
        device.Api.vkCmdPipelineBarrier2(Commands, &dependency);
    }

    public void Dispose()
    {
        device.WaitIdle();
        foreach (var frame in frames)
        {
            if (frame.Pool.IsNotNull)
                device.Api.vkDestroyCommandPool(frame.Pool, null);
            if (frame.AsyncPool.IsNotNull)
                device.Api.vkDestroyCommandPool(frame.AsyncPool, null);
            if (frame.Fence.IsNotNull)
                device.Api.vkDestroyFence(frame.Fence, null);
            if (frame.ImageAvailable.IsNotNull)
                device.Api.vkDestroySemaphore(frame.ImageAvailable, null);
        }
        if (asyncTimeline.IsNotNull)
            device.Api.vkDestroySemaphore(asyncTimeline, null);
    }
}
