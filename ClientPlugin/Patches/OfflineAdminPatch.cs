using HarmonyLib;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.ModAPI;

namespace ClientPlugin.Patches;

// In offline single-player the game normally grants Owner to any non-zero Steam ID. A machine
// running without Steam has a zero/offline ID, so IsUserAdmin/CreativeToolsEnabled return false
// and the admin menu and creative tools are unavailable. Grant Owner for every offline session;
// online sessions are untouched.
[HarmonyPatch(typeof(MySession), nameof(MySession.GetUserPromoteLevel))]
internal static class OfflineAdminPatch
{
    private static bool Prefix(MySession __instance, ref MyPromoteLevel __result)
    {
        if (__instance.OnlineMode == MyOnlineModeEnum.OFFLINE)
        {
            __result = MyPromoteLevel.Owner;
            return false;
        }

        return true;
    }
}
