using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Textures;
using ClientPlugin.Render.Vulkan;
using VRageMath;
using VRageRender.Messages;

using LightCandidate = (float Distance, ClientPlugin.Render.Scene.GpuLight Light, bool CastShadows, bool RtShadow, ulong Key);

namespace ClientPlugin.Render.Scene;

// Must match Shaders/Common/Environment.slang (80 bytes)
[StructLayout(LayoutKind.Sequential)]
internal struct GpuLight
{
    public Vector4 PositionRange; // xyz: camera-relative position, w: range
    public Vector4 ColorFalloff;  // rgb: linear color (intensity included), w: falloff
    public Vector4 Params;        // x: gloss factor, y: diffuse factor, z: aperture cos, w: 1 = spot
    public Vector4 Direction;     // xyz: spot direction
    public Vector4 Mask;          // xyz: spot up, w: reflector texture slot + 1 (0: none, hard cone)
}

// Dynamic lights from CreateRenderLight/UpdateRenderLight. The game's light component sends the
// linear color with intensity already multiplied in; falloff is converted with the same formula as
// MyLightComponent.
// Two tiers, ordered by apparent size (distance / range; lights that cannot reach the view count as three times farther):
// the first PrimaryLights keep a stable slot and everything that stores 64 light bits (ray-traced shadows, the per-draw
// masks, volumetrics, reflections); the others, up to MaxLights, are only shaded through the light clusters, without
// ray-traced shadows, and only when they can reach the view. Their number costs little, only overlap per pixel does
// (warships have 400+ thrusters and a dark one is noticed: user, 2026-12-17).
internal sealed class SceneLights
{
    public const int PrimaryLights = 64;
    public const int MaxLights = 1024; // LightClusters.slang / Lighting.slang: 32 mask words
    private const float SmallestLight = 6e-4f; // range / distance: about one pixel at 4K
    // VULKAN_MAX_LIGHTS=<n>: A/B (64 = the primary tier only).
    private static readonly int LightLimit =
        int.TryParse(Environment.GetEnvironmentVariable("VULKAN_MAX_LIGHTS"), out var limit)
            ? Math.Clamp(limit, 1, MaxLights) : MaxLights;

    private readonly Dictionary<uint, UpdateRenderLightData> lights = new();
    private readonly Dictionary<uint, uint> parents = new();

    public int LastCount { get; private set; }

    // Reflector masks of spot lights (set once the texture cache exists).
    public TextureCache Textures { get; set; }

    private List<LightCandidate> candidates = new();
    private List<LightCandidate> sortedScratch = new();
    private float[] sortKeys = new float[256];
    private int[] sortOrder = new int[256];

    // Ray-traced light shadows: every shadow-casting light within RtLightRange gets a stable slot (its index in the uploaded
    // light array, kept while the light stays among the nearest MaxLights) and a bit in the per-pixel light mask
    // (Scene/RtShadowMask.slang writes bit = 1 lit / 0 blocked for every light that reaches the pixel; the next frame's
    // forward pass reads it at the reprojected texel). RtTraceBits: slots traced this frame; RtReadBits: slots whose light
    // kept its slot since last frame (their previous-frame bits are valid). A light the previous frame did not trace
    // (new, or beyond the nearest MaxLights) is unshadowed for one frame instead of reading another light's bits.
    // Slots are stable so a light never changes shadow state just because the camera moved and the distance order changed.
    public const float RtLightRange = 50f;

    // Set by the renderer before Build: last frame's forward pass read the ray-traced light mask (RT shadows >= Medium).
    public bool RtLightShadowsActive { get; set; }

    // Point lights cast ray-traced shadows like spot lights (stock has none for them; ray tracing is the point of this renderer).
    // Curved meshes self-shadow on their facets at grazing angles: RtShadowMask.slang skips hits in the surface's own tangent
    // plane (Lighting.slang rtOccludedSkipSelf). VULKAN_RT_POINT_SHADOWS=0 turns point-light shadows off for A/B.
    private static readonly bool PointLightShadows = Environment.GetEnvironmentVariable("VULKAN_RT_POINT_SHADOWS") != "0";
    public ulong RtTraceBits { get; private set; }
    public ulong RtReadBits { get; private set; }
    public int ShadowCastingCandidates { get; private set; }
    public float FarthestUsedDistance { get; private set; }
    public int UsedLights { get; private set; }
    public int CandidateCount => candidates.Count; // all lights within the effects distance (before the MaxLights cut)
    private readonly ulong[] slotKeys = new ulong[PrimaryLights];
    private readonly ulong[] newSlotKeys = new ulong[PrimaryLights];
    private readonly bool[] slotKept = new bool[PrimaryLights];
    private int[] candidateSlot = new int[256];

