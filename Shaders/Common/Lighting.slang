// Shared forward lighting for opaque models, voxel terrain and grass: stock Phong specular, the cascaded sun
// shadow lookup and the dynamic point/spot light loop. Extracted unchanged from Scene/Model.slang (it read
// push.frame; these take the frame constants pointer explicitly).

import Common.Bindless;
import Common.Environment;

// Unit-disk sample set for the soft PCF penumbra. The disk is rotated per cascade so the fixed
// pattern does not line up across the maps.
// Tap order for the early-out: four well-spread rim taps and the one nearest the centre first; when those five
// agree (fully lit or fully shadowed - most pixels) the remaining 11 are skipped. Penumbra pixels take all 16.
static const uint SHADOW_TAP_ORDER[16] = { 1, 4, 12, 10, 15, 0, 2, 3, 5, 6, 7, 8, 9, 11, 13, 14 };
// Terrain map (8 taps): four spread taps first.
static const uint TERRAIN_TAP_ORDER[8] = { 1, 4, 7, 3, 0, 2, 5, 6 };

static const float2 SHADOW_DISK[16] =
{
    float2(-0.326, -0.406), float2(-0.840, -0.074), float2(-0.696, 0.457),
    float2(-0.203, 0.621), float2(0.962, -0.195), float2(0.473, -0.480),
    float2(0.519, 0.767), float2(0.185, -0.893), float2(0.507, 0.064),
    float2(0.896, 0.412), float2(-0.322, -0.933), float2(-0.792, -0.598),
    float2(-0.050, 0.930), float2(0.760, 0.700), float2(-0.950, 0.150),
    float2(0.120, -0.220)
};

float3 fresnelPhong(float cosTheta, float3 reflectivity, float fresnelStrength)
{
    float f = saturate(1.0 - cosTheta);
    float f2 = f * f;
    f *= f2 * f2;
    return lerp(reflectivity, 1.0, f * fresnelStrength);
}

float3 specularPhong(float ln, float nh, float vn, float vh, float3 f0, float gloss)
{
    gloss = min(gloss, 0.995);
    float specExp = -10.0 / log2(gloss * 0.968 + 0.03);
    specExp *= specExp;
    float phongNormalize = (specExp + 4.0) / (8.0 * 3.14159265);
    float phong = phongNormalize * pow(nh, specExp);
    float horizon = 1.0 - ln;
    horizon *= horizon;
    horizon *= horizon;
    phong -= phong * horizon;
    float glossAdjust = gloss * gloss;
    float3 fres = fresnelPhong(vn, f0, glossAdjust);
    return min(fres * phong, 100.0);
}

struct ShadowCascadeSample
{
    float4x4 matrix;
    uint slot;
    float extent;
};

ShadowCascadeSample getShadowCascade(FrameConstants* frame, int cascade)
{
    ShadowCascadeSample result;
    if (cascade == 0)
    {
        result.matrix = float4x4(frame.shadowMatrix0, frame.shadowMatrix1, frame.shadowMatrix2, frame.shadowMatrix3);
        result.slot = frame.shadowMap;
        result.extent = frame.shadowCascadeParams.x;
    }
    else if (cascade == 1)
    {
        result.matrix = float4x4(frame.shadowMatrix1_0, frame.shadowMatrix1_1, frame.shadowMatrix1_2,
                                 frame.shadowMatrix1_3);
        result.slot = frame.shadowMap1;
        result.extent = frame.shadowCascadeParams.y;
    }
    else if (cascade == 2)
    {
        result.matrix = float4x4(frame.shadowMatrix2_0, frame.shadowMatrix2_1, frame.shadowMatrix2_2,
                                 frame.shadowMatrix2_3);
        result.slot = frame.shadowMap2;
        result.extent = frame.shadowCascadeParams.z;
    }
    else
    {
        result.matrix = float4x4(frame.shadowMatrix3_0, frame.shadowMatrix3_1, frame.shadowMatrix3_2,
                                 frame.shadowMatrix3_3);
        result.slot = frame.shadowMap3;
        result.extent = frame.shadowCascadeParams.w;
    }
    return result;
}

// Soft shadow lookup for one cascade. A fixed wide Poisson kernel is used instead of a stochastic
// blocker search: without temporal accumulation, per-pixel blocker variance reads as dither/static.
float sampleShadowCascade(FrameConstants* frame, float4x4 matrix, uint slot, float extent, float3 worldPosition,
    float3 n, float nol, float softness, float rotation)
{
    float texelWorld = 2.0 * extent / max((float)frame.shadowSize, 1.0);
    // Receiver-dependent bias (2026-12-17). The old constant depth bias was 6-24 cm in every cascade: 6-25 near-cascade
    // texels (contact gaps, sun leaking through panels thinner than that) but too small for the wide far kernels
    // (acne/banding on hulls and slopes 100-600 m away). Normal offset grows with the incidence angle; the depth bias
    // covers the receiver's depth change across the filter kernel (tan of the incidence angle x kernel radius).
    float sinT = sqrt(saturate(1.0 - nol * nol));
    float tanT = min(sinT / max(nol, 0.1), 6.0);
    float4 light = float4(worldPosition + n * texelWorld * max(0.3, sinT), 1.0);
    float4 shadowPos = float4(dot(light, matrix[0]), dot(light, matrix[1]),
                              dot(light, matrix[2]), dot(light, matrix[3]));
    float3 ndc = shadowPos.xyz / max(shadowPos.w, 1e-6);
    float2 uv = ndc.xy * 0.5 + 0.5;
    if (any(uv < 0.0) || any(uv > 1.0) || ndc.z < 0.0 || ndc.z > 1.0)
        return 1.0;

    float texel = frame.shadowParams.z / max((float)frame.shadowSize, 1.0);
    float radiusTexels = max(softness, 1.0) * frame.shadowParams.z;
    float bias = texelWorld * (1.5 + radiusTexels * tanT) * frame.shadowParams.y; // metres -> depth units
    float cs = cos(rotation);
    float sn = sin(rotation);
    float2x2 rot = float2x2(cs, -sn, sn, cs);
    float radius = texel * max(softness, 1.0);

    float lit = 0.0;
    [unroll]
    for (int j = 0; j < 16; j++)
    {
        float2 offset = mul(SHADOW_DISK[SHADOW_TAP_ORDER[j]], rot) * radius;
        // Linear depth filtering turns the 16 taps into a smoother penumbra than point sampling.
        float stored = sampleTextureLevel(slot, SamplerSlot.LinearClamp, uv + offset, 0.0).r;
        lit += ndc.z >= stored - bias ? 1.0 : 0.0; // reverse-Z: nearer fragment has larger depth
        if (j == 4 && (lit == 0.0 || lit == 5.0))
            return lit / 5.0; // early-out: the probe taps agree
    }
    return lit / 16.0;
}

