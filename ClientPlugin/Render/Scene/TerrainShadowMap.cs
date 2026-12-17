using System;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;

namespace ClientPlugin.Render.Scene;

// Long-range sun shadows from voxel terrain. Stock High quality runs six cascades out to 27 km with casters up to
// 40 km towards the sun (Environment.sbc ShadowSettings: ShadowCascadeMaxDistance 3000 x 9, ZOffset 40000), so
// mountains shadow whole valleys at sunrise/sunset. Our four detail cascades end at the user's shadow distance
// (default 250 m) with a 600 m caster range; this one extra 4096² orthographic map covers 12 km around the camera
// (about 3 m texels) with the stock 40 km caster range, voxels only. It is re-rendered when the camera has moved
// far or the sun turned, and otherwise shifted by the camera movement (like the interleaved far cascades).
internal sealed unsafe class TerrainShadowMap : IDisposable
{
    public const float HalfExtent = 6000f;
    private const float CasterDistance = 40000f;   // stock ShadowCascadeZOffset
    private const float ReRenderDistance = 400f;
    // Re-render when the drawn voxel geometry changed (VoxelPass.StaticRevision), at most once per MinFramesBetweenRenders;
    // the long fallback only guards against a missed revision. Before 2026-12-17 the full 4096^2 map was re-rendered
    // every 240 frames regardless (a periodic frame spike).
    private const int MinFramesBetweenRenders = 240; // never more often than the old fixed schedule (streaming cells)
    private const int MaxFramesBetweenRenders = 1800;
    // ~0.1 degree: at the 0.6 degree threshold used before, mountain shadows 5 km away jumped by ~50 m per re-render.
    private const double SunDotThreshold = 0.9999985;
    private long renderedVoxelRevision = -1;

    private readonly GpuContext context;
    private readonly ShadowMap map;
    private Matrix renderedViewProjection;
    private Vector3D renderedCamera;
    private Vector3D renderedSun;
    private int framesSinceRender = int.MaxValue;
    private bool hasContent;

    public TerrainShadowMap(GpuContext context)
    {
        this.context = context;
        map = new ShadowMap(context, HalfExtent);
        map.Ensure();
    }

    public uint Slot => hasContent ? map.Slot : 0u;
    public float TexelWorld => 2f * HalfExtent / ShadowMap.Size;

    // Occluders closer than this along the light direction are ignored (terrain-scale shadows only; the detail
    // cascades cover nearby geometry), expressed in the map's reverse-Z depth units.
    public const float BiasMetres = 8f;
    public static float DepthBias => BiasMetres / (CasterDistance + HalfExtent - 1f);

    // Camera-relative view-projection to sample with this frame (the rendered one, shifted by camera movement).
    public Matrix ViewProjection(Vector3D cameraPosition) =>
        Matrix.CreateTranslation((Vector3)(cameraPosition - renderedCamera)) * renderedViewProjection;

    // Renders the map when needed; draw records the casters with the camera-relative light view-projection.
    public void Record(VkCommandBuffer commands, Vector3D cameraPosition, Vector3D sunDirection,
        Action<VkCommandBuffer, Matrix> draw, long voxelRevision = -1)
    {
        framesSinceRender++;
        var sun = sunDirection.LengthSquared() > 1e-12 ? Vector3D.Normalize(sunDirection) : Vector3D.Down;
        var voxelsChanged = voxelRevision != renderedVoxelRevision && framesSinceRender >= MinFramesBetweenRenders;
        var needed = !hasContent || framesSinceRender >= MaxFramesBetweenRenders || voxelsChanged ||
                     Vector3D.DistanceSquared(cameraPosition, renderedCamera) > ReRenderDistance * ReRenderDistance ||
                     Vector3D.Dot(sun, renderedSun) < SunDotThreshold;
        if (!needed)
            return;
        renderedVoxelRevision = voxelRevision;

        renderedViewProjection = BuildViewProjection(sun);
        renderedCamera = cameraPosition;
        renderedSun = sun;
        framesSinceRender = 0;
        hasContent = true;

        var api = context.Device.Api;
        var image = map.Image;
        var firstUse = map.Layout == VkImageLayout.Undefined;
        var toAttachment = new VkImageMemoryBarrier2
        {
            srcStageMask = firstUse ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.FragmentShader,
            srcAccessMask = firstUse ? VkAccessFlags2.None : VkAccessFlags2.ShaderSampledRead,
            dstStageMask = VkPipelineStageFlags2.EarlyFragmentTests,
            dstAccessMask = VkAccessFlags2.DepthStencilAttachmentWrite,
            oldLayout = map.Layout,
            newLayout = VkImageLayout.DepthAttachmentOptimal,
            image = image.Handle,
            subresourceRange = image.FullRange,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &toAttachment };
        api.vkCmdPipelineBarrier2(commands, &dependency);

        var depthAttachment = new VkRenderingAttachmentInfo
        {
            imageView = image.View,
            imageLayout = VkImageLayout.DepthAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Clear,
            storeOp = VkAttachmentStoreOp.Store,
            clearValue = new VkClearValue { depthStencil = new VkClearDepthStencilValue(0f, 0) },
        };
        var renderingInfo = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, ShadowMap.Size, ShadowMap.Size),
            layerCount = 1,
            pDepthAttachment = &depthAttachment,
        };
        api.vkCmdBeginRendering(commands, &renderingInfo);
        draw(commands, renderedViewProjection);
        api.vkCmdEndRendering(commands);

        var toSampled = new VkImageMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.LateFragmentTests,
            srcAccessMask = VkAccessFlags2.DepthStencilAttachmentWrite,
            dstStageMask = VkPipelineStageFlags2.FragmentShader,
            dstAccessMask = VkAccessFlags2.ShaderSampledRead,
            oldLayout = VkImageLayout.DepthAttachmentOptimal,
            newLayout = VkImageLayout.ShaderReadOnlyOptimal,
            image = image.Handle,
            subresourceRange = image.FullRange,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
        };
        dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &toSampled };
        api.vkCmdPipelineBarrier2(commands, &dependency);
        map.Layout = VkImageLayout.ShaderReadOnlyOptimal;
    }

    // Camera-relative orthographic light view-projection centred on the camera, reverse Z (near 1, far 0), with the
    // near plane CasterDistance towards the sun.
    private static Matrix BuildViewProjection(Vector3D sunDirection)
    {
        var toSun = -(Vector3)sunDirection;
        var up = Math.Abs(toSun.Y) > 0.99f ? Vector3.Forward : Vector3.Up;
        var view = Matrix.CreateLookAt(toSun * CasterDistance, Vector3.Zero, up);
        var projection = Matrix.CreateOrthographicOffCenter(-HalfExtent, HalfExtent, -HalfExtent, HalfExtent, 1f,
            CasterDistance + HalfExtent);
        projection.M33 = -projection.M33;
        projection.M43 = 1f - projection.M43;
        return view * projection;
    }

    public void Dispose() => map.Dispose();
}
