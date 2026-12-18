// Per-frame environment constants shared by the scene shaders.
// Must match ClientPlugin/Render/Scene/CameraState.cs (FrameConstants).

module Environment;

import Common.Bindless;

// Must match ClientPlugin/Render/Scene/SceneLights.cs (64 bytes)
public struct GpuLight
{
    public float4 positionRange; // xyz: camera-relative position, w: range
    public float4 colorFalloff;  // rgb: linear color, w: falloff
    public float4 params;        // x: gloss factor, y: diffuse factor, z: aperture cos, w: 1 = spot
    public float4 direction;     // xyz: spot direction; point light: emitter half-axis U (zero: a point)
    public float4 mask;          // xyz: spot up (reflector mask orientation), w: reflector texture slot + 1 (0: none);
                                 // point light: xyz emitter half-axis V, w emitter half-thickness (SceneLights.GetEmitter)
};

// Phase 6: one entry per BLAS geometry (TLAS instance custom index = the BLAS's first entry, + geometry index).
// Must match AccelerationStructures.RtGeometryInfo (112 bytes).
public struct RtGeometry
{
    public uint64_t vertices;      // 32-byte model vertices (float4 position, float2 uv, ...)
    public uint64_t indices;       // uint32 indices
    public uint firstIndex;
    public uint alphamask;         // bindless slot, 0 = opaque
    public uint colorMetal;        // bindless slot of the ColorMetal texture (RT reflections), 0 = unknown
    public uint extensions;        // bindless slot of the Extensions texture (paint coloring in .w), 0 = none
    // A2 merged BLAS: one geometry per (block, part). The TLAS instance is the whole actor, so the block's
    // paint and local-to-actor rotation cannot come from the per-instance color table.
    public float4 paint;           // xyz: block ColorMaskHSV
    public float4 local0;          // block local-to-actor rows (rotation + translation)
    public float4 local1;
    public float4 local2;
    public uint flags;             // 1: merged geometry (paint/local rows valid)
    public uint pad0;
    public uint pad1;
    public uint pad2;
};

public struct FrameConstants
{
    public float4 viewProj0;
    public float4 viewProj1;
    public float4 viewProj2;
    public float4 viewProj3;

    public float4 sunDirection;    // xyz: direction from the sun, w: diffuse factor
    public float4 sunColor;        // rgb: linear, w: specular factor
    public float4 ambientColor;    // fallback floor used until the IBL cubemap is ready
    public float4 colorizeHsv;     // TextureDebugMultipliers.ColorizeHSV (default 0, 0.8, -0.1)

    public float4 invViewProj0;    // inverse of the Y-flipped view-projection, transposed rows
    public float4 invViewProj1;
    public float4 invViewProj2;
    public float4 invViewProj3;

    public float4 backgroundOrientation0; // transposed SkyboxOrientation rows
    public float4 backgroundOrientation1;
    public float4 backgroundOrientation2;
    public float4 backgroundOrientation3;

    // x: EnvSkyboxBrightness, y: IBL mip count, z: AmbientDiffuseFactor, w: AmbientSpecularFactor
    public float4 skyboxParams;

    public uint skyboxCube;        // bindless cube slot of BackgroundCube
    public uint iblCube;           // bindless cube slot of the prefiltered environment/probe
    public uint brdfLut;           // bindless 2D slot of the ambient BRDF LUT
    public uint iblProbe;          // 1: iblCube is a world-space scene probe, 0: oriented skybox IBL
    public uint iblCubePrev;       // previous probe cube while a completed capture is cross-fading
    public float iblBlend;         // 0: previous cube, 1: current cube
    public uint iblPad;

    public GpuLight* lights;       // dynamic point/spot lights, 0 when lightCount == 0
    public uint lightCount;
    public float prevJitterX;      // previous frame's projection jitter (NDC): its screen-space buffers were rendered
    public float emissiveScale;    // MyPostprocessSettings.Data.BloomEmissiveness
    public float prevJitterY;      // with it, so lookups into them add it back (see previousFrameUv)

    // Stock back directional lights (fill from the environment/planet).
    public float4 backLight1Direction; // xyz: direction FROM light, w: gloss factor
    public float4 backLight1Color;     // rgb: linear, w: diffuse factor
    public float4 backLight2Direction;
    public float4 backLight2Color;

    // x: AmbientGlobalMinimum, y: AmbientGlobalDensity, z: AmbientGlobalMultiplier
    public float4 ambientGlobal;

