using ClientPlugin.Render;
using Vortice.Vulkan;

namespace ClientPlugin.Settings;

// "Auto configure" on the settings screen: picks quality settings from the GPU the renderer is running on (type and
// VRAM from the Vulkan device). Only quality options change; lighting tuning, renderer choice, frame limit and key
// bindings are left alone. Restart-required options take effect on the next start.
internal static class AutoConfigure
{
    public enum Tier { Low, Medium, High, Ultra }

    public static Tier Detect(out string reason)
    {
        var device = RendererStatus.Device;
        if (device == null)
        {
            reason = "No Vulkan device detected (DirectX 11 active); using Medium.";
            return Tier.Medium;
        }

        var vramGb = device.DeviceLocalMemory / (1024.0 * 1024 * 1024);
        if (device.Type != VkPhysicalDeviceType.DiscreteGpu)
        {
            reason = $"{device.Name}: integrated/shared-memory GPU.";
            return Tier.Low;
        }

        Tier tier = vramGb < 5.5 ? Tier.Low : vramGb < 9.5 ? Tier.Medium : vramGb < 14 ? Tier.High : Tier.Ultra;
        reason = $"{device.Name}: discrete GPU, {vramGb:F0} GB VRAM.";
        return tier;
    }

    public static void Apply(Tier tier)
    {
        var c = Config.Current;
        // Anti-aliasing: TAA everywhere (cheaper than MSAA and handles foliage); FXAA off on top of it.
        c.Taa = true;
        c.MsaaLevel = 0;
        c.Fxaa = false;
        c.RenderScale = 1f;
        // Temporal upscaling only where the GPU is the limit; discrete GPUs render at native resolution.
        c.Upscaling = tier == Tier.Low ? 1 : 0;
        c.Sharpening = tier == Tier.Low ? 0.4f : 0f;
        switch (tier)
        {
            case Tier.Low:
                c.Shadows = false;
                c.ShadowDistance = 150f;
                c.EffectsDistance = 200f;
                c.EnhancedFoliage = false;
                c.ModelDetail = 0.75f;
                c.ScreenSpaceReflections = false;
                c.ReflectionProbeQuality = 0;
                break;
            case Tier.Medium:
                c.Shadows = true;
                c.ShadowDistance = 250f;
                c.EffectsDistance = 300f;
                c.EnhancedFoliage = true;
                c.ModelDetail = 1f;
                c.ScreenSpaceReflections = false;
                c.ReflectionProbeQuality = 0;
                break;
            case Tier.High:
                c.Shadows = true;
                c.ShadowDistance = 400f;
                c.EffectsDistance = 500f;
                c.EnhancedFoliage = true;
                c.ModelDetail = 1.5f;
                c.ScreenSpaceReflections = false;
                c.ReflectionProbeQuality = 1;
                break;
            case Tier.Ultra:
                c.Shadows = true;
                c.ShadowDistance = 600f;
                c.EffectsDistance = 700f;
                c.EnhancedFoliage = true;
                c.ModelDetail = 2f;
                c.ScreenSpaceReflections = true;
                c.ReflectionQuality = 1;
                c.ReflectionProbeQuality = 2;
                break;
        }
    }
}
