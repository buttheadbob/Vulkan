using System;
using System.Runtime.InteropServices;
using VRageMath;
using VRageRender;
using VRageRender.Messages;

namespace ClientPlugin.Render.Scene;

// Per-frame constants read by scene shaders through a buffer device address.
// Matrices use the game's row-vector convention, one explicit float4 row each.
[StructLayout(LayoutKind.Sequential)]
internal struct FrameConstants
{
    public Vector4 ViewProjection0;
    public Vector4 ViewProjection1;
    public Vector4 ViewProjection2;
    public Vector4 ViewProjection3;

    // xyz: direction from the sun (SunLightDirection), w: sun diffuse factor
    public Vector4 SunDirection;

    // rgb: linear sun color (SunColorRaw), w: sun specular factor
    public Vector4 SunColor;

    // rgb: linear fallback ambient, w: factor (used until the IBL cubemap is ready)
    public Vector4 AmbientColor;

    // MyEnvironmentData.TextureMultipliers.ColorizeHSV: stock's paint-mask conversion (default 0, 0.8, -0.1)
    public Vector4 ColorizeHsv;

    // Inverse of the Y-flipped view-projection, transposed rows (skybox view rays)
    public Vector4 InvViewProjection0;
    public Vector4 InvViewProjection1;
    public Vector4 InvViewProjection2;
    public Vector4 InvViewProjection3;

    // SkyboxOrientation, transposed rows
    public Vector4 BackgroundOrientation0;
    public Vector4 BackgroundOrientation1;
    public Vector4 BackgroundOrientation2;
    public Vector4 BackgroundOrientation3;

    // x: EnvSkyboxBrightness, y: IBL mip count, z: AmbientDiffuseFactor, w: AmbientSpecularFactor
    public Vector4 SkyboxParams;

    public uint SkyboxCube;
    public uint IblCube;
    public uint BrdfLut;
    public uint IblProbe; // 1: IblCube is a world-space scene probe, 0: oriented skybox IBL
    public uint IblCubePrev; // previous probe cube while a completed capture is cross-fading
    public float IblBlend;   // 0: previous cube, 1: current cube
    public uint IblPad;

    // Dynamic lights (0 when none): array of GpuLight, count capped at SceneLights.MaxLights
    public ulong Lights;
    public uint LightCount;
    public float PrevJitterX; // previous frame's projection jitter (NDC), see Environment.slang previousFrameUv

    // MyPostprocessSettings.Data.BloomEmissiveness: the game makes indicator materials much
    // brighter than 1 (the test world uses 120)
    public float EmissiveScale;
    public float PrevJitterY;

    // Stock back directional lights (fill from the environment/planet).
    public Vector4 BackLight1Direction; // xyz: direction FROM light, w: gloss factor
    public Vector4 BackLight1Color;     // rgb: linear, w: diffuse factor
    public Vector4 BackLight2Direction;
    public Vector4 BackLight2Color;

    // x: AmbientGlobalMinimum, y: AmbientGlobalDensity, z: AmbientGlobalMultiplier
    public Vector4 AmbientGlobal;

    // MyEnvironmentLightData.SunDiscColor (rgb), w: stock multiplier
    public Vector4 SunDiscColor;
    // x: SunDiscInnerDot, y: SunDiscOuterDot, z: SunBillboardEnabled
    public Vector4 SunDiscDots;

    // Sun shadow cascades: light view-projection rows, bindless slots, size in texels, enabled flag,
    // and (x: strength, y: depth bias, z: PCF texel scale, w: filter width).
    public Vector4 ShadowMatrix0;
    public Vector4 ShadowMatrix1;
    public Vector4 ShadowMatrix2;
    public Vector4 ShadowMatrix3;
    public uint ShadowMap;      // cascade 0 bindless slot
    public uint ShadowSize;
    public uint ShadowEnabled;
    public uint RtShadowQuality; // 0 off, 1 low (beyond the cascades), 2 medium, 3 high (soft)
    public Vector4 ShadowParams; // x: strength, y: depth bias, z: PCF texel scale, w: softness

