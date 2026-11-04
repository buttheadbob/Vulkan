using System;
using HarmonyLib;
using VRageRender;

namespace ClientPlugin.Testing;

// Test hooks (renderer independent): VULKAN_TEST_NO_TRANSPARENT=1 clears the transparent-materials override; VULKAN_TEST_NO_SSAO=1 clears the game's SSAO/HBAO debug override in the messages sent to
// the renderer (stock HBAO+ off), to measure how much of a stock look comes from ambient occlusion.
[HarmonyPatch(typeof(MyRenderProxy), nameof(MyRenderProxy.UpdateDebugOverrides))]
internal static class DebugOverridesPatch
{
    private static readonly bool NoSsao = Environment.GetEnvironmentVariable("VULKAN_TEST_NO_SSAO") == "1";
    private static readonly bool NoTransparent = Environment.GetEnvironmentVariable("VULKAN_TEST_NO_TRANSPARENT") == "1";

    private static void Prefix()
    {
        if (NoSsao)
            MyRenderProxy.DebugOverrides.SSAO = false;
        if (NoTransparent)
            MyRenderProxy.DebugOverrides.Transparent = false; // stock draws no transparent materials (glass) - isolating glass
    }
}
