using System;
using System.Collections.Generic;
using System.IO;
using Sandbox.Definitions;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using VRage.FileSystem;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Render.Particles;
using VRageMath;

namespace ClientPlugin.Render.Scene;

internal enum ProceduralWeatherKind
{
    None,
    Rain,
    Snow,
    Hail
}

// The weather at the camera, published by the game thread (Plugin.Update) for the render thread.
// Immutable once published; the render thread only reads WeatherSnapshot.Current.
internal sealed class WeatherSnapshot
{
    public static volatile WeatherSnapshot Current = new();

    public string WeatherName = "Clear";
    public string EffectName = "";
    public float Intensity;               // stock GetWeatherIntensity at the camera (0..1)
    public bool BaseGameDefinition;       // weather definition comes from the base game, not a mod
    public bool StockEffect;              // its particle effect matches the shipped definition
    public ProceduralWeatherKind Kind;    // set only when the shader weather should replace the effect
    public bool Heavy;                    // WM_RainHeavy / WM_Blizzard
    public float WindModifier = 1f;       // definition FoliageWindModifier
    public float AlphaMultiplier = 1f;    // definition ParticleAlphaMultiplier

    private static int frame;
    private static string lastLogged;

    // Game thread. Cheap: one weather lookup at the camera every few updates; the fingerprint is cached.
    public static void Update()
    {
        if (++frame % 10 != 0)
            return;

        var snapshot = new WeatherSnapshot();
        var camera = MySector.MainCamera;
        var component = MySession.Static?.GetComponent<MySectorWeatherComponent>();
        if (camera != null && component != null &&
            component.GetWeather(camera.Position, out var weather) && weather != null)
        {
            snapshot.WeatherName = weather.Weather;
            snapshot.Intensity = Math.Clamp(component.GetWeatherIntensity(camera.Position), 0f, 1f);
            var definition = MyDefinitionManager.Static?.GetWeatherEffect(weather.Weather);
            if (definition != null)
            {
                snapshot.EffectName = definition.EffectName ?? "";
                snapshot.BaseGameDefinition = definition.Context == null || definition.Context.IsBaseGame;
                snapshot.WindModifier = definition.FoliageWindModifier;
                snapshot.AlphaMultiplier = definition.ParticleAlphaMultiplier;
                snapshot.StockEffect = snapshot.BaseGameDefinition && StockWeatherCatalog.IsUnmodified(snapshot.EffectName);
                if (snapshot.StockEffect && Config.Current.WeatherRendering == WeatherRenderingKind.Shader)
                    (snapshot.Kind, snapshot.Heavy) = Classify(snapshot.EffectName);
            }
        }

        Current = snapshot;

        var summary = $"{snapshot.WeatherName}/{snapshot.EffectName} base={snapshot.BaseGameDefinition} " +
                      $"stock={snapshot.StockEffect} kind={snapshot.Kind} heavy={snapshot.Heavy}";
        if (summary != lastLogged)
        {
            lastLogged = summary;
            RenderLog.Info($"Weather at camera: {summary} intensity={snapshot.Intensity:F2}");
        }
    }

    private static (ProceduralWeatherKind, bool) Classify(string effect) => effect switch
    {
        "WM_Rain" => (ProceduralWeatherKind.Rain, false),
        "WM_RainHeavy" => (ProceduralWeatherKind.Rain, true),
        "WM_SnowSlow" => (ProceduralWeatherKind.Snow, false),
        "WM_Blizzard" => (ProceduralWeatherKind.Snow, true),
        "WM_Hailstorm" => (ProceduralWeatherKind.Hail, false),
        _ => (ProceduralWeatherKind.None, false),
    };
}

// Detects mods that replace a stock weather particle effect under its stock name: the runtime effect
// and the shipped Content/Data/Particles_Weather.sbc entry are both round-tripped through the game's
// own serializer and compared as XML. Game thread only.
internal static class StockWeatherCatalog
{
    private static Dictionary<string, string> shipped;
    private static readonly Dictionary<string, bool> verdicts = new(StringComparer.Ordinal);

    public static bool IsUnmodified(string effectName)
    {
        if (string.IsNullOrEmpty(effectName))
            return false;
        if (verdicts.TryGetValue(effectName, out var verdict))
            return verdict;

        verdict = false;
        try
        {
            shipped ??= LoadShipped();
            var runtime = MyParticleEffectsLibrary.Get(effectName);
            if (runtime != null && shipped.TryGetValue(effectName, out var shippedXml))
            {
                var runtimeXml = ToXml(MyParticleEffectDataSerializer.SerializeToObjectBuilder(runtime));
                verdict = runtimeXml == shippedXml;
                RenderLog.Info($"Stock weather check {effectName}: {(verdict ? "unmodified" : "modified")} " +
                               $"(runtime {runtimeXml.Length} chars, shipped {shippedXml.Length} chars)");
            }
            else
            {
                RenderLog.Info($"Stock weather check {effectName}: not a shipped effect");
            }
        }
        catch (Exception e)
        {
            RenderLog.Warning($"Stock weather check {effectName} failed: {e.Message}");
        }

        verdicts[effectName] = verdict;
        return verdict;
    }

    private static Dictionary<string, string> LoadShipped()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = Path.Combine(MyFileSystem.ContentPath, "Data", "Particles_Weather.sbc");
        if (!MyObjectBuilderSerializer.DeserializeXML(path, out MyObjectBuilder_Definitions definitions) ||
            definitions?.ParticleEffects == null)
        {
            RenderLog.Warning($"Stock weather catalog: could not read {path}");
            return result;
        }

        foreach (var builder in definitions.ParticleEffects)
        {
            var data = new MyParticleEffectData();
            MyParticleEffectDataSerializer.DeserializeFromObjectBuilder(data, builder);
            result[data.Name] = ToXml(MyParticleEffectDataSerializer.SerializeToObjectBuilder(data));
        }
        return result;
    }

    private static string ToXml(MyObjectBuilder_Base builder)
    {
        using var stream = new MemoryStream();
        MyObjectBuilderSerializerKeen.SerializeXML(stream, builder);
        return Convert.ToBase64String(stream.ToArray());
    }
}
