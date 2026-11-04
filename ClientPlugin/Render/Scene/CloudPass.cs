using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Models;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Textures;
using ClientPlugin.Render.Vulkan;
using VRageMath;
using VRageRender.Messages;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Planet cloud layers. Stock renders each layer as a scaled/rotated cloud sphere with the
// Clouds.hlsl shader (color texture + alphamask, cheap directional shading, distance alpha
// fade). The model comes from the game (CloudSphere.mwm); the layer textures are the
// planet generator's EarthFarClouds/Landsky maps with the stock _cm/_alphamask derivatives.
internal sealed class CloudPass : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public ulong Frame;
        public Vector4 World0;
        public Vector4 World1;
        public Vector4 World2;
        public Vector4 World3;
        public Vector4 Color;
        public uint ColorTexture;
        public uint AlphaTexture;
        public float LayerScale;
        public uint DebugMode;
    }

    private sealed class CloudLayer
    {
        public MyCloudLayerSettingsRender Settings;
        public TextureCache.Entry Color;
        public TextureCache.Entry Alpha;
        public float Rotation;
        public long LastTimestamp;
        public bool TexturesPrepared;
    }

    private readonly GpuContext context;
    private readonly TextureCache textures;
    private readonly ModelCache models;
    private readonly VkPipeline pipeline;
    private readonly Dictionary<uint, CloudLayer> layers = new();

    public CloudPass(GpuContext context, TextureCache textures, ModelCache models,
        VkSampleCountFlags samples)
    {
        this.context = context;
        this.textures = textures;
        this.models = models;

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
        var noWrite = new VkPipelineColorBlendAttachmentState
        {
            blendEnable = false,
            colorWriteMask = VkColorComponentFlags.None,
        };

        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Clouds.Code.ToArray(),
            VertexEntry = ShaderBytecode.Clouds.VertexMain,
            FragmentEntry = ShaderBytecode.Clouds.FragmentMain,
            ColorFormats = SceneTargets.MainColorFormats,
            DepthFormat = SceneTargets.DepthFormat,
            Topology = VkPrimitiveTopology.TriangleList,
            CullMode = VkCullModeFlags.None,
            DepthTest = true,
            DepthWrite = false,
            DepthCompare = VkCompareOp.GreaterOrEqual,
            Samples = samples,
            BlendStates = [blend, noWrite, noWrite, noWrite],
            VertexBindings =
            [
                new VkVertexInputBindingDescription
                {
                    binding = 0, stride = ModelVertex.Size, inputRate = VkVertexInputRate.Vertex,
                },
            ],
            VertexAttributes =
            [
                new VkVertexInputAttributeDescription
                {
                    location = 0, binding = 0, format = VkFormat.R32G32B32A32Sfloat, offset = 0,
                },
                new VkVertexInputAttributeDescription
                {
                    location = 1, binding = 0, format = VkFormat.R32G32Sfloat, offset = 16,
                },
                new VkVertexInputAttributeDescription
                {
                    location = 2, binding = 0, format = VkFormat.R32Uint, offset = 24,
                },
            ],
        }.Build(context, "clouds");
    }

    public bool Enabled { get; set; } = true;

    // Environment.Planet.CloudsIntensityMultiplier (MyRenderMessageUpdatePlanetSettings; stock default 40): stock
    // multiplies the layer colour (rgb) by it. Without it the clouds were 40x too dim and barely visible.
    public float IntensityMultiplier { get; set; } = 40f;

    // Test aid: VULKAN_DEBUG_CLOUDS=1 logs every layer's state every 5 s.
    private static readonly bool DebugClouds = Environment.GetEnvironmentVariable("VULKAN_DEBUG_CLOUDS") is "1" or "2";
    // VULKAN_DEBUG_CLOUDS=2: layers drawn solid red with 4x alpha (coverage check).
    private static readonly uint DebugMode = Environment.GetEnvironmentVariable("VULKAN_DEBUG_CLOUDS") == "2" ? 1u : 0u;
    private long lastDebugLog;

    public void Create(MyRenderMessageCreateRenderEntityClouds message)
    {
        var settings = message.Settings;
        if (string.IsNullOrEmpty(settings.Model))
            return;

        var layer = new CloudLayer
        {
            Settings = settings,
            Rotation = settings.InitialRotation,
        };
        PrepareTextures(layer);
        layers[settings.ID] = layer;
    }

    public void Remove(uint id) => layers.Remove(id);
    public void Clear() => layers.Clear();

    private void PrepareTextures(CloudLayer layer)
    {
        if (layer.TexturesPrepared)
            return;
        layer.TexturesPrepared = true;

        var source = layer.Settings.Textures is { Count: > 0 } list ? list[0] : null;
        if (string.IsNullOrEmpty(source))
            return;

        var extension = Path.GetExtension(source);
        var stem = source[..^extension.Length];
        var colorPath = ResolveExisting(stem + "_cm" + extension);
        var alphaPath = ResolveExisting(stem + "_alphamask" + extension);
        if (colorPath != null)
            layer.Color = textures.Get(colorPath, waitTillLoaded: false, TextureCache.TextureKind.ColorMetal);
        if (alphaPath != null)
            layer.Alpha = textures.Get(alphaPath, waitTillLoaded: false, TextureCache.TextureKind.Alphamask);
    }

    private static string ResolveExisting(string path)
    {
        if (File.Exists(TextureCache.ResolvePath(path)))
            return path;

        // The shipped EarthFarClouds alpha map is capitalized differently from the stock
        // shader's _alphamask suffix; the game's Windows content lookup is case-insensitive.
        var alternate = path.Replace("_alphamask", "_Alphamask");
        if (alternate != path && File.Exists(TextureCache.ResolvePath(alternate)))
            return alternate;
        return path;
    }

    public unsafe void Record(VkCommandBuffer commands, CameraState camera, ulong frameConstants)
    {
        if (!Enabled || layers.Count == 0 || frameConstants == 0)
            return;

        var api = context.Device.Api;
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);

        var now = Stopwatch.GetTimestamp();
        var frequency = (float)Stopwatch.Frequency;
        var debug = DebugClouds && Environment.TickCount64 - lastDebugLog > 5000;
        if (debug)
        {
            lastDebugLog = Environment.TickCount64;
            RenderLog.Info($"Clouds: {layers.Count} layer(s)");
        }

        foreach (var layer in layers.Values)
        {
            if (debug)
            {
                var st = layer.Settings;
                RenderLog.Info($"Cloud layer {st.ID}: model {st.Model}, texture {(st.Textures is { Count: > 0 } t ? t[0] : "-")}, " +
                               $"color {st.Color}, altitude {st.Altitude:F0}, minScaled {st.MinScaledAltitude:F0}, " +
                               $"hill {st.MaxPlanetHillRadius:F0}, fade {st.FadeOutRelativeAltitudeStart}..{st.FadeOutRelativeAltitudeEnd}, " +
                               $"distance {(st.CenterPoint - camera.Position).Length():F0}, scaling {st.ScalingEnabled}, " +
                               $"color tex {layer.Color?.Status}, alpha tex {layer.Alpha?.Status}");
            }
            var settings = layer.Settings;
            var model = models.Get(settings.Model);
            var lod = model?.Lods is { Length: > 0 } lods ? lods[0] : null;
            if (lod?.Parts is not { Length: > 0 } parts)
                continue;

            var colorEntry = layer.Color;
            var alphaEntry = layer.Alpha;
            if (colorEntry is not { Status: TextureCache.State.Ready } ||
                alphaEntry is not { Status: TextureCache.State.Ready })
            {
                // Fall back to the cloud model's own material textures while the layer
                // derivatives load (the CloudSphere model material points at Cloud_sphere_*).
                var part = parts[0];
                if (colorEntry is not { Status: TextureCache.State.Ready } &&
                    part.ColorMetal is { Status: TextureCache.State.Ready })
                    colorEntry = part.ColorMetal;
                if (alphaEntry is not { Status: TextureCache.State.Ready } &&
                    part.Alphamask is { Status: TextureCache.State.Ready })
                    alphaEntry = part.Alphamask;
                if (colorEntry is not { Status: TextureCache.State.Ready } ||
                    alphaEntry is not { Status: TextureCache.State.Ready })
                    continue;
            }

            var center = settings.CenterPoint;
            var distance = (center - camera.Position).Length();
            var minAltitude = settings.MinScaledAltitude;
            var maxHill = settings.MaxPlanetHillRadius;
            var relative = maxHill > minAltitude
                ? (distance - minAltitude) / (maxHill - minAltitude)
                : 0.0;
            var fade = 1.0;
            if (settings.FadeOutRelativeAltitudeStart > settings.FadeOutRelativeAltitudeEnd)
            {
                fade = MathHelper.Clamp(
                    1.0 - (settings.FadeOutRelativeAltitudeStart - relative) /
                    (settings.FadeOutRelativeAltitudeStart - settings.FadeOutRelativeAltitudeEnd),
                    0.0, 1.0);
            }
            else if (settings.FadeOutRelativeAltitudeStart < settings.FadeOutRelativeAltitudeEnd)
            {
                fade = MathHelper.Clamp(
                    1.0 - (relative - settings.FadeOutRelativeAltitudeStart) /
                    (settings.FadeOutRelativeAltitudeEnd - settings.FadeOutRelativeAltitudeStart),
                    0.0, 1.0);
            }

            var color = settings.Color;
            var intensity = IntensityMultiplier > 0f ? IntensityMultiplier : 40f;
            color.X *= intensity;
            color.Y *= intensity;
            color.Z *= intensity;
            color.W *= (float)fade;
            if (color.W <= 0f)
                continue;

            var altitude = settings.Altitude;
            if (settings.ScalingEnabled && distance > altitude * 0.95)
            {
                var blend = MathHelper.Clamp((distance - altitude * 0.95) / (altitude * 0.95 * 1.5),
                    0.0, 1.0);
                altitude = MathHelper.Clamp(altitude * (1.0 - blend), settings.MinScaledAltitude,
                    settings.Altitude);
            }

            if (layer.LastTimestamp != 0)
                layer.Rotation += settings.AngularVelocity * (now - layer.LastTimestamp) / frequency * 6f;
            layer.LastTimestamp = now;
            layer.Rotation %= MathF.PI * 2f;

            var axis = settings.RotationAxis;
            if (axis.LengthSquared() < 1e-12)
                axis = Vector3D.Up;
            axis = Vector3D.Normalize(axis);

            var world = Matrix.CreateScale((float)altitude) *
                        Matrix.CreateFromAxisAngle((Vector3)axis, layer.Rotation);
            world.Translation = (Vector3)(center - camera.Position);
            var worldT = Matrix.Transpose(world);

            var push = new PushConstants
            {
                Frame = frameConstants,
                World0 = new Vector4(worldT.M11, worldT.M12, worldT.M13, worldT.M14),
                World1 = new Vector4(worldT.M21, worldT.M22, worldT.M23, worldT.M24),
                World2 = new Vector4(worldT.M31, worldT.M32, worldT.M33, worldT.M34),
                World3 = new Vector4(worldT.M41, worldT.M42, worldT.M43, worldT.M44),
                Color = new Vector4(color.X, color.Y, color.Z, color.W),
                ColorTexture = colorEntry.Slot,
                AlphaTexture = alphaEntry.Slot,
                LayerScale = (float)altitude,
                DebugMode = DebugMode,
            };

            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
                0, (uint)sizeof(PushConstants), &push);
            var vertexBuffer = lod.Vertices.Handle;
            ulong vertexOffset = 0;
            api.vkCmdBindVertexBuffers(commands, 0, 1, &vertexBuffer, &vertexOffset);
            api.vkCmdBindIndexBuffer(commands, lod.Indices.Handle, 0, VkIndexType.Uint32);
            foreach (var part in parts)
                api.vkCmdDrawIndexed(commands, (uint)part.IndexCount, 1, (uint)part.IndexStart, 0, 0);
        }
    }

    public unsafe void Dispose()
    {
        var api = context.Device.Api;
        var handle = pipeline;
        context.Release(() => api.vkDestroyPipeline(handle, null));
    }
}
