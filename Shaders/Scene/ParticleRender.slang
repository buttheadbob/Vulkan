// Stock-style billboard/streak rendering for GPU particles (stock GPUParticles/Render.hlsl): emitter colour keys,
// hue variation, lighting flags, soft depth fade and the stock particle atlas. fragmentOit writes the stock weighted
// OIT targets (default, composited with glass); fragmentMain is the older premultiplied blend over the opaque scene
// (VULKAN_PARTICLE_BLEND=1, for comparisons).

import Common.Bindless;
import Common.Environment;
import Common.Particles;
import Common.Oit;

struct PushConstants
{
    ParticleState* state;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

struct VertexOutput
{
    float4 position : SV_Position;
    float3 texCoord : TEXCOORD0;
    float4 color : COLOR0;
    float2 fades : TEXCOORD1; // x: soft distance scale, y: camera fade radius
    float fogDistance : TEXCOORD2;
    float oitWeight : TEXCOORD3; // emitter OITWeightFactor (stock Extras.x)
};


// Hue in [0, 1], saturation and value; standard branchless conversions.
float3 RgbToHsv(float3 rgb)
{
    float4 k = float4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
    float4 p = rgb.g < rgb.b ? float4(rgb.b, rgb.g, k.w, k.z) : float4(rgb.g, rgb.b, k.x, k.y);
    float4 q = rgb.r < p.x ? float4(p.x, p.y, p.w, rgb.r) : float4(rgb.r, p.y, p.z, p.x);
    float d = q.x - min(q.w, q.y);
    const float e = 1.0e-10;
    return float3(abs(q.z + (q.w - q.y) / (6.0 * d + e)), d / (q.x + e), q.x);
}

float3 HsvToRgb(float3 hsv)
{
    float3 p = abs(frac(hsv.xxx + float3(1.0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0 - 3.0);
    return hsv.z * lerp(float3(1.0, 1.0, 1.0), saturate(p - 1.0), hsv.y);
}

[shader("vertex")]
VertexOutput vertexMain(uint vertexId : SV_VertexID)
{
    ParticleState state = *push.state;
    uint particleIndex = vertexId / 4;
    uint cornerIndex = vertexId % 4;
    uint aliveCount = min(*state.aliveOutputCount, state.maxParticles);
    if (particleIndex >= aliveCount)
        return (VertexOutput)0;
    uint aliveIndex = aliveCount - particleIndex - 1;
    uint index = state.aliveOutput[aliveIndex];
    Particle pa = state.particles[index];
    EmittersStructuredBuffer emitter = state.emitters[GetEmitterIndex(pa.Data)];

    float lifetimeFactor = GetLifetimeFactor(emitter, pa);
    float variation = DecodePrimary(pa.VariationAndUserFadeMultiplier) * 2.0 - 1.0;
    float userFade = DecodeSecondary(pa.VariationAndUserFadeMultiplier);
    float distance = max(length(pa.Position), 1e-4);
    float3 cameraVector = pa.Position / distance;

    float radius = GetRadius(lifetimeFactor, pa, emitter) * (distance * emitter.DistanceScalingFactor + 1.0);

    const float2 offsets[4] =
    {
        float2(-1, 1),
        float2(1, 1),
        float2(-1, -1),
        float2(1, -1),
    };
    float2 offset = offsets[cornerIndex];
    float3 uv = UnpackUV(offset, emitter.TextureIndex1, emitter.TextureIndex2,
                         GetLifetime(emitter, pa), pa.Age, emitter.AnimationFrameTime);

    float3 worldPosition;
    if ((emitter.Flags & EMITTERFLAG_STREAKS) != 0)
    {
        float3 viewVelocity = pa.VelocityDir * pa.VelocityLen * emitter.StreakMultiplier / 2.0;
        float velocityLength = max(length(viewVelocity), 1e-4);
        float3 extrusion = viewVelocity / velocityLength;
        float3 tangent = normalize(cross(cameraVector, extrusion));
        float3 corner = pa.Position + velocityLength * radius * (offset.y + 1.0) * extrusion +
                        radius * offset.x * tangent;
        worldPosition = corner;
    }
    else
    {
        int keyIndex;
        float keyFactor = Interpolate(lifetimeFactor, emitter.ParticleThicknessKeys, keyIndex);
        float thickness = lerp(emitter.ParticleThickness[keyIndex],
                               emitter.ParticleThickness[keyIndex + 1], keyFactor);
        float s, c;
        float rotationVelocity = GetRotationVelocity(emitter, pa);
        sincos(lifetimeFactor * rotationVelocity +
               (((emitter.Flags & EMITTERFLAG_RANDOM_ROTATION_ENABLED) != 0) ? PI * variation : 0.0),
               s, c);
        float2x2 rotation = float2x2(float2(c, -s), float2(s, c));
        offset *= float2(radius, radius * thickness);
        offset = mul(offset, rotation);
        float2 localVertex = offset;

        float3x3 billboard;
        if ((emitter.Flags & (EMITTERFLAG_LOCALROTATION | EMITTERFLAG_LOCALANDCAMERAROTATION)) != 0)
        {
            float3 angle = emitter.Angle + emitter.AngleVar * variation;
            float3x3 rotMat = mul(mul(CreateFromAxisAngle(emitter.RotationMatrix[0], angle.x),
                                      CreateFromAxisAngle(emitter.RotationMatrix[1], angle.y)),
                                  CreateFromAxisAngle(-emitter.RotationMatrix[2], angle.z));
            billboard = mul(emitter.RotationMatrix, rotMat);
        }
        else
        {
            float3 look = -cameraVector;
            float3 upHint = state.cameraUp.xyz;
            if (dot(upHint, upHint) < 1e-6 || abs(dot(upHint, look)) > 0.98)
                upHint = abs(look.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0);
            float3 right = normalize(cross(upHint, look));
            float3 up = cross(look, right);
            billboard = float3x3(right, up, look);
        }
        worldPosition = mul(float3(localVertex, 0.0), billboard) + pa.Position;
    }

    int colorKeyIndex;
    float colorKeyFactor = Interpolate(lifetimeFactor, emitter.ColorKeys, colorKeyIndex);
    float4 color = lerp(emitter.Colors[colorKeyIndex], emitter.Colors[colorKeyIndex + 1], colorKeyFactor);
    // Stock per-particle hue variation (Render.hlsl): HueVar is clamped to [0, 1] on the CPU and shifts the
    // un-premultiplied hue by HueVar * variation (variation in [-1, 1]), saturated. This is what turns the red
    // Streaks/Flares of Explosion_Firework_Rainbow into a rainbow.
    if (color.a > 0.0 && emitter.HueVar > 0.0)
    {
        float3 hsv = RgbToHsv(color.rgb / color.a);
        hsv.x = saturate(hsv.x + emitter.HueVar * variation);
        color.rgb = HsvToRgb(hsv) * color.a;
    }

    int intensityKeyIndex;
    float intensityKeyFactor = Interpolate(lifetimeFactor, emitter.IntensityKeys, intensityKeyIndex);
    float intensity = lerp(emitter.Intensity[intensityKeyIndex], emitter.Intensity[intensityKeyIndex + 1],
                           intensityKeyFactor) * emitter.UserColorIntensityMultiplier * userFade;

    int emissivityKeyIndex;
    float emissivityKeyFactor = Interpolate(lifetimeFactor, emitter.EmissivityKeys, emissivityKeyIndex);
    float emissivity = lerp(emitter.Emissivity[emissivityKeyIndex], emitter.Emissivity[emissivityKeyIndex + 1],
                            emissivityKeyFactor);

    float3 litColor = 0.0;
    if ((emitter.Flags & (EMITTERFLAG_LIGHT | EMITTERFLAG_VOLUMETRICLIGHT)) != 0)
    {
        float shadow = DecodePrimary(pa.ShadowAndUserRadiusMultiplier);
        float3 dirLight = state.frameConstants->sunColor.rgb * state.frameConstants->sunDirection.w *
                          renderSettings[0].tuning0.x;
        if ((emitter.Flags & EMITTERFLAG_VOLUMETRICLIGHT) != 0)
        {
            float3 lightAxis = GetNormal(pa);
            float3 lightDirection = -normalize(state.frameConstants->sunDirection.xyz);
            float3 axis = normalize(cross(lightAxis, lightDirection));
            float3 planeNormal = cross(axis, lightAxis) + axis * dot(axis, lightAxis);
            float4 plane = float4(planeNormal, -dot(planeNormal, pa.Origin));
            dirLight *= saturate(dot(plane, float4(worldPosition, 1.0)));
        }
        float3 ambientLight = state.frameConstants->ambientColor.rgb * state.frameConstants->ambientColor.w *
                              emitter.AmbientFactor;
        litColor = shadow * dirLight + ambientLight;
        color.a *= lerp(emitter.ShadowAlphaMultiplier, 1.0, shadow);
    }
    else
    {
        litColor = 1.0;
    }

    VertexOutput output;
    output.position = float4(dot(float4(worldPosition, 1.0), state.viewProj0),
                             dot(float4(worldPosition, 1.0), state.viewProj1),
                             dot(float4(worldPosition, 1.0), state.viewProj2),
                             dot(float4(worldPosition, 1.0), state.viewProj3));
    output.texCoord = uv;
    output.color = float4(color.rgb * (intensity * litColor + emissivity), color.a);
    output.fades = float2(emitter.SoftParticleDistanceScale, emitter.CameraSoftRadius);
    output.fogDistance = length(pa.Position);
    output.oitWeight = emitter.OITWeightFactor;
    return output;
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    ParticleState state = *push.state;
    uint textureIndex = uint(input.texCoord.z) & 0xffu;
    uint slot = state.textureSlots[textureIndex];
    float4 sample = sampleTexture(slot, SamplerSlot.LinearClamp, input.texCoord.xy);
    float4 color = sample * input.color;

    if (state.nearPlane > 0.0)
    {
        // Soft particles: compare the particle depth with the resolved opaque scene depth. The
        // scene depth is reverse-Z (1 near, 0 far), so a larger stored depth means the opaque
        // surface is in front of the particle. Linearize with the infinite reverse-Z projection
        // (near / depth).
        float2 screenUv = input.position.xy / max(state.resolution, float2(1.0, 1.0));
        float sceneDepth = sampleTexture(state.depthTexture, SamplerSlot.PointClamp, screenUv).r;
        float particleDepth = input.position.z;
        if (sceneDepth > particleDepth + 1e-6)
            discard;

        float sceneEye = state.nearPlane / max(sceneDepth, 1e-8);
        float particleEye = state.nearPlane / max(particleDepth, 1e-8);
        float soft = saturate((sceneEye - particleEye) / max(input.fades.x * 0.3, 1e-3));
        float cameraFade = saturate(particleEye - input.fades.y);
        color *= soft * cameraFade; // premultiplied: fade colour and coverage together
    }

    // Premultiplied fog: lerp(rgb, fogColour * alpha, amount), so additive particles (alpha 0) fade out too.
    float fog = fogAmount(*state.frameConstants, input.fogDistance, state.frameConstants->fogParams.y);
    color.rgb = lerp(color.rgb, state.frameConstants->fogColor.rgb * color.a, fog);
    if (all(color < 0.0005))
        discard;
    return color;
}

struct OitOutput
{
    float4 accum : SV_Target0;  // premultiplied colour/alpha x weight, additive
    float reveal : SV_Target1;  // alpha; the reveal target blends dst *= (1 - src)
};

// Stock path (GPUParticles/Render.hlsl + OIT/Globals.hlsli WeightedOITCendos): particles are composited with the
// glass in the weighted-blended OIT targets, so sparks in front of a window stay in front of it. Like stock, fully
// transparent (alpha 0) particle colours are clipped and overlapping particles resolve to their weighted average.
[shader("fragment")]
OitOutput fragmentOit(VertexOutput input)
{
    ParticleState state = *push.state;
    uint textureIndex = uint(input.texCoord.z) & 0xffu;
    uint slot = state.textureSlots[textureIndex];
    float4 sample = sampleTexture(slot, SamplerSlot.LinearClamp, input.texCoord.xy);
    float4 color = sample * input.color;

    float particleEye = input.fogDistance;
    if (state.nearPlane > 0.0)
    {
        // Soft particles + camera fade against the resolved reverse-Z scene depth (stock CalcSoftParticle).
        float2 screenUv = input.position.xy / max(state.resolution, float2(1.0, 1.0));
        float sceneDepth = sampleTexture(state.depthTexture, SamplerSlot.PointClamp, screenUv).r;
        float particleDepth = input.position.z;
        if (sceneDepth > particleDepth + 1e-6)
            discard;
        float sceneEye = state.nearPlane / max(sceneDepth, 1e-8);
        particleEye = state.nearPlane / max(particleDepth, 1e-8);
        float soft = saturate((sceneEye - particleEye) / max(input.fades.x * 0.3, 1e-3));
        float cameraFade = saturate(particleEye - input.fades.y);
        color *= soft * cameraFade;
    }

    if (color.a < 0.0001)
        discard;
    if (color.a > 0.001)
        color.rgb = applyFog(*state.frameConstants, color.rgb / color.a, input.fogDistance,
                             state.frameConstants->fogParams.y) * color.a;

    // Stock weight: nearer and more opaque particles dominate; linearZ is the (negative) view depth.
    float weight = oitWeight(color.a, particleEye, input.oitWeight);

    OitOutput output;
    output.accum = color * weight;
    output.reveal = color.a;
    return output;
}
