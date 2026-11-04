// Screen-space decals (stock MyScreenDecals + Decals/Decals.hlsl): bullet holes, impact and explosion marks, tracks.
// Stock blends the decal material into the G-buffer before its deferred lighting. This renderer lights in the
// forward pass, so each decal box reconstructs the surface from the scene depth and
// - colour decals (ColorMetal texture) light their own material (sun + cascaded shadow, dynamic lights, the stock
//   forward ambient, emissive) and blend it over the lit scene, premultiplied, by alphamask x fade;
// - normal-only decals (dents) re-light the existing colour by the ratio of the lighting with the decal normal to
//   the lighting with the surface normal (multiplicative blend), since the surface albedo is not stored.
// Positions are camera-relative; the scene depth is reverse-Z.

import Common.Bindless;
import Common.Environment;
import Common.Lighting;
import Common.Oit;

// Must match ClientPlugin/Render/Scene/DecalPass.cs (112 bytes)
struct DecalInstance
{
    float4 world0;      // camera-relative decal box -> world rows: world = (dot(world0, p), dot(world1, p), dot(world2, p))
    float4 world1;
    float4 world2;
    float4 inverse0;    // world -> box rows (box is the unit cube [-0.5, 0.5]^3)
    float4 inverse1;
    float4 inverse2;
    float fade;
    uint colorMetal;
    uint normalGloss;
    uint extensions;
    uint alphamask;
    uint flags;         // 1 colour, 2 normal, 4 extensions, 8 alphamask
    uint pad0;
    uint pad1;
};

