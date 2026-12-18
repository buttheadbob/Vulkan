using System;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace ClientPlugin.Render.Vulkan;

// An optimally tiled image with a view covering all of it
internal sealed unsafe class GpuImage : IDisposable
{
    private readonly GpuContext context;

    public VkImage Handle { get; private set; }
    public VkImageView View { get; private set; }
    public GpuAllocation Allocation { get; private set; }
    public bool IsDisposed { get; private set; }
    public VkFormat Format { get; }
    public uint Width { get; }
    public uint Height { get; }
    public uint MipLevels { get; }
    public uint ArrayLayers { get; }
    public bool IsCube { get; }

    public VkImageSubresourceRange FullRange => new(AspectOf(Format), 0, MipLevels, 0, ArrayLayers);

    private GpuImage(GpuContext context, VkImage handle, VkImageView view, GpuAllocation allocation,
        VkFormat format, uint width, uint height, uint mipLevels, uint arrayLayers, bool isCube)
    {
        this.context = context;
        Handle = handle;
        View = view;
        Allocation = allocation;
        Format = format;
        Width = width;
        Height = height;
        MipLevels = mipLevels;
        ArrayLayers = arrayLayers;
        IsCube = isCube;
    }

    // VULKAN_SHARED_TARGETS=1: create render targets with concurrent sharing like textures (the old way, for comparison).
    private static readonly bool SharedTargets = Environment.GetEnvironmentVariable("VULKAN_SHARED_TARGETS") == "1";

    public static GpuImage Create2D(GpuContext context, uint width, uint height, uint mipLevels, uint arrayLayers,
        VkFormat format, VkImageUsageFlags usage, bool isCube = false, VkSampleCountFlags samples = VkSampleCountFlags.Count1)
    {
        var api = context.Device.Api;

        // Render targets and storage images are only used on the graphics queue: exclusive, so the driver may keep them
        // compressed and fast-clear them (concurrent images cannot on AMD). Only textures are uploaded by the transfer queue.
        var shared = SharedTargets || (usage & (VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.DepthStencilAttachment |
                                                VkImageUsageFlags.Storage)) == 0;
        VkImage image;
        fixed (uint* queueFamilies = shared ? context.QueueFamilies : null)
        {
            var createInfo = new VkImageCreateInfo
            {
                flags = isCube ? VkImageCreateFlags.CubeCompatible : VkImageCreateFlags.None,
                imageType = VkImageType.Image2D,
                format = format,
                extent = new VkExtent3D(width, height, 1),
                mipLevels = mipLevels,
                arrayLayers = arrayLayers,
                samples = samples,
                tiling = VkImageTiling.Optimal,
                usage = usage,
                sharingMode = shared ? context.SharingMode : VkSharingMode.Exclusive,
                queueFamilyIndexCount = shared ? (uint)(context.QueueFamilies?.Length ?? 0) : 0u,
                pQueueFamilyIndices = queueFamilies,
                initialLayout = VkImageLayout.Undefined,
            };

            api.vkCreateImage(&createInfo, null, &image).CheckResult("vkCreateImage");
        }

        VkMemoryRequirements requirements;
        api.vkGetImageMemoryRequirements(image, &requirements);
        var allocation = context.Memory.Allocate(requirements, VkMemoryPropertyFlags.DeviceLocal, VkMemoryPropertyFlags.None, linear: false);
        api.vkBindImageMemory(image, allocation.Memory, allocation.Offset).CheckResult("vkBindImageMemory");

        var viewType = isCube
            ? arrayLayers > 6 ? VkImageViewType.ImageCubeArray : VkImageViewType.ImageCube
            : arrayLayers > 1 ? VkImageViewType.Image2DArray : VkImageViewType.Image2D;

        var viewInfo = new VkImageViewCreateInfo
        {
            image = image,
            viewType = viewType,
            format = format,
            subresourceRange = new VkImageSubresourceRange(AspectOf(format), 0, mipLevels, 0, arrayLayers),
        };

        VkImageView view;
        api.vkCreateImageView(&viewInfo, null, &view).CheckResult("vkCreateImageView");

        return new GpuImage(context, image, view, allocation, format, width, height, mipLevels, arrayLayers, isCube);
    }

    public static VkImageAspectFlags AspectOf(VkFormat format) => format switch
    {
        VkFormat.D16Unorm or VkFormat.D32Sfloat or VkFormat.X8D24UnormPack32 => VkImageAspectFlags.Depth,
        VkFormat.D16UnormS8Uint or VkFormat.D24UnormS8Uint or VkFormat.D32SfloatS8Uint => VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil,
        _ => VkImageAspectFlags.Color,
    };

    public void Dispose()
    {
        if (IsDisposed)
            return;

        IsDisposed = true;
        var handle = Handle;
        var view = View;
        var allocation = Allocation;
        var device = context.Device;
        var memory = context.Memory;
        context.Release(() =>
        {
            device.Api.vkDestroyImageView(view, null);
            device.Api.vkDestroyImage(handle, null);
            memory.Free(allocation);
        });

        Handle = VkImage.Null;
        View = VkImageView.Null;
        Allocation = default;
    }
}