    public void Create(uint id) => lights.TryAdd(id, default);

    public void SetParent(uint id, uint parentId) => parents[id] = parentId;

    public void Remove(uint id)
    {
        lights.Remove(id);
        parents.Remove(id);
    }

    public void Update(UpdateRenderLightData data) => lights[data.ID] = data;

    // Stock MyRenderComponentCharacter.InitLight hard-codes this mask for the suit (helmet) lamps; no other stock
    // light uses the .png (the spectator light uses the .dds), so it identifies them for the Suit lamps slider.
    private const string SuitLampTexture = "Textures\\Lights\\dual_reflector_2.png";

    private static bool IsSuitLamp(string texture) =>
        texture != null && string.Equals(texture, SuitLampTexture, StringComparison.OrdinalIgnoreCase);

    // Stock MyLightComponent: the spot's ReflectorTexture (MyFileTextureEnum.CUSTOM, file format as-is) masks the
    // cone. Loaded in the background; until it is ready the light keeps the plain (hard) cone.
    private float ReflectorSlot(string texture)
    {
        if (string.IsNullOrEmpty(texture) || Textures == null)
            return 0f;
        var entry = Textures.Get(texture, false, TextureCache.TextureKind.Data);
        return entry != null && entry.Status == TextureCache.State.Ready ? entry.Slot + 1f : 0f;
    }

    // spotShadows: the nearest spot lights with CastShadows get a shadow map (direction.w = map slot + 1).
    private SceneActors lastActors;
    private Vector3D lastCamera;

