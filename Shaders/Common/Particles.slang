// Shared GPU particle data and helpers. The layouts match the public VRage.Render.Particles
// structs (MyGPUEmitterLayoutData / Particle) and are compiled with scalar layout.

import Common.Bindless;
import Common.Environment;

struct Particle
{
    float3 Position;
    uint VariationAndUserFadeMultiplier;
    float3 VelocityDir;
    float VelocityLen;
    float2 Normal;
    float Age;
    uint ShadowAndUserRadiusMultiplier;
    float3 Origin;
    uint Data;
};

struct EmittersStructuredBuffer
{
    float4 Colors[4];
    float2 ColorKeys;
    float AmbientFactor;
    float Scale;
    float Intensity[4];
    float2 IntensityKeys;
    float2 AccelerationKeys;
    float3 AccelerationVector;
    float RadiusVar;
    float3 EmitterSize;
    float EmitterSizeMin;
    float3 Direction;
    float Velocity;
    float VelocityVariance;
    float DirectionInnerCone;
    float DirectionConeVariance;
    float RotationVelocityVariance;
    float Acceleration[4];
    float3 Gravity;
    float Bounciness;
    float ParticleSize[4];
    float2 ParticleSizeKeys;
    uint NumParticlesToEmitThisFrame;
    float ParticleLifeSpan;
    float SoftParticleDistanceScale;
    float StreakMultiplier;
    uint Flags;
    uint TextureIndex1;
    uint TextureIndex2;
    float AnimationFrameTime;
    float HueVar;
    float OITWeightFactor;
    float3x3 RotationMatrix;
    float3 Position;
    float3 PositionDelta;
    float MotionInheritance;
    float3 Angle;
    float ParticleLifeSpanVar;
    float3 AngleVar;
    float RotationVelocity;
    float ParticleThickness[4];
    float2 ParticleThicknessKeys;
    float2 EmissivityKeys;
    float Emissivity[4];
    float RotationVelocityCollisionMultiplier;
    uint CollisionCountToKill;
    float DistanceScalingFactor;
    float ShadowAlphaMultiplier;
    float CameraSoftRadius;
    float UserRadiusMultiplier;
    float UserVelocityMultiplier;
    float UserColorIntensityMultiplier;
    float UserLifeMultiplier;
    float UserFadeMultiplier;
    float _padding1;
    float _padding2;
};

struct ParticleState
{
    float4 viewProj0;
    float4 viewProj1;
    float4 viewProj2;
    float4 viewProj3;
    float4 cameraUp;
    Particle* particles;
    EmittersStructuredBuffer* emitters;
    uint* aliveInput;
    uint* aliveInputCount;
    uint* aliveOutput;
    uint* aliveOutputCount;
    uint* deadList;   // free particle indices (stock dead list)
    uint* deadCount;
    uint* drawArgs;
    uint* simArgs;
    uint* textureSlots;
    float deltaTime;
    float time;
    uint emitterCount;
    uint maxParticles;
    uint frame;
    uint depthTexture;
    float2 resolution;
    float nearPlane;
    float3 cameraDelta;
    FrameConstants* frameConstants;
    // Sky-occlusion map (SkyOcclusionMap): camera-relative reverse-Z orthographic view-projection
    // along planet up, as transposed rows. occlusionTexture == 0 disables the test.
    float4 occlusion0;
    float4 occlusion1;
    float4 occlusion2;
    float4 occlusion3;
    uint occlusionTexture;
    float occlusionBias;
    float2 occlusionPadding;
};

// True when the sky-occlusion map has geometry above this camera-relative position (roof, cave
// ceiling, terrain overhang). Points outside the map count as open sky.
bool IsSkyOccluded(ParticleState state, float3 position)
{
    if (state.occlusionTexture == 0)
        return false;
    float4 p = float4(position, 1.0);
    float3 clip = float3(dot(p, state.occlusion0), dot(p, state.occlusion1), dot(p, state.occlusion2));
    if (any(abs(clip.xy) > 1.0) || clip.z > 1.0)
        return false;
    float2 uv = clip.xy * 0.5 + 0.5;
    float occluder = sampleTextureLevel(state.occlusionTexture, SamplerSlot.PointClamp, uv, 0.0).r;
    return occluder > clip.z + state.occlusionBias;
}

static const uint EMITTERFLAG_STREAKS = 1;
static const uint EMITTERFLAG_COLLIDE = 2;
static const uint EMITTERFLAG_SLEEPSTATE = 4;
static const uint EMITTERFLAG_DEAD = 8;
static const uint EMITTERFLAG_LIGHT = 0x10;
static const uint EMITTERFLAG_VOLUMETRICLIGHT = 0x20;
static const uint EMITTERFLAG_DONOTSIMULATE = 0x80;
static const uint EMITTERFLAG_RANDOM_ROTATION_ENABLED = 0x200;
static const uint EMITTERFLAG_LOCALROTATION = 0x400;
static const uint EMITTERFLAG_LOCALANDCAMERAROTATION = 0x800;
static const uint EMITTERFLAG_ALPHAANISOTROPY = 0x2000;
static const uint EMITTERFLAG_FREEZE_EMIT = 0x40;
static const float PI = 3.14159265359;

float Interpolate(float factor, float2 keys, out int index)
{
    float step = saturate(factor / keys.x) +
        saturate((factor - keys.x) / (keys.y - keys.x)) +
        saturate((factor - keys.y) / (1.0 - keys.y));
    index = int(trunc(step));
    return frac(step);
}

