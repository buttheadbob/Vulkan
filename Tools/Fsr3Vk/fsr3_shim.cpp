// Minimal C bridge around the FidelityFX FSR3.1 Vulkan upscaler for the Space Engineers plugin.
// The public API is deliberately small: the C# side only supplies raw Vulkan handles and per-frame values.
//
// The renderer keeps one context alive and dispatches at dynamic render sizes (AMD's dynamic-resolution path), so
// changing the upscaling preset does not create or destroy an effect. The bridge still supports several handles;
// a context is destroyed only when the output/maximum render size changes or the plugin shuts down.
#include <FidelityFX/host/ffx_fsr3upscaler.h>
#include <FidelityFX/host/backends/vk/ffx_vk.h>
#include <vulkan/vulkan.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cmath>
#include <dlfcn.h>

#define FSR3_EXPORT extern "C" __attribute__((visibility("default")))

struct Fsr3ImageInfo
{
    VkImage image;
    uint32_t width;
    uint32_t height;
    int32_t format; // VkFormat of the image (translated with the SDK's ffxGetSurfaceFormatVK)
    int32_t usage;  // FfxResourceUsage
};

struct Fsr3CreateInfo
{
    VkDevice device;
    VkPhysicalDevice physicalDevice;
    PFN_vkGetDeviceProcAddr getDeviceProcAddr;
    uint32_t renderWidth;
    uint32_t renderHeight;
    uint32_t upscaleWidth;
    uint32_t upscaleHeight;
};

struct Fsr3DispatchInfo
{
    VkCommandBuffer commandBuffer;
    Fsr3ImageInfo color;
    Fsr3ImageInfo depth;
    Fsr3ImageInfo motionVectors;
    Fsr3ImageInfo exposure;
    Fsr3ImageInfo reactive;
    Fsr3ImageInfo output;
    float jitterX;
    float jitterY;
    float motionScaleX;
    float motionScaleY;
    float sharpness;
    float frameTimeMilliseconds;
    float preExposure;
    float cameraNear;
    float cameraFar;
    float cameraFovVertical;
    int32_t reset;
    uint32_t viewSpaceToMeters; // 0/1
    uint32_t renderWidth;
    uint32_t renderHeight;
    uint32_t upscaleWidth;
    uint32_t upscaleHeight;
    int32_t debugView; // FFX_FSR3UPSCALER_DISPATCH_DRAW_DEBUG_VIEW
    // Optional (image == VK_NULL_HANDLE: unused). Glass and other transparent surfaces that keep valid motion:
    // FSR tightens its history rectification there instead of resetting the accumulation like the reactive mask.
    Fsr3ImageInfo transparencyAndComposition;
};

static constexpr int FSR3_MAX_CONTEXTS = 16;

struct Fsr3Context
{
    bool used;
    FfxFsr3UpscalerContext* effect;
    uint8_t* scratch;
    FfxInterface interface;
    uint32_t renderWidth;
    uint32_t renderHeight;
    uint32_t upscaleWidth;
    uint32_t upscaleHeight;

    VkImage sharedDepth;
    VkDeviceMemory sharedDepthMemory;
    VkImage sharedMotion;
    VkDeviceMemory sharedMotionMemory;
    VkImage sharedReconstructedDepth;
    VkDeviceMemory sharedReconstructedDepthMemory;
};

static Fsr3Context g_contexts[FSR3_MAX_CONTEXTS];
static VkDevice g_device = VK_NULL_HANDLE;
static VkPhysicalDevice g_physicalDevice = VK_NULL_HANDLE;

// VULKAN_FSR_DEBUG_CHECK=1 enables the SDK's dispatch validation (wrong depth/jitter/motion conventions).
static void Fsr3Message(FfxMsgType type, const wchar_t* message)
{
    if (message)
        fprintf(stderr, "FSR3[%d]: %ls\n", (int)type, message);
}

static uint32_t FindMemoryType(VkPhysicalDevice physicalDevice, uint32_t typeFilter, VkMemoryPropertyFlags properties)
{
    VkPhysicalDeviceMemoryProperties memoryProperties;
    vkGetPhysicalDeviceMemoryProperties(physicalDevice, &memoryProperties);
    for (uint32_t i = 0; i < memoryProperties.memoryTypeCount; i++)
        if ((typeFilter & (1u << i)) && (memoryProperties.memoryTypes[i].propertyFlags & properties) == properties &&
            !(memoryProperties.memoryTypes[i].propertyFlags &
              (VK_MEMORY_PROPERTY_DEVICE_COHERENT_BIT_AMD | VK_MEMORY_PROPERTY_DEVICE_UNCACHED_BIT_AMD)))
            return i;
    return 0;
}

