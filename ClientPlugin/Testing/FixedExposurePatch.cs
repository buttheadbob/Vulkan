using System;
using System.Globalization;
using HarmonyLib;
using VRageRender;

namespace ClientPlugin.Testing;

// Test hook (renderer independent): VULKAN_TEST_FIXED_EXPOSURE=<luminance> turns the world's eye adaptation off and uses
// that constant average luminance (stock ConstantExposure path) in whichever renderer runs, so stock-vs-Vulkan captures
// compare HDR radiance and tonemapping without the adaptation feeding back on the scene content. Applied to every
// postprocess settings message the game sends.
[HarmonyPatch(typeof(MyRenderProxy), nameof(MyRenderProxy.SwitchPostprocessSettings))]
internal static class FixedExposurePatch
{
    private static readonly float? Luminance =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_TEST_FIXED_EXPOSURE"), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var value) && value > 0f ? value : null;

    private static void Prefix(ref MyPostprocessSettings settings)
    {
        if (Luminance is not { } luminance)
            return;
        settings.EnableEyeAdaptation = false;
        settings.Data.ConstantLuminance = luminance;
    }
}
