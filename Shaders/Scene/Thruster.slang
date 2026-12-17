// Procedural volumetric thruster exhaust (ion / hydrogen / atmospheric, any grid size).
//
// Each thruster flame is one instance: a camera-relative plume axis (nozzle exit, direction, length) with a nozzle
// radius and a linear HDR flame colour. The vertex shader emits a screen-space bounding quad around the plume's
// bounding cylinder (or around the nozzle glow disc); the fragment shader reconstructs the view ray, clips it to the
// cylinder and to the opaque scene depth and marches it front to back through a turbulent flame: domain-warped 3D
// fractal noise streaming along the axis erodes a tapered body into tongues (idle: lazy and licking, full thrust: tight
// streaks with standing shock diamonds), and the local heat picks a tip -> body -> core colour. The medium absorbs as
// it emits, so the nearest tongues are what one sees (an emission-only integral averages the structure away) and the
// radiance never exceeds the hottest colour, whatever the view angle.
//
// Outputs go to the weighted-blended OIT targets with the shared stock weight (Common/Oit.slang); the probe variant
// adds the emission into the reflection probe's HDR colour.
//
// Positions are camera-relative (metres). Depth is reverse-Z with an infinite far plane (eye depth = near / depth).

import Common.Bindless;
import Common.Environment;
import Common.Oit;

// Must match ClientPlugin/Render/Scene/ThrusterPass.cs (ThrusterInstance, 112 bytes, scalar layout)
struct ThrusterInstance
{
    float4 origin;     // xyz: camera-relative nozzle exit centre, w: nozzle radius r0 (m)
    float4 direction;  // xyz: unit exhaust direction (pointing away from the block), w: plume length L (m), 0 = no plume
    float4 side;       // xyz: unit vector perpendicular to direction (turbulence frame), w: noise scroll (cells, wraps at 4096)
    float4 color;      // rgb: linear radiance of the flame body, w: thrust 0..1
    float4 shape;      // x: tip width - 1 (< 0 tapers), y: turbulence 0..1, z: shock-diamond strength, w: optical density per radius
    uint kind;         // 0 ion, 1 hydrogen, 2 atmospheric, 3 other (sets the core colour mix)
    uint flags;        // 1: nozzle glow disc (instead of the plume), 16: debug (bounding quad shown: magenta / cyan occluded)
    uint record;       // owning actor record + 1 (0 = none): flames of an occluded actor are not drawn
    float glow;        // nozzle glow: linear radiance at the disc centre
    float4 extent;     // xy: half extents (m) of a wide nozzle along side / cross(direction, side), beyond the radius
};

