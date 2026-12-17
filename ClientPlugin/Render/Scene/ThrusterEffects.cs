using System;
using System.Collections.Generic;
using System.Diagnostics;
using Sandbox.RenderDirect.ActorComponents;
using VRage.Game;
using VRage.Utils;
using VRageMath;
using VRageRender;
using VRageRender.Messages;

namespace ClientPlugin.Render.Scene;

// Replaces the stock MyThrustFlameAnimator (which lives in the stock renderer's actor scene). The game sends the
// flame layout (FlameData: dummies, colours, materials, length scale) and the thrust strength (FloatData, -1 =
// disabled) through UpdateRenderComponent. Instead of the stock camera-facing line/point sprites, each flame
// becomes a procedural plume + nozzle glow instance for ThrusterPass (Shaders/Scene/Thruster.slang).
//
// What the game gives us per thruster: the flame dummies of the block model ("thruster_flame*": local position,
// direction, radius = half the dummy's XY scale), GridScale, FlameIdleColor/FlameFullColor (sRGB, alpha 0.75),
// FlameLengthScale, the two transparent materials (stock: both EngineThrustMiddle, a soft round blob) and the
// strength (0..1 = current thrust / max thrust; -1 = flames off). Thruster type is not sent; it is classified
// from the flame colour (ion blue, hydrogen orange, atmospheric grey).
internal sealed class ThrusterEffects
{
    internal enum Kind : uint
    {
        Ion = 0,
        Hydrogen = 1,
        Atmospheric = 2,
        Other = 3,
    }

    // Per-kind flame look. Intensity: linear radiance of the flame body at full thrust (the core is ~3x hotter, the tip
    // darker). Flare: tip width over base width - 1 (< 0 tapers). Turbulence 0..1: warp and erosion. Mach: shock-diamond
    // strength. Kappa: optical density per nozzle radius (an absorbing flame keeps its colour and its structure in front
    // of a bright sky; a purely additive one washes out). Glow: nozzle disc radiance idle -> full thrust.
    private readonly record struct Preset(float Intensity, float Flare, float Turbulence, float Mach, float Kappa,
        float GlowIdle, float GlowFull, float LengthScale);

    private static readonly Preset[] Presets =
    [
        // Glow levels follow the stock nozzle sprite: THRUST_INTENSITY 10 x linear flame colour at idle (peak channel
        // 3.8 ion, 10 hydrogen, 0.7 atmospheric), compressed at full thrust. Values tuned only at forced full thrust
        // (glow 0.15-0.5 idle) made idle thrusters look like flat beige plates.
        // Ion: not a flame but a smooth, straight plasma beam (own shading in Thruster.slang integrateBeam): thin white-blue
        // filament in a soft blue sheath, longer, almost no flicker.
        new(1.6f, -0.35f, 0f, 0f, 0.5f, 3.8f, 7f, 1.25f),
        // Hydrogen: orange, strongly turbulent, shock diamonds.
        new(2.2f, -0.5f, 1.0f, 1.0f, 1.8f, 5f, 9f, 1.0f),
        // Atmospheric: faint grey jet haze, widening, short.
        new(0.7f, 0.4f, 1.0f, 0f, 0.5f, 0.8f, 2f, 0.8f),
        // Modded colours.
        new(2.0f, -0.5f, 0.9f, 0.5f, 2.2f, 4f, 9f, 1.0f),
    ];

    private sealed class State
    {
        public MyThrustFlameAnimator.FlameInfo[] Flames = [];
        public Jet[] Jets = [];             // Flames as drawn (block-local): adjacent ion nozzles merged into one wide jet
        public float GridScale = 1f;
        public Vector4 IdleColor;
        public Vector4 FullColor;
        public float FlameLengthScale = 1f;
        public MyStringId FlameLengthMaterial;
        public MyStringId FlamePointMaterial;
        public Vector3D LightPosition;

        public float Strength = -1f;        // last value from the game (-1 = flames disabled)
        public float SmoothedStrength;      // follows Strength with a ~120 ms time constant (no 25 ms jumps)
        public double LastUpdate = -1;
        public float Scroll;                // noise offset along the flame (cells, wraps at 4096 = 4 noise periods)
        public float FlickerTime;           // position in the flicker noise (wraps at 1024)
        public Kind Kind = Kind.Other;
        public bool KindValid;
        public Vector4 CurrentColor;        // linear flame colour of this frame (lights)
        public float LightLength;           // stock flame length of this frame in nozzle radii (lights)
    }