    // Cascades 1-3, plus the split/extent table. Cascade 0 uses the fields above.
    public Vector4 ShadowMatrix1_0;
    public Vector4 ShadowMatrix1_1;
    public Vector4 ShadowMatrix1_2;
    public Vector4 ShadowMatrix1_3;
    public Vector4 ShadowMatrix2_0;
    public Vector4 ShadowMatrix2_1;
    public Vector4 ShadowMatrix2_2;
    public Vector4 ShadowMatrix2_3;
    public Vector4 ShadowMatrix3_0;
    public Vector4 ShadowMatrix3_1;
    public Vector4 ShadowMatrix3_2;
    public Vector4 ShadowMatrix3_3;
    public Vector4 ShadowSplits;         // x,y,z,w: far view distance of each cascade
    public Vector4 ShadowCascadeParams;  // x,y,z,w: light-space extent of each cascade
    public uint ShadowMap1;
    public uint ShadowMap2;
    public uint ShadowMap3;
    public uint RtShadowMask; // previous frame's ray-traced sun mask slot (Scene/RtShadowMask.slang), 0 = none

    // Bindless slots used by screen-space reflections.
    public uint SceneColor;
    public uint SceneDepth;
    public uint SceneGBuffer;
    public uint ScenePad;

    // x: close/far quality blend start (m), y: blend end (m), z: far mip bias,
    // w: minimum probe mip (0 = sharpest, 2+ = soft blobs)
    public Vector4 ReflectionParams;

    // xyz: main camera/character up (local gravity) used to level environment instances.
    public Vector4 CameraUp;

    // rgb: linear weather fog color.
    public Vector4 FogColor;

    // x: density, y: multiplier, z: skybox intensity, w: atmosphere intensity.
    public Vector4 FogParams;

    // Rain wetness: xyz planet up, w amount. Sky-occlusion map rows/slot for sheltered (dry) surfaces.
    public Vector4 Wetness;
    public Vector4 SkyOcclusion0;
    public Vector4 SkyOcclusion1;
    public Vector4 SkyOcclusion2;
    public Vector4 SkyOcclusion3;
    public uint SkyOcclusionTexture;
    public float SkyOcclusionBias;
    public Vector2 SkyOcclusionPad;

    // rgb: linear SunSpecularColorRaw (stock directionalLightSpecularColor).
    public Vector4 SunSpecularColor;

    // Long-range voxel terrain shadow map (TerrainShadowMap): camera-relative light view-projection rows
    // (transposed), bindless slot (0 = none), world size of a texel and the depth bias in depth units.
    public Vector4 TerrainShadow0;
    public Vector4 TerrainShadow1;
    public Vector4 TerrainShadow2;
    public Vector4 TerrainShadow3;
    public uint TerrainShadowMap;
    public float TerrainShadowTexel;
    public float TerrainShadowBias;
    public float TerrainShadowPad;