// Long-range terrain shadow (voxels only, ~3 m texels over 12 km, casters up to 40 km towards the sun). The
// depth bias is large on purpose: only big occluders (mountains, ridges) count here; the detail cascades handle
// everything nearby.
float terrainShadowFactor(FrameConstants* frame, float3 worldPosition, float3 n)
{
    if (frame.terrainShadowMap == 0)
        return 1.0;
    float4 p = float4(worldPosition + n * frame.terrainShadowTexel * 1.5, 1.0);
    float4 shadowPos = float4(dot(p, frame.terrainShadow0), dot(p, frame.terrainShadow1),
                              dot(p, frame.terrainShadow2), dot(p, frame.terrainShadow3));
    float3 ndc = shadowPos.xyz / max(shadowPos.w, 1e-6);
    float2 uv = ndc.xy * 0.5 + 0.5;
    if (any(uv < 0.0) || any(uv > 1.0) || ndc.z < 0.0 || ndc.z > 1.0)
        return 1.0;
    float bias = frame.terrainShadowBias; // already in depth units (metres / orthographic depth range)
    float texel = 1.0 / 4096.0;
    float lit = 0.0;
    float taps = 8.0;
    [unroll]
    for (int j = 0; j < 8; j++)
    {
        float stored = sampleTextureLevel(frame.terrainShadowMap, SamplerSlot.LinearClamp,
            uv + SHADOW_DISK[TERRAIN_TAP_ORDER[j]] * texel * 1.5, 0.0).r;
        lit += ndc.z >= stored - bias ? 1.0 : 0.0;
        if (j == 3 && (lit == 0.0 || lit == 4.0))
        {
            taps = 4.0; // early-out: the spread taps agree
            break;
        }
    }
    // Fade out towards the map edge.
    float2 edge = abs(uv * 2.0 - 1.0);
    float fade = saturate((1.0 - max(edge.x, edge.y)) * 10.0);
    return lerp(1.0, lit / taps, fade);
}

// Single-tap sun visibility for participating media (Post/Volumetric.slang): a volume sample has no surface (no normal
// offset or slope bias) and the march averages 12-48 samples per pixel, so one bilinear depth tap per step replaces the
// 5-16 tap PCF and the 8-tap terrain kernel (2026-12-17: the full surface lookups made volumetric Medium cost 1.75 ms).
float volumeSunVisibility(FrameConstants* frame, float3 worldPosition)
{
    if (frame.shadowEnabled == 0)
        return 1.0;
    float visibility = 1.0;
    float viewDistance = length(worldPosition);
    if (viewDistance < frame.shadowSplits.w)
    {
        int cascade = viewDistance < frame.shadowSplits.x ? 0 : (viewDistance < frame.shadowSplits.y ? 1
                    : (viewDistance < frame.shadowSplits.z ? 2 : 3));
        ShadowCascadeSample c = getShadowCascade(frame, cascade);
        float4 p = float4(worldPosition, 1.0);
        float4 s = float4(dot(p, c.matrix[0]), dot(p, c.matrix[1]), dot(p, c.matrix[2]), dot(p, c.matrix[3]));
        float3 ndc = s.xyz / max(s.w, 1e-6);
        float2 uv = ndc.xy * 0.5 + 0.5;
        if (all(uv >= 0.0) && all(uv <= 1.0) && ndc.z >= 0.0 && ndc.z <= 1.0)
        {
            float texelWorld = 2.0 * c.extent / max((float)frame.shadowSize, 1.0);
            float stored = sampleTextureLevel(c.slot, SamplerSlot.LinearClamp, uv, 0.0).r;
            visibility = ndc.z >= stored - 1.5 * texelWorld * frame.shadowParams.y ? 1.0 : 0.0;
        }
    }
    if (frame.terrainShadowMap != 0 && visibility > 0.0)
    {
        float4 p = float4(worldPosition, 1.0);
        float4 s = float4(dot(p, frame.terrainShadow0), dot(p, frame.terrainShadow1), dot(p, frame.terrainShadow2),
                          dot(p, frame.terrainShadow3));
        float3 ndc = s.xyz / max(s.w, 1e-6);
        float2 uv = ndc.xy * 0.5 + 0.5;
        if (all(uv >= 0.0) && all(uv <= 1.0) && ndc.z >= 0.0 && ndc.z <= 1.0)
        {
            float stored = sampleTextureLevel(frame.terrainShadowMap, SamplerSlot.LinearClamp, uv, 0.0).r;
            visibility = ndc.z >= stored - frame.terrainShadowBias ? visibility : 0.0;
        }
    }
    return visibility;
}