    // MyEnvironmentLightData.SunDiscColor (rgb), w: stock multiplier
    public float4 sunDiscColor;
    // x: SunDiscInnerDot, y: SunDiscOuterDot, z: SunBillboardEnabled
    public float4 sunDiscDots;

    public float4 shadowMatrix0;
    public float4 shadowMatrix1;
    public float4 shadowMatrix2;
    public float4 shadowMatrix3;
    public uint shadowMap;
    public uint shadowSize;
    public uint shadowEnabled;
    public uint rtShadowQuality;   // Phase 6 ray-traced shadows: 0 off, 1 low (beyond cascades), 2 medium, 3 high (soft)
    public float4 shadowParams; // x: strength, y: depth bias, z: PCF texel scale, w: softness

    // Cascades 1-3; cascade 0 uses shadowMatrix0..3 and shadowMap above.
    public float4 shadowMatrix1_0;
    public float4 shadowMatrix1_1;
    public float4 shadowMatrix1_2;
    public float4 shadowMatrix1_3;
    public float4 shadowMatrix2_0;
    public float4 shadowMatrix2_1;
    public float4 shadowMatrix2_2;
    public float4 shadowMatrix2_3;
    public float4 shadowMatrix3_0;
    public float4 shadowMatrix3_1;
    public float4 shadowMatrix3_2;
    public float4 shadowMatrix3_3;
    public float4 shadowSplits;         // x,y,z,w: far view distance of each cascade
    public float4 shadowCascadeParams;  // x,y,z,w: light-space extent of each cascade
    public uint shadowMap1;
    public uint shadowMap2;
    public uint shadowMap3;
    public uint rtShadowMask;      // Phase 6: bindless slot of the previous frame's ray-traced sun mask (r visibility, g view depth), 0 = none

    // Bindless slots used by screen-space reflections.
    public uint sceneColor;
    public uint sceneDepth;
    public uint sceneGBuffer;
    public uint scenePad;

    // x: close/far quality blend start (m), y: blend end (m), z: far mip bias,
    // w: minimum probe mip (0 = sharpest, 2+ = soft blobs)
    public float4 reflectionParams;

    // xyz: main camera/character up (local gravity). Used to re-level environment instances whose
    // authored item rotation is tilted; w unused.
    public float4 cameraUp;

    // rgb: linear weather fog color.
    public float4 fogColor;

    // x: density, y: multiplier, z: skybox intensity, w: atmosphere intensity.
    public float4 fogParams;

    // Rain wetness: xyz planet up, w amount (0 = dry; ramps up in stock rain, dries slowly afterwards).
    public float4 wetness;
    // Sky-occlusion map (camera-relative orthographic view-projection, transposed rows): sheltered
    // surfaces stay dry. skyOcclusionTexture == 0: no map this frame (exposure from facing only).
    public float4 skyOcclusion0;
    public float4 skyOcclusion1;
    public float4 skyOcclusion2;
    public float4 skyOcclusion3;
    public uint skyOcclusionTexture;
    public float skyOcclusionBias;
    public float2 skyOcclusionPad;

    // rgb: linear SunSpecularColorRaw (stock directionalLightSpecularColor), w unused.
    public float4 sunSpecularColor;

    // Long-range voxel terrain shadow map (must match CameraState.FrameConstants).
    public float4 terrainShadow0;
    public float4 terrainShadow1;
    public float4 terrainShadow2;
    public float4 terrainShadow3;
    public uint terrainShadowMap;
    public float terrainShadowTexel;
    public float terrainShadowBias;
    public float terrainShadowPad;

