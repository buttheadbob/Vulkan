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
// named <file>_0.png, <file>_1.png, ... when n > 1.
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

    public bool Pending { get; private set; }

    private FrameCapture(GpuContext context, string path, double delaySeconds, int count, double intervalSeconds)
    {
        this.context = context;
        this.path = path;
        this.delaySeconds = delaySeconds;
        this.count = Math.Max(1, count);
        this.intervalSeconds = Math.Max(0.0, intervalSeconds);
    }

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

    public bool ShouldCapture => index < count && !Pending &&
                                 time.Elapsed.TotalSeconds >= delaySeconds + index * intervalSeconds;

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
        context.Device.WaitIdle();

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
        finally
        {
            readback.Dispose();
            readback = null;
        }
    }

    public void Dispose()
    {
        readback?.Dispose();
    }
}
