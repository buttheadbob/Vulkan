using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Sandbox.Game.GameSystems;
using VRageMath;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Shader weather for unmodified stock rain/snow/hail (see WeatherSnapshot): drops are generated in the
// vertex shader (Shaders/Scene/WeatherRender.slang) from a hash and the time, so there is no simulation
// or particle pool. Three camera-centred layers (16/64/256 m boxes) are drawn with one indexed draw using
// the particle quad index buffer, inside the particle pass's rendering scope.
internal sealed unsafe class ProceduralWeather : IDisposable
{
    private static readonly bool NoShaderWeather = Environment.GetEnvironmentVariable("VULKAN_NO_SHADER_WEATHER") == "1";
    public const int MaxDrops = 400000; // must not exceed the particle quad index buffer
    private const double CameraPeriod = 4096.0; // multiple of every layer box

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Layer
    {
        public float BoxSize;
        public float Alpha;
        public float InnerSize;
        public uint FirstDrop;
        public uint DropCount;
        public Vector3 Padding;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct State
    {
        public Vector4 ViewProj0;
        public Vector4 ViewProj1;
        public Vector4 ViewProj2;
        public Vector4 ViewProj3;
        public Vector4 Down;
        public Vector4 Right;
        public Vector4 Forward;
        public Vector4 CameraLocal;
        public Vector4 Velocity;
        public float Time;
        public uint Kind;
        public float PixelScale;
        public float MinPixels;
        public float DropRadius;
        public uint DepthTexture;
        public Vector2 Resolution;
        public float NearPlane;
        public uint OcclusionTexture;
        public float OcclusionBias;
        public float Brightness;
        public Vector4 Occlusion0;
        public Vector4 Occlusion1;
        public Vector4 Occlusion2;
        public Vector4 Occlusion3;
        public ulong FrameConstants;
        public Layer Layer0;
        public Layer Layer1;
        public Layer Layer2;
        public float VeilDensity;
        public float VeilStart;
        public float VeilEnd;
        public float VeilPadding;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Push
    {
        public ulong State;
    }

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    private readonly VkPipeline veilPipeline;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private ulong stateAddress;
    private uint dropCount;

    public ProceduralWeather(GpuContext context)
    {
        this.context = context;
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
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.WeatherRender.Code.ToArray(),
            VertexEntry = ShaderBytecode.WeatherRender.VertexMain,
            FragmentEntry = ShaderBytecode.WeatherRender.FragmentMain,
            ColorFormats = [SceneTargets.ColorFormat],
            DepthFormat = VkFormat.Undefined,
            Topology = VkPrimitiveTopology.TriangleList,
            CullMode = VkCullModeFlags.None,
            DepthTest = false,
            DepthWrite = false,
            Samples = VkSampleCountFlags.Count1,
            BlendStates = [blend],
        }.Build(context, "weather-shader");
        veilPipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.WeatherRender.Code.ToArray(),
            VertexEntry = ShaderBytecode.WeatherRender.VeilVertex,
            FragmentEntry = ShaderBytecode.WeatherRender.VeilFragment,
            ColorFormats = [SceneTargets.ColorFormat],
            DepthFormat = VkFormat.Undefined,
            Topology = VkPrimitiveTopology.TriangleList,
            CullMode = VkCullModeFlags.None,
            DepthTest = false,
            DepthWrite = false,
            Samples = VkSampleCountFlags.Count1,
            BlendStates = [blend],
        }.Build(context, "weather-veil");
    }

    // The stock effect name the shader weather replaces this frame (its stock emitters are skipped).
    public string ReplacedEffect { get; private set; }