    // TAA: xy = this frame's projection jitter in NDC (already applied to ViewProjection), zw unused.
    public Vector4 Jitter;
    // Previous frame's unjittered view-projection, relative to the previous camera (transposed rows), and the
    // camera movement since then (xyz = current - previous camera position).
    public Vector4 PrevViewProjection0;
    public Vector4 PrevViewProjection1;
    public Vector4 PrevViewProjection2;
    public Vector4 PrevViewProjection3;
    public Vector4 CameraDelta;
    // Absolute camera position modulo 4096 m (xyz): stable world-space patterns (lattices dividing 4096 m tile
    // seamlessly) without double precision on the GPU.
    public Vector4 CameraWrapped;
    // x: SkyboxBrightness (stock background multiplier, 1 by default; EnvSkyboxBrightness in SkyboxParams is the
    // environment-lighting one), yzw unused.
    public Vector4 BackgroundParams;
    // Clustered lights (see Environment.slang): grid size, depth slicing, camera forward, cluster mask buffer.
    public Vector4 ClusterGrid;
    public Vector4 ClusterDepth;
    public Vector4 CameraForward;
    public ulong LightClusters;
    public ulong Tlas; // Phase 6: this frame's TLAS device address (camera-relative instances), 0 = none
    // Nearest planet: camera-relative centre (xyz) and radius (w; 0 = none). The planet occludes the sun where it is
    // below the local horizon (Common/Lighting.slang planetSunOcclusion).
    public Vector4 PlanetCenter;
    // Ray-traced light shadow bits (see Common/Environment.slang): RtLight0/1 = 64-bit read mask (lights whose previous-frame
    // bit is valid), RtLightTrace0/1 = 64-bit mask of the lights the mask pass traces this frame; RtLight2/3 and
    // RtLightTrace2/3 are unused padding.
    public uint RtLight0, RtLight1, RtLight2, RtLight3;
    public uint RtLightTrace0, RtLightTrace1, RtLightTrace2, RtLightTrace3;
    public ulong RtGeometry; // AccelerationStructures.GeometryInfoAddress (RT alpha test)
    public uint RtLightMask;
    public uint RtReflections; // this frame's ray-traced reflection texture slot (Scene/RtReflections.slang), 0 = none
    public ulong RtInstanceColors; // AccelerationStructures.InstanceColorsAddress (paint of each TLAS instance)
    public ulong RtVoxelMaterials; // VoxelPass material buffer (terrain colours for RT reflection hits)
    public uint RtGi;              // previous frame's ray-traced GI texture slot (Scene/RtGi.slang), 0 = none
    public float RtGiStrength;     // user strength multiplier
    public uint RtGiPad0;
    public uint RtGiPad1;
}

// Camera from MyRenderMessageSetCameraViewMatrix, plus the stock projection and camera-relative setup.
// Rendering is camera-relative: the view matrix keeps only rotation and world matrices move by -CameraPosition,
// so float precision stays near the camera even far from the origin.
internal sealed class CameraState
{
    public bool HasValue { get; private set; }
    public MatrixD ViewD { get; private set; }
    public Matrix ViewAt0 { get; private set; }
    public Matrix ViewProjectionAt0 { get; private set; }

    // Stock (unflipped) projection for frustum extraction, camera-relative
    public Matrix CullingViewProjection { get; private set; }

    // World-space view * finite projection, matching stock MyEnvironmentMatrices.ViewFrustumClippedD.
    // Used by the voxel clipmap, which expects a world-space frustum.
    public MatrixD WorldFrustumMatrix { get; private set; }

    public Vector3D Position { get; private set; }
    public float Near { get; private set; }
    public float Far { get; private set; }
    public float FovH { get; private set; }
    public float FovV { get; private set; }

    // MyCommon.MoveToNextFrame: scales LOD switching distances by FOV and resolution
    public float LodCoefficient { get; private set; } = 1f;

    // TAA projection jitter for the next BuildFrameConstants (NDC units; zero = off).
    public Vector2 Jitter { get; set; }

    // VULKAN_SKY_VARIANT=1..8: skybox orientation variants (test; Scene/Skybox.slang). 0 = stock-equivalent lookup.
    private static readonly float DebugSkyVariant =
        float.TryParse(Environment.GetEnvironmentVariable("VULKAN_SKY_VARIANT"), out var skyVariant) ? skyVariant : 0f;
    private static readonly bool DebugNoFog = Environment.GetEnvironmentVariable("VULKAN_NO_FOG") == "1";

    // Camera-relative view-projection including the TAA jitter: for passes that build their own matrices and
    // depth-test against the jittered scene.
    public Matrix JitteredViewProjectionAt0
    {
        get
        {
            if (Jitter == Vector2.Zero)
                return ViewProjectionAt0;
            var jitter = Matrix.Identity;
            jitter.M41 = Jitter.X;
            jitter.M42 = Jitter.Y;
            return ViewProjectionAt0 * jitter;
        }
    }