    private struct Jet
    {
        public Vector3 Position;
        public Vector3 Direction;
        public Vector3 Side;    // direction of Extent.X (zero: any)
        public float Radius;
        public Vector2 Extent;  // half extents beyond the radius along Side and Direction x Side
    }

    private readonly Dictionary<uint, State> states = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Random random = new();

    // Seconds since the renderer started, wrapped hourly (float precision for the shader's advected noise).
    public float Time => (float)(clock.Elapsed.TotalSeconds % 3600.0);

    // VULKAN_THRUSTERS_FORCE=<0..1>: every thruster at that thrust (1 = full). Parked ships are at 0, so check the look at
    // 0 and ~0.3 too, not only at full thrust.
    private static readonly float ForcedStrength =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_THRUSTERS_FORCE"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var forced) ? Math.Clamp(forced, 0f, 1f) : -1f;

    // Plume length at zero thrust in nozzle radii (stock's idle sprite is a blob of one radius, visible from every side).
    private const float IdleLength = 1.8f;

    // VULKAN_THRUSTER_SCALE=<x>: multiplies plume intensity and glow (look tuning).
    private static readonly float IntensityScale =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_THRUSTER_SCALE"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var thrusterScale) ? thrusterScale : 1f;

    public void Process(MyRenderMessageUpdateComponent message)
    {
        if (message.Type == MyRenderMessageUpdateComponent.UpdateType.Delete)
        {
            if (message.Data?.ComponentType == typeof(MyThrustFlameAnimator))
                states.Remove(message.ID);
            return;
        }

        if (message.Data is FlameData flameData)
        {
            var state = Get(message.ID);
            state.GridScale = flameData.GridScale;
            state.IdleColor = flameData.IdleColor;
            state.FullColor = flameData.FullColor;
            state.FlameLengthScale = flameData.FlameLengthScale;
            state.LightPosition = flameData.LightPosition;
            state.FlameLengthMaterial = flameData.FlameLengthMaterial;
            state.FlamePointMaterial = flameData.FlamePointMaterial;
            state.Flames = new MyThrustFlameAnimator.FlameInfo[flameData.Flames.Count];
            for (var i = 0; i < state.Flames.Length; i++)
                state.Flames[i] = flameData.Flames[i];
            state.KindValid = false;
        }
        else if (message.Data is FloatData floatData &&
                 message.Data.ComponentType == typeof(MyThrustFlameAnimator))
        {
            var state = Get(message.ID);
            state.Strength = floatData.Float;
        }
    }

    public void Remove(uint id) => states.Remove(id);

    // The jets to draw. Wide ion thrusters list every nozzle as its own flame (the modular one: six overlapping in a row
    // plus four corners); those that touch become one wide jet with a rounded-rectangle cross-section.
    private static Jet[] BuildJets(MyThrustFlameAnimator.FlameInfo[] flames, Kind kind)
    {
        var jets = new List<Jet>(flames.Length);
        var used = new bool[flames.Length];
        var group = new List<int>();
        for (var i = 0; i < flames.Length; i++)
        {
            if (used[i])
                continue;
            used[i] = true;
            group.Clear();
            group.Add(i);
            var direction = flames[i].Direction;
            if (kind == Kind.Ion && direction.LengthSquared() > 1e-8f)
            {
                direction.Normalize();
                for (var g = 0; g < group.Count; g++) // grows while neighbours are found
                for (var j = 0; j < flames.Length; j++)
                {
                    if (used[j] || flames[j].Direction.LengthSquared() < 1e-8f ||
                        Vector3.Dot(Vector3.Normalize(flames[j].Direction), direction) < 0.98f)
                        continue;
                    var from = flames[group[g]];
                    if (Vector3.Distance(flames[j].Position, from.Position) > (flames[j].Radius + from.Radius) * 1.3f)
                        continue;
                    used[j] = true;
                    group.Add(j);
                }
            }
            if (group.Count == 1)
            {
                jets.Add(new Jet { Position = flames[i].Position, Direction = flames[i].Direction, Radius = flames[i].Radius });
                continue;
            }

            var radius = 0f;
            var center = Vector3.Zero;
            foreach (var index in group)
            {
                radius = Math.Max(radius, flames[index].Radius);
                center += flames[index].Position;
            }
            center /= group.Count;
            // The long axis: towards the farthest of the big nozzles, perpendicular to the exhaust.
            var side = Vector3.Zero;
            foreach (var index in group)
            {
                var offset = flames[index].Position - center;
                offset -= direction * Vector3.Dot(offset, direction);
                if (flames[index].Radius > radius * 0.6f && offset.LengthSquared() > side.LengthSquared())
                    side = offset;
            }
            if (side.LengthSquared() < 1e-6f)
                side = Vector3.CalculatePerpendicularVector(direction);
            side.Normalize();
            var across = Vector3.Cross(direction, side);
            float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
            foreach (var index in group)
            {
                var offset = flames[index].Position - center;
                float x = Vector3.Dot(offset, side), y = Vector3.Dot(offset, across), r = flames[index].Radius;
                minX = Math.Min(minX, x - r);
                maxX = Math.Max(maxX, x + r);
                minY = Math.Min(minY, y - r);
                maxY = Math.Max(maxY, y + r);
            }
            jets.Add(new Jet
            {
                Position = center + side * ((minX + maxX) * 0.5f) + across * ((minY + maxY) * 0.5f),
                Direction = direction,
                Side = side,
                Radius = radius,
                Extent = new Vector2(Math.Max((maxX - minX) * 0.5f - radius, 0f), Math.Max((maxY - minY) * 0.5f - radius, 0f)),
            });
        }
        return jets.ToArray();
    }

