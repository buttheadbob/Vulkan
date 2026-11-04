// Depth pyramid for two-phase occlusion culling (Scene/Culling.slang, occlusionPhase 2). Reverse-Z: smaller is
// farther, so every texel keeps the MIN (farthest) depth of the area it covers, which keeps the test conservative.
// Mips live in one plain buffer (float per texel, mip m at offset[m]); mip 0 is half the scene resolution, rounded
// up, and each source range includes the extra row/column of odd sizes.

import Common.Bindless;

struct PushConstants
{
    float* source;      // previous mip (0: read the depth texture instead)
    float* destination;
    uint depthSlot;     // bindless slot of the single-sample scene depth (first pass)
    uint sourceWidth;
    uint sourceHeight;
    uint width;
    uint height;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

float loadSource(uint x, uint y)
{
    if (push.source == nullptr)
        return textures[NonUniformResourceIndex(push.depthSlot)].Load(int3(int(x), int(y), 0)).r;
    return push.source[y * push.sourceWidth + x];
}

[shader("compute")]
[numthreads(8, 8, 1)]
void buildMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.width || id.y >= push.height)
        return;
    uint x0 = id.x * push.sourceWidth / push.width;
    uint x1 = min(((id.x + 1) * push.sourceWidth + push.width - 1) / push.width, push.sourceWidth);
    uint y0 = id.y * push.sourceHeight / push.height;
    uint y1 = min(((id.y + 1) * push.sourceHeight + push.height - 1) / push.height, push.sourceHeight);
    float farthest = 1.0;
    for (uint y = y0; y < y1; y++)
    {
        for (uint x = x0; x < x1; x++)
            farthest = min(farthest, loadSource(x, y));
    }
    push.destination[id.y * push.width + id.x] = farthest;
}
