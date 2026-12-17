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
    private bool testPoseDone;
    private bool testPoseLoggedPlanets;
    private DateTime testPoseLogTime;
    private bool testLightDone;
    private bool testMoveDone;
    private bool testSavingOff;
    private DateTime testMoveStart;
    private DateTime testPanLast;
    private DateTime testPanStart;
    private bool testPanLogged;
    private Vector3D testPanEye;
    private Vector3D testPanUp;
    private Vector3D testPanForward;
    private double testPanSweep;
    private double testPanPeriod;
    private bool testBuildDone;
    private int testHighlightFrames;
    private int testDecalFrames;
    // Test helper: the hit triangle belongs to a GLASS mesh section of the block's model (cube part or fat block).
    private static bool IsGlassTriangle(Sandbox.Game.Entities.MyCubeGrid.MyCubeGridHitInfo hit)
    {
        if (hit.Triangle.UserObject is not Sandbox.Game.Entities.MyCube cube)
            return false;
        VRage.Game.Models.MyModel model = hit.CubePartIndex >= 0 && cube.Parts != null && hit.CubePartIndex < cube.Parts.Length
            ? cube.Parts[hit.CubePartIndex].Model
            : cube.CubeBlock?.FatBlock?.Model;
        var meshes = model?.GetMeshList();
        if (meshes == null)
            return false;
        var triangle = hit.Triangle.Triangle.TriangleIndex;
        foreach (var mesh in meshes)
            if (triangle >= mesh.TriStart && triangle < mesh.TriStart + mesh.TriCount)
                return mesh.Material?.DrawTechnique == VRageRender.Import.MyMeshDrawTechnique.GLASS;
        return false;
    }

    private int testParticleFrames;
    private int testFireworkFrames;
    private int testGlassDecalFrames;
    private Sandbox.Game.Entities.Cube.MySlimBlock testGlassBlock;
    private Sandbox.Game.Entities.MyCubeGrid testGlassGrid;
    private Vector3D testGlassAxis;
    private Vector3D testGlassReturn;
    private int testFireworkShots;
    private int testOreFrames;
    private int testDaytimeFrames;
    private TimeSpan testDaytimeShift;
    private int testBuildRestoreTicks;
    private (bool RotationHints, int HudState) testBuildRestore;
    private static readonly System.Reflection.FieldInfo HudStateField = typeof(Sandbox.Game.Gui.MyHud).GetField("m_hudState",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
    private bool testThirdPersonDone;
    private int testSettingsFrames;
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

        // Test aid (env-gated): VULKAN_TEST_SETTINGS=<tab name> opens the settings screen on that tab ~10 s after
        // loading (screenshots of the settings UI).
        if (testSettingsFrames >= 0 && System.Environment.GetEnvironmentVariable("VULKAN_TEST_SETTINGS") is { Length: > 0 } settingsTab &&
            MySession.Static.LocalCharacter != null && ++testSettingsFrames == 600)
        {
            testSettingsFrames = -1;
            var screen = new SettingsScreen(settingsGenerator);
            MyGuiSandbox.AddScreen(screen);
            screen.ShowTab(settingsTab);
        }

        // Test aid (env-gated): VULKAN_TEST_THIRD_PERSON=1 switches the local character to third person once after
        // loading (character visibility checks).
        if (!testThirdPersonDone && System.Environment.GetEnvironmentVariable("VULKAN_TEST_THIRD_PERSON") == "1" &&
            MySession.Static.LocalCharacter != null)
        {
            testThirdPersonDone = true;
            MySession.Static.LocalCharacter.IsInFirstPersonView = false;
            ClientPlugin.Render.RenderLog.Info("Test: local character switched to third person");
        }

        // VULKAN_TEST_TRIANGLE=1: every frame, an "Arrow" quad made of two triangle billboards 4 m ahead (left)
        // next to the same material as a normal oriented billboard (right); both arrows must look identical.
        if (System.Environment.GetEnvironmentVariable("VULKAN_TEST_TRIANGLE") == "1" &&
            Sandbox.Game.World.MySector.MainCamera is { } triangleCamera)
        {
            var material = VRage.Utils.MyStringId.GetOrCompute("Arrow");
            var view = triangleCamera.WorldMatrix;
            var center = view.Translation + view.Forward * 4.0 + view.Left * 1.2;
            var right = (Vector3D)view.Right * 0.8;
            var up = (Vector3D)view.Up * 0.8;
            var tl = center - right + up;
            var tr = center + right + up;
            var br = center + right - up;
            var bl = center - right - up;
            var n = (Vector3)view.Backward;
#pragma warning disable CS0618 // "Only for modders": exactly the mod-API path under test
            VRage.Game.MyTransparentGeometry.AddTriangleBillboard(tl, tr, br, n, n, n,
                new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), material, uint.MaxValue, center);
            VRage.Game.MyTransparentGeometry.AddTriangleBillboard(tl, br, bl, n, n, n,
                new Vector2(0, 0), new Vector2(1, 1), new Vector2(0, 1), material, uint.MaxValue, center);
#pragma warning restore CS0618
            VRage.Game.MyTransparentGeometry.AddBillboardOriented(material, Vector4.One,
                view.Translation + view.Forward * 4.0 + view.Right * 1.2, view.Left, view.Up, 0.8f);
        }

        // VULKAN_TEST_BUILD=1: activate the block builder with a large armor block once (placement preview and the
        // rotation-hint cube, which uses a custom billboard view projection).
        if (!testBuildDone && System.Environment.GetEnvironmentVariable("VULKAN_TEST_BUILD") == "1" &&
            MySession.Static.LocalCharacter != null && Sandbox.Game.Entities.MyCubeBuilder.Static != null)
        {
            testBuildDone = true;
            // The hint cube is drawn only with the game's Rotation hints option on and the HUD in hint mode (1).
            // Set in memory without touching the config (field, not the HudState setter) and restored ~40 s later.
            testBuildRestore = (MySandboxGame.Config.RotationHints, Sandbox.Game.Gui.MyHud.HudState);
            MySandboxGame.Config.RotationHints = true;
            HudStateField?.SetValue(null, 1);
            testBuildRestoreTicks = 2400;
            Sandbox.Game.Entities.MyCubeBuilder.Static.Activate(new VRage.Game.MyDefinitionId(
                typeof(VRage.Game.MyObjectBuilder_CubeBlock), "LargeBlockArmorBlock"));
            ClientPlugin.Render.RenderLog.Info("Test build: block builder activated");
        }

        if (testBuildRestoreTicks > 0 && --testBuildRestoreTicks == 0)
        {
            MySandboxGame.Config.RotationHints = testBuildRestore.RotationHints;
            HudStateField?.SetValue(null, testBuildRestore.HudState);
            ClientPlugin.Render.RenderLog.Info("Test build: rotation hints / HUD state restored");
        }

        // VULKAN_TEST_HIGHLIGHT=1: ~10 s after loading, highlight the terminal block nearest to the view centre (within
        // 60 m) through the game's own MyHighlightSystem (the stock contour colour/thickness of interaction outlines), for outline captures.
        if (testHighlightFrames >= 0 && (System.Environment.GetEnvironmentVariable("VULKAN_TEST_HIGHLIGHT") == "1" ||
                                          System.Environment.GetEnvironmentVariable("VULKAN_TEST_HOLOGRAM") != null) &&
            MySession.Static.LocalCharacter != null && Sandbox.Game.World.MySector.MainCamera is { } highlightCamera &&
            ++testHighlightFrames == 600)
        {
            testHighlightFrames = -1;
            var view = highlightCamera.WorldMatrix;
            Sandbox.Game.Entities.Cube.MyTerminalBlock best = null;
            var bestScore = double.MaxValue;
            foreach (var entity in Sandbox.Game.Entities.MyEntities.GetEntities())
            {
                if (entity is not Sandbox.Game.Entities.MyCubeGrid grid)
                    continue;
                foreach (var block in grid.GetFatBlocks())
                {
                    if (block is not Sandbox.Game.Entities.Cube.MyTerminalBlock terminal)
                        continue;
                    var offset = terminal.PositionComp.WorldAABB.Center - view.Translation;
                    var distance = offset.Length();
                    if (distance > 60.0 || distance < 1.0)
                        continue;
                    var alignment = Vector3D.Dot(offset / distance, view.Forward);
                    if (alignment < 0.9)
                        continue;
                    var score = distance * (2.0 - alignment);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = terminal;
                    }
                }
            }
            // VULKAN_TEST_HOLOGRAM=<value>: give that block this dithering instead (< 0 = projector hologram).
            if (best != null && float.TryParse(System.Environment.GetEnvironmentVariable("VULKAN_TEST_HOLOGRAM"),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hologram))
            {
                // As MyProjectorBase.SetTransparency: the render objects are re-created with the transparency
                // (CreateRenderEntity sends it as UpdateRenderEntity.Dithering).
                best.SlimBlock.Dithering = hologram;
                best.Render.Transparency = hologram;
                best.Render.RemoveRenderObjects();
                best.Render.AddRenderObjects();
                ClientPlugin.Render.RenderLog.Info($"Test hologram: {best.DisplayNameText} dithering {hologram}");
            }
            else if (best != null)
            {
                MySession.Static.GetComponent<Sandbox.Game.SessionComponents.MyHighlightSystem>()?.RequestHighlightChange(
                    new VRage.Game.ObjectBuilders.Gui.MyHighlightData(best.EntityId,
                        (int)Sandbox.Game.World.MySector.EnvironmentDefinition.ContourHighlightThickness, 0,
                        Sandbox.Game.World.MySector.EnvironmentDefinition.ContourHighlightColor));
                ClientPlugin.Render.RenderLog.Info($"Test highlight: {best.DisplayNameText} ({best.BlockDefinition.Id.SubtypeName}) " +
                                                   $"at {Math.Sqrt(bestScore):F1}");
            }
            else
            {
                ClientPlugin.Render.RenderLog.Warning("Test highlight: no terminal block in view");
            }
        }

        // VULKAN_TEST_DECALS=<n>: ~10 s after loading, n x n rifle-bullet hits around the view centre (+-12 degrees)
        // through the game's decal code (MyDecals.HandleAddDecal), on grids (metal) and terrain (rock/soil).
        if (testDecalFrames >= 0 && int.TryParse(System.Environment.GetEnvironmentVariable("VULKAN_TEST_DECALS"), out var decalGrid) &&
            decalGrid > 0 && MySession.Static.LocalCharacter != null &&
            Sandbox.Game.World.MySector.MainCamera is { } decalCamera && ++testDecalFrames == 600)
        {
            testDecalFrames = -1;
            var view = decalCamera.WorldMatrix;
            // VULKAN_TEST_DECALS_PITCH=<degrees>: tilt the pattern centre up/down (e.g. at a roof above the camera;
            // VULKAN_DEBUG_DECAL_CAMERA then frames the result).
            if (float.TryParse(System.Environment.GetEnvironmentVariable("VULKAN_TEST_DECALS_PITCH"),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var decalPitch))
            {
                var tilt = MatrixD.CreateFromAxisAngle(view.Right, MathHelper.ToRadians(decalPitch));
                view = MatrixD.CreateWorld(view.Translation, Vector3D.TransformNormal(view.Forward, tilt),
                    Vector3D.TransformNormal(view.Up, tilt));
            }
            var source = VRage.Utils.MyStringHash.GetOrCompute("RifleBullet");
            // Grid hits use the Metal target (whatever the block's physical material) so the colour decal set is tested.
            var metal = VRage.Utils.MyStringHash.GetOrCompute("Metal");
            var placed = 0;
            for (var y = 0; y < decalGrid; y++)
            for (var x = 0; x < decalGrid; x++)
            {
                var yaw = MathHelper.ToRadians(-12f + 24f * (x + 0.5f) / decalGrid);
                var pitch = MathHelper.ToRadians(-12f + 24f * (y + 0.5f) / decalGrid);
                var direction = Vector3D.Normalize(view.Forward + view.Right * Math.Tan(yaw) + view.Up * Math.Tan(pitch));
                // Start 1 m out: the camera sits inside the character's own collision capsule.
                if (!Sandbox.ModAPI.MyAPIGateway.Physics.CastRay(view.Translation + direction, view.Translation + direction * 200.0,
                        out var hit) || hit.HitEntity == null)
                    continue;
                if (placed == 0)
                    ClientPlugin.Render.RenderLog.Info($"Test decals: first hit {hit.HitEntity.GetType().Name} at {(hit.Position - view.Translation).Length():F1} m");
                var info = new VRage.Game.ModAPI.MyHitInfo { Position = hit.Position, Normal = hit.Normal };
                object gridHit = null;
                if (hit.HitEntity is Sandbox.Game.Entities.MyCubeGrid hitGrid)
                {
                    // Like MyProjectile: the grid's triangle intersection names the block (and its model part).
                    var line = new LineD(view.Translation + direction, view.Translation + direction * 200.0);
                    var gridInfo = new Sandbox.Game.Entities.MyCubeGrid.MyCubeGridHitInfo();
                    if (!hitGrid.GetIntersectionWithLine(ref line, ref gridInfo) || gridInfo == null)
                        continue;
                    info.Position = gridInfo.Triangle.IntersectionPointInWorldSpace;
                    info.Normal = gridInfo.Triangle.NormalInWorldSpace;
                    // The game's MyCubeGridRenderCell.AddCubePartDecal dereferences a null per-part set for parts
                    // registered by AddCubePart (NullReferenceException in game code); -1 skips that bookkeeping.
                    gridInfo.CubePartIndex = -1;
                    gridHit = gridInfo;
                }
                Sandbox.Game.MyDecals.HandleAddDecal(hit.HitEntity, info, (Vector3)direction,
                    physicalMaterial: gridHit != null ? metal : default, source: source, customdata: gridHit);
                placed++;
            }
            ClientPlugin.Render.RenderLog.Info($"Test decals: {placed} hits of {decalGrid * decalGrid} rays");
        }

        // VULKAN_TEST_GLASS_DECALS=1: ~10 s after loading, find the nearest window block (block subtype containing "Window",
        // grids within 300 m), move the character 4 m in front of it (decals are only created near the camera, stock
        // CanBePlaced; the position is restored ~30 s later), and 1 s later fire rifle-bullet hits at it through MyDecals.HandleAddDecal with the Glass target
        // (the game's transparent decal set). Combine with VULKAN_DEBUG_DECAL_CAMERA=<m> to frame the newest decal.
        if (testGlassDecalFrames >= 0 && System.Environment.GetEnvironmentVariable("VULKAN_TEST_GLASS_DECALS") == "1" &&
            MySession.Static.LocalCharacter is { } glassCharacter && Sandbox.Game.World.MySector.MainCamera is { } glassCamera)
        {
            testGlassDecalFrames++;
            if (testGlassDecalFrames == 600)
            {
                var origin = glassCamera.Position;
                var sphere = new BoundingSphereD(origin, 300.0);
                var bestDistance = double.MaxValue;
                foreach (var entity in Sandbox.Game.Entities.MyEntities.GetEntitiesInSphere(ref sphere))
                {
                    if (entity is not Sandbox.Game.Entities.MyCubeGrid grid)
                        continue;
                    foreach (var block in grid.GetBlocks())
                    {
                        if (block.BlockDefinition?.Id.SubtypeName?.IndexOf("Window", StringComparison.OrdinalIgnoreCase) is not >= 0)
                            continue;
                        var center = grid.GridIntegerToWorld((block.Min + block.Max) * 0.5);
                        var distance = (center - origin).LengthSquared();
                        if (distance < bestDistance)
                        {
                            bestDistance = distance;
                            testGlassBlock = block;
                            testGlassGrid = grid;
                        }
                    }
                }
                if (testGlassBlock == null)
                {
                    ClientPlugin.Render.RenderLog.Info("Test glass decals: no window block within 300 m");
                    testGlassDecalFrames = -1;
                }
                else
                {
                    // Stand in front of the window's first open side (the side whose ray hits this block's glass).
                    var center = testGlassGrid.GridIntegerToWorld((testGlassBlock.Min + testGlassBlock.Max) * 0.5);
                    testGlassAxis = testGlassGrid.WorldMatrix.Forward;
                    foreach (var axis in new[] { testGlassGrid.WorldMatrix.Forward, testGlassGrid.WorldMatrix.Backward,
                                 testGlassGrid.WorldMatrix.Left, testGlassGrid.WorldMatrix.Right,
                                 testGlassGrid.WorldMatrix.Up, testGlassGrid.WorldMatrix.Down })
                    {
                        var probe = new LineD(center + axis * testGlassGrid.GridSize * 3.0, center);
                        var probeInfo = new Sandbox.Game.Entities.MyCubeGrid.MyCubeGridHitInfo();
                        if (testGlassGrid.GetIntersectionWithLine(ref probe, ref probeInfo) && probeInfo != null &&
                            testGlassGrid.GetCubeBlock(probeInfo.Position) == testGlassBlock)
                        {
                            testGlassAxis = axis;
                            break;
                        }
                    }
                    testGlassReturn = glassCharacter.PositionComp.GetPosition();
                    var gravity = Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(center);
                    var up = gravity.LengthSquared() > 0.01f ? -Vector3D.Normalize(gravity) : testGlassGrid.WorldMatrix.Up;
                    var facing = -testGlassAxis;
                    var flatFacing = Vector3D.Reject(facing, up);
                    if (flatFacing.LengthSquared() < 1e-4)
                        flatFacing = Vector3D.CalculatePerpendicularVector(up);
                    // Face the window (first-person view looks at it), standing upright.
                    var standing = MatrixD.CreateWorld(center + testGlassAxis * 4.0 - up * 1.6, Vector3D.Normalize(flatFacing), up);
                    glassCharacter.PositionComp.SetWorldMatrix(ref standing);
                    ClientPlugin.Render.RenderLog.Info($"Test glass decals: {testGlassBlock.BlockDefinition.Id.SubtypeName} at " +
                                                       $"{Math.Sqrt(bestDistance):F1} m, character moved in front of it");
                }
            }
            else if (testGlassDecalFrames == 2400 && testGlassBlock != null)
            {
                // Put the character back where it was (the save must not keep the test position).
                testGlassDecalFrames = -1;
                glassCharacter.PositionComp.SetPosition(testGlassReturn);
                ClientPlugin.Render.RenderLog.Info("Test glass decals: character position restored");
            }
            else if (testGlassDecalFrames == 660 && testGlassBlock != null)
            {
                var center = testGlassGrid.GridIntegerToWorld((testGlassBlock.Min + testGlassBlock.Max) * 0.5);
                var source = VRage.Utils.MyStringHash.GetOrCompute("RifleBullet");
                var glassTarget = VRage.Utils.MyStringHash.GetOrCompute("Glass");
                var perpendicular = Vector3D.CalculatePerpendicularVector(testGlassAxis);
                var other = Vector3D.Cross(testGlassAxis, perpendicular);
                var placedGlass = 0;
                var nonGlass = 0;
                for (var y = 0; y < 7 && placedGlass < 9; y++)
                for (var x = 0; x < 7 && placedGlass < 9; x++)
                {
                    var offset = (perpendicular * (x - 3) + other * (y - 3)) * 0.14 * testGlassGrid.GridSize;
                    var line = new LineD(center + testGlassAxis * testGlassGrid.GridSize * 3.0 + offset,
                        center - testGlassAxis * testGlassGrid.GridSize + offset);
                    var gridInfo = new Sandbox.Game.Entities.MyCubeGrid.MyCubeGridHitInfo();
                    if (!testGlassGrid.GetIntersectionWithLine(ref line, ref gridInfo) || gridInfo == null)
                        continue;
                    if (!IsGlassTriangle(gridInfo))
                    {
                        nonGlass++;
                        continue;
                    }
                    var info = new VRage.Game.ModAPI.MyHitInfo
                    {
                        Position = gridInfo.Triangle.IntersectionPointInWorldSpace,
                        Normal = gridInfo.Triangle.NormalInWorldSpace,
                    };
                    gridInfo.CubePartIndex = -1;
                    Sandbox.Game.MyDecals.HandleAddDecal(testGlassGrid, info, (Vector3)(-testGlassAxis),
                        physicalMaterial: glassTarget, source: source, customdata: gridInfo);
                    placedGlass++;
                }
                ClientPlugin.Render.RenderLog.Info($"Test glass decals: {placedGlass} hits on glass ({nonGlass} rays hit non-glass parts)");
            }
        }

        // VULKAN_TEST_PARTICLE=<effect name>[,<period s>[,<ground distance m>]]: after loading, spawn that stock particle effect 8 m ahead of
        // the camera every period (default 3 s) through MyParticlesManager (autodelete effects), and log the game's
        // live effect count every 5 s (stays bounded only if the renderer reports finished effects back).
        if (System.Environment.GetEnvironmentVariable("VULKAN_TEST_PARTICLE") is { Length: > 0 } particleTest &&
            MySession.Static.LocalCharacter != null && Sandbox.Game.World.MySector.MainCamera is { } particleCamera)
        {
            var parts = particleTest.Split(',');
            var period = parts.Length > 1 && float.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : 3f;
            if (++testParticleFrames % Math.Max(1, (int)(period * 60f)) == 0)
            {
                var view = particleCamera.WorldMatrix;
                var effectMatrix = MatrixD.CreateWorld(view.Translation + view.Forward * 8.0, view.Backward, view.Up);
                // Optional third value: spawn that many metres along the local "east" tangent (the direction the
                // VULKAN_DEBUG_TURN camera looks at yaw 0), 1.5 m above the camera height, upright (collision tests:
                // debris falls onto the ground; combine with VULKAN_DEBUG_TURN=0,0,<eye height> VULKAN_DEBUG_PITCH=-30).
                if (parts.Length > 2 && double.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var groundDistance))
                {
                    var gravity = Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(view.Translation);
                    var up = gravity.LengthSquared() > 0.01f ? -Vector3D.Normalize(gravity) : view.Up;
                    var flat = Vector3D.Normalize(Vector3D.CalculatePerpendicularVector(up));
                    effectMatrix = MatrixD.CreateWorld(view.Translation + flat * groundDistance + up * 1.5, flat, up);
                }
                var effectPosition = effectMatrix.Translation;
                VRage.Game.MyParticlesManager.TryCreateParticleEffect(parts[0], ref effectMatrix, ref effectPosition,
                    uint.MaxValue, out _);
            }
            if (testParticleFrames % 300 == 0)
            {
                var all = typeof(VRage.Game.MyParticlesManager).GetField("m_particleEffectsAll",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.GetValue(null) as System.Collections.ICollection;
                ClientPlugin.Render.RenderLog.Info($"Test particles: game-side live effects {all?.Count ?? -1}");
            }
        }

        // VULKAN_TEST_FIREWORKS=<seconds between shots>: after loading, launch stock firework missiles (LargeFlareLauncher +
        // FireworksBoxRainbow, the stock 140 rpm = 0.43 s cadence by default) from 12 m ahead of the camera, upwards with the
        // launcher's 12 degree deviation. Reproduces the 2026-10-31 fireworks device loss (Smoke_Firework trails on pooled
        // missiles + Explosion_Firework_* end-of-life effects).
        // Optional second value: launch distance ahead of the camera in metres (default 12), e.g. "0.43,150" for distant bursts.
        var fireworkArgs = (System.Environment.GetEnvironmentVariable("VULKAN_TEST_FIREWORKS") ?? "").Split(',');
        if (float.TryParse(fireworkArgs[0],
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var fireworkPeriod) &&
            fireworkPeriod > 0f && MySession.Static.LocalCharacter != null &&
            Sandbox.Game.World.MySector.MainCamera is { } fireworkCamera && Sandbox.Game.Weapons.MyMissiles.Static != null)
        {
            if (++testFireworkFrames > 600 && testFireworkFrames % Math.Max(1, (int)(fireworkPeriod * 60f)) == 0)
            {
                var view = fireworkCamera.WorldMatrix;
                var gravity = Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(view.Translation);
                var up = gravity.LengthSquared() > 0.01f ? -Vector3.Normalize(gravity) : (Vector3)view.Up;
                var deviation = MathHelper.ToRadians(12f) * (float)Random.Shared.NextDouble();
                var direction = Vector3.TransformNormal(up, Matrix.CreateFromAxisAngle(
                    Vector3.CalculatePerpendicularVector(up), deviation) * Matrix.CreateFromAxisAngle(up,
                    (float)(Random.Shared.NextDouble() * Math.PI * 2)));
                var builder = VRage.ObjectBuilders.MyObjectBuilderSerializer
                    .CreateNewObject<Sandbox.Common.ObjectBuilders.MyObjectBuilder_Missile>();
                var colours = new[] { "Rainbow", "Blue", "Green", "Red", "Yellow", "Pink" };
                builder.AmmoMagazineId = new VRage.ObjectBuilders.SerializableDefinitionId(
                    typeof(VRage.Game.MyObjectBuilder_AmmoMagazine), "FireworksBox" + colours[testFireworkShots++ % colours.Length]);
                builder.WeaponDefinitionId = new VRage.ObjectBuilders.SerializableDefinitionId(
                    typeof(VRage.Game.MyObjectBuilder_WeaponDefinition), "LargeFlareLauncher");
                builder.LinearVelocity = Vector3.Zero;
                builder.PersistentFlags |= VRage.ObjectBuilders.MyPersistentEntityFlags2.Enabled |
                                           VRage.ObjectBuilders.MyPersistentEntityFlags2.InScene;
                var fireworkDistance = fireworkArgs.Length > 1 && double.TryParse(fireworkArgs[1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 12.0;
                // Optional third value: vertical launch offset along planet up in metres (e.g. -100 launches below the
                // camera so the bursts happen around it - the "character up near the fireworks" wash-out case).
                var fireworkLift = fireworkArgs.Length > 2 && double.TryParse(fireworkArgs[2], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var lift) ? lift : 0.0;
                // Optional fifth value: sideways offset in metres (+ = camera left) to keep the flight path clear of grids.
                var fireworkSide = fireworkArgs.Length > 4 && double.TryParse(fireworkArgs[4], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var side) ? side : 0.0;
                var origin = view.Translation + view.Forward * fireworkDistance + (Vector3D)up * fireworkLift +
                             view.Left * fireworkSide;
                // Optional fourth value 1: fly back towards the camera (stock fireworks burst after MaxTrajectory 150 m,
                // so "1,165,10,1" bursts ~15 m in front of the camera, 10 m above it).
                if (fireworkArgs.Length > 3 && fireworkArgs[3] == "1")
                    direction = Vector3.Normalize((Vector3)(view.Translation + (Vector3D)up * fireworkLift - origin));
                builder.PositionAndOrientation = new VRage.MyPositionAndOrientation(origin, direction,
                    Vector3.CalculatePerpendicularVector(direction));
                builder.EntityId = VRage.MyEntityIdentifier.AllocateId();
                builder.HealthPool = 3f;
                Sandbox.Game.Weapons.MyMissiles.Static.Add(builder);
                if (testFireworkShots % 20 == 1)
                    ClientPlugin.Render.RenderLog.Info($"Test fireworks: {testFireworkShots} launched");
            }
        }

        // VULKAN_TEST_ORE=1: ~10 s after loading, drop stone, iron and ice ore as floating objects 1.5 m ahead of (and above) the
        // camera (voxel-debris rendering: ore piles use the ore's voxel material).
        if (testOreFrames >= 0 && System.Environment.GetEnvironmentVariable("VULKAN_TEST_ORE") == "1" &&
            MySession.Static.LocalCharacter != null && Sandbox.Game.World.MySector.MainCamera is { } oreCamera &&
            ++testOreFrames == 600)
        {
            testOreFrames = -1;
            var view = oreCamera.WorldMatrix;
            var ores = new[] { "Stone", "Iron", "Ice" };
            for (var i = 0; i < ores.Length; i++)
            {
                var ore = VRage.ObjectBuilders.MyObjectBuilderSerializer.CreateNewObject<VRage.Game.MyObjectBuilder_Ore>(ores[i]);
                var position = view.Translation + view.Forward * 1.5 + view.Up * 0.8 + view.Right * (i - 1) * 0.9;
                Sandbox.Game.Entities.MyFloatingObjects.Spawn(
                    new VRage.Game.Entity.MyPhysicalInventoryItem((VRage.MyFixedPoint)200, ore), position, view.Forward, view.Up);
            }
            ClientPlugin.Render.RenderLog.Info("Test ore: spawned stone, iron and ice");
        }

        // VULKAN_TEST_DAYTIME=<fraction>: once after loading, advance the session clock by that fraction of a day (sun
        // rotation interval) so day/night lighting can be compared; restored ~40 s later (an autosave in between would
        // otherwise keep the shifted time).
        if (testDaytimeFrames >= 0 && float.TryParse(System.Environment.GetEnvironmentVariable("VULKAN_TEST_DAYTIME"),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dayFraction) &&
            MySession.Static.LocalCharacter != null)
        {
            testDaytimeFrames++;
            if (testDaytimeFrames == 1)
            {
                testDaytimeShift = TimeSpan.FromMinutes(MySession.Static.Settings.SunRotationIntervalMinutes * dayFraction);
                MySession.Static.ElapsedGameTime += testDaytimeShift;
                ClientPlugin.Render.RenderLog.Info($"Test daytime: session clock +{testDaytimeShift.TotalMinutes:F1} min " +
                                                   $"(sun rotation {MySession.Static.Settings.SunRotationIntervalMinutes} min)");
            }
            else if (testDaytimeFrames == 2400)
            {
                MySession.Static.ElapsedGameTime -= testDaytimeShift;
                testDaytimeFrames = -1;
                ClientPlugin.Render.RenderLog.Info("Test daytime: session clock restored");
            }
        }

        // VULKAN_TEST_LIGHT=1: switch the local character's helmet lamp on once (light cone / reflector tests).
        if (!testLightDone && System.Environment.GetEnvironmentVariable("VULKAN_TEST_LIGHT") == "1" &&
            MySession.Static.LocalCharacter is { } lightCharacter)
        {
            testLightDone = true;
            if (!lightCharacter.LightEnabled)
                lightCharacter.SwitchLights();
            ClientPlugin.Render.RenderLog.Info($"Test light: helmet lamp {(lightCharacter.LightEnabled ? "on" : "off")}");
        }

        // Automated test runs (VULKAN_AUTOLOAD) must never write the user's world: the game saves on shutdown, which
        // persisted the spectator test camera and moved test characters into the user's save (2026-11-04).
        if (!testSavingOff && System.Environment.GetEnvironmentVariable("VULKAN_AUTOLOAD") is { Length: > 0 } &&
            MySession.Static?.Settings != null)
        {
            testSavingOff = true;
            MySession.Static.Settings.EnableSaving = false;
            ClientPlugin.Render.RenderLog.Info("Test run: world saving disabled (the user's save stays untouched)");
        }

        // VULKAN_TEST_MOVE=<metres>[,<delay s>]: once, <delay> seconds (default 20) after the character exists, move the local
        // character <metres> along the camera's forward direction (the character camera stays the view: lighting changes
        // with a few metres of movement can be reproduced and screenshot from the player's own view).
        if (!testMoveDone && System.Environment.GetEnvironmentVariable("VULKAN_TEST_MOVE") is { Length: > 0 } moveText &&
            MySession.Static.LocalCharacter is { } moveCharacter && MySector.MainCamera != null)
        {
            if (testMoveStart == default)
                testMoveStart = DateTime.UtcNow;
            var parts = moveText.Split(',');
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            double.TryParse(parts[0], System.Globalization.NumberStyles.Float, inv, out var metres);
            var delay = 20.0;
            if (parts.Length > 1)
                double.TryParse(parts[1], System.Globalization.NumberStyles.Float, inv, out delay);
            if ((DateTime.UtcNow - testMoveStart).TotalSeconds >= delay)
            {
                testMoveDone = true;
                var forward = (Vector3D)MySector.MainCamera.ForwardVector;
                var from = moveCharacter.PositionComp.GetPosition();
                moveCharacter.PositionComp.SetPosition(from + forward * metres);
                moveCharacter.Physics?.ClearSpeed();
                ClientPlugin.Render.RenderLog.Info($"Test move: character moved {metres} m along the camera forward ({from} -> {moveCharacter.PositionComp.GetPosition()})");
            }
        }

        // VULKAN_TEST_PAN=<deg/s>[,<seconds>]: slowly yaw the spectator camera (place it with VULKAN_TEST_POSE first).
        // Gives TAA/upscaler tests continuous screen-space motion, so ghosting/shimmer shows in screenshot bursts.
        if (System.Environment.GetEnvironmentVariable("VULKAN_TEST_PAN") is { Length: > 0 } panText &&
            MySector.MainCamera != null && Sandbox.Engine.Utils.MySpectatorCameraController.Static is not null)
        {
            var panParts = panText.Split(',');
            var panInv = System.Globalization.CultureInfo.InvariantCulture;
            double.TryParse(panParts[0], System.Globalization.NumberStyles.Float, panInv, out var panDegrees);
            var panDuration = 30.0;
            if (panParts.Length > 1)
                double.TryParse(panParts[1], System.Globalization.NumberStyles.Float, panInv, out panDuration);
            double panSweep = 0.0;
            if (panParts.Length > 2)
                double.TryParse(panParts[2], System.Globalization.NumberStyles.Float, panInv, out panSweep);
            else if (System.Environment.GetEnvironmentVariable("VULKAN_TEST_PAN_SWEEP") is { Length: > 0 } sweepText)
                double.TryParse(sweepText, System.Globalization.NumberStyles.Float, panInv, out panSweep);
            var panPeriod = 24.0;
            if (System.Environment.GetEnvironmentVariable("VULKAN_TEST_PAN_PERIOD") is { Length: > 0 } periodText)
                double.TryParse(periodText, System.Globalization.NumberStyles.Float, panInv, out panPeriod);
            if (testPanLast == default)
            {
                // Hold the current view in a fixed spectator camera and lift it 1 m above the eye along the local
                // planet up (the camera's own up vector can be rolled, so it is not a safe lift direction).
                var start = MySector.MainCamera;
                var gravity = Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(start.Position);
                var planetUp = gravity.LengthSquared() > 1e-8f
                    ? -Vector3D.Normalize((Vector3D)gravity)
                    : (Vector3D)start.UpVector;
                var eye = start.Position + planetUp * 1.0;
                var forward = (Vector3D)start.ForwardVector;
                testPanEye = eye;
                testPanUp = (Vector3D)start.UpVector;
                testPanForward = forward;
                testPanSweep = panSweep;
                testPanPeriod = Math.Max(panPeriod, 2.0);
                MySession.Static.SetCameraController(VRage.Game.MyCameraControllerEnum.SpectatorFixed, null, eye);
                Sandbox.Engine.Utils.MySpectatorCameraController.Static.SetTarget(eye + forward * 100.0, start.UpVector);
                // Lifting the camera alone leaves the local avatar body next to it; move the character far out of
                // the test view (the automated equivalent of VULKAN_TEST_POSE_AWAY) so no head/body mesh blocks it.
                if (MySession.Static.LocalCharacter is { } panCharacter)
                {
                    var away = panCharacter.PositionComp.GetPosition() + planetUp * 2000.0;
                    panCharacter.PositionComp.SetPosition(away);
                    panCharacter.Physics?.ClearSpeed();
                    ClientPlugin.Render.RenderLog.Info("Test pan: local character moved 2000 m up out of the view");
                }
                testPanLast = DateTime.UtcNow;
                testPanStart = testPanLast;
                ClientPlugin.Render.FrameCapture.MarkTestStart();
                if (!testPanLogged)
                {
                    testPanLogged = true;
                    ClientPlugin.Render.RenderLog.Info($"Test pan: {panDegrees:0.#} deg/s for {panDuration:0.#} s" +
                                                       (testPanSweep > 0 ? $" (sway +/-{testPanSweep:0.#} deg, period {testPanPeriod:0.#} s)" : "") +
                                                       $" (camera 1 m above {start.Position})");
                }
            }
            var panNow = DateTime.UtcNow;
            var panDelta = Math.Min((panNow - testPanLast).TotalSeconds, 0.1);
            testPanLast = panNow;
            var panElapsed = (panNow - testPanStart).TotalSeconds;
            if (panElapsed < panDuration && Math.Abs(panDegrees) > 1e-6)
            {
                var panCamera = MySector.MainCamera;
                var panUp = testPanSweep > 0 ? testPanUp : (Vector3D)panCamera.UpVector;
                var panForward = testPanSweep > 0 ? testPanForward : (Vector3D)panCamera.ForwardVector;
                var panEye = testPanSweep > 0 ? testPanEye : panCamera.Position;
                // Sweep mode sways around the initial view so the ship stays on screen through the whole test matrix.
                var panAngle = testPanSweep > 0
                    ? testPanSweep * Math.PI / 180.0 * Math.Sin(2.0 * Math.PI * panElapsed / testPanPeriod)
                    : panDegrees * Math.PI / 180.0 * panDelta;
                var panRotated = panForward * Math.Cos(panAngle) + Vector3D.Cross(panUp, panForward) * Math.Sin(panAngle);
                Sandbox.Engine.Utils.MySpectatorCameraController.Static.SetTarget(
                    panEye + panRotated * 100.0, panUp);
            }
        }

        // Identical camera pose for stock-vs-Vulkan comparisons (renderer independent, game side).
        // VULKAN_TEST_POSE=log logs the main camera pose every 5 s (copy the line from a Vulkan run);
        // VULKAN_TEST_POSE=x,y,z,tx,ty,tz,upx,upy,upz puts the spectator camera at (x,y,z) looking at (tx,ty,tz).
        if (System.Environment.GetEnvironmentVariable("VULKAN_TEST_POSE") is { Length: > 0 } pose &&
            MySector.MainCamera != null && MySession.Static.LocalCharacter != null)
        {
            if (pose == "log" || testPoseDone)
            {
                if ((DateTime.UtcNow - testPoseLogTime).TotalSeconds >= 5)
                {
                    testPoseLogTime = DateTime.UtcNow;
                    var c = MySector.MainCamera;
                    var f = c.ForwardVector;
                    var u = c.UpVector;
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    if (!testPoseLoggedPlanets)
                    {
                        testPoseLoggedPlanets = true;
                        foreach (var entity in Sandbox.Game.Entities.MyEntities.GetEntities())
                        {
                            if (entity is Sandbox.Game.Entities.MyVoxelMap voxelMap)
                                ClientPlugin.Render.RenderLog.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                    "Test pose voxel map '{0}' centre {1} size {2}, {3:0} m from the camera",
                                    voxelMap.StorageName, voxelMap.PositionComp.WorldAABB.Center, voxelMap.PositionComp.WorldAABB.Size,
                                    Vector3D.Distance(voxelMap.PositionComp.WorldAABB.Center, MySector.MainCamera.Position)));
                            if (entity is Sandbox.Game.Entities.MyPlanet planet)
                                ClientPlugin.Render.RenderLog.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                    "Test pose planet '{0}' centre {1} average radius {2:0} m, {3:0} m from the camera",
                                    planet.Name, planet.PositionComp.GetPosition(), planet.AverageRadius,
                                    Vector3D.Distance(planet.PositionComp.GetPosition(), MySector.MainCamera.Position)));
                        }
                    }
                    var fogProps = MySector.FogProperties;
                    ClientPlugin.Render.RenderLog.Info(string.Format(inv,
                        "Test pose game fog: density {0:0.####} multiplier {1:0.###} skybox {2:0.###} atmo {3:0.###} color {4}; camera far plane {5:0} m, near {6:0.###} m",
                        fogProps.FogDensity, fogProps.FogMultiplier, fogProps.FogSkybox, fogProps.FogAtmo, fogProps.FogColor,
                        c.FarPlaneDistance, c.NearPlaneDistance));
                    ClientPlugin.Render.RenderLog.Info(string.Format(inv,
                        "Test pose (fov {9:0.###} rad, aspect {10:0.###}): VULKAN_TEST_POSE={0:R},{1:R},{2:R},{3:R},{4:R},{5:R},{6:R},{7:R},{8:R}",
                        c.Position.X, c.Position.Y, c.Position.Z,
                        c.Position.X + f.X * 100.0, c.Position.Y + f.Y * 100.0, c.Position.Z + f.Z * 100.0,
                        u.X, u.Y, u.Z, c.FieldOfView, c.AspectRatio));
                }
            }
            if (pose != "log" && !testPoseDone)
            {
                testPoseDone = true;
                var v = pose.Split(',');
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                if ((v.Length >= 9 && v.Length <= 12) &&
                    Array.TrueForAll(v, x => double.TryParse(x, System.Globalization.NumberStyles.Float, inv, out _)))
                {
                    double N(int i) => double.Parse(v[i], inv);
                    var eye = new Vector3D(N(0), N(1), N(2));
                    var target = new Vector3D(N(3), N(4), N(5));
                    var cameraUp = new Vector3D(N(6), N(7), N(8));
                    if (v.Length >= 10)
                    {
                        // 10th value: lift in metres (0 = none; with the 11th value only the look direction changes) along the local planet up (away from the planet; 2000000 = outside
                        // the atmosphere), looking along the horizontal tangent: skybox-only comparisons without
                        // atmosphere, clouds or weather.
                        var gravity = Sandbox.Game.GameSystems.MyGravityProviderSystem.CalculateNaturalGravityInPoint(eye);
                        if (gravity.LengthSquared() > 1e-6f)
                        {
                            var planetUp = -Vector3D.Normalize((Vector3D)gravity);
                            var east = Vector3D.Normalize(Vector3D.CalculatePerpendicularVector(planetUp));
                            eye += planetUp * N(9);
                            // 12th value: metres to move along the east tangent first.
                            if (v.Length > 11)
                                eye += east * N(11);
                            // 11th value: look mode, 0 horizontal (east tangent), 1 straight up, 2 up 45 degrees,
                            // 3 straight down, 4 down 45 degrees, 5 towards the sun, 6 away from it.
                            var mode = v.Length > 10 ? (int)N(10) : 0;
                            var forward = mode switch
                            {
                                1 => planetUp,
                                2 => Vector3D.Normalize(planetUp + east),
                                3 => -planetUp,
                                4 => Vector3D.Normalize(east - planetUp),
                                5 => (Vector3D)MySector.SunProperties.SunDirectionNormalized, // towards the sun
                                6 => -(Vector3D)MySector.SunProperties.SunDirectionNormalized,
                                _ => east,
                            };
                            target = eye + forward * 100.0;
                            cameraUp = mode == 1 || mode == 3 ? east : planetUp;
                        }
                    }
                    MySession.Static.SetCameraController(VRage.Game.MyCameraControllerEnum.SpectatorFixed, null, eye);
                    Sandbox.Engine.Utils.MySpectatorCameraController.Static.SetTarget(target, cameraUp);
                    ClientPlugin.Render.RenderLog.Info($"Test pose: spectator camera at {eye}");
                    // VULKAN_TEST_POSE_AWAY=<metres>: teleport the character that far away AFTER the camera is placed, so the
                    // spectator camera can sit exactly where the character's eyes were without the head/body mesh (and the
                    // suit lamps) in the view.
                    if (System.Environment.GetEnvironmentVariable("VULKAN_TEST_POSE_AWAY") is { Length: > 0 } away &&
                        double.TryParse(away, System.Globalization.NumberStyles.Float, inv, out var awayMetres) &&
                        MySession.Static.LocalCharacter is { } awayCharacter)
                    {
                        awayCharacter.PositionComp.SetPosition(awayCharacter.PositionComp.GetPosition() +
                                                               Vector3D.Normalize(cameraUp) * awayMetres);
                        awayCharacter.Physics?.ClearSpeed();
                        ClientPlugin.Render.RenderLog.Info($"Test pose: character moved {awayMetres} m away");
                    }
                }
                else
                {
                    ClientPlugin.Render.RenderLog.Warning("Test pose: expected 'log' or 9 comma separated numbers");
                }
            }
        }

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
        MyGuiSandbox.AddScreen(new SettingsScreen(Instance.settingsGenerator));
    }

    //TODO: Uncomment and use this method to load asset files
    /*public void LoadAssets(string folder)
    {

    }*/
}