static bool CreateImage(uint32_t width, uint32_t height, VkFormat format, VkImageUsageFlags usage,
    VkImage* image, VkDeviceMemory* memory)
{
    VkImageCreateInfo info{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO};
    info.imageType = VK_IMAGE_TYPE_2D;
    info.format = format;
    info.extent = {width, height, 1};
    info.mipLevels = 1;
    info.arrayLayers = 1;
    info.samples = VK_SAMPLE_COUNT_1_BIT;
    info.tiling = VK_IMAGE_TILING_OPTIMAL;
    info.usage = usage;
    info.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    info.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    if (vkCreateImage(g_device, &info, nullptr, image) != VK_SUCCESS)
        return false;
    VkMemoryRequirements requirements;
    vkGetImageMemoryRequirements(g_device, *image, &requirements);
    VkMemoryAllocateInfo allocation{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    allocation.allocationSize = requirements.size;
    allocation.memoryTypeIndex = FindMemoryType(g_physicalDevice, requirements.memoryTypeBits,
        VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
    if (vkAllocateMemory(g_device, &allocation, nullptr, memory) != VK_SUCCESS)
        return false;
    return vkBindImageMemory(g_device, *image, *memory, 0) == VK_SUCCESS;
}

// The caller passes Vulkan formats: the FfxSurfaceFormat numbering differs between SDK versions, and hard-coded enum
// values in the plugin were off by one (R16G16_FLOAT/R8_UNORM/R32_FLOAT read as R10G10B10A2/R16_SNORM/R8G8_UINT -
// FSR consumed garbage motion vectors, depth, reactive mask and exposure). The SDK's own translation keeps them in sync.
static FfxResourceDescription Description(const Fsr3ImageInfo& image)
{
    FfxResourceDescription description{};
    description.type = FFX_RESOURCE_TYPE_TEXTURE2D;
    description.format = ffxGetSurfaceFormatVK((VkFormat)image.format);
    description.width = image.width;
    description.height = image.height;
    description.depth = 1;
    description.mipCount = 1;
    description.flags = FFX_RESOURCE_FLAGS_NONE;
    description.usage = (FfxResourceUsage)image.usage;
    return description;
}

static FfxResource Resource(const Fsr3ImageInfo& image, const wchar_t* name, FfxResourceStates state,
    FfxResourceFlags flags = FFX_RESOURCE_FLAGS_NONE)
{
    FfxResourceDescription description = Description(image);
    description.flags = flags;
    return ffxGetResourceVK((void*)image.image, description, name, state);
}

static void DestroyContext(Fsr3Context& context)
{
    if (context.effect)
    {
        ffxFsr3UpscalerContextDestroy(context.effect);
        free(context.effect);
        context.effect = nullptr;
    }
    if (context.sharedDepth)
        vkDestroyImage(g_device, context.sharedDepth, nullptr);
    if (context.sharedDepthMemory)
        vkFreeMemory(g_device, context.sharedDepthMemory, nullptr);
    if (context.sharedMotion)
        vkDestroyImage(g_device, context.sharedMotion, nullptr);
    if (context.sharedMotionMemory)
        vkFreeMemory(g_device, context.sharedMotionMemory, nullptr);
    if (context.sharedReconstructedDepth)
        vkDestroyImage(g_device, context.sharedReconstructedDepth, nullptr);
    if (context.sharedReconstructedDepthMemory)
        vkFreeMemory(g_device, context.sharedReconstructedDepthMemory, nullptr);
    free(context.scratch);
    memset(&context, 0, sizeof(context));
}

FSR3_EXPORT int fsr3_create(const Fsr3CreateInfo* info)
{
    if (!info || !info->device || !info->physicalDevice)
        return -1;
    if (g_device && g_device != info->device)
    {
        fprintf(stderr, "FSR3: create called with a different VkDevice\n");
        return -2;
    }
    g_device = info->device;
    g_physicalDevice = info->physicalDevice;

    int slot = -1;
    for (int i = 0; i < FSR3_MAX_CONTEXTS; i++)
    {
        if (!g_contexts[i].used)
        {
            slot = i;
            break;
        }
    }
    if (slot < 0)
    {
        fprintf(stderr, "FSR3: out of context slots\n");
        return -3;
    }

    Fsr3Context& context = g_contexts[slot];
    memset(&context, 0, sizeof(context));
    context.used = true;
    context.renderWidth = info->renderWidth;
    context.renderHeight = info->renderHeight;
    context.upscaleWidth = info->upscaleWidth;
    context.upscaleHeight = info->upscaleHeight;

    fprintf(stderr, "FSR3: creating context handle=%d %u x %u -> %u x %u\n", slot + 1,
        info->renderWidth, info->renderHeight, info->upscaleWidth, info->upscaleHeight);
    VkDeviceContext deviceContext{};
    deviceContext.vkDevice = info->device;
    deviceContext.vkPhysicalDevice = info->physicalDevice;
    deviceContext.vkDeviceProcAddr = info->getDeviceProcAddr;
    if (!deviceContext.vkDeviceProcAddr)
    {
        deviceContext.vkDeviceProcAddr = (PFN_vkGetDeviceProcAddr)dlsym(RTLD_DEFAULT, "vkGetDeviceProcAddr");
        if (!deviceContext.vkDeviceProcAddr)
        {
            void* vkLoader = dlopen("libvulkan.so.1", RTLD_NOW | RTLD_GLOBAL);
            if (vkLoader)
                deviceContext.vkDeviceProcAddr = (PFN_vkGetDeviceProcAddr)dlsym(vkLoader, "vkGetDeviceProcAddr");
            fprintf(stderr, "FSR3: resolved vkGetDeviceProcAddr=%p loader=%p\n",
                (void*)deviceContext.vkDeviceProcAddr, vkLoader);
        }
    }
    FfxDevice ffxDevice = ffxGetDeviceVK(&deviceContext);

    size_t scratchSize = ffxGetScratchMemorySizeVK(info->physicalDevice, 1);
    // The Linux ABI pads a few of the backend's arrays differently from the Windows size calculation; keep a safety
    // margin so the effect-context array is never at the very end of the allocation.
    context.scratch = (uint8_t*)calloc(1, scratchSize + (4u << 20));
    if (!context.scratch)
    {
        DestroyContext(context);
        return -4;
    }
    if (ffxGetInterfaceVK(&context.interface, ffxDevice, context.scratch, scratchSize, 1) != FFX_OK)
    {
        DestroyContext(context);
        return -5;
    }

    FfxFsr3UpscalerContextDescription description{};
    // The renderer uses a reverse-Z, infinite-far projection (CreatePerspectiveFovRhInfiniteComplementary)
    // and dispatches at dynamic render sizes (upscaling preset changes reuse this context).
    description.flags = FFX_FSR3UPSCALER_ENABLE_HIGH_DYNAMIC_RANGE |
                        FFX_FSR3UPSCALER_ENABLE_DEPTH_INVERTED |
                        FFX_FSR3UPSCALER_ENABLE_DEPTH_INFINITE |
                        FFX_FSR3UPSCALER_ENABLE_DYNAMIC_RESOLUTION;
    description.maxRenderSize = {info->renderWidth, info->renderHeight};
    description.maxUpscaleSize = {info->upscaleWidth, info->upscaleHeight};
    if (getenv("VULKAN_FSR_DEBUG_CHECK"))
    {
        description.flags |= FFX_FSR3UPSCALER_ENABLE_DEBUG_CHECKING;
        description.fpMessage = Fsr3Message;
    }
    description.backendInterface = context.interface;
    context.effect = (FfxFsr3UpscalerContext*)calloc(1, sizeof(FfxFsr3UpscalerContext));
    if (!context.effect)
    {
        DestroyContext(context);
        return -6;
    }
    FfxErrorCode result = ffxFsr3UpscalerContextCreate(context.effect, &description);
    if (result != FFX_OK)
    {
        fprintf(stderr, "FSR3: context create failed (%d)\n", (int)result);
        DestroyContext(context);
        return -7;
    }

    // Shared resources normally come from ffxFsr3UpscalerGetSharedResourceDescriptions; the shim owns them.
    FfxFsr3UpscalerSharedResourceDescriptions shared{};
    if (ffxFsr3UpscalerGetSharedResourceDescriptions(context.effect, &shared) != FFX_OK)
    {
        DestroyContext(context);
        return -8;
    }
    // TRANSFER_DST: FSR clears the reconstructed previous depth every frame with vkCmdClearColorImage.
    VkImageUsageFlags sharedUsage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_STORAGE_BIT |
                                    VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT |
                                    VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
    if (!CreateImage(info->renderWidth, info->renderHeight, VK_FORMAT_R32_SFLOAT, sharedUsage,
            &context.sharedDepth, &context.sharedDepthMemory) ||
        !CreateImage(info->renderWidth, info->renderHeight, VK_FORMAT_R16G16_SFLOAT, sharedUsage,
            &context.sharedMotion, &context.sharedMotionMemory) ||
        !CreateImage(info->renderWidth, info->renderHeight, VK_FORMAT_R32_UINT, sharedUsage,
            &context.sharedReconstructedDepth, &context.sharedReconstructedDepthMemory))
    {
        fprintf(stderr, "FSR3: shared resource creation failed\n");
        DestroyContext(context);
        return -9;
    }
    fprintf(stderr, "FSR3: context ready handle=%d\n", slot + 1);
    return slot + 1;
}

FSR3_EXPORT void fsr3_destroy(int handle)
{
    if (handle <= 0 || handle > FSR3_MAX_CONTEXTS)
        return;
    Fsr3Context& context = g_contexts[handle - 1];
    if (!context.used)
        return;
    fprintf(stderr, "FSR3: destroy handle=%d\n", handle);
    DestroyContext(context);
    g_contexts[handle - 1].used = false;
}

FSR3_EXPORT int fsr3_dispatch(int handle, const Fsr3DispatchInfo* info)
{
    if (handle <= 0 || handle > FSR3_MAX_CONTEXTS || !info)
        return -1;
    Fsr3Context& context = g_contexts[handle - 1];
    if (!context.used || !context.effect)
        return -2;

    const uint32_t renderWidth = info->renderWidth ? info->renderWidth : context.renderWidth;
    const uint32_t renderHeight = info->renderHeight ? info->renderHeight : context.renderHeight;
    const uint32_t upscaleWidth = info->upscaleWidth ? info->upscaleWidth : context.upscaleWidth;
    const uint32_t upscaleHeight = info->upscaleHeight ? info->upscaleHeight : context.upscaleHeight;
    if (renderWidth > context.renderWidth || renderHeight > context.renderHeight ||
        upscaleWidth > context.upscaleWidth || upscaleHeight > context.upscaleHeight)
    {
        fprintf(stderr, "FSR3: dispatch size %u x %u -> %u x %u exceeds context max %u x %u -> %u x %u\n",
            renderWidth, renderHeight, upscaleWidth, upscaleHeight,
            context.renderWidth, context.renderHeight, context.upscaleWidth, context.upscaleHeight);
        return -3;
    }

    FfxFsr3UpscalerDispatchDescription dispatch{};
    dispatch.commandList = ffxGetCommandListVK(info->commandBuffer);

    dispatch.color = Resource(info->color, L"r_input_color_jittered", FFX_RESOURCE_STATE_COMPUTE_READ);
    dispatch.depth = Resource(info->depth, L"r_input_depth", FFX_RESOURCE_STATE_COMPUTE_READ);
    dispatch.motionVectors = Resource(info->motionVectors, L"r_input_motion_vectors", FFX_RESOURCE_STATE_COMPUTE_READ);
    dispatch.exposure = Resource(info->exposure, L"r_input_exposure", FFX_RESOURCE_STATE_COMPUTE_READ);
    dispatch.reactive = Resource(info->reactive, L"r_reactive_mask", FFX_RESOURCE_STATE_COMPUTE_READ);
    if (info->transparencyAndComposition.image != VK_NULL_HANDLE)
        dispatch.transparencyAndComposition = Resource(info->transparencyAndComposition,
            L"r_transparency_and_composition_mask", FFX_RESOURCE_STATE_COMPUTE_READ);
    dispatch.output = Resource(info->output, L"rw_upscaled_output", FFX_RESOURCE_STATE_UNORDERED_ACCESS,
        FFX_RESOURCE_FLAGS_UNDEFINED);

    Fsr3ImageInfo sharedDepth{context.sharedDepth, context.renderWidth, context.renderHeight,
        VK_FORMAT_R32_SFLOAT, FFX_RESOURCE_USAGE_UAV};
    Fsr3ImageInfo sharedMotion{context.sharedMotion, context.renderWidth, context.renderHeight,
        VK_FORMAT_R16G16_SFLOAT, FFX_RESOURCE_USAGE_UAV};
    Fsr3ImageInfo sharedReconstructed{context.sharedReconstructedDepth, context.renderWidth, context.renderHeight,
        VK_FORMAT_R32_UINT, FFX_RESOURCE_USAGE_UAV};
    dispatch.dilatedDepth = Resource(sharedDepth, L"rw_dilated_depth",
        FFX_RESOURCE_STATE_UNORDERED_ACCESS, FFX_RESOURCE_FLAGS_UNDEFINED);
    dispatch.dilatedMotionVectors = Resource(sharedMotion, L"rw_dilated_motion_vectors",
        FFX_RESOURCE_STATE_UNORDERED_ACCESS, FFX_RESOURCE_FLAGS_UNDEFINED);
    dispatch.reconstructedPrevNearestDepth = Resource(sharedReconstructed,
        L"rw_reconstructed_previous_nearest_depth", FFX_RESOURCE_STATE_UNORDERED_ACCESS,
        FFX_RESOURCE_FLAGS_UNDEFINED);

    dispatch.jitterOffset = {info->jitterX, info->jitterY};
    dispatch.motionVectorScale = {info->motionScaleX, info->motionScaleY};
    dispatch.renderSize = {renderWidth, renderHeight};
    dispatch.upscaleSize = {upscaleWidth, upscaleHeight};
    dispatch.enableSharpening = info->sharpness > 0.0f;
    dispatch.sharpness = info->sharpness;
    dispatch.frameTimeDelta = info->frameTimeMilliseconds;
    dispatch.preExposure = info->preExposure > 0.0f ? info->preExposure : 1.0f;
    dispatch.reset = info->reset != 0;
    dispatch.cameraNear = info->cameraNear;
    dispatch.cameraFar = info->cameraFar;
    dispatch.cameraFovAngleVertical = info->cameraFovVertical;
    dispatch.viewSpaceToMetersFactor = info->viewSpaceToMeters ? 1.0f : 1.0f;
    dispatch.flags = info->debugView ? FFX_FSR3UPSCALER_DISPATCH_DRAW_DEBUG_VIEW : 0;

    FfxErrorCode result = ffxFsr3UpscalerContextDispatch(context.effect, &dispatch);
    if (result != FFX_OK)
    {
        fprintf(stderr, "FSR3: dispatch failed (%d)\n", (int)result);
        return -4;
    }
    return 0;
}

// FSR 3.1 tuning constants (FfxFsr3UpscalerConfigureKey): 0 velocity factor, 1 reactiveness scale, 2 shading change
// scale, 3 accumulation added per frame, 4 minimum disocclusion accumulation. They persist in the context.
FSR3_EXPORT int fsr3_set_constant(int handle, int32_t key, float value)
{
    if (handle <= 0 || handle > FSR3_MAX_CONTEXTS)
        return -1;
    Fsr3Context& context = g_contexts[handle - 1];
    if (!context.used || !context.effect)
        return -2;
    FfxErrorCode result = ffxFsr3UpscalerSetConstant(context.effect, (FfxFsr3UpscalerConfigureKey)key, &value);
    return result == FFX_OK ? 0 : -3;
}

// Query helpers.
FSR3_EXPORT int32_t fsr3_get_jitter_phase_count(int32_t renderWidth, int32_t displayWidth)
{
    return ffxFsr3UpscalerGetJitterPhaseCount(renderWidth, displayWidth);
}

FSR3_EXPORT int fsr3_get_jitter_offset(float* x, float* y, int32_t index, int32_t phaseCount)
{
    return (int)ffxFsr3UpscalerGetJitterOffset(x, y, index, phaseCount);
}

// Frame generation is not part of this integration; the Vulkan backend references the swapchain entry point.
extern "C" FfxErrorCode ffxSetFrameGenerationConfigToSwapchainVK(FfxFrameGenerationConfig const*)
{
    return FFX_ERROR_BACKEND_API_ERROR;
}
