using System;
using System.Collections.Generic;
using System.Linq;
using Vortice.Vulkan;
using VRageRender;
using static Vortice.Vulkan.Vulkan;

namespace ClientPlugin.Render.Vulkan;

// The logical device and its graphics/present queue
internal sealed unsafe class VulkanDevice : IDisposable
{
    public VkPhysicalDevice PhysicalDevice { get; private set; }
    public DeviceCapabilities Caps { get; private set; }
    public VkDevice Handle { get; private set; }
    public VkDeviceApi Api { get; private set; }
    public uint QueueFamily { get; private set; }
    public VkQueue Queue { get; private set; }

    // Separate copy engine used for asynchronous asset uploads. Null when the device has no
    // transfer-capable family different from the graphics family; uploads then fall back to the
    // graphics queue (same behaviour, just without copy-engine overlap).
    public bool HasDedicatedTransfer { get; private set; }
    public uint TransferQueueFamily { get; private set; }
    public VkQueue TransferQueue { get; private set; }

    // Second queue of the transfer family when that family can also compute (AMD: family 1 has several). Same family as the
    // transfer queue on purpose: buffers are already shared between the graphics and the transfer family (GpuContext).
    public bool HasAsyncCompute { get; private set; }
    public VkQueue AsyncComputeQueue { get; private set; }
    public bool DeviceFaultEnabled { get; private set; }
    // Hardware ray tracing (VK_KHR_acceleration_structure + VK_KHR_ray_query), enabled when the GPU supports it
    // (Phase 6). VULKAN_NO_RT=1 leaves it off.
    public bool RayTracing { get; private set; }
    // VK_EXT_mesh_shader enabled (only with VULKAN_MESHLETS=1).
    public bool MeshShaders { get; private set; }

    // The stages that read per-draw data (bucket draw data, instance lists, skinned vertices). Use this instead of
    // VertexShader in barriers: RADV runs task shaders on a separate compute ring that only synchronises when the task
    // stage is named.
    public VkPipelineStageFlags2 GeometryStages => MeshShaders
        ? VkPipelineStageFlags2.VertexShader | VkPipelineStageFlags2.TaskShaderEXT | VkPipelineStageFlags2.MeshShaderEXT
        : VkPipelineStageFlags2.VertexShader;

    // Serializes queue submission and presentation, VkQueue access must be externally synchronized
    public readonly object QueueLock = new();

    // Shared by every pipeline creation; VkPipelineCache.Null until CreatePipelineCache.
    public PipelineCache Pipelines { get; private set; }
    public VkPipelineCache PipelineCache => Pipelines?.Handle ?? VkPipelineCache.Null;

    // path null = in-memory only (tools); otherwise loaded from and saved to that file.
    public void CreatePipelineCache(string path)
    {
        Pipelines?.Dispose();
        Pipelines = new PipelineCache(this, path);
    }