    public (ulong Address, uint Count) Build(GpuContext context, Vector3D cameraPosition, SceneActors actors,
        float maxDistance, IReadOnlyList<GpuLight> extra = null, SpotShadowMaps spotShadows = null,
        IReadOnlyList<ulong> extraKeys = null, // stable keys of the first extra lights (they cast ray-traced shadows)
        CameraState camera = null)
    {
        SetView(camera);
        var statEntry = BuildStats ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        lastActors = actors;
        lastCamera = cameraPosition;
        var statT0 = BuildStats ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        statEntryTicks = statEntry;
        var candidates = this.candidates; // reused every frame (no per-frame allocation)
        candidates.Clear();
        if (extra != null)
        {
            for (var i = 0; i < extra.Count; i++)
            {
                var light = extra[i];
                var distance = new Vector3(light.PositionRange.X, light.PositionRange.Y, light.PositionRange.Z).Length();
                if (distance <= maxDistance)
                {
                    var key = extraKeys != null && i < extraKeys.Count ? extraKeys[i] : 0ul;
                    candidates.Add((distance, light, false, key != 0ul && PointLightShadows, key));
                }
            }
        }
        var suitScale = Config.Current.SuitLightScale;
        foreach (var data in lights.Values)
        {
            var forward = data.SpotLight.Direction;
            if (forward.LengthSquared() < 1e-8f)
                forward = -Vector3.Forward;

            // The parent's world matrix is looked up once; "has a parent" decides the transforms (it used to compare the
            // 16-double matrix against identity three more times per light and frame).
            var parentWorld = MatrixD.Identity;
            var hasParent = false;
            if (parents.TryGetValue(data.ID, out var parentId) && parentId != 0)
            {
                var parent = actors.Find(parentId);
                if (parent != null)
                {
                    parentWorld = actors.GetWorldMatrix(parent);
                    hasParent = true;
                }
            }

            var pointLocal = data.Position + (Vector3D)forward * data.PointOffset;
            var pointPosition = hasParent ? Vector3D.Transform(pointLocal, parentWorld) : pointLocal;
            var spotPosition = hasParent ? Vector3D.Transform(data.Position, parentWorld) : data.Position;
            var pointDistance = (float)(pointPosition - cameraPosition).Length();
            var spotDistance = (float)(spotPosition - cameraPosition).Length();
            if (pointDistance > maxDistance && spotDistance > maxDistance)
                continue;

            var spotDirection = hasParent ? Vector3.TransformNormal(forward, parentWorld) : forward;
            var up = data.SpotLight.Up;
            if (up.LengthSquared() < 1e-8f)
                up = Vector3.Up;
            var spotUp = hasParent ? Vector3.TransformNormal(up, parentWorld) : up;

            if (data.PointLightOn && data.PointLight.Range > 0.01f && pointDistance <= maxDistance)
            {
                var light = data.PointLight;
                candidates.Add((pointDistance, new GpuLight
                {
                    PositionRange = new Vector4((Vector3)(pointPosition - cameraPosition), light.Range),
                    ColorFalloff = new Vector4(light.Color, ConvertFalloff(light.Falloff)),
                    Params = new Vector4(light.GlossFactor, light.DiffuseFactor, 0f, 0f),
                    Direction = Vector4.Zero,
                }, false, data.CastShadows && PointLightShadows, (ulong)data.ID * 2ul + 1ul));
            }

            if (data.SpotLightOn && data.SpotLight.Light.Range > 0.01f && spotDistance <= maxDistance)
            {
                var light = data.SpotLight.Light;
                if (IsSuitLamp(data.ReflectorTexture))
                {
                    light.Color *= suitScale;
                    if (suitScale <= 0f)
                        continue;
                }
                candidates.Add((spotDistance, new GpuLight
                {
                    PositionRange = new Vector4((Vector3)(spotPosition - cameraPosition), light.Range),
                    ColorFalloff = new Vector4(light.Color, ConvertFalloff(light.Falloff)),
                    Params = new Vector4(light.GlossFactor, light.DiffuseFactor,
                        data.SpotLight.ApertureCos, 1f),
                    Direction = new Vector4(spotDirection, 0f),
                    Mask = new Vector4(spotUp, ReflectorSlot(data.ReflectorTexture)),
                }, data.CastShadows, data.CastShadows, (ulong)data.ID * 2ul + 2ul));
            }
        }

        var statT1 = BuildStats ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        SortCandidatesByImportance();
        // The sort swaps the list fields: re-read the (now sorted) list. Keeping the local from above uploaded the unsorted
        // one - the first lights in dictionary order instead of the most important (2026-11-04: only the suit lamps lit the room).
        candidates = this.candidates;
        var selected = candidates.Count;
        var count = AssignSlots(selected);
        FarthestUsedDistance = 0f;
        UsedLights = 0;
        for (var i = 0; i < selected; i++)
        {
            if (candidateSlot[i] < 0)
                continue;
            UsedLights++;
            FarthestUsedDistance = Math.Max(FarthestUsedDistance, candidates[i].Distance);
        }
        LastCount = count;
        if (BuildStats)
        {
            var statT2 = System.Diagnostics.Stopwatch.GetTimestamp();
            statLoop += statT1 - statT0;
            statSortAssign += statT2 - statT1;
            statFrames++;
            if (Environment.TickCount64 - statLog > 5000)
            {
                statLog = Environment.TickCount64;
                double Ms(long t) => t * 1000.0 / System.Diagnostics.Stopwatch.Frequency / Math.Max(statFrames, 1);
                RenderLog.Info($"Scene lights CPU (avg ms over {statFrames} frames): {lights.Count} lights -> " +
                               $"{candidates.Count} candidates; gather {Ms(statLoop):F3}, sort+slots {Ms(statSortAssign):F3}, " +
                               $"output (previous window) {Ms(statOutput):F3}, whole Build (previous window) {Ms(statTotal):F3}");
                statLoop = statSortAssign = statOutput = statTotal = 0;
                statFrames = 0;
            }
        }
        if (count == 0)
        {
            ProbeLights = (0, 0);
            return (0, 0);
        }

        var statT3 = BuildStats ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        // Built in a CPU-side buffer and copied to the mapped upload memory once: that memory is device-local and
        // write-combined, and the cap check / probe copy below used to READ it back (2026-12-17: ~0.6 ms of the
        // render thread per frame for 64 lights).
        var output = outputLights.AsSpan(0, count);
        output.Clear(); // slots of lights that left the nearest set stay empty (range 0: skipped by every light loop)
        for (var i = 0; i < selected; i++)
        {
            if (candidateSlot[i] < 0)
                continue; // cannot reach the view, or beyond the limit
            var light = candidates[i].Light;
            // A spot whose ray-traced shadow is readable this frame (RT shadows Medium+, light within RtLightRange and
            // its mask slot kept) never samples its shadow map (Common/Lighting.slang: !rtTraced): do not render one.
            // Measured 2026-12-17: spot-shadows 0.32 ms at the user's view with RT light shadows on.
            var rayTraced = RtLightShadowsActive && i < PrimaryLights && (RtReadBits >> candidateSlot[i] & 1ul) != 0;
            if (spotShadows != null && candidates[i].CastShadows && !rayTraced)
            {
                light.Direction.W = spotShadows.Assign(new Vector3(light.PositionRange.X, light.PositionRange.Y,
                        light.PositionRange.Z), new Vector3(light.Direction.X, light.Direction.Y, light.Direction.Z),
                    new Vector3(light.Mask.X, light.Mask.Y, light.Mask.Z), light.Params.Z, light.PositionRange.W);
            }
            output[candidateSlot[i]] = light;
        }

        var allocation = Upload(context, output);
        if (BuildStats)
            statOutput += System.Diagnostics.Stopwatch.GetTimestamp() - statT3;
        // Reflection-probe faces see the same lights, but the probe's last mip is the diffuse ambient of every opaque
        // pixel (Common/Lighting.slang ambientFloor). Effect lights (stock firework particle lights: intensity 350-500,
        // range 160 m for 2.5 s; thruster glow) lit the probe to ~100 radiance and washed the whole screen out. Stock
        // renders its probe without point lights at all; we keep lamp blocks (peak <= ~10) in reflections and clamp the
        // outliers. Copy only when a light exceeds the cap.
        var needsCap = false;
        foreach (ref readonly var light in output)
            needsCap |= MathF.Max(light.ColorFalloff.X, MathF.Max(light.ColorFalloff.Y, light.ColorFalloff.Z)) > ProbeLampMax;
        if (!needsCap)
        {
            ProbeLights = (allocation, (uint)count);
        }
        else
        {
            var probeOutput = probeLights.AsSpan(0, count);
            output.CopyTo(probeOutput);
            foreach (ref var light in probeOutput)
            {
                var peak = MathF.Max(light.ColorFalloff.X, MathF.Max(light.ColorFalloff.Y, light.ColorFalloff.Z));
                if (peak <= ProbeLampMax)
                    continue;
                var scale = ProbeLampMax / peak;
                light.ColorFalloff = new Vector4(light.ColorFalloff.X * scale, light.ColorFalloff.Y * scale,
                    light.ColorFalloff.Z * scale, light.ColorFalloff.W);
            }
            ProbeLights = (Upload(context, probeOutput), (uint)count);
            if (DebugProbeCap && Environment.TickCount64 - lastProbeCapLog > 1000)
            {
                lastProbeCapLog = Environment.TickCount64;
                var peak = 0f;
                foreach (ref readonly var light in output)
                    peak = MathF.Max(peak, MathF.Max(light.ColorFalloff.X, MathF.Max(light.ColorFalloff.Y, light.ColorFalloff.Z)));
                RenderLog.Info($"Probe light cap: brightest light peak {peak:F0} clamped to {ProbeLampMax} for the probe faces");
            }
        }
        if (BuildStats)
            statTotal += System.Diagnostics.Stopwatch.GetTimestamp() - statEntryTicks;
        return (allocation, (uint)count);
    }