    public void Set(MyRenderMessageSetCameraViewMatrix message, Vector2I resolution)
    {
        var aspect = resolution.Y != 0 ? resolution.X / (float)resolution.Y : 1f;

        // MyRender11.SetupCameraMatricesInternal: rotation-only view for world-space rendering
        var view = (Matrix)message.ViewMatrix;
        view.M14 = view.M24 = view.M34 = 0;
        view.M41 = view.M42 = view.M43 = 0;
        view.M44 = 1;

        var projection = message.FOV > 0f
            ? CreatePerspectiveFovRhInfiniteComplementary(message.FOV, aspect, message.NearPlane)
            : message.ProjectionMatrix;
        projection.M31 = message.ProjectionOffsetX;
        projection.M32 = message.ProjectionOffsetY;

        // Frustum culling uses the stock D3D-space matrix (the Y flip below does not change the volume,
        // but keeping the stock matrix avoids mirrored plane winding)
        CullingViewProjection = view * projection;
        var stockProjection = projection;

        // Vulkan clip space has +Y down; the stock matrices are D3D (Y up)
        projection.M22 = -projection.M22;
        projection.M32 = -projection.M32;

        ViewD = message.ViewMatrix;
        ViewAt0 = view;
        ViewProjectionAt0 = view * projection;
        var finiteProjection = message.ProjectionMatrix.M11 != 0f
            ? (MatrixD)message.ProjectionMatrix
            : (MatrixD)stockProjection;
        WorldFrustumMatrix = message.ViewMatrix * finiteProjection;
        Position = message.CameraPosition;
        Near = message.NearPlane;
        Far = message.FarPlane;
        // MyCamera builds its projection with CreatePerspectiveFieldOfView, so message.FOV is the vertical FOV.
        FovV = message.FOV;
        FovH = (float)(2.0 * Math.Atan(Math.Tan(message.FOV / 2.0) * aspect));
        LodCoefficient = message.FOV > 0f && resolution.Y > 0
            ? (float)(Math.Tan(message.FOV / 2.0) / Math.Tan(35.0 * Math.PI / 180.0) * (1080.0 / resolution.Y))
            : 1f;
        HasValue = true;
    }

    // Camera-relative orthographic camera (sky-occlusion map). No D3D->Vulkan flip: the map is only
    // sampled through the same matrix, never displayed. The culling frustum is the same matrix.
    public static CameraState CreateOrthographic(Matrix view, Matrix projection, Vector3D position) => new()
    {
        CullingViewProjection = view * projection,
        ViewD = Matrix.Identity,
        ViewAt0 = view,
        ViewProjectionAt0 = view * projection,
        Position = position,
        Near = 0f,
        Far = 0f,
        HasValue = true,
    };

    // Same frame constants with a different camera-relative view-projection (e.g. the sky-occlusion map).
    public static FrameConstants WithViewProjection(FrameConstants source, Matrix viewProjectionAt0)
    {
        var vp = Matrix.Transpose(viewProjectionAt0);
        var constants = source;
        constants.ViewProjection0 = new Vector4(vp.M11, vp.M12, vp.M13, vp.M14);
        constants.ViewProjection1 = new Vector4(vp.M21, vp.M22, vp.M23, vp.M24);
        constants.ViewProjection2 = new Vector4(vp.M31, vp.M32, vp.M33, vp.M34);
        constants.ViewProjection3 = new Vector4(vp.M41, vp.M42, vp.M43, vp.M44);
        return constants;
    }

    // Camera for one face of the reflection cubemap: same position, 90 degree frustum, camera-relative.
    public CameraState CreateProbeFace(int face) => CreateProbeFace(face, Position);

