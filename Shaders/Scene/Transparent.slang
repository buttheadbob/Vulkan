// Transparent model parts (glass, holo, shield) using the game's MyTransparentMaterial definitions.
// Drawn after opaque geometry with depth test read-only and premultiplied-alpha blending.

import Common.Bindless;
import Common.Environment;
import Common.Oit;
#if defined(RAY_TRACING)
import Common.RtReflect;
#endif

// Must match ClientPlugin/Render/Scene/ModelPass.cs (std430, 96 bytes)
struct DrawTransparentMaterial
{
    float4 color;           // premultiplied linear
    float4 colorAdd;        // linear
    float4 lightMultiplier;
    float4 params;          // x reflectivity, y fresnel, z glossTextureAdd, w specularColorFactor
    float4 params2;         // x gloss, y reflectionShadow, z alphaSaturation, w flags
    uint colorTexture;
    uint glossTexture;
    uint flags;             // 1: alpha cutout, 2: instanced
    uint pad0;
};

// Must match ClientPlugin/Render/Models/ModelCache.cs (32 bytes)
struct ModelVertex
{
    float4 position;
    float2 texcoord;
    uint normal;
    uint tangent;
};

// MyCubeInstanceData (64 bytes), see Model.slang
struct CubeInstance
{
    uint4 bones0;
    uint4 bones1;
    float4 translationAndRot;
    float4 colorMaskHsv;
};

// GPU-driven transparent draws (Scene/Culling.slang TransparentDraw, 96 bytes), indexed by SV_DrawIndex.
struct TransparentDraw
{
    float4 world0;       // camera-relative world rows
    float4 world1;
    float4 world2;
    DrawTransparentMaterial* material;
    ModelVertex* vertices;
    CubeInstance* instances;
    uint* instanceIndices; // compacted visible blocks (per-block occlusion), null = all instances
    uint instanceStart;
    uint instanceCount;
    uint pad0;
    uint pad1;
};

// Must match ClientPlugin/Render/Scene/ModelPass.cs
struct PushConstants
{
    float4 world0;
    float4 world1;
    float4 world2;
    float4 world3;
    FrameConstants* frame;
    DrawTransparentMaterial* material;
    ModelVertex* vertices;
    CubeInstance* instances;
    uint instanceStart;
    uint depthTexture;      // scene depth, readable while it is the read-only depth attachment
    TransparentDraw* draws; // GPU-driven path (vkCmdDrawIndexedIndirectCount); null = the direct per-draw fields
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

static const float3 PACKED_DIR[6] =
{
    float3(0, 0, -1), float3(0, 0, 1), float3(-1, 0, 0),
    float3(1, 0, 0), float3(0, 1, 0), float3(0, -1, 0)
};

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

struct VertexOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
    float3 normal : TEXCOORD1;
    float3 worldPosition : TEXCOORD2;
    nointerpolation uint drawIndex : TEXCOORD3;
};

// This draw's material: the indirect record's, or the push constant's on the direct path.
DrawTransparentMaterial* drawMaterial(uint drawIndex)
{
    return push.draws != nullptr ? push.draws[drawIndex].material : push.material;
}

[shader("vertex")]
VertexOutput vertexMain(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID,
    uint drawIndex : SV_DrawIndex)
{
    float4 world0 = push.world0;
    float4 world1 = push.world1;
    float4 world2 = push.world2;
    ModelVertex* vertices = push.vertices;
    CubeInstance* instances = push.instances;
    uint instanceStart = push.instanceStart;
    DrawTransparentMaterial* materialPointer = push.material;
    if (push.draws != nullptr)
    {
        TransparentDraw draw = push.draws[drawIndex];
        world0 = draw.world0;
        world1 = draw.world1;
        world2 = draw.world2;
        vertices = draw.vertices;
        instances = draw.instances;
        instanceStart = draw.instanceStart;
        materialPointer = draw.material;
        if (draw.instanceIndices != nullptr)
            instanceId = draw.instanceIndices[instanceId];
    }

    ModelVertex vertex = vertices[vertexId];
    float4 position = vertex.position;
    float3 normal = unpackNormal(vertex.normal);

    if ((materialPointer.flags & 2u) != 0 && instances != nullptr)
    {
        CubeInstance instance = instances[instanceStart + instanceId];
        float4 packed = instance.translationAndRot;
        int dir = (int)packed.w;
        float3 forward = PACKED_DIR[dir / 6];
        float3 up = PACKED_DIR[dir - (dir / 6) * 6];
        float3 right = cross(up, -forward);

        position = float4(dot(position, float4(right, 0.0)),
                          dot(position, float4(up, 0.0)),
                          dot(position, float4(-forward, 0.0)),
                          1.0);
        normal = mul(normal, float3x3(right, up, -forward));
    }

    float4 worldPosition = float4(dot(position, world0),
                                  dot(position, world1),
                                  dot(position, world2),
                                  1.0);
    float4 clip = float4(dot(worldPosition, push.frame.viewProj0),
                         dot(worldPosition, push.frame.viewProj1),
                         dot(worldPosition, push.frame.viewProj2),
                         dot(worldPosition, push.frame.viewProj3));

    // world0..2 are the columns of the row-vector world matrix (positions use dot(p, worldN)), so the
    // matching direction transform is mul(v, transpose(rows)); without the transpose, normals and
    // tangents got the inverse rotation on every non-axis-aligned grid.
    float3x3 worldRotation = transpose(float3x3(world0.xyz, world1.xyz, world2.xyz));

    VertexOutput output;
    output.position = clip;
    output.uv = vertex.texcoord;
    output.normal = normalize(mul(normal, worldRotation));
    output.worldPosition = worldPosition.xyz;
    output.drawIndex = drawIndex;
    return output;
}