// Sun shadow cascades (reverse-Z). Four maps: a tight near cascade for close-up texel density and three
// progressively wider cascades out to the configured shadow distance. The filter narrows with distance so the
// far map does not turn into visible dither, and neighbouring cascades overlap across a split to avoid a pop.
// Returns 1 (lit) when shadows are off or the position is beyond the last cascade.
float cascadeShadowFactor(FrameConstants* frame, float3 worldPosition, float3 faceNormal, float3 toSun)
{
    // Debug view 22: skip shadow sampling (cost measurement).
    if (frame.shadowEnabled == 0 || (int)frame.colorizeHsv.w == 22)
        return 1.0;

    float viewDistance = length(worldPosition);
    float split0 = frame.shadowSplits.x;
    float split1 = frame.shadowSplits.y;
    float split2 = frame.shadowSplits.z;
    float split3 = frame.shadowSplits.w;
    if (viewDistance >= split3)
        return 1.0;

    int cascade = viewDistance < split0 ? 0 : (viewDistance < split1 ? 1 : (viewDistance < split2 ? 2 : 3));
    float nolGeometric = saturate(dot(faceNormal, toSun));

    // Stable per-cascade rotation and filter width. The near cascade gets the widest filter (in its smaller
    // texels); distant cascades need less screen-space dither.
    ShadowCascadeSample current = getShadowCascade(frame, cascade);
    float softness = frame.shadowParams.w *
        (cascade == 0 ? 1.0 : (cascade == 1 ? 0.8 : (cascade == 2 ? 0.65 : 0.55)));
    float shadowFactor = sampleShadowCascade(frame, current.matrix, current.slot, current.extent,
        worldPosition, faceNormal, nolGeometric, softness, (float)cascade * 1.1);

    // Blend into the next cascade near each split so the wider filter/texel grid does not pop as the camera
    // crosses a cascade boundary.
    float blend = 0.0;
    if (cascade == 0 && viewDistance > split0 * 0.88)
        blend = smoothstep(split0 * 0.88, split0, viewDistance);
    else if (cascade == 1 && viewDistance > split1 * 0.90)
        blend = smoothstep(split1 * 0.90, split1, viewDistance);
    else if (cascade == 2 && viewDistance > split2 * 0.92)
        blend = smoothstep(split2 * 0.92, split2, viewDistance);

    if (blend > 0.0)
    {
        ShadowCascadeSample next = getShadowCascade(frame, cascade + 1);
        float nextSoftness = frame.shadowParams.w * (cascade == 0 ? 0.8 : (cascade == 1 ? 0.65 : 0.55));
        float nextShadow = sampleShadowCascade(frame, next.matrix, next.slot, next.extent,
            worldPosition, faceNormal, nolGeometric, nextSoftness, (float)(cascade + 1) * 1.1);
        shadowFactor = lerp(shadowFactor, nextShadow, blend);
    }
    return shadowFactor;
}

// Diffuse ambient floor: stock AmbientDiffuse (EnvAmbient.hlsli) samples the environment probe's last mip in the
// normal direction x AmbientDiffuseFactor, so it follows the scene (bright by day, dark at night). The previous
// constant albedo x 0.25 kept terrain and hulls lit at night (3x stock at a dusk view). VULKAN_FLAT_AMBIENT=1
// (backgroundParams.w = 1) restores the constant for comparisons.
float3 ambientFloor(FrameConstants* frame, float3 n)
{
    if (frame.backgroundParams.w > 0.5)
        return 0.25;
    float maxMip = max(frame.skyboxParams.y - 1.0, 0.0);
    return iblColor(*frame, n, maxMip) * frame.skyboxParams.z;
}

// Ray-traced diffuse GI (Scene/RtGi.slang) of the previous frame at this fragment's previous-frame clip position:
// plane-aware bilateral upsampling of the four nearest (quarter / half resolution) texels. A tap counts when its view depth
// matches the depth the fragment's own surface plane would have at the tap (depth gradient from the screen derivatives), so
// taps of another surface (bevel, groove, rail behind) are rejected while taps on the same sloped surface are kept: edges
// of the GI term follow the geometry at full resolution instead of the 4-8 px stair-steps of a depth-threshold bilinear
// (visible as jagged / dashed lines along bevels). Returns the radiance correction to add to the ambient (multiplied by
// albedo by the caller); zero where there is no valid history (off-screen, disocclusion).
float3 sampleRtGi(FrameConstants* frame, float4 previousClip)
{
    // Debug view 72: no GI lookup (cost measurement).
    if (frame->rtGi == 0 || previousClip.w <= 1e-3 || (int)frame->colorizeHsv.w == 72)
        return float3(0.0, 0.0, 0.0);
    float2 uv = previousFrameUv(*frame, previousClip);
    if (any(uv <= 0.0) || any(uv >= 1.0))
        return float3(0.0, 0.0, 0.0);
    uint width, height;
    textures[NonUniformResourceIndex(frame->rtGi)].GetDimensions(width, height);
    float2 p = uv * float2(width, height) - 0.5;
    int2 base = int2(floor(p));
    float2 f = p - floor(p);

    // Depth gradient of this surface per unit of previous-frame uv (from the screen-space derivatives).
    float2 duvdx = ddx(uv);
    float2 duvdy = ddy(uv);
    float determinant = duvdx.x * duvdy.y - duvdx.y * duvdy.x;
    float2 gradient = float2(0.0, 0.0);
    if (abs(determinant) > 1e-14)
    {
        float2 dw = float2(ddx(previousClip.w), ddy(previousClip.w));
        gradient = float2(dw.x * duvdy.y - dw.y * duvdx.y, dw.y * duvdx.x - dw.x * duvdy.x) / determinant;
    }
    float tolerance = 0.012 * previousClip.w + 0.02;

    float3 sum = float3(0.0, 0.0, 0.0);
    float weightSum = 0.0;
    float3 nearestValue = float3(0.0, 0.0, 0.0);
    float nearestError = 1e30;
    [unroll]
    for (int dy = 0; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = 0; dx <= 1; dx++)
        {
            int2 tap = clamp(base + int2(dx, dy), int2(0, 0), int2(width - 1, height - 1));
            float4 t = textures[NonUniformResourceIndex(frame->rtGi)].Load(int3(tap, 0));
            float2 tapUv = (float2(tap) + 0.5) / float2(width, height);
            float expected = previousClip.w + dot(gradient, tapUv - uv);
            float error = abs(t.a - expected);
            float weight = (dx == 0 ? 1.0 - f.x : f.x) * (dy == 0 ? 1.0 - f.y : f.y);
            if (error < tolerance)
            {
                sum += t.rgb * weight;
                weightSum += weight;
            }
            if (t.a > 0.0 && error < nearestError)
            {
                nearestError = error;
                nearestValue = t.rgb;
            }
        }
    }
    if (weightSum > 0.05)
        return sum / weightSum;
    // Every tap is another surface: the plane-nearest one (silhouettes, thin geometry) instead of no GI.
    return nearestError < 4.0 * tolerance ? nearestValue : float3(0.0, 0.0, 0.0);
}

