using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Textures;
using ClientPlugin.Render.Vulkan;
using Sandbox.Game.GameSystems;
using VRage.Render.Particles;
using VRageMath;
using VRageRender.Messages;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Stock-data GPU particle renderer for every particle effect (welding/grinding sparks, explosions, smoke, dust,
// impacts, damage fire, weather). Effects are created by the game as
// MyParticleEffectData; each GPU generation is filled through the public FillDataComplete /
// FillData methods into MyGPUEmitterLayoutData, uploaded to a stable emitter slot, and emitted /
// simulated by compute shaders using the same particle data layout as the game. Rendering uses
// the stock billboard/streak logic with the particle texture atlas (bound through the bindless
// texture table), alpha blended over the opaque scene with a read-only depth test.
//
// Like stock, the pool has a GPU dead list and ping-ponged alive lists (the simulation output of one
// frame is the next frame's input), so only live particles are simulated. The state block, emitter
// table and texture table are written per frame into transient memory, so the CPU never rewrites
// data a frame in flight is still reading. Collision,
// lighting, soft depth fade and OIT from the stock renderer are not needed by weather particles
// and are omitted.
internal sealed unsafe class ParticlePass : IDisposable
{
    private static readonly bool softParticles = Environment.GetEnvironmentVariable("VULKAN_SOFT_PARTICLES") != "0";
    // Stock composites particles in the weighted OIT targets together with glass (default). VULKAN_PARTICLE_BLEND=1
    // keeps the older premultiplied blend over the opaque scene for comparisons.
    private static readonly bool blendParticles = Environment.GetEnvironmentVariable("VULKAN_PARTICLE_BLEND") == "1";
    // VULKAN_STOCK_TRAILS=1: stock emission rate for motion-interpolated trails (dotted behind fast emitters).
    private static readonly bool stockTrails = Environment.GetEnvironmentVariable("VULKAN_STOCK_TRAILS") == "1";
    private static readonly bool noCollision = Environment.GetEnvironmentVariable("VULKAN_NO_PARTICLE_COLLISION") == "1";
    private const int MaxParticles = 409600;
    private const int MaxEmitters = 1024;
    private const int MaxTextures = 256;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct ParticleState
    {
        public Vector4 ViewProj0;
        public Vector4 ViewProj1;
        public Vector4 ViewProj2;
        public Vector4 ViewProj3;
        public Vector4 CameraUp;
        public ulong Particles;
        public ulong Emitters;
        public ulong AliveInput;
        public ulong AliveInputCount;
        public ulong AliveOutput;
        public ulong AliveOutputCount;
        public ulong DeadList;
        public ulong DeadCount;
        public ulong DrawArgs;
        public ulong SimArgs;
        public ulong TextureSlots;
        public float DeltaTime;
        public float Time;
        public uint EmitterCount;
        public uint MaxParticles;
        public uint Frame;
        public uint DepthTexture;
        public Vector2 Resolution;
        public float NearPlane;
        public Vector3 CameraDelta;
        public ulong FrameConstants;
        public Vector4 Occlusion0;
        public Vector4 Occlusion1;
        public Vector4 Occlusion2;
        public Vector4 Occlusion3;
        public uint OcclusionTexture;
        public float OcclusionBias;
        public Vector2 OcclusionPadding;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct ParticlePush
    {
        public ulong State;
    }

    // Stock MyRenderParticleEffect: lifetime (elapsed/loop time, random duration per loop, stop timer), the game's
    // state and the generations as GPU emitters. Dying: removed (fade-out) or finished Autodelete effect whose
    // emitters stop emitting and are killed once their particles' lifespan has passed.
    private sealed class Effect
    {
        public uint Id;
        public MyParticleEffectData Data;
        public MyParticleEffectState State;
        public bool HasState;
        public bool Weather;              // stock WM_* weather effect (planet-aligned path)
        public double Elapsed;            // weather path
        public float ElapsedTime;         // stock m_elapsedTime
        public float LoopTime;
        public float LastTime;
        public float Timer;
        public float Duration;            // stock m_durationActual
        public bool Dying;
        public double DieAt;
        public bool DeadSent;
        public Vector3 Gravity;
        public double GravityTime = double.MinValue;
        public readonly List<Emitter> Emitters = new();
        public readonly List<Light> Lights = new();

        public void SetRandomDuration() => Duration = Data.DurationMax > Data.DurationMin
            ? MathHelper.Lerp(Data.DurationMin, Data.DurationMax, (float)Random.Shared.NextDouble())
            : Data.DurationMin;
    }

    // Stock MyParticleLight: a point light animated over the effect's loop time with per-variance-period random
    // offsets (explosion flashes, welding/grinding glow).
    private sealed class Light
    {
        public MyParticleLightData Data;
        public float LastVarianceTime = float.NegativeInfinity;
        public Vector3 PositionRandom;
        public float ColorRandom = 1f;
        public float RangeRandom;
        public float IntensityRandom;
    }

    private sealed class Emitter
    {
        public Effect Owner;
        public MyParticleGPUGenerationData Generation;
        public MyGPUEmitterData Data;      // after FillDataComplete / FillData; user multipliers are applied per frame
        public bool Animated;              // FillDataComplete: time-animated values (FillData every frame)
        public bool NeedsComplete = true;  // state Dirty: refill everything
        public int Slot = -1;
        public float Fraction;
        public int TextureIndex;
        public Vector3D LastWorld;
        public bool HasLast;
        public Matrix3x3 LastRotation = Matrix3x3.Identity;
        public float GenerationLastTime;   // stock MyParticleGPUGeneration.m_lastTime (ParticlesPerFrame bursts)
        public MyGPUEmitterLayoutData Last; // last frame's layout data (dying effects keep it with FreezeEmit)
    }

    private readonly GpuContext context;
    private readonly TextureCache textures;
    private readonly GpuBuffer particles;
    private readonly GpuBuffer[] aliveLists = new GpuBuffer[2];
    private readonly GpuBuffer[] aliveCounts = new GpuBuffer[2];
    private readonly GpuBuffer deadList;
    private readonly GpuBuffer deadCount;
    private readonly GpuBuffer drawArgs;
    private readonly GpuBuffer simArgs;
    private ulong stateAddress;
    private readonly ProceduralWeather shaderWeather;
    private bool shaderWeatherActive;
    private int aliveParity;
    private int emitterCount;
    private readonly GpuBuffer indexBuffer;

    private readonly VkPipeline resetPipeline;
    private readonly VkPipeline emitPipeline;
    private readonly VkPipeline simulationArgsPipeline;
    private readonly VkPipeline simulatePipeline;
    private readonly VkPipeline collidePipeline;
    private readonly VkPipeline pipeline;
    private readonly VkPipeline oitPipeline;

    private readonly Dictionary<uint, Effect> effects = new();
    private readonly Stack<int> freeSlots = new();
    private readonly Dictionary<string, int> textureIndices = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextureCache.Entry[] textureEntries = new TextureCache.Entry[MaxTextures];
    private readonly HashSet<string> loggedTextures = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> loggedEffects = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> loggedNames = new(StringComparer.OrdinalIgnoreCase);
    private int nextTextureIndex = 1;
    private int maxEmit;
    private uint frame;
    private bool resetPending = true;
    private double lastUpdate;
    private Vector3D lastCameraPosition;
    private bool hasLastCamera;
    private bool weatherLogged;
    private readonly HashSet<uint> loggedIdentity = new HashSet<uint>();
    // Test aids (env-gated, override the Environment tab's Particle weather range/density):
    // VULKAN_DEBUG_WEATHER_RADIUS=<m>, VULKAN_DEBUG_WEATHER_DENSITY=<multiplier>.
    private readonly float debugWeatherRadius = ParseEnvFloat("VULKAN_DEBUG_WEATHER_RADIUS", 0f);
    private readonly float debugWeatherDensity = ParseEnvFloat("VULKAN_DEBUG_WEATHER_DENSITY", 0f);
    private float WeatherRadius => debugWeatherRadius > 0f ? debugWeatherRadius
        : 500f * Math.Clamp(Config.Current.ParticleWeatherRange, 0.1f, 1f);
    private float WeatherDensity => debugWeatherDensity > 0f ? debugWeatherDensity
        : Math.Clamp(Config.Current.ParticleWeatherDensity, 0.25f, 4f);

    private static float ParseEnvFloat(string name, float fallback) =>
        float.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) && value > 0f ? value : fallback;

    public ParticlePass(GpuContext context, TextureCache textures, VkSampleCountFlags samples)
    {
        this.context = context;
        this.textures = textures;
        lastUpdate = Now();
        Enabled = Environment.GetEnvironmentVariable("VULKAN_NO_PARTICLES") != "1";
        RenderLog.Info($"Particle pass initialized (enabled={Enabled})");
        for (var i = MaxEmitters - 1; i >= 0; i--)
            freeSlots.Push(i);

        const VkBufferUsageFlags storage = VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst;
        particles = GpuBuffer.Create(context, (ulong)MaxParticles * 64, storage, hostVisible: false);
        particles.DebugName = "particles";
        for (var i = 0; i < 2; i++)
        {
            aliveLists[i] = GpuBuffer.Create(context, (ulong)MaxParticles * 4, storage, hostVisible: false);
            aliveLists[i].DebugName = $"particle alive list {i}";
            aliveCounts[i] = GpuBuffer.Create(context, 4, storage, hostVisible: false);
        }
        deadList = GpuBuffer.Create(context, (ulong)MaxParticles * 4, storage, hostVisible: false);
        deadList.DebugName = "particle dead list";
        deadCount = GpuBuffer.Create(context, 4, storage, hostVisible: false);
        drawArgs = GpuBuffer.Create(context, 5 * 4,
            storage | VkBufferUsageFlags.IndirectBuffer, hostVisible: false);
        simArgs = GpuBuffer.Create(context, 3 * 4,
            storage | VkBufferUsageFlags.IndirectBuffer, hostVisible: false);

        resetPipeline = BuildComputePipeline(context, ShaderBytecode.ParticleSim.Code,
            ShaderBytecode.ParticleSim.ResetMain, "particle reset");
        emitPipeline = BuildComputePipeline(context, ShaderBytecode.ParticleSim.Code,
            ShaderBytecode.ParticleSim.EmitMain, "particle emit");
        simulationArgsPipeline = BuildComputePipeline(context, ShaderBytecode.ParticleSim.Code,
            ShaderBytecode.ParticleSim.SimulationArgsMain, "particle simulation args");
        simulatePipeline = BuildComputePipeline(context, ShaderBytecode.ParticleSim.Code,
            ShaderBytecode.ParticleSim.SimulateMain, "particle simulate");
        collidePipeline = BuildComputePipeline(context, ShaderBytecode.ParticleSim.Code,
            ShaderBytecode.ParticleSim.CollideMain, "particle collide");

        var blend = new VkPipelineColorBlendAttachmentState
        {
            blendEnable = true,
            // Stock particle colours are premultiplied (alpha 0 = additive: sparks, fire, glows); stock writes them
            // into OIT as premultiplied colour. The scene colour's alpha (shadow factor) is left alone.
            srcColorBlendFactor = VkBlendFactor.One,
            dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            colorBlendOp = VkBlendOp.Add,
            srcAlphaBlendFactor = VkBlendFactor.Zero,
            dstAlphaBlendFactor = VkBlendFactor.One,
            alphaBlendOp = VkBlendOp.Add,
            colorWriteMask = VkColorComponentFlags.All,
        };
        // Soft particles run after the opaque resolve into the single-sample HDR color; the
        // scene depth is sampled manually in the fragment, so there is no depth attachment.
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.ParticleRender.Code.ToArray(),
            VertexEntry = ShaderBytecode.ParticleRender.VertexMain,
            FragmentEntry = ShaderBytecode.ParticleRender.FragmentMain,
            ColorFormats = [SceneTargets.ColorFormat],
            DepthFormat = VkFormat.Undefined,
            Topology = VkPrimitiveTopology.TriangleList,
            CullMode = VkCullModeFlags.None,
            DepthTest = false,
            DepthWrite = false,
            Samples = VkSampleCountFlags.Count1,
            BlendStates = [blend],
        }.Build(context, "particles-soft");
        oitPipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.ParticleRender.Code.ToArray(),
            VertexEntry = ShaderBytecode.ParticleRender.VertexMain,
            FragmentEntry = ShaderBytecode.ParticleRender.FragmentOit,
            ColorFormats = [SceneTargets.OitAccumFormat, SceneTargets.OitRevealFormat],
            BlendStates = [BillboardPass.OitAccumBlend, BillboardPass.OitRevealBlend],
            DepthFormat = VkFormat.Undefined,
            DepthTest = false,
            DepthWrite = false,
            Samples = VkSampleCountFlags.Count1,
            CullMode = VkCullModeFlags.None,
            Topology = VkPrimitiveTopology.TriangleList,
        }.Build(context, "particles-oit");

        indexBuffer = CreateIndexBuffer(context);
        shaderWeather = new ProceduralWeather(context);
    }

    public bool Enabled { get; set; } = true;

    // PauseTimer: particles freeze (no emission, no simulation step) while the game is paused.
    public bool Paused { get; set; }

    // Parent actors of attached effects (ships, characters, blocks).
    public SceneActors Actors { get; set; }

    public bool HasEffects => effects.Count > 0;
    // Weather effects alive (the sky-occlusion map is needed only for those).
    public bool HasWeatherEffects => weatherEffects > 0;
    private int weatherEffects;
    private readonly List<uint> finishedEffects = new();

    // Aerial perspective (atmosphere on distant geometry) drawn first in this pass's post-opaque scope.
    public AtmospherePass Aerial { get; set; }
    private ulong aerialFrameConstants;

    // Sky-occlusion map rendered this frame (null = no occlusion test this frame).
    public SkyOcclusionMap SkyOcclusion { get; set; }

    private static double Now() => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

    private static VkPipeline BuildComputePipeline(GpuContext context, ReadOnlySpan<uint> code,
        string entry, string name)
    {
        var api = context.Device.Api;
        var module = ShaderModule.Create(context.Device, code);
        try
        {
            using var names = new VkStringArray([entry]);
            var stage = new VkPipelineShaderStageCreateInfo
            {
                stage = VkShaderStageFlags.Compute,
                module = module,
                pName = ((byte**)names)[0],
            };
            var createInfo = new VkComputePipelineCreateInfo
            {
                stage = stage,
                layout = context.Bindless.PipelineLayout,
            };
            VkPipeline created;
            api.vkCreateComputePipelines(context.Device.PipelineCache, 1, &createInfo, null, &created)
                .CheckResult($"vkCreateComputePipelines ({name})");
            return created;
        }
        finally
        {
            api.vkDestroyShaderModule(module, null);
        }
    }

    private static GpuBuffer CreateIndexBuffer(GpuContext context)
    {
        var indices = new uint[MaxParticles * 6];
        var p = 0;
        for (uint i = 0; i < MaxParticles; i++)
        {
            var v = i * 4;
            indices[p++] = v;
            indices[p++] = v + 1;
            indices[p++] = v + 2;
            indices[p++] = v + 2;
            indices[p++] = v + 1;
            indices[p++] = v + 3;
        }

        var buffer = GpuBuffer.Create(context, (ulong)indices.Length * 4,
            VkBufferUsageFlags.IndexBuffer | VkBufferUsageFlags.TransferDst, hostVisible: false);
        buffer.DebugName = "particle quads";
        context.Transfer.UploadBuffer(buffer, MemoryMarshal.AsBytes(new ReadOnlySpan<uint>(indices)));
        return buffer;
    }

    // All particle effects (since 2026-10-31; before, only WM_* weather). Stock MyRenderParticlesManager.Create.
    public void Create(MyRenderMessageCreateParticleEffect message)
    {
        var data = message.Data;
        if (data == null || string.IsNullOrEmpty(data.Name) || effects.ContainsKey(message.ID))
            return;

        if (loggedNames.Add(data.Name))
            RenderLog.Info($"Particle effect: {data.Name} ({data.GetGenerations().Count} generations)");
        var effect = new Effect
        {
            Id = message.ID,
            Data = data,
            Weather = data.Name.StartsWith("WM_", StringComparison.Ordinal),
        };
        effect.SetRandomDuration();
        if (effect.Weather && effect.Duration <= 0f)
            effect.Duration = Math.Max(data.DurationMin, 1f);

        foreach (var generation in data.GetGenerations())
            effect.Emitters.Add(new Emitter { Owner = effect, Generation = generation });
        foreach (var light in data.GetParticleLights())
            effect.Lights.Add(new Light { Data = light });
        effects[effect.Id] = effect;
        if (effect.Weather)
            weatherEffects++;
    }

    // Stock MyRenderParticleEffect.UpdateState.
    public void Update(MyRenderMessageUpdateParticleEffect message)
    {
        if (!effects.TryGetValue(message.State.ID, out var effect) || effect.Dying)
            return;
        var state = message.State;
        effect.State = state;
        effect.HasState = true;
        if (state.Dirty)
        {
            if (!state.IsEmittingStopped && !state.IsStopped)
                effect.ElapsedTime = state.ElapsedTime;
            effect.LoopTime = effect.ElapsedTime;
            foreach (var emitter in effect.Emitters)
                emitter.NeedsComplete = true;
        }
        effect.Timer = effect.Timer == 0f && state.IsEmittingStopped ? state.Timer : 0f;
    }

    // Never sent to the renderer by the game (it is our output); kept for completeness.
    public void Remove(MyRenderMessageParticleEffectRemoved message) => RemoveEffect(message.Id, instant: true);

    // RemoveRenderObject of a particle effect (stock: Remove(id, !FadeOut, output: false)).
    public void RemoveEffect(uint id, bool instant)
    {
        if (effects.TryGetValue(id, out var effect) && !effect.Dying)
            BeginDying(effect, instant);
    }

    // Stock MyParticleGPUGeneration.Done -> MyGPUEmitter.TryRemove: instant kills the particles now, otherwise the
    // emitter stops emitting and dies after the particle lifespan.
    private void BeginDying(Effect effect, bool instant)
    {
        effect.Dying = true;
        var lifespan = 0f;
        foreach (var emitter in effect.Emitters)
            lifespan = Math.Max(lifespan, emitter.Data.Data.ParticleLifeSpan);
        effect.DieAt = instant ? 0.0 : Now() + lifespan;
    }

    public void AddTextures(HashSet<string> names)
    {
        if (names == null)
            return;
        foreach (var name in names)
            GetTextureIndex(name);
    }

    public void Reset()
    {
        resetPending = true;
        effects.Clear();
        weatherEffects = 0;
        while (freeSlots.Count < MaxEmitters)
            freeSlots.Push(freeSlots.Count);
        // Rebuild the free list deterministically; effects are gone, so slots are all free.
        freeSlots.Clear();
        for (var i = MaxEmitters - 1; i >= 0; i--)
            freeSlots.Push(i);
    }

    private int AllocateSlot() => freeSlots.Count > 0 ? freeSlots.Pop() : -1;

    private void ClearSlots(Effect effect)
    {
        foreach (var emitter in effect.Emitters)
        {
            if (emitter.Slot >= 0)
                freeSlots.Push(emitter.Slot);
            emitter.Slot = -1;
        }
        effect.Emitters.Clear();
    }

    private static uint GenerateTextureIndex(MyGPUEmitterData data)
    {
        return (uint)(data.AtlasFrameOffset |
                      (data.AtlasDimension.X << 18) |
                      (data.AtlasDimension.Y << 12));
    }

    private int GetTextureIndex(string name)
    {
        if (string.IsNullOrEmpty(name))
            return 0;
        if (textureIndices.TryGetValue(name, out var index))
            return index;
        if (nextTextureIndex >= MaxTextures)
            return 0;

        index = nextTextureIndex++;
        textureIndices[name] = index;
        textureEntries[index] = textures.Get(name, waitTillLoaded: false, TextureCache.TextureKind.ColorMetal);
        if (loggedTextures.Add(name))
            RenderLog.Info($"Particle texture {index}: {name} -> {textureEntries[index]?.Status}");
        return index;
    }

    private static Vector4 Sanitize(Vector4 value) =>
        value.LengthSquared() < 1e-8f ? Vector4.One : value;

    public void RecordCompute(VkCommandBuffer commands, CameraState camera, SceneTargets targets,
        ulong frameConstants)
    {
        if (!Enabled)
            return;

        var now = Now();
        // Stock MyCommon.IsPaused (PauseTimer): the frame delta is 0 while the game is paused.
        var delta = Paused ? 0f : (float)Math.Clamp(now - lastUpdate, 0.0, 0.1);
        lastUpdate = now;
        var time = (float)now;
        var cameraDelta = hasLastCamera ? camera.Position - lastCameraPosition : Vector3D.Zero;
        lastCameraPosition = camera.Position;
        hasLastCamera = true;

        aerialFrameConstants = frameConstants;

        // Unmodified stock rain/snow/hail is drawn by the shader weather; its stock emitters are skipped.
        shaderWeatherActive = shaderWeather.Prepare(camera, targets, frameConstants, SkyOcclusion);

        // Emitter table in this frame's transient memory, sized to the highest slot in use. Slots are assigned here,
        // before the table is sized: assigning them lazily during the update put new effects past the end of the span
        // (IndexOutOfRange on every new effect's first frame, so its first-frame burst was lost).
        emitterCount = 0;
        foreach (var effect in effects.Values)
            foreach (var emitter in effect.Emitters)
            {
                if (emitter.Slot < 0 && !effect.Dying && effect.HasState)
                {
                    emitter.Slot = AllocateSlot();
                    emitter.NeedsComplete = true;
                    emitter.HasLast = false;
                }
                emitterCount = Math.Max(emitterCount, emitter.Slot + 1);
            }
        var emitterAllocation = context.Transient.Allocate<MyGPUEmitterLayoutData>(Math.Max(emitterCount, 1));
        var emitterSpan = emitterAllocation.AsSpan<MyGPUEmitterLayoutData>(Math.Max(emitterCount, 1));
        emitterSpan.Clear();
        UpdateEffects(camera, delta, time, emitterSpan);

        var textureAllocation = context.Transient.Allocate<uint>(MaxTextures);
        var table = textureAllocation.AsSpan<uint>(MaxTextures);
        table[0] = (uint)BindlessDescriptors.TextureSlot.White;
        for (var i = 1; i < MaxTextures; i++)
        {
            var entry = textureEntries[i];
            table[i] = entry is { Status: TextureCache.State.Ready }
                ? TextureCache.SlotOf(entry)
                : (uint)BindlessDescriptors.TextureSlot.White;
        }

        // Last frame's simulation output (survivors) is this frame's input; emission appends to it.
        aliveParity ^= 1;
        var input = aliveParity;
        var output = aliveParity ^ 1;

        var state = new ParticleState
        {
            ViewProj0 = Row(camera, 0),
            ViewProj1 = Row(camera, 1),
            ViewProj2 = Row(camera, 2),
            ViewProj3 = Row(camera, 3),
            CameraUp = new Vector4(Vector3.Normalize(new Vector3(
                camera.ViewAt0.M12, camera.ViewAt0.M22, camera.ViewAt0.M32)), 0f),
            Particles = particles.DeviceAddress,
            Emitters = emitterAllocation.Address,
            AliveInput = aliveLists[input].DeviceAddress,
            AliveInputCount = aliveCounts[input].DeviceAddress,
            AliveOutput = aliveLists[output].DeviceAddress,
            AliveOutputCount = aliveCounts[output].DeviceAddress,
            DeadList = deadList.DeviceAddress,
            DeadCount = deadCount.DeviceAddress,
            DrawArgs = drawArgs.DeviceAddress,
            SimArgs = simArgs.DeviceAddress,
            TextureSlots = textureAllocation.Address,
            DeltaTime = delta,
            Time = time,
            EmitterCount = (uint)emitterCount,
            MaxParticles = MaxParticles,
            Frame = frame++,
            DepthTexture = targets.DepthSlot,
            Resolution = new Vector2(targets.Extent.width, targets.Extent.height),
            // Depth-tested soft particles (stock CalcSoftParticle + camera fade) against the resolved
            // scene depth; VULKAN_SOFT_PARTICLES=0 falls back to the color-only draw for isolation.
            NearPlane = softParticles && camera.Near > 0f
                ? camera.Near
                : 0f,
            CameraDelta = (Vector3)cameraDelta,
            FrameConstants = frameConstants,
        };
        if (SkyOcclusion is { Valid: true } occlusion)
        {
            var vp = Matrix.Transpose(occlusion.ViewProjection);
            state.Occlusion0 = new Vector4(vp.M11, vp.M12, vp.M13, vp.M14);
            state.Occlusion1 = new Vector4(vp.M21, vp.M22, vp.M23, vp.M24);
            state.Occlusion2 = new Vector4(vp.M31, vp.M32, vp.M33, vp.M34);
            state.Occlusion3 = new Vector4(vp.M41, vp.M42, vp.M43, vp.M44);
            state.OcclusionTexture = occlusion.Slot;
            // 1 m of clearance in map depth units, so particles just above a surface are kept.
            state.OcclusionBias = 1f / (2f * SkyOcclusionMap.Height);
        }
        var stateAllocation = context.Transient.Allocate<ParticleState>();
        stateAllocation.As<ParticleState>() = state;
        stateAddress = stateAllocation.Address;

        var api = context.Device.Api;
        Barrier(commands, VkPipelineStageFlags2.Host,
            VkAccessFlags2.HostWrite,
            VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.VertexShader |
            VkPipelineStageFlags2.FragmentShader,
            VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite);

        var push = new ParticlePush { State = stateAddress };
        var pushSize = (uint)sizeof(ParticlePush);
        // The simulation samples the sky-occlusion map through the bindless set, which must be bound
        // for the compute bind point (an unbound set read a garbage descriptor and lost the device).
        context.Bindless.Bind(commands, VkPipelineBindPoint.Compute);

        if (resetPending)
        {
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, resetPipeline);
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, pushSize, &push);
            api.vkCmdDispatch(commands, (uint)(MaxParticles + 255) / 256, 1, 1);
            Barrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite,
                VkPipelineStageFlags2.ComputeShader,
                VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite);
            resetPending = false;
        }

        if (maxEmit > 0)
        {
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, emitPipeline);
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, pushSize, &push);
            api.vkCmdDispatch(commands, (uint)(maxEmit + 127) / 128, (uint)(emitterCount + 7) / 8, 1);
            Barrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite,
                VkPipelineStageFlags2.ComputeShader,
                VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite);
        }

        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, simulationArgsPipeline);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, pushSize, &push);
        api.vkCmdDispatch(commands, 1, 1, 1);
        Barrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite,
            VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.DrawIndirect,
            VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite | VkAccessFlags2.IndirectCommandRead);

        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, simulatePipeline);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, pushSize, &push);
        api.vkCmdDispatchIndirect(commands, simArgs.Handle, 0);
        Barrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite,
            VkPipelineStageFlags2.VertexShader | VkPipelineStageFlags2.DrawIndirect,
            VkAccessFlags2.ShaderRead | VkAccessFlags2.IndirectCommandRead);
    }

    // Stock depth-buffer collision (EMITTERFLAG_COLLIDE: sparks, debris bouncing off hulls and terrain) against this
    // frame's opaque depth. Outside any rendering scope, after the depth was made readable for compute, before the
    // particle draw. VULKAN_NO_PARTICLE_COLLISION=1 disables it.
    public void RecordCollide(VkCommandBuffer commands)
    {
        if (!Enabled || noCollision || stateAddress == 0)
            return;
        var api = context.Device.Api;
        Barrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite,
            VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Compute);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, collidePipeline);
        var push = new ParticlePush { State = stateAddress };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(ParticlePush), &push);
        // simArgs covers the simulation input, which bounds this frame's alive output.
        api.vkCmdDispatchIndirect(commands, simArgs.Handle, 0);
        Barrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite,
            VkPipelineStageFlags2.VertexShader | VkPipelineStageFlags2.ComputeShader,
            VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite);
    }

    // Inside the caller's rendering scope on the OIT accumulation/revealage targets (no depth attachment; the scene
    // depth is readable). Must run before RecordDraw, which ends this frame's particle state.
    public void RecordOit(VkCommandBuffer commands)
    {
        if (!Enabled || blendParticles || stateAddress == 0)
            return;
        var api = context.Device.Api;
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        api.vkCmdBindIndexBuffer(commands, indexBuffer.Handle, 0, VkIndexType.Uint32);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, oitPipeline);
        var push = new ParticlePush { State = stateAddress };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(ParticlePush), &push);
        api.vkCmdDrawIndexedIndirect(commands, drawArgs.Handle, 0, 1, 0);
    }

    public unsafe void RecordDraw(VkCommandBuffer commands, CameraState camera, SceneTargets targets)
    {
        // The state block lives in this frame's transient memory; without a compute pass this frame
        // there is nothing valid to draw from.
        var drawParticles = stateAddress != 0 && blendParticles;
        var drawAerial = Aerial != null && aerialFrameConstants != 0;
        if (!Enabled || (!drawParticles && !shaderWeatherActive && !drawAerial))
        {
            stateAddress = 0;
            return;
        }

        var api = context.Device.Api;
        var colorBarrier = new VkImageMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.FragmentShader,
            srcAccessMask = VkAccessFlags2.ShaderSampledRead,
            dstStageMask = VkPipelineStageFlags2.ColorAttachmentOutput,
            dstAccessMask = VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite, // loadOp Load reads
            oldLayout = VkImageLayout.ShaderReadOnlyOptimal,
            newLayout = VkImageLayout.ColorAttachmentOptimal,
            image = targets.Color.Handle,
            subresourceRange = targets.Color.FullRange,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
        };
        // With MSAA the single-sample depth is written by the pass's depth resolve, which runs in the
        // color-attachment-output stage with color-attachment-write access, so both scopes are waited on.
        var depthBarrier = new VkImageMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests |
                           VkPipelineStageFlags2.ColorAttachmentOutput,
            srcAccessMask = VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite |
                            VkAccessFlags2.ColorAttachmentWrite,
            dstStageMask = VkPipelineStageFlags2.FragmentShader,
            dstAccessMask = VkAccessFlags2.ShaderSampledRead,
            oldLayout = VkImageLayout.DepthAttachmentOptimal,
            newLayout = VkImageLayout.ShaderReadOnlyOptimal,
            image = targets.Depth.Handle,
            subresourceRange = targets.Depth.FullRange,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
        };
        var toDraw = stackalloc VkImageMemoryBarrier2[2];
        toDraw[0] = colorBarrier;
        toDraw[1] = depthBarrier;
        // The depth may already be readable (the billboard pass moved it to ShaderReadOnly).
        var barrierCount = targets.DepthLayout == VkImageLayout.ShaderReadOnlyOptimal ? 1u : 2u;
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = barrierCount, pImageMemoryBarriers = toDraw };
        api.vkCmdPipelineBarrier2(commands, &dependency);

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            imageView = targets.Color.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Load,
            storeOp = VkAttachmentStoreOp.Store,
        };
        var info = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, targets.Extent.width, targets.Extent.height),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &colorAttachment,
        };
        api.vkCmdBeginRendering(commands, &info);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        if (drawAerial)
            Aerial.RecordAerial(commands, camera, aerialFrameConstants);
        aerialFrameConstants = 0;
        api.vkCmdBindIndexBuffer(commands, indexBuffer.Handle, 0, VkIndexType.Uint32);
        if (drawParticles)
        {
            api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
            var push = new ParticlePush { State = stateAddress };
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, (uint)sizeof(ParticlePush), &push);
            api.vkCmdDrawIndexedIndirect(commands, drawArgs.Handle, 0, 1, 0);
        }
        if (shaderWeatherActive)
            shaderWeather.Record(commands);
        shaderWeatherActive = false;
        api.vkCmdEndRendering(commands);
        stateAddress = 0;

        var colorBack = new VkImageMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.ColorAttachmentOutput,
            srcAccessMask = VkAccessFlags2.ColorAttachmentWrite,
            dstStageMask = VkPipelineStageFlags2.FragmentShader,
            dstAccessMask = VkAccessFlags2.ShaderSampledRead,
            oldLayout = VkImageLayout.ColorAttachmentOptimal,
            newLayout = VkImageLayout.ShaderReadOnlyOptimal,
            image = targets.Color.Handle,
            subresourceRange = targets.Color.FullRange,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
        };
        var backDependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &colorBack };
        api.vkCmdPipelineBarrier2(commands, &backDependency);
        targets.ColorLayout = VkImageLayout.ShaderReadOnlyOptimal;
        targets.DepthLayout = VkImageLayout.ShaderReadOnlyOptimal;
    }

    // The shaders compute clip = (dot(p, row0), dot(p, row1), ...), so the rows must come from the
    // transposed row-vector view-projection (as in CameraState/DebugDrawPass). Using the untransposed
    // matrix projected every particle through VP^T (clip.w = near * world z), which warped particle
    // positions and quad/streak directions whenever the camera rotated.
    private static Vector4 Row(CameraState camera, int row)
    {
        var m = Matrix.Transpose(camera.JitteredViewProjectionAt0);
        return row switch
        {
            0 => new Vector4(m.M11, m.M12, m.M13, m.M14),
            1 => new Vector4(m.M21, m.M22, m.M23, m.M24),
            2 => new Vector4(m.M31, m.M32, m.M33, m.M34),
            _ => new Vector4(m.M41, m.M42, m.M43, m.M44),
        };
    }

    // Particle lights of this frame (absolute positions; added to the next frame's light list, which is built before
    // the particle update).
    private readonly List<(Vector3D Position, GpuLight Light)> particleLights = new();

    public void AppendLights(List<GpuLight> target, Vector3D cameraPosition)
    {
        foreach (var (position, light) in particleLights)
        {
            var record = light;
            record.PositionRange = new Vector4((Vector3)(position - cameraPosition), light.PositionRange.W);
            target.Add(record);
        }
    }

    private void UpdateLights(Effect effect)
    {
        if (effect.Lights.Count == 0 || effect.State.StopLights || effect.State.IsSimulationPaused)
            return;
        var state = effect.State;
        var scale = state.UserScale != 0f ? state.UserScale : 1f;
        foreach (var light in effect.Lights)
        {
            var data = light.Data;
            if (!data.Enabled.GetValue())
                continue;
            var time = effect.LoopTime;
            var sinceVariance = effect.ElapsedTime - light.LastVarianceTime;
            var vary = sinceVariance > data.VarianceTimeout.GetValue() || sinceVariance < 0f;
            if (vary)
                light.LastVarianceTime = effect.ElapsedTime;

            data.Position.GetInterpolatedValue(time, out Vector3 local);
            if (vary)
            {
                data.PositionVar.GetInterpolatedValue(time, out Vector3 variance);
                light.PositionRandom = new Vector3(RandomRange(-variance.X, variance.X), RandomRange(-variance.Y, variance.Y),
                    RandomRange(-variance.Z, variance.Z));
            }
            local += light.PositionRandom;
            data.Color.GetInterpolatedValue(time, out Vector4 color);
            if (vary)
            {
                data.ColorVar.GetInterpolatedValue(time, out float colorVariance);
                light.ColorRandom = RandomRange(1f - colorVariance, 1f + colorVariance);
            }
            var rgb = Vector3.Clamp(new Vector3(color.X, color.Y, color.Z) * light.ColorRandom, Vector3.Zero, Vector3.One);
            data.Range.GetInterpolatedValue(time, out float range);
            if (vary)
            {
                data.RangeVar.GetInterpolatedValue(time, out float rangeVariance);
                light.RangeRandom = RandomRange(-rangeVariance, rangeVariance);
            }
            range += light.RangeRandom;
            data.Intensity.GetInterpolatedValue(time, out float intensity);
            if (vary)
            {
                data.IntensityVar.GetInterpolatedValue(time, out float intensityVariance);
                light.IntensityRandom = RandomRange(-intensityVariance, intensityVariance);
            }
            intensity = (intensity + light.IntensityRandom) * state.UserBirthMultiplier;
            if (state.IsStopped || intensity <= 0f || range * scale <= 0.01f)
                continue;

            Vector3D position;
            if (state.ParentID != uint.MaxValue && Actors?.Find(state.ParentID) is { } parent)
                position = Vector3D.Transform((Vector3D)local + state.WorldMatrix.Translation, Actors.GetWorldMatrix(parent));
            else
                position = Vector3D.Transform((Vector3D)(local * scale), state.WorldMatrix);
            if (effect.Gravity.LengthSquared() > 0.0001f)
                position += Vector3.Normalize(effect.Gravity) * data.GravityDisplacement.GetValue();

            var lightColor = rgb * intensity;
            particleLights.Add((position, new GpuLight
            {
                PositionRange = new Vector4(0f, 0f, 0f, range * scale),
                ColorFalloff = new Vector4(lightColor, SceneLights.ConvertFalloff(data.Falloff.GetValue())),
                Params = new Vector4(1f, 3.14f, 0f, 0f), // stock MyParticleLight: gloss 1, diffuse 3.14
            }));
        }
    }

    private static float RandomRange(float min, float max) =>
        max <= min ? min : min + (float)Random.Shared.NextDouble() * (max - min);

    private void UpdateEffects(CameraState camera, float delta, float time, Span<MyGPUEmitterLayoutData> span)
    {
        maxEmit = 0;
        particleLights.Clear();
        var now = Now();
        finishedEffects.Clear();
        foreach (var effect in effects.Values)
        {
            if (effect.Dying)
            {
                UpdateDying(effect, now, camera, span);
                continue;
            }
            if (!effect.HasState)
                continue;
            if (shaderWeather.ReplacedEffect != null && effect.Data.Name == shaderWeather.ReplacedEffect)
                continue;

            if (effect.Weather)
            {
                UpdateWeatherEffect(effect, camera, delta, span);
                continue;
            }

            // Stock MyRenderParticleEffect.Update/UpdateLife; a finished effect is removed (Autodelete, reported to
            // the game with ParticleEffectRemoved so it releases its MyParticleEffect) or stops emitting.
            if (UpdateLife(effect, delta))
            {
                if (effect.State.Autodelete)
                {
                    BeginDying(effect, effect.State.InstantStop);
                    VRageRender.MyRenderProxy.ParticleEffectRemoved(effect.Id);
                    UpdateDying(effect, now, camera, span);
                    continue;
                }
                if (!effect.State.IsEmittingStopped)
                {
                    effect.State.IsEmittingStopped = true;
                    effect.Timer = effect.Duration;
                }
            }
            UpdateEmitters(effect, camera, delta, now, span);
            UpdateLights(effect);
        }
        foreach (var id in finishedEffects)
            effects.Remove(id);
    }

    private static bool UpdateLife(Effect effect, float delta)
    {
        if (!effect.Data.Enabled)
            return effect.State.IsStopped;
        if (effect.State.WorldMatrix == MatrixD.Zero)
            return true;
        if (effect.State.Velocity.HasValue)
            effect.State.WorldMatrix.Translation += effect.State.Velocity.Value * (effect.ElapsedTime - effect.LastTime);

        effect.LastTime = effect.ElapsedTime;
        if (effect.Timer > 0f)
        {
            effect.Timer -= delta;
            if (effect.Timer <= 0f)
            {
                effect.Timer = 0f;
                return true;
            }
        }
        if (effect.State.IsStopped)
            return true;
        effect.ElapsedTime += delta;
        effect.LoopTime += delta;
        if (effect.Data.Loop && effect.LoopTime >= effect.Duration)
        {
            effect.LoopTime = 0f;
            effect.SetRandomDuration();
        }
        return effect.Duration > 0f && effect.LoopTime > effect.Duration;
    }

    // Removed effect: keep the emitters (no emission) until the particles' lifespan has passed, then mark them dead
    // for one frame (the simulation kills their particles) and free the slots the frame after.
    private void UpdateDying(Effect effect, double now, CameraState camera, Span<MyGPUEmitterLayoutData> span)
    {
        var dead = now >= effect.DieAt;
        if (dead && effect.DeadSent)
        {
            ClearSlots(effect);
            finishedEffects.Add(effect.Id);
            if (effect.Weather)
                weatherEffects--;
            return;
        }
        foreach (var emitter in effect.Emitters)
        {
            if (emitter.Slot < 0)
                continue;
            var data = emitter.Last;
            data.NumParticlesToEmitThisFrame = 0;
            data.Flags |= GPUEmitterFlags.FreezeEmit;
            if (dead)
                data.Flags |= GPUEmitterFlags.Dead;
            data.Position = (Vector3)(emitter.LastWorld - camera.Position);
            data.PositionDelta = Vector3.Zero;
            if (emitter.Slot < span.Length)
                span[emitter.Slot] = data;
        }
        if (dead)
            effect.DeadSent = true;
    }

    // Stock MyParticleGPUGeneration.Draw/FillData + MyGPUEmitter.Update for one effect.
    private void UpdateEmitters(Effect effect, CameraState camera, float delta, double now,
        Span<MyGPUEmitterLayoutData> span)
    {
        var state = effect.State;
        var userScale = state.UserScale != 0f ? state.UserScale : 1f;
        var birth = state.UserBirthMultiplier;
        var colorMultiplier = Sanitize(state.UserColorMultiplier);
        var emitting = !state.IsEmittingStopped && !state.IsStopped;

        // Parent actor (ship, character, block): the effect matrix is relative to it.
        var hasParent = state.ParentID != uint.MaxValue;
        var parentFound = false;
        var parentWorld = MatrixD.Identity;
        if (hasParent && Actors?.Find(state.ParentID) is { } parent)
        {
            parentWorld = Actors.GetWorldMatrix(parent);
            parentFound = true;
        }

        foreach (var emitter in effect.Emitters)
        {
            try
            {
                var generation = emitter.Generation;
                if (emitter.Slot < 0)
                {
                    // Slots are taken lazily (also when the pool was full at creation time).
                    emitter.Slot = AllocateSlot();
                    if (emitter.Slot < 0)
                        continue;
                    emitter.NeedsComplete = true;
                    emitter.HasLast = false;
                }

                if (emitter.NeedsComplete)
                {
                    var complete = new MyGPUEmitterData();
                    emitter.Animated = generation.FillDataComplete(ref complete);
                    complete.Data.CameraSoftRadius *= state.CameraSoftRadiusMultiplier != 0f ? state.CameraSoftRadiusMultiplier : 1f;
                    complete.Data.SoftParticleDistanceScale *= state.SoftParticleDistanceScaleMultiplier != 0f
                        ? state.SoftParticleDistanceScaleMultiplier
                        : 1f;
                    emitter.TextureIndex = GetTextureIndex(complete.AtlasTexture);
                    complete.Data.TextureIndex1 = GenerateTextureIndex(complete);
                    generation.FillData(effect.ElapsedTime, ref complete);
                    emitter.Data = complete;
                    emitter.NeedsComplete = false;
                }
                else if (emitter.Animated || state.AnimDirty)
                {
                    var refill = emitter.Data;
                    generation.FillData(effect.ElapsedTime, ref refill);
                    emitter.Data = refill;
                }

                var data = emitter.Data;
                data.CameraBias *= userScale;

                // World position and rotation (stock CalculateWorldMatrix + MyGPUEmitter.Update).
                var matrix = state.WorldMatrix;
                var offset = Vector3D.TransformNormal(generation.Offset.GetValue() * userScale, matrix);
                var position = matrix.Translation + offset;
                var rotation = matrix.Rotation;
                rotation.Transpose();
                if (hasParent)
                {
                    if (parentFound)
                    {
                        position = Vector3D.Transform(position, parentWorld);
                        if (data.KeepXFramesAhead != 0)
                            position += parentWorld.Forward * data.KeepXFramesAhead;
                        // Stock: data.Rotation = parentRotation^T x localRotation^T.
                        var parentRotation = parentWorld.Rotation;
                        parentRotation.Transpose();
                        emitter.LastRotation = parentRotation;
                        Matrix3x3.Multiply(ref parentRotation, ref rotation, out rotation);
                    }
                    else
                    {
                        position = emitter.HasLast ? emitter.LastWorld : position;
                        var lastRotation = emitter.LastRotation;
                        Matrix3x3.Multiply(ref lastRotation, ref rotation, out rotation);
                    }
                }

                var relative = (Vector3)(position - camera.Position);
                if (data.CameraBias != 0f && relative.LengthSquared() > 1e-8f)
                    relative -= Vector3.Normalize(relative) * data.CameraBias;
                var layout = data.Data;
                layout.Position = relative;
                layout.PositionDelta = emitter.HasLast && generation.MotionInterpolation.GetValue()
                    ? (Vector3)(position - emitter.LastWorld)
                    : Vector3.Zero;
                emitter.LastWorld = position;
                emitter.HasLast = true;
                layout.Rotation = rotation;
                layout.Scale = userScale;

                // Gravity (stock MyGravity: refreshed every 1.5 s, at most 100 m/s^2) x the generation's factor.
                if (Math.Abs(data.GravityFactor) > 0.001f)
                {
                    if (now - effect.GravityTime > 1.5)
                    {
                        var gravity = MyGravityProviderSystem.CalculateTotalGravityInPoint(position);
                        if (gravity.LengthSquared() > 10000f)
                            gravity = Vector3.Normalize(gravity) * 100f;
                        effect.Gravity = gravity;
                        effect.GravityTime = now;
                    }
                    layout.Gravity = effect.Gravity * data.GravityFactor;
                }
                else
                {
                    layout.Gravity = Vector3.Zero;
                }

                // User multipliers (stock FillData).
                layout.Color0 *= colorMultiplier;
                layout.Color1 *= colorMultiplier;
                layout.Color2 *= colorMultiplier;
                layout.Color3 *= colorMultiplier;
                var radius = state.UserRadiusMultiplier;
                layout.ParticleSize0 *= radius;
                layout.ParticleSize1 *= radius;
                layout.ParticleSize2 *= radius;
                layout.ParticleSize3 *= radius;
                layout.UserRadiusMultiplier = radius;
                layout.UserVelocityMultiplier = state.UserVelocityMultiplier;
                layout.UserColorIntensityMultiplier = state.UserColorIntensityMultiplier;
                layout.UserLifeMultiplier = state.UserLifeMultiplier;
                layout.UserFadeMultiplier = state.UserFadeMultiplier;
                layout.TextureIndex1 = (layout.TextureIndex1 & 0x00FFFFFFu) | ((uint)emitter.TextureIndex << 24);

                // Emission: particles per second (fractional carry) + ParticlesPerFrame bursts at their key times.
                var far = data.DistanceMaxSqr > 0f && relative.LengthSquared() > data.DistanceMaxSqr;
                var emit = 0;
                if (emitting && !far && generation.Enabled.GetValue())
                {
                    generation.ParticlesPerSecond.GetInterpolatedValue(effect.ElapsedTime, out float pps);
                    emitter.Fraction += Math.Max(pps * birth, 0f) * delta;
                    emit = (int)emitter.Fraction;
                    emitter.Fraction -= emit;
                    if (generation.ParticlesPerFrame.GetKeysCount() > 0)
                    {
                        generation.ParticlesPerFrame.GetNextValue(emitter.GenerationLastTime, out float burst,
                            out float burstTime, out _);
                        if (burstTime >= emitter.GenerationLastTime && burstTime < effect.LoopTime)
                            emit += (int)(burst * birth);
                    }
                }
                emitter.GenerationLastTime = effect.LoopTime;
                // Beyond stock: continuous trails. A motion-interpolated generation (rocket/missile trails) emits at
                // least enough particles this frame that consecutive ones overlap along the emitter's movement (spacing
                // <= half a particle radius, at most 64 per frame); the emit shader spreads them over the segment. Stock
                // keeps its per-second rate, which leaves a dotted trail behind fast emitters.
                if (emitting && !far && !stockTrails && layout.PositionDelta.LengthSquared() > 1e-6f &&
                    generation.Enabled.GetValue())
                {
                    generation.ParticlesPerSecond.GetInterpolatedValue(effect.ElapsedTime, out float trailPps);
                    var particleRadius = Math.Max(layout.ParticleSize0 * userScale, 0.05f);
                    if (trailPps * birth > 0f)
                    {
                        var needed = (int)Math.Ceiling(layout.PositionDelta.Length() / (particleRadius * 0.5f));
                        emit = Math.Max(emit, Math.Min(needed, 64));
                    }
                }
                emit = Math.Clamp(emit, 0, 4096);
                layout.NumParticlesToEmitThisFrame = emit;
                if (emit > 0)
                    layout.Flags &= ~GPUEmitterFlags.FreezeEmit;
                else
                    layout.Flags |= GPUEmitterFlags.FreezeEmit;
                if (state.IsSimulationPaused)
                    layout.Flags |= GPUEmitterFlags.FreezeSimulate;
                else
                    layout.Flags &= ~GPUEmitterFlags.FreezeSimulate;
                layout.Flags &= ~GPUEmitterFlags.Dead;

                emitter.Last = layout;
                if (emitter.Slot < span.Length)
                    span[emitter.Slot] = layout;
                if (emit > maxEmit)
                    maxEmit = emit;
            }
            catch (Exception e)
            {
                if (loggedTextures.Add(effect.Data.Name))
                    RenderLog.Warning($"Particle effect '{effect.Data.Name}' update failed: {e.Message}");
            }
        }
    }

    // Stock WM_* weather effects: emitter volume oriented from local planet gravity (see the class comment).
    private void UpdateWeatherEffect(Effect effect, CameraState camera, float delta, Span<MyGPUEmitterLayoutData> span)
    {
            var world = effect.State.WorldMatrix;
            if (world == MatrixD.Zero || world.Translation == Vector3D.Zero)
            {
                if (Environment.GetEnvironmentVariable("VULKAN_DEBUG_WEATHER") == "1" && loggedIdentity.Add(effect.Id))
                    RenderLog.Info($"Weather effect {effect.Id} {effect.Data.Name} has identity world matrix (state update pending)");
                return;
            }

            effect.Elapsed += delta;
            effect.LoopTime += delta;
            if (effect.Data.Loop && effect.Duration > 0f && effect.LoopTime > effect.Duration)
                effect.LoopTime %= effect.Duration;

            var emitting = !effect.State.IsStopped && !effect.State.IsEmittingStopped &&
                           (effect.Data.Loop || effect.LoopTime <= effect.Duration);
            var userScale = effect.State.UserScale != 0f ? effect.State.UserScale : 1f;
            var birth = effect.State.UserBirthMultiplier != 0f ? effect.State.UserBirthMultiplier : 1f;
            var radius = effect.State.UserRadiusMultiplier != 0f ? effect.State.UserRadiusMultiplier : 1f;
            var velocity = effect.State.UserVelocityMultiplier != 0f ? effect.State.UserVelocityMultiplier : 1f;
            var colorIntensity = effect.State.UserColorIntensityMultiplier != 0f
                ? effect.State.UserColorIntensityMultiplier
                : 1f;
            var life = effect.State.UserLifeMultiplier != 0f ? effect.State.UserLifeMultiplier : 1f;
            var fade = effect.State.UserFadeMultiplier != 0f ? effect.State.UserFadeMultiplier : 1f;
            var colorMultiplier = Sanitize(effect.State.UserColorMultiplier);

            foreach (var emitter in effect.Emitters)
            {
                try
                {
                    var generation = emitter.Generation;
                    if (emitter.Slot < 0)
                    {
                        emitter.Slot = AllocateSlot();
                        if (emitter.Slot < 0)
                            continue;
                        emitter.NeedsComplete = true;
                    }
                    if (emitter.NeedsComplete)
                    {
                        var complete = new MyGPUEmitterData();
                        generation.FillDataComplete(ref complete);
                        emitter.TextureIndex = GetTextureIndex(complete.AtlasTexture);
                        complete.Data.TextureIndex1 = GenerateTextureIndex(complete) | ((uint)emitter.TextureIndex << 24);
                        emitter.Data = complete;
                        emitter.NeedsComplete = false;
                    }
                    var data = emitter.Data;
                    generation.FillData(effect.LoopTime, ref data);
                    // Orient the emitter volume from the planet's local gravity, not the incoming
                    // camera-derived weather matrix. This keeps all weather effects planet-aligned
                    // while the particles themselves stay camera-relative.
                    var baseGravity = MyGravityProviderSystem.CalculateTotalGravityInPoint(world.Translation);
                    var baseGravityLength = baseGravity.Length();
                    MatrixD planetWorld = world;
                    if (baseGravityLength > 1e-4f)
                    {
                        planetWorld = MatrixD.CreateFromDir(baseGravity / baseGravityLength);
                        planetWorld.Translation = world.Translation;
                    }

                    var offset = generation.Offset.GetValue() * userScale;
                    var offsetWorld = Vector3D.TransformNormal(offset, planetWorld);
                    var effectPosition = world.Translation;
                    var weatherRadius = WeatherRadius;
                    if (weatherRadius < 499.5f)
                    {
                        // Particle weather range: shrink the game's weather scatter (stock ParticleRadius is 500 m)
                        // toward the camera, concentrating the effects near the viewer (denser look).
                        effectPosition = camera.Position + (effectPosition - camera.Position) * (weatherRadius / 500.0);
                    }
                    var worldPosition = effectPosition + offsetWorld;
                    var position = (Vector3)(worldPosition - camera.Position);
                    var positionDelta = emitter.HasLast ? (Vector3)(worldPosition - emitter.LastWorld) : Vector3.Zero;
                    emitter.LastWorld = worldPosition;
                    emitter.HasLast = true;

                    var gravity = MyGravityProviderSystem.CalculateTotalGravityInPoint(worldPosition);
                    var gravityLength = gravity.Length();
                    if (gravityLength > 1e-4f)
                    {
                        var direction = gravity / gravityLength;
                        if (Vector3D.Dot(direction, (Vector3)planetWorld.Forward) < 0.9999)
                        {
                            planetWorld = MatrixD.CreateFromDir(direction);
                            planetWorld.Translation = world.Translation;
                        }
                    }
                    var rotation = planetWorld.Rotation;
                    rotation.Transpose();

                    data.Data.Position = position;
                    data.Data.PositionDelta = positionDelta;
                    data.Data.Rotation = rotation;
                    data.Data.Scale = userScale;
                    if (gravityLength > 100f)
                        gravity *= 100f / gravityLength;
                    data.Data.Gravity = gravity * data.GravityFactor;
                    data.WorldPosition = worldPosition;
                    if (!weatherLogged &&
                        Environment.GetEnvironmentVariable("VULKAN_DEBUG_WEATHER") == "1" &&
                        effect.Data.Name.StartsWith("WM_", StringComparison.Ordinal))
                    {
                        weatherLogged = true;
                        var total = MyGravityProviderSystem.CalculateTotalGravityInPoint(worldPosition);
                        RenderLog.Info($"Weather {effect.Data.Name}: planetForward={planetWorld.Forward} worldUp={world.Up} worldForward={world.Forward} " +
                                       $"gravityFactor={data.GravityFactor:F2} gravity={gravity} total={total} " +
                                       $"flags=0x{(uint)data.Data.Flags:X} dir={data.Data.Direction} " +
                                       $"velocity={data.Data.Velocity} accel={data.Data.AccelerationVector} " +
                                       $"motion={data.Data.MotionInheritance} " +
                                       $"worldPos={worldPosition} camera={camera.Position}");
                    }
                    data.Data.Color0 *= colorMultiplier;
                    data.Data.Color1 *= colorMultiplier;
                    data.Data.Color2 *= colorMultiplier;
                    data.Data.Color3 *= colorMultiplier;
                    data.Data.ParticleSize0 *= radius;
                    data.Data.ParticleSize1 *= radius;
                    data.Data.ParticleSize2 *= radius;
                    data.Data.ParticleSize3 *= radius;
                    data.Data.UserRadiusMultiplier = radius;
                    data.Data.UserVelocityMultiplier = velocity;
                    data.Data.UserColorIntensityMultiplier = colorIntensity;
                    data.Data.UserLifeMultiplier = life;
                    data.Data.UserFadeMultiplier = fade;
                    data.Data.TextureIndex1 =
                        (data.Data.TextureIndex1 & 0x00FFFFFFu) | ((uint)emitter.TextureIndex << 24);

                    float pps = 0f;
                    if (emitting && generation.Enabled.GetValue())
                        generation.ParticlesPerSecond.GetInterpolatedValue(effect.LoopTime, out pps);
                    pps *= birth * WeatherDensity;

                    var emit = 0;
                    if (pps > 0f)
                    {
                        emitter.Fraction += pps * delta;
                        emit = (int)emitter.Fraction;
                        emitter.Fraction -= emit;
                    }
                    if (emit < 0)
                        emit = 0;
                    if (emit > 4096)
                        emit = 4096;

                    data.Data.NumParticlesToEmitThisFrame = emit;
                    if (emitting)
                        data.Data.Flags &= ~GPUEmitterFlags.FreezeEmit;
                    else
                        data.Data.Flags |= GPUEmitterFlags.FreezeEmit;
                    if (effect.State.IsStopped)
                        data.Data.Flags |= GPUEmitterFlags.Dead;
                    else
                        data.Data.Flags &= ~GPUEmitterFlags.Dead;

                    emitter.Last = data.Data;
                    if (emitter.Slot < span.Length)
                        span[emitter.Slot] = data.Data;
                    if (emit > maxEmit)
                        maxEmit = emit;
                    if (emit > 0 && loggedEffects.Add(effect.Data.Name + ":emit"))
                        RenderLog.Info($"Particle emit: {effect.Data.Name} gen={generation.Name} pps={pps:F1} emit={emit} tex={emitter.TextureIndex} atlas={data.AtlasTexture}");
                }
                catch (Exception e)
                {
                    if (loggedTextures.Add(effect.Data.Name))
                        RenderLog.Warning($"Particle effect '{effect.Data.Name}' update failed: {e.Message}");
                }
            }
    }

    private unsafe void Barrier(VkCommandBuffer commands, VkPipelineStageFlags2 srcStage,
        VkAccessFlags2 srcAccess, VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
    {
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = srcStage,
            srcAccessMask = srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    public unsafe void Dispose()
    {
        var api = context.Device.Api;
        foreach (var handle in new[] { resetPipeline, emitPipeline, simulationArgsPipeline, simulatePipeline, collidePipeline, pipeline, oitPipeline })
            if (handle != VkPipeline.Null)
                context.Release(() => api.vkDestroyPipeline(handle, null));
        particles.Dispose();
        foreach (var buffer in aliveLists)
            buffer.Dispose();
        foreach (var buffer in aliveCounts)
            buffer.Dispose();
        deadList.Dispose();
        deadCount.Dispose();
        drawArgs.Dispose();
        simArgs.Dispose();
        indexBuffer.Dispose();
        shaderWeather.Dispose();
    }
}