    // TAA (must match CameraState.FrameConstants): projection jitter in NDC (xy), previous unjittered
    // view-projection relative to the previous camera, camera movement since (xyz = current - previous).
    public float4 jitter;
    public float4 prevViewProj0;
    public float4 prevViewProj1;
    public float4 prevViewProj2;
    public float4 prevViewProj3;
    public float4 cameraDelta;
    public float4 cameraWrapped; // absolute camera position modulo 4096 m (xyz)
    public float4 backgroundParams; // x: SkyboxBrightness (stock background multiplier)
    // Clustered lights (Scene/LightClusters.slang): xyz grid size (tiles x, tiles y, depth slices), w unused;
    // depth slices: x near (m), y slices / log(far / near), zw unused; camera forward (camera-relative space).
    public float4 clusterGrid;
    public float4 clusterDepth;
    public float4 cameraForward;
    public uint2* lightClusters;   // one 64-bit light mask per cluster, 0 = no clustering (test all lights)
    public uint64_t tlas;          // Phase 6: this frame's TLAS (camera-relative instances), 0 = no ray tracing
    // Nearest planet: camera-relative centre (xyz), radius (w; 0 = none). Must match CameraState.FrameConstants.
    public float4 planetCenter;
    // Ray-traced light shadows (Scene/RtShadowMask.slang): xy = 64-bit mask of the lights (bit i = lights[i]) whose
    // visibility the previous frame traced into rtLightMask for the same light (stable slots), and the lights the mask
    // pass traces this frame. zw unused.
    public uint4 rtLights;
    public uint4 rtLightsTrace;
    public RtGeometry* rtGeometry; // per BLAS geometry: vertex/index addresses + alphamask (RT alpha test)
    public uint rtLightMask;       // bindless slot of the previous frame's light mask (RGBA16 unorm = 64 light bits: 1 lit, 0 blocked)
    public uint rtReflections;     // Phase 6: bindless slot of this frame's ray-traced reflections (rgb, a = weight), 0 = none
    public float4* rtInstanceColors; // per TLAS instance slot, 2 x float4: [0] colorMaskHsv (paint) of a model instance,
                                     // or for terrain (custom index 0xFFFFFF) its TerrainRecord address (asuint .xy);
                                     // [1] the actor's emissive ColorMul (rgb) and emissivity (w)
    public uint64_t rtVoxelMaterials; // VoxelPass material buffer (VoxelMaterial, 152 bytes; colorFar3 at offset 64)
    public uint rtGi;              // bindless slot of the previous frame's ray-traced GI (rgb correction, a view depth), 0 = none
    public float rtGiStrength;
    public float2 pixelToNdc;      // 2 / render size: NDC = SV_Position.xy * pixelToNdc - 1

    // User tuning lives in the persistent GPU settings buffer (Bindless.renderSettings).
};

// UV in a buffer the previous frame rendered (ray-traced shadow/GI masks, denoiser history) of a point whose
// previous-frame clip position came from the *unjittered* prevViewProj: last frame's texels sit at its jittered
// positions, so the previous jitter is added back (without it the lookup is off by up to half a pixel, differently
// every frame - wobbling shadow edges and GI).
public float2 previousFrameUv(FrameConstants frame, float4 previousClip)
{
    return (previousClip.xy / previousClip.w + float2(frame.prevJitterX, frame.prevJitterY)) * 0.5 + 0.5;
}

// 0..1 rain wetness of a camera-relative surface point. Up-facing surfaces get fully wet, walls partly,
// undersides stay dry; the sky-occlusion lookup is pushed 0.6 m out along the normal so roof tops and walls
// count as exposed while floors under a roof stay dry.
public float surfaceWetness(FrameConstants frame, float3 position, float3 normal)
{
    if (frame.wetness.w <= 0.0)
        return 0.0;
    float3 up = frame.wetness.xyz;
    float facing = dot(normal, up);
    float exposure = lerp(0.35, 1.0, saturate(facing)) * saturate(1.0 + facing * 1.5);
    if (exposure <= 0.0)
        return 0.0;
    if (frame.skyOcclusionTexture != 0)
    {
        float4 p = float4(position + normal * 0.6 + up * 0.2, 1.0);
        float3 clip = float3(dot(p, frame.skyOcclusion0), dot(p, frame.skyOcclusion1), dot(p, frame.skyOcclusion2));
        if (all(abs(clip.xy) < 1.0) && clip.z <= 1.0)
        {
            float occluder = sampleTextureLevel(frame.skyOcclusionTexture, SamplerSlot.PointClamp,
                                                clip.xy * 0.5 + 0.5, 0.0).r;
            if (occluder > clip.z + frame.skyOcclusionBias)
                return 0.0;
        }
    }
    return frame.wetness.w * exposure;
}

public float fogAmount(FrameConstants frame, float distance, float multiplier)
{
    float d = clamp(distance, 0.0, 1000.0);
    return saturate(multiplier * (1.0 - exp(-d * max(frame.fogParams.x, 0.0))));
}

public float3 applyFog(FrameConstants frame, float3 color, float distance, float multiplier)
{
    return lerp(color, frame.fogColor.rgb, fogAmount(frame, distance, multiplier));
}

public float3 applySkyFog(FrameConstants frame, float3 color)
{
    return lerp(color, frame.fogColor.rgb, saturate(frame.fogParams.z));
}

