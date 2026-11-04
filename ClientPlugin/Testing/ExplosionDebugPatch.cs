using System;
using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.Weapons;

namespace ClientPlugin.Testing;

// VULKAN_DEBUG_EXPLOSIONS=1: logs the game-side missile explosion chain (MyMissile.ExecuteExplosion ->
// MyExplosion.StartInternal -> GenerateExplosionParticles) so a missing explosion effect can be split into "the game
// never exploded" vs "the renderer dropped the effect". Rate-limited to the first 20 of each.
internal static class ExplosionDebug
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("VULKAN_DEBUG_EXPLOSIONS") == "1";
    public static int Executes, Starts, Particles;

    public static void Log(ref int counter, string text)
    {
        if (++counter <= 20)
            ClientPlugin.Render.RenderLog.Info($"Explosion debug #{counter}: {text}");
    }
}

[HarmonyPatch(typeof(MyMissile), "ExecuteExplosion")]
internal static class MissileExecuteExplosionPatch
{
    private static void Prefix(MyMissile __instance)
    {
        if (ExplosionDebug.Enabled)
            ExplosionDebug.Log(ref ExplosionDebug.Executes,
                $"MyMissile.ExecuteExplosion at {__instance.PositionComp.GetPosition()}");
    }
}

[HarmonyPatch]
internal static class ExplosionStartPatch
{
    private static System.Reflection.MethodBase TargetMethod() =>
        AccessTools.Method(AccessTools.TypeByName("Sandbox.Game.MyExplosion"), "StartInternal");

    private static void Prefix(object __instance)
    {
        if (!ExplosionDebug.Enabled)
            return;
        var info = Traverse.Create(__instance).Field("m_explosionInfo").GetValue<MyExplosionInfo>();
        ExplosionDebug.Log(ref ExplosionDebug.Starts,
            $"MyExplosion.StartInternal type={info.ExplosionType} effect={info.CustomEffect} " +
            $"createParticle={info.CreateParticleEffect} flags={info.ExplosionFlags}");
    }
}

[HarmonyPatch]
internal static class ExplosionParticlesPatch
{
    private static System.Reflection.MethodBase TargetMethod() =>
        AccessTools.Method(AccessTools.TypeByName("Sandbox.Game.MyExplosion"), "GenerateExplosionParticles");

    private static void Postfix(string newParticlesName, object __instance)
    {
        if (!ExplosionDebug.Enabled)
            return;
        var effect = Traverse.Create(__instance).Field("m_explosionEffect").GetValue<object>();
        ExplosionDebug.Log(ref ExplosionDebug.Particles,
            $"GenerateExplosionParticles '{newParticlesName}' created={effect != null}");
    }
}

// VULKAN_TEST_FIREWORKS: the test world's global safe-zone settings disallow Damage, which makes the game drop every
// explosion in MyExplosions.AddExplosion (no effect, sound or light - same in vanilla). For the test only, every damaging
// flag is stripped (also when damage is allowed) and a disallowed explosion is queued anyway, so the end-of-life effect
// renders and the save is never changed.
[HarmonyPatch(typeof(MyExplosions), nameof(MyExplosions.AddExplosion))]
internal static class TestFireworksExplosionPatch
{
    private static readonly bool Active =
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VULKAN_TEST_FIREWORKS"));

    private static bool Prefix(ref MyExplosionInfo explosionInfo, ref bool __result)
    {
        if (!Active)
            return true;
        // Always harmless during the test (also when the world allows damage), so the save never changes.
        explosionInfo.ExplosionFlags &= ~(MyExplosionFlags.AFFECT_VOXELS | MyExplosionFlags.APPLY_FORCE_AND_DAMAGE |
                                          MyExplosionFlags.APPLY_DEFORMATION | MyExplosionFlags.CREATE_DECALS |
                                          MyExplosionFlags.CREATE_DEBRIS | MyExplosionFlags.CREATE_SHRAPNELS);
        explosionInfo.Damage = 0f;
        if (Sandbox.Game.Entities.MySessionComponentSafeZones.CanPerformAction(
                VRage.Game.ObjectBuilders.Components.MySafeZoneAction.Damage))
            return true;
        var write = Traverse.Create(typeof(MyExplosions)).Field("m_explosionsWrite").GetValue<System.Collections.Generic.List<MyExplosionInfo>>();
        write?.Add(explosionInfo);
        __result = write != null;
        return false;
    }
}
