// Phase 6 volumetric lighting: sun and lamp light scattered by the air along each view ray; the sun is shadowed by the
// same cascaded and
// terrain shadow maps as the surfaces (light shafts through trees, between hulls, under overhangs). Half resolution;
// the march is jittered per pixel and per frame (TAA averages it). Density: Mie haze that thins with altitude above
// the planet (none in space or without a planet) plus a share of the stock fog density. The composite adds the result
// after the stock fog (which stays the uniformly lit part).

import Common.Bindless;
import Common.Environment;
import Common.Lighting;

struct PushConstants
{
    FrameConstants* frame;
    uint depthTexture;      // resolved reverse-Z scene depth
    uint steps;             // march steps (Low 12, Medium 24, High 48)
    float maxDistance;      // metres
    float haze;             // sea-level haze scattering coefficient (1/m)
    float fogShare;         // share of the stock fog density that scatters sun light
    float anisotropy;       // Henyey-Greenstein g (forward scattering)
    float strength;         // user multiplier
    float pad;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

struct VertexOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
VertexOutput vertexMain(uint vertexId : SV_VertexID)
{
    VertexOutput output;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    output.uv = uv;
    output.position = float4(uv * 2.0 - 1.0, 0.0, 1.0);
    return output;
}

uint volumeHash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

// Lamps scattered by the air along the whole view ray: integral of lamp radiance x phase x transmittance dt. Stock
// attenuation (LightPoint/LightSpot: hard (1 - d^4)^3 window, polynomial falloff), spot cone with a soft edge, HG
// phase towards the viewer; unshadowed. 2026-12-17: the ray is intersected once with each lamp's range sphere and only
// the chord inside it is sampled (LampSamples jittered points); before, every march step looked up its light cluster
// and looped over that cluster's lamps (0.40 of the pass's 0.58 ms at the user's view; small lamps fell between steps).
static const uint LampSamples = 6;

float3 lampRayInscatter(FrameConstants* frame, float3 direction, float rayLength, float density, float jitter, float g)
{
    if (frame->lightCount == 0)
        return 0.0;
    uint lightCount = min(frame->lightCount, 64u);
    float3 sum = 0.0;
    for (uint i = 0u; i < lightCount; i++)
    {
        float4 positionRange = frame->lights[i].positionRange; // range test before loading the full record
        float range = positionRange.w;
        if (range <= 0.0)
            continue;
        float b = dot(positionRange.xyz, direction);
        float c = dot(positionRange.xyz, positionRange.xyz) - range * range;
        float disc = b * b - c;
        if (disc <= 0.0)
            continue;
        float h = sqrt(disc);
        float t0 = max(b - h, 0.0);
        float t1 = min(b + h, rayLength);
        if (t1 <= t0)
            continue;
        GpuLight light = frame->lights[i];
        bool spot = light.params.w > 0.5;
        float3 forward = spot ? normalize(light.direction.xyz) : float3(0.0, 0.0, 1.0);
        float segment = (t1 - t0) / float(LampSamples);
        float accumulated = 0.0;
        for (uint k = 0u; k < LampSamples; k++)
        {
            float t = t0 + (float(k) + jitter) * segment;
            float3 toLight = positionRange.xyz - direction * t;
            float distanceToLight = length(toLight);
            float d = distanceToLight / range;
            float dq = d * d;
            float attenuation = pow(saturate(1.0 - dq * dq), 3.0) / (1.0 + light.colorFalloff.w * dq);
            float3 L = toLight / max(distanceToLight, 1e-4);
            if (spot)
            {
                float cosAngle = -dot(L, forward);
                // Soft cone edge (the surface path uses the reflector mask texture for this).
                attenuation *= cosAngle < light.params.z
                    ? 0.0 : smoothstep(light.params.z, lerp(light.params.z, 1.0, 0.25), cosAngle);
            }
            float cosTheta = dot(direction, L);
            float phase = (1.0 - g * g) / (4.0 * 3.14159265 * pow(max(1.0 + g * g - 2.0 * g * cosTheta, 1e-4), 1.5));
            accumulated += attenuation * phase * exp(-density * t);
        }
        // Effect lights (stock firework particle lights reach 350-500) would fill the whole fog volume with light;
        // lamp blocks stay <= ~10. Same cap as the reflection-probe light list (SceneLights.ProbeLampMax).
        sum += min(light.colorFalloff.rgb, 10.0) * accumulated * segment;
    }
    return sum * renderSettings[0].tuning1.y;
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    FrameConstants* frame = push.frame;
    float depth = sampleTextureLevel(push.depthTexture, SamplerSlot.PointClamp, input.uv, 0.0).r;
    // Far point: the scene surface, or the march limit for sky pixels.
    float4 clip = float4(input.uv * 2.0 - 1.0, max(depth, 1e-7), 1.0);
    float4 world = float4(dot(clip, frame->invViewProj0), dot(clip, frame->invViewProj1),
                          dot(clip, frame->invViewProj2), dot(clip, frame->invViewProj3));
    // Sky pixels belong to the atmosphere pass (Scene/Atmosphere.slang already integrates the sky's in-scatter, including
    // the sun's glow); adding the clear-air haze on top double counts it: measured against stock (2026-11-01) it desaturated
    // the daytime sky (+12 red) and widened the glow around the sun. The weather-fog share also stays off the sky (stock fog
    // only affects geometry, the sky uses Fog.sky).
    if (depth <= 0.0)
        return float4(0.0, 0.0, 0.0, 1.0);
    float3 farPoint = world.xyz / world.w;
    float rayLength = length(farPoint);
    float3 direction = normalize(farPoint);
    rayLength = min(rayLength, push.maxDistance);

    // Density at sea level: haze only inside an atmosphere, scaled by the camera's altitude (Mie height 1200 m, as the
    // stock atmosphere); plus a share of the stock fog extinction (weather fog).
    float4 planet = frame->planetCenter;
    float haze = 0.0;
    if (planet.w > 0.0)
    {
        float altitude = length(planet.xyz) - planet.w;
        haze = push.haze * exp(-max(altitude, 0.0) / 1200.0);
    }
    // Stock fog is multiplier * (1 - exp(-d * density)) (Common/Environment.slang fogAmount): with the multiplier 0 (space,
    // clear weather) there is no fog at all, so the extinction of that fog is density * multiplier.
    float density = haze + push.fogShare * max(frame->fogParams.x, 0.0) * max(frame->fogParams.y, 0.0);
    if (density <= 0.0 || rayLength <= 0.0)
        return float4(0.0, 0.0, 0.0, 1.0);
    bool sunUp = frame->sunDirection.w > 0.0;

    float3 toSun = -normalize(frame->sunDirection.xyz);
    float cosTheta = dot(direction, toSun);
    float g = push.anisotropy;
    float phase = (1.0 - g * g) / (4.0 * 3.14159265 * pow(max(1.0 + g * g - 2.0 * g * cosTheta, 1e-4), 1.5));

    uint2 pixel = uint2(input.position.xy);
    uint seed = volumeHash(pixel.x * 1973u + pixel.y * 9277u + asuint(frame->jitter.x) * 26699u);
    float jitter = float(seed & 0xffffu) / 65536.0;
    uint steps = max(push.steps, 1u);
    float stepLength = rayLength / float(steps);
    float visibleSum = 0.0;
    float transmittance = 1.0;
    float stepTransmittance = exp(-density * stepLength);
    for (uint i = 0u; i < steps; i++)
    {
        float t = (float(i) + jitter) * stepLength;
        float3 p = direction * t;
        if (sunUp)
            visibleSum += volumeSunVisibility(frame, p) * planetSunOcclusion(frame, p, toSun) * transmittance;
        transmittance *= stepTransmittance;
    }
    float3 lampIntegral = lampRayInscatter(frame, direction, rayLength, density, jitter, 0.3);
    // In-scattered radiance: sum(density * visibility * T * dt) * phase * sun radiance, plus the lamps.
    float3 sunColor = sunUp ? frame->sunColor.rgb * renderSettings[0].tuning0.x * frame->sunDirection.w : float3(0.0);
    float3 inscatter = (sunColor * phase * visibleSum * stepLength + lampIntegral) * density * push.strength;
    return float4(inscatter, transmittance);
}