// The planet itself occludes the sun once it is below the local horizon (night side, dusk). Stock gets this from the
// ground in its shadow cascades; beyond the cascades and our terrain map a slope facing a set sun stayed lit.
// Smooth over ~+-2 degrees around the horizon (sun disc + atmospheric bending).
float planetSunOcclusion(FrameConstants* frame, float3 worldPosition, float3 toSun)
{
    float4 planet = frame.planetCenter;
    if (planet.w <= 0.0)
        return 1.0;
    float3 up = normalize(worldPosition - planet.xyz);
    return smoothstep(-0.035, 0.035, dot(up, toSun));
}

// Detail cascades combined with the long-range terrain map.
float sunShadowFactor(FrameConstants* frame, float3 worldPosition, float3 faceNormal, float3 toSun)
{
    if (frame.shadowEnabled == 0 || (int)frame.colorizeHsv.w == 22)
        return 1.0;
    return min(cascadeShadowFactor(frame, worldPosition, faceNormal, toSun),
               terrainShadowFactor(frame, worldPosition, faceNormal));
}

// Light cluster of a camera-relative position (Scene/LightClusters.slang): screen tile from the projection and an
// exponential depth slice. Returns all bits when clustering is off.
uint clusterIndex(FrameConstants* frame, float3 worldPosition)
{
    float4 p = float4(worldPosition, 1.0);
    float4 clip = float4(dot(p, frame.viewProj0), dot(p, frame.viewProj1), dot(p, frame.viewProj2),
                         dot(p, frame.viewProj3));
    float2 ndc = clip.xy / max(abs(clip.w), 1e-4) * sign(clip.w);
    uint3 grid = uint3(frame.clusterGrid.xyz);
    uint2 tile = uint2(clamp(floor((ndc * 0.5 + 0.5) * float2(grid.xy)), float2(0.0), float2(grid.xy) - 1.0));
    float depth = dot(worldPosition, frame.cameraForward.xyz);
    float slice = depth > frame.clusterDepth.x ? log(depth / frame.clusterDepth.x) * frame.clusterDepth.y : 0.0;
    uint s = uint(clamp(slice, 0.0, float(grid.z) - 1.0));
    return (s * grid.y + tile.y) * grid.x + tile.x;
}

// The primary lights (0..63) of the position's cluster.
uint2 clusterLightMask(FrameConstants* frame, float3 worldPosition)
{
    if (frame.lightClusters == nullptr)
        return uint2(0xffffffffu, 0xffffffffu);
    return frame.lightClusters[clusterIndex(frame, worldPosition)];
}

// Dynamic point/spot lights. The game's light component already multiplies intensity into the linear color;
// falloff is the converted polynomial from MyLightComponent. lightMask selects the lights to test (GPU-driven
// draws carry a mask of the lights overlapping their actor; others pass all bits); with clustered lights only the
// lights overlapping this position's cluster are visited (set bits only).
// Spot-light shadow map (Render/Scene/SpotShadowMaps.cs): the map's projection is rebuilt from the light record
// (CreateLookAt(position, position + forward, up), square FOV = 2 acos(apertureCos), near 0.5 m, far = range,
// reverse-Z). Compared in linear depth along the spot axis with a one-texel normal offset; 8 Poisson taps.
static const float SPOT_SHADOW_NEAR = 0.5;
static const float SPOT_SHADOW_SIZE = 1024.0;

float spotShadowFactor(GpuLight light, uint slot, float3 forward, float3 worldPosition, float3 faceNormal)
{
    float3 zAxis = -forward;
    float3 up = light.mask.xyz;
    float3 xAxis = cross(up, zAxis);
    if (dot(xAxis, xAxis) < 1e-8)
        return 1.0;
    xAxis = normalize(xAxis);
    float3 yAxis = cross(zAxis, xAxis);
    float c = clamp(light.params.z, 0.05, 0.9999);
    float tanHalf = sqrt(1.0 - c * c) / c;
    float far = light.positionRange.w;

    float depthAlong = dot(worldPosition - light.positionRange.xyz, forward);
    if (depthAlong <= SPOT_SHADOW_NEAR)
        return 1.0;
    float texelWorld = 2.0 * depthAlong * tanHalf / SPOT_SHADOW_SIZE;
    float3 rel = worldPosition + faceNormal * texelWorld * 1.5 - light.positionRange.xyz;
    depthAlong = max(dot(rel, forward), SPOT_SHADOW_NEAR);
    float2 ndc = float2(dot(rel, xAxis), dot(rel, yAxis)) / (tanHalf * depthAlong);
    float2 uv = ndc * 0.5 + 0.5;
    if (any(uv < 0.0) || any(uv > 1.0) || depthAlong >= far)
        return 1.0;

    float bias = texelWorld * 2.0;
    float radius = 1.5 / SPOT_SHADOW_SIZE;
    float lit = 0.0;
    [unroll]
    for (int j = 0; j < 8; j++)
    {
        float2 offset = SHADOW_DISK[SHADOW_TAP_ORDER[j]] * radius;
        float stored = sampleTextureLevel(slot, SamplerSlot.LinearClamp, uv + offset, 0.0).r;
        // Reverse-Z depth -> distance along the axis: z_ndc = 1 - stored = f / (f - n) * (1 - n / d).
        float zNdc = 1.0 - stored;
        float occluder = stored <= 0.0 ? far : SPOT_SHADOW_NEAR / max(1.0 - zNdc * (far - SPOT_SHADOW_NEAR) / far, 1e-6);
        lit += depthAlong <= occluder + bias ? 1.0 : 0.0;
    }
    return lit / 8.0;
}

