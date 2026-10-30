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

// Stock-data GPU particle renderer. Weather effects (WM_*) are created by the game as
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

    private sealed class Effect
    {
        public uint Id;
        public MyParticleEffectData Data;
        public MyParticleEffectState State;
        public bool HasState;
        public double Elapsed;
        public float LoopTime;
        public float Duration;
        public readonly List<Emitter> Emitters = new();
    }

    private sealed class Emitter
    {
        public Effect Owner;
        public MyParticleGPUGenerationData Generation;
        public MyGPUEmitterData Data;
        public int Slot;
        public float Fraction;
        public int TextureIndex;
        public Vector3D LastWorld;
        public bool HasLast;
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
    private readonly VkPipeline pipeline;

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
    private int debugFrames;
    // Test aids (env-gated): VULKAN_DEBUG_WEATHER_RADIUS=<m>, VULKAN_DEBUG_WEATHER_DENSITY=<multiplier>.
    private readonly float debugWeatherRadius = ParseEnvFloat("VULKAN_DEBUG_WEATHER_RADIUS", 0f);
    private readonly float debugWeatherDensity = ParseEnvFloat("VULKAN_DEBUG_WEATHER_DENSITY", 1f);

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

        var blend = new VkPipelineColorBlendAttachmentState
        {
            blendEnable = true,
            srcColorBlendFactor = VkBlendFactor.SrcAlpha,
            dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            colorBlendOp = VkBlendOp.Add,
            srcAlphaBlendFactor = VkBlendFactor.One,
            dstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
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

        indexBuffer = CreateIndexBuffer(context);
        shaderWeather = new ProceduralWeather(context);
    }

    public bool Enabled { get; set; } = true;

    public bool HasEffects => effects.Count > 0;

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
            api.vkCreateComputePipelines(VkPipelineCache.Null, 1, &createInfo, null, &created)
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

    public void Create(MyRenderMessageCreateParticleEffect message)
    {
        var data = message.Data;
        if (data == null || string.IsNullOrEmpty(data.Name) ||
            !data.Name.StartsWith("WM_", StringComparison.Ordinal) || !data.Enabled)
            return;
        if (effects.ContainsKey(message.ID))
            return;

        if (loggedNames.Add(data.Name))
            RenderLog.Info($"Particle effect: {data.Name} ({data.GetGenerations().Count} generations)");
        var effect = new Effect
        {
            Id = message.ID,
            Data = data,
            Duration = data.DurationMax > data.DurationMin
                ? MathHelper.Lerp(data.DurationMin, data.DurationMax, (float)Random.Shared.NextDouble())
                : Math.Max(data.DurationMin, 1f),
        };

        foreach (var generation in data.GetGenerations())
        {
            var slot = AllocateSlot();
            if (slot < 0)
                break;
            var emitter = new Emitter
            {
                Owner = effect,
                Generation = generation,
                Slot = slot,
                TextureIndex = 0,
            };

            try
            {
                var emitterData = new MyGPUEmitterData();
                generation.FillDataComplete(ref emitterData);
                emitter.Data = emitterData;
                emitter.TextureIndex = GetTextureIndex(emitterData.AtlasTexture);
                emitter.Data.Data.TextureIndex1 = GenerateTextureIndex(emitterData) |
                                                  ((uint)emitter.TextureIndex << 24);
                if (Environment.GetEnvironmentVariable("VULKAN_DEBUG_WEATHER") == "1")
                {
                    generation.ParticlesPerSecond.GetInterpolatedValue(0f, out float pps0);
                    RenderLog.Info($"Particle generation {data.Name}/{generation.Name}: enabled={generation.Enabled.GetValue()} " +
                                   $"pps0={pps0:F1} ppsKeys={generation.ParticlesPerSecond.GetKeysCount()} " +
                                   $"flags=0x{(uint)emitterData.Data.Flags:X} size0={emitterData.Data.ParticleSize0:F3} " +
                                   $"streak={emitterData.Data.StreakMultiplier:F2} velocity={emitterData.Data.Velocity:F1} " +
                                   $"life={emitterData.Data.ParticleLifeSpan:F2} emitterSize={emitterData.Data.EmitterSize}");
                }
                if (Environment.GetEnvironmentVariable("VULKAN_DEBUG_WEATHER") == "1")
                    RenderLog.Info($"Particle atlas {data.Name}: tex={emitterData.AtlasTexture} " +
                                   $"dim={emitterData.AtlasDimension} offset={emitterData.AtlasFrameOffset} " +
                                   $"modulo={emitterData.AtlasFrameModulo} idx1=0x{emitterData.Data.TextureIndex1:X8} " +
                                   $"idx2=0x{emitterData.Data.TextureIndex2:X8}");
            }
            catch (Exception e)
            {
                RenderLog.Warning($"Particle generation '{generation.Name}' init failed: {e.Message}");
                freeSlots.Push(slot);
                continue;
            }

            effect.Emitters.Add(emitter);
        }

        if (effect.Emitters.Count > 0)
            effects[effect.Id] = effect;
        else
            ClearSlots(effect);
    }

    public void Update(MyRenderMessageUpdateParticleEffect message)
    {
        if (!effects.TryGetValue(message.State.ID, out var effect))
            return;
        effect.State = message.State;
        effect.HasState = true;
    }

    public void Remove(MyRenderMessageParticleEffectRemoved message)
    {
        if (!effects.Remove(message.Id, out var effect))
            return;
        ClearSlots(effect);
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
            freeSlots.Push(emitter.Slot);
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
        var delta = (float)Math.Clamp(now - lastUpdate, 0.0, 0.1);
        lastUpdate = now;
        var time = (float)now;
        var cameraDelta = hasLastCamera ? camera.Position - lastCameraPosition : Vector3D.Zero;
        lastCameraPosition = camera.Position;
        hasLastCamera = true;

        aerialFrameConstants = frameConstants;

        // Unmodified stock rain/snow/hail is drawn by the shader weather; its stock emitters are skipped.
        shaderWeatherActive = shaderWeather.Prepare(camera, targets, frameConstants, SkyOcclusion);

        // Emitter table in this frame's transient memory, sized to the highest slot in use.
        emitterCount = 0;
        foreach (var effect in effects.Values)
            foreach (var emitter in effect.Emitters)
                emitterCount = Math.Max(emitterCount, emitter.Slot + 1);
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
            NearPlane = Environment.GetEnvironmentVariable("VULKAN_SOFT_PARTICLES") != "0" && camera.Near > 0f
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

    public unsafe void RecordDraw(VkCommandBuffer commands, CameraState camera, SceneTargets targets)
    {
        // The state block lives in this frame's transient memory; without a compute pass this frame
        // there is nothing valid to draw from.
        var drawParticles = stateAddress != 0;
        var drawAerial = Aerial != null && aerialFrameConstants != 0;
        if (!Enabled || (!drawParticles && !shaderWeatherActive && !drawAerial))
            return;

        var api = context.Device.Api;
        var colorBarrier = new VkImageMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.FragmentShader,
            srcAccessMask = VkAccessFlags2.ShaderSampledRead,
            dstStageMask = VkPipelineStageFlags2.ColorAttachmentOutput,
            dstAccessMask = VkAccessFlags2.ColorAttachmentWrite,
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
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 2, pImageMemoryBarriers = toDraw };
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
        var m = Matrix.Transpose(camera.ViewProjectionAt0);
        return row switch
        {
            0 => new Vector4(m.M11, m.M12, m.M13, m.M14),
            1 => new Vector4(m.M21, m.M22, m.M23, m.M24),
            2 => new Vector4(m.M31, m.M32, m.M33, m.M34),
            _ => new Vector4(m.M41, m.M42, m.M43, m.M44),
        };
    }

    private void UpdateEffects(CameraState camera, float delta, float time, Span<MyGPUEmitterLayoutData> span)
    {
        maxEmit = 0;
        if (Environment.GetEnvironmentVariable("VULKAN_DEBUG_WEATHER") == "1" && ++debugFrames % 120 == 0)
        {
            var total = 0;
            var identity = 0;
            var valid = 0;
            foreach (var e in effects.Values)
            {
                if (!e.HasState) continue;
                total++;
                if (e.State.WorldMatrix.Translation == Vector3D.Zero) identity++;
                else valid++;
            }
            RenderLog.Info($"Weather effects: total={total} valid={valid} identity={identity}");
        }

        foreach (var effect in effects.Values)
        {
            if (!effect.HasState)
                continue;

            if (shaderWeather.ReplacedEffect != null && effect.Data.Name == shaderWeather.ReplacedEffect)
                continue;

            var world = effect.State.WorldMatrix;
            if (world == MatrixD.Zero || world.Translation == Vector3D.Zero)
            {
                if (Environment.GetEnvironmentVariable("VULKAN_DEBUG_WEATHER") == "1" && loggedIdentity.Add(effect.Id))
                    RenderLog.Info($"Weather effect {effect.Id} {effect.Data.Name} has identity world matrix (state update pending)");
                continue;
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
                    if (debugWeatherRadius > 0f)
                    {
                        // Test aid: shrink the game's weather scatter (stock ParticleRadius is 500 m)
                        // toward the camera so occlusion tests see dense rain near the viewer.
                        effectPosition = camera.Position + (effectPosition - camera.Position) * (debugWeatherRadius / 500.0);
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
                    pps *= birth * debugWeatherDensity;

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

                    emitter.Data = data;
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
        foreach (var handle in new[] { resetPipeline, emitPipeline, simulationArgsPipeline, simulatePipeline, pipeline })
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
