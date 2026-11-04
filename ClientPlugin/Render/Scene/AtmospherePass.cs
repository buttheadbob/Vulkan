using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using VRageMath;
using VRageRender.Messages;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Planet atmospheres. Stock renders a sphere proxy with a scattering shader into the G-buffer;
// this pass ports the stock single-scattering integral (Earth-scaled constants from the planet's
// AtmosphereSettings) and draws it over the opaque scene. The proxy is a unit sphere scaled to
// the atmosphere top; the fragment keeps only the camera-facing hemisphere, so no culling or
// geometry LOD is needed. Depth testing stays read-only against the opaque scene.
internal sealed class AtmospherePass : IDisposable
{
    private const float EarthRadius = 6360000f;

    [StructLayout(LayoutKind.Sequential)]
    private struct SphereVertex
    {
        public Vector3 Position;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public ulong Frame;
        public Vector4 CenterAndRadius;
        public Vector4 Radii;
        public Vector4 Scattering;
        public Vector4 Mie;
        public Vector4 Params;
        public Vector4 Aerial; // x: FogIntensity
    }

    private sealed class Atmosphere
    {
        public uint Id;
        public Vector3D Center;
        public float PlanetRadius;
        public float AtmosphereRadius;
        public float SourceAtmosphereRadius;
        public float GroundRadius;
        public float PlanetScale;
        public float AtmosphereScale;
        public MyAtmosphereSettings Settings;
        // Stock density LUT (AtmosphereLut): parameters key, background computation, uploaded image + bindless slot.
        public string LutKey;
        public System.Threading.Tasks.Task<float[]> LutTask;
        public GpuImage Lut;
        public uint LutSlot;
    }

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    private readonly VkPipeline probePipeline;
    private readonly VkPipeline aerialPipeline;
    private readonly GpuBuffer vertices;
    private readonly GpuBuffer indices;
    private readonly uint indexCount;
    private readonly Dictionary<uint, Atmosphere> atmospheres = new();

