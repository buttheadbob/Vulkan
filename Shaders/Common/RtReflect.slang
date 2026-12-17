// Phase 6: one ray-traced mirror reflection (shared by Scene/RtReflections.slang for opaque surfaces and the
// RAY_TRACING variant of Scene/Transparent.slang for glass). Closest hit with the alpha test; model hits are shaded
// from RtGeometry (ColorMetal + paint, interpolated normal), terrain hits from the voxel material's Far3 colour; both
// lit by the sun (optionally a shadow ray) and the ambient floor. Misses return the environment along the ray.

import Common.Bindless;
import Common.Color;
import Common.Environment;
import Common.Lighting;

#if defined(RAY_TRACING)
float3 unpackRtNormal(uint packed)
{
    uint2 p = uint2(packed & 0xFFFF, packed >> 16);
    float zsign = -1.0;
    if (p.x > 32767)
    {
        zsign = 1.0;
        p.x &= 0x7FFF;
    }
    float2 xy = float2(p) / 32767.0 * 2.0 - 1.0;
    return float3(xy, zsign * sqrt(saturate(1.0 - dot(xy, xy))));
}

struct TerrainVertex // VoxelPass.VoxelVertex (24 bytes)
{
    float3 position;
    uint material;     // material index per corner byte (multi-material cells)
    uint packedNormal;
    uint colorShift;
};

struct TerrainRecord // AccelerationStructures.TerrainRecord (32 bytes)
{
    uint64_t vertices;
    uint64_t indices;
    float3 voxelOffset;
    float voxelScale;
};

int terrainSignedByte(uint packed, uint index)
{
    return int(packed << (24u - index * 8u)) >> 24;
}

float3 cornerWeights(uint material)
{
    int corner = terrainSignedByte(material, 3);
    return float3(corner <= 0 ? 1.0 : 0.0, corner == 1 ? 1.0 : 0.0, corner >= 2 ? 1.0 : 0.0);
}

// Stock unpack_color_shift_hsv and Math/Color.hlsli ColorShift (as Scene/Voxel.slang).
float3 unpackTerrainColorShift(uint packed)
{
    int hue = (terrainSignedByte(packed, 3) << 8) | (terrainSignedByte(packed, 2) & 0xFF);
    return float3(hue / 360.0, terrainSignedByte(packed, 1) / 100.0, terrainSignedByte(packed, 0) / 100.0);
}

