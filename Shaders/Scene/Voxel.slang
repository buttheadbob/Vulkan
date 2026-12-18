// Voxel/planet rendering: a port of the stock triplanar voxel material path
// (Content/Shaders/Geometry/Materials/TriplanarSingle|TriplanarMulti and Geometry/TriplanarSampling.hlsli,
// high-quality branch): per-vertex material blending between the three materials of a multi-material
// triangle, distance-tiered tiling with near/far crossfades and far texture sets, the stock anti-tiling
// offset lookup, triplanar normal mapping and the per-vertex colour shift.

import Common.Bindless;
import Common.Environment;
import Common.Lighting;

// 24 bytes: VRage MyVertexFormatVoxelPosition (float3 position + R8G8B8A8_SInt material) and
// MyVertexFormatVoxelNormal (R16G16_UInt normal + R8G8B8A8_SInt colour shift).
struct VoxelVertex
{
    [[vk::location(0)]] float3 position;
    [[vk::location(1)]] uint material;
    [[vk::location(2)]] uint packedNormal;
    [[vk::location(3)]] uint colorShift;
};

// Stock TilingSetup (TriplanarMaterialConstants.hlsli). tilingScale is already 1/TilingScale, as stock
// MyVoxelMaterials stores it.
struct TilingSetup
{
    float4 distanceAndScale; // x initial scale, y initial distance, z scale multiplier, w distance multiplier
    float3 far1;             // x scale, y switch distance, z texture set
    float tilingScale;
    float3 far2;
    float pad1;
    float3 far3;
    float extensionDetailScale;
};

// Must match VoxelPass.VoxelMaterialGpu (152 bytes; the order keeps scalar and std430 offsets equal).
struct VoxelMaterial
{
    TilingSetup tiling;
    float3 colorFar3;
    uint flags;          // 1: near ColorMetal ready, 2: NormalGloss, 4: Extensions
    uint slots[18];      // per texture set (near, far1, far2): cmXZnY, cmY, ngXZnY, ngY, extXZnY, extY
};

// GPU-driven draws (Scene/VoxelCull.slang): per-draw cell matrix and offsets, indexed by drawBase + SV_DrawIndex.
// Must match VoxelPass.VoxelDrawData (80 bytes).
struct VoxelDrawData
{
    float4 world0;
    float4 world1;
    float4 world2;
    float4 voxelOffsetScale;
    uint multiMaterial;
    uint lightMaskLow;  // dynamic lights overlapping the cell (Scene/VoxelCull.slang)
    uint lightMaskHigh;
    uint spherizeSlot;  // 1-based index into push.spherize (0: not spherized)
};