// The previous frame's ray-traced light visibility around a pixel: the four bilinear taps (depth-matched) of the 64-bit
// per-light mask; weights are zero for taps that did not match (all zero = no valid mask here). A light's visibility is
// the weighted mean of its bit over the taps, so shadow edges get a one-texel penumbra instead of the 1-bit stair-steps of
// a nearest-texel lookup (thin lamp shadows along bevels read as dashed, jagged lines).
struct RtLightSamples
{
    uint4 bitsA; // taps 0, 1: xy, zw (64 bits each)
    uint4 bitsB; // taps 2, 3
    float4 weights;
};

RtLightSamples noRtLightSamples()
{
    RtLightSamples s;
    s.bitsA = uint4(0xffffffffu);
    s.bitsB = uint4(0xffffffffu);
    s.weights = float4(0.0);
    return s;
}

float rtLightVisibilityOf(RtLightSamples s, uint i)
{
    uint bit = 1u << (i & 31u);
    bool high = i >= 32u;
    float4 b = float4(((high ? s.bitsA.y : s.bitsA.x) & bit) != 0u ? 1.0 : 0.0,
                      ((high ? s.bitsA.w : s.bitsA.z) & bit) != 0u ? 1.0 : 0.0,
                      ((high ? s.bitsB.y : s.bitsB.x) & bit) != 0u ? 1.0 : 0.0,
                      ((high ? s.bitsB.w : s.bitsB.z) & bit) != 0u ? 1.0 : 0.0);
    float sum = s.weights.x + s.weights.y + s.weights.z + s.weights.w;
    return sum > 1e-4 ? dot(b, s.weights) / sum : 1.0;
}

float3 dynamicLights(FrameConstants* frame, float3 worldPosition, float3 n, float3 faceNormal, float3 toCamera,
    float3 albedo, float3 f0, float gloss, float ao, uint2 lightMask)
{
    return dynamicLightsShadowed(frame, worldPosition, n, faceNormal, toCamera, albedo, f0, gloss, ao, lightMask,
        noRtLightSamples(), uint2(0u, 0u));
}