    private long statEntryTicks, statTotal;
    private static readonly bool DebugProbeCap = Environment.GetEnvironmentVariable("VULKAN_DEBUG_LIGHTS") == "1";
    // VULKAN_CPU_PROFILE=1: Build's CPU split.
    private static readonly bool BuildStats = Environment.GetEnvironmentVariable("VULKAN_CPU_PROFILE") == "1";
    private long statLoop, statSortAssign, statOutput, statLog;
    private int statFrames;
    private long lastProbeCapLog;

    // Peak linear radiance (colour x intensity) of a light as seen by the reflection-probe faces.
    public const float ProbeLampMax = 10f;

    // This frame's light list for the probe faces (same slots; effect lights clamped to ProbeLampMax).
    public (ulong Address, uint Count) ProbeLights { get; private set; }

    // The light records, directly followed by their positionRange alone (Lighting.slang lightSpheres): the range tests of
    // the clusters and of every shaded pixel read 16-byte entries instead of one cache line per light.
    private static ulong Upload(GpuContext context, Span<GpuLight> source)
    {
        const int vectorsPerLight = 5; // sizeof(GpuLight) / 16
        var allocation = context.Transient.Allocate<Vector4>(source.Length * (vectorsPerLight + 1));
        var target = allocation.AsSpan<Vector4>(source.Length * (vectorsPerLight + 1));
        System.Runtime.InteropServices.MemoryMarshal.Cast<GpuLight, Vector4>(source).CopyTo(target);
        for (var i = 0; i < source.Length; i++)
            target[source.Length * vectorsPerLight + i] = source[i].PositionRange;
        return allocation.Address;
    }