    public static VulkanDevice Create(VulkanInstance instance, VkSurfaceKHR surface, MyAdapterInfo? preferredAdapter)
    {
        var candidates = instance.EnumerateDevices();
        foreach (var (_, caps) in candidates)
            RenderLog.Info("Found GPU: " + caps);

        var (physicalDevice, selected, queueFamily) = Select(instance, surface, candidates, preferredAdapter);
        RenderLog.Info("Selected GPU: " + selected.Name);

        var transferFamily = FindTransferFamily(instance, physicalDevice, queueFamily);
        if (transferFamily.HasValue)
            RenderLog.Info($"Dedicated transfer queue: family {transferFamily.Value} (graphics family {queueFamily})");
        else
            RenderLog.Info("No dedicated transfer queue family; uploads use the graphics queue");

        var extensions = new List<string> { VkNames.ToString(VK_KHR_SWAPCHAIN_EXTENSION_NAME) };
        var availableExtensions = VkNames.ToSet(instance.EnumerateDeviceExtensions(physicalDevice));
        var faultEnabled = availableExtensions.Contains("VK_EXT_device_fault");
        if (faultEnabled)
            extensions.Add("VK_EXT_device_fault");
        var faultFeatures = new VkPhysicalDeviceFaultFeaturesEXT
        {
            deviceFault = faultEnabled,
            deviceFaultVendorBinary = false,
        };

        // Ray tracing: acceleration structures + inline ray queries from any shader stage (no RT pipelines needed).
        var rayTracing = selected.RayQuery && Environment.GetEnvironmentVariable("VULKAN_NO_RT") != "1" &&
                         SupportsRayQueryFeatures(instance, physicalDevice);
        var rayQueryFeatures = new VkPhysicalDeviceRayQueryFeaturesKHR
        {
            pNext = faultEnabled ? &faultFeatures : null,
            rayQuery = true,
        };
        var accelerationFeatures = new VkPhysicalDeviceAccelerationStructureFeaturesKHR
        {
            pNext = &rayQueryFeatures,
            accelerationStructure = true,
        };
        if (rayTracing)
        {
            extensions.Add(VkNames.ToString(VK_KHR_ACCELERATION_STRUCTURE_EXTENSION_NAME));
            extensions.Add(VkNames.ToString(VK_KHR_DEFERRED_HOST_OPERATIONS_EXTENSION_NAME));
            extensions.Add(VkNames.ToString(VK_KHR_RAY_QUERY_EXTENSION_NAME));
        }
        RenderLog.Info(rayTracing
            ? "Ray tracing: enabled (acceleration structures + ray query)"
            : $"Ray tracing: off ({(selected.RayQuery ? "VULKAN_NO_RT or missing features" : "not supported by the GPU")})");

        // Mesh shaders: only for the experimental meshlet geometry path (VULKAN_MESHLETS=1, Docs/Roadmap.md A3).
        var meshShaders = availableExtensions.Contains("VK_EXT_mesh_shader") &&
                          Environment.GetEnvironmentVariable("VULKAN_MESHLETS") == "1";
        var meshFeatures = new VkPhysicalDeviceMeshShaderFeaturesEXT
        {
            pNext = rayTracing ? &accelerationFeatures : faultEnabled ? &faultFeatures : null,
            meshShader = true,
            taskShader = true,
        };
        if (meshShaders)
            extensions.Add("VK_EXT_mesh_shader");
        var features13 = new VkPhysicalDeviceVulkan13Features
        {
            pNext = meshShaders ? &meshFeatures : rayTracing ? &accelerationFeatures : faultEnabled ? &faultFeatures : null,
            dynamicRendering = true,
            synchronization2 = true,
            shaderDemoteToHelperInvocation = true,
        };
        var features12 = new VkPhysicalDeviceVulkan12Features
        {
            pNext = &features13,
            timelineSemaphore = true,
            bufferDeviceAddress = true,
            drawIndirectCount = true,
            descriptorIndexing = true,
            runtimeDescriptorArray = true,
            descriptorBindingPartiallyBound = true,
            descriptorBindingVariableDescriptorCount = true,
            shaderSampledImageArrayNonUniformIndexing = true,
            descriptorBindingSampledImageUpdateAfterBind = true,
            descriptorBindingUpdateUnusedWhilePending = true,
            scalarBlockLayout = true,
            // Optional, but enabled when supported: FSR's FP16 shader permutation needs it. No renderer pass
            // depends on it, so unsupported devices simply use the 32-bit FSR blobs.
            shaderFloat16 = selected.ShaderFloat16,
        };
        var features11 = new VkPhysicalDeviceVulkan11Features
        {
            pNext = &features12,
            shaderDrawParameters = true, // SV_InstanceID / SV_VertexID with base instance/vertex
        };
        var features2 = new VkPhysicalDeviceFeatures2 { pNext = &features11 };
        features2.features.textureCompressionBC = true;
        features2.features.samplerAnisotropy = true;
        features2.features.shaderInt64 = true;
        features2.features.independentBlend = true;
        // Optional: per-cascade shadow lists carry the draw-data index in firstInstance.
        features2.features.drawIndirectFirstInstance = selected.DrawIndirectFirstInstance;
        // Optional: fragment-shader invocation counts for the VULKAN_GPU_PROFILE overdraw log.
        features2.features.pipelineStatisticsQuery = selected.PipelineStatisticsQuery;
        // Exact sample counts for the culling check (VULKAN_STATS_PASS=occlusion, VulkanRender.StatsOcclusion).
        features2.features.occlusionQueryPrecise = Environment.GetEnvironmentVariable("VULKAN_STATS_PASS") == "occlusion";

        var asyncCompute = transferFamily.HasValue && HasSpareComputeQueue(instance, physicalDevice, transferFamily.Value);
        RenderLog.Info(asyncCompute
            ? $"Async compute queue: family {transferFamily.Value}, queue 1"
            : "No async compute queue; everything runs on the graphics queue");
        var priority = 1f;
        var transferPriorities = stackalloc float[2] { 1f, 1f };
        var queueInfos = new VkDeviceQueueCreateInfo[transferFamily.HasValue ? 2 : 1];
        queueInfos[0] = new VkDeviceQueueCreateInfo
        {
            queueFamilyIndex = queueFamily,
            queueCount = 1,
            pQueuePriorities = &priority,
        };
        if (transferFamily.HasValue)
        {
            queueInfos[1] = new VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = transferFamily.Value,
                queueCount = asyncCompute ? 2u : 1u,
                pQueuePriorities = transferPriorities,
            };
        }