// Must match VoxelPass.PushConstants. drawData != null: indirect mode (world/offset/scale/multiMaterial come from
// drawData[drawBase + SV_DrawIndex]); otherwise the per-draw fields below are used.
struct PushConstants
{
    FrameConstants* frame;
    VoxelMaterial* materials;
    VoxelDrawData* drawData;
    float4 world0;
    float4 world1;
    float4 world2;
    float4 world3;
    uint multiMaterial;
    uint drawBase;
    float3 voxelOffset;
    float voxelScale;
    float4* spherize;   // per spherized actor: xyz camera-relative planet centre, w radius (stock spherizeCenter/spherizeTo)
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

static const float PI = 3.14159265359;
// Stock high quality: TILING_MULTIPLIER and NEARFAR_TRANSITION_LENGTH.
static const float4 TilingMultiplier = float4(2.0, 2.0, 2.0, 4.0);
static const float NearFarTransition = 0.75;

struct VertexOutput
{
    float4 position : SV_Position;
    float3 normal : TEXCOORD0;
    float3 worldPosition : TEXCOORD1;
    float3 texCoord : TEXCOORD2;
    float3 localNormal : TEXCOORD3;
    nointerpolation uint3 materials : TEXCOORD4;
    float3 materialWeights : TEXCOORD5;
    nointerpolation float3 colorShift : TEXCOORD6;
    nointerpolation float3 voxelOffset : TEXCOORD7; // cell offset for the far texture scales
    nointerpolation uint drawSlot : TEXCOORD8;      // indirect mode: drawData index (rotation for normals)
};

// VF_Packer.PackNormal / stock unpack_normal (same packing as the model normal stream).
float3 unpackNormal(uint packed)
{
    uint2 p = uint2(packed & 0xFFFF, packed >> 16);
    float zsign = -1.0;
    if (p.x > 32767)
    {
        zsign = 1.0;
        p.x &= 0x7FFF;
    }
    float2 xy = float2(p) / 32767.0;
    xy = 2.0 * xy - 1.0;
    return float3(xy, zsign * sqrt(saturate(1.0 - dot(xy, xy))));
}

int signedByte(uint packed, uint index)
{
    return int(packed << (24u - index * 8u)) >> 24;
}

// Stock unpack_color_shift_hsv: hue in degrees over two bytes, saturation/value in percent.
float3 unpackColorShift(uint packed)
{
    int hue = (signedByte(packed, 3) << 8) | (signedByte(packed, 2) & 0xFF);
    return float3(hue / 360.0, signedByte(packed, 1) / 100.0, signedByte(packed, 0) / 100.0);
}

[shader("vertex")]
VertexOutput vertexMain(VoxelVertex vertex, uint drawIndex : SV_DrawIndex)
{
    float4 position = float4(vertex.position, 1.0);
    float3 normal = unpackNormal(vertex.packedNormal);

    float4 world0 = push.world0;
    float4 world1 = push.world1;
    float4 world2 = push.world2;
    float3 voxelOffset = push.voxelOffset;
    float voxelScale = push.voxelScale;
    uint multiMaterial = push.multiMaterial;
    uint spherizeSlot = 0;
    if (push.drawData != nullptr)
    {
        VoxelDrawData draw = push.drawData[push.drawBase + drawIndex];
        world0 = draw.world0;
        world1 = draw.world1;
        world2 = draw.world2;
        voxelOffset = draw.voxelOffsetScale.xyz;
        voxelScale = draw.voxelOffsetScale.w;
        multiMaterial = draw.multiMaterial;
        spherizeSlot = draw.spherizeSlot;
    }

    // Camera-relative row-vector convention, matching Model.slang.
    float4 worldPosition = float4(dot(position, world0),
                                  dot(position, world1),
                                  dot(position, world2),
                                  1.0);
    // Stock "spherical effect for planet from the distance" (Geometry/VertexTemplateBase.hlsli): beyond 30 km from the
    // camera the vertices are pulled towards the sphere of the planet radius, by up to 80 % at 80 km, which folds the far
    // clipmap LODs (cube-shaped cells reaching far outside the planet) onto its surface.
    if (spherizeSlot != 0 && push.spherize != nullptr)
    {
        float4 massive = push.spherize[spherizeSlot - 1];
        if (massive.w > 0.0)
        {
            float3 fromCenter = worldPosition.xyz - massive.xyz;
            float3 fullSphere = normalize(fromCenter) * massive.w;
            float spherizeScale = clamp((length(worldPosition.xyz) - 30000.0) / 50000.0, 0.0, 0.8);
            if ((int)push.frame.colorizeHsv.w == 51)
                spherizeScale = 1.0; // debug view 51 (test): full pull onto the sphere
            worldPosition.xyz = lerp(worldPosition.xyz, massive.xyz + fullSphere, spherizeScale);
        }
    }
    float4 clip = float4(dot(worldPosition, push.frame.viewProj0),
                         dot(worldPosition, push.frame.viewProj1),
                         dot(worldPosition, push.frame.viewProj2),
                         dot(worldPosition, push.frame.viewProj3));
    // world0..2 are the columns of the row-vector world matrix (positions use dot(p, worldN)), so the
    // matching direction transform is mul(v, transpose(rows)).
    float3x3 worldRotation = transpose(float3x3(world0.xyz, world1.xyz, world2.xyz));

    VertexOutput output;
    output.position = clip;
    output.normal = normalize(mul(normal, worldRotation));
    output.worldPosition = worldPosition.xyz;
    // Stock position_scaled_untranslated: the cell offset is NOT added here ("translation causes artifacts"): on a
    // planet it is tens of kilometres and float precision would snap the near textures into blocks. The fragment
    // shader adds it only for the far texture scales (stock TriplanarSampling voxel_offset/pixelizationMultiplier).
    output.texCoord = vertex.position * voxelScale;
    output.voxelOffset = voxelOffset;
    output.drawSlot = push.drawBase + drawIndex;
    output.localNormal = normal;

    // Material bytes x/y/z are the material indices (stock triplanar_mat_info). Multi-material parts
    // blend them by the interpolated one-hot weight of byte w (stock unpack_voxel_weights); single-
    // material parts use x.
    output.materials = uint3(vertex.material & 0xFF, (vertex.material >> 8) & 0xFF, (vertex.material >> 16) & 0xFF);
    int corner = signedByte(vertex.material, 3);
    output.materialWeights = multiMaterial != 0
        ? float3(corner <= 0 ? 1.0 : 0.0, corner == 1 ? 1.0 : 0.0, corner >= 2 ? 1.0 : 0.0)
        : float3(1.0, 0.0, 0.0);
    output.colorShift = unpackColorShift(vertex.colorShift);
    return output;
}

// The main scene uses three HDR attachments; voxels write the same normal/gloss and F0/AO
// channels as opaque models so screen-space reflections and the composite keep working.
struct FragmentOutput
{
    float4 color : SV_Target0;
    float4 gbuffer : SV_Target1;
    float4 gbuffer2 : SV_Target2;
};

// Blend weights below this cannot change an 8-bit texture value: such axes, taps and materials are not sampled.
static const float MinWeight = 1.0 / 256.0;

// Stock GetTriplanarWeights (high quality: no TRIPLANAR_STEEP_WEIGHTS), without the axes that do not matter. On a planet
// the ground normal is the same over kilometres: where one component is just above 0.55, the stock weights sampled a second
// axis for a weight of 1e-9 on every pixel.
float3 triplanarWeights(float3 n)
{
    float3 w = saturate(abs(n) - 0.55);
    w *= w;
    w *= w;
    w /= max(dot(w, 1.0), 1e-6);
    w = select(w < MinWeight, float3(0.0), w);
    return w / max(dot(w, 1.0), 1e-6);
}

struct Triplanar
{
    float3 n;
    float3 weights;
    float3 dpxPerp;
    float3 dpyPerp;
    float2 ddxUv[3];
    float2 ddyUv[3];
    float3 texCoord;
    float3 voxelOffset;
    float distance;
};

struct TriplanarSample
{
    float4 cm;
    float4 ng;
    float4 ext;
};

// Stand-in for the stock 64x64 random R8 texture (bilinear), sampled at the same rate.
float hash2(int2 p)
{
    uint h = uint(p.x & 63) * 73856093u ^ uint(p.y & 63) * 19349663u;
    h ^= h >> 13;
    h *= 0x5bd1e995u;
    h ^= h >> 15;
    return float(h & 0xFFFFu) / 65535.0;
}

float randomTexture(float2 uv)
{
    float2 p = uv * 64.0 - 0.5;
    int2 i = int2(floor(p));
    float2 f = p - floor(p);
    float a = hash2(i);
    float b = hash2(i + int2(1, 0));
    float c = hash2(i + int2(0, 1));
    float d = hash2(i + int2(1, 1));
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

// Stock SampleTiled: two taps at random-offset coordinates blended by a low-frequency random value,
// which hides the texture repetition. The taps depend only on the coordinates, so they are computed once per
// projection axis and shared by the colour, normal and extension textures; a tap whose blend weight does not matter
// is not sampled (~40 % of pixels need one tap).
struct TiledTaps
{
    float2 uvA;
    float2 uvB;
    float blend;
    float2 ddxUv;
    float2 ddyUv;
};

TiledTaps tiledTaps(float2 uv, float2 ddxUv, float2 ddyUv, float tilingScale)
{
    float k = randomTexture(uv * tilingScale);
    float l = k * 8.0;
    float i = floor(l);
    float f = l - i;
    TiledTaps taps;
    taps.uvA = uv + 0.4 * sin(float2(3.0, 7.0) * i);
    taps.uvB = uv + 0.4 * sin(float2(3.0, 7.0) * (i + 1.0));
    taps.blend = smoothstep(0.2, 0.8, f);
    taps.ddxUv = ddxUv;
    taps.ddyUv = ddyUv;
    return taps;
}

float4 sampleTaps(uint slot, TiledTaps taps)
{
    if (taps.blend <= MinWeight)
        return sampleTextureGrad(slot, SamplerSlot.AnisotropicWrap, taps.uvA, taps.ddxUv, taps.ddyUv);
    if (taps.blend >= 1.0 - MinWeight)
        return sampleTextureGrad(slot, SamplerSlot.AnisotropicWrap, taps.uvB, taps.ddxUv, taps.ddyUv);
    float4 a = sampleTextureGrad(slot, SamplerSlot.AnisotropicWrap, taps.uvA, taps.ddxUv, taps.ddyUv);
    float4 b = sampleTextureGrad(slot, SamplerSlot.AnisotropicWrap, taps.uvB, taps.ddxUv, taps.ddyUv);
    return lerp(a, b, taps.blend);
}

// Stock SampleTriplanarGrad for the colour/metal, normal/gloss and extension textures of one texture set
// (slots: cmXZnY, cmY, ngXZnY, ngY, extXZnY, extY); colour is skipped when the far-3 flat colour is used.
void sampleTriplanarSet(VoxelMaterial material, uint set, bool withColor, float3 texCoord, Triplanar t, float scale,
                        float tilingScale, inout float4 cm, out float4 ng, out float4 ext)
{
    float4 cmSum = 0.0;
    float4 ngSum = 0.0;
    float4 extSum = 0.0;
    [unroll]
    for (uint axis = 0; axis < 3; axis++)
    {
        float weight = t.weights[axis];
        if (weight <= 0.0)
            continue;
        float2 uv = axis == 0 ? texCoord.zy : (axis == 1 ? texCoord.xz : texCoord.xy);
        TiledTaps taps = tiledTaps(uv, t.ddxUv[axis] * scale, t.ddyUv[axis] * scale, tilingScale);
        uint pick = axis == 1 ? 1u : 0u; // the Y projection has its own textures
        if (withColor)
            cmSum += weight * sampleTaps(material.slots[set + 0 + pick], taps);
        ngSum += weight * sampleTaps(material.slots[set + 2 + pick], taps);
        extSum += weight * sampleTaps(material.slots[set + 4 + pick], taps);
    }
    if (withColor)
        cm = saturate(cmSum);
    ng = ngSum;
    ext = extSum;
}

// Texture set and scale of one distance step (stock SampleTriplanarDistance): far texture sets replace the near set
// beyond their switch distance; beyond Far3 the colour is the flat Far3Color.
struct DistanceStep
{
    float scale;
    int textureIndex;
};

DistanceStep distanceStep(TilingSetup tiling, float scale, float distance)
{
    int textureIndex = 0;
    if (tiling.far1.y > 0.0 && distance >= tiling.far1.y)
    {
        scale = tiling.far1.x;
        textureIndex = int(tiling.far1.z);
    }
    if (tiling.far2.y > 0.0 && distance >= tiling.far2.y)
    {
        scale = tiling.far2.x;
        textureIndex = int(tiling.far2.z);
    }
    if (tiling.far3.y > 0.0 && distance >= tiling.far3.y)
    {
        scale = tiling.far3.x;
        textureIndex = int(tiling.far3.z);
    }
    DistanceStep result;
    result.scale = scale;
    result.textureIndex = textureIndex;
    return result;
}

TriplanarSample sampleDistance(VoxelMaterial material, Triplanar t, DistanceStep step, float3 offset)
{
    float scale = 1.0 / max(step.scale, 1e-4);
    uint set = uint(clamp(step.textureIndex, 0, 2)) * 6u;
    float3 texCoord = (t.texCoord + offset) * scale;

    TriplanarSample output;
    output.cm = float4(material.colorFar3, 0.0);
    sampleTriplanarSet(material, set, step.textureIndex < 3, texCoord, t, scale, material.tiling.tilingScale, output.cm,
        output.ng, output.ext);
    return output;
}

// Stock SampleTriplanar with GetNearestDistanceAndScaleLoop: the texture scale steps up with distance and
// the last 75% of each step crossfades into the next.
TriplanarSample sampleMaterial(VoxelMaterial material, Triplanar t)
{
    float4 settings = material.tiling.distanceAndScale * TilingMultiplier;
    float nearDistance = 0.0;
    float nearScale = settings.x;
    float farDistance = settings.y;
    float farScale = settings.z;
    for (int counter = 0; farDistance < t.distance && counter <= 16; counter++)
    {
        nearDistance = farDistance;
        nearScale = farScale;
        farDistance *= settings.w;
        farScale *= settings.z;
    }

    float weight = saturate(((t.distance - nearDistance) / max(farDistance - nearDistance, 1e-4) -
                             (1.0 - NearFarTransition)) / NearFarTransition);
    // Stock: the first (nearest) scale samples cell-local coordinates (full precision; seams between cells are
    // invisible at that tiling), every farther scale adds the cell offset so tiling continues across cells.
    bool firstStep = t.distance < settings.y;
    float3 nearOffset = firstStep ? float3(0.0) : t.voxelOffset;
    float3 farOffset = t.voxelOffset;
    DistanceStep nearStep = distanceStep(material.tiling, nearScale, nearDistance);
    DistanceStep farStep = distanceStep(material.tiling, farScale, farDistance);
    // Past a far switch distance both steps often use the same far set, whose scale is fixed: one sample is the result.
    bool sameStep = !firstStep && nearStep.textureIndex == farStep.textureIndex && nearStep.scale == farStep.scale;
    if (weight <= 0.005 || sameStep)
        return sampleDistance(material, t, nearStep, nearOffset);
    if (weight >= 0.995)
        return sampleDistance(material, t, farStep, farOffset);

    TriplanarSample nearSample = sampleDistance(material, t, nearStep, nearOffset);
    TriplanarSample farSample = sampleDistance(material, t, farStep, farOffset);
    TriplanarSample output;
    output.cm = lerp(nearSample.cm, farSample.cm, weight);
    output.ng = lerp(nearSample.ng, farSample.ng, weight);
    output.ext = lerp(nearSample.ext, farSample.ext, weight);
    return output;
}

float3x3 triplanarTangentSpace(Triplanar t, int index)
{
    float3 T = t.dpyPerp * t.ddxUv[index].x + t.dpxPerp * t.ddyUv[index].x;
    float3 B = t.dpyPerp * t.ddxUv[index].y + t.dpxPerp * t.ddyUv[index].y;
    float invMax = rsqrt(max(max(dot(T, T), dot(B, B)), 1e-20));
    return float3x3(T * invMax, B * invMax, t.n);
}

float3 rgbToHsv(float3 c)
{
    float4 k = float4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
    float4 p = c.g < c.b ? float4(c.bg, k.wz) : float4(c.gb, k.xy);
    float4 q = c.r < p.x ? float4(p.xyw, c.r) : float4(c.r, p.yzx);
    float d = q.x - min(q.w, q.y);
    float e = 1.0e-10;
    return float3(abs(q.z + (q.w - q.y) / (6.0 * d + e)), d / (q.x + e), q.x);
}

float3 hsvToRgb(float3 c)
{
    float3 p = abs(frac(c.xxx + float3(1.0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0 - 3.0);
    return c.z * lerp(float3(1.0), saturate(p - 1.0), c.y);
}

// Stock Math/Color.hlsli ColorShift (rate 1 for voxels).
float3 colorShift(float3 rgb, float3 shift)
{
    float3 hsv = rgbToHsv(rgb) + shift;
    hsv.x = hsv.x % 1.0;
    if (hsv.x < 0.0)
        hsv.x += 1.0;
    hsv.yz = saturate(hsv.yz);
    return hsvToRgb(hsv);
}

[shader("fragment")]
FragmentOutput fragmentScene(VertexOutput input)
{
    FrameConstants frame = *push.frame;
    // Debug view 20 (VULKAN_DEBUG_VIEW=20): flat output before any texture/lighting work, to measure how much of the
    // voxel pass is fragment shading (same as Model.slang).
    if ((int)frame.colorizeHsv.w == 20)
    {
        FragmentOutput flat;
        flat.color = float4(0.3, 0.3, 0.3, 1.0);
        flat.gbuffer = float4(normalize(input.normal) * 0.5 + 0.5, 0.5);
        flat.gbuffer2 = 0.0;
        return flat;
    }

    Triplanar t;
    t.n = normalize(input.localNormal);
    t.weights = saturate(triplanarWeights(t.n));
    t.distance = length(input.worldPosition);
    t.texCoord = input.texCoord;
    t.voxelOffset = input.voxelOffset;
    // Stock uses world-space position derivatives with the object-space normal; texCoord is the
    // voxel-map-space position, which keeps both in the same space (planets are unrotated anyway).
    float3 dpx = ddx(input.texCoord);
    float3 dpy = ddy(input.texCoord);
    t.dpxPerp = cross(t.n, dpx);
    t.dpyPerp = cross(dpy, t.n);
    t.ddxUv[0] = ddx(input.texCoord.zy);
    t.ddyUv[0] = ddy(input.texCoord.zy);
    t.ddxUv[1] = ddx(input.texCoord.xz);
    t.ddyUv[1] = ddy(input.texCoord.xz);
    t.ddxUv[2] = ddx(input.texCoord.xy);
    t.ddyUv[2] = ddy(input.texCoord.xy);

    // Stock TriplanarMulti (non-dithered): weighted sum of up to three materials.
    float4 cm = 0.0;
    float4 ng = 0.0;
    float4 ext = 0.0;
    uint flags = 0xFFFFFFFFu;
    float3 far3 = 0.0;
    float total = 0.0;
    [unroll]
    for (int m = 0; m < 3; m++)
    {
        float w = input.materialWeights[m];
        if (w < MinWeight || (int)frame.colorizeHsv.w == 73) // debug view 73: no terrain textures (cost measurement)
            continue;
        VoxelMaterial material = push.materials[min(input.materials[m], 255u)];
        TriplanarSample s = sampleMaterial(material, t);
        cm += s.cm * w;
        ng += s.ng * w;
        ext += s.ext * w;
        flags &= material.flags;
        far3 += material.colorFar3 * w;
        total += w;
    }
    float inverseTotal = 1.0 / max(total, 1e-4);
    cm *= inverseTotal;
    ng *= inverseTotal;
    ext *= inverseTotal;
    far3 *= inverseTotal;

    // Textures load asynchronously; until the near set is ready use the material's far colour, flat.
    if ((flags & 1u) == 0)
        cm = float4(far3, 0.0);
    if ((flags & 2u) == 0)
        ng = float4(0.5, 0.5, 1.0, 0.15);
    if ((flags & 4u) == 0)
        ext = float4(1.0, 0.0, 0.0, 0.0);

    // Stock FeedOutputTriplanar: decode the tangent-space normal per projection axis.
    float3 tangentNormal = ng.xyz * 2.0 - 1.0;
    tangentNormal.x = -tangentNormal.x;
    float3 localNormal = mul(tangentNormal, triplanarTangentSpace(t, 0)) * t.weights.x +
                         mul(tangentNormal, triplanarTangentSpace(t, 1)) * t.weights.y +
                         mul(tangentNormal, triplanarTangentSpace(t, 2)) * t.weights.z;
    float3 r0 = push.world0.xyz;
    float3 r1 = push.world1.xyz;
    float3 r2 = push.world2.xyz;
    if (push.drawData != nullptr)
    {
        VoxelDrawData draw = push.drawData[input.drawSlot];
        r0 = draw.world0.xyz;
        r1 = draw.world1.xyz;
        r2 = draw.world2.xyz;
    }
    float3x3 worldRotation = transpose(float3x3(r0, r1, r2));
    float3 n = normalize(mul(localNormal, worldRotation));
    if (any(isnan(n)))
        n = normalize(input.normal);

    float3 base = colorShift(saturate(cm.rgb), input.colorShift);
    float gloss = saturate(ng.a);
    float ao = saturate(ext.r);
    float metalness = saturate(cm.a);

    // Rain wetness: exposed terrain darkens and its gloss rises (the deferred reflections use it).
    float wet = surfaceWetness(frame, input.worldPosition, n);
    if (wet > 0.0)
    {
        base *= lerp(1.0, 0.55, wet);
        gloss = lerp(gloss, max(gloss, 0.85), wet);
    }

    // Same lighting as opaque models (Scene/Model.slang): stock diffuse/specular factors, cascaded sun shadows,
    // dynamic lights and the forward ambient floor. (The old voxel path used a Lambert-only sun scaled by 0.18.)
    float3 albedo = base * (1.0 - metalness);
    float3 f0 = lerp(0.04, base, metalness);
    float3 toCamera = normalize(-input.worldPosition);
    float3 toSun = -normalize(frame.sunDirection.xyz);
    float3 sunBase = frame.sunColor.rgb * renderSettings[0].tuning0.x;
    float3 sunColor = sunBase * frame.sunDirection.w;
    float3 sunSpecularColor = sunBase * frame.sunSpecularColor.rgb * frame.sunColor.w;
    float3 geometricNormal = normalize(input.normal);
    float nol = saturate(dot(n, toSun)) * (dot(geometricNormal, toSun) > -0.05 ? 1.0 : 0.0);
    float3 halfVector = normalize(toSun + toCamera);
    float noh = saturate(dot(n, halfVector));
    float voh = saturate(dot(toCamera, halfVector));
    float nov = saturate(dot(n, toCamera));
    float3 specular = specularPhong(nol, noh, nov, voh, f0, gloss);
    float3 direct = albedo * (nol / PI) * sunColor + specular * nol * renderSettings[0].tuning0.z * sunSpecularColor;

    float terrainPlanetOcclusion = planetSunOcclusion(push.frame, input.worldPosition, toSun);
    float shadowFactor;
    float terrainSun;
    RtLightSamples rtLightVisibility = noRtLightSamples();
    uint2 rtLightChannels = uint2(0u, 0u);
#if defined(RAY_TRACING)
    // Ray-traced shadows on terrain (ships, blocks and terrain casting; sun and dynamic-light channels),
    // Common/Lighting.slang. Terrain is static: its previous-frame position is the current camera-relative one plus the
    // camera delta.
    float4 previous = float4(input.worldPosition + frame.cameraDelta.xyz, 1.0);
    float4 previousClip = float4(dot(previous, frame.prevViewProj0), dot(previous, frame.prevViewProj1),
                                 dot(previous, frame.prevViewProj2), dot(previous, frame.prevViewProj3));
    if (frame.tlas != 0 && frame.rtShadowQuality >= 2)
    {
        // Medium/High, as Scene/Model.slang: the mask first, the cascades and the terrain map only where the mask leaves
        // the sun visible and the surface faces it.
        bool sunLit = nol > 0.0 && terrainPlanetOcclusion > 0.0;
        float rtShadow = rtSunShadowAndLights(push.frame, input.worldPosition, previousClip, geometricNormal, toSun,
                                              input.position.xy, sunLit, rtLightVisibility);
        float cascade = sunLit && rtShadow > 0.01
            ? sunShadowFactor(push.frame, input.worldPosition, geometricNormal, toSun)
            : (sunLit ? 1.0 : 0.0);
        shadowFactor = min(cascade, rtShadow);
        terrainSun = min(lerp(1.0, cascade, saturate(frame.shadowParams.x)), rtShadow);
        rtLightChannels = frame.rtLights.xy;
    }
    else
#endif
    {
        shadowFactor = sunShadowFactor(push.frame, input.worldPosition, geometricNormal, toSun);
        terrainSun = lerp(1.0, shadowFactor, saturate(frame.shadowParams.x));
#if defined(RAY_TRACING)
        if (frame.tlas != 0 && frame.rtShadowQuality != 0)
        {
            bool sunLit = nol > 0.0 && terrainPlanetOcclusion > 0.0 && terrainSun > 0.01;
            terrainSun = min(terrainSun, rtSunShadowAndLights(push.frame, input.worldPosition, previousClip,
                                                              geometricNormal, toSun, input.position.xy, sunLit,
                                                              rtLightVisibility));
            rtLightChannels = frame.rtLights.xy;
        }
#endif
    }
    // Stock lightAO (see Scene/Model.slang): the material AO also scales the direct sun (AODirLight = 1).
    direct *= terrainSun * terrainPlanetOcclusion * ((int)frame.colorizeHsv.w == 54 ? 1.0 : saturate(ao));
    // GPU-driven draws carry the lights overlapping the cell; CPU-path draws (probe, sky map) test all.
    uint2 lightMask = uint2(0xffffffffu, 0xffffffffu);
    if (push.drawData != nullptr)
        lightMask = uint2(push.drawData[input.drawSlot].lightMaskLow, push.drawData[input.drawSlot].lightMaskHigh);
    direct += dynamicLightsShadowed(push.frame, input.worldPosition, n, geometricNormal, toCamera, albedo, f0, gloss, ao,
        lightMask, rtLightVisibility, rtLightChannels);

    float3 ambient = albedo * frame.ambientColor.rgb * frame.ambientColor.w * renderSettings[0].tuning0.y * ao;
    ambient += albedo * renderSettings[0].tuning0.y * ambientFloor(push.frame, n);
#if defined(RAY_TRACING)
    // Ray-traced GI (Scene/RtGi.slang, previous frame; terrain is static, so its previous-frame position is the current
    // camera-relative one plus the camera delta): bounce/emissive light from ships and blocks, as in Scene/Model.slang.
    if (frame.rtGi != 0)
    {
        float3 gi = sampleRtGi(push.frame, previousClip) * frame.rtGiStrength;
        ambient = max(ambient + albedo * gi, ambient * 0.25);
    }
#endif
    float3 emissive = albedo * ext.g * frame.emissiveScale * renderSettings[0].tuning1.x;
    float3 color = direct + ambient + emissive;

    // Debug view 6: sun shadow factor (same as the model view).
    if ((int)frame.colorizeHsv.w == 6)
        color = shadowFactor.xxx;
    // Debug view 48: unlit terrain albedo (compare with the foliage albedo, view 48 in Scene/Foliage.slang).
    if ((int)frame.colorizeHsv.w == 48)
        color = albedo;

    // Debug view 52: cell LOD as a colour (indirect draws only), to find which LOD draws stray geometry.
    if ((int)frame.colorizeHsv.w == 52 && push.drawData != nullptr)
    {
        float lod = log2(max(push.drawData[input.drawSlot].voxelOffsetScale.w, 1.0));
        float3 palette[11] = { float3(1,0,0), float3(1,0.5,0), float3(1,1,0), float3(0.5,1,0), float3(0,1,0), float3(0,1,0.5),
                               float3(0,1,1), float3(0,0.5,1), float3(0,0,1), float3(0.5,0,1), float3(1,0,1) };
        color = palette[clamp(int(lod + 0.5), 0, 10)];
    }

    FragmentOutput output;
    // Alpha carries the sun shadow factor: the composite attenuates environment reflections with it.
    output.color = float4(color, shadowFactor);
    output.gbuffer = float4(n * 0.5 + 0.5, gloss);
    output.gbuffer2 = float4(f0, ao);
    return output;
}
