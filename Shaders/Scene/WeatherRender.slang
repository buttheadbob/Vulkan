// Procedural shader weather for unmodified stock rain/snow/hail (WeatherSnapshot decides). No textures,
// no simulation: every drop is a hash-seeded point inside a camera-centred box that falls along the local
// planet down, anchored to the world (the CPU passes the camera position in the tangent frame), so walking
// does not drag the rain. Three layers (near/mid/far, power-of-two boxes) give dense close streaks and a
// deliberate distant veil. Thin drops are widened to a minimum pixel width with alpha compensation, so
// distant rain keeps its average coverage instead of vanishing. Sky occlusion (caves, roofs) and the scene
// depth are tested like the particle path.

import Common.Bindless;
import Common.Environment;

static const uint KindRain = 1;
static const uint KindSnow = 2;
static const uint KindHail = 3;

struct WeatherLayer
{
    float boxSize;
    float alpha;
    float innerSize;   // drops inside this inner box are left to the previous (denser) layer
    uint firstDrop;
    uint dropCount;
    float3 padding;
};

struct WeatherState
{
    float4 viewProj0;
    float4 viewProj1;
    float4 viewProj2;
    float4 viewProj3;
    float4 down;           // xyz: planet down (unit)
    float4 right;          // xyz: tangent frame (right, forward, up = -down)
    float4 forward;
    float4 cameraLocal;    // camera position in the tangent frame, modulo 4096 m
    float4 velocity;       // xyz: drop velocity in the tangent frame (m/s), w: streak exposure (s)
    float time;            // seconds, wrapped
    uint kind;
    float pixelScale;      // pixels per metre at 1 m depth
    float minPixels;       // minimum drawn half-width in pixels
    float dropRadius;      // physical half-width (m)
    uint depthTexture;
    float2 resolution;
    float nearPlane;
    uint occlusionTexture; // 0: no sky occlusion
    float occlusionBias;
    float brightness;
    float4 occlusion0;
    float4 occlusion1;
    float4 occlusion2;
    float4 occlusion3;
    FrameConstants* frameConstants;
    WeatherLayer layers[3];
    float veilDensity;     // extinction per metre of open (unoccluded) rain-filled air
    float veilStart;       // metres; nearer rain is drawn as drops
    float veilEnd;         // metres
    float veilPadding;
};

