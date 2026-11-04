// GPU particle simulation for the stock particle effect data. Emit, simulate and the indirect
// argument setup are separate compute entry points so the CPU can record them before the main
// dynamic rendering pass. Like stock, free particles live in a dead list and the alive list is
// ping-ponged: this frame's simulation output is the next frame's input (the CPU swaps the
// pointers), so only live particles are simulated.

import Common.Bindless;
import Common.Environment;
import Common.Particles;

struct PushConstants
{
    ParticleState* state;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

[shader("compute")]
[numthreads(256, 1, 1)]
void resetMain(uint3 id : SV_DispatchThreadID)
{
    ParticleState state = *push.state;
    if (id.x >= state.maxParticles)
        return;
    state.particles[id.x] = (Particle)0;
    state.deadList[id.x] = id.x;
    if (id.x == 0)
    {
        *state.aliveInputCount = 0;
        *state.aliveOutputCount = 0;
        *state.deadCount = state.maxParticles;
        state.drawArgs[0] = 0;
        state.drawArgs[1] = 1;
        state.drawArgs[2] = 0;
        state.drawArgs[3] = 0;
        state.drawArgs[4] = 0;
        state.simArgs[0] = 0;
        state.simArgs[1] = 1;
        state.simArgs[2] = 1;
    }
}

[shader("compute")]
[numthreads(128, 8, 1)]
void emitMain(uint3 id : SV_DispatchThreadID)
{
    ParticleState state = *push.state;
    uint emitterIndex = id.y;
    if (emitterIndex >= state.emitterCount)
        return;

    EmittersStructuredBuffer emitter = state.emitters[emitterIndex];
    if (id.x >= emitter.NumParticlesToEmitThisFrame)
        return;

    // Consume a free index; when the pool is exhausted the decrement is undone and nothing is emitted.
    uint available;
    InterlockedAdd(state.deadCount[0], 0xffffffffu, available);
    if (available == 0u || available > state.maxParticles)
    {
        InterlockedAdd(state.deadCount[0], 1u);
        return;
    }
    uint slot = state.deadList[available - 1u];
    if (slot >= state.maxParticles)
        return;
    uint seed = state.frame * 747796405u + uint(state.time * 1000.0) +
                id.x * 9781u + emitterIndex * 6271u;

    Particle pa = (Particle)0;
    pa.Data = EncodeData(emitterIndex, 0);
    float variation = Rand(seed + 1u);
    pa.VariationAndUserFadeMultiplier = EncodeFloats(variation, emitter.UserFadeMultiplier);

    float3 localDirection = normalize(emitter.Direction);
    if (dot(localDirection, localDirection) < 1e-6)
        localDirection = float3(0, 0, -1);
    float3 particleDirection = localDirection;
    float3 upVec = float3(0, 0, -1);

    float phi = Rand(seed + 2u) * 2.0 * PI;
    float cosTheta = lerp(cos(emitter.DirectionConeVariance * 0.5),
                          cos(emitter.DirectionConeVariance * emitter.DirectionInnerCone * 0.5),
                          Rand(seed + 3u));
    float u = lerp(emitter.EmitterSizeMin, 1.0, Rand(seed + 4u));
    float theta = acos(clamp(cosTheta, -1.0, 1.0));
    float r = emitter.Scale * pow(max(u, 0.0), 1.0 / 3.0);
    float3 coneVec = float3(r * sin(theta) * cos(phi),
                            r * sin(theta) * sin(phi),
                            r * cos(theta));

    float3 axis = cross(upVec, particleDirection);
    float axisLength = length(axis);
    if (axisLength < 1e-4)
    {
        particleDirection = coneVec * sign(particleDirection.z);
    }
    else
    {
        axis /= axisLength;
        float angle = -acos(clamp(dot(upVec, particleDirection), -1.0, 1.0));
        float3x3 mat = CreateFromAxisAngle(axis, angle);
        particleDirection = mul(coneVec, mat);
    }

    float3 localPos = particleDirection * emitter.EmitterSize;
    float3 emitterPos = mul(localPos, emitter.RotationMatrix) + emitter.Position;
    // Stock Emit.hlsl motion interpolation: this frame's particles are spread evenly back along the emitter's
    // movement (PositionDelta is non-zero only for "Motion interpolation" generations), so a fast emitter (firework
    // trail, missile smoke) leaves a continuous trail instead of one clump per frame. The camera delta and motion
    // inheritance pre-cancel what simulateMain applies to the new particles in this same frame.
    // Beyond stock: a random sub-frame offset within each particle's slot (stock uses i / N), so at high frame rates,
    // where a trail emits ~1 particle per frame, the particles still fill the segment instead of forming one clump
    // per frame step.
    float simFactor = ((float(id.x) + Rand(seed + 6u)) / float(max(emitter.NumParticlesToEmitThisFrame, 1))) *
                      (1.0 - emitter.MotionInheritance);
    pa.Position = emitterPos + state.cameraDelta - emitter.PositionDelta * emitter.MotionInheritance -
                  emitter.PositionDelta * simFactor;

    pa.VelocityDir = normalize(mul(particleDirection, emitter.RotationMatrix));
    pa.VelocityLen = (emitter.Velocity + (Rand(seed + 5u) * 2.0 - 1.0) * emitter.VelocityVariance) *
                     emitter.Scale * emitter.UserVelocityMultiplier;
    pa.Age = GetLifetime(emitter, pa);

    float3 normal = mul(localDirection, emitter.RotationMatrix);
    SetNormal(pa, normal);
    pa.Origin = emitter.Position;
    pa.ShadowAndUserRadiusMultiplier = EncodeFloats(1.0, emitter.UserRadiusMultiplier);

    state.particles[slot] = pa;
    uint aliveIndex;
    InterlockedAdd(state.aliveInputCount[0], 1u, aliveIndex);
    state.aliveInput[aliveIndex] = slot; // at most maxParticles live indices exist
}

[shader("compute")]
[numthreads(1, 1, 1)]
void simulationArgsMain(uint3 id : SV_DispatchThreadID)
{
    ParticleState state = *push.state;
    state.drawArgs[0] = 0;
    state.drawArgs[1] = 1;
    state.drawArgs[2] = 0;
    state.drawArgs[3] = 0;
    state.drawArgs[4] = 0;

    uint alive = min(*state.aliveInputCount, state.maxParticles);
    state.simArgs[0] = (alive + 255u) / 256u;
    state.simArgs[1] = 1;
    state.simArgs[2] = 1;

    *state.aliveOutputCount = 0;
}

void Release(ParticleState state, uint particleIndex)
{
    uint deadIndex;
    InterlockedAdd(state.deadCount[0], 1u, deadIndex);
    if (deadIndex < state.maxParticles)
        state.deadList[deadIndex] = particleIndex;
}

[shader("compute")]
[numthreads(256, 1, 1)]
void simulateMain(uint3 id : SV_DispatchThreadID)
{
    ParticleState state = *push.state;
    uint index = id.x;
    if (index >= min(*state.aliveInputCount, state.maxParticles))
        return;
    uint particleIndex = state.aliveInput[index];
    if (particleIndex >= state.maxParticles)
        return;

    Particle pa = state.particles[particleIndex];
    uint emitterIndex = GetEmitterIndex(pa.Data);
    if (pa.Age <= 0.0 || emitterIndex >= state.emitterCount)
    {
        pa.Age = -1.0;
        state.particles[particleIndex] = pa;
        Release(state, particleIndex);
        return;
    }

    pa.Position -= state.cameraDelta;
    pa.Origin -= state.cameraDelta;

    EmittersStructuredBuffer emitter = state.emitters[emitterIndex];

    bool dead = (emitter.Flags & EMITTERFLAG_DEAD) != 0;
    if (!dead && (emitter.Flags & EMITTERFLAG_DONOTSIMULATE) == 0)
    {
        pa.Age -= state.deltaTime;
        if (pa.Age > 0.0)
        {
            float lifetimeFactor = GetLifetimeFactor(emitter, pa);
            float3 v = pa.VelocityDir * pa.VelocityLen;
            v += (mul(emitter.AccelerationVector, emitter.RotationMatrix) + emitter.Gravity) *
                 state.deltaTime;

            int keyIndex;
            float keyFactor = Interpolate(lifetimeFactor, emitter.AccelerationKeys, keyIndex);
            float acceleration = lerp(emitter.Acceleration[keyIndex],
                                      emitter.Acceleration[keyIndex + 1], keyFactor);
            float velocityLength = length(v);
            pa.VelocityLen = max(0.0, velocityLength + acceleration * state.deltaTime);
            if (velocityLength > 1e-5)
                pa.VelocityDir = v / velocityLength;

            float3 newPosition = pa.Position + emitter.PositionDelta * emitter.MotionInheritance;
            pa.Position = newPosition + v * state.deltaTime;

            // Weather needs open sky: particles under a roof, overhang or cave ceiling are removed,
            // like rain hitting the surface above them.
            if (IsSkyOccluded(state, pa.Position))
                dead = true;
        }
        else
        {
            dead = true;
        }
    }

    if (!dead && pa.Age > 0.0)
    {
        uint aliveIndex;
        InterlockedAdd(state.aliveOutputCount[0], 1u, aliveIndex);
        if (aliveIndex < state.maxParticles)
        {
            state.aliveOutput[aliveIndex] = particleIndex;
            InterlockedAdd(state.drawArgs[0], 6u);
        }
        state.particles[particleIndex] = pa;
    }
    else
    {
        pa.Age = -1.0;
        state.particles[particleIndex] = pa;
        Release(state, particleIndex);
    }
}

// Stock depth-buffer collision (GPUParticles/Simulation.hlsli Collide), as a separate pass after the opaque scene
// (this frame's depth) over the simulated alive list, before the particles are drawn. A particle of a colliding
// emitter that ends up behind the visible surface (within COLLISION_THICKNESS) reflects its velocity about the
// surface normal, loses energy by Bounciness and replays its step along the reflected velocity. Normals come from
// the depth buffer (stock reads the G-buffer). Freshly emitted particles (bit 31 clear) do not bounce until they
// first leave a surface, like stock; CollisionCountToKill ends a particle's life.
static const float COLLISION_THICKNESS = 2.0;
static const uint MAX_PARTICLE_COLLISIONS = 10;

float3 ParticleSurfacePosition(FrameConstants frame, float2 uv, float depth)
{
    float4 ndc = float4(uv * 2.0 - 1.0, depth, 1.0);
    float4 p = float4(dot(ndc, frame.invViewProj0), dot(ndc, frame.invViewProj1),
                      dot(ndc, frame.invViewProj2), dot(ndc, frame.invViewProj3));
    return p.xyz / max(p.w, 1e-6);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void collideMain(uint3 id : SV_DispatchThreadID)
{
    ParticleState state = *push.state;
    if (state.nearPlane <= 0.0 || state.depthTexture == 0u)
        return;
    uint index = id.x;
    if (index >= min(*state.aliveOutputCount, state.maxParticles))
        return;
    uint particleIndex = state.aliveOutput[index];
    if (particleIndex >= state.maxParticles)
        return;
    Particle pa = state.particles[particleIndex];
    uint emitterIndex = GetEmitterIndex(pa.Data);
    if (pa.Age <= 0.0 || emitterIndex >= state.emitterCount)
        return;
    EmittersStructuredBuffer emitter = state.emitters[emitterIndex];
    if ((emitter.Flags & EMITTERFLAG_COLLIDE) == 0 || (emitter.Flags & EMITTERFLAG_DONOTSIMULATE) != 0)
        return;

    float4 p = float4(pa.Position, 1.0);
    float4 clip = float4(dot(p, state.viewProj0), dot(p, state.viewProj1), dot(p, state.viewProj2),
                         dot(p, state.viewProj3));
    bool colliding = false;
    if (clip.w > 1e-3)
    {
        float2 ndc = clip.xy / clip.w;
        if (all(abs(ndc) < 1.0))
        {
            float2 uv = ndc * 0.5 + 0.5;
            float2 texel = 1.0 / max(state.resolution, float2(1.0, 1.0));
            float depth = sampleTextureLevel(state.depthTexture, SamplerSlot.PointClamp, uv, 0.0).r;
            if (depth > 0.0)
            {
                // Reverse-Z infinite projection: eye depth = near / depth; clip.w is the particle's eye depth.
                float sceneEye = state.nearPlane / depth;
                if (clip.w > sceneEye && clip.w < sceneEye + COLLISION_THICKNESS)
                {
                    colliding = true;
                    if ((pa.Data & 0x80000000u) != 0u)
                    {
                        FrameConstants frame = *state.frameConstants;
                        float3 center = ParticleSurfacePosition(frame, uv, depth);
                        float2 uvX = uv + float2(texel.x, 0.0);
                        float2 uvY = uv + float2(0.0, texel.y);
                        float3 px = ParticleSurfacePosition(frame, uvX,
                            sampleTextureLevel(state.depthTexture, SamplerSlot.PointClamp, uvX, 0.0).r);
                        float3 py = ParticleSurfacePosition(frame, uvY,
                            sampleTextureLevel(state.depthTexture, SamplerSlot.PointClamp, uvY, 0.0).r);
                        float3 normal = cross(py - center, px - center);
                        float normalLength = length(normal);
                        if (normalLength > 1e-8)
                        {
                            normal /= normalLength;
                            if (dot(normal, center) > 0.0) // face the camera (positions are camera-relative)
                                normal = -normal;
                            float3 velocity = pa.VelocityDir * pa.VelocityLen;
                            float3 previous = pa.Position - velocity * state.deltaTime;
                            pa.VelocityDir = reflect(pa.VelocityDir, normal);
                            pa.VelocityLen *= emitter.Bounciness;
                            pa.Position = previous + pa.VelocityDir * pa.VelocityLen * state.deltaTime;
                            pa.Data += 0x10000u;
                            uint count = GetCollisionCount(pa.Data);
                            if (count >= MAX_PARTICLE_COLLISIONS)
                                pa.VelocityLen = 0.0;
                            if (emitter.CollisionCountToKill > 0u && (emitter.Flags & EMITTERFLAG_SLEEPSTATE) == 0u &&
                                count >= emitter.CollisionCountToKill)
                                pa.Age = min(pa.Age, 1e-4); // released by the next simulation step
                        }
                    }
                }
            }
        }
    }
    if (!colliding)
        pa.Data |= 0x80000000u;
    state.particles[particleIndex] = pa;
}
