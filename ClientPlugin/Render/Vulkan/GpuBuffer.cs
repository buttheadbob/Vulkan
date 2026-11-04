using System;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace ClientPlugin.Render.Vulkan;

internal sealed unsafe class GpuBuffer : IDisposable
{
    private readonly GpuContext context;

    public VkBuffer Handle { get; private set; }
    public GpuAllocation Allocation { get; private set; }
    public ulong Size { get; }
    public bool IsDisposed { get; private set; }
    public string DebugName { get; set; }
    private ulong hostVramReserved; // bytes counted against the host-visible VRAM budget (0: system memory)

    // Address for shader access through pointers (buffer device address)
    public ulong DeviceAddress { get; }

    // Persistently mapped, null if not host visible
    public byte* Mapped => Allocation.Mapped;

    private GpuBuffer(GpuContext context, VkBuffer handle, GpuAllocation allocation, ulong size, ulong deviceAddress)
    {
        this.context = context;
        Handle = handle;
        Allocation = allocation;
        Size = size;
        DeviceAddress = deviceAddress;
    }

    // VULKAN_NO_DEVICE_LOCAL_HOST=1 turns the preference off (A/B measurements).
    private static readonly bool LogLargeHostVram = Environment.GetEnvironmentVariable("VULKAN_GPU_PROFILE") == "1";
    private static readonly bool DisableDeviceLocalHost =
        Environment.GetEnvironmentVariable("VULKAN_NO_DEVICE_LOCAL_HOST") == "1";

    // hostVisible: CPU-written every frame or staging (host visible + coherent, device local if available, as with resizable BAR)
    // deviceLocalPreferred (with hostVisible): ask for host-visible VRAM (BAR / resizable BAR) so that the GPU reads (and
    // writes) the buffer at VRAM speed instead of across PCIe. Use it for CPU-write-only / GPU-hot data (per-frame actor,
    // part and range records, transients, indirect draw buckets); NOT for buffers the CPU reads back (screenshots,
    // counters): reads of write-combined VRAM are very slow. Falls back to system memory when VRAM-visible memory is full.
    // hostCached: CPU read-back buffers (a host-visible, cached memory type when the device has one: reads of
    // uncached write-combined memory are very slow).
    public static GpuBuffer Create(GpuContext context, ulong size, VkBufferUsageFlags usage, bool hostVisible,
        bool deviceLocalPreferred = false, bool hostCached = false)
    {
        var api = context.Device.Api;
        usage |= VkBufferUsageFlags.ShaderDeviceAddress;

        VkBuffer buffer;
        fixed (uint* queueFamilies = context.QueueFamilies)
        {
            var createInfo = new VkBufferCreateInfo
            {
                size = size,
                usage = usage,
                sharingMode = context.SharingMode,
                queueFamilyIndexCount = (uint)(context.QueueFamilies?.Length ?? 0),
                pQueueFamilyIndices = queueFamilies,
            };

            api.vkCreateBuffer(&createInfo, null, &buffer).CheckResult("vkCreateBuffer");
        }

        VkMemoryRequirements requirements;
        api.vkGetBufferMemoryRequirements(buffer, &requirements);

        const VkMemoryPropertyFlags HostFlags = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
        GpuAllocation allocation;
        ulong reserved = 0;
        if (!hostVisible)
            allocation = context.Memory.Allocate(requirements, VkMemoryPropertyFlags.DeviceLocal, VkMemoryPropertyFlags.None, linear: true);
        else if (deviceLocalPreferred && !DisableDeviceLocalHost && context.Memory.TryReserveHostVram(requirements.size))
        {
            try
            {
                allocation = context.Memory.Allocate(requirements, HostFlags, VkMemoryPropertyFlags.DeviceLocal, linear: true);
                reserved = requirements.size;
                if (LogLargeHostVram && requirements.size >= (24ul << 20))
                    RenderLog.Info($"Host-visible VRAM buffer {requirements.size >> 20} MB from " +
                                   new System.Diagnostics.StackTrace(1, false).GetFrame(0)?.GetMethod()?.DeclaringType?.Name + "." +
                                   new System.Diagnostics.StackTrace(1, false).GetFrame(0)?.GetMethod()?.Name);
            }
            catch (Exception)
            {
                context.Memory.ReleaseHostVram(requirements.size);
                allocation = context.Memory.Allocate(requirements, HostFlags, VkMemoryPropertyFlags.None, linear: true);
            }
        }
        else
            allocation = context.Memory.Allocate(requirements, HostFlags,
                hostCached ? VkMemoryPropertyFlags.HostCached : VkMemoryPropertyFlags.None, linear: true);

        api.vkBindBufferMemory(buffer, allocation.Memory, allocation.Offset).CheckResult("vkBindBufferMemory");

        var addressInfo = new VkBufferDeviceAddressInfo { buffer = buffer };
        var address = api.vkGetBufferDeviceAddress(&addressInfo);

        return new GpuBuffer(context, buffer, allocation, size, address) { hostVramReserved = reserved };
    }

    public void Dispose()
    {
        if (IsDisposed)
            return;

        IsDisposed = true;
        var handle = Handle;
        var allocation = Allocation;
        var device = context.Device;
        var memory = context.Memory;
        var reserved = hostVramReserved;
        hostVramReserved = 0;
        context.Release(() =>
        {
            device.Api.vkDestroyBuffer(handle, null);
            memory.Free(allocation);
            if (reserved != 0)
                memory.ReleaseHostVram(reserved);
        });

        Handle = VkBuffer.Null;
        Allocation = default;
    }
}