float3 UnpackUV(float2 offset, uint textureIndex1, uint textureIndex2, float lifeSpan, float age, float frameTime)
{
    float3 uvw;
    uint imgOffset = textureIndex1 & ((1u << 12) - 1u);
    textureIndex1 >>= 12;
    uint dimY = textureIndex1 & ((1u << 6) - 1u);
    textureIndex1 >>= 6;
    uint dimX = textureIndex1 & ((1u << 6) - 1u);
    textureIndex1 >>= 6;
    uint texIndex = textureIndex1 & ((1u << 8) - 1u);

    uint frameModulo = textureIndex2 & ((1u << 12) - 1u);
    uint animImageIndex = uint((lifeSpan - age) / max(frameTime, 1e-6));
    uint animImageOffset = frameModulo != 0 ? animImageIndex % frameModulo : 0;
    imgOffset += animImageOffset;

    float2 uvOffset = (offset + 1.0) / 2.0;
    uvw.x = float(imgOffset % max(dimX, 1u)) / max(dimX, 1u) + uvOffset.x / max(dimX, 1u);
    uvw.y = float(imgOffset / max(dimX, 1u)) / max(dimY, 1u) + uvOffset.y / max(dimY, 1u);
    uvw.z = float(texIndex);
    return uvw;
}

uint GetCollisionCount(uint data) { return (data >> 16) & 0xff; }

uint EncodeFloats(float primary, float secondary)
{
    int primaryInt = int(primary * 0xffff);
    int secondaryInt = int(secondary * 0xffff);
    return (uint(secondaryInt) & 0xffff) | (uint(primaryInt) << 16);
}

float DecodePrimary(uint packedValue)
{
    int primaryInt = int((packedValue >> 16) & 0xffff);
    return float(primaryInt) / 0xffff;
}

float DecodeSecondary(uint packedValue)
{
    int secondaryInt = int(packedValue & 0xffff);
    return float(secondaryInt) / 0xffff;
}

float GetRotationVelocity(EmittersStructuredBuffer emitter, Particle pa)
{
    float v = emitter.RotationVelocity + emitter.RotationVelocityVariance * (DecodePrimary(pa.VariationAndUserFadeMultiplier) * 2.0 - 1.0);
    return v * pow(abs(emitter.RotationVelocityCollisionMultiplier), GetCollisionCount(pa.Data));
}

float GetLifetime(EmittersStructuredBuffer emitter, Particle pa)
{
    float fade = DecodeSecondary(pa.VariationAndUserFadeMultiplier);
    float variation = DecodePrimary(pa.VariationAndUserFadeMultiplier) * 2.0 - 1.0;
    if (fade > 0)
        return max((emitter.ParticleLifeSpan + variation * emitter.ParticleLifeSpanVar) * emitter.UserLifeMultiplier, 0);
    return max((emitter.ParticleLifeSpan + variation * emitter.ParticleLifeSpanVar) * emitter.UserLifeMultiplier, 0) / max(fade, 1e-6);
}

float GetLifetimeFactor(EmittersStructuredBuffer emitter, Particle pa)
{
    return 1.0 - saturate(pa.Age / max(GetLifetime(emitter, pa), 1e-6));
}

uint EncodeData(uint emitterIndex, uint collisionCount)
{
    return (emitterIndex & 0xffff) | (collisionCount << 16);
}

uint GetEmitterIndex(uint data) { return data & 0xffff; }

void SetNormal(in out Particle pa, float3 normal)
{
    pa.Normal = normal.xy;
    if (normal.z < 0)
        pa.Data |= 0x40000000;
    else
        pa.Data &= ~0x40000000;
}

float3 GetNormal(Particle pa)
{
    float3 normal = float3(pa.Normal, sqrt(saturate(1.0 - dot(pa.Normal, pa.Normal))));
    if ((pa.Data & 0x40000000) != 0)
        normal.z = -normal.z;
    return normal;
}

float GetRadius(float lifetimeFactor, Particle pa, EmittersStructuredBuffer emitter)
{
    int keyIndex;
    float keyFactor = Interpolate(lifetimeFactor, emitter.ParticleSizeKeys, keyIndex);
    float userRadiusMultiplier = DecodeSecondary(pa.ShadowAndUserRadiusMultiplier) *
                                 DecodeSecondary(pa.VariationAndUserFadeMultiplier);
    return lerp(emitter.ParticleSize[keyIndex], emitter.ParticleSize[keyIndex + 1], keyFactor) *
           emitter.Scale * (1.0 + emitter.RadiusVar) * userRadiusMultiplier;
}

float3x3 CreateFromAxisAngle(float3 axis, float angle)
{
    float x = axis.x, y = axis.y, z = axis.z;
    float s = sin(angle), c = cos(angle);
    float t = 1.0 - c;
    float3x3 m;
    m[0] = float3(t * x * x + c, t * x * y + s * z, t * x * z - s * y);
    m[1] = float3(t * x * y - s * z, t * y * y + c, t * y * z + s * x);
    m[2] = float3(t * x * z + s * y, t * y * z - s * x, t * z * z + c);
    return m;
}

uint Hash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

float Rand(uint seed) { return float(Hash(seed) & 0xffffffu) / 16777216.0; }