    private static void UpdateKind(State state)
    {
        if (state.KindValid)
            return;
        state.Kind = Classify(state.FullColor);
        state.Jets = BuildJets(state.Flames, state.Kind);
        state.KindValid = true;
    }

    // Reused every frame (no per-frame allocation); valid until the next call.
    private readonly List<GpuLight> lightResult = new();

    // One key per entry of BuildLights (stable per thruster: ray-traced light shadows keep their slot).
    public readonly List<ulong> LightKeys = new();

    public List<GpuLight> BuildLights(Vector3D cameraPosition, SceneActors actors)
    {
        var result = lightResult;
        result.Clear();
        LightKeys.Clear();
        foreach (var pair in states)
        {
            var state = pair.Value;
            if ((ForcedStrength < 0f && state.Strength < 0f) || state.Flames.Length == 0)
                continue;
            var actor = actors.Find(pair.Key);
            if (actor == null)
                continue;

            UpdateKind(state);
            var flame = state.Jets[0];
            var radius = flame.Radius * state.GridScale;
            var length = state.LightLength * radius;
            var world = actors.GetWorldMatrix(actor);
            // In the flame, clear of the nozzle (its walls would shadow everything). FlameData.LightPosition is relative to
            // the grid, not to the block: applied to the block's matrix it put the light somewhere inside or beside the ship.
            var direction = Vector3.TransformNormal(flame.Direction, world);
            if (direction.LengthSquared() > 1e-12f)
                direction.Normalize();
            var position = Vector3D.TransformNormal((Vector3D)flame.Position, world) + world.Translation +
                           (Vector3D)direction * (radius * 0.8f + length * 0.25f);
            LightKeys.Add(0x7400_0000_0000_0000ul | pair.Key);
            // Stock LIGHT_INTENSITY_BASE / _LENGTH, times the mean of its 0.74..1 jitter.
            var intensity = (14f + state.LightLength * 4.5f) * 0.87f;
            var color = state.CurrentColor * intensity;
            result.Add(new GpuLight
            {
                PositionRange = new Vector4((Vector3)(position - cameraPosition), radius * 2f + length),
                ColorFalloff = new Vector4(color.X, color.Y, color.Z, SceneLights.ConvertFalloff(0.5f)),
                Params = new Vector4(1f, 3.14f, 0f, 0f),
            });
        }

        return result;
    }

    private long lastDebugLog;
    private int debugRecords;
    private int debugFound;