struct PushConstants
{
    DecalInstance* decals;
    FrameConstants* frame;
    uint depthTexture;
    uint gbufferTexture;
    uint debugMode;      // VULKAN_DEBUG_DECALS=2: tint every covered pixel (colour decals green, normal decals magenta)
    uint pad;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

// Stock MyScreenDecals.InitIB box (8 corners, 12 triangles); corner c: quad q = c % 4, layer c / 4.
static const uint BOX_INDICES[36] =
{
    0, 1, 2, 0, 2, 3, 1, 5, 6, 1, 6, 2, 5, 4, 7, 5, 7, 6, 4, 0, 3, 4, 3, 7, 3, 2, 6, 3, 6, 7, 1, 0, 4, 1, 4, 5
};

struct VertexOutput
{
    float4 position : SV_Position;
    nointerpolation uint decal : TEXCOORD0;
};

[shader("vertex")]
VertexOutput vertexMain(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    uint corner = BOX_INDICES[vertexId % 36];
    uint quad = corner % 4;
    float4 local = float4(-0.5 + float(quad / 2), -0.5 + ((quad == 0 || quad == 3) ? 1.0 : 0.0),
                          -0.5 + float(corner / 4), 1.0);
    DecalInstance decal = push.decals[instanceId];
    float4 world = float4(dot(decal.world0, local), dot(decal.world1, local), dot(decal.world2, local), 1.0);
    FrameConstants frame = *push.frame;
    VertexOutput output;
    output.position = float4(dot(world, frame.viewProj0), dot(world, frame.viewProj1), dot(world, frame.viewProj2),
                             dot(world, frame.viewProj3));
    output.decal = instanceId;
    return output;
}

struct Surface
{
    bool valid;
    float3 position;   // camera-relative
    float3 normal;     // scene normal (G-buffer, normal-mapped)
    float gloss;
    float3 faceNormal;
    float3 local;      // position in the decal box
    float2 uv;
    float alpha;
};

Surface reconstruct(VertexOutput input, DecalInstance decal, FrameConstants frame)
{
    Surface s = (Surface)0;
    int2 pixel = int2(input.position.xy);
    uint width, height;
    textures[NonUniformResourceIndex(push.depthTexture)].GetDimensions(width, height);
    float depth = textures[NonUniformResourceIndex(push.depthTexture)].Load(int3(pixel, 0)).r;
    if (depth <= 0.0)
        return s; // sky
    float2 uv = (float2(pixel) + 0.5) / float2(width, height);
    float4 clip = float4(uv * 2.0 - 1.0, depth, 1.0);
    float4 world = float4(dot(clip, frame.invViewProj0), dot(clip, frame.invViewProj1), dot(clip, frame.invViewProj2),
                          dot(clip, frame.invViewProj3));
    s.position = world.xyz / world.w;
    float4 p = float4(s.position, 1.0);
    s.local = float3(dot(decal.inverse0, p), dot(decal.inverse1, p), dot(decal.inverse2, p));
    if (any(abs(s.local) > 0.5))
        return s;

    float4 gbuffer = textures[NonUniformResourceIndex(push.gbufferTexture)].Load(int3(pixel, 0));
    s.normal = normalize(gbuffer.xyz * 2.0 - 1.0);
    s.gloss = gbuffer.w;

    // Stock: the box -Z axis is the surface normal it was placed on; skip surfaces at a steep angle to it.
    float3 decalNormal = -normalize(float3(decal.world0.z, decal.world1.z, decal.world2.z));
    if (abs(dot(decalNormal, s.normal)) < 0.33)
        return s;

    float3 toCamera = normalize(-s.position);
    s.faceNormal = normalize(cross(ddx(s.position), ddy(s.position)));
    if (!all(isfinite(s.faceNormal)) || dot(s.faceNormal, s.faceNormal) < 0.5)
        s.faceNormal = s.normal;
    if (dot(s.faceNormal, toCamera) < 0.0)
        s.faceNormal = -s.faceNormal;

    s.uv = -s.local.xy + 0.5;
    // Stock: fade the last 40 % of the box depth (normals only there; applied to everything here, it hides the
    // hard cut where the box ends on curved surfaces).
    float absZ = abs(s.local.z);
    float borderFade = absZ > 0.3 ? saturate((0.5 - absZ) / 0.2) : 1.0;
    float mask = (decal.flags & 8u) != 0
        ? sampleTexture(decal.alphamask, SamplerSlot.LinearClamp, s.uv).r
        : 1.0;
    s.alpha = saturate(mask * decal.fade * borderFade);
    s.valid = s.alpha > 0.002;
    return s;
}

// Decal normal map in the surface's derivative tangent frame (stock PixelTangentSpace + the model shader's
// derivative path, normal.x mirrored).
float3 decalNormal(DecalInstance decal, Surface s, out float gloss, out float normalLength)
{
    gloss = s.gloss;
    normalLength = 1.0;
    if ((decal.flags & 2u) == 0)
        return s.normal;
    float4 ng = sampleTexture(decal.normalGloss, SamplerSlot.LinearClamp, s.uv);
    float3 normalMap = ng.xyz * 2.0 - 1.0;
    normalLength = length(normalMap);
    normalMap = normalMap / max(normalLength, 1e-4);
    normalMap.x *= -1.0;
    // Tangent frame from the box axes (stable on the reconstructed surface, unlike uv derivatives at edges).
    float3 tangent = normalize(float3(decal.world0.x, decal.world1.x, decal.world2.x));
    float3 bitangent = normalize(float3(decal.world0.y, decal.world1.y, decal.world2.y));
    tangent = normalize(tangent - s.normal * dot(s.normal, tangent));
    bitangent = normalize(bitangent - s.normal * dot(s.normal, bitangent) - tangent * dot(tangent, bitangent));
    gloss = ng.w;
    return normalize(mul(normalMap, float3x3(-tangent, -bitangent, s.normal)));
}

float3 sunAndAmbient(FrameConstants frame, Surface s, float3 n, float3 albedo, float3 f0, float gloss, float ao,
    float shadowFactor, bool specularOn)
{
    float3 toCamera = normalize(-s.position);
    float3 toSun = -normalize(frame.sunDirection.xyz);
    float3 sunBase = frame.sunColor.rgb * renderSettings[0].tuning0.x;
    float3 sunColor = sunBase * frame.sunDirection.w;
    float3 sunSpecularColor = sunBase * frame.sunSpecularColor.rgb * frame.sunColor.w;
    float nol = saturate(dot(n, toSun));
    float3 halfVector = normalize(toSun + toCamera);
    float noh = saturate(dot(n, halfVector));
    float voh = saturate(dot(toCamera, halfVector));
    float nov = saturate(dot(n, toCamera));
    float3 direct = albedo * (nol / 3.14159265) * sunColor;
    if (specularOn)
        direct += specularPhong(nol, noh, nov, voh, f0, gloss) * nol * renderSettings[0].tuning0.z * sunSpecularColor;
    direct *= lerp(1.0, shadowFactor, saturate(frame.shadowParams.x)) *
              planetSunOcclusion(push.frame, s.position, toSun);
    float3 ambient = albedo * frame.ambientColor.rgb * frame.ambientColor.w * renderSettings[0].tuning0.y * ao;
    ambient += albedo * renderSettings[0].tuning0.y * ambientFloor(push.frame, n);
    return direct + ambient;
}

// Colour decals: own material, premultiplied over the scene (blend One / OneMinusSrcAlpha, RGB only).
[shader("fragment")]
float4 fragmentColor(VertexOutput input) : SV_Target0
{
    FrameConstants frame = *push.frame;
    DecalInstance decal = push.decals[input.decal];
    Surface s = reconstruct(input, decal, frame);
    if (!s.valid)
        discard;
    if (push.debugMode == 1)
        return float4(0.0, 0.5, 0.0, 0.5);

    float4 cm = sampleTexture(decal.colorMetal, SamplerSlot.LinearClamp, s.uv);
    float gloss;
    float normalLength;
    float3 n = decalNormal(decal, s, gloss, normalLength);
    gloss = toksvigGlossDecal(gloss, min(normalLength, 1.0));
    float4 extras = (decal.flags & 4u) != 0
        ? sampleTexture(decal.extensions, SamplerSlot.LinearClamp, s.uv)
        : float4(1.0, 0.0, 0.0, 0.0);

    float metalness = saturate(cm.a * renderSettings[0].tuning0.w);
    float3 f0 = lerp(0.04, cm.rgb, metalness);
    float3 albedo = cm.rgb * (1.0 - metalness);
    float ao = extras.x;
    float3 toCamera = normalize(-s.position);
    float3 toSun = -normalize(frame.sunDirection.xyz);
    float shadowFactor = sunShadowFactor(push.frame, s.position, s.faceNormal, toSun);
    float3 color = sunAndAmbient(frame, s, n, albedo, f0, gloss, ao, shadowFactor, true);
    color += dynamicLights(push.frame, s.position, n, s.faceNormal, toCamera, albedo, f0, gloss, ao,
        clusterLightMask(push.frame, s.position));
    float emissive = saturate(extras.y - 1.0 / 255.0);
    color += albedo * emissive * frame.emissiveScale * renderSettings[0].tuning1.x;
    return float4(color * s.alpha, s.alpha);
}

// Normal-only decals: multiply the scene colour by lerp(1, lit(decal normal) / lit(surface normal), alpha)
// (blend Zero / SrcColor). Grey albedo; the ratio carries the dent's shading and its ambient occlusion.
[shader("fragment")]
float4 fragmentNormal(VertexOutput input) : SV_Target0
{
    FrameConstants frame = *push.frame;
    DecalInstance decal = push.decals[input.decal];
    Surface s = reconstruct(input, decal, frame);
    if (!s.valid)
        discard;
    if (push.debugMode == 1)
        return float4(1.0, 0.0, 1.0, 1.0);

    float gloss;
    float normalLength;
    float3 n = decalNormal(decal, s, gloss, normalLength);
    float3 toSun = -normalize(frame.sunDirection.xyz);
    float shadowFactor = sunShadowFactor(push.frame, s.position, s.faceNormal, toSun);
    // Stock ComputeAmbientOcclusionBestEffort: dot(surface, decal normal)^4, darkened further with distance
    // (AO_DISTANCE_BOOST: (14 m / depth)^2 beyond 14 m) so holes stay readable; it scales the ambient term.
    float distance = length(s.position);
    float boost = distance > 14.0 ? 14.0 / distance : 1.0;
    float ao = pow(saturate(dot(s.normal, n)), 4.0) * boost * boost;
    float3 grey = 0.5;
    float3 decalLit = sunAndAmbient(frame, s, n, grey, 0.04, gloss, ao, shadowFactor, false);
    float3 surfaceLit = sunAndAmbient(frame, s, s.normal, grey, 0.04, s.gloss, 1.0, shadowFactor, false);
    float3 ratio = clamp(decalLit / max(surfaceLit, 1e-4), 0.0, 4.0);
    // VULKAN_DEBUG_DECALS=3: x16 brightness = AO (red) and ratio (green), decal normal deviation (blue).
    if (push.debugMode == 2)
        return float4(16.0 * float3(ao, ratio.g, 1.0 - dot(n, s.normal)), 1.0);
    return float4(lerp(1.0, ratio, s.alpha), 1.0);
}

// Lighting/Brdf.hlsli ToksvigGloss (same as Scene/Model.slang).
float toksvigGlossDecal(float gloss, float normalLength)
{
    float roughness = max(1.0 - gloss, 0.001);
    float specular = max(2.0 / max(roughness * roughness, 1e-6) - 2.0, 0.0);
    float ft = max(normalLength / lerp(specular, 1.0, normalLength), 0.001);
    return 1.0 - sqrt(2.0 / (ft * specular + 2.0));
}

struct GlassOutput
{
    float4 accum : SV_Target0;
    float reveal : SV_Target1;
};

// Glass decals (stock Decals.hlsl RENDER_TO_TRANSPARENT): push.depthTexture is the nearest-glass depth layer,
// push.gbufferTexture the opaque depth (a glass pixel counts only in front of it). Stock colour (texture x sun shadow +
// ambient) written to the weighted OIT targets like the glass itself.
[shader("fragment")]
GlassOutput fragmentGlass(VertexOutput input)
{
    FrameConstants frame = *push.frame;
    DecalInstance decal = push.decals[input.decal];
    int2 pixel = int2(input.position.xy);
    uint width, height;
    textures[NonUniformResourceIndex(push.depthTexture)].GetDimensions(width, height);
    float glassDepth = textures[NonUniformResourceIndex(push.depthTexture)].Load(int3(pixel, 0)).r;
    float opaqueDepth = textures[NonUniformResourceIndex(push.gbufferTexture)].Load(int3(pixel, 0)).r;
    if (glassDepth <= 0.0 || glassDepth <= opaqueDepth)
        discard; // no glass here, or the glass is hidden behind opaque geometry

    float2 uv = (float2(pixel) + 0.5) / float2(width, height);
    float4 clip = float4(uv * 2.0 - 1.0, glassDepth, 1.0);
    float4 world = float4(dot(clip, frame.invViewProj0), dot(clip, frame.invViewProj1), dot(clip, frame.invViewProj2),
                          dot(clip, frame.invViewProj3));
    Surface s = (Surface)0;
    s.position = world.xyz / world.w;
    float4 p = float4(s.position, 1.0);
    s.local = float3(dot(decal.inverse0, p), dot(decal.inverse1, p), dot(decal.inverse2, p));
    if (any(abs(s.local) > 0.5))
        discard;
    float3 toCamera = normalize(-s.position);
    s.faceNormal = normalize(cross(ddx(s.position), ddy(s.position)));
    float3 boxNormal = -normalize(float3(decal.world0.z, decal.world1.z, decal.world2.z));
    if (!all(isfinite(s.faceNormal)) || dot(s.faceNormal, s.faceNormal) < 0.5)
        s.faceNormal = boxNormal;
    if (dot(s.faceNormal, toCamera) < 0.0)
        s.faceNormal = -s.faceNormal;
    if (abs(dot(boxNormal, s.faceNormal)) < 0.33)
        discard;
    s.normal = s.faceNormal;
    s.uv = -s.local.xy + 0.5;
    float absZ = abs(s.local.z);
    float borderFade = absZ > 0.3 ? saturate((0.5 - absZ) / 0.2) : 1.0;
    float mask = (decal.flags & 8u) != 0
        ? sampleTexture(decal.alphamask, SamplerSlot.LinearClamp, s.uv).r
        : 1.0;
    float4 cm = sampleTexture(decal.colorMetal, SamplerSlot.LinearClamp, s.uv);
    float alpha = saturate(mask * decal.fade * borderFade);
    if (alpha < 0.0001)
        discard;
    if (push.debugMode == 1)
        alpha = 0.5;

    // Lit like the other decals (sun with shadow + forward ambient + probe floor, white diffuse cracks). Stock uses
    // texture x shadow + probe ambient, which with this renderer's brighter interior probe ambient made the cracks
    // vanish against a lit background.
    float3 toSun = -normalize(frame.sunDirection.xyz);
    float shadowFactor = sunShadowFactor(push.frame, s.position, s.faceNormal, toSun) *
                         planetSunOcclusion(push.frame, s.position, toSun);
    float3 color = sunAndAmbient(frame, s, s.faceNormal, cm.rgb, 0.04, 0.5, 1.0, shadowFactor, false);
    if (push.debugMode == 1)
        color = float3(0.0, 1.0, 0.0);
    float4 premultiplied = float4(color * alpha, alpha);

    // Stock WeightedOITCendos weight (weight factor 1), as for particles.
    float weight = oitWeight(alpha, length(s.position), 1.0);
    GlassOutput output;
    output.accum = premultiplied * weight;
    output.reveal = alpha;
    return output;
}