    public CameraState CreateProbeFace(int face, Vector3D position)
    {
        Vector3[] directions =
        [
            Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ,
        ];
        Vector3[] ups =
        [
            -Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitY, -Vector3.UnitY,
        ];

        var direction = directions[Math.Clamp(face, 0, 5)];
        var up = ups[Math.Clamp(face, 0, 5)];
        var view = Matrix.CreateLookAt(Vector3.Zero, direction, up);
        var projection = CreatePerspectiveFovRhInfiniteComplementary(MathF.PI / 2f, 1f, Near > 0f ? Near : 0.05f);

        // Do not apply the main camera's D3D->Vulkan Y flip (or an X flip) to the probe faces.
        // The face images are not displayed directly: they are copied into a cubemap and sampled
        // with Vulkan's face convention, which expects the unflipped stock projection. Any flip
        // here makes the reflection appear vertically or horizontally mirrored.
        return new CameraState
        {
            CullingViewProjection = view * projection,
            ViewD = Matrix.Identity,
            ViewAt0 = view,
            ViewProjectionAt0 = view * projection,
            Position = position,
            Near = Near,
            Far = Far,
            FovH = MathF.PI / 2f,
            FovV = MathF.PI / 2f,
            LodCoefficient = LodCoefficient,
            HasValue = true,
        };
    }

    // The main view's forward-pass ambient (stock forwardPassAmbient), used only by the probe faces.
    public static float LastForwardAmbient;

    public FrameConstants BuildProbeFrameConstants(FrameConstants source, uint iblMipCount)
    {
        var viewProjection = Matrix.Transpose(ViewProjectionAt0);
        var invViewProjection = Matrix.Transpose(Matrix.Invert(ViewProjectionAt0));
        return BuildProbeFrameConstants(source, iblMipCount, viewProjection, invViewProjection);
    }

    // Cached-matrix overload used by the probe: the six face matrices only depend on the near plane.
    public FrameConstants BuildProbeFrameConstants(FrameConstants source, uint iblMipCount,
        Matrix viewProjection, Matrix invViewProjection)
    {
        var constants = source;
        constants.LightClusters = 0; // clusters are built for the main camera; probe faces test all lights
        constants.ViewProjection0 = new Vector4(viewProjection.M11, viewProjection.M12, viewProjection.M13, viewProjection.M14);
        constants.ViewProjection1 = new Vector4(viewProjection.M21, viewProjection.M22, viewProjection.M23, viewProjection.M24);
        constants.ViewProjection2 = new Vector4(viewProjection.M31, viewProjection.M32, viewProjection.M33, viewProjection.M34);
        constants.ViewProjection3 = new Vector4(viewProjection.M41, viewProjection.M42, viewProjection.M43, viewProjection.M44);
        constants.InvViewProjection0 = new Vector4(invViewProjection.M11, invViewProjection.M12, invViewProjection.M13, invViewProjection.M14);
        constants.InvViewProjection1 = new Vector4(invViewProjection.M21, invViewProjection.M22, invViewProjection.M23, invViewProjection.M24);
        constants.InvViewProjection2 = new Vector4(invViewProjection.M31, invViewProjection.M32, invViewProjection.M33, invViewProjection.M34);
        constants.InvViewProjection3 = new Vector4(invViewProjection.M41, invViewProjection.M42, invViewProjection.M43, invViewProjection.M44);
        constants.SkyboxParams = new Vector4(source.SkyboxParams.X, iblMipCount, source.SkyboxParams.Z,
            source.SkyboxParams.W);
        // Stock renders its environment probe with the forward pass, which adds forwardPassAmbient.
        constants.AmbientColor = new Vector4(1f, 1f, 1f,
            Environment.GetEnvironmentVariable("VULKAN_PROBE_NO_AMBIENT") == "1" ? 0f : LastForwardAmbient);
        // VULKAN_PROBE_NO_SUN=1: probe faces without the sun (night-lighting diagnosis).
        if (Environment.GetEnvironmentVariable("VULKAN_PROBE_NO_SUN") == "1")
            constants.SunDirection = new Vector4(constants.SunDirection.X, constants.SunDirection.Y,
                constants.SunDirection.Z, 0f);
        // The probe reuses the main frame's shadow maps but does not need to sample them; skipping
        // the cascade lookups saves six shadow-PCF evaluations per captured texel.
        constants.ShadowEnabled = 0;
        return constants;
    }

