// GPU particle simulation for the stock particle effect data. Emit, simulate and the indirect
// argument setup are separate compute entry points so the CPU can record them before the main
// dynamic rendering pass. Like stock, free particles live in a dead list and the alive list is
// ping-ponged: this frame's simulation output is the next frame's input (the CPU swaps the
// pointers), so only live particles are simulated.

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
    pa.Position = emitterPos;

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