struct PushConstants
{
    ThrusterInstance* instances;
    FrameConstants* frame;
    uint* visibility;    // main view: per actor record visible this frame (occlusion); null = off
    uint count;
    uint depthTexture;   // main view: resolved reverse-Z scene depth (soft per-pixel intersection); 0 = none (probe)
    float nearPlane;
    float time;          // seconds (turbulence advection)
    float pixelAngle;    // radians per pixel (vertical): footprint-aware minimum radius (no sub-pixel sparkle)
    uint probe;          // 1: reflection probe variant (hardware depth test; emission only)
    float2 resolution;   // render target size in pixels (aspect for the bounding quad)
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

struct VertexOutput
{
    float4 position : SV_Position;
    float3 ray : TEXCOORD0;                      // camera-relative point on the near plane (view ray through the pixel)
    nointerpolation float4 origin : TEXCOORD1;   // see ThrusterInstance
    nointerpolation float4 direction : TEXCOORD2;
    nointerpolation float4 side : TEXCOORD3;
    nointerpolation float4 color : TEXCOORD4;
    nointerpolation float4 shape : TEXCOORD5;
    nointerpolation float2 extent : TEXCOORD7;
    nointerpolation uint4 misc : TEXCOORD6;      // x: kind, y: flags, z: asuint(glow), w: detail (0..1) * 65535
};

static const float PI = 3.14159265;
static const float BoundsRadiusScale = 1.45;    // bounding cylinder radius over the plume radius (room for the warp)
static const float BoundsStartInside = 0.4;     // bounding cylinder starts this many r0 inside the nozzle (emergence ramp)
static const int MaxSamples = 14;

// ---------------------------------------------------------------------------------------------------------------------
// Vertex: screen-space bounding quad

float4 project(FrameConstants frame, float3 p)
{
    float4 h = float4(p, 1.0);
    return float4(dot(h, frame.viewProj0), dot(h, frame.viewProj1), dot(h, frame.viewProj2), dot(h, frame.viewProj3));
}

// Camera-relative point on the near plane for a Vulkan NDC xy (reverse-Z: z = 1 is the near plane).
float3 unprojectNear(FrameConstants frame, float2 ndc)
{
    float4 h = float4(ndc, 1.0, 1.0);
    float4 world = float4(dot(h, frame.invViewProj0), dot(h, frame.invViewProj1), dot(h, frame.invViewProj2),
                          dot(h, frame.invViewProj3));
    return world.xyz / max(abs(world.w), 1e-6) * sign(world.w + 1e-20);
}

// Conservative NDC-space (aspect-corrected: x scaled by width / height) centre and radius of a sphere's projection.
// Returns false when the sphere reaches the camera / near plane (the caller falls back to a full-screen quad).
// True when the volume spanned by two spheres (camera-relative) is entirely outside the view: behind the near plane or
// beyond one side plane. Without this every flame behind the camera became a full-screen quad ("an end is behind the
// camera"): 21 ms inside a ship with burning engines (2026-12-17).
bool outsideView(FrameConstants frame, float3 a, float ra, float3 b, float rb)
{
    float3 corners[4] = { // from the matrix: also right for the reflection probe's faces
        unprojectNear(frame, float2(-1.0, -1.0)), unprojectNear(frame, float2(1.0, -1.0)),
        unprojectNear(frame, float2(1.0, 1.0)), unprojectNear(frame, float2(-1.0, 1.0)) };
    float3 middle = normalize(corners[0] + corners[1] + corners[2] + corners[3]);
    if (max(dot(a, middle) + ra, dot(b, middle) + rb) < push.nearPlane)
        return true;
    for (int i = 0; i < 4; i++)
    {
        float3 n = normalize(cross(normalize(corners[i]), normalize(corners[(i + 1) & 3])));
        if (dot(n, middle) < 0.0)
            n = -n; // towards the inside
        if (max(dot(a, n) + ra, dot(b, n) + rb) < 0.0)
            return true;
    }
    return false;
}

bool projectSphere(FrameConstants frame, float3 center, float radius, float aspect, out float2 ndcCenter, out float ndcRadius)
{
    ndcCenter = 0.0;
    ndcRadius = 0.0;
    float d = length(center);
    if (d <= radius * 1.05 + push.nearPlane * 2.0)
        return false;
    float4 clip = project(frame, center);
    if (clip.w <= push.nearPlane)
        return false;
    ndcCenter = clip.xy / clip.w;
    ndcCenter.x *= aspect;
    // Two directions perpendicular to the view ray; the projected great circle, inflated to the silhouette circle
    // (d / sqrt(d^2 - R^2)) and a little more for the quad's own bilinear edge.
    float3 view = center / d;
    float3 helper = abs(view.y) < 0.9 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 e1 = normalize(cross(view, helper));
    float3 e2 = cross(view, e1);
    float4 c1 = project(frame, center + e1 * radius);
    float4 c2 = project(frame, center + e2 * radius);
    float2 p1 = c1.xy / max(c1.w, 1e-4) * float2(aspect, 1.0);
    float2 p2 = c2.xy / max(c2.w, 1e-4) * float2(aspect, 1.0);
    float r = max(length(p1 - ndcCenter), length(p2 - ndcCenter));
    float inflate = d * rsqrt(max(d * d - radius * radius, 1e-6));
    ndcRadius = r * inflate * 1.08 + 2.0 / max(push.resolution.y, 1.0); // + one pixel
    return true;
}

[shader("vertex")]
VertexOutput vertexMain(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    ThrusterInstance t = push.instances[instanceId];
    FrameConstants frame = *push.frame;

    bool occluded = push.visibility != nullptr && t.record != 0 && push.visibility[t.record - 1] == 0;
    bool debug = (t.flags & 16u) != 0;
    bool disc = (t.flags & 1u) != 0;
    if ((occluded && !debug) || t.origin.w <= 0.0 || (!disc && t.direction.w <= 0.0))
    {
        VertexOutput hidden = (VertexOutput)0;
        hidden.position = float4(2.0, 2.0, 2.0, 1.0); // outside the clip volume
        return hidden;
    }

    float r0 = t.origin.w;
    float3 dir = t.direction.xyz;
    float3 a, b;
    float ra, rb;
    if (disc)
    {
        a = b = t.origin.xyz + dir * (0.03 * r0);
        ra = rb = 1.12 * r0 + length(t.extent.xy);
    }
    else
    {
        a = t.origin.xyz - dir * (BoundsStartInside * r0);
        b = t.origin.xyz + dir * t.direction.w;
        // shape.x < 0 tapers the flame (radius shrinks towards the tip): the start radius bounds it.
        ra = r0 * BoundsRadiusScale;
        rb = r0 * max(1.0 + t.shape.x, 1.0) * BoundsRadiusScale;
        ra += length(t.extent.xy);
        rb += length(t.extent.xy);
    }

    if (outsideView(frame, a, ra, b, rb))
    {
        VertexOutput hidden = (VertexOutput)0;
        hidden.position = float4(2.0, 2.0, 2.0, 1.0);
        return hidden;
    }

    float aspect = push.resolution.x / max(push.resolution.y, 1.0);
    float2 ca, cb;
    float pa, pb;
    bool okA = projectSphere(frame, a, ra, aspect, ca, pa);
    bool okB = projectSphere(frame, b, rb, aspect, cb, pb);

    // Quad corners in aspect-corrected NDC: an oriented rectangle covering both end circles.
    float2 corner;
    if (!okA || !okB)
    {
        // The camera is inside or at the bounding volume, or an end is behind the camera: cover the screen.
        corner = float2((vertexId == 1 || vertexId == 2 || vertexId == 4) ? 1.0 : -1.0,
                        (vertexId == 2 || vertexId == 4 || vertexId == 5) ? 1.0 : -1.0) * float2(aspect, 1.0);
    }
    else
    {
        float2 axis = cb - ca;
        float axisLength = length(axis);
        float2 u = axisLength > 1e-5 ? axis / axisLength : float2(1.0, 0.0);
        float2 v = float2(-u.y, u.x);
        float rmax = max(pa, pb);
        // vertices 0,3: start-left; 1: start-right; 2,4: end-right; 5: end-left (two triangles, matching Billboard.slang)
        bool atEnd = vertexId == 2 || vertexId == 4 || vertexId == 5;
        bool right = vertexId == 1 || vertexId == 2 || vertexId == 4;
        float2 center = atEnd ? cb : ca;
        float along = atEnd ? rmax : -rmax;
        float across = right ? rmax : -rmax;
        corner = center + u * along + v * across;
        corner = clamp(corner, float2(-aspect, -1.0) * 1.05, float2(aspect, 1.0) * 1.05);
    }
    float2 ndc = float2(corner.x / aspect, corner.y);

    // Depth of the quad (probe: hardware depth test): the bounding volume's point nearest to the camera.
    float ndcZ = 1.0;
    if (push.probe != 0)
    {
        float3 ab = b - a;
        float abLength = length(ab);
        float s = abLength > 1e-5 ? clamp(dot(-a, ab) / (abLength * abLength), 0.0, 1.0) : 0.0;
        float3 nearest = a + ab * s;
        float nd = length(nearest);
        float nr = lerp(ra, rb, s);
        if (nd > nr + push.nearPlane * 2.0)
        {
            float4 clip = project(frame, nearest - nearest / nd * nr);
            if (clip.w > push.nearPlane)
                ndcZ = clamp(clip.z / clip.w, 0.0, 1.0);
        }
    }

    // Screen-size detail factor: projected nozzle radius in pixels over 24 px (turbulence fades out at a distance).
    float distance = max(length(t.origin.xyz), push.nearPlane);
    float radiusPixels = r0 / (distance * max(push.pixelAngle, 1e-6));
    float detail = saturate(radiusPixels / 24.0);

    VertexOutput output;
    output.position = float4(ndc, ndcZ, 1.0);
    output.ray = unprojectNear(frame, ndc);
    output.origin = t.origin;
    output.direction = t.direction;
    output.side = t.side;
    output.color = t.color;
    output.shape = t.shape;
    output.extent = t.extent.xy;
    uint debugState = debug ? (occluded ? 2u : 1u) : 0u;
    output.misc = uint4(t.kind, t.flags | (debugState << 24), asuint(t.glow), uint(detail * 65535.0));
    return output;
}

// ---------------------------------------------------------------------------------------------------------------------
// Noise (band-limited value noise on an integer lattice; stable per world position, advected along the plume)

// z wraps every 1024 cells: the scroll offset (kept small for float precision) wraps at 4096 without a visible jump as
// long as every octave scales z by a multiple of 1/4.
uint hash3(int3 p)
{
    p.z &= 1023;
    uint h = uint(p.x) * 0x8da6b343u ^ uint(p.y) * 0xd8163841u ^ uint(p.z) * 0xcb1ab31fu;
    h ^= h >> 13;
    h *= 0x5bd1e995u;
    h ^= h >> 15;
    return h;
}

float hash01(int3 p)
{
    return float(hash3(p) & 0xffffffu) * (1.0 / 16777216.0);
}

float valueNoise(float3 p)
{
    float3 fl = floor(p);
    int3 i = int3(fl);
    float3 f = p - fl;
    f = f * f * (3.0 - 2.0 * f);
    float n000 = hash01(i), n100 = hash01(i + int3(1, 0, 0));
    float n010 = hash01(i + int3(0, 1, 0)), n110 = hash01(i + int3(1, 1, 0));
    float n001 = hash01(i + int3(0, 0, 1)), n101 = hash01(i + int3(1, 0, 1));
    float n011 = hash01(i + int3(0, 1, 1)), n111 = hash01(i + int3(1, 1, 1));
    float nx00 = lerp(n000, n100, f.x), nx10 = lerp(n010, n110, f.x);
    float nx01 = lerp(n001, n101, f.x), nx11 = lerp(n011, n111, f.x);
    float nxy0 = lerp(nx00, nx10, f.y), nxy1 = lerp(nx01, nx11, f.y);
    return lerp(nxy0, nxy1, f.z);
}

float fractalNoise(float3 p, int octaves)
{
    float sum = 0.0;
    float amplitude = 0.5;
    float total = 0.0;
    for (int i = 0; i < octaves; i++)
    {
        sum += amplitude * valueNoise(p);
        total += amplitude;
        p = float3(p.xy * 2.03 + float2(5.2, 1.3), p.z * 2.0);
        amplitude *= 0.5;
    }
    return sum / total;
}

// Static per-pixel stratification offset (interleaved gradient noise): no frame-to-frame change, so TAA sees a
// stable image and its own sub-pixel jitter averages the pattern away.
float pixelJitter(float2 pixel)
{
    return frac(52.9829189 * frac(0.06711056 * pixel.x + 0.00583715 * pixel.y));
}

// ---------------------------------------------------------------------------------------------------------------------
// Fragment: ray geometry shared by the plume and the glow disc

struct RayContext
{
    float3 dir;        // unit view ray
    float tScene;      // distance along the ray to the opaque scene (large when none)
    float cosForward;  // dot(dir, camera forward): eye depth -> ray distance
};

RayContext setupRay(VertexOutput input, FrameConstants frame)
{
    RayContext ctx;
    ctx.dir = normalize(input.ray);
    float3 forward = normalize(frame.cameraForward.xyz);
    ctx.cosForward = max(dot(ctx.dir, forward), 1e-3);
    ctx.tScene = 1e9;
    if (push.depthTexture != 0)
    {
        float sceneDepth = textures[NonUniformResourceIndex(push.depthTexture)].Load(int3(int2(input.position.xy), 0)).r;
        if (sceneDepth > 0.0)
            ctx.tScene = (push.nearPlane / sceneDepth) / ctx.cosForward;
    }
    return ctx;
}

struct PlumeResult
{
    float3 emission;   // linear radiance
    float alpha;       // 1 - transmittance
    float distance;    // representative distance for the OIT weight
};

// Shock diamonds: standing bright cells on the axis (stationary in the nozzle frame, like the real ones), spacing and
// strength grow with thrust; wobble: small noise offset so they shiver instead of looking painted on.
float shockDiamonds(float z, float lengthRadii, float r, float thrust, float wobble)
{
    float spacing = 1.25 + 0.45 * thrust;
    float cell = 0.5 + 0.5 * cos(2.0 * PI * ((z + wobble) / spacing - 0.6));
    cell *= cell;
    cell *= cell;
    float narrow = exp(-r * r * lerp(16.0, 7.0, cell)); // the cells bulge between thin necks
    return cell * narrow * (1.0 - smoothstep(0.15, 0.75, z / max(lengthRadii, 1e-3))) * smoothstep(0.1, 0.5, z);
}

// Colour ramp around the thruster's own flame colour (mods included): darker, redder / more violet tip, hot core.
struct FlameColors
{
    float3 tip;
    float3 body;
    float3 core;
};

FlameColors flameColors(float3 flameColor, float peak, uint kind)
{
    float3 hue = flameColor / max(max(flameColor.r, max(flameColor.g, flameColor.b)), 1e-4);
    float3 tipTint = kind == 0u ? float3(0.5, 0.6, 1.0) : kind == 2u ? float3(0.8, 0.85, 1.0) : float3(1.0, 0.42, 0.18);
    FlameColors c;
    c.tip = hue * tipTint * peak * 0.5;
    c.body = hue * peak;
    c.core = lerp(hue, float3(1.0, 1.0, 1.0), kind == 2u ? 0.3 : 0.6) * peak * 3.2;
    return c;
}

PlumeResult integratePlume(VertexOutput input, RayContext ray, FrameConstants frame, float2 pixel)
{
    PlumeResult result;
    result.emission = 0.0;
    result.alpha = 0.0;
    result.distance = 0.0;

    float r0 = input.origin.w;
    float L = input.direction.w;
    float3 d = input.direction.xyz;
    float3 nozzle = input.origin.xyz;
    float flare = input.shape.x; // > 0 widens (vacuum/atmospheric jets), < 0 tapers like a flame
    float turbulence = input.shape.y;
    float machAmplitude = input.shape.z;
    float kappa = input.shape.w;
    float thrust = saturate(input.color.w);
    float detail = float(input.misc.w) * (1.0 / 65535.0);

    float scroll = input.side.w;
    // 0: idle (lazy, licking), 1: full thrust (tight, streaky).
    float blend = smoothstep(0.12, 0.75, thrust);
    float warpStrength = lerp(0.75, 0.3, blend) * turbulence;
    float radialScale = lerp(1.5, 2.3, blend);
    float axialScale = lerp(1.0, 0.5, blend);   // stretched along the stream at full thrust
    float tipWidth = max(1.0 + flare, 0.1);
    float baseWidth = lerp(0.85, 0.95, blend);
    float tailPower = lerp(1.1, 1.5, blend);
    float erosionLow = lerp(0.46, 0.36, blend);
    float erosionHigh = lerp(0.78, 0.80, blend);
    // Idle sway: the centre line bends like a flame in the wind (slow drift + engine vibration), growing towards the tip;
    // razor straight from 70 % thrust on.
    float2 sway = 0.0;
    float swayAmount = 1.0 - smoothstep(0.2, 0.7, thrust);
    if (swayAmount > 0.0)
    {
        float2 drift = float2(valueNoise(float3(3.7, 8.2, scroll * 0.25)), valueNoise(float3(21.4, 2.9, scroll * 0.25))) - 0.5;
        float2 shake = float2(valueNoise(float3(11.3, 5.1, scroll * 2.0)), valueNoise(float3(6.8, 14.7, scroll * 2.0))) - 0.5;
        sway = (drift * 0.9 + shake * 0.14) * swayAmount;
    }
    float baseFill = lerp(0.22, 0.42, blend);   // keeps the root dense while the tail breaks up

    // Bounding cylinder: axis from a (inside the nozzle) to the plume tip, as tight as warp and sway allow (the samples
    // are spread over the clipped segment, so empty margin costs detail).
    float3 a = nozzle - d * (BoundsStartInside * r0);
    float axisLength = L + BoundsStartInside * r0;
    float rb = r0 * (max(baseWidth + 0.25 * warpStrength,
                         baseWidth * tipWidth + 0.5 * warpStrength + 0.52 * swayAmount) + 0.1);

    // Ray (origin 0, direction v) against the infinite cylinder around (a, d).
    float3 o = -a;
    float3 v = ray.dir;
    float vd = dot(v, d);
    float od = dot(o, d);
    float3 vPerp = v - vd * d;
    float3 oPerp = o - od * d;
    float qa = dot(vPerp, vPerp);
    float qb = 2.0 * dot(oPerp, vPerp);
    float qc = dot(oPerp, oPerp) - rb * rb;
    float tEnter, tExit;
    if (qa < 1e-7)
    {
        if (qc > 0.0)
            return result;
        tEnter = -1e9;
        tExit = 1e9;
    }
    else
    {
        float disc = qb * qb - 4.0 * qa * qc;
        if (disc <= 0.0)
            return result;
        float sq = sqrt(disc);
        tEnter = (-qb - sq) / (2.0 * qa);
        tExit = (-qb + sq) / (2.0 * qa);
    }
    // End caps: axial coordinate s(t) = od + t vd within [0, axisLength].
    if (abs(vd) > 1e-6)
    {
        float tc0 = (0.0 - od) / vd;
        float tc1 = (axisLength - od) / vd;
        tEnter = max(tEnter, min(tc0, tc1));
        tExit = min(tExit, max(tc0, tc1));
    }
    else if (od < 0.0 || od > axisLength)
    {
        return result;
    }
    tEnter = max(tEnter, push.nearPlane);
    tExit = min(tExit, ray.tScene);
    if (tExit <= tEnter)
        return result;

    float jitter = pixelJitter(pixel);
    float3 side = input.side.xyz;
    float3 side2 = cross(d, side);
    float invR0 = 1.0 / max(r0, 1e-4);
    float lengthRadii = L * invR0;
    uint kind = input.misc.x;

    FlameColors colors = flameColors(input.color.rgb, max(input.color.r, max(input.color.g, input.color.b)), kind);

    int octaves = detail > 0.6 ? 3 : detail > 0.2 ? 2 : 1;
    int samples = int(lerp(7.0, float(MaxSamples), saturate(detail * 1.5)));
    float dt = (tExit - tEnter) / float(samples);
    float stepRadii = dt * invR0; // path in nozzle radii: big and small thrusters look the same

    float3 radiance = 0.0;
    float transmittance = 1.0;
    float weightedT = 0.0;

    [loop]
    for (int i = 0; i < samples; i++)
    {
        float t = tEnter + (float(i) + jitter) * dt;
        float3 p = o + v * t;                         // relative to a
        float s = dot(p, d);
        float z = (s - BoundsStartInside * r0) * invR0; // axial distance from the nozzle exit in radii (negative inside)
        float3 q = (p - s * d) * invR0;
        float2 xy = float2(dot(q, side), dot(q, side2));
        float y = saturate(z / max(lengthRadii, 1e-3));
        xy -= sway * (y * y);
        float width = baseWidth * lerp(1.0, tipWidth, y);
        // Cheap reject: outside the body plus the largest possible warp.
        float reach = width + 0.5 * warpStrength;
        if (dot(xy, xy) > reach * reach)
            continue;

        // Low-frequency sideways warp, growing along the flame: tongues lick instead of sliding past.
        float wobble = 0.0;
        if (detail > 0.1)
        {
            float3 wp = float3(xy * 0.75, z * 0.5 - scroll * 0.5);
            float2 warp = float2(valueNoise(wp), valueNoise(wp + float3(17.3, 9.1, 311.0))) - 0.5;
            xy += warp * (warpStrength * smoothstep(0.0, 0.6, y));
            wobble = warp.x * 0.35;
        }
        float r = length(xy);
        float noise = fractalNoise(float3(xy * radialScale, z * axialScale - scroll), octaves);
        // Fractal value noise clusters around 0.5: stretch it, or the erosion and the streaks stay faint.
        noise = saturate((noise - 0.5) * 1.9 + 0.5);
        noise = lerp(0.55, noise, turbulence);

        // Minimum width of about a pixel: a distant flame is widened and dimmed instead of sparkling.
        float pixelRadii = t * push.pixelAngle * invR0;
        float effectiveWidth = max(width, pixelRadii);
        float radial = 1.0 - smoothstep(0.1 * effectiveWidth, effectiveWidth, r);
        radial *= width / effectiveWidth;
        float axial = pow(1.0 - y, tailPower) * smoothstep(-BoundsStartInside, 0.1, z);
        float flame = radial * axial;
        flame *= smoothstep(erosionLow, erosionHigh, noise + (1.0 - y) * baseFill + (radial - 0.5) * 0.25);
        // Crisper edges towards full thrust: tight jet, soft idle flame.
        flame = lerp(flame, smoothstep(0.12, 0.5, flame), blend * 0.65);
        if (flame < 1e-3)
            continue;

        float diamonds = 0.0;
        if (machAmplitude > 0.0)
            diamonds = machAmplitude * smoothstep(0.35, 0.85, thrust) * shockDiamonds(z, lengthRadii, r, thrust, wobble);

        // Heat: hot on the axis near the nozzle, cooler in the gaps of the noise (bright streaks, darker lanes).
        float heat = flame * (0.45 + 0.9 * noise);
        float3 color = lerp(colors.tip, colors.body, smoothstep(0.05, 0.4, heat)) * (0.5 + 0.9 * noise);
        color = lerp(color, colors.core, saturate(smoothstep(0.6, 1.15, heat) * 0.85 + diamonds));

        float absorbed = 1.0 - exp(-kappa * (flame + diamonds * 0.6) * stepRadii);
        radiance += transmittance * absorbed * color;
        weightedT += transmittance * absorbed * t;
        transmittance *= 1.0 - absorbed;
        if (transmittance < 0.02)
            break;
    }

    result.emission = min(radiance, 512.0);
    result.alpha = 1.0 - transmittance;
    result.distance = result.alpha > 1e-5 ? weightedT / result.alpha : 0.5 * (tEnter + tExit);
    return result;
}

// Offset from a rounded rectangle's inner box (wide nozzles): length = radial distance in the usual sense.
float2 outsideBox(float2 p, float2 halfExtent)
{
    return max(abs(p) - halfExtent, 0.0);
}

// Ion engines: a collimated plasma beam instead of a flame. Smooth analytic density (no erosion, warp or sway): a thin
// white-blue filament near the nozzle inside a soft blue sheath that fades along a long tail, with faint fine striations
// streaming along the axis. Emission with little absorption: it glows, it does not hide what is behind it. Wide nozzles
// (extent) give one broad sheet.
PlumeResult integrateBeam(VertexOutput input, RayContext ray, float2 pixel)
{
    PlumeResult result;
    result.emission = 0.0;
    result.alpha = 0.0;
    result.distance = 0.0;

    float r0 = input.origin.w;
    float invR0 = 1.0 / max(r0, 1e-4);
    float3 d = input.direction.xyz;
    float3 side = input.side.xyz;
    float3 side2 = cross(d, side);
    float lengthRadii = input.direction.w * invR0;
    float2 extent = input.extent * invR0;
    float thrust = saturate(input.color.w);
    float tipWidth = max(1.0 + input.shape.x, 0.1);
    float detail = float(input.misc.w) * (1.0 / 65535.0);

    // Ray against the beam's oriented box, in nozzle radii.
    const float Reach = 1.25;
    float3 o = -input.origin.xyz * invR0;
    float3 ro = float3(dot(o, side), dot(o, side2), dot(o, d));
    float3 rd = float3(dot(ray.dir, side), dot(ray.dir, side2), dot(ray.dir, d));
    rd = select(abs(rd) < 1e-6, float3(1e-6, 1e-6, 1e-6), rd);
    float3 low = float3(-extent - Reach, -BoundsStartInside);
    float3 high = float3(extent + Reach, lengthRadii);
    float3 t0 = (low - ro) / rd;
    float3 t1 = (high - ro) / rd;
    float3 near = min(t0, t1);
    float3 far = max(t0, t1);
    float enter = max(max(near.x, near.y), max(near.z, push.nearPlane * invR0));
    float exit = min(min(far.x, far.y), min(far.z, ray.tScene * invR0));
    if (exit <= enter)
        return result;

    float3 body = input.color.rgb;
    float peak = max(body.r, max(body.g, body.b));
    float3 hue = body / max(peak, 1e-4);
    float3 sheathColor = hue * hue * peak;                                // saturated blue
    float3 coreColor = lerp(hue, float3(0.8, 0.95, 1.0), 0.7) * peak * 3.0;
    // A ray through a wide sheet crosses more plasma than one through a round beam: normalise by the thickness it meets
    // across the beam, or the sheet saturates to a flat milky slab.
    float across = dot(abs(rd.xy), extent) / max(length(rd.xy), 1e-3);
    sheathColor /= 1.0 + 1.2 * across;
    coreColor /= 1.0 + 0.8 * across;

    const int Steps = 10;
    float dt = (exit - enter) / float(Steps);
    float jitter = pixelJitter(pixel);
    float3 emission = 0.0;
    float opticalDepth = 0.0;
    float weightedT = 0.0;
    float weightSum = 0.0;
    for (int i = 0; i < Steps; i++)
    {
        float t = enter + (float(i) + jitter) * dt;
        float3 p = ro + rd * t;
        float y = saturate(p.z / max(lengthRadii, 1e-3));
        float width = lerp(0.95, tipWidth, sqrt(y));
        // Never thinner than a pixel (distant beams are widened and dimmed instead of sparkling).
        float pixelWidth = max(width, t * push.pixelAngle);
        float2 q = outsideBox(p.xy, extent * lerp(1.0, 0.9, y)) / pixelWidth;
        float rr = dot(q, q);
        float dim = width / pixelWidth;
        float start = smoothstep(-BoundsStartInside, 0.1, p.z);
        float fade = (1.0 - y) * (1.0 - y) * (1.0 - y); // no visible end cap
        float sheath = exp(-2.6 * rr) * start * fade * (0.22 + 0.78 * exp(-4.0 * y));
        // The filament sits in the middle of the (wide) nozzle, not along its rounded ends.
        float2 c = p.xy / (extent * 0.75 + 0.34 * pixelWidth);
        float core = exp(-1.6 * dot(c, c)) * start * exp(-4.5 * y) * (1.0 - y) * (0.25 + 0.75 * thrust);
        float striation = 1.0;
        if (detail > 0.25)
            striation = 0.82 + 0.36 * valueNoise(float3(p.xy * 5.0, p.z * 0.25 - input.side.w));
        float3 e = (sheathColor * sheath * striation + coreColor * core) * dim;
        float w = (sheath + core) * dim;
        emission += e * dt;
        opticalDepth += w * dt;
        weightedT += t * w;
        weightSum += w;
    }
    // Hue-preserving shoulder: looking along the beam integrates many radii.
    const float PeakRadiance = 9.0;
    float top = max(emission.r, max(emission.g, emission.b));
    result.emission = emission / (1.0 + top / PeakRadiance);
    result.alpha = 1.0 - exp(-input.shape.w * opticalDepth);
    result.distance = (weightSum > 1e-6 ? weightedT / weightSum : 0.5 * (enter + exit)) * r0;
    return result;
}

// Nozzle glow: a hot disc in the exit plane (visible from behind and obliquely, edge-on from the side where the plume
// takes over). Replaces the camera-facing glow sprite that poked through the hull.
PlumeResult shadeDisc(VertexOutput input, RayContext ray)
{
    PlumeResult result;
    result.emission = 0.0;
    result.alpha = 0.0;
    result.distance = 0.0;

    float r0 = input.origin.w;
    float3 d = input.direction.xyz;
    float3 center = input.origin.xyz + d * (0.03 * r0);
    float facing = -dot(ray.dir, d); // > 0: looking into the nozzle
    if (facing <= 1e-4)
        return result;
    float t = dot(center, d) / dot(ray.dir, d);
    if (t <= push.nearPlane)
        return result;
    float3 hit = ray.dir * t;
    float3 fromCenter = hit - center;
    float rr = length(outsideBox(float2(dot(fromCenter, input.side.xyz), dot(fromCenter, cross(d, input.side.xyz))),
                                 input.extent)) / r0;
    if (rr >= 1.08)
        return result;

    // Soft intersection against the scene (the nozzle interior is behind the disc): fade over 0.15 r0.
    float depthFade = saturate((ray.tScene - t) / (0.15 * r0));
    if (depthFade <= 0.0)
        return result;
    float edgeFade = smoothstep(0.03, 0.25, facing);

    // Burning chamber: hot cells drifting over the disc, cooling towards the rim.
    float3 local = hit - center;
    float2 xy = float2(dot(local, input.side.xyz), dot(local, cross(d, input.side.xyz))) / r0;
    uint kind = input.misc.x;
    if (kind == 0u)
    {
        // Ion: a smooth, steady plasma glow behind the grille, brightest along the middle of the nozzle (no fire cells).
        float ionPeak = max(input.color.r, max(input.color.g, input.color.b));
        float3 ionHue = input.color.rgb / max(ionPeak, 1e-4);
        float2 middle = xy / (input.extent / r0 * 0.8 + 0.45);
        float center2 = exp(-1.5 * dot(middle, middle));
        float rim = exp(-2.5 * rr * rr) * (1.0 - smoothstep(0.9, 1.08, rr));
        float3 ionColor = ionHue * ionHue * rim * 0.7 + lerp(ionHue, float3(0.8, 0.95, 1.0), 0.6) * center2 * 0.9;
        result.alpha = 0.3 * saturate(1.0 - rr * rr) * depthFade * edgeFade;
        result.emission = ionColor * asfloat(input.misc.z) * depthFade * edgeFade;
        result.distance = t;
        // The OIT resolve divides by alpha: keep a little coverage wherever there is light.
        result.alpha = max(result.alpha, 0.02 * rim * depthFade * edgeFade);
        return result;
    }
    float cells = fractalNoise(float3(xy * 2.6, input.side.w * 0.5), 3);
    cells = saturate((cells - 0.5) * 1.9 + 0.5);
    float heat = exp(-2.2 * rr * rr) * (0.55 + 0.75 * cells);
    FlameColors colors = flameColors(input.color.rgb, asfloat(input.misc.z) * 0.3, kind);
    float3 color = lerp(colors.tip, colors.body, smoothstep(0.1, 0.45, heat)) * (0.6 + 0.7 * cells);
    color = lerp(color, colors.core, smoothstep(0.5, 1.1, heat));
    // Hydrogen-style nozzles end in an emissive plate that burns out to a flat white coin: the fire covers it. Ion and
    // atmospheric engines show a grille or fan there, which the glow only tints.
    bool cover = kind == 1u || kind == 3u;
    float coverage = cover ? 0.96 * (1.0 - smoothstep(0.98, 1.08, rr)) : 0.3 * saturate(1.0 - rr * rr);
    result.alpha = coverage * depthFade * edgeFade;
    result.emission = min(color, 512.0) * result.alpha / (cover ? 1.0 : 0.3);
    result.distance = t;
    return result;
}

PlumeResult shade(VertexOutput input, float2 pixel)
{
    FrameConstants frame = *push.frame;
    RayContext ray = setupRay(input, frame);
    uint flags = input.misc.y;
    if ((flags & 1u) != 0)
        return shadeDisc(input, ray);
    if (input.misc.x == 0u)
        return integrateBeam(input, ray, pixel);
    return integratePlume(input, ray, frame, pixel);
}

// ---------------------------------------------------------------------------------------------------------------------
// Fragment entry points

struct FragmentOutput
{
    float4 accum : SV_Target0;  // colour x weight, alpha x weight (additive)
    float reveal : SV_Target1;  // alpha; the reveal target blends dst *= (1 - src)
};

[shader("fragment")]
FragmentOutput fragmentMain(VertexOutput input)
{
    uint debugState = input.misc.y >> 24;
    if (debugState != 0)
    {
        // VULKAN_DEBUG_THRUSTERS: the bounding quad itself (magenta visible, cyan occluded), lightly blended.
        FragmentOutput debugOutput;
        float3 c = debugState == 2u ? float3(0.0, 20.0, 20.0) : float3(20.0, 0.0, 20.0);
        debugOutput.accum = float4(c * 0.3, 0.3 * 0.3);
        debugOutput.reveal = 0.3;
        return debugOutput;
    }

    PlumeResult plume = shade(input, input.position.xy);
    if (plume.alpha < 1e-4)
        discard;

    // The OIT resolve averages colour by (alpha x weight) and applies (1 - reveal): the non-premultiplied colour
    // emission / alpha makes the net contribution of a lone plume exactly its emission. Both terms scale with the
    // integrated density, so the ratio stays bounded (about intensity / kappa) for thin plumes.
    float3 color = min(plume.emission / max(plume.alpha, 1e-3), 4096.0);
    float weight = oitWeight(plume.alpha, plume.distance, 1.0);

    FragmentOutput output;
    output.accum = float4(color * weight, plume.alpha * weight);
    output.reveal = plume.alpha;
    return output;
}

// Reflection probe: additive HDR emission into the face's colour (the other two attachments have no colour write).
[shader("fragment")]
float4 fragmentProbe(VertexOutput input) : SV_Target0
{
    uint debugState = input.misc.y >> 24;
    if (debugState != 0)
        discard;
    PlumeResult plume = shade(input, input.position.xy);
    if (plume.alpha < 1e-4)
        discard;
    return float4(plume.emission, 1.0);
}