// rtRead: 64-bit mask (bit i = lights[i]): the light's ray-traced visibility in rtSamples is valid (1 lit, 0 blocked, filtered
// over the depth-matched taps); such a light uses it instead of its spot shadow map. Other lights are unshadowed / shadow-mapped.
// clustered = false: test every light in lightMask (positions off screen, e.g. ray-traced reflection hits, map to wrong
// clusters).
float3 dynamicLightsShadowed(FrameConstants* frame, float3 worldPosition, float3 n, float3 faceNormal, float3 toCamera,
    float3 albedo, float3 f0, float gloss, float ao, uint2 lightMask, RtLightSamples rtSamples, uint2 rtRead,
    bool clustered = true)
{
    float3 dynamicLight = 0.0;
    // Debug view 21: skip the dynamic light loop (cost measurement).
    if (frame.lightCount == 0 || (int)frame.colorizeHsv.w == 21)
        return dynamicLight;

    GpuLight* lights = frame.lights;
    LightTests tests = lightTests(frame);
    uint lightCount = min(frame.lightCount, 64u);
    bool hasClusters = clustered && frame.lightClusters != nullptr;
    uint cluster = hasClusters ? clusterIndex(frame, worldPosition) : 0u;
    uint2 mask = hasClusters ? lightMask & frame.lightClusters[cluster] : lightMask;
    // Lights 64..1023 (SceneLights second tier): only through the clusters' second table, without ray-traced visibility.
    // words: which mask words hold lights (0, 1: the primary mask).
    uint words = (mask.x != 0u ? 1u : 0u) | (mask.y != 0u ? 2u : 0u);
    uint* extraWords = (uint*)frame; // always readable: a compiler may load it although no word >= 2 is visited
    if (hasClusters && frame.lightCount > 64u)
    {
        uint3 grid = uint3(frame.clusterGrid.xyz);
        extraWords = (uint*)(frame.lightClusters + grid.x * grid.y * grid.z) + cluster * 32u;
        words |= extraWords[0] & ~3u;
    }
    if (lightCount < 32u)
    {
        mask.x &= (1u << lightCount) - 1u;
        mask.y = 0u;
    }
    else if (lightCount < 64u)
    {
        mask.y &= (1u << (lightCount - 32u)) - 1u;
    }
    float nov = saturate(dot(n, toCamera));
    while (words != 0u)
    {
        uint word = firstbitlow(words);
        words &= words - 1u;
        uint bits = word == 0 ? mask.x : mask.y;
        if (word >= 2u)
            bits = extraWords[word];
        while (bits != 0u)
        {
            uint i = word * 32u + firstbitlow(bits);
            bits &= bits - 1u;
            // Range and cone tests on the packed arrays: most lights of a cluster do not reach this pixel, and the full
            // 80-byte record is five loads through the light pointer.
            float4 positionRange = tests.spheres[i];
            float3 toLight = positionRange.xyz - worldPosition;
            float distanceToLight = length(toLight);
            float range = positionRange.w;
            if (distanceToLight >= range)
                continue;
            float4 cone = tests.cones[i];
            if (cone.w >= -1.0 && -dot(toLight, cone.xyz) < cone.w * distanceToLight)
                continue;
            GpuLight light = lights[i];
            // A point light with an emitter shape (a light block's glowing part: tube / panel): lit from the emitter's
            // point nearest to the surface.
            float emitterUU = dot(light.direction.xyz, light.direction.xyz);
            if (light.params.w <= 0.5 && emitterUU > 1e-8)
            {
                float3 fromCentre = -toLight;
                float3 nearest = light.direction.xyz * clamp(dot(fromCentre, light.direction.xyz) / emitterUU, -1.0, 1.0);
                float emitterVV = dot(light.mask.xyz, light.mask.xyz);
                if (emitterVV > 1e-8)
                    nearest += light.mask.xyz * clamp(dot(fromCentre, light.mask.xyz) / emitterVV, -1.0, 1.0);
                toLight += nearest;
                distanceToLight = max(length(toLight), light.mask.w);
            }

            float3 L = toLight / max(distanceToLight, 1e-4);
            float d = distanceToLight / range;
            float spotMask = 1.0;
            // Ray-traced visibility of this light from the previous frame's mask (Phase 6)?
            uint lightBit = 1u << (i & 31u);
            bool rtTraced = i < 64u && ((i < 32u ? rtRead.x : rtRead.y) & lightBit) != 0u &&
                            (rtSamples.weights.x + rtSamples.weights.y + rtSamples.weights.z + rtSamples.weights.w) > 1e-4;
            if (rtTraced)
            {
                float rtLight = rtLightVisibilityOf(rtSamples, i);
                if (rtLight <= 0.0)
                    continue;
                spotMask = rtLight;
            }
            float dq = d * d;
            float attenuationHard = pow(saturate(1.0 - dq * dq), 3.0);
            float attenuationDiffuse = 1.0 / (1.0 + light.colorFalloff.w * dq);

            if (light.params.w > 0.5)
            {
                // Stock LightSpot.hlsl: clip when -dot(L, direction) < apertureCos.
                float3 spotDirection = light.direction.xyz;
                float directionLength = length(spotDirection);
                if (directionLength < 1e-5)
                    continue;
                float3 forward = spotDirection / directionLength;
                float cosAngle = -dot(L, forward);
                if (cosAngle < light.params.z)
                    continue;
                // Stock LightSpot.hlsl texture mask: ReflectorMask sampled at the surface projected through the
                // spot's view-projection (MyLightComponent: CreateLookAt(position, position + forward, up),
                // square perspective with FOV = 2 * acos(apertureCos)), then ClipspaceToTexture. The mask's dark rim
                // is what makes the cone edge soft.
                uint maskSlot = uint(light.mask.w + 0.5);
                if (maskSlot != 0u)
                {
                    float3 zAxis = -forward;
                    float3 xAxis = normalize(cross(light.mask.xyz, zAxis));
                    float3 yAxis = cross(zAxis, xAxis);
                    float3 rel = -toLight; // surface relative to the light
                    float depthAlong = max(-dot(rel, zAxis), 1e-4);
                    float c = saturate(light.params.z);
                    float invTanHalf = c / max(sqrt(1.0 - c * c), 1e-4); // 1 / tan(acos(c))
                    float2 ndc = float2(dot(rel, xAxis), dot(rel, yAxis)) * invTanHalf / depthAlong;
                    float2 maskUv = float2(ndc.x * 0.5 + 0.5, -ndc.y * 0.5 + 0.5);
                    float maskValue = sampleTextureLevel(maskSlot - 1u, SamplerSlot.LinearClamp, maskUv, 0.0).r;
                    if (maskValue <= 1e-4)
                        continue;
                    spotMask *= maskValue;
                }
                // Shadowed spot (direction.w = shadow map slot + 1).
                uint shadowSlot = uint(light.direction.w + 0.5);
                if (shadowSlot != 0u && !rtTraced)
                {
                    float shadow = spotShadowFactor(light, shadowSlot - 1u, forward, worldPosition, faceNormal);
                    if (shadow <= 0.0)
                        continue;
                    spotMask *= shadow;
                }
            }

            // N.L of the smooth shading normal (stock LightPoint/LightSpot use the G-buffer normal). The flat facet normal
            // (ddx/ddy of the position) made every triangle of a curved low-poly mesh - suit, tanks, rails, conveyors - its own
            // brightness: the blocky look. The facet normal only fades light that arrives from behind the flat facet
            // (soft over ~20 degrees, no hard per-triangle cut-off).
            float nolLight = saturate(dot(n, L)) * smoothstep(-0.35, 0.0, dot(faceNormal, L));
            if (attenuationHard <= 0.0 || nolLight <= 0.0)
                continue;

            float3 halfLight = normalize(L + toCamera);
            float nohLight = saturate(dot(n, halfLight));
            float vohLight = saturate(dot(toCamera, halfLight));
            float lightGloss = saturate(gloss * light.params.x);
            float3 specularLight = specularPhong(nolLight, nohLight, nov, vohLight, f0, lightGloss);

            float3 lightColor = light.colorFalloff.rgb * attenuationHard * spotMask * ao * renderSettings[0].tuning1.y;
            float3 lightDiffuse = albedo * (nolLight / 3.14159265) * light.params.y * attenuationDiffuse * lightColor;
            float3 lightSpecular = specularLight * nolLight * lightColor;
            dynamicLight += lightDiffuse + lightSpecular;
        }
    }
    return dynamicLight;
}

