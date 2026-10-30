using System;
﻿using System.Reflection;
using ClientPlugin.Settings;
using ClientPlugin.Settings.Layouts;
using HarmonyLib;
using Sandbox;
using Sandbox.Game;
using Sandbox.Game.Gui;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using Sandbox.Graphics.GUI;
using VRage.Input;
using VRageMath;
using VRage.Plugins;

// Define assembly version when compiled by Pulsar
#if !LOCAL_BUILD
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
#endif
    
namespace ClientPlugin;

// ReSharper disable once UnusedType.Global
public class Plugin : IPlugin
{
    public const string Name = "Vulkan";
    public static Plugin Instance { get; private set; }
    private SettingsGenerator settingsGenerator;
    private bool testSpawnMenuOpened;
    private bool testAdminMenuOpened;
    private bool testComboOpened;
    private bool testWeatherStarted;
    private bool testTeleportDone;
    private int fpsLogCounter;
    private int testTeleportWait;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public void Init(object gameInstance)
    {
        Instance = this;
        Instance.settingsGenerator = new SettingsGenerator();

        // The renderer patches are applied by the Preloader, before the game starts
        var harmony = new Harmony(Name);
        harmony.PatchAllUncategorized(Assembly.GetExecutingAssembly());
    }

    public void Dispose()
    {
        // TODO: Save state and close resources here, called when the game exits (not guaranteed!)
        // IMPORTANT: Do NOT call harmony.UnpatchAll() here! It may break other plugins.

        Instance = null;
    }

    public void Update()
    {
        if (MySandboxGame.IsDedicated || !MySandboxGame.IsGameReady || MySession.Static == null)
            return;

        // Test aid (env-gated): VULKAN_LOG_FPS=1 logs the game's own FPS counter every 5 s; works with the
        // stock DirectX 11 renderer too, so both renderers can be compared in the same world.
        if (System.Environment.GetEnvironmentVariable("VULKAN_LOG_FPS") == "1" && ++fpsLogCounter % 300 == 0)
        {
            ClientPlugin.Render.RenderLog.Info(
                $"FPS {Sandbox.Engine.Utils.MyFpsManager.GetFps()} frame avg {Sandbox.Engine.Utils.MyFpsManager.FrameTimeAvg:F1} ms " +
                $"max {Sandbox.Engine.Utils.MyFpsManager.FrameTimeMax:F1} ms renderer {Config.Current.Renderer}");
        }

        // Weather at the camera for the render thread (shader weather vs stock particles).
        ClientPlugin.Render.Scene.WeatherSnapshot.Update();

        // Automated test placement (env-gated): VULKAN_TEST_TELEPORT=<grid display name> moves the local
        // character on top of that grid (stock admin teleport), so weather tests run at a saved spot.
        if (!testTeleportDone &&
            System.Environment.GetEnvironmentVariable("VULKAN_TEST_TELEPORT") is { Length: > 0 } gridName &&
            MySession.Static.LocalCharacter != null)
        {
            testTeleportDone = true;
            var grid = System.Linq.Enumerable.FirstOrDefault(
                System.Linq.Enumerable.OfType<Sandbox.Game.Entities.MyCubeGrid>(Sandbox.Game.Entities.MyEntities.GetEntities()),
                g => g.DisplayName == gridName);
            if (grid == null)
            {
                ClientPlugin.Render.RenderLog.Warning($"Test teleport: grid '{gridName}' not found");
            }
            else
            {
                var box = grid.PositionComp.WorldAABB;
                var gravity = Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(box.Center);
                var up = gravity.LengthSquared() > 1e-6f ? -Vector3D.Normalize(gravity) : Vector3D.Up;
                var half = box.HalfExtents;
                var top = Math.Abs(up.X) * half.X + Math.Abs(up.Y) * half.Y + Math.Abs(up.Z) * half.Z;
                var target = box.Center + up * (top + 1.0);
                Sandbox.Engine.Multiplayer.MyMultiplayer.TeleportControlledEntity(target);
                testTeleportWait = 60;
                ClientPlugin.Render.RenderLog.Info($"Test teleport: '{gridName}' at {box.Center}, character to {target}");
            }
        }
        if (testTeleportWait > 0)
        {
            testTeleportWait--;
            return;
        }

        // Automated weather verification (temporary, env-gated).
        if (!testWeatherStarted &&
            System.Environment.GetEnvironmentVariable("VULKAN_TEST_WEATHER") is { Length: > 0 } weather &&
            MySector.MainCamera != null)
        {
            var component = MySession.Static.GetComponent<MySectorWeatherComponent>();
            if (component != null)
            {
                testWeatherStarted = true;
                // "Clear" removes the weather at the camera (stock RemoveWeather) for clear-sky comparisons.
                var result = weather == "Clear"
                    ? component.RemoveWeather(MySector.MainCamera.Position)
                    : component.SetWeather(weather, 5000f, MySector.MainCamera.Position, false, Vector3.Zero);
                ClientPlugin.Render.RenderLog.Info($"Weather test: {weather} at {MySector.MainCamera.Position}, result {result}");
            }
            else
            {
                ClientPlugin.Render.RenderLog.Warning("Weather test: MySectorWeatherComponent not found");
            }
        }

        // Automated verification of the admin screen's combo popup (temporary, env-gated).
        if (System.Environment.GetEnvironmentVariable("VULKAN_TEST_ADMIN_MENU") == "1")
        {
            if (!testAdminMenuOpened)
            {
                testAdminMenuOpened = true;
                MyGuiSandbox.AddScreen(new MyGuiScreenAdminMenu());
            }
            else if (!testComboOpened && MyScreenManager.GetScreenWithFocus() is MyGuiScreenAdminMenu screen)
            {
                var field = typeof(MyGuiScreenAdminMenu).GetField("m_modeCombo",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (field?.GetValue(screen) is MyGuiControlCombobox combo)
                {
                    combo.IsOpen = true;
                    testComboOpened = true;
                }
            }
        }

        if (!(MyScreenManager.GetScreenWithFocus() is MyGuiScreenGamePlay))
            return;

        var input = MyInput.Static;
        if (input == null)
            return;

        if (!testSpawnMenuOpened &&
            Environment.GetEnvironmentVariable("VULKAN_TEST_SPAWN_MENU") == "1")
        {
            testSpawnMenuOpened = true;
            var screenType = MyPerGameSettings.GUI.VoxelMapEditingScreen;
            if (screenType != null)
                MyGuiSandbox.AddScreen(MyGuiSandbox.CreateScreen(screenType));
            return;
        }

        // Offline testing helpers: open the stock screens directly. The offline-owner patch above
        // makes their admin/creative checks pass without a Steam connection.
        if (Config.Current.SpawnMenuKey.HasPressed(input))
        {
            var screenType = MyPerGameSettings.GUI.VoxelMapEditingScreen;
            if (screenType != null)
                MyGuiSandbox.AddScreen(MyGuiSandbox.CreateScreen(screenType));
            return;
        }

        if (Config.Current.AdminMenuKey.HasPressed(input))
            MyGuiSandbox.AddScreen(new MyGuiScreenAdminMenu());
    }

    // ReSharper disable once UnusedMember.Global
    public void OpenConfigDialog()
    {
        Instance.settingsGenerator.SetLayout<Simple>();
        MyGuiSandbox.AddScreen(Instance.settingsGenerator.Dialog);
    }

    //TODO: Uncomment and use this method to load asset files
    /*public void LoadAssets(string folder)
    {

    }*/
}