    // Development/test helper: override the game camera to frame a single model. Keeps the current
    // FOV/near/far so the result matches normal rendering.
    public void SetDebugLookAt(Vector3D eye, Vector3D target, Vector2I resolution) =>
        SetDebugLookAt(eye, target, Vector3D.Up, resolution);

    public void SetDebugLookAt(Vector3D eye, Vector3D target, Vector3D up, Vector2I resolution)
    {
        var fov = FovV > 0f ? FovV : 1.2f;
        var message = new MyRenderMessageSetCameraViewMatrix
        {
            ViewMatrix = MatrixD.CreateLookAt(eye, target, up),
            FOV = fov,
            NearPlane = Near > 0f ? Near : 0.05f,
            FarPlane = Far > 0f ? Far : 15000f,
            CameraPosition = eye,
        };
        Set(message, resolution);
    }

    // VRage.Math/VRageMath/Matrix.cs:1984
    private static Matrix CreatePerspectiveFovRhInfiniteComplementary(float fieldOfView, float aspectRatio, float nearPlaneDistance)
    {
        var num = 1f / (float)Math.Tan(fieldOfView * 0.5);
        var m = num / aspectRatio;
        return new Matrix
        {
            M11 = m,
            M22 = num,
            M33 = 0f,
            M34 = -1f,
            M43 = nearPlaneDistance,
        };
    }

    private static readonly float DebugView = ParseDebugView();
    private static float ParseFlag(string name) =>
        Environment.GetEnvironmentVariable(name) == "1" ? 1f : 0f;
    private static float ParseDebugView()
    {
        var value = Environment.GetEnvironmentVariable("VULKAN_DEBUG_VIEW");
        return int.TryParse(value, out var view) ? view : 0f;
    }