#if defined(RAY_TRACING)
// Phase 6: ray-traced sun visibility (1 = lit, 0 = blocked) against this frame's TLAS (camera-relative instances,
// opaque model geometry). Only compiled into the *Rt shader variants, which are used when the device has
// VK_KHR_ray_query; other GPUs never see the RayQuery capability.
float rayTracedSunVisibility(FrameConstants* frame, float3 position, float3 normal, float3 toSun)
{
    if (frame->tlas == 0)
        return 1.0;
    RayDesc ray;
    // Offset along the face normal, scaled with distance (float precision of camera-relative positions).
    float offset = 0.02 + length(position) * 2e-4;
    ray.Origin = position + normal * offset;
    ray.Direction = toSun;
    ray.TMin = 0.0;
    ray.TMax = 20000.0;
    return rtOccluded(frame, ray) ? 0.0 : 1.0;
}

struct RtVertex // ModelVertex (32 bytes)
{
    float4 position;
    float2 uv;
    uint normal;
    uint tangent;
};

// Alpha test of a non-opaque candidate (alpha-masked parts: leaves, grates): like the shadow pass, alphamask.r >= 0.5.
bool rtAlphaTestHit(FrameConstants* frame, uint geometryBase, uint geometryIndex, uint primitive, float2 barycentrics)
{
    if (frame->rtGeometry == nullptr)
        return true;
    RtGeometry geometry = frame->rtGeometry[geometryBase + geometryIndex];
    if (geometry.alphamask == 0u || geometry.vertices == 0 || geometry.indices == 0)
        return true;
    uint* indices = (uint*)geometry.indices;
    RtVertex* vertices = (RtVertex*)geometry.vertices;
    uint first = geometry.firstIndex + primitive * 3u;
    float2 uv0 = vertices[indices[first]].uv;
    float2 uv1 = vertices[indices[first + 1u]].uv;
    float2 uv2 = vertices[indices[first + 2u]].uv;
    float2 uv = uv0 * (1.0 - barycentrics.x - barycentrics.y) + uv1 * barycentrics.x + uv2 * barycentrics.y;
    return sampleTextureLevel(geometry.alphamask, SamplerSlot.LinearClamp, uv, 0.0).r >= 0.5;
}

// Any-hit shadow query with the alpha test for non-opaque geometry.
bool rtOccluded(FrameConstants* frame, RayDesc ray)
{
    RaytracingAccelerationStructure scene = RaytracingAccelerationStructure(frame->tlas);
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_CLOSEST_HIT_SHADER> query;
    query.TraceRayInline(scene, RAY_FLAG_NONE, 0xFF, ray);
    while (query.Proceed())
    {
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE &&
            rtAlphaTestHit(frame, query.CandidateInstanceID(), query.CandidateGeometryIndex(),
                           query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics()))
            query.CommitNonOpaqueTriangleHit();
    }
    return query.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
}

// rtOccluded for a ray leaving a surface with smooth normal `normal` from `surface` (the unoffset surface point).
// Curved blocks are polygon meshes with smooth vertex normals: where a facet's flat plane turns away from the light but the
// smooth normal still faces it (the shadow terminator, wide on coarse tanks / pipes / rails), the ray starts on the wrong
// side of the facet and hits the surface itself (or the inside of the mesh behind it) - flat dark patches. A first hit that
// lies in the surface's own tangent plane (within the facet sagitta) and close by is that surface, not an occluder: the
// point counts as lit and the smooth normal's N.L fades the light. Real occluders are off the tangent plane.
bool rtOccludedSkipSelf(FrameConstants* frame, RayDesc ray, float3 surface, float3 normal)
{
    RaytracingAccelerationStructure scene = RaytracingAccelerationStructure(frame->tlas);
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_CLOSEST_HIT_SHADER> query;
    query.TraceRayInline(scene, RAY_FLAG_NONE, 0xFF, ray);
    while (query.Proceed())
    {
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE &&
            rtAlphaTestHit(frame, query.CandidateInstanceID(), query.CandidateGeometryIndex(),
                           query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics()))
            query.CommitNonOpaqueTriangleHit();
    }
    if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
        return false;
    float3 hitPoint = ray.Origin + ray.Direction * query.CommittedRayT();
    float3 fromSurface = hitPoint - surface;
    float tolerance = 0.08 + 2e-3 * length(surface);
    return !(abs(dot(fromSurface, normal)) <= tolerance && length(fromSurface) <= 3.0);
}

// Soft ray-traced sun shadow: one ray per pixel toward a random point of the sun disc (angular radius ~0.53 deg,
// widened for a softer penumbra), with interleaved gradient noise rotated by the TAA jitter so TAA averages the
// penumbra over frames. Without TAA (jitter 0) the noise is static per pixel.
float rayTracedSunShadowSoft(FrameConstants* frame, float3 position, float3 normal, float3 toSun, float2 pixel)
{
    float2 seed = pixel + frame->jitter.xy * 4096.0;
    float noiseA = frac(52.9829189 * frac(dot(seed, float2(0.06711056, 0.00583715))));
    float noiseB = frac(52.9829189 * frac(dot(seed + 17.0, float2(0.00583715, 0.06711056))));
    float3 tangent = normalize(abs(toSun.y) < 0.99 ? cross(toSun, float3(0, 1, 0)) : cross(toSun, float3(1, 0, 0)));
    float3 bitangent = cross(toSun, tangent);
    const float sunRadius = 0.012; // radians (sun disc 0.0047; wider for visible soft edges)
    float radius = sunRadius * sqrt(noiseA);
    float angle = noiseB * 6.2831853;
    float3 direction = normalize(toSun + (tangent * cos(angle) + bitangent * sin(angle)) * radius);
    return rayTracedSunVisibility(frame, position, normal, direction);
}

