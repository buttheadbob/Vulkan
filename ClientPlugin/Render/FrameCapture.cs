using System;
using System.Diagnostics;
using System.IO;
using ClientPlugin.Render.Vulkan;
using SixLabors.ImageSharp.PixelFormats;
using Vortice.Vulkan;
using VRage.Render.Image;
using VRageMath;
using static Vortice.Vulkan.Vulkan;

namespace ClientPlugin.Render;

// Development aid: saves one presented frame as PNG, so rendering can be checked without looking at the screen.
// Enabled by environment variables: VULKAN_SCREENSHOT=<file.png> [VULKAN_SCREENSHOT_DELAY=<seconds>, default 20].
// VULKAN_SCREENSHOT_COUNT=<n> (default 1) writes n frames, VULKAN_SCREENSHOT_INTERVAL=<seconds> apart (default 1),
// named <file>_0.png, <file>_1.png, ... when n > 1. VULKAN_SCREENSHOT_INTERVAL=0 captures n *consecutive* frames
// (burst): each frame is copied to its own read-back buffer without waiting, and the files are written after the
// last one, so temporal tests (TAA/FSR shimmer under a camera pan) see the real frame-to-frame motion.
// VULKAN_SCREENSHOT_INTERVAL=-k: the same stall-free burst, but every k-th frame (time-lapse of an effect).
internal sealed unsafe class FrameCapture : IDisposable
{
    private readonly GpuContext context;
    private readonly string path;
    private readonly double delaySeconds;
    private readonly int count;
    private readonly double intervalSeconds;
    private readonly Stopwatch time = Stopwatch.StartNew();
    private int index;
    private GpuBuffer readback;
    private VkExtent2D extent;
    private VkFormat format;
    private readonly System.Collections.Generic.List<(GpuBuffer Buffer, string File, VkExtent2D Extent, VkFormat Format)> burst = new();
    private bool Burst => count > 1 && intervalSeconds <= 0.0;

    public bool Pending { get; private set; }

    private FrameCapture(GpuContext context, string path, double delaySeconds, int count, double intervalSeconds)
    {
        this.context = context;
        this.path = path;
        this.delaySeconds = delaySeconds;
        this.count = Math.Max(1, count);
        this.intervalSeconds = Math.Max(0.0, intervalSeconds);
        frameStride = intervalSeconds < 0.0 ? Math.Max(1, (int)Math.Round(-intervalSeconds)) : 1;
    }

    private readonly int frameStride;
    private long frameCounter;

    // Raised on the render thread when a capture is recorded (index, total count); test hooks log state with it.
    public static event Action<int, int> Capturing;

