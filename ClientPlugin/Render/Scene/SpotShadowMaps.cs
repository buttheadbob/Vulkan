using System;
using System.Collections.Generic;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;
using VRageRender.Messages;

namespace ClientPlugin.Render.Scene;

// Shadowed spot lights (stock MyShadows.PrepareSpotlights): the nearest spot lights with CastShadows (reflectors,
// spotlights, vehicle lights) get a depth map rendered from the light every frame - stock High: up to 4 maps of
// 1024^2, far plane = light range (ReflectorShadowDistanceHigh 1.0), near 0.5 m. Grids/models come from the probe
// bucket cull with the main view's LODs (trees excluded, as for the probe), terrain from the voxel shadow path.
// The map is a camera-relative reverse-Z perspective whose axes match the reflector-mask projection in
// Common/Lighting.slang (CreateLookAt(position, position + forward, up), square FOV = 2 acos(apertureCos)), so the
// shader rebuilds it from the light record; the light's direction.w carries the map's bindless slot + 1.
// Config.SpotShadows sets the count (0 = off).
internal sealed unsafe class SpotShadowMaps : IDisposable
{
    public const uint Size = 1024;
    public const float Near = 0.5f;
    public const int MaxMaps = 8;

    public struct Spot
    {
        public Vector3 Position;  // camera-relative
        public Vector3 Forward;
        public Vector3 Up;
        public float ApertureCos;
        public float Range;
        public int Map;
    }

    private readonly GpuContext context;
    private readonly GpuImage[] images = new GpuImage[MaxMaps];
    private readonly uint[] slots = new uint[MaxMaps];
    private readonly VkImageLayout[] layouts = new VkImageLayout[MaxMaps];
    public readonly List<Spot> Active = new();
    private int limit;

    // Test camera (VULKAN_DEBUG_SPOT_CAMERA): absolute position, forward and range of the first shadowed spot of the
    // last frame.
    public bool HasFirst { get; private set; }
    public Vector3D FirstPosition { get; private set; }
    public Vector3 FirstForward { get; private set; }
    public Vector3 FirstUp { get; private set; }
    public float FirstRange { get; private set; }
    public uint FirstSlot => slots[0];
    private Vector3D cameraPosition;

    public SpotShadowMaps(GpuContext context)
    {
        this.context = context;
    }

    // Called before SceneLights.Build each frame.
    public void Begin(int count, Vector3D camera)
    {
        cameraPosition = camera;
        Active.Clear();
        limit = Math.Clamp(count, 0, MaxMaps);
    }

    // SceneLights.Build, nearest lights first: returns the light's direction.w (map slot + 1), 0 = no map left.
    public float Assign(Vector3 position, Vector3 forward, Vector3 up, float apertureCos, float range)
    {
        if (Active.Count >= limit || range <= Near + 0.5f || apertureCos <= 0.05f)
            return 0f;
        var map = Active.Count;
        if (images[map] == null)
        {
            images[map] = GpuImage.Create2D(context, Size, Size, 1, 1, SceneTargets.DepthFormat,
                VkImageUsageFlags.DepthStencilAttachment | VkImageUsageFlags.Sampled);
            slots[map] = context.Bindless.AllocateTextureSlot();
            context.Bindless.WriteTexture(slots[map], images[map].View);
            layouts[map] = VkImageLayout.Undefined;
        }
        if (map == 0)
        {
            HasFirst = true;
            FirstPosition = cameraPosition + position;
            FirstForward = forward;
            FirstUp = up;
            FirstRange = range;
        }
        Active.Add(new Spot
        {
            Position = position,
            Forward = forward,
            Up = up,
            ApertureCos = apertureCos,
            Range = range,
            Map = map,
        });
        return slots[map] + 1f;
    }