struct FragmentOutput
{
    float4 accum : SV_Target0;  // premultiplied by alpha * weight, additive
    float reveal : SV_Target1;  // alpha; the reveal target blends dst *= (1 - src)
    float glassReveal : SV_Target2; // same alpha into the glass-only revealage (temporal upscaler masks)
};

float3 reconstructScenePosition(float2 uv, float depth, FrameConstants frame)
{
    float4 ndc = float4(uv * 2.0 - 1.0, depth, 1.0);
    float4 world = float4(dot(ndc, frame.invViewProj0),
                          dot(ndc, frame.invViewProj1),
                          dot(ndc, frame.invViewProj2),
                          dot(ndc, frame.invViewProj3));
    return world.xyz / max(world.w, 1e-6);
}

float3 glassScreenSpaceReflection(float2 uv, float3 position, float3 normal, float gloss, FrameConstants frame, out float hit)
{
    hit = 0.0;
    // Stock Glass/Pixel.hlsl reflects only the environment probe (AmbientSpecular); the screen-space hit follows the
    // optional SSR setting (post.z < 0 = off) like the opaque surfaces. Always on, it reflected nearby emissive
    // strips into ship windows with ragged screen-edge artifacts where vanilla's glass stays dark.
    if (renderSettings[0].post.z < 0.0 || frame.sceneColor == 0 || push.depthTexture == 0 || gloss < 0.1)
        return 0.0;

    float depth = sampleTexture(push.depthTexture, SamplerSlot.PointClamp, uv).r;
    if (depth <= 0.00001)
        return 0.0;

    float3 start = position + normal * 0.06;
    float3 ray = normalize(reflect(normalize(position), normal));
    float previousError = 1e9;

    int steps = 20 + int(saturate(renderSettings[0].post.w)) * 10;
    [unroll]
    for (int i = 1; i <= 40; i++)
    {
        if (i > steps)
            break;
        float t = float(i) * 0.25;
        float3 p = start + ray * t;
        float4 clip = float4(dot(float4(p, 1.0), frame.viewProj0),
                             dot(float4(p, 1.0), frame.viewProj1),
                             dot(float4(p, 1.0), frame.viewProj2),
                             dot(float4(p, 1.0), frame.viewProj3));
        if (clip.w <= 1e-5)
            break;

        float2 hitUv = clip.xy / clip.w * 0.5 + 0.5;
        if (any(hitUv < 0.0) || any(hitUv > 1.0))
            break;

        float storedDepth = sampleTexture(push.depthTexture, SamplerSlot.PointClamp, hitUv).r;
        if (storedDepth <= 0.00001)
            break;

        float3 surface = reconstructScenePosition(hitUv, storedDepth, frame);
        float error = length(surface - p);
        if (error < 0.12 + t * 0.012)
        {
            float2 edge = smoothstep(0.0, 0.08, uv) * smoothstep(0.0, 0.08, 1.0 - uv);
            hit = edge.x * edge.y;
            return sampleTexture(frame.sceneColor, SamplerSlot.LinearClamp, hitUv).rgb;
        }

        if (error > previousError * 2.5 && i > 2)
            break;
        previousError = error;
    }

    return 0.0;
}