    // Builds this frame's state. Returns false when no shader weather is active.
    public bool Prepare(CameraState camera, SceneTargets targets, ulong frameConstants, SkyOcclusionMap occlusion)
    {
        stateAddress = 0;
        ReplacedEffect = null;
        var weather = WeatherSnapshot.Current;
        if (weather.Kind == ProceduralWeatherKind.None || weather.Intensity <= 0.01f || frameConstants == 0 ||
            NoShaderWeather)
            return false;

        var gravity = (Vector3D)MyGravityProviderSystem.CalculateNaturalGravityInPoint(camera.Position);
        if (gravity.LengthSquared() < 1e-8)
            return false;
        ReplacedEffect = weather.EffectName;

        var down = Vector3D.Normalize(gravity);
        var up = -down;
        var right = Vector3D.Normalize(Vector3D.CalculatePerpendicularVector(up));
        var forward = Vector3D.Cross(up, right);
        var cameraLocal = new Vector3(
            (float)Wrap(Vector3D.Dot(camera.Position, right)),
            (float)Wrap(Vector3D.Dot(camera.Position, forward)),
            (float)Wrap(Vector3D.Dot(camera.Position, up)));

        // Fall speed, wind drift and streak exposure per kind; drop counts per layer (near/mid/far).
        var intensity = weather.Intensity * Math.Clamp(Config.Current.WeatherDensity, 0.25f, 3f);
        var wind = 1.5f * weather.WindModifier * (weather.Heavy ? 2f : 1f);
        float fall, radius, exposure, brightness, veil;
        int near, mid, far;
        switch (weather.Kind)
        {
            case ProceduralWeatherKind.Hail:
                fall = 14f; radius = 0.004f; exposure = 0.012f; brightness = 1.4f; veil = 1f / 2500f;
                near = 9000; mid = 30000; far = 40000;
                break;
            case ProceduralWeatherKind.Snow:
                fall = weather.Heavy ? 2.2f : 1.1f; radius = 0.006f; exposure = 0.004f; brightness = 1.6f;
                veil = 0f; // the distant snow veil looked wrong (user); snow is flakes only
                wind *= weather.Heavy ? 3f : 1f;
                near = weather.Heavy ? 16000 : 9000; mid = weather.Heavy ? 70000 : 40000; far = weather.Heavy ? 140000 : 80000;
                break;
            default:
                fall = weather.Heavy ? 9.5f : 8f; radius = 0.0012f; exposure = 0.05f; brightness = 1.3f;
                veil = weather.Heavy ? 1f / 700f : 1f / 2200f;
                near = weather.Heavy ? 40000 : 12000; mid = weather.Heavy ? 120000 : 40000; far = weather.Heavy ? 220000 : 70000;
                break;
        }
        near = (int)(near * intensity);
        mid = (int)(mid * intensity);
        far = (int)(far * intensity);
        var total = near + mid + far;
        if (total > MaxDrops)
        {
            // Keep the layer proportions when the density slider asks for more than the quad buffer holds.
            var scale = (float)MaxDrops / total;
            near = (int)(near * scale);
            mid = (int)(mid * scale);
            far = (int)(far * scale);
        }
        dropCount = (uint)(near + mid + far);

        var state = new State
        {
            ViewProj0 = Row(camera, 0),
            ViewProj1 = Row(camera, 1),
            ViewProj2 = Row(camera, 2),
            ViewProj3 = Row(camera, 3),
            Down = new Vector4((Vector3)down, 0f),
            Right = new Vector4((Vector3)right, 0f),
            Forward = new Vector4((Vector3)forward, 0f),
            CameraLocal = new Vector4(cameraLocal, 0f),
            Velocity = new Vector4(0f, wind, -fall, exposure),
            Time = (float)(clock.Elapsed.TotalSeconds % 3600.0),
            Kind = (uint)weather.Kind,
            PixelScale = camera.FovV > 0f ? 0.5f * targets.Extent.height / MathF.Tan(camera.FovV * 0.5f) : 0f,
            MinPixels = 0.6f,
            DropRadius = radius,
            DepthTexture = targets.DepthSlot,
            Resolution = new Vector2(targets.Extent.width, targets.Extent.height),
            NearPlane = camera.Near > 0f ? camera.Near : 0f,
            Brightness = brightness * weather.AlphaMultiplier,
            FrameConstants = frameConstants,
            Layer0 = new Layer { BoxSize = 16f, Alpha = 0.55f, FirstDrop = 0, DropCount = (uint)near },
            Layer1 = new Layer { BoxSize = 64f, Alpha = 0.5f, InnerSize = 16f, FirstDrop = (uint)near, DropCount = (uint)mid },
            Layer2 = new Layer { BoxSize = 256f, Alpha = 0.5f, InnerSize = 64f, FirstDrop = (uint)(near + mid), DropCount = (uint)far },
            VeilDensity = veil * intensity,
            VeilStart = 24f,
            VeilEnd = 600f,
        };
        if (occlusion is { Valid: true })
        {
            var vp = Matrix.Transpose(occlusion.ViewProjection);
            state.Occlusion0 = new Vector4(vp.M11, vp.M12, vp.M13, vp.M14);
            state.Occlusion1 = new Vector4(vp.M21, vp.M22, vp.M23, vp.M24);
            state.Occlusion2 = new Vector4(vp.M31, vp.M32, vp.M33, vp.M34);
            state.Occlusion3 = new Vector4(vp.M41, vp.M42, vp.M43, vp.M44);
            state.OcclusionTexture = occlusion.Slot;
            state.OcclusionBias = 1f / (2f * SkyOcclusionMap.Height);
        }

        var allocation = context.Transient.Allocate<State>();
        allocation.As<State>() = state;
        stateAddress = allocation.Address;
        return dropCount > 0;
    }

    // Inside the particle pass's rendering scope, with the particle quad index buffer bound.
    public void Record(VkCommandBuffer commands)
    {
        if (stateAddress == 0 || dropCount == 0)
            return;
        var api = context.Device.Api;
        var push = new Push { State = stateAddress };
        // Distant veil first (full-screen), then the drops over it.
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, veilPipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(Push), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
        api.vkCmdDrawIndexed(commands, dropCount * 6, 1, 0, 0, 0);
        stateAddress = 0;
    }

    private static double Wrap(double value)
    {
        var wrapped = value % CameraPeriod;
        return wrapped < 0 ? wrapped + CameraPeriod : wrapped;
    }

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

    public void Dispose()
    {
        var handle = pipeline;
        var veil = veilPipeline;
        context.Release(() => context.Device.Api.vkDestroyPipeline(handle, null));
        context.Release(() => context.Device.Api.vkDestroyPipeline(veil, null));
    }
}