    public static FrameCapture FromEnvironment(GpuContext context)
    {
        var path = Environment.GetEnvironmentVariable("VULKAN_SCREENSHOT");
        if (string.IsNullOrEmpty(path))
            return null;

        var delay = double.TryParse(Environment.GetEnvironmentVariable("VULKAN_SCREENSHOT_DELAY"), out var d) ? d : 20;
        var count = int.TryParse(Environment.GetEnvironmentVariable("VULKAN_SCREENSHOT_COUNT"), out var c) ? c : 1;
        var interval = double.TryParse(Environment.GetEnvironmentVariable("VULKAN_SCREENSHOT_INTERVAL"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var i) ? i : 1;
        RenderLog.Info($"Frame capture enabled: {path} after {delay} s ({count} x {interval} s)");
        return new FrameCapture(context, path, delay, count, interval);
    }

    // VULKAN_SCREENSHOT_FROM_TEST=1: the delay counts from the start of a test camera motion (VULKAN_TEST_PAN marks it),
    // so repeated runs capture the same view even when the world load time varies.
    private static readonly bool DelayFromTest = Environment.GetEnvironmentVariable("VULKAN_SCREENSHOT_FROM_TEST") == "1";
    private static long testStartTimestamp;

    public static void MarkTestStart() => System.Threading.Interlocked.CompareExchange(ref testStartTimestamp,
        Stopwatch.GetTimestamp(), 0);

    private double ElapsedSeconds
    {
        get
        {
            if (!DelayFromTest)
                return time.Elapsed.TotalSeconds;
            var start = System.Threading.Interlocked.Read(ref testStartTimestamp);
            return start == 0 ? -1.0 : (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
        }
    }

    public bool ShouldCapture => index < count && !Pending &&
                                 ElapsedSeconds >= delaySeconds + index * intervalSeconds &&
                                 (frameStride == 1 || frameCounter++ % frameStride == 0);

    private string CurrentPath => count == 1
        ? path
        : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? "",
            $"{Path.GetFileNameWithoutExtension(path)}_{index}{Path.GetExtension(path)}");

    // Records a copy of the backbuffer, which must be in ColorAttachmentOptimal layout and is left in it
    public void Record(VkCommandBuffer commands, FrameLoop frameLoop, VkFormat backbufferFormat)
    {
        extent = frameLoop.BackbufferExtent;
        format = backbufferFormat;
        var size = (ulong)extent.width * extent.height * (ulong)HdrReadback.BytesPerPixel(format);
        readback = GpuBuffer.Create(context, size, VkBufferUsageFlags.TransferDst, hostVisible: true);

        Capturing?.Invoke(index, count);
        var image = frameLoop.BackbufferImage;
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
        frameLoop.Barrier(image, range,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferRead, VkImageLayout.TransferSrcOptimal);

        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(extent.width, extent.height, 1),
        };
        context.Device.Api.vkCmdCopyImageToBuffer(commands, image, VkImageLayout.TransferSrcOptimal, readback.Handle, 1, &region);

        frameLoop.Barrier(image, range,
            VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferRead, VkImageLayout.TransferSrcOptimal,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal);

        Pending = true;
    }

    // After the frame was submitted: waits for it and writes the file
    public void Complete()
    {
        if (!Pending)
            return;

        Pending = false;
        var file = CurrentPath;
        index++;
        if (Burst)
        {
            // Keep the copy in flight; write every file after the last frame of the burst.
            burst.Add((readback, file, extent, format));
            readback = null;
            if (index < count)
                return;
            context.Device.WaitIdle();
            System.Threading.Tasks.Parallel.ForEach(burst, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 8 },
                entry => Write(entry.Buffer, entry.File, entry.Extent, entry.Format));
            foreach (var entry in burst)
                entry.Buffer.Dispose();
            burst.Clear();
            return;
        }
        context.Device.WaitIdle();
        Write(readback, file, extent, format);
        readback.Dispose();
        readback = null;
    }

    private static void Write(GpuBuffer readback, string file, VkExtent2D extent, VkFormat format)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file)));
            using var stream = File.Create(file);
            var size = new Vector2I((int)extent.width, (int)extent.height);
            var pitch = (int)extent.width * 4;
            if (HdrReadback.BytesPerPixel(format) == 8)
            {
                // HDR display image: converted to 8-bit sRGB (paper white = 255).
                var pixels = new byte[size.X * size.Y * 4];
                HdrReadback.ToSrgb8(readback.Mapped, pixels, size.X * size.Y);
                fixed (byte* converted = pixels)
                    MyImage.Save<Rgba32>(stream, MyImage.FileFormat.Png, (IntPtr)converted, pitch, size, 4);
            }
            else if (format is VkFormat.B8G8R8A8Srgb or VkFormat.B8G8R8A8Unorm)
                MyImage.Save<Bgra32>(stream, MyImage.FileFormat.Png, (IntPtr)readback.Mapped, pitch, size, 4);
            else
                MyImage.Save<Rgba32>(stream, MyImage.FileFormat.Png, (IntPtr)readback.Mapped, pitch, size, 4);

            RenderLog.Info($"Frame captured to {file}");
        }
        catch (Exception e)
        {
            RenderLog.Error("Frame capture failed", e);
        }
    }

    public void Dispose()
    {
        foreach (var entry in burst)
            entry.Buffer.Dispose();
        burst.Clear();
        readback?.Dispose();
    }
}