struct PushConstants
{
    WeatherState* state;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

struct VertexOutput
{
    float4 position : SV_Position;
    float2 local : TEXCOORD0;      // x: across the streak (-1..1), y: along it (-1..1)
    float4 color : COLOR0;
    float viewDepth : TEXCOORD1;
    float2 flake : TEXCOORD2;      // snow: x rotation (radians), y on-screen radius (pixels)
};

uint hash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

float rand(uint seed) { return float(hash(seed) & 0xffffffu) / 16777216.0; }

bool skyOccluded(WeatherState state, float3 position)
{
    if (state.occlusionTexture == 0)
        return false;
    float4 p = float4(position, 1.0);
    float3 clip = float3(dot(p, state.occlusion0), dot(p, state.occlusion1), dot(p, state.occlusion2));
    if (any(abs(clip.xy) > 1.0) || clip.z > 1.0)
        return false;
    float occluder = sampleTextureLevel(state.occlusionTexture, SamplerSlot.PointClamp, clip.xy * 0.5 + 0.5, 0.0).r;
    return occluder > clip.z + state.occlusionBias;
}

[shader("vertex")]
VertexOutput vertexMain(uint vertexId : SV_VertexID)
{
    WeatherState state = *push.state;
    uint drop = vertexId / 4;
    uint corner = vertexId % 4;
    VertexOutput output = (VertexOutput)0;

    uint layerIndex = drop < state.layers[1].firstDrop ? 0u : (drop < state.layers[2].firstDrop ? 1u : 2u);
    WeatherLayer layer = state.layers[layerIndex];
    if (drop >= layer.firstDrop + layer.dropCount)
        return output;

    // World-anchored position inside the camera-centred box (tangent frame: x right, y forward, z up).
    uint seed = drop * 3u + layerIndex * 0x9e3779b9u;
    float3 seedPosition = float3(rand(seed), rand(seed + 1u), rand(seed + 2u));
    float speedVariation = 0.85 + 0.3 * rand(seed + 7u);
    float box = layer.boxSize;
    float3 motion = state.velocity.xyz * (state.time * speedVariation);
    if (state.kind == KindSnow)
    {
        // Flakes flutter: a per-flake sway on top of the fall and wind drift.
        float phase = rand(seed + 11u) * 6.2831853;
        float frequency = 0.6 + 0.9 * rand(seed + 12u);
        motion.x += 0.35 * sin(state.time * frequency + phase);
        motion.y += 0.35 * cos(state.time * frequency * 0.8 + phase * 1.3);
    }
    float3 local = seedPosition * box + motion - state.cameraLocal.xyz;
    local = (frac(local / box) - 0.5) * box;

    float halfBox = 0.5 * box;
    float extent = max(abs(local.x), max(abs(local.y), abs(local.z)));
    float alpha = layer.alpha * (1.0 - smoothstep(0.75 * halfBox, halfBox, extent));
    if (layer.innerSize > 0.0)
        alpha *= smoothstep(0.4 * layer.innerSize, 0.5 * layer.innerSize, extent);

    float3 position = state.right.xyz * local.x + state.forward.xyz * local.y - state.down.xyz * local.z;
    float distance = length(position);
    alpha *= smoothstep(0.25, 0.8, distance);
    if (alpha <= 0.002 || skyOccluded(state, position))
        return output;

    float3 toCamera = -position / max(distance, 1e-3);
    float viewDepth = max(dot(float4(position, 1.0), state.viewProj3), 1e-3);
    const float2 offsets[4] = { float2(-1, -1), float2(1, -1), float2(-1, 1), float2(1, 1) };
    float2 offset = offsets[corner];
    float3 cornerPosition;
    float2 flake = 0.0;

    if (state.kind == KindSnow)
    {
        // Camera-facing flake, widened to a minimum pixel size with alpha compensation (area).
        float flakeRadius = state.dropRadius * (0.5 + rand(seed + 13u));
        float flakePixels = flakeRadius * state.pixelScale / viewDepth;
        float sizeScale = flakePixels < state.minPixels ? state.minPixels / max(flakePixels, 1e-4) : 1.0;
        alpha /= sizeScale * sizeScale;
        float halfSize = flakeRadius * sizeScale;
        float3 up = -state.down.xyz;
        float3 billboardRight = cross(up, toCamera);
        billboardRight = dot(billboardRight, billboardRight) > 1e-6 ? normalize(billboardRight) : state.right.xyz;
        float3 billboardUp = cross(toCamera, billboardRight);
        cornerPosition = position + (billboardRight * offset.x + billboardUp * offset.y) * halfSize;
        flake = float2(rand(seed + 14u) * 6.2831853 + state.time * (rand(seed + 15u) - 0.5) * 1.5, flakePixels);
    }
    else
    {
    // Streak along the world velocity, widened to a minimum pixel width with alpha compensation.
    float3 velocityWorld = state.right.xyz * state.velocity.x + state.forward.xyz * state.velocity.y -
                           state.down.xyz * state.velocity.z;
    float speed = max(length(velocityWorld), 1e-3);
    float3 direction = velocityWorld / speed;
    float halfLength = 0.5 * speed * speedVariation * state.velocity.w + state.dropRadius;
    float radiusPixels = state.dropRadius * state.pixelScale / viewDepth;
    float widthScale = radiusPixels < state.minPixels ? state.minPixels / max(radiusPixels, 1e-4) : 1.0;
    alpha /= widthScale;
    float halfWidth = state.dropRadius * widthScale;

    float3 across = cross(toCamera, direction);
    float acrossLength = length(across);
    across = acrossLength > 1e-4 ? across / acrossLength : state.right.xyz;
    // Looking straight along the fall direction the streak collapses to a dot; keep it round.
    float alongScale = lerp(halfWidth, halfLength, saturate(acrossLength));

    cornerPosition = position + across * (offset.x * halfWidth) + direction * (offset.y * alongScale);
    }

    // Rain is seen by the sky and sun light it scatters; a small floor keeps night rain faintly visible.
    FrameConstants frame = *state.frameConstants;
    float sunShare = state.kind == KindSnow ? 0.35 : 0.08; // snow scatters sunlight diffusely
    float3 light = frame.ambientColor.rgb * frame.ambientColor.w + frame.sunColor.rgb * frame.sunDirection.w * sunShare;
    float3 color = (light + 0.015) * state.brightness;

    float4 p = float4(cornerPosition, 1.0);
    output.position = float4(dot(p, state.viewProj0), dot(p, state.viewProj1), dot(p, state.viewProj2),
                             dot(p, state.viewProj3));
    output.local = offset;
    output.color = float4(color, saturate(alpha));
    output.viewDepth = viewDepth;
    output.flake = flake;
    return output;
}

// Soft round flake far away; close up (flake covering > ~4 px) a six-fold dendrite crystal with a
// per-flake rotation and branch lengths. No hard quad edges either way.
float snowShape(float2 local, float2 flake)
{
    float r = length(local);
    float disc = pow(saturate(1.0 - r), 1.5);
    float detail = saturate((flake.y - 4.0) / 8.0);
    if (detail <= 0.0)
        return disc;

    const float Sector = 1.0471976; // 60 degrees
    float angle = atan2(local.y, local.x) + flake.x;
    float folded = abs(angle - Sector * floor(angle / Sector) - Sector * 0.5);
    float2 p = r * float2(cos(folded), sin(folded)); // x along the arm, y away from it

    float arm = (1.0 - smoothstep(0.03, 0.065, p.y)) * (1.0 - smoothstep(0.82, 0.95, p.x));
    uint seed = uint(abs(flake.x) * 4096.0);
    float crystal = arm;
    const float2 branchDirection = float2(0.5, 0.8660254);
    for (int i = 0; i < 3; i++)
    {
        float base = 0.3 + 0.22 * i;
        float lengthBranch = (0.32 - 0.08 * i) * (0.6 + 0.8 * rand(seed + uint(i)));
        float2 q = p - float2(base, 0.0);
        float t = clamp(dot(q, branchDirection), 0.0, lengthBranch);
        float d = length(q - branchDirection * t);
        crystal = max(crystal, 1.0 - smoothstep(0.025, 0.055, d));
    }
    crystal = max(crystal, 1.0 - smoothstep(0.1, 0.16, r));
    return lerp(disc, max(crystal * 0.95, disc * 0.25), detail);
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    WeatherState state = *push.state;

    // Soft analytic streak: smooth across, tapered along.
    float shape;
    if (state.kind == KindSnow)
    {
        shape = snowShape(input.local, input.flake);
    }
    else
    {
        float across = 1.0 - input.local.x * input.local.x;
        float along = 1.0 - input.local.y * input.local.y;
        shape = across * across * sqrt(saturate(along));
    }
    float alpha = input.color.a * shape;

    // Scene depth (reverse-Z, resolved single-sample): hide drops behind geometry, fade near surfaces.
    if (state.nearPlane > 0.0)
    {
        float2 screenUv = input.position.xy / max(state.resolution, float2(1.0, 1.0));
        float sceneDepth = sampleTexture(state.depthTexture, SamplerSlot.PointClamp, screenUv).r;
        if (sceneDepth > input.position.z)
            discard;
        float sceneEye = state.nearPlane / max(sceneDepth, 1e-8);
        float dropEye = state.nearPlane / max(input.position.z, 1e-8);
        alpha *= saturate((sceneEye - dropEye) / 0.3);
    }

    if (alpha < 0.002)
        discard;
    return float4(input.color.rgb, alpha);
}

// ---------------------------------------------------------------------------------------------------
// Distant rain veil (rain and hail only; snow has no veil): a full-screen pass that marches each pixel's view ray through the sky-occlusion
// map (out to the scene depth or veilEnd) and turns the open, rain-filled length into a soft veil with
// moving streaks. Looking out from under a roof, the veil starts where the ray leaves the roof's footprint.

struct VeilOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
VeilOutput veilVertex(uint vertexId : SV_VertexID)
{
    VeilOutput output;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    output.uv = uv;
    output.position = float4(uv * 2.0 - 1.0, 0.0, 1.0);
    return output;
}

float3 unproject(FrameConstants frame, float2 ndc, float depth)
{
    float4 clip = float4(ndc, depth, 1.0);
    float4 p = float4(dot(clip, frame.invViewProj0), dot(clip, frame.invViewProj1),
                      dot(clip, frame.invViewProj2), dot(clip, frame.invViewProj3));
    return p.xyz / p.w;
}

float valueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);
    uint2 c = uint2(int2(i) + 32768);
    float a = rand(c.x * 73856093u ^ c.y * 19349663u);
    float b = rand((c.x + 1u) * 73856093u ^ c.y * 19349663u);
    float d = rand(c.x * 73856093u ^ (c.y + 1u) * 19349663u);
    float e = rand((c.x + 1u) * 73856093u ^ (c.y + 1u) * 19349663u);
    return lerp(lerp(a, b, f.x), lerp(d, e, f.x), f.y);
}

