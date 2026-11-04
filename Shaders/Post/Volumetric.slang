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

// Lamps scattered by the air at p (camera-relative, on this pixel's view ray, so the screen-space light clusters
// apply): stock attenuation (LightPoint/LightSpot: hard (1 - d^4)^3 window, polynomial falloff), spot cone and
// reflector mask as Common/Lighting.slang, isotropic-ish phase towards the viewer. Unshadowed.
float3 lampInscatter(FrameConstants* frame, float3 p, float3 direction, float g)
{
    if (frame->lightCount == 0)
        return 0.0;
    uint lightCount = min(frame->lightCount, 64u);
    uint2 mask = clusterLightMask(frame, p);
    if (lightCount < 32u)
    {
        mask.x &= (1u << lightCount) - 1u;
        mask.y = 0u;
    }
    else if (lightCount < 64u)
        mask.y &= (1u << (lightCount - 32u)) - 1u;
    float3 sum = 0.0;
    for (uint word = 0; word < 2; word++)
    {
        uint bits = word == 0 ? mask.x : mask.y;
        while (bits != 0u)
        {
            uint i = word * 32u + firstbitlow(bits);
            bits &= bits - 1u;
            GpuLight light = frame->lights[i];
            float3 toLight = light.positionRange.xyz - p;
            float distanceToLight = length(toLight);
            float range = light.positionRange.w;
            if (distanceToLight >= range || range <= 0.0)
                continue;
            float3 L = toLight / max(distanceToLight, 1e-4);
            float d = distanceToLight / range;
            float dq = d * d;
            float attenuation = pow(saturate(1.0 - dq * dq), 3.0) / (1.0 + light.colorFalloff.w * dq);
            if (light.params.w > 0.5)
            {
                float3 forward = normalize(light.direction.xyz);
                float cosAngle = -dot(L, forward);
                if (cosAngle < light.params.z)
                    continue;
                // Soft cone edge (the surface path uses the reflector mask texture for this).
                attenuation *= smoothstep(light.params.z, lerp(light.params.z, 1.0, 0.25), cosAngle);
            }
            float cosTheta = dot(direction, L);
            float phase = (1.0 - g * g) / (4.0 * 3.14159265 * pow(max(1.0 + g * g - 2.0 * g * cosTheta, 1e-4), 1.5));
            sum += light.colorFalloff.rgb * attenuation * phase;
        }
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
    float3 lampSum = 0.0;
    float transmittance = 1.0;
    float stepTransmittance = exp(-density * stepLength);
    // Lamps only matter near the camera (ranges of a few to tens of metres): every other step beyond 60 m is enough.
    for (uint i = 0u; i < steps; i++)
    {
        float t = (float(i) + jitter) * stepLength;
        float3 p = direction * t;
        if (sunUp)
            visibleSum += sunShadowFactor(frame, p, toSun, toSun) * planetSunOcclusion(frame, p, toSun) * transmittance;
        if (t < 60.0 || (i & 1u) == 0u)
            lampSum += lampInscatter(frame, p, direction, 0.3) * transmittance * (t < 60.0 ? 1.0 : 2.0);
        transmittance *= stepTransmittance;
    }
    // In-scattered radiance: sum(density * visibility * T * dt) * phase * sun radiance, plus the lamps.
    float3 sunColor = sunUp ? frame->sunColor.rgb * renderSettings[0].tuning0.x * frame->sunDirection.w : float3(0.0);
    float3 inscatter = (sunColor * phase * visibleSum + lampSum) * density * stepLength * push.strength;
    return float4(inscatter, transmittance);
}