[shader("fragment")]
FragmentOutput fragmentMain(VertexOutput input)
{
    DrawTransparentMaterial material = *drawMaterial(input.drawIndex);
    FrameConstants frame = *push.frame;

    float4 texel = sampleTexture(material.colorTexture, SamplerSlot.LinearWrap, input.uv);
    float4 glossTexel = sampleTexture(material.glossTexture, SamplerSlot.LinearWrap, input.uv);

    if ((material.flags & 1u) != 0) // alpha cutout
        clip(texel.a - 0.5);

    float3 n = normalize(input.normal);
    float3 toCamera = normalize(-input.worldPosition);
    // Glass is often two-sided. Force the shading/reflection normal to face the camera; otherwise
    // back-facing panels reflect the hemisphere behind them (the ship interior instead of the scene).
    bool backFace = dot(n, toCamera) < 0.0;
    if (backFace)
        n = -n;
    float nv = saturate(dot(n, toCamera));

    float gloss = saturate(glossTexel.w + material.params.z);

    // Stock glass: reflection = AmbientSpecular * (fresnel + reflectivity) * 0.5
    float3 reflectionDirection = reflect(-toCamera, n);
    float maxMip = max(frame.skyboxParams.y - 1.0, 0.0);
    float normalVariance = length(ddx(n)) + length(ddy(n));
    float mip = min(reflectionMipForDistance(frame, gloss, length(input.worldPosition)) +
                    saturate(normalVariance * 6.0) * maxMip * 0.5, maxMip);
    float3 reflection = iblColor(frame, reflectionDirection, mip);
    float f = 1.0 - nv;
    float f2 = f * f;
    f *= f2 * f2;
    float fresnel = lerp(0.0, 1.0, f * material.params.y);
    // Prefer a screen-space hit (ship parts, blocks) over the skybox IBL when one exists.
    float hit;
    // Screen position, not the pane's texture coordinates (until 2026-12-17 input.uv: wrong depth and edge fade).
    uint depthWidth, depthHeight;
    textures[NonUniformResourceIndex(push.depthTexture)].GetDimensions(depthWidth, depthHeight);
    float2 screenUv = input.position.xy / float2(max(depthWidth, 1u), max(depthHeight, 1u));
    float3 ssr = glassScreenSpaceReflection(screenUv, input.worldPosition, n, gloss, frame, hit);
    reflection = lerp(reflection, ssr, hit);
#if defined(RAY_TRACING)
    // Ray-traced reflections setting on (rtReflections != 0): glass reflects the real scene (terrain, grids, trees
    // off screen) instead of the probe. Glass is not in the TLAS, so the ray cannot hit its own pane.
    // Front faces only: two-sided panes draw the same surface twice (back face flipped toward the camera), and OIT
    // adds every layer, so tracing both would double the reflection of one physical surface.
    bool rtTraced = frame.rtReflections != 0u && frame.tlas != 0 && gloss >= 0.5;
    bool rtFront = !backFace;
    float3 rtReflection = 0.0;
    if (rtTraced && rtFront)
    {
        float3 origin = input.worldPosition + n * (0.02 + length(input.worldPosition) * 2e-4);
        rtReflection = traceReflection(push.frame, origin, reflectionDirection, false);
    }
#endif
    reflection *= fresnel + material.params.x;
    reflection *= 0.5;
#if defined(RAY_TRACING)
    // The traced reflection is the real scene at full brightness, so the stock weight (tuned for the dim probe; at
    // reflectivity ~0.5 it makes panes mirrors) is replaced by window glass Fresnel: Schlick with F0 = 0.04 (n = 1.5),
    // ~4% head-on rising to a mirror only at grazing angles.
    if (rtTraced)
    {
        float g = 1.0 - nv;
        float g2 = g * g;
        reflection = rtFront ? rtReflection * (0.04 + 0.96 * g2 * g2 * g) : 0.0;
    }
#endif

    float3 baseColor = material.color.rgb * texel.rgb;
    float3 toSun = -normalize(frame.sunDirection.xyz);
    float3 sunColor = frame.sunColor.rgb * frame.sunDirection.w;
    float nol = saturate(dot(n, toSun));

    // Stock glass uses ambientMultiplier = 4
    float3 irradiance = iblColor(frame, n, max(frame.skyboxParams.y - 1.0, 0.0));
    float3 ambient = baseColor * irradiance * frame.skyboxParams.z * 4.0;
    float3 direct = baseColor * sunColor * nol * material.lightMultiplier.rgb;

    float3 color = ambient + direct + material.colorAdd.rgb + reflection;
#if defined(RAY_TRACING)
    // Debug view 34 (VULKAN_DEBUG_VIEW=34): glass reflection weight as grey (r: Schlick weight of the traced
    // reflection, g: n.v, b: 1 on traced front faces) for checking pane reflection strength.
    // Debug view 35: the raw traced reflection radiance (unweighted), to compare with the scene it reflects.
    if ((int)frame.colorizeHsv.w == 35)
    {
        FragmentOutput debug;
        debug.accum = float4(rtReflection, 1.0);
        debug.reveal = 1.0;
        debug.glassReveal = 1.0;
        return debug;
    }
    if ((int)frame.colorizeHsv.w == 34)
    {
        float g = 1.0 - nv;
        color = float3(0.04 + 0.96 * g * g * g * g * g, nv, rtTraced && rtFront ? 1.0 : 0.0);
        FragmentOutput debug;
        debug.accum = float4(color, 1.0);
        debug.reveal = 1.0; // the revealage output is the layer alpha (opaque)
        debug.glassReveal = 1.0;
        return debug;
    }
#endif

    // Stock adds ColorAdd (including its alpha) and the reflection alpha to transparency.
    float reflectionAlpha = 0.1 * (fresnel + material.params.x) * 0.5;
    float alpha = saturate(material.color.a * texel.a + material.colorAdd.a + reflectionAlpha);

    // Weighted-blended OIT (McGuire): close/far layers get a bounded weight; the resolve pass
    // reconstructs the average color and coverage. No per-frame sort.
    float distanceToCamera = length(input.worldPosition);
    // Stock weighting (Common/Oit.slang), shared with billboards, particles and glass decals.
    float weight = oitWeight(alpha, distanceToCamera, 1.0);

    FragmentOutput output;
    output.accum = float4(color * weight, alpha * weight);
    output.reveal = alpha;
    output.glassReveal = alpha;
    return output;
}