    private readonly GpuLight[] outputLights = new GpuLight[MaxLights];
    private readonly GpuLight[] probeLights = new GpuLight[MaxLights];
    private Vector3 viewForward;
    private float viewCos, viewSin; // half angle of the cone around the view frustum
    private bool viewValid;

    private void SetView(CameraState camera)
    {
        viewValid = camera != null && camera.FovH > 0.01f && camera.FovV > 0.01f;
        if (!viewValid)
            return;
        var view = camera.ViewAt0;
        viewForward = Vector3.Normalize(new Vector3(-view.M13, -view.M23, -view.M33));
        float tanH = MathF.Tan(camera.FovH * 0.5f), tanV = MathF.Tan(camera.FovV * 0.5f);
        var tan = MathF.Sqrt(tanH * tanH + tanV * tanV);
        viewCos = 1f / MathF.Sqrt(1f + tan * tan);
        viewSin = tan * viewCos;
    }

    // Small = important. The margin around the view lets a light get its slot (and its first ray-traced shadow) shortly
    // before it turns into view. Lights out of view still matter for reflections, so they are only ranked lower.
    private float Importance(in LightCandidate candidate)
    {
        var sphere = candidate.Light.PositionRange;
        var key = candidate.Distance / Math.Max(sphere.W, 0.5f);
        return OutsideView(candidate) ? key * 3f : key;
    }

    private bool OutsideView(in LightCandidate candidate)
    {
        var sphere = candidate.Light.PositionRange;
        if (!viewValid || candidate.Distance <= sphere.W)
            return false;
        var along = sphere.X * viewForward.X + sphere.Y * viewForward.Y + sphere.Z * viewForward.Z;
        var across = MathF.Sqrt(Math.Max(candidate.Distance * candidate.Distance - along * along, 0f));
        return across * viewCos - along * viewSin > sphere.W * 1.1f + 2f;
    }

    // Sorts the candidates by importance through a float key array (Array.Sort on primitive keys) and one permutation
    // copy, instead of a delegate comparison that moves ~100-byte tuples through every swap.
    private void SortCandidatesByImportance()
    {
        var n = candidates.Count;
        if (n < 2)
            return;
        if (sortKeys.Length < n)
        {
            sortKeys = new float[n * 2];
            sortOrder = new int[n * 2];
        }
        var source = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(candidates);
        for (var i = 0; i < n; i++)
        {
            sortKeys[i] = Importance(source[i]);
            sortOrder[i] = i;
        }
        Array.Sort(sortKeys, sortOrder, 0, n);
        sortedScratch.Clear();
        for (var i = 0; i < n; i++)
            sortedScratch.Add(source[sortOrder[i]]);
        (candidates, sortedScratch) = (sortedScratch, candidates);
    }

