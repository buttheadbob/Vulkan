// Depth-pyramid occlusion test shared by the culling shaders (actors: Scene/Culling.slang, blocks: CubeCull.slang, plants:
// InstanceCull.slang).

// Screen bounds (NDC) of a bounding sphere along one axis: the planes through the camera that touch it. row/rowW: the
// clip-space row of that axis and of w. A plane "ndc = s" is (row - s * rowW) . p = 0; its distance to the centre is the
// radius. Exact for any projection, also off-centre ones. Only valid when the sphere is entirely in front of the camera plane.
float2 sphereNdcBounds(float4 center, float radius, float4 row, float4 rowW)
{
    float a = dot(row, center);
    float b = dot(rowW, center);
    float r2 = radius * radius;
    float A = b * b - r2 * dot(rowW.xyz, rowW.xyz);
    float B = a * b - r2 * dot(row.xyz, rowW.xyz);
    float C = a * a - r2 * dot(row.xyz, row.xyz);
    float root = sqrt(max(B * B - A * C, 0.0));
    return float2(B - root, B + root) / A;
}

// Conservative test of a camera-relative bounding sphere: hidden when its nearest point is farther than the farthest depth
// in its screen rectangle (reverse Z: larger = nearer). The rectangle is the sphere's exact outline (2026-12-17; before, the
// corners of the cube around it, up to 1.7x wider and higher: a 2.5 m block was tested as a ~7.5 m area, where any gap in
// the hull kept it - 328 gyroscopes = 1.8M triangles drawn inside a closed ship). Nearest depth: the sphere point nearest
// the camera plane. Up to 4x4 texels of the finest level where the rectangle spans at most 4 texels are read.
bool hizOccluded(float3 center, float radius, float4 c0, float4 c1, float4 c2, float4 c3, uint64_t hiz,
                 uint4 hizMips[16], uint hizMipCount)
{
    float4 c = float4(center, 1.0);
    // clip.w grows along the camera forward axis: c3.xyz is its direction.
    float forwardLength = length(c3.xyz);
    if (dot(c3, c) - radius * forwardLength <= 1e-2)
        return false; // reaches the camera plane
    float4 q = float4(center - c3.xyz / forwardLength * radius, 1.0);
    float nearest = dot(c2, q) / dot(c3, q);
    if (nearest >= 1.0)
        return false;

    float2 ndcX = sphereNdcBounds(c, radius, c0, c3);
    float2 ndcY = sphereNdcBounds(c, radius, c1, c3);
    return hizRectangleOccluded(float2(ndcX.x, ndcY.x), float2(ndcX.y, ndcY.y), nearest, hiz, hizMips, hizMipCount);
}

// The same test for an oriented box: centre and half axes, camera-relative. Its outline and nearest corner lie inside the
// sphere around it, so it hides more: a cube's sphere reaches 1.7x as far towards the camera as the cube does.
bool hizBoxOccluded(float3 center, float3 axisX, float3 axisY, float3 axisZ, float4 c0, float4 c1, float4 c2, float4 c3,
                    uint64_t hiz, uint4 hizMips[16], uint hizMipCount)
{
    float4 c = float4(center, 1.0);
    float4 clip = float4(dot(c0, c), dot(c1, c), dot(c2, c), dot(c3, c));
    float4 dx = float4(dot(c0.xyz, axisX), dot(c1.xyz, axisX), dot(c2.xyz, axisX), dot(c3.xyz, axisX));
    float4 dy = float4(dot(c0.xyz, axisY), dot(c1.xyz, axisY), dot(c2.xyz, axisY), dot(c3.xyz, axisY));
    float4 dz = float4(dot(c0.xyz, axisZ), dot(c1.xyz, axisZ), dot(c2.xyz, axisZ), dot(c3.xyz, axisZ));
    if (clip.w - abs(dx.w) - abs(dy.w) - abs(dz.w) <= 1e-2 * length(c3.xyz))
        return false; // reaches the camera plane
    float2 minNdc = float2(1e30, 1e30);
    float2 maxNdc = float2(-1e30, -1e30);
    float nearest = 0.0;
    [unroll]
    for (uint i = 0u; i < 8u; i++)
    {
        float4 corner = clip + ((i & 1u) != 0u ? dx : -dx) + ((i & 2u) != 0u ? dy : -dy) + ((i & 4u) != 0u ? dz : -dz);
        float3 ndc = corner.xyz / corner.w;
        minNdc = min(minNdc, ndc.xy);
        maxNdc = max(maxNdc, ndc.xy);
        nearest = max(nearest, ndc.z);
    }
    if (nearest >= 1.0)
        return false;
    return hizRectangleOccluded(minNdc, maxNdc, nearest, hiz, hizMips, hizMipCount);
}

// True when everything in the NDC rectangle of the depth pyramid is nearer than the depth "nearest".
bool hizRectangleOccluded(float2 minNdc, float2 maxNdc, float nearest, uint64_t hiz, uint4 hizMips[16], uint hizMipCount)
{
    // The culling view-projection is the stock D3D matrix (no Y flip); the scene, and so the depth pyramid, is rendered with
    // the flipped one: row 0 of the pyramid is NDC y = +1 here. Without this flip the test read the vertically mirrored
    // screen position (blocks/actors vanished depending on the camera pitch).
    float2 minUv = float2(minNdc.x * 0.5 + 0.5, 0.5 - maxNdc.y * 0.5);
    float2 maxUv = float2(maxNdc.x * 0.5 + 0.5, 0.5 - minNdc.y * 0.5);
    // The depth is rendered with the temporal jitter, the matrix here has none: one texel of margin.
    float2 size0 = float2(hizMips[0].y, hizMips[0].z);
    minUv = saturate(minUv - 1.0 / size0);
    maxUv = saturate(maxUv + 1.0 / size0);

    float2 extent = (maxUv - minUv) * size0;
    uint mip = uint(clamp(ceil(log2(max(max(extent.x, extent.y) / 3.0, 1.0))), 0.0, float(hizMipCount - 1)));
    uint4 level = hizMips[mip];
    uint2 levelSize = uint2(max(level.y, 1u), max(level.z, 1u));
    uint2 t0 = min(uint2(minUv * float2(levelSize)), levelSize - 1u);
    uint2 t1 = min(uint2(maxUv * float2(levelSize)), levelSize - 1u);
    // Rounding (and odd level sizes) can span 5 texels; step up until the rectangle fits 4x4.
    while ((t1.x - t0.x > 3u || t1.y - t0.y > 3u) && mip + 1 < hizMipCount)
    {
        mip++;
        level = hizMips[mip];
        levelSize = uint2(max(level.y, 1u), max(level.z, 1u));
        t0 = min(uint2(minUv * float2(levelSize)), levelSize - 1u);
        t1 = min(uint2(maxUv * float2(levelSize)), levelSize - 1u);
    }
    if (t1.x - t0.x > 3u || t1.y - t0.y > 3u)
        return false;
    float* data = (float*)hiz + level.x;
    float farthest = 1.0;
    for (uint y = t0.y; y <= t1.y; y++)
    {
        for (uint x = t0.x; x <= t1.x; x++)
            farthest = min(farthest, data[y * levelSize.x + x]);
    }
    return nearest < farthest;
}