        using var extensionNames = new VkStringArray(extensions);
        fixed (VkDeviceQueueCreateInfo* pQueueInfos = queueInfos)
        {
            var createInfo = new VkDeviceCreateInfo
            {
                pNext = &features2,
                queueCreateInfoCount = (uint)queueInfos.Length,
                pQueueCreateInfos = pQueueInfos,
                enabledExtensionCount = extensionNames.Length,
                ppEnabledExtensionNames = extensionNames,
            };

            VkDevice device;
            instance.Api.vkCreateDevice(physicalDevice, &createInfo, &device).CheckResult("vkCreateDevice");

            var api = GetApi(instance.Handle, device);
            VkQueue queue;
            api.vkGetDeviceQueue(queueFamily, 0, &queue);
            VkQueue transferQueue = VkQueue.Null;
            if (transferFamily.HasValue)
                api.vkGetDeviceQueue(transferFamily.Value, 0, &transferQueue);
            VkQueue asyncQueue = VkQueue.Null;
            if (asyncCompute)
                api.vkGetDeviceQueue(transferFamily.Value, 1, &asyncQueue);

            return new VulkanDevice
            {
                PhysicalDevice = physicalDevice,
                Caps = selected,
                Handle = device,
                Api = api,
                QueueFamily = queueFamily,
                Queue = queue,
                HasDedicatedTransfer = transferFamily.HasValue,
                TransferQueueFamily = transferFamily ?? queueFamily,
                TransferQueue = transferQueue,
                HasAsyncCompute = asyncCompute,
                AsyncComputeQueue = asyncQueue,
                DeviceFaultEnabled = faultEnabled,
                RayTracing = rayTracing,
                MeshShaders = meshShaders,
            };
        }
    }

    private static bool SupportsRayQueryFeatures(VulkanInstance instance, VkPhysicalDevice device)
    {
        var rayQuery = new VkPhysicalDeviceRayQueryFeaturesKHR();
        var acceleration = new VkPhysicalDeviceAccelerationStructureFeaturesKHR { pNext = &rayQuery };
        var features2 = new VkPhysicalDeviceFeatures2 { pNext = &acceleration };
        instance.Api.vkGetPhysicalDeviceFeatures2(device, &features2);
        return acceleration.accelerationStructure && rayQuery.rayQuery;
    }

    private static bool HasSpareComputeQueue(VulkanInstance instance, VkPhysicalDevice device, uint family)
    {
        uint count;
        instance.Api.vkGetPhysicalDeviceQueueFamilyProperties(device, &count, null);
        var families = new VkQueueFamilyProperties[count];
        fixed (VkQueueFamilyProperties* p = families)
            instance.Api.vkGetPhysicalDeviceQueueFamilyProperties(device, &count, p);
        return (families[family].queueFlags & VkQueueFlags.Compute) != 0 && families[family].queueCount >= 2;
    }

    // Prefers a queue family that only does transfers (a real copy engine). Falls back to any
    // transfer-capable family that is not the graphics family; null means no separate queue.
    private static uint? FindTransferFamily(VulkanInstance instance, VkPhysicalDevice device, uint graphicsFamily)
    {
        uint count;
        instance.Api.vkGetPhysicalDeviceQueueFamilyProperties(device, &count, null);
        var families = new VkQueueFamilyProperties[count];
        fixed (VkQueueFamilyProperties* p = families)
            instance.Api.vkGetPhysicalDeviceQueueFamilyProperties(device, &count, p);

        uint? fallback = null;
        for (uint i = 0; i < count; i++)
        {
            if (i == graphicsFamily || (families[i].queueFlags & VkQueueFlags.Transfer) == 0)
                continue;

            if ((families[i].queueFlags & (VkQueueFlags.Graphics | VkQueueFlags.Compute)) == 0)
                return i;

            fallback ??= i;
        }

        return fallback;
    }

    // Prefers the GPU the game selected (matched by PCI vendor and device ID), otherwise the best usable one
    private static (VkPhysicalDevice, DeviceCapabilities, uint) Select(
        VulkanInstance instance,
        VkSurfaceKHR surface,
        List<(VkPhysicalDevice Device, DeviceCapabilities Caps)> candidates,
        MyAdapterInfo? preferredAdapter)
    {
        var usable = new List<(VkPhysicalDevice Device, DeviceCapabilities Caps, uint QueueFamily)>();
        foreach (var (device, caps) in candidates)
        {
            if (!caps.MeetsRequirements(out var missing))
            {
                RenderLog.Info($"Skipping GPU {caps.Name}: missing {missing}");
                continue;
            }

            var queueFamily = FindQueueFamily(instance, device, surface);
            if (queueFamily == null)
            {
                RenderLog.Info($"Skipping GPU {caps.Name}: no queue can render and present to the game window");
                continue;
            }

            usable.Add((device, caps, queueFamily.Value));
        }

        if (usable.Count == 0)
            throw new NotSupportedException("No GPU supports the features required by the Vulkan renderer");

        if (preferredAdapter.HasValue)
        {
            var adapter = preferredAdapter.Value;
            var match = usable.FirstOrDefault(u => u.Caps.VendorId == (uint)adapter.VendorId && u.Caps.DeviceId == (uint)adapter.DeviceId);
            if (match.Caps != null)
                return (match.Device, match.Caps, match.QueueFamily);

            RenderLog.Info($"The adapter selected in the game ({adapter.Name}) has no matching Vulkan device, picking the best available");
        }

        var best = usable.OrderByDescending(u => u.Caps.Score).First();
        return (best.Device, best.Caps, best.QueueFamily);
    }

    private static uint? FindQueueFamily(VulkanInstance instance, VkPhysicalDevice device, VkSurfaceKHR surface)
    {
        uint count;
        instance.Api.vkGetPhysicalDeviceQueueFamilyProperties(device, &count, null);
        var families = new VkQueueFamilyProperties[count];
        fixed (VkQueueFamilyProperties* p = families)
            instance.Api.vkGetPhysicalDeviceQueueFamilyProperties(device, &count, p);

        for (uint i = 0; i < count; i++)
        {
            const VkQueueFlags required = VkQueueFlags.Graphics | VkQueueFlags.Compute;
            if ((families[i].queueFlags & required) != required)
                continue;

            VkBool32 presentSupported;
            instance.Api.vkGetPhysicalDeviceSurfaceSupportKHR(device, i, surface, &presentSupported).CheckResult("vkGetPhysicalDeviceSurfaceSupportKHR");
            if (presentSupported)
                return i;
        }

        return null;
    }

    public void WaitIdle()
    {
        if (Handle.IsNull)
            return;

        lock (QueueLock)
            Api.vkDeviceWaitIdle();
    }

    // VK_EXT_device_fault: call immediately after a device-lost result, before destroying the
    // device, to record the faulting GPU virtual address and vendor fault code.
    public void LogDeviceFault()
    {
        if (!DeviceFaultEnabled)
        {
            RenderLog.Warning("Device lost; VK_EXT_device_fault is not available");
            return;
        }

        try
        {
            var counts = new VkDeviceFaultCountsEXT
            {
                sType = VkStructureType.DeviceFaultCountsEXT,
            };
            Api.vkGetDeviceFaultInfoEXT(&counts, null);
            var addresses = new VkDeviceFaultAddressInfoKHR[counts.addressInfoCount];
            var vendors = new VkDeviceFaultVendorInfoKHR[counts.vendorInfoCount];
            var info = new VkDeviceFaultInfoEXT
            {
                sType = VkStructureType.DeviceFaultInfoEXT,
            };
            fixed (VkDeviceFaultAddressInfoKHR* addressPtr = addresses)
            fixed (VkDeviceFaultVendorInfoKHR* vendorPtr = vendors)
            {
                info.pAddressInfos = addressPtr;
                info.pVendorInfos = vendorPtr;
                var result = Api.vkGetDeviceFaultInfoEXT(&counts, &info);
                if (result != VkResult.Success)
                {
                    RenderLog.Warning($"vkGetDeviceFaultInfoEXT returned {result}");
                    return;
                }
                var description = VkNames.FromFixed((byte*)&info.description);
                RenderLog.Error($"GPU device fault: {description}");
                for (var i = 0; i < addresses.Length; i++)
                {
                    var a = addresses[i];
                    RenderLog.Error($"  GPU fault address {i}: {a.addressType}, " +
                                    $"0x{a.reportedAddress:X}, precision 0x{a.addressPrecision:X}");
                }
                for (var i = 0; i < vendors.Length; i++)
                {
                    var v = vendors[i];
                    var vendorDescription =
                        VkNames.FromFixed((byte*)&v.description);
                    RenderLog.Error($"  GPU vendor fault {i}: {vendorDescription}, " +
                                    $"code 0x{v.vendorFaultCode:X}, data 0x{v.vendorFaultData:X}");
                }
            }
        }
        catch (Exception e)
        {
            RenderLog.Warning($"Could not query GPU fault info: {e.Message}");
        }
    }

    public void Dispose()
    {
        if (Handle.IsNull)
            return;

        WaitIdle();
        Pipelines?.Dispose();
        Pipelines = null;
        Api.vkDestroyDevice(null);
        Handle = VkDevice.Null;
    }
}