    // Camera-relative view-projection of a spot (reverse-Z; no Vulkan Y flip: only sampled through the same mapping).
    public static Matrix ViewProjection(in Spot spot)
    {
        var forward = spot.Forward.LengthSquared() > 1e-8f ? Vector3.Normalize(spot.Forward) : Vector3.Forward;
        var up = spot.Up;
        if (Math.Abs(Vector3.Dot(Vector3.Normalize(up), forward)) > 0.999f || up.LengthSquared() < 1e-8f)
            up = Vector3.CalculatePerpendicularVector(forward);
        var view = Matrix.CreateLookAt(spot.Position, spot.Position + forward, up);
        var fov = 2f * MathF.Acos(Math.Clamp(spot.ApertureCos, 0.05f, 0.9999f));
        var projection = Matrix.CreatePerspectiveFieldOfView(fov, 1f, Near, spot.Range);
        // Reverse-Z: z' = w - z.
        projection.M13 = projection.M14 - projection.M13;
        projection.M23 = projection.M24 - projection.M23;
        projection.M33 = projection.M34 - projection.M33;
        projection.M43 = projection.M44 - projection.M43;
        return view * projection;
    }

    // After the main GPU cull (probe buckets free): one cull + depth pass per active spot.
    public void Render(VkCommandBuffer commands, int frameSlot, ModelPass modelPass, VoxelPass voxelPass,
        CameraState camera, VRageRender.MyNewLoddingSettings lodding, FrameConstants frameConstants)
    {
        var api = context.Device.Api;
        foreach (var spot in Active)
        {
            var viewProjection = ViewProjection(spot);
            var view = CameraState.CreateOrthographic(Matrix.Identity, viewProjection, camera.Position);
            var models = modelPass != null && modelPass.DispatchDepthView(commands, frameSlot, view, lodding, 0u);

            Transition(commands, spot.Map, VkImageLayout.DepthAttachmentOptimal);
            var depth = new VkRenderingAttachmentInfo
            {
                imageView = images[spot.Map].View,
                imageLayout = VkImageLayout.DepthAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue { depthStencil = new VkClearDepthStencilValue(0f, 0) },
            };
            var info = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, Size, Size),
                layerCount = 1,
                pDepthAttachment = &depth,
            };
            api.vkCmdBeginRendering(commands, &info);
            if (models)
                modelPass.DrawSkyOcclusion(commands, viewProjection, Size);
            if (voxelPass != null)
            {
                var allocation = context.Transient.Allocate<FrameConstants>();
                allocation.As<FrameConstants>() = CameraState.WithViewProjection(frameConstants, viewProjection);
                voxelPass.RecordShadowCascade(commands, viewProjection, camera.Position, allocation.Address, Size);
            }
            api.vkCmdEndRendering(commands);
            Transition(commands, spot.Map, VkImageLayout.ShaderReadOnlyOptimal);
        }
    }

    private void Transition(VkCommandBuffer commands, int map, VkImageLayout layout)
    {
        var toAttachment = layout == VkImageLayout.DepthAttachmentOptimal;
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = toAttachment ? VkPipelineStageFlags2.FragmentShader : VkPipelineStageFlags2.LateFragmentTests,
            srcAccessMask = toAttachment ? VkAccessFlags2.None : VkAccessFlags2.DepthStencilAttachmentWrite,
            dstStageMask = toAttachment
                ? VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests
                : VkPipelineStageFlags2.FragmentShader,
            dstAccessMask = toAttachment
                ? VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite
                : VkAccessFlags2.ShaderSampledRead,
            oldLayout = toAttachment ? VkImageLayout.Undefined : layouts[map], // cleared on load
            newLayout = layout,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
            image = images[map].Handle,
            subresourceRange = images[map].FullRange,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
        layouts[map] = layout;
    }

    public void Dispose()
    {
        for (var i = 0; i < MaxMaps; i++)
        {
            images[i]?.Dispose();
            if (slots[i] != 0)
                context.Bindless.FreeTextureSlot(slots[i]);
        }
    }
}
