using System;
using System.IO;
using ClientPlugin.Render.Vulkan;
using SixLabors.ImageSharp.PixelFormats;
using VRage.Render.Image;
using VRageMath;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Top-down depth map along the local planet up around the camera ("can this point see the sky?").
// Voxels are rendered depth-only with a camera-relative reverse-Z orthographic projection: the top of
// the volume (Height above the camera) is depth 1, the bottom (Height below) is 0, cleared to 0. A
// point whose stored depth is greater than its own depth has geometry above it, so weather particles
// there are under a roof or overhang (caves) and are removed by the particle simulation.
internal sealed unsafe class SkyOcclusionMap : IDisposable
{
    public const uint Size = 1024;
    public const float HalfExtent = 128f; // 256 m square, 0.25 m texels
    public const float Height = 300f;     // volume reaches this far above and below the camera

    private readonly GpuContext context;
    private GpuImage image;

    // VULKAN_DEBUG_SKY_OCCLUSION=<file.png>: saves one map (white = high/near the sky) for checks.
    private readonly string dumpPath = Environment.GetEnvironmentVariable("VULKAN_DEBUG_SKY_OCCLUSION");
    private int dumpFrames = 120; // let the clipmap load before dumping
    private GpuBuffer dumpBuffer;
    private int dumpWait;

    public SkyOcclusionMap(GpuContext context)
    {
        this.context = context;
    }

    public uint Slot { get; private set; }

    // Camera-relative (current camera) row-vector view-projection of the map contents; re-anchored
    // every frame when the map itself is reused from an earlier frame.
    public Matrix ViewProjection { get; private set; }

    // The view-projection the map was rendered with (relative to MapCameraPosition).
    public Matrix MapViewProjection { get; private set; }

    public Vector3D MapCameraPosition { get; private set; }

    // Reuses the stored map for a camera that moved since it was rendered: positions relative to the
    // new camera are shifted to the map's camera before the map projection.
    public void Reanchor(Vector3D cameraPosition)
    {
        ViewProjection = Matrix.CreateTranslation((Vector3)(cameraPosition - MapCameraPosition)) * MapViewProjection;
    }

    // Orthographic camera used by the voxel pass for culling and drawing.
    public CameraState Camera { get; private set; }

    public bool Valid { get; private set; }

    public VkExtent2D Extent => new(Size, Size);

    // Builds the view for this frame. The map centre is snapped to whole texels in the map plane so
    // roof edges do not crawl as the camera moves.
    public bool Prepare(Vector3D cameraPosition, Vector3D gravity)
    {
        if (gravity.LengthSquared() < 1e-8)
        {
            Valid = false;
            return false;
        }

        if (image == null)
        {
            image = GpuImage.Create2D(context, Size, Size, 1, 1, VkFormat.D32Sfloat,
                VkImageUsageFlags.DepthStencilAttachment | VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferSrc);
            Slot = context.Bindless.AllocateTextureSlot();
            context.Bindless.WriteTexture(Slot, image.View);
        }

        var up = -Vector3D.Normalize(gravity);
        var right = Vector3D.Normalize(Vector3D.CalculatePerpendicularVector(up));
        var forward = Vector3D.Cross(up, right);
        var texel = 2.0 * HalfExtent / Size;
        var snap = new Vector3D(
            Math.IEEERemainder(Vector3D.Dot(cameraPosition, right), texel),
            Math.IEEERemainder(Vector3D.Dot(cameraPosition, forward), texel),
            0);
        var center = (Vector3)(-right * snap.X - forward * snap.Y);

        var eye = center + (Vector3)up * Height;
        var view = Matrix.CreateLookAt(eye, center, (Vector3)forward);
        // VRageMath CreateOrthographic maps the near plane to 0; flip to reverse-Z (top = 1).
        var projection = Matrix.CreateOrthographic(2f * HalfExtent, 2f * HalfExtent, 0f, 2f * Height);
        projection.M33 = -projection.M33;
        projection.M43 = 1f - projection.M43;
        MapViewProjection = view * projection;
        ViewProjection = MapViewProjection;
        MapCameraPosition = cameraPosition;
        Camera = CameraState.CreateOrthographic(view, projection, cameraPosition);
        return true;
    }

