using ClientPlugin.Render.Vulkan;
using VRageMath;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// B2: backend contract for the temporal anti-aliasing/upscaling stage. The input is always the linear HDR scene
// resolve at inputExtent; the output is a linear HDR image at outputExtent (equal extents = native TAA, smaller
// input = upscaling). Own TAAU and the native AMD FSR provider implement the same contract.
internal interface IUpscaler : System.IDisposable
{
    string Name { get; }

    // True when the backend owns the jitter sequence (AMD FSR); false = the renderer's Halton sequence.
    bool ProvidesJitter { get; }

    // Drops the history (camera cuts, teleports, first frame).
    void Reset();

    int JitterPhaseCount(uint renderWidth, uint displayWidth);

    // Jitter in render pixels, +Y down (the FSR convention); unused when ProvidesJitter is false.
    Vector2 GetJitterOffset(int index, int phaseCount);

    // Records the resolve and returns the bindless slot of the anti-aliased HDR frame.
    uint Record(VkCommandBuffer commands, uint currentSlot, GpuImage currentImage, VkExtent2D inputExtent,
        SceneTargets targets, VkExtent2D outputExtent, ulong frameConstants, uint reactiveSlot,
        GpuImage reactiveImage, uint exposureSlot, GpuImage exposureImage, uint motionSlot, GpuImage motionImage);
}