    public FrameConstants BuildFrameConstants(MyEnvironmentData environment, MyRenderFogSettings fog,
        uint skyboxCube, uint iblCube, uint brdfLut, uint iblMipCount)
    {
        var light = environment.EnvironmentLight;
        var sun = light.SunColorRaw;
        var sunDirection = light.SunLightDirection;
        var length = sunDirection.Length();
        if (length > 1e-6f)
            sunDirection /= length;

        // Stock adds MyEnvironmentProbe.LastAmbient to AmbientForwardPass (MyCommon.cs:427), which needs the
        // env probe we do not render yet. Until then use the game's own probe ambient floor, in neutral gray,
        // so unlit faces are not crushed to black.
        var forwardAmbient = Math.Max(light.AmbientForwardPass, environment.EnvironmentProbe.AmbientMinClamp) *
                             light.AmbientDiffuseFactor;
        // Stock adds forwardPassAmbient only in its FORWARD pass (Geometry/Passes/Forward/PixelStage.hlsli: the
        // environment-probe renders); the deferred lighting (Lighting/LightDir.hlsl) has only the probe's diffuse
        // ambient. Measured against stock at night (2026-10-31): the constant lifted unlit surfaces (grass 15 vs 4).
        // The main view leaves it out; probe faces get it back (BuildProbeFrameConstants). VULKAN_AMBIENT_FORWARD=1:
        // keep it in the main view (old behaviour).
        LastForwardAmbient = forwardAmbient;
        var ambient = Environment.GetEnvironmentVariable("VULKAN_AMBIENT_FORWARD") == "1" ? forwardAmbient : 0f;

        // The shader computes dot(position, row) (row-vector math), so hand it the transpose: each float4
        // is then a column of the XNA matrix, which is what that dot product needs.
        // TAA: sub-pixel jitter in NDC (clip.xy += jitter * clip.w); everything rasterized with these constants is
        // jittered, culling and shadows keep the unjittered matrices.
        var jittered = JitteredViewProjectionAt0;
        var viewProjection = Matrix.Transpose(jittered);
        var invViewProjection = Matrix.Transpose(Matrix.Invert(jittered));
        var orientation = Matrix.Transpose(Matrix.CreateFromQuaternion(environment.SkyboxOrientation));

        return new FrameConstants
        {
            ViewProjection0 = new Vector4(viewProjection.M11, viewProjection.M12, viewProjection.M13, viewProjection.M14),
            ViewProjection1 = new Vector4(viewProjection.M21, viewProjection.M22, viewProjection.M23, viewProjection.M24),
            ViewProjection2 = new Vector4(viewProjection.M31, viewProjection.M32, viewProjection.M33, viewProjection.M34),
            ViewProjection3 = new Vector4(viewProjection.M41, viewProjection.M42, viewProjection.M43, viewProjection.M44),
            Jitter = new Vector4(Jitter, 0f, 0f),
            SunDirection = new Vector4(sunDirection, light.SunDiffuseFactor),
            SunColor = new Vector4(sun, light.SunSpecularFactor),
            SunSpecularColor = new Vector4(light.SunSpecularColorRaw, 0f),
            AmbientColor = new Vector4(1f, 1f, 1f, ambient),
            ColorizeHsv = new Vector4(environment.TextureMultipliers.ColorizeHSV.X,
                environment.TextureMultipliers.ColorizeHSV.Y,
                environment.TextureMultipliers.ColorizeHSV.Z, DebugView),
            // This game build does not expose the stock fill/global-ambient fields; keep them neutral.
            BackLight1Direction = Vector4.Zero,
            BackLight1Color = Vector4.Zero,
            BackLight2Direction = Vector4.Zero,
            BackLight2Color = Vector4.Zero,
            AmbientGlobal = Vector4.Zero,
            SunDiscColor = new Vector4(light.SunDiscColor, light.SunDiscIntensity),
            SunDiscDots = new Vector4(light.SunDiscInnerDot, light.SunDiscOuterDot, 1f, 0f),

            InvViewProjection0 = new Vector4(invViewProjection.M11, invViewProjection.M12, invViewProjection.M13, invViewProjection.M14),
            InvViewProjection1 = new Vector4(invViewProjection.M21, invViewProjection.M22, invViewProjection.M23, invViewProjection.M24),
            InvViewProjection2 = new Vector4(invViewProjection.M31, invViewProjection.M32, invViewProjection.M33, invViewProjection.M34),
            InvViewProjection3 = new Vector4(invViewProjection.M41, invViewProjection.M42, invViewProjection.M43, invViewProjection.M44),

            BackgroundOrientation0 = new Vector4(orientation.M11, orientation.M12, orientation.M13, orientation.M14),
            BackgroundOrientation1 = new Vector4(orientation.M21, orientation.M22, orientation.M23, orientation.M24),
            BackgroundOrientation2 = new Vector4(orientation.M31, orientation.M32, orientation.M33, orientation.M34),
            BackgroundOrientation3 = new Vector4(orientation.M41, orientation.M42, orientation.M43, orientation.M44),

            BackgroundParams = new Vector4(light.SkyboxBrightness, 0f, 0f, 0f),
            SkyboxParams = new Vector4(light.EnvSkyboxBrightness, iblMipCount,
                light.AmbientDiffuseFactor, light.AmbientSpecularFactor),
            SkyboxCube = skyboxCube,
            IblCube = iblCube,
            BrdfLut = brdfLut,
            CameraUp = new Vector4(Vector3.Normalize(new Vector3(
                ViewAt0.M12, ViewAt0.M22, ViewAt0.M32)), 0f),
            FogColor = new Vector4(fog.FogColor.ToVector3().ToLinearRGB(), DebugSkyVariant), // w: VULKAN_SKY_VARIANT (test)
            // Test aid: VULKAN_NO_FOG=1 removes distance and sky fog.
            FogParams = DebugNoFog ? Vector4.Zero : new Vector4(fog.FogDensity, fog.FogMultiplier,
                fog.FogSkybox, fog.FogAtmo),
        };
    }
}