float3 terrainColorShift(float3 rgb, float3 shift)
{
    float4 k = float4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
    float4 p = rgb.g < rgb.b ? float4(rgb.bg, k.wz) : float4(rgb.gb, k.xy);
    float4 q = rgb.r < p.x ? float4(p.xyw, rgb.r) : float4(rgb.r, p.yzx);
    float d = q.x - min(q.w, q.y);
    float3 hsv = float3(abs(q.z + (q.w - q.y) / (6.0 * d + 1.0e-10)), d / (q.x + 1.0e-10), q.x) + shift;
    hsv.x = hsv.x % 1.0;
    if (hsv.x < 0.0)
        hsv.x += 1.0;
    hsv.yz = saturate(hsv.yz);
    float3 h = abs(frac(hsv.xxx + float3(1.0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0 - 3.0);
    return hsv.z * lerp(float3(1.0), saturate(h - 1.0), hsv.y);
}

// Voxel material slots (VoxelPass.VoxelMaterialGpu, 152 bytes): tiling (64 B), colorFar3 (12), flags (4), slots[18]
// - per texture set (near, far1, far2): cmXZnY, cmY, ngXZnY, ngY, extXZnY, extY.
// rgb: ColorMetal colour, a: metalness; ao: Extensions .r (1 when not loaded).
float4 terrainMaterialColor(FrameConstants* frame, uint material, float3 texCoord, float3 voxelOffset,
                            float3 localNormal, float hitDistance, out float ao)
{
    ao = 1.0;
    uint64_t base = frame->rtVoxelMaterials + uint64_t(material) * 152u;
    float3 far3 = *(float3*)(base + 64u);
    uint flags = *(uint*)(base + 76u);
    uint* slots = (uint*)(base + 80u);
    // Stock tiling settings (TilingSetup.distanceAndScale * TILING_MULTIPLIER): the scale step of the hit distance,
    // with the cell offset added as the voxel shader does for every scale past the first.
    float4 settings = *(float4*)base * float4(2.0, 2.0, 2.0, 4.0);
    float scale = settings.x;
    float distance = settings.y;
    for (int i = 0; i < 16 && distance < hitDistance; i++)
    {
        distance *= settings.w;
        scale *= settings.z;
    }
    // Texture set: the far sets switch in at their distances (far1/far2 .y), as sampleDistance.
    float3 far1 = *(float3*)(base + 16u);
    float3 far2 = *(float3*)(base + 32u);
    uint set = 0u;
    if (far1.y > 0.0 && hitDistance >= far1.y)
        set = uint(clamp(far1.z, 0.0, 2.0));
    if (far2.y > 0.0 && hitDistance >= far2.y)
        set = uint(clamp(far2.z, 0.0, 2.0));
    uint cmXZ = slots[set * 6u];
    uint cmY = slots[set * 6u + 1u];
    if ((flags & 1u) == 0u || cmXZ == 0u || cmY == 0u)
        return float4(far3, 0.0);
    uint extXZ = (flags & 4u) != 0u ? slots[set * 6u + 4u] : 0u;
    uint extY = (flags & 4u) != 0u ? slots[set * 6u + 5u] : 0u;
    float3 coord = (texCoord + (hitDistance >= settings.y ? voxelOffset : float3(0.0))) / max(scale, 1e-4);
    float3 w = pow(abs(localNormal), 4.0);
    w /= max(w.x + w.y + w.z, 1e-4);
    // A blurred mip: reflections are viewed through a pane and the hit is usually far.
    float level = 3.0;
    float4 color = 0.0;
    float occlusion = 0.0;
    [unroll]
    for (uint axis = 0; axis < 3; axis++)
    {
        float weight = w[axis];
        if (weight <= 0.0)
            continue;
        float2 uv = axis == 0 ? coord.zy : (axis == 1 ? coord.xz : coord.xy);
        color += weight * sampleTextureLevel(axis == 1 ? cmY : cmXZ, SamplerSlot.LinearWrap, uv, level);
        uint ext = axis == 1 ? extY : extXZ;
        occlusion += weight * (ext != 0u ? sampleTextureLevel(ext, SamplerSlot.LinearWrap, uv, level).r : 1.0);
    }
    ao = saturate(occlusion);
    return color;
}

// Terrain hit (custom index 0xFFFFFF): the instance data slot points at the cell's TerrainRecord; the colour is the hit
// material's ColorMetal texture at the scale for the hit distance (Far3 colour when not loaded), lit by the sun and
// ambient.
// Sun visibility at a secondary (GI) hit: inside the camera-centred shadow cascades the cascade lookup (5 taps, 16
// only in penumbrae) replaces a second traced ray; diffuse bounce light does not need ray-exact shadows. Beyond the
// cascades (or with cascades off) the ray is traced.
float hitSunVisibility(FrameConstants* frame, float3 position, float3 normal, float3 toSun, bool cheap)
{
    if (cheap && frame.shadowEnabled != 0 && length(position) < frame.shadowSplits.w * 0.95)
        return cascadeShadowFactor(frame, position, normal, toSun);
    return rayTracedSunVisibility(frame, position, normal, toSun);
}

float3 shadeTerrainHit(FrameConstants* frame, RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query, RayDesc ray,
    float3 direction, bool shadowRays, bool lampLight, bool cheapSun = false)
{
    uint4 bits = asuint(frame->rtInstanceColors[query.CommittedInstanceIndex() * 2u]);
    uint64_t recordAddress = uint64_t(bits.x) | (uint64_t(bits.y) << 32);
    if (recordAddress == 0 || frame->rtVoxelMaterials == 0)
        return iblColor(*frame, direction, 0.0);
    TerrainRecord record = *(TerrainRecord*)recordAddress;
    if (record.vertices == 0 || record.indices == 0)
        return iblColor(*frame, direction, 0.0);
    uint* indices = (uint*)record.indices;
    TerrainVertex* vertices = (TerrainVertex*)record.vertices;
    uint first = query.CommittedPrimitiveIndex() * 3u;
    TerrainVertex v0 = vertices[indices[first]];
    TerrainVertex v1 = vertices[indices[first + 1u]];
    TerrainVertex v2 = vertices[indices[first + 2u]];
    float2 b = query.CommittedTriangleBarycentrics();
    float3 weights = float3(1.0 - b.x - b.y, b.x, b.y);
    float3 localNormal = unpackRtNormal(v0.packedNormal) * weights.x + unpackRtNormal(v1.packedNormal) * weights.y +
                         unpackRtNormal(v2.packedNormal) * weights.z;
    float3 localPosition = v0.position * weights.x + v1.position * weights.y + v2.position * weights.z;
    float3 hitNormal = normalize(mul((float3x3)query.CommittedObjectToWorld3x4(), localNormal));
    if (dot(hitNormal, direction) > 0.0)
        hitNormal = -hitNormal;
    float3 hitPosition = ray.Origin + direction * query.CommittedRayT();
    // Materials as Scene/Voxel.slang: bytes x/y/z of the (provoking) vertex are the triangle's materials; multi-material
    // triangles (y != 255, stock TriplanarMulti) blend them by the interpolated one-hot corner byte w of each vertex.
    float3 texCoord = localPosition * record.voxelScale;
    float3 normalLocal = normalize(localNormal);
    float hitDistance = length(hitPosition);
    uint3 materials = uint3(v0.material & 0xFFu, (v0.material >> 8) & 0xFFu, (v0.material >> 16) & 0xFFu);
    float4 cm;
    float ao;
    if (materials.y == 0xFFu)
        cm = terrainMaterialColor(frame, materials.x, texCoord, record.voxelOffset, normalLocal, hitDistance, ao);
    else
    {
        float3 blend = cornerWeights(v0.material) * weights.x + cornerWeights(v1.material) * weights.y +
                       cornerWeights(v2.material) * weights.z;
        cm = 0.0;
        ao = 0.0;
        float total = 0.0;
        [unroll]
        for (uint m = 0; m < 3; m++)
        {
            if (blend[m] > 0.01 && materials[m] != 0xFFu)
            {
                float materialAo;
                cm += blend[m] * terrainMaterialColor(frame, materials[m], texCoord, record.voxelOffset, normalLocal,
                                                      hitDistance, materialAo);
                ao += blend[m] * materialAo;
                total += blend[m];
            }
        }
        cm /= max(total, 1e-4);
        ao = total > 0.0 ? ao / total : 1.0;
    }
    // As Scene/Voxel.slang: stock per-vertex ColorShift (biome hue/saturation/value variation), metalness removed
    // from the diffuse albedo, the texture AO on the ambient.
    float3 albedo = terrainColorShift(saturate(cm.rgb), unpackTerrainColorShift(v0.colorShift)) * (1.0 - saturate(cm.a));
    float3 toSun = -normalize(frame->sunDirection.xyz);
    float nol = saturate(dot(hitNormal, toSun));
    float sunVisibility = nol > 0.0 ? planetSunOcclusion(frame, hitPosition, toSun) : 0.0;
    if (shadowRays && sunVisibility > 0.0)
        sunVisibility *= hitSunVisibility(frame, hitPosition, hitNormal, toSun, cheapSun);
    float3 sunColor = frame->sunColor.rgb * renderSettings[0].tuning0.x * frame->sunDirection.w;
    float3 ambient = (frame->ambientColor.rgb * frame->ambientColor.w * ao + ambientFloor(frame, hitNormal)) *
                     renderSettings[0].tuning0.y;
    float3 lamps = !lampLight ? float3(0.0, 0.0, 0.0) : dynamicLightsShadowed(frame, hitPosition, hitNormal, hitNormal, -direction, albedo, float3(0.0), 0.0,
        ao, uint2(0xffffffffu, 0xffffffffu), noRtLightSamples(), uint2(0u, 0u), false);
    return albedo * ((nol / 3.14159265) * sunColor * sunVisibility + ambient) + lamps;
}

// Radiance seen along a reflection ray from origin (already offset off the surface).
float3 traceReflection(FrameConstants* frame, float3 origin, float3 direction, bool shadowRays,
                       float3 originNormal = float3(0.0, 0.0, 0.0))
{
    bool hit;
    return traceRadiance(frame, origin, direction, shadowRays, true, hit, originNormal);
}

// As traceReflection, also telling whether geometry was hit (false: the radiance is the environment along the ray;
// the diffuse GI pass only adds what geometry contributes beyond the probe).
// originNormal (unit, or zero = off): the shaded surface's smooth normal. Curved blocks are polygon meshes with smooth
// vertex normals: a reflection/bounce ray leaving along the smooth normal's reflection can re-enter the neighbouring
// flat facet a few centimetres away (grazing view of a tank, pipe, rail, curved conveyor), which showed up as flat
// triangles in the reflection. A hit that lies in the origin's tangent plane (within the facet sagitta) and close by is
// that surface itself: the ray continues through it (max 2 times).
// maxDistance: ray length (GI uses a short one: what lies farther is in the probe already); cheapSun: cascade lookup
// instead of a shadow ray at the hit where the cascades cover it (GI).
float3 traceRadiance(FrameConstants* frame, float3 origin, float3 direction, bool shadowRays, bool lampLight,
    out bool hit, float3 originNormal = float3(0.0, 0.0, 0.0), float maxDistance = 2000.0, bool cheapSun = false)
{
    hit = false;
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = direction;
    ray.TMin = 0.0;
    ray.TMax = maxDistance;
    RaytracingAccelerationStructure scene = RaytracingAccelerationStructure(frame->tlas);
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    bool checkSelf = dot(originNormal, originNormal) > 0.5;
    for (uint attempt = 0; attempt < 3; attempt++)
    {
        query.TraceRayInline(scene, RAY_FLAG_NONE, 0xFF, ray);
        while (query.Proceed())
        {
            if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE &&
                rtAlphaTestHit(frame, query.CandidateInstanceID(), query.CandidateGeometryIndex(),
                               query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics()))
                query.CommitNonOpaqueTriangleHit();
        }
        if (!checkSelf || attempt == 2u || query.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
            break;
        float t = query.CommittedRayT();
        float3 hitPoint = ray.Origin + direction * t;
        float height = dot(hitPoint - origin, originNormal);
        if (length(hitPoint - origin) > 2.0 || abs(height) > 0.06 + 0.002 * length(origin))
            break; // a different surface
        ray.Origin = hitPoint + direction * 0.03;
        ray.TMax = max(maxDistance - t, 0.0);
    }
    if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
        return iblColor(*frame, direction, 0.0);

    uint geometryBase = query.CommittedInstanceID();
    if (geometryBase == 0xFFFFFFu)
    {
        hit = true;
        return shadeTerrainHit(frame, query, ray, direction, shadowRays, lampLight, cheapSun);
    }
    if (geometryBase == 0u || frame->rtGeometry == nullptr)
        return iblColor(*frame, direction, 0.0); // no material records: environment along the ray
    hit = true;

    RtGeometry geometry = frame->rtGeometry[geometryBase + query.CommittedGeometryIndex()];
    bool merged = (geometry.flags & 1u) != 0u;
    uint* indices = (uint*)geometry.indices;
    RtVertex* vertices = (RtVertex*)geometry.vertices;
    uint first = geometry.firstIndex + query.CommittedPrimitiveIndex() * 3u;
    RtVertex v0 = vertices[indices[first]];
    RtVertex v1 = vertices[indices[first + 1u]];
    RtVertex v2 = vertices[indices[first + 2u]];
    float2 b = query.CommittedTriangleBarycentrics();
    float3 weights = float3(1.0 - b.x - b.y, b.x, b.y);
    float2 hitUv = v0.uv * weights.x + v1.uv * weights.y + v2.uv * weights.z;
    float3 localNormal = unpackRtNormal(v0.normal) * weights.x + unpackRtNormal(v1.normal) * weights.y +
                         unpackRtNormal(v2.normal) * weights.z;
    float3x4 objectToWorld = query.CommittedObjectToWorld3x4();
    if (merged)
    {
        // The block transform is baked into the BLAS geometry; the hit normal still needs its rotation.
        float3x3 localToActor = float3x3(geometry.local0.xyz, geometry.local1.xyz, geometry.local2.xyz);
        localNormal = mul(localToActor, localNormal);
    }
    float3 hitNormal = normalize(mul((float3x3)objectToWorld, localNormal));
    if (dot(hitNormal, direction) > 0.0)
        hitNormal = -hitNormal;
    float3 hitPosition = ray.Origin + direction * query.CommittedRayT();

    // High bit: generated screen target (LCD / cockpit display): alpha is not metalness, shaded as a display.
    bool screen = (geometry.colorMetal & 0x80000000u) != 0u;
    uint colorMetalSlot = geometry.colorMetal & 0x7fffffffu;
    float4 colorMetal = colorMetalSlot != 0u
        ? sampleTextureLevel(colorMetalSlot, SamplerSlot.LinearWrap, hitUv, screen ? 0.0 : 2.0)
        : float4(0.5, 0.5, 0.5, 0.0);
    float metalness = screen ? 0.0 : saturate(colorMetal.a);
    // Extensions (as Scene/Model.slang): x AO, y emissive, w paint coloring.
    float4 extras = geometry.extensions != 0u
        ? sampleTextureLevel(geometry.extensions, SamplerSlot.LinearWrap, hitUv, 2.0)
        : float4(1.0, 0.0, 0.0, 0.0);
    uint slot = query.CommittedInstanceIndex() * 2u;
    float4 emissiveState = frame->rtInstanceColors != nullptr ? frame->rtInstanceColors[slot + 1u] : float4(1, 1, 1, 1);
    // Paint (stock ColorizeGray, as Scene/Model.slang): the instance's colorMaskHsv + the global ColorizeHSV, weighted
    // by the Extensions coloring channel with metalness removed. A merged BLAS has one TLAS instance per actor, so the
    // per-block paint comes from the geometry record instead of the per-instance color table.
    float4 instancePaint = frame->rtInstanceColors != nullptr ? frame->rtInstanceColors[slot] : float4(0, 0, 0, 0);
    float4 paintState = merged ? geometry.paint : instancePaint;
    if (geometry.extensions != 0u && (merged || frame->rtInstanceColors != nullptr))
    {
        float coloring = extras.w * saturate(1.0 - saturate(metalness - 0.4) / 0.3);
        float3 paintMask = paintState.xyz + frame->colorizeHsv.xyz;
        colorMetal.rgb = paintColorizeGray(colorMetal.rgb, paintMask, coloring);
    }
    float3 albedo = colorMetal.rgb * (1.0 - metalness);
    float3 f0 = lerp(0.04, colorMetal.rgb, metalness);
    float ao = saturate(extras.x);
    float3 toSun = -normalize(frame->sunDirection.xyz);
    float nol = saturate(dot(hitNormal, toSun));
    float sunVisibility = nol > 0.0 ? planetSunOcclusion(frame, hitPosition, toSun) : 0.0;
    if (shadowRays && sunVisibility > 0.0)
        sunVisibility *= hitSunVisibility(frame, hitPosition, hitNormal, toSun, cheapSun);
    float3 sunColor = frame->sunColor.rgb * renderSettings[0].tuning0.x * frame->sunDirection.w;
    float3 radiance = albedo * (nol / 3.14159265) * sunColor * sunVisibility;
    // Lamps (all lights, unshadowed at the hit; positions off screen cannot use the clusters).
    int debugView = (int)frame->colorizeHsv.w; // 37/38: view 36 without lamps / without the ambient colour (bisecting)
    // Debug view 39: lamp light at the hit only, x10 (compare with the rasterised debug view 7); 40: hit normal.
    if (debugView == 39)
        return 10.0 * dynamicLightsShadowed(frame, hitPosition, hitNormal, hitNormal, -direction, albedo, float3(0.0),
            0.0, ao, uint2(0xffffffffu, 0xffffffffu), noRtLightSamples(), uint2(0u, 0u), false);
    if (debugView == 40)
        return hitNormal * 0.5 + 0.5;
    if (debugView != 37 && lampLight)
    // Diffuse only (f0 = 0): hits have no gloss texture, and a guessed broad lobe with a metal's F0 lit whole metal decks
    // (measured with debug view 37: 2.2x the rasterised deck).
    radiance += dynamicLightsShadowed(frame, hitPosition, hitNormal, hitNormal, -direction, albedo, float3(0.0), 0.0, ao,
        uint2(0xffffffffu, 0xffffffffu), noRtLightSamples(), uint2(0u, 0u), false);
    radiance += albedo * ((debugView == 38 ? 0.0 : frame->ambientColor.rgb * frame->ambientColor.w * ao) +
                          ambientFloor(frame, hitNormal)) * renderSettings[0].tuning0.y;
    // Metals reflect the environment rather than diffuse light: a cheap one-bounce approximation.
    radiance += colorMetal.rgb * metalness * iblColor(*frame, reflect(direction, hitNormal), 4.0) * 0.5 * ao;
    // Emissive (stock: albedo * emissive * BloomEmissiveness): glowing lamp panels, screens, status lights.
    float emissive = debugView == 42 ? 0.0 : saturate(extras.y - 1.0 / 255.0) * emissiveState.w; // 42: no emissive
    // The emissive override colour (light blocks: the lamp colour) tints only the glow, not the whole actor.
    radiance += albedo * emissiveState.rgb * emissive * frame->emissiveScale * renderSettings[0].tuning1.x *
                (screen ? renderSettings[0].tuning1.w : 1.0);
    return radiance;
}
#endif