    // VULKAN_DEBUG_RT=1 log: the nearest lights (distance, spot/point, CastShadows, range, colour, RT channel).
    public string DescribeNearest(int max)
    {
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < candidates.Count && i < max; i++)
        {
            var c = candidates[i];
            var channel = i < candidateSlot.Length ? candidateSlot[i] : -1;
            text.Append($"\n  #{i} {c.Distance:F1} m {(c.Light.Params.W > 0.5f ? "spot" : "point")} " +
                        $"shadows {c.RtShadow} range {c.Light.PositionRange.W:F1} at ({c.Light.PositionRange.X:F1}," +
                        $"{c.Light.PositionRange.Y:F1},{c.Light.PositionRange.Z:F1}) colour ({c.Light.ColorFalloff.X:F2}," +
                        $"{c.Light.ColorFalloff.Y:F2},{c.Light.ColorFalloff.Z:F2}) slot {channel} traced {channel is >= 0 and < PrimaryLights && (RtTraceBits >> channel & 1ul) != 0}");
            var id = (uint)((c.Key - 1) / 2);
            if (c.Key != 0 && lights.TryGetValue(id, out var data))
            {
                parents.TryGetValue(id, out var parentId);
                var parent = parentId != 0 ? lastActors?.Find(parentId) : null;
                var parentWorld = parent != null ? lastActors.GetWorldMatrix(parent) : MatrixD.Identity;
                text.Append($"\n     id {id} local ({data.Position.X:F2},{data.Position.Y:F2},{data.Position.Z:F2}) " +
                            $"offset {data.PointOffset:F2} dir ({data.SpotLight.Direction.X:F2}," +
                            $"{data.SpotLight.Direction.Y:F2},{data.SpotLight.Direction.Z:F2}) parent {parentId} " +
                            $"found {parent != null} model {parent?.Model} parent at ({parentWorld.Translation.X:F1}," +
                            $"{parentWorld.Translation.Y:F1},{parentWorld.Translation.Z:F1}) scale " +
                            $"{parentWorld.Right.Length():F2} camera rel parent " +
                            $"({(parentWorld.Translation - lastCamera).X:F1},{(parentWorld.Translation - lastCamera).Y:F1}," +
                            $"{(parentWorld.Translation - lastCamera).Z:F1})");
            }
        }
        return text.ToString();
    }

    public void AddMarkers(DebugDrawPass debugDraw, Vector3D cameraPosition, int max)
    {
        for (var i = 0; i < candidates.Count && i < max; i++)
        {
            var p = candidates[i].Light.PositionRange;
            var traced = i < Math.Min(candidateSlot.Length, PrimaryLights) && (RtTraceBits >> candidateSlot[i] & 1ul) != 0;
            debugDraw.AddMarker(cameraPosition + new Vector3D(p.X, p.Y, p.Z), 0.15f,
                traced ? new Vector4(0.1f, 1f, 0.1f, 1f) : new Vector4(1f, 0.1f, 0.1f, 1f));
        }
    }

    // Gives the first `total` candidates their slots. Primary tier: a light that held a slot last frame keeps it, the others
    // take the lowest free ones. The rest follow in order from slot 64, -1 when they cannot reach the view. Returns the
    // uploaded array length (highest used slot + 1).
    private int AssignSlots(int total)
    {
        if (candidateSlot.Length < total)
            candidateSlot = new int[total * 2];
        var selected = Math.Min(total, Math.Min(PrimaryLights, LightLimit));
        var nextExtra = PrimaryLights;
        for (var i = selected; i < total; i++)
        {
            var light = candidates[i];
            candidateSlot[i] = nextExtra < LightLimit && light.Light.PositionRange.W > light.Distance * SmallestLight &&
                               !OutsideView(light)
                ? nextExtra++ : -1;
        }
        Array.Clear(newSlotKeys);
        Array.Clear(slotKept);
        Span<bool> used = stackalloc bool[PrimaryLights];
        for (var i = 0; i < selected; i++)
        {
            candidateSlot[i] = -1;
            var key = candidates[i].Key;
            if (key == 0)
                continue;
            var slot = Array.IndexOf(slotKeys, key);
            if (slot < 0)
                continue;
            candidateSlot[i] = slot;
            used[slot] = true;
            slotKept[slot] = true;
            newSlotKeys[slot] = key;
        }
        var next = 0;
        var count = 0;
        for (var i = 0; i < selected; i++)
        {
            if (candidateSlot[i] < 0)
            {
                while (used[next])
                    next++;
                candidateSlot[i] = next;
                used[next] = true;
                newSlotKeys[next] = candidates[i].Key;
            }
            count = Math.Max(count, candidateSlot[i] + 1);
        }
        Array.Copy(newSlotKeys, slotKeys, PrimaryLights);

        RtTraceBits = 0;
        RtReadBits = 0;
        ShadowCastingCandidates = 0;
        for (var i = 0; i < selected; i++)
        {
            if (!candidates[i].RtShadow || candidates[i].Distance > RtLightRange)
                continue;
            ShadowCastingCandidates++;
            var bit = 1ul << candidateSlot[i];
            RtTraceBits |= bit;
            if (slotKept[candidateSlot[i]])
                RtReadBits |= bit;
        }
        return nextExtra > PrimaryLights ? nextExtra : count;
    }

    // MyLightComponent.UpdateData: falloff = 1 / (0.001 + (falloff / 1.5)^3)
    internal static float ConvertFalloff(float falloff)
    {
        var value = falloff / 1.5f;
        return 1f / (0.001f + value * value * value);
    }
}