// Ray-traced sun shadow of a forward-shaded surface (1 = lit). Quality (frame->rtShadowQuality): 1 low = only beyond
// the cascades, 2 medium / 3 high = everywhere; 4 = diagnostic (mask only). Medium/High reuse the previous frame's
// per-pixel mask (Scene/RtShadowMask.slang, one ray per visible pixel) at the surface's previous-frame clip position
// (3x3 depth-matched neighbourhood: the TAA jitter moves the tap up to a pixel, and block edges are everywhere).
// No match where last frame had a surface: an overdrawn hidden fragment or new geometry in front - it keeps the
// cascade result for this frame (tracing those made every wave wait for one lane's ray: +9-12 ms at 4K). Only where
// last frame saw sky or nothing (screen edge, first frame) is the ray traced inline.
float rtSunShadow(FrameConstants* frame, float3 position, float4 previousClip, float3 faceNormal, float3 toSun,
    float2 pixel)
{
    RtLightSamples lights;
    return rtSunShadowAndLights(frame, position, previousClip, faceNormal, toSun, pixel, true, lights);
}

// Also returns the ray-traced light visibilities (frame->rtLights bits) from the same matched mask texel
// (1 where there is no match: the light keeps its unshadowed / shadow-map result for that frame).
float rtSunShadowAndLights(FrameConstants* frame, float3 position, float4 previousClip, float3 faceNormal, float3 toSun,
    float2 pixel, bool sunLit, out RtLightSamples lightSamples)
{
    lightSamples = noRtLightSamples();
    lightSamples.weights = float4(0.0);
    if ((int)frame->colorizeHsv.w == 71) // debug view 71: no mask lookup (cost measurement)
        return 1.0;
    uint quality = frame->rtShadowQuality;
    bool skipSun = !sunLit || (quality == 1 && frame->shadowEnabled != 0 && length(position) <= frame->shadowSplits.w);
    float rtShadow = -1.0;
    if (quality >= 2 && frame->rtShadowMask != 0 && previousClip.w > 1e-3)
    {
        float2 previousUv = previousFrameUv(*frame, previousClip);
        if (all(previousUv > 0.0) && all(previousUv < 1.0))
        {
            float tolerance = 0.02 * previousClip.w + 0.05;
            uint maskWidth, maskHeight;
            textures[NonUniformResourceIndex(frame->rtShadowMask)].GetDimensions(maskWidth, maskHeight);
            // Bilinear, depth-matched taps (sun and the per-light bits): a soft one-texel edge that follows the
            // surface. (Before 2026-12-17 a 3x3 nearest-depth search always overwrote this, so the half-resolution
            // mask was point-sampled: 2 px stair-steps at 4K that jumped with the TAA jitter.)
            float2 texel = previousUv * float2(maskWidth, maskHeight) - 0.5;
            int2 base = int2(floor(texel));
            float2 fraction = texel - float2(base);
            float4 bilinear = float4((1.0 - fraction.x) * (1.0 - fraction.y), fraction.x * (1.0 - fraction.y),
                                     (1.0 - fraction.x) * fraction.y, fraction.x * fraction.y);
            float sunSum = 0.0;
            float sunWeight = 0.0;
            [unroll]
            for (int t = 0; t < 4; t++)
            {
                int2 tapPixel = clamp(base + int2(t & 1, t >> 1), int2(0, 0), int2(maskWidth - 1, maskHeight - 1));
                float2 m = textures[NonUniformResourceIndex(frame->rtShadowMask)].Load(int3(tapPixel, 0)).rg;
                float weight = abs(m.g - previousClip.w) < tolerance ? bilinear[t] : 0.0;
                if (frame->rtLightMask != 0)
                {
                    uint4 bits = uint4(round(textures[NonUniformResourceIndex(frame->rtLightMask)].Load(int3(tapPixel, 0)) * 65535.0));
                    uint2 packed = uint2(bits.x | (bits.y << 16), bits.z | (bits.w << 16));
                    if (t == 0) lightSamples.bitsA.xy = packed;
                    else if (t == 1) lightSamples.bitsA.zw = packed;
                    else if (t == 2) lightSamples.bitsB.xy = packed;
                    else lightSamples.bitsB.zw = packed;
                    lightSamples.weights[t] = weight;
                }
                float sunTap = m.r >= 0.0 ? weight : 0.0; // < 0: a face turned away from the sun, nothing was traced there
                sunSum += m.r * sunTap;
                sunWeight += sunTap;
            }
            if (sunWeight > 1e-4)
                rtShadow = sunSum / sunWeight;
            else
            {
                // No bilinear tap on this surface (thin geometry, silhouettes, jitter): the depth-nearest texel of
                // the 3x3 neighbourhood, first with the normal tolerance, then a 4x looser one, so far silhouettes
                // beyond the cascades do not flash lit for a frame.
                int2 center = int2(previousUv * float2(maskWidth, maskHeight));
                float bestError = 4.0 * tolerance;
                float nearestDepth = 0.0;
                [unroll]
                for (int dy = -1; dy <= 1; dy++)
                {
                    [unroll]
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int2 tap = clamp(center + int2(dx, dy), int2(0, 0), int2(maskWidth - 1, maskHeight - 1));
                        float2 m = textures[NonUniformResourceIndex(frame->rtShadowMask)].Load(int3(tap, 0)).rg;
                        float error = abs(m.g - previousClip.w);
                        if (error < bestError && m.r >= 0.0)
                        {
                            bestError = error;
                            rtShadow = m.r;
                        }
                        nearestDepth = max(nearestDepth, m.g);
                    }
                }
                if (rtShadow < 0.0 && nearestDepth > 0.0)
                    rtShadow = 1.0;
            }
        }
    }
    if (skipSun)
        return 1.0;
    if (rtShadow < 0.0 && quality == 4)
        rtShadow = 1.0;
    if (rtShadow < 0.0)
        rtShadow = quality == 3
            ? rayTracedSunShadowSoft(frame, position, faceNormal, toSun, pixel)
            : rayTracedSunVisibility(frame, position, faceNormal, toSun);
    return rtShadow;
}
#endif
