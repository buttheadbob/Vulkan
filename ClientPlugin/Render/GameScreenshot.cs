using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using ClientPlugin.Render.Vulkan;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Vortice.Vulkan;
using VRage.FileSystem;
using VRage.Utils;
using VRageMath;
using VRageRender;
using VRageRender.Messages;

namespace ClientPlugin.Render;

// The game's screenshots (MyRenderMessageTakeScreenshot): F4, world-save thumbnails (0.5x), blueprint and grid
// thumbnails, visual-script screenshots. Like stock MyRender11: IgnoreSprites captures the scene before the GUI,
// otherwise after it; the file format follows the extension and MyRenderProxy.ScreenshotTaken reports the result
// (HUD notification, blueprint screen). Stock re-renders the scene at SizeMultiplier x the resolution; we capture
// the presented frame and resample it (thumbnails are downscales). The readback waits for the frame, the encode
// runs on a worker so a 4K PNG does not stall the render thread.
internal sealed unsafe class GameScreenshot : IDisposable
{
    private readonly struct Request
    {
        public readonly string Path;
        public readonly Vector2 SizeMultiplier;
        public readonly bool IgnoreSprites;
        public readonly bool ShowNotification;

        public Request(string path, Vector2 sizeMultiplier, bool ignoreSprites, bool showNotification)
        {
            Path = path;
            SizeMultiplier = sizeMultiplier;
            IgnoreSprites = ignoreSprites;
            ShowNotification = showNotification;
        }
    }

    private readonly struct Result
    {
        public readonly string Path;
        public readonly bool Success;
        public readonly bool ShowNotification;

        public Result(string path, bool success, bool showNotification)
        {
            Path = path;
            Success = success;
            ShowNotification = showNotification;
        }
    }

    private readonly GpuContext context;
    private readonly ConcurrentQueue<Result> finished = new();
    private Request? request;
    private Request recorded;
    private GpuBuffer readback;
    private VkExtent2D extent;
    private VkFormat format;

    public GameScreenshot(GpuContext context)
    {
        this.context = context;
    }

    public void Take(MyRenderMessageTakeScreenshot message)
    {
        // Stock MyScreenshot: no path = <UserData>/Screenshots/<date time>.png
        var path = message.PathToSave;
        if (string.IsNullOrEmpty(path))
        {
            var folder = Path.Combine(MyFileSystem.UserDataPath, "Screenshots");
            path = Path.Combine(folder, MyValueFormatter.GetFormatedDateTimeForFilename(DateTime.Now) + ".png");
        }

        request = new Request(path, message.SizeMultiplier, message.IgnoreSprites, message.ShowNotification);
    }

    // Whether the capture belongs before (scene only) or after the GUI sprites of this frame.
    public bool WantsSceneOnly => request is { IgnoreSprites: true } && readback == null;
    public bool WantsWithSprites => request is { IgnoreSprites: false } && readback == null;

    // Records a copy of the backbuffer, which must be in ColorAttachmentOptimal layout and is left in it.
    public void Record(VkCommandBuffer commands, FrameLoop frameLoop, VkFormat backbufferFormat)
    {
        if (request == null || readback != null)
            return;

        recorded = request.Value;
        request = null;
        extent = frameLoop.BackbufferExtent;
        format = backbufferFormat;
        readback = GpuBuffer.Create(context, (ulong)extent.width * extent.height * (ulong)HdrReadback.BytesPerPixel(format),
            VkBufferUsageFlags.TransferDst, hostVisible: true);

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
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite | VkAccessFlags2.ColorAttachmentRead,
            VkImageLayout.ColorAttachmentOptimal);
    }

    // After the frame was submitted: reads the pixels back and starts the encode. Also reports finished files to
    // the game; textureUnload drops a cached copy of the file (a blueprint thumbnail shown in the GUI) like stock.
    public void Complete(Func<string, int> textureUnload)
    {
        while (finished.TryDequeue(out var result))
        {
            if (result.Success)
                textureUnload(result.Path);
            MyRenderProxy.ScreenshotTaken(result.Success, result.Path, result.ShowNotification);
        }

        if (readback == null)
            return;

        context.Device.WaitIdle();
        var width = (int)extent.width;
        var height = (int)extent.height;
        var pixels = new byte[width * height * 4];
        if (HdrReadback.BytesPerPixel(format) == 8)
            HdrReadback.ToSrgb8((void*)readback.Mapped, pixels, width * height); // HDR display image -> RGBA8 sRGB
        else
            new ReadOnlySpan<byte>((void*)readback.Mapped, pixels.Length).CopyTo(pixels);
        readback.Dispose();
        readback = null;

        var shot = recorded;
        var bgra = format is VkFormat.B8G8R8A8Srgb or VkFormat.B8G8R8A8Unorm;
        Task.Run(() => finished.Enqueue(new Result(shot.Path,
            bgra ? Save<Bgra32>(shot, pixels, width, height) : Save<Rgba32>(shot, pixels, width, height),
            shot.ShowNotification)));
    }

    private static bool Save<TPixel>(Request shot, byte[] pixels, int width, int height)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        try
        {
            // The swapchain alpha is not meaningful (blend leftovers); screenshots are opaque.
            for (var i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;

            using var image = Image.LoadPixelData<TPixel>(pixels, width, height);

            var targetWidth = Math.Max(1, (int)Math.Round(width * shot.SizeMultiplier.X));
            var targetHeight = Math.Max(1, (int)Math.Round(height * shot.SizeMultiplier.Y));
            // Stock refuses surfaces larger than 16384.
            if (targetWidth > 16384 || targetHeight > 16384)
            {
                RenderLog.Warning($"Screenshot {shot.Path} not taken: {targetWidth}x{targetHeight} is too large");
                return false;
            }
            if (targetWidth != width || targetHeight != height)
                image.Mutate(x => x.Resize(targetWidth, targetHeight, KnownResamplers.Lanczos3));

            var directory = Path.GetDirectoryName(Path.GetFullPath(shot.Path));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            using var stream = File.Create(shot.Path);
            switch (Path.GetExtension(shot.Path).ToLowerInvariant())
            {
                case ".jpg":
                case ".jpeg":
                    image.SaveAsJpeg(stream);
                    break;
                case ".bmp":
                    image.SaveAsBmp(stream);
                    break;
                default:
                    image.SaveAsPng(stream);
                    break;
            }

            RenderLog.Info($"Screenshot saved: {shot.Path} ({targetWidth}x{targetHeight})");
            return true;
        }
        catch (Exception e)
        {
            RenderLog.Error($"Screenshot {shot.Path} failed", e);
            return false;
        }
    }

    public void Dispose()
    {
        readback?.Dispose();
        readback = null;
    }
}