[shader("fragment")]
float4 veilFragment(VeilOutput input) : SV_Target0
{
    WeatherState state = *push.state;
    if (state.veilDensity <= 0.0)
        discard;
    FrameConstants frame = *state.frameConstants;

    float2 ndc = input.uv * 2.0 - 1.0;
    float3 nearPoint = unproject(frame, ndc, 1.0);
    float3 farPoint = unproject(frame, ndc, 1e-4);
    float3 direction = normalize(farPoint - nearPoint);

    float maxDistance = state.veilEnd;
    float sceneDepth = sampleTexture(state.depthTexture, SamplerSlot.PointClamp, input.uv).r;
    if (sceneDepth > 0.0)
        maxDistance = min(maxDistance, length(unproject(frame, ndc, sceneDepth)));
    if (maxDistance <= state.veilStart)
        discard;

    // Stratified march with a per-pixel jitter; samples outside the occlusion map count as open sky.
    const int Steps = 20;
    float stepLength = (maxDistance - state.veilStart) / Steps;
    uint pixelSeed = uint(input.position.x) * 1973u + uint(input.position.y) * 9277u;
    float jitter = rand(pixelSeed);
    float open = 0.0;
    float openDistance = 0.0;
    for (int i = 0; i < Steps; i++)
    {
        float t = state.veilStart + (i + jitter) * stepLength;
        if (!skyOccluded(state, direction * t))
        {
            open += stepLength;
            openDistance += t * stepLength;
        }
    }
    if (open <= 0.0)
        discard;

    // Rain seen at a distance is sheets of thin bright lines, not a uniform haze: three streak sheets at
    // different distances (parallax), each a thresholded noise stretched along the fall direction
    // (including the wind lean) and scrolled with the fall speed. Only a little uniform haze remains.
    float meanDistance = openDistance / open;
    float3 velocityWorld = state.right.xyz * state.velocity.x + state.forward.xyz * state.velocity.y -
                           state.down.xyz * state.velocity.z;
    float fallSpeed = max(length(velocityWorld), 1e-3);
    float3 fall = velocityWorld / fallSpeed;
    // Streak coordinates are angles around the camera: azimuth (horizontal position, ~2.5 px per streak at
    // 4K) and elevation scrolled by fallSpeed / distance, so each sheet falls at the angular speed real rain
    // at that distance has (nearer sheets fall faster). The wind lean shears azimuth with elevation.
    float3 up = -state.down.xyz;
    float azimuth = atan2(dot(direction, state.forward.xyz), dot(direction, state.right.xyz));
    float elevation = asin(clamp(dot(direction, up), -1.0, 1.0));
    float horizontalWind = length(velocityWorld - up * dot(velocityWorld, up));
    float lean = horizontalWind / max(abs(dot(velocityWorld, up)), 1e-3);
    float3 windDirection = velocityWorld - up * dot(velocityWorld, up);
    float3 viewRight = normalize(cross(up, direction) + 1e-5);
    float leanSign = dot(windDirection, viewRight) >= 0.0 ? 1.0 : -1.0;
    float streaks = 0.0;
    const float sheetScale[3] = { 0.6, 1.0, 1.7 };
    for (int k = 0; k < 3; k++)
    {
        float d = max(meanDistance * sheetScale[k], state.veilStart);
        float fallAngle = fallSpeed * state.time / d;
        float sheetElevation = elevation + fallAngle;
        float u = (azimuth + leanSign * lean * sheetElevation * 0.5) * 700.0 / sheetScale[k] + k * 17.0;
        float v = sheetElevation * 40.0 / sheetScale[k] + k * 31.0;
        float n = valueNoise(float2(u, v));
        streaks += smoothstep(0.6, 0.9, n) * (1.0 / 3.0);
    }

    float veil = 1.0 - exp(-open * state.veilDensity);
    float alpha = veil * (0.18 + 2.2 * streaks);
    float3 light = frame.ambientColor.rgb * frame.ambientColor.w + frame.sunColor.rgb * frame.sunDirection.w * 0.08;
    float3 color = (light + 0.015) * state.brightness;
    return float4(color, saturate(alpha));
}