    // Builds this frame's plume and nozzle-glow instances relative to the given camera (main view or a probe face).
    public void Append(ThrusterPass pass, CameraState camera, SceneActors actors)
    {
        var logThisFrame = BillboardPass.DebugThrusters && Environment.TickCount64 - lastDebugLog > 5000;
        if (logThisFrame)
        {
            lastDebugLog = Environment.TickCount64;
            debugRecords = debugFound = 0;
        }

        var now = clock.Elapsed.TotalSeconds;
        var time = Time;
        var cameraPosition = camera.Position;
        var debugFlag = BillboardPass.DebugThrusters ? ThrusterPass.FlagDebug : 0u;

        foreach (var pair in states)
        {
            var state = pair.Value;
            var strength = ForcedStrength >= 0f ? ForcedStrength : state.Strength;
            // Stock keeps the animator running at zero strength: the plume disappears but the nozzle glow stays
            // (idle colour) until the component is disabled (-1).
            if (strength < 0f || state.Flames.Length == 0)
                continue;

            var actor = actors.Find(pair.Key);
            if (actor == null)
                continue;

            // Smooth the thrust (the game updates it at 10 Hz in steps): first-order lag, 120 ms time constant,
            // advanced once per render frame (the probe faces reuse the main view's value).
            if (state.LastUpdate < 0)
            {
                state.SmoothedStrength = Math.Clamp(strength, 0f, 1f);
                state.LastUpdate = now;
                state.Scroll = (float)(random.NextDouble() * 4096.0);
                state.FlickerTime = (float)(random.NextDouble() * 1024.0);
            }
            else
            {
                // Every frame: a minimum step made the animation advance only every second frame above 80 fps.
                var dt = (float)Math.Min(now - state.LastUpdate, 0.25);
                state.LastUpdate = now;
                var k = 1f - MathF.Exp(-dt / 0.12f);
                state.SmoothedStrength += (Math.Clamp(strength, 0f, 1f) - state.SmoothedStrength) * k;
                // Integrated, not time x speed: a throttle change alters the speed, never the position.
                state.Scroll = (state.Scroll + dt * MathHelper.Lerp(2.6f, 15f, state.SmoothedStrength)) % 4096f;
                state.FlickerTime = (state.FlickerTime + dt * MathHelper.Lerp(5f, 14f, state.SmoothedStrength)) % 1024f;
            }
            var thrust = state.SmoothedStrength;

            UpdateKind(state);
            var preset = Presets[(int)state.Kind];

            // Stock colour: idle -> full over strength / MAX_THRUST, then linear; times the material colour.
            var flameColor = Vector4.Lerp(state.IdleColor, state.FullColor,
                Math.Clamp(thrust / Math.Max(MyConstants.MAX_THRUST, 1e-5f), 0f, 1f)).ToLinearRGB();
            var material = MyTransparentMaterials.GetMaterial(state.FlameLengthMaterial);
            var materialColor = material?.Color ?? Vector4.One;
            var linear = new Vector3(flameColor.X * materialColor.X, flameColor.Y * materialColor.Y,
                flameColor.Z * materialColor.Z);
            state.CurrentColor = new Vector4(linear, 1f);

            // Irregular flicker (two octaves of 1D noise; plain sines visibly looped every ~0.6 s), calmer at full thrust.
            var flicker = FlickerNoise(state.FlickerTime) * 0.7f + FlickerNoise(state.FlickerTime * 2f + 37.5f) * 0.3f - 0.5f;
            if (state.Kind == Kind.Ion)
                flicker *= 0.12f; // steady plasma
            var breathe = 1f + flicker * MathHelper.Lerp(0.5f, 0.16f, thrust);
            // Stock visible extent: strength x 10 x FlameLengthScale radii, drawn from -0.25 to +0.75 of that. The curve
            // starts at a short idle flame and rises faster than linear, so hovering / cruising thrust is readable.
            var fullLength = 10f * state.FlameLengthScale * 0.75f * preset.LengthScale;
            var lengthRadii = (IdleLength + Math.Max(fullLength - IdleLength, 0f) * MathF.Pow(thrust, 0.75f)) * breathe;
            state.LightLength = thrust * 10f * state.FlameLengthScale * 0.95f;

            var intensity = preset.Intensity * (0.6f + 0.4f * MathF.Sqrt(thrust)) * (1f + 0.35f * flicker) * IntensityScale;
            var peakChannel = Math.Max(linear.X, Math.Max(linear.Y, linear.Z));
            var emission = peakChannel > 1e-5f ? linear * (intensity / peakChannel) : Vector3.Zero;
            var glow = MathHelper.Lerp(preset.GlowIdle, preset.GlowFull, thrust) * (1f + 0.5f * flicker) * IntensityScale;

            var world = actors.GetWorldMatrix(actor);
            var record = pass.ActorRecord?.Invoke(pair.Key) ?? -1;
            var recordPlusOne = record >= 0 ? (uint)(record + 1) : 0u;
            if (logThisFrame)
            {
                debugRecords++;
                if (record >= 0)
                    debugFound++;
            }

            var blockUp = Vector3.Normalize(Vector3.TransformNormal(Vector3.Up, world));
            var blockRight = Vector3.Normalize(Vector3.TransformNormal(Vector3.Right, world));

            foreach (var flame in state.Jets)
            {
                var position = Vector3D.TransformNormal((Vector3D)flame.Position, world) + world.Translation;
                var direction = Vector3.TransformNormal(flame.Direction, world);
                if (direction.LengthSquared() < 1e-12f)
                    continue;
                direction.Normalize();

                var radius = flame.Radius * state.GridScale;
                if (radius <= 0f)
                    continue;

                var relative = (Vector3)(position - cameraPosition);
                var distance = relative.Length();
                // Below ~0.03 px of nozzle radius at 1080p/70 degrees there is nothing left to draw.
                if (distance > 3000f || radius < distance * 3e-5f)
                    continue;

                // Stable perpendicular frame: the long axis of a wide jet, else the block's up (or right when the flame is
                // along up).
                var wide = flame.Side.LengthSquared() > 0f;
                var up = wide ? Vector3.Normalize(Vector3.TransformNormal(flame.Side, world)) : blockUp;
                var extent = new Vector4(flame.Extent.X * state.GridScale, flame.Extent.Y * state.GridScale, 0f, 0f);
                var side = up - direction * Vector3.Dot(up, direction);
                if (side.LengthSquared() < 1e-4f)
                    side = blockRight - direction * Vector3.Dot(blockRight, direction);
                if (side.LengthSquared() < 1e-6f)
                    side = Vector3.CalculatePerpendicularVector(direction);
                side.Normalize();

                if (logThisFrame)
                    RenderLog.Info($"Thruster {pair.Key} flame at {position} direction {direction} (camera distance {distance:F1} m) radius {radius:F2} " +
                                   $"thrust {thrust:F2} kind {state.Kind} length {lengthRadii * radius:F1} m actor {actor.Model}");

                var length = lengthRadii * radius;
                if (length > 0.15f * radius)
                {
                    pass.Add(new ThrusterPass.Instance
                    {
                        Origin = new Vector4(relative, radius),
                        Direction = new Vector4(direction, length),
                        Side = new Vector4(side, state.Scroll),
                        Color = new Vector4(emission, thrust),
                        Shape = new Vector4(preset.Flare, preset.Turbulence, preset.Mach, preset.Kappa),
                        Kind = (uint)state.Kind,
                        Flags = debugFlag,
                        // A burning flame reaches past the hull that hides its block; the shader clips it against the
                        // scene depth per pixel. Only the idle stub follows the block's occlusion result.
                        Record = thrust > 0.02f ? 0u : recordPlusOne,
                        Glow = glow,
                        Extent = extent,
                    });
                }

                pass.Add(new ThrusterPass.Instance
                {
                    Origin = new Vector4(relative, radius),
                    Direction = new Vector4(direction, length),
                    Side = new Vector4(side, state.Scroll),
                    Color = new Vector4(emission, thrust),
                    Shape = new Vector4(preset.Flare, preset.Turbulence, preset.Mach, preset.Kappa),
                    Kind = (uint)state.Kind,
                    Flags = ThrusterPass.FlagDisc | debugFlag,
                    Record = recordPlusOne,
                    Glow = glow,
                    Extent = extent,
                });
            }
        }

        if (logThisFrame && debugRecords > 0)
            RenderLog.Info($"Thruster records: {debugFound}/{debugRecords} found, occlusion visibility 0x{pass.OcclusionVisibility:x}");
    }