// Lighting/EnvAmbient.hlsli ApplySkyboxOrientation: mul(float4(-v, 0), background_orientation) is a ROW-vector times the
// matrix, i.e. the sum of the matrix rows weighted by the vector (backgroundOrientation0..3 hold the rows). Until
// 2026-11-01 this took dot(v, row) (the matrix applied transposed = the inverse rotation), which pointed the whole
// starfield/nebula in the wrong direction compared with stock; found with a space-pose capture (correlation with the stock
// image -0.28 before, 0.996 after) via VULKAN_SKY_VARIANT.
public float3 applySkyboxOrientation(FrameConstants frame, float3 v)
{
    float3 p = -v;
    float3 oriented = p.x * frame.backgroundOrientation0.xyz + p.y * frame.backgroundOrientation1.xyz +
                      p.z * frame.backgroundOrientation2.xyz;
    oriented.z *= -1.0;
    return oriented;
}

// Background: stock SkyboxColorReflected uses the negated oriented view direction
public float3 skyboxColorReflected(FrameConstants frame, float3 viewDirection)
{
    return sampleCube(frame.skyboxCube, SamplerSlot.LinearClamp,
                      -applySkyboxOrientation(frame, viewDirection), 0).rgb;
}

// Samples the raw environment/probe cube without the static skybox orientation. Probe faces are
// rendered with Vulkan's native cube orientation, so no axis swizzle is applied.
public float3 iblColorRaw(FrameConstants frame, float3 direction, float level)
{
    float3 color = sampleCube(frame.iblCube, SamplerSlot.LinearClamp, direction, level).rgb;
    if (frame.iblProbe != 0 && frame.iblCubePrev != 0 && frame.iblBlend < 1.0)
    {
        float3 previous = sampleCube(frame.iblCubePrev, SamplerSlot.LinearClamp, direction, level).rgb;
        color = lerp(previous, color, frame.iblBlend);
    }
    return color;
}

// IBL lookup: scene probes are world-space, the skybox indirect cube shares the skybox orientation
public float3 iblColor(FrameConstants frame, float3 direction, float level)
{
    if (frame.iblProbe != 0)
        return iblColorRaw(frame, direction, level);
    return sampleCube(frame.iblCube, SamplerSlot.LinearClamp,
                      applySkyboxOrientation(frame, direction), level).rgb;
}

// Roughness-to-mip mapping for both the static skybox and the dynamic probe: stock EnvAmbient.hlsli
// AmbientSpecular uses level = (1 - gloss) * levels (linear). The earlier (1 - gloss)^2 curve sampled
// far sharper mips than stock, so mid-gloss painted armor showed noisy, mirror-like reflections.
public float reflectionMipLevel(FrameConstants frame, float gloss)
{
    float maxMip = max(frame.skyboxParams.y - 1.0, 0.0);
    float mip = saturate(1.0 - gloss) * maxMip;
    // The probe's mip 0 contains an unfiltered starfield/geometry edge; sampling it on a glossy
    // panel reads as glitter. The minimum is user-tunable and evaluated every frame.
    if (frame.iblProbe != 0)
        mip = max(mip, min(frame.reflectionParams.w, maxMip));
    return mip;
}

// Quality blend by receiver distance. Near surfaces keep the close detail; far surfaces use
// progressively higher mips of the same live scene cube, so distant ships/planets contribute
// colour and broad shapes without sharp detail. There is no hard close/far switch.
public float reflectionMipForDistance(FrameConstants frame, float gloss, float distance)
{
    float maxMip = max(frame.skyboxParams.y - 1.0, 0.0);
    float mip = reflectionMipLevel(frame, gloss);
    if (frame.iblProbe != 0)
    {
        float start = max(frame.reflectionParams.x, 0.0);
        float end = max(frame.reflectionParams.y, start + 1.0);
        float farFactor = smoothstep(start, end, max(distance, 0.0));
        mip += farFactor * max(frame.reflectionParams.z, 0.0);
    }
    return min(mip, maxMip);
}

// What the light loops test before they load an 80-byte light record. The arrays follow the records in memory, one float4 per
// light each (Render/Scene/SceneLights.cs Upload).
public struct LightTests
{
    public float4* spheres; // positionRange: camera-relative position, range
    public float4* cones;   // spot lights: normalised direction, cosine of the half angle; w < -1: not a spot light
    public float4* bounds;  // sphere around the lit volume (smaller than the range sphere for spot lights)
};

public LightTests lightTests(FrameConstants* frame)
{
    LightTests tests;
    tests.spheres = (float4*)(frame.lights + frame.lightCount);
    tests.cones = tests.spheres + frame.lightCount;
    tests.bounds = tests.cones + frame.lightCount;
    return tests;
}
