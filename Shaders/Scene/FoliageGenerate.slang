// Voxel grass generation (compute, once per voxel cell), a port of stock Foliage/FoliageStreaming.hlsl without the
// stream-out geometry shader: one thread per triangle spawns blades exactly like stock (density x material weight
// x area, stock random generator and seeds) and appends them to the cell's point buffer; the append counter is
// the instance count of the cell's indirect draw.

import Common.Foliage;

struct GeneratePush
{
    VoxelVertex* vertices;
    uint* indices;
    FoliagePart* parts;
    FoliagePoint* points;
    FoliageArgs* args;
    uint partCount;
    uint capacity;
    uint triangleCount;
    float lodScale;
    float3 quantMin;        // cell-local grass box (metres)
    float quantInvScale;    // 1 / box size
    int thinPart;           // stock distance band at the cell's nearest point: blades skipped there are not stored
};

[[vk::push_constant]] ConstantBuffer<GeneratePush> generatePush;

// Spawns the blades of one material slot of a triangle (stock geometry-shader body). Kept free of local arrays
// and dynamic vector indexing: RADV's compiler crashed on the first version of this shader.
void spawnSlot(float density, uint materialId, float averageWeight, float area, uint seed, float3 p0, float3 p1,
               float3 p2, uint packedNormal)
{
    if (density <= 0.0 || averageWeight <= 0.0)
        return;

    RandomGenerator random;
    random.setSeed(0x12345678u ^ (seed ^ materialId));
    float spawnNum = area * density * averageWeight;
    int spawnCount = int(spawnNum);
    if (random.getFloat() < frac(spawnNum))
        spawnCount++;
    spawnCount = min(spawnCount, int(MaxFoliagePerTriangle));
    if (spawnCount <= 0)
        return;

    // The random sequence is consumed for every blade (placement stays identical to stock); only blades that
    // survive the distance thinning at the cell's nearest band are stored.
    for (int b = 0; b < spawnCount; b++)
    {
        float r1 = random.getFloatRange(0.0, 1.0);
        float r2 = random.getFloatRange(0.0, 1.0);
        int r = random.getInt();
        uint bladeSeed = uint(r) & 0xFFu;
        if (getSkip(bladeSeed, generatePush.thinPart))
            continue;
        uint index;
        InterlockedAdd(generatePush.args->appended, 1u, index);
        if (index >= generatePush.capacity)
            return;
        uint previous;
        InterlockedMax(generatePush.args->instanceCount, index + 1u, previous);
        float s1 = sqrt(r1);
        float3 position = (1.0 - s1) * p0 + (1.0 - r2) * s1 * p1 + r2 * s1 * p2;
        uint3 q = uint3(saturate((position - generatePush.quantMin) * generatePush.quantInvScale) * 65535.0 + 0.5);
        FoliagePoint point;
        point.positionXY = q.x | (q.y << 16);
        point.positionZNormal = q.z | (packedNormal << 16);
        point.seedMaterial = (bladeSeed << 8) | materialId;
        generatePush.points[index] = point;
    }
}

float3 cornerWeights(uint material, bool multiMaterial)
{
    if (!multiMaterial)
        return float3(1.0, 0.0, 0.0);
    int corner = int(material) >> 24; // signed byte w (stock unpack_voxel_weights)
    return float3(corner <= 0 ? 1.0 : 0.0, corner == 1 ? 1.0 : 0.0, corner >= 2 ? 1.0 : 0.0);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void generateMain(uint3 id : SV_DispatchThreadID)
{
    uint triangle = id.x;
    if (triangle >= generatePush.triangleCount)
        return;
    uint firstIndex = triangle * 3u;

    // The part that owns this triangle (stock FindFoliagePartOfTriangle).
    uint partIndex = 0xFFFFFFFFu;
    for (uint p = 0; p < generatePush.partCount; p++)
    {
        uint partStart = generatePush.parts[p].startIndex;
        if (firstIndex >= partStart && firstIndex < partStart + generatePush.parts[p].indexCount)
        {
            partIndex = p;
            break;
        }
    }
    if (partIndex == 0xFFFFFFFFu)
        return;
    FoliagePart part = generatePush.parts[partIndex];
    bool multi = part.multiMaterial != 0;

    VoxelVertex v0 = generatePush.vertices[generatePush.indices[firstIndex]];
    VoxelVertex v1 = generatePush.vertices[generatePush.indices[firstIndex + 1u]];
    VoxelVertex v2 = generatePush.vertices[generatePush.indices[firstIndex + 2u]];
    // Stock position_scaled_untranslated: cell-local position in metres.
    float3 p0 = v0.position * generatePush.lodScale;
    float3 p1 = v1.position * generatePush.lodScale;
    float3 p2 = v2.position * generatePush.lodScale;
    float3 averageWeights = (cornerWeights(v0.material, multi) + cornerWeights(v1.material, multi) +
                             cornerWeights(v2.material, multi)) / 3.0;

    float area = length(cross(p1 - p0, p2 - p0)) * 0.5;
    float3 normal = normalize(unpackVoxelNormal(v0.packedNormal) + unpackVoxelNormal(v1.packedNormal) +
                              unpackVoxelNormal(v2.packedNormal));
    uint packedNormal = packOctahedral8(normal);
    uint3 preSeed = uint3(p0 * 10.0 + 0.5) ^ (uint3(p1 * 10.0 + 0.5) * 10u) ^ (uint3(p2 * 10.0 + 0.5) * 1000u);
    uint seed = preSeed.x ^ preSeed.y ^ preSeed.z;

    spawnSlot(part.density.x, part.materials & 0xFFu, averageWeights.x, area, seed, p0, p1, p2, packedNormal);
    spawnSlot(part.density.y, (part.materials >> 8) & 0xFFu, averageWeights.y, area, seed, p0, p1, p2, packedNormal);
    spawnSlot(part.density.z, (part.materials >> 16) & 0xFFu, averageWeights.z, area, seed, p0, p1, p2, packedNormal);
}