    // 1D value noise 0..1 with a period of 1024 (smooth, aperiodic to the eye).
    private static float FlickerNoise(float x)
    {
        static float Hash(int i)
        {
            var h = (uint)(i & 1023) * 0x9E3779B9u;
            h ^= h >> 15;
            h *= 0x85EBCA6Bu;
            h ^= h >> 13;
            return (h & 0xFFFFFF) / 16777216f;
        }
        var floor = MathF.Floor(x);
        var f = x - floor;
        f = f * f * (3f - 2f * f);
        return MathHelper.Lerp(Hash((int)floor), Hash((int)floor + 1), f);
    }

    // Thruster type is not part of the render data; stock colours are ion (0.27, 0.41, 0.65), hydrogen (1, 0.75, 0.2)
    // and atmospheric (0.3, 0.3, 0.3). Mods get the closest look by hue/saturation.
    private static Kind Classify(Vector4 fullColor)
    {
        var r = fullColor.X;
        var g = fullColor.Y;
        var b = fullColor.Z;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var saturation = max > 1e-4f ? (max - min) / max : 0f;
        if (saturation < 0.12f)
            return Kind.Atmospheric;
        if (b > r * 1.15f && b >= g)
            return Kind.Ion;
        if (r > b * 1.5f && saturation > 0.3f)
            return Kind.Hydrogen;
        return Kind.Other;
    }

    private State Get(uint id)
    {
        if (!states.TryGetValue(id, out var state))
        {
            state = new State();
            states[id] = state;
        }

        return state;
    }
}