    public unsafe AtmospherePass(GpuContext context, VkSampleCountFlags samples)
    {
        this.context = context;

        var blend = new VkPipelineColorBlendAttachmentState
        {
            blendEnable = true,
            srcColorBlendFactor = VkBlendFactor.One,
            dstColorBlendFactor = VkBlendFactor.One,
            colorBlendOp = VkBlendOp.Add,
            srcAlphaBlendFactor = VkBlendFactor.One,
            dstAlphaBlendFactor = VkBlendFactor.One,
            alphaBlendOp = VkBlendOp.Add,
            colorWriteMask = VkColorComponentFlags.All,
        };
        var noWrite = new VkPipelineColorBlendAttachmentState
        {
            blendEnable = false,
            colorWriteMask = VkColorComponentFlags.None,
        };

        GraphicsPipelineBuilder Builder(VkSampleCountFlags sampleCount, bool mainPass) => new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Atmosphere.Code.ToArray(),
            VertexEntry = ShaderBytecode.Atmosphere.VertexMain,
            FragmentEntry = ShaderBytecode.Atmosphere.FragmentMain,
            ColorFormats = mainPass ? SceneTargets.MainColorFormats
                : [SceneTargets.ColorFormat, SceneTargets.GBufferFormat, SceneTargets.GBufferFormat],
            DepthFormat = SceneTargets.DepthFormat,
            Topology = VkPrimitiveTopology.TriangleList,
            CullMode = VkCullModeFlags.None,
            DepthTest = true,
            DepthWrite = false,
            DepthCompare = VkCompareOp.GreaterOrEqual,
            Samples = sampleCount,
            BlendStates = mainPass ? [blend, noWrite, noWrite, noWrite] : [blend, noWrite, noWrite],
            VertexBindings =
            [
                new VkVertexInputBindingDescription
                {
                    binding = 0, stride = (uint)sizeof(SphereVertex), inputRate = VkVertexInputRate.Vertex,
                },
            ],
            VertexAttributes =
            [
                new VkVertexInputAttributeDescription
                {
                    location = 0, binding = 0, format = VkFormat.R32G32B32Sfloat, offset = 0,
                },
            ],
        };
        pipeline = Builder(samples, mainPass: true).Build(context, "atmosphere");
        // Reflection-probe faces are single-sample.
        probePipeline = Builder(VkSampleCountFlags.Count1, mainPass: false).Build(context, "atmosphere-probe");
        aerialPipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Atmosphere.Code.ToArray(),
            VertexEntry = ShaderBytecode.Atmosphere.AerialVertex,
            FragmentEntry = ShaderBytecode.Atmosphere.AerialFragment,
            ColorFormats = [SceneTargets.ColorFormat],
            DepthFormat = VkFormat.Undefined,
            Topology = VkPrimitiveTopology.TriangleList,
            CullMode = VkCullModeFlags.None,
            DepthTest = false,
            DepthWrite = false,
            Samples = VkSampleCountFlags.Count1,
            BlendStates = [blend],
        }.Build(context, "atmosphere-aerial");

        (vertices, indices, indexCount) = CreateSphere(context);
    }

    // Environment.Planet.AtmosphereIntensityMultiplier from MyRenderMessageUpdatePlanetSettings (0 until the
    // message arrives; treated as 1 then).
    private float intensityMultiplier = 1f;
    public float IntensityMultiplier
    {
        get => intensityMultiplier;
        set => intensityMultiplier = value > 0f ? value : 1f;
    }

    public void Create(MyRenderMessageCreateRenderEntityAtmosphere message)
    {
        if (message.AtmosphereRadius <= 0f || message.PlanetRadius <= 0f ||
            message.AtmosphereRadius <= message.PlanetRadius)
            return;

        var settings = MyAtmosphereSettings.Defaults();
        var atmosphere = new Atmosphere
        {
            Id = message.ID,
            Center = message.WorldMatrix.Translation,
            PlanetRadius = message.PlanetRadius,
            AtmosphereRadius = message.AtmosphereRadius,
            SourceAtmosphereRadius = message.AtmosphereRadius,
            Settings = settings,
        };
        Configure(atmosphere);
        atmospheres[message.ID] = atmosphere;
    }

    public void UpdateSettings(MyRenderMessageUpdateAtmosphereSettings message)
    {
        if (!atmospheres.TryGetValue(message.ID, out var atmosphere))
            return;
        atmosphere.Settings = message.Settings;
        Configure(atmosphere);
        if (Environment.GetEnvironmentVariable("VULKAN_DEBUG_ATMOSPHERE") == "1")
        {
            var t = message.Settings;
            RenderLog.Info($"Atmosphere settings {message.ID}: MieG {t.MieG} intensity {t.Intensity} fogIntensity {t.FogIntensity} " +
                           $"rayleighScattering {t.RayleighScattering} mieColorScattering {t.MieColorScattering} rayleighHeight {t.RayleighHeight} " +
                           $"rayleighHeightSpace {t.RayleighHeightSpace} mieHeight {t.MieHeight} top {t.AtmosphereTopModifier} " +
                           $"seaLevel {t.SeaLevelModifier} transition {t.RayleighTransitionModifier}; configured top {atmosphere.AtmosphereRadius} " +
                           $"ground {atmosphere.GroundRadius} planetScale {atmosphere.PlanetScale} atmosphereScale {atmosphere.AtmosphereScale}");
        }
    }

    public bool Enabled { get; set; } = true;

    public void Remove(uint id)
    {
        if (atmospheres.Remove(id, out var removed))
            ReleaseLut(removed);
    }

    public void Clear()
    {
        foreach (var atmosphere in atmospheres.Values)
            ReleaseLut(atmosphere);
        atmospheres.Clear();
    }

    private void ReleaseLut(Atmosphere atmosphere)
    {
        atmosphere.LutTask = null;
        if (atmosphere.Lut != null)
        {
            atmosphere.Lut.Dispose();
            context.Bindless.FreeTextureSlot(atmosphere.LutSlot);
        }
        atmosphere.Lut = null;
        atmosphere.LutSlot = 0;
        atmosphere.LutKey = null;
    }

    // VULKAN_NO_ATMOSPHERE_LUT=1: keep the direct integration of the sun transmittance instead of the stock LUT.
    private static readonly bool NoLut = Environment.GetEnvironmentVariable("VULKAN_NO_ATMOSPHERE_LUT") == "1";

    // Once per frame on the render thread before the upload queue is recorded: starts the stock density LUT computation
    // when an atmosphere's parameters changed and uploads finished tables. Until the table exists the shader integrates the
    // sun transmittance directly.
    public void Update()
    {
        if (NoLut)
            return;
        foreach (var atmosphere in atmospheres.Values)
        {
            var ground = atmosphere.GroundRadius / (double)atmosphere.PlanetScale;
            var top = atmosphere.AtmosphereRadius / (double)atmosphere.PlanetScale;
            var scale = (double)atmosphere.AtmosphereScale;
            var rayleighHeight = 8000.0 * atmosphere.Settings.RayleighHeight;
            var mieHeight = 1200.0 * atmosphere.Settings.MieHeight;
            var key = FormattableString.Invariant($"{ground:R}|{top:R}|{scale:R}|{rayleighHeight:R}|{mieHeight:R}");
            if (key != atmosphere.LutKey)
            {
                atmosphere.LutKey = key;
                atmosphere.LutTask = AtmosphereLut.ComputeAsync(ground, top, scale, rayleighHeight, mieHeight);
            }
            if (atmosphere.LutTask is { IsCompleted: true } task)
            {
                atmosphere.LutTask = null;
                if (task.IsCompletedSuccessfully)
                    UploadLut(atmosphere, task.Result);
                else
                    RenderLog.Warning($"Atmosphere LUT failed: {task.Exception?.GetBaseException().Message}");
            }
        }
    }

    private unsafe void UploadLut(Atmosphere atmosphere, float[] data)
    {
        var image = GpuImage.Create2D(context, AtmosphereLut.Width, AtmosphereLut.Height, 1, 1,
            VkFormat.R32G32Sfloat, VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst);
        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(AtmosphereLut.Width, AtmosphereLut.Height, 1),
        };
        context.Uploads.UploadImage(image, System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.AsSpan()), [region]);
        var slot = context.Bindless.AllocateTextureSlot();
        context.Bindless.WriteTexture(slot, image.View);
        var oldImage = atmosphere.Lut;
        var oldSlot = atmosphere.LutSlot;
        atmosphere.Lut = image;
        atmosphere.LutSlot = slot;
        if (oldImage != null)
        {
            oldImage.Dispose();
            context.Bindless.FreeTextureSlot(oldSlot);
        }
        RenderLog.Info($"Atmosphere LUT {atmosphere.Id} uploaded ({AtmosphereLut.Width}x{AtmosphereLut.Height}, slot {slot})");
    }

    private static void Configure(Atmosphere atmosphere)
    {
        var settings = atmosphere.Settings;
        if (settings.Intensity == 0f)
            settings.Intensity = 1f;
        if (settings.AtmosphereTopModifier == 0f)
            settings.AtmosphereTopModifier = 1f;
        if (settings.SeaLevelModifier == 0f)
            settings.SeaLevelModifier = 1f;
        if (settings.RayleighHeight == 0f)
            settings.RayleighHeight = 10f;
        if (settings.RayleighHeightSpace == 0f)
            settings.RayleighHeightSpace = settings.RayleighHeight;
        if (settings.RayleighTransitionModifier == 0f)
            settings.RayleighTransitionModifier = 1f;
        if (settings.MieHeight == 0f)
            settings.MieHeight = 50f;
        if (settings.MieG == 0f)
            settings.MieG = 0.9998f;
        atmosphere.Settings = settings;

        atmosphere.PlanetScale = atmosphere.PlanetRadius / EarthRadius;
        atmosphere.AtmosphereScale = (atmosphere.SourceAtmosphereRadius - atmosphere.PlanetRadius) /
                                     (atmosphere.PlanetRadius * 0.5f);
        atmosphere.AtmosphereRadius = atmosphere.SourceAtmosphereRadius * settings.AtmosphereTopModifier;
        atmosphere.GroundRadius = atmosphere.PlanetRadius * 1.01f * settings.SeaLevelModifier;
    }

    // Environment.Planet.AtmosphereIntensityAmbientMultiplier / AtmosphereDesaturationFactorForward: stock
    // renders the atmosphere into the environment probe with these (MyAtmosphereRenderer.RenderEnvProbe).
    public float AmbientIntensityMultiplier { get; set; } = 3f;
    public float ProbeDesaturation { get; set; }

    // probe = true: draws into a single-sample reflection-probe face with the ambient multiplier.
    // VULKAN_NO_ATMOSPHERE=1: no atmosphere sky pass (comparisons).
    private static readonly bool NoAtmosphere = Environment.GetEnvironmentVariable("VULKAN_NO_ATMOSPHERE") == "1";

    // VULKAN_SKY_SCALE=<x>: test multiplier on the main-view atmosphere intensity (stock sky brightness comparisons).
    private static readonly float DebugSkyScale =
        float.TryParse(System.Environment.GetEnvironmentVariable("VULKAN_SKY_SCALE"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var skyScale) && skyScale > 0f
            ? skyScale : 1f;

    public unsafe void Record(VkCommandBuffer commands, CameraState camera, ulong frameConstants, bool probe = false)
    {
        if (!Enabled || atmospheres.Count == 0 || frameConstants == 0 || NoAtmosphere)
            return;

        var api = context.Device.Api;
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, probe ? probePipeline : pipeline);
        var multiplier = probe ? AmbientIntensityMultiplier : IntensityMultiplier * DebugSkyScale;
        var desaturation = probe ? ProbeDesaturation : 0f;
        var vertexBuffer = vertices.Handle;
        ulong vertexOffset = 0;
        api.vkCmdBindVertexBuffers(commands, 0, 1, &vertexBuffer, &vertexOffset);
        api.vkCmdBindIndexBuffer(commands, indices.Handle, 0, VkIndexType.Uint32);

        foreach (var atmosphere in atmospheres.Values)
        {
            if (!TryBuildPush(atmosphere, camera, frameConstants, multiplier, desaturation, out var push))
                continue;
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, (uint)sizeof(PushConstants), &push);
            api.vkCmdDrawIndexed(commands, indexCount, 1, 0, 0, 0);
        }
    }

    private static bool TryBuildPush(Atmosphere atmosphere, CameraState camera, ulong frameConstants, float multiplier,
        float desaturation, out PushConstants push)
    {
        push = default;
        var center = (Vector3)(atmosphere.Center - camera.Position);
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z))
            return false;

        var distance = center.Length();
        var inside = distance < atmosphere.AtmosphereRadius;

        var settings = atmosphere.Settings;
        var boundary = atmosphere.AtmosphereRadius * settings.RayleighTransitionModifier;
        var transition = distance > boundary
            ? MathHelper.Clamp((distance - boundary) / boundary, 0f, 1f)
            : 0f;
        var rayleighHeight = 8000f *
            MathHelper.Lerp(settings.RayleighHeight, settings.RayleighHeightSpace, transition);

        var rayleighScattering = settings.RayleighScattering;
        if (rayleighScattering.LengthSquared() < 1e-12f)
            rayleighScattering = new Vector3(20f, 7.5f, 10f);
        var mieScattering = settings.MieColorScattering;
        if (mieScattering.LengthSquared() < 1e-12f)
            mieScattering = new Vector3(50f);

        var betaRayleigh = new Vector3(5.8e-06f, 1.35e-05f, 3.31e-05f) / rayleighScattering;
        var betaMie = new Vector3(2e-05f) / mieScattering;

        push = new PushConstants
        {
            Frame = frameConstants,
            CenterAndRadius = new Vector4(center, atmosphere.AtmosphereRadius),
            Radii = new Vector4(atmosphere.GroundRadius, atmosphere.AtmosphereRadius,
                atmosphere.PlanetScale, atmosphere.AtmosphereScale),
            Scattering = new Vector4(betaRayleigh, rayleighHeight),
            Mie = new Vector4(betaMie, 1200f * settings.MieHeight),
            // Stock FillAtmosphereConstants: Settings.Intensity * Environment.Planet.AtmosphereIntensityMultiplier.
            Params = new Vector4(settings.MieG, settings.Intensity * multiplier, inside ? 1f : 0f, desaturation),
            Aerial = new Vector4(settings.FogIntensity, atmosphere.LutSlot, 0f, 0f), // y: stock density LUT bindless slot (0 = none)
        };
        return true;
    }

    // Aerial perspective (stock atmosphere on geometry beyond 1 km): a full-screen pass over the resolved
    // depth, drawn into the single-sample scene colour inside an existing rendering scope.
    // VULKAN_NO_AERIAL=1: no aerial perspective on distant geometry (comparisons).
    private static readonly bool NoAerial = Environment.GetEnvironmentVariable("VULKAN_NO_AERIAL") == "1";

    public unsafe void RecordAerial(VkCommandBuffer commands, CameraState camera, ulong frameConstants)
    {
        if (!Enabled || atmospheres.Count == 0 || frameConstants == 0 || NoAerial)
            return;
        var api = context.Device.Api;
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, aerialPipeline);
        foreach (var atmosphere in atmospheres.Values)
        {
            if (!TryBuildPush(atmosphere, camera, frameConstants, IntensityMultiplier, 0f, out var push) ||
                atmosphere.Settings.FogIntensity <= 0f)
                continue;
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, (uint)sizeof(PushConstants), &push);
            api.vkCmdDraw(commands, 3, 1, 0, 0);
        }
    }

    private static (GpuBuffer vertices, GpuBuffer indices, uint count) CreateSphere(GpuContext context)
    {
        const int longitudes = 64;
        const int latitudes = 32;
        var vertexData = new SphereVertex[(longitudes + 1) * (latitudes + 1)];
        var indexData = new uint[longitudes * latitudes * 6];

        var v = 0;
        for (var lat = 0; lat <= latitudes; lat++)
        {
            var theta = MathF.PI * lat / latitudes;
            var sinTheta = MathF.Sin(theta);
            var cosTheta = MathF.Cos(theta);
            for (var lon = 0; lon <= longitudes; lon++)
            {
                var phi = MathF.PI * 2f * lon / longitudes;
                vertexData[v++] = new SphereVertex
                {
                    Position = new Vector3(sinTheta * MathF.Cos(phi), cosTheta, sinTheta * MathF.Sin(phi)),
                };
            }
        }

        var i = 0;
        for (var lat = 0; lat < latitudes; lat++)
        {
            for (var lon = 0; lon < longitudes; lon++)
            {
                var a = (uint)(lat * (longitudes + 1) + lon);
                var b = a + (uint)longitudes + 1;
                indexData[i++] = a;
                indexData[i++] = b;
                indexData[i++] = a + 1;
                indexData[i++] = a + 1;
                indexData[i++] = b;
                indexData[i++] = b + 1;
            }
        }

        var vertexBytes = MemoryMarshal.AsBytes(new ReadOnlySpan<SphereVertex>(vertexData)).ToArray();
        var indexBytes = MemoryMarshal.AsBytes(new ReadOnlySpan<uint>(indexData)).ToArray();
        var vertexBuffer = GpuBuffer.Create(context, (ulong)vertexBytes.Length,
            VkBufferUsageFlags.VertexBuffer | VkBufferUsageFlags.TransferDst, hostVisible: false);
        var indexBuffer = GpuBuffer.Create(context, (ulong)indexBytes.Length,
            VkBufferUsageFlags.IndexBuffer | VkBufferUsageFlags.TransferDst, hostVisible: false);
        vertexBuffer.DebugName = "atmosphere sphere vertices";
        indexBuffer.DebugName = "atmosphere sphere indices";
        context.Transfer.UploadBuffer(vertexBuffer, vertexBytes);
        context.Transfer.UploadBuffer(indexBuffer, indexBytes);
        return (vertexBuffer, indexBuffer, (uint)indexData.Length);
    }

    public unsafe void Dispose()
    {
        var api = context.Device.Api;
        var handle = pipeline;
        var probeHandle = probePipeline;
        var aerialHandle = aerialPipeline;
        context.Release(() => api.vkDestroyPipeline(handle, null));
        context.Release(() => api.vkDestroyPipeline(probeHandle, null));
        context.Release(() => api.vkDestroyPipeline(aerialHandle, null));
        Clear();
        vertices.Dispose();
        indices.Dispose();
    }
}
