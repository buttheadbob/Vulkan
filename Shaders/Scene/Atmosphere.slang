// Planet atmosphere. Port of the stock AtmosphereCommon.hlsli single-scattering integral
// (Earth-scaled constants, exponential Rayleigh/Mie heights, sun transmittance) with the
// density LUT replaced by a short direct integration. The proxy is a unit sphere scaled to the
// atmosphere top; the fragment keeps only the hemisphere facing the camera so the pass can be
// drawn with culling disabled and the depth buffer read-only.

import Common.Bindless;
import Common.Environment;

static const float PI = 3.14159265359;
static const float EARTH_RADIUS = 6360000.0;
static const float3 EARTH_RAYLEIGH = float3(5.8e-06, 1.35e-05, 3.31e-05);
static const float EARTH_MIE = 2.0e-05;
static const float EARTH_RAYLEIGH_HEIGHT = 8000.0;
static const float EARTH_MIE_HEIGHT = 1200.0;
static const int VIEW_STEPS = 4; // stock HQ variant PASS_COUNT (LQ 1, MQ 2); was 8, which was bluer-deficient vs stock near the horizon
static const int LIGHT_STEPS = 6;

struct AtmosphereVertex
{
    [[vk::location(0)]] float3 position;
};

struct PushConstants
{
    FrameConstants* frame;
    float4 centerAndRadius; // xyz: planet centre camera-relative, w: atmosphere top radius
    float4 radii;           // x: ground radius, y: atmosphere radius, z: planet scale, w: atmosphere scale
    float4 scattering;      // xyz: Rayleigh beta, w: Rayleigh height
    float4 mie;             // xyz: Mie beta, w: Mie height
    float4 params;          // x: Mie G, y: intensity, z: camera inside atmosphere, w: desaturation (probe)
    float4 aerial;          // x: FogIntensity (aerial perspective on geometry beyond 1 km), yzw unused
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

struct VertexOutput
{
    float4 position : SV_Position;
    float3 worldPosition : TEXCOORD0;
};

[shader("vertex")]
VertexOutput vertexMain(AtmosphereVertex vertex)
{
    float3 world = push.centerAndRadius.xyz + vertex.position * push.centerAndRadius.w;
    float4 p = float4(world, 1.0);
    VertexOutput output;
    output.position = float4(dot(p, push.frame->viewProj0),
                             dot(p, push.frame->viewProj1),
                             dot(p, push.frame->viewProj2),
                             dot(p, push.frame->viewProj3));
    output.worldPosition = world;
    return output;
}

void raySphere(float3 origin, float3 direction, float3 center, float radius, out float2 t)
{
    origin -= center;
    float a = dot(direction, direction);
    float b = 2.0 * dot(origin, direction);
    float c = dot(origin, origin) - radius * radius;
    float d = b * b - 4.0 * a * c;
    if (d >= 0.0)
    {
        d = sqrt(d);
        t = float2(-b - d, -b + d) / (2.0 * a);
    }
    else
    {
        t = -1.0;
    }
}

float phaseRayleigh(float cosTheta)
{
    return 0.75 + 0.75 * cosTheta * cosTheta;
}

float phaseMie(float cosTheta)
{
    // Stock PhaseMie uses MieG as is (the game sends 0.99983): clamping it to 0.999 made (1 - g^2) ~6x too large and the sun glow
    // ~6x too bright and wide.
    float g = clamp(push.params.x, -0.99999, 0.99999);
    float gSq = g * g;
    return (1.5 - 1.5 * gSq) * (1.0 + cosTheta * cosTheta) /
           (2.0 + gSq) /
           max(pow(abs(1.0 + gSq - 2.0 * g * cosTheta), 1.5), 0.0001);
}

float2 densityAtHeight(float height)
{
    return exp(-height / float2(max(push.scattering.w, 1.0), max(push.mie.w, 1.0)));
}

// Optical depth from p1 to p2 for the exponential Rayleigh/Mie atmosphere. Mirrors stock
// ComputeOpticalDepth (0.5 * (initial + 2 * trapezoid)).
float2 opticalDepth(float3 p1, float3 p2, float3 center, float ground, float atmosphereScale)
{
    float startHeight = length(p1 - center) - ground;
    float rayLength = length(p1 - p2);
    if (rayLength < 0.01)
        return 0.0;

    float3 rayDir = normalize(p2 - p1);
    float2 total = densityAtHeight(startHeight) * (rayLength / LIGHT_STEPS);
    float previous = 0.0;
    for (int i = 1; i <= LIGHT_STEPS; i++)
    {
        float partial = (rayLength / LIGHT_STEPS) * i;
        float3 p = p1 + rayDir * partial;
        float stepLength = partial - previous;
        previous = partial;
        float height = (length(p - center) - ground) / atmosphereScale;
        total += 2.0 * stepLength * densityAtHeight(height);
    }
    return 0.5 * total;
}

// Stock density LUT lookup (AtmosphereCommon.hlsli GetOpticalDepthFromTexture + GetUvFromPoints): the table built by
// Render/Scene/AtmosphereLut.cs, bilinear with the texel-centre convention of a clamped linear sampler (fetched manually,
// so the 32-bit float format needs no filtering support). p1/p2 relative to the planet centre.
float2 lutOpticalDepth(float3 p1, float3 p2, float3 center, float ground, float atmosphereRadius, float atmosphereScale)
{
    float3 fromCenter = p1 - center;
    float heightLength = length(fromCenter);
    float2 uv;
    uv.x = (heightLength - ground) / atmosphereScale / (atmosphereRadius - ground);
    uv.y = 0.5 * dot(fromCenter / heightLength, normalize(p2 - p1)) + 0.5;
    uint slot = uint(push.aerial.y);
    uint width, height;
    textures[NonUniformResourceIndex(slot)].GetDimensions(width, height);
    float2 position = clamp(uv, 0.0, 1.0) * float2(width, height) - 0.5;
    float2 base = floor(position);
    float2 f = position - base;
    int2 i0 = clamp(int2(base), int2(0, 0), int2(width - 1, height - 1));
    int2 i1 = clamp(int2(base) + 1, int2(0, 0), int2(width - 1, height - 1));
    float2 a = textures[NonUniformResourceIndex(slot)].Load(int3(i0.x, i0.y, 0)).rg;
    float2 b = textures[NonUniformResourceIndex(slot)].Load(int3(i1.x, i0.y, 0)).rg;
    float2 c = textures[NonUniformResourceIndex(slot)].Load(int3(i0.x, i1.y, 0)).rg;
    float2 d = textures[NonUniformResourceIndex(slot)].Load(int3(i1.x, i1.y, 0)).rg;
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

float3 sunTransmittanceLut(float3 p1, float3 p2, float3 center, float ground, float atmosphereRadius, float atmosphereScale)
{
    if (length(p1 - p2) < 1.0)
        return 1.0;
    float2 od = lutOpticalDepth(p1, p2, center, ground, atmosphereRadius, atmosphereScale);
    float3 tau = push.scattering.xyz * od.x + (push.mie.xyz * 0.9) * od.y;
    return exp(-tau);
}

float3 sunTransmittance(float3 p1, float3 p2, float3 center, float ground, float atmosphereScale)
{
    if (length(p1 - p2) < 1.0)
        return 1.0;
    float2 od = opticalDepth(p1, p2, center, ground, atmosphereScale);
    float3 tau = push.scattering.xyz * od.x + (push.mie.xyz * 0.9) * od.y;
    return exp(-tau);
}

// Single-scattering in-scatter (stock ComputeAtmosphere) along the camera-relative unit ray rd, from the
// camera (or the atmosphere entry) to the atmosphere exit, the ground, or `limit` (planet-scaled units),
// whichever is nearest. withMie = false drops the Mie term (stock does so for geometry).
bool computeInscatter(float3 rd, float limit, bool withMie, out float3 integral)
{
    integral = 0.0;
    float3 center = push.centerAndRadius.xyz;
    float planetScale = max(push.radii.z, 1.0e-6);
    float3 centerE = center / planetScale;
    float3 ro = 0.0;
    float atmosphereRadius = push.radii.y / planetScale;
    float groundRadius = push.radii.x / planetScale;
    float atmosphereScale = max(push.radii.w, 1.0e-4);

    float2 viewIntersection;
    raySphere(ro, rd, centerE, atmosphereRadius, viewIntersection);
    if (viewIntersection.y <= 0.0)
        return false;

    float2 groundIntersection;
    raySphere(ro, rd, centerE, groundRadius, groundIntersection);

    float end = min(viewIntersection.y, limit);
    if (groundIntersection.x > 0.0)
        end = min(end, groundIntersection.x);
    float start = max(viewIntersection.x, 0.0);
    if (end <= start)
        return false;

    float3 Pa = rd * start;
    float3 Pb = rd * end * 0.999;
    if (dot(Pa, Pa) > dot(Pb, Pb))
        return false;

    float3 L = -normalize(push.frame->sunDirection.xyz);
    float cosTheta = dot(rd, L);
    float3 preRayleigh = phaseRayleigh(cosTheta) * push.scattering.xyz / (4.0 * PI);
    float3 preMie = withMie ? phaseMie(cosTheta) * push.mie.xyz / (4.0 * PI) : float3(0.0, 0.0, 0.0);

    float totalLength = length(Pa - Pb);
    float stepLength = totalLength / VIEW_STEPS;
    float halfStep = 0.5 * stepLength;

    float3 totalRayleigh = 0.0;
    float3 totalMie = 0.0;
    float3 previousRayleigh = 0.0;
    float3 previousMie = 0.0;
    float3 accumulatedTau = 0.0;
    float2 previousDensity = 0.0;

    for (int i = 0; i <= VIEW_STEPS; i++)
    {
        float3 p = Pa + rd * stepLength * i;

        float2 lightIntersection;
        raySphere(p, L, centerE, atmosphereRadius, lightIntersection);
        if (lightIntersection.y < 0.0)
            continue;
        // The planet blocks the sun for this sample (night side, twilight). Stock's transmittance LUT is integrated
        // with many steps, so a light ray through the ground has ~zero transmittance; our 6-step integral could step
        // over a grazing intersection and light the whole upper atmosphere at night (uniform blue haze hiding the
        // skybox). The density still accumulates for the view-ray transmittance below.
        // Soft edge: by how much the sun ray misses (or enters) the ground sphere, +-1.5 % of its radius (stock's LUT
        // interpolation is soft too; a hard test drew a sharp shadow line across the sky).
        float closest = dot(centerE - p, L);
        float sunVisibility = 1.0;
        if (closest > 0.0)
        {
            float missDistance = length(p + L * closest - centerE);
            sunVisibility = smoothstep(groundRadius * 0.985, groundRadius * 1.015, missDistance);
        }

        float3 pc = p + L * lightIntersection.y;
        float height = max((length(p - centerE) - groundRadius) / atmosphereScale, 0.0);
        float2 density = densityAtHeight(height);

        if (i > 0)
        {
            float2 stepDensity = (density + previousDensity) * halfStep;
            accumulatedTau += push.scattering.xyz * stepDensity.x + (push.mie.xyz * 0.9) * stepDensity.y;
        }

        // With the stock LUT (push.aerial.y = its slot) the sun transmittance is exactly stock's, which already blacks out
        // rays through the planet; the own integration + soft shadow test below is the fallback until the LUT exists.
        float3 transmittance = push.aerial.y > 0.5
            ? sunTransmittanceLut(p, pc, centerE, groundRadius, atmosphereRadius, atmosphereScale) * exp(-accumulatedTau)
            : (sunVisibility <= 0.0
                ? float3(0.0, 0.0, 0.0)
                : sunVisibility * sunTransmittance(p, pc, centerE, groundRadius, atmosphereScale) * exp(-accumulatedTau));
        float3 rayleigh = density.x * transmittance;
        float3 mie = density.y * transmittance;

        if (i > 0)
        {
            totalRayleigh += (rayleigh + previousRayleigh) * halfStep;
            totalMie += (mie + previousMie) * halfStep;
        }

        previousRayleigh = rayleigh;
        previousMie = mie;
        previousDensity = density;
    }

    integral = preRayleigh * totalRayleigh + preMie * totalMie;
    return true;
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    float3 center = push.centerAndRadius.xyz;
    float3 rayDir = normalize(input.worldPosition);
    float3 normal = normalize(input.worldPosition - center);
    bool inside = push.params.z > 0.5;
    bool visible = inside ? dot(normal, rayDir) > 0.0 : dot(normal, rayDir) < 0.0;
    if (!visible)
        discard;

    float3 integral;
    if (!computeInscatter(rayDir, 1.0e30, true, integral))
        discard;
    // Stock: lerp(integral, ToGrayScale(integral), DesaturationFactor) (forward/probe only).
    float gray = dot(integral, float3(0.2126, 0.7152, 0.0722));
    integral = lerp(integral, float3(gray, gray, gray), saturate(push.params.w));
    float3 color = integral * max(push.params.y, 0.0);
    // Stock AtmosphereCommon: Fog(color, 0, depth, Fog.atmo); sky pixels have a far depth (clamped to 1000 m).
    color *= 1.0 - fogAmount(*push.frame, 1000.0, push.frame->fogParams.w);

    return float4(color, 1.0);
}

// ---------------------------------------------------------------------------------------------------
// Aerial perspective (stock AtmosphereGBuffer on geometry pixels): a full-screen pass over the resolved
// scene depth. Geometry beyond 1 km gets the Rayleigh in-scatter along the ray up to the surface, faded in
// over the next kilometre and scaled by the atmosphere's FogIntensity (stock removes Mie for geometry). Sky
// pixels are left to the proxy-sphere pass.

static const float ATMOSPHERE_DISTANCE_MIN = 1000.0;

struct AerialOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
AerialOutput aerialVertex(uint vertexId : SV_VertexID)
{
    AerialOutput output;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    output.uv = uv;
    output.position = float4(uv * 2.0 - 1.0, 0.0, 1.0);
    return output;
}

[shader("fragment")]
float4 aerialFragment(AerialOutput input) : SV_Target0
{
    FrameConstants frame = *push.frame;
    float depth = sampleTexture(frame.sceneDepth, SamplerSlot.PointClamp, input.uv).r;
    if (depth <= 0.0)
        discard;

    float4 clip = float4(input.uv * 2.0 - 1.0, depth, 1.0);
    float4 p = float4(dot(clip, frame.invViewProj0), dot(clip, frame.invViewProj1),
                      dot(clip, frame.invViewProj2), dot(clip, frame.invViewProj3));
    float3 position = p.xyz / p.w;
    float distance = length(position);
    float t = saturate((distance - ATMOSPHERE_DISTANCE_MIN) / 1000.0) * push.aerial.x;
    if (t <= 0.0)
        discard;

    float planetScale = max(push.radii.z, 1.0e-6);
    float3 integral;
    if (!computeInscatter(position / distance, distance / planetScale, false, integral))
        discard;
    float fog = fogAmount(*push.frame, distance, push.frame->fogParams.w); // stock Fog(color, 0, depth, Fog.atmo)
    return float4(integral * max(push.params.y, 0.0) * t * (1.0 - fog), 1.0);
}
