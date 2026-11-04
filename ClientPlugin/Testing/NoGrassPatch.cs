using System;
using HarmonyLib;
using VRageRender;

namespace ClientPlugin.Testing;

// Test hook (renderer independent): VULKAN_TEST_NO_GRASS=1 sets the grass draw distance to 0 in every render settings
// message the game sends, so stock and Vulkan can be compared on the terrain alone (blade shading vs terrain shading).
[HarmonyPatch(typeof(MyRenderProxy), nameof(MyRenderProxy.SwitchRenderSettings), new[] { typeof(MyRenderSettings) })]
internal static class NoGrassPatch
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("VULKAN_TEST_NO_GRASS") == "1";

    private static void Prefix(ref MyRenderSettings settings)
    {
        if (Enabled)
            settings.User.GrassDrawDistance = 0f;
    }
}
