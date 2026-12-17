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

    // Map cache (2026-12-17): a spot map is depth from the light, independent of the camera position, so it stays
    // valid while the light's world pose, the static scene (ModelPass.StaticSceneVersion, VoxelPass.StaticRevision) and
    // the actors in its range do not change. Re-rendered when one does, and every RefreshFrames (LOD changes; at most
    // one age refresh per frame). Was 4 maps every frame: 0.31 ms at the user's view. VULKAN_SPOT_CACHE=0 disables.
    private static readonly bool CacheEnabled = Environment.GetEnvironmentVariable("VULKAN_SPOT_CACHE") != "0";
    private const int RefreshFrames = 30;
    private readonly bool[] cacheValid = new bool[MaxMaps];
    private readonly Vector3D[] cachePosition = new Vector3D[MaxMaps];
    private readonly Vector3[] cacheForward = new Vector3[MaxMaps];
    private readonly Vector3[] cacheUp = new Vector3[MaxMaps];
    private readonly float[] cacheAperture = new float[MaxMaps];
    private readonly float[] cacheRange = new float[MaxMaps];
    private readonly long[] cacheModelVersion = new long[MaxMaps];
    private readonly long[] cacheVoxelVersion = new long[MaxMaps];
    private readonly long[] cacheModelFrame = new long[MaxMaps];
    private readonly long[] cacheRenderedAt = new long[MaxMaps];
    private long renderCounter;
    public int RenderedThisFrame { get; private set; }
    // VULKAN_SHADOW_STATS: re-render reasons since the last log (pose, scene version, moved actor, age, new).
    public int StatPose, StatScene, StatMoved, StatAge, StatNew, StatSkipped, StatFrames;
    public long StatModelTicks, StatVoxelTicks; // CPU time of the model cull dispatch / terrain recording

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
        renderCounter++;
        RenderedThisFrame = 0;
        var ageRefreshUsed = false;
        var modelVersion = modelPass?.StaticSceneVersion ?? 0;
        var voxelVersion = voxelPass?.StaticRevision ?? 0;
        StatFrames++;
        foreach (var spot in Active)
        {
            var map = spot.Map;
            var absolute = cameraPosition + spot.Position;
            if (!CacheEnabled || !cacheValid[map])
                StatNew++;
            else if (Vector3D.DistanceSquared(absolute, cachePosition[map]) >= 1e-6 ||
                     Vector3.Dot(spot.Forward, cacheForward[map]) <= 0.999999f || Vector3.Dot(spot.Up, cacheUp[map]) <= 0.99999f ||
                     spot.ApertureCos != cacheAperture[map] || spot.Range != cacheRange[map])
                StatPose++;
            else if (modelVersion != cacheModelVersion[map] || voxelVersion != cacheVoxelVersion[map])
                StatScene++;
            else if (modelPass?.DynamicChangedInCone(absolute, Vector3.Normalize(spot.Forward), spot.ApertureCos, spot.Range,
                         cacheModelFrame[map]) ?? false)
                StatMoved++;
            else
            {
                var stale = renderCounter - cacheRenderedAt[map] >= RefreshFrames;
                if (!stale || ageRefreshUsed)
                {
                    StatSkipped++;
                    continue;
                }
                ageRefreshUsed = true;
                StatAge++;
            }
            cacheValid[map] = true;
            cachePosition[map] = absolute;
            cacheForward[map] = spot.Forward;
            cacheUp[map] = spot.Up;
            cacheAperture[map] = spot.ApertureCos;
            cacheRange[map] = spot.Range;
            cacheModelVersion[map] = modelVersion;
            cacheVoxelVersion[map] = voxelVersion;
            cacheModelFrame[map] = modelPass?.FrameIndex ?? 0;
            cacheRenderedAt[map] = renderCounter;
            RenderedThisFrame++;

            var viewProjection = ViewProjection(spot);
            var view = CameraState.CreateOrthographic(Matrix.Identity, viewProjection, camera.Position);
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var models = modelPass != null && modelPass.DispatchDepthView(commands, frameSlot, view, lodding, 0u);
            StatModelTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;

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
                var t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                var allocation = context.Transient.Allocate<FrameConstants>();
                allocation.As<FrameConstants>() = CameraState.WithViewProjection(frameConstants, viewProjection);
                voxelPass.RecordShadowCascade(commands, viewProjection, camera.Position, allocation.Address, Size);
                StatVoxelTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t1;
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