    public void Begin(VkCommandBuffer commands)
    {
        var api = context.Device.Api;
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Depth, 0, 1, 0, 1);
        var toAttachment = new VkImageMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.FragmentShader,
            srcAccessMask = VkAccessFlags2.None,
            dstStageMask = VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
            dstAccessMask = VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite,
            oldLayout = VkImageLayout.Undefined,
            newLayout = VkImageLayout.DepthAttachmentOptimal,
            image = image.Handle,
            subresourceRange = range,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &toAttachment };
        api.vkCmdPipelineBarrier2(commands, &dependency);

        var depthAttachment = new VkRenderingAttachmentInfo
        {
            imageView = image.View,
            imageLayout = VkImageLayout.DepthAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue { depthStencil = new VkClearDepthStencilValue(0f, 0) },
        };
        var info = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, Size, Size),
            layerCount = 1,
            pDepthAttachment = &depthAttachment,
        };
        api.vkCmdBeginRendering(commands, &info);
    }

    public void End(VkCommandBuffer commands)
    {
        var api = context.Device.Api;
        api.vkCmdEndRendering(commands);
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Depth, 0, 1, 0, 1);
        var toRead = new VkImageMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
            srcAccessMask = VkAccessFlags2.DepthStencilAttachmentWrite,
            dstStageMask = VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.VertexShader |
                           VkPipelineStageFlags2.FragmentShader,
            dstAccessMask = VkAccessFlags2.ShaderSampledRead,
            oldLayout = VkImageLayout.DepthAttachmentOptimal,
            newLayout = VkImageLayout.ShaderReadOnlyOptimal,
            image = image.Handle,
            subresourceRange = range,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &toRead };
        api.vkCmdPipelineBarrier2(commands, &dependency);
        Valid = true;
        RecordDump(commands);
    }

    private void RecordDump(VkCommandBuffer commands)
    {
        if (string.IsNullOrEmpty(dumpPath))
            return;
        if (dumpBuffer != null)
        {
            // Two frames in flight: the copy has completed once this slot comes around again.
            if (++dumpWait > 3)
                SaveDump();
            return;
        }
        if (--dumpFrames > 0)
            return;

        var api = context.Device.Api;
        dumpBuffer = GpuBuffer.Create(context, (ulong)Size * Size * 4, VkBufferUsageFlags.TransferDst, hostVisible: true);
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Depth, 0, 1, 0, 1);
        var toCopy = new VkImageMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.VertexShader |
                           VkPipelineStageFlags2.FragmentShader,
            srcAccessMask = VkAccessFlags2.ShaderSampledRead,
            dstStageMask = VkPipelineStageFlags2.Copy,
            dstAccessMask = VkAccessFlags2.TransferRead,
            oldLayout = VkImageLayout.ShaderReadOnlyOptimal,
            newLayout = VkImageLayout.TransferSrcOptimal,
            image = image.Handle,
            subresourceRange = range,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &toCopy };
        api.vkCmdPipelineBarrier2(commands, &dependency);
        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Depth, 0, 0, 1),
            imageExtent = new VkExtent3D(Size, Size, 1),
        };
        api.vkCmdCopyImageToBuffer(commands, image.Handle, VkImageLayout.TransferSrcOptimal, dumpBuffer.Handle, 1, &region);
        var back = toCopy with
        {
            srcStageMask = VkPipelineStageFlags2.Copy,
            srcAccessMask = VkAccessFlags2.TransferRead,
            dstStageMask = VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.VertexShader |
                           VkPipelineStageFlags2.FragmentShader,
            dstAccessMask = VkAccessFlags2.ShaderSampledRead,
            oldLayout = VkImageLayout.TransferSrcOptimal,
            newLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };
        dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &back };
        api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private void SaveDump()
    {
        try
        {
            var depth = new ReadOnlySpan<float>((void*)dumpBuffer.Mapped, (int)(Size * Size));
            var pixels = new byte[Size * Size * 4];
            float min = 1f, max = 0f;
            foreach (var d in depth)
            {
                if (d <= 0f) continue;
                min = Math.Min(min, d);
                max = Math.Max(max, d);
            }
            var scale = max > min ? 1f / (max - min) : 1f;
            for (var i = 0; i < depth.Length; i++)
            {
                // Empty texels (cleared to 0, open to the bottom of the volume) are drawn dark red.
                var empty = depth[i] <= 0f;
                var v = empty ? (byte)0 : (byte)(40 + 215 * Math.Clamp((depth[i] - min) * scale, 0f, 1f));
                pixels[i * 4] = empty ? (byte)90 : v;
                pixels[i * 4 + 1] = v;
                pixels[i * 4 + 2] = v;
                pixels[i * 4 + 3] = 255;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dumpPath)) ?? ".");
            using var stream = File.Create(dumpPath);
            fixed (byte* data = pixels)
                MyImage.Save<Rgba32>(stream, MyImage.FileFormat.Png, (IntPtr)data, (int)Size * 4,
                    new Vector2I((int)Size, (int)Size), 4);
            var metres = (max - min) * 2f * Height;
            RenderLog.Info($"Sky occlusion map saved to {dumpPath} (depth {min:F4}..{max:F4}, {metres:F1} m relief)");
        }
        catch (Exception e)
        {
            RenderLog.Error("Sky occlusion dump failed", e);
        }
        finally
        {
            dumpBuffer.Dispose();
            dumpBuffer = null;
            dumpFrames = int.MaxValue;
        }
    }

    public void Dispose()
    {
        if (image == null)
            return;
        context.Bindless.FreeTextureSlot(Slot);
        image.Dispose();
        image = null;
        dumpBuffer?.Dispose();
        dumpBuffer = null;
        Valid = false;
    }
}
