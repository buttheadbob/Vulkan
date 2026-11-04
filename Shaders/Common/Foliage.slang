// Shared voxel foliage data and helpers (Scene/FoliageGenerate.slang and Scene/Foliage.slang), ported from stock
// Content/Shaders/Foliage and Random.hlsli.

static const float PI = 3.14159265359;
static const uint MaxFoliagePerTriangle = 24;

// Cell vertex (VoxelPass.VoxelVertex, 24 bytes).
struct VoxelVertex
{
    float3 position;
    uint material;
    uint packedNormal;
    uint colorShift;
};

// One spawned blade (12 bytes): position quantized to 16 bits per axis inside the cell's grass box
// (local = quantMin + q / 65535 * quantScale; the draw folds this into the cell matrix), 8:8 octahedral normal,
// seed (bits 8..15) and voxel material index (low 8 bits).
struct FoliagePoint
{
    uint positionXY;
    uint positionZNormal;
    uint seedMaterial;
};

float3 foliageQuantized(FoliagePoint point)
{
    return float3(point.positionXY & 0xFFFFu, point.positionXY >> 16, point.positionZNormal & 0xFFFFu) / 65535.0;
}

// Per voxel part (VoxelPass.FoliageGenPart, 32 bytes): index range, the part's material triple and the blade
// density (per square metre, already multiplied by the cell LOD multiplier and the user density) per slot.
struct FoliagePart
{
    uint startIndex;
    uint indexCount;
    uint materials;     // 8 bits per slot
    uint multiMaterial;
    float3 density;
    uint pad;
};

// Indirect draw arguments plus the raw append counter.
struct FoliageArgs
{
    uint vertexCount;
    uint instanceCount;
    uint firstVertex;
    uint firstInstance;
    uint appended;
};

// Must match VoxelPass.FoliageMaterialGpu (96 bytes).
struct FoliageMaterial
{
    float2 scale;
    float scaleVariation;
    uint textureCount;
    uint type;
    uint pad0;
    uint pad1;
    uint pad2;
    uint colorSlots[8];
    uint normalSlots[8];
};

// Stock Random.hlsli (Park-Miller with a mask), kept bit-exact so blade placement matches stock.
struct RandomGenerator
{
    int seed;

    [mutating] void setSeed(uint value)
    {
        seed = int(value);
        cycle();
    }

    [mutating] void cycle()
    {
        seed ^= 123459876;
        int k = seed / 127773;
        seed = 16807 * (seed - k * 127773) - 2836 * k;
        if (seed < 0)
            seed += 2147483647;
        seed ^= 123459876;
    }

    [mutating] float getFloat()
    {
        cycle();
        return (1.0 / 2147483647.0) * float(seed);
    }

    [mutating] int getInt()
    {
        cycle();
        return seed;
    }

    [mutating] float getFloatRange(float low, float high)
    {
        float v = getFloat();
        return low * (1.0 - v) + high * v;
    }
};

float3 unpackVoxelNormal(uint packed)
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

uint packOctahedral(float3 n)
{
    n /= max(abs(n.x) + abs(n.y) + abs(n.z), 1e-6);
    float2 e = n.z >= 0.0 ? n.xy : (1.0 - abs(n.yx)) * float2(n.x >= 0.0 ? 1.0 : -1.0, n.y >= 0.0 ? 1.0 : -1.0);
    uint2 q = uint2(saturate(e * 0.5 + 0.5) * 65535.0 + 0.5);
    return q.x | (q.y << 16);
}

// 8:8 octahedral normal (blade orientation only; ~1 degree error).
uint packOctahedral8(float3 n)
{
    n /= max(abs(n.x) + abs(n.y) + abs(n.z), 1e-6);
    float2 e = n.z >= 0.0 ? n.xy : (1.0 - abs(n.yx)) * float2(n.x >= 0.0 ? 1.0 : -1.0, n.y >= 0.0 ? 1.0 : -1.0);
    uint2 q = uint2(saturate(e * 0.5 + 0.5) * 255.0 + 0.5);
    return q.x | (q.y << 8);
}

float3 unpackOctahedral8(uint packed)
{
    float2 e = float2(packed & 0xFFu, (packed >> 8) & 0xFFu) / 255.0 * 2.0 - 1.0;
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    if (n.z < 0.0)
        n.xy = (1.0 - abs(n.yx)) * float2(n.x >= 0.0 ? 1.0 : -1.0, n.y >= 0.0 ? 1.0 : -1.0);
    return normalize(n);
}

// Stock grass distance thinning (GrassFoliage.hlsli): at distance band `part` blade `id` is skipped. The kept set
// only shrinks as the band grows, so generation can drop the blades skipped at a cell's nearest band.
bool getSkip(uint id, int part)
{
    static const int skips[16] = { 0, 4, 4, 2, -4, -8, -8, -16, -16, -32, -32, -32, -32, -32, -32, -32 };
    int numSkips = skips[clamp(part, 0, 15)];
    if (numSkips > 0)
        return id % uint(numSkips) == 0;
    if (numSkips < 0)
        return (id + 1u) % uint(-numSkips) != 0;
    return false;
}

float3 unpackOctahedral(uint packed)
{
    float2 e = float2(packed & 0xFFFF, packed >> 16) / 65535.0 * 2.0 - 1.0;
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    if (n.z < 0.0)
        n.xy = (1.0 - abs(n.yx)) * float2(n.x >= 0.0 ? 1.0 : -1.0, n.y >= 0.0 ? 1.0 : -1.0);
    return normalize(n);
}

