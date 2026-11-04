// Object highlight outline (stock MyHighlight + Postprocess/Blur.hlsl with the exponential density): the
// highlighted parts are drawn as solid colour into a mask (Model.slang fragmentHighlight; alpha = colour alpha + 1
// where covered), blurred separably with stock weights rate * exp(-rate * |offset|) for offsets 1..thickness (the
// centre tap is excluded, as in stock), and blended over the final image: outside the silhouette additively (the
// glow), inside with the blurred colour's alpha (stock BlendTransparent; the default contour alpha is 0.05).

import Common.Bindless;

struct PushConstants
{
    uint source;      // horizontal: mask; vertical: horizontal result
    uint mask;        // unblurred mask (coverage)
    int radius;       // stock round(thickness), 1..32
    float rate;       // stock exponential weight parameter (0.25)
    uint vertical;    // 0: horizontal pass into the intermediate, 1: vertical pass blended into the backbuffer
    uint encodeSrgb;  // UNORM backbuffer: encode the output
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

struct VertexOutput
{
    float4 position : SV_Position;
};

[shader("vertex")]
VertexOutput vertexMain(uint vertexId : SV_VertexID)
{
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    VertexOutput output;
    output.position = float4(uv * 2.0 - 1.0, 0.0, 1.0);
    return output;
}

float4 loadTexel(uint texture, int2 pixel, int2 size)
{
    if (any(pixel < 0) || any(pixel >= size))
        return 0.0;
    return textures[NonUniformResourceIndex(texture)].Load(int3(pixel, 0));
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    int2 pixel = int2(input.position.xy);
    uint width, height;
    textures[NonUniformResourceIndex(push.source)].GetDimensions(width, height);
    int2 size = int2(width, height);
    int2 step = push.vertical != 0 ? int2(0, 1) : int2(1, 0);

    float4 sum = 0.0;
    for (int offset = 1; offset <= push.radius; offset++)
    {
        float weight = push.rate * exp(-push.rate * offset);
        float4 a = loadTexel(push.source, pixel + step * offset, size);
        float4 b = loadTexel(push.source, pixel - step * offset, size);
        if (push.vertical == 0)
        {
            // Mask alpha is colour alpha + 1 where covered.
            a.a = a.a > 0.0 ? a.a - 1.0 : 0.0;
            b.a = b.a > 0.0 ? b.a - 1.0 : 0.0;
        }
        sum += (a + b) * weight;
    }
    if (push.vertical == 0)
        return sum;

    // Premultiplied output, blend One / OneMinusSrcAlpha: outside = additive glow, inside = stock transparent blend.
    bool covered = loadTexel(push.mask, pixel, size).a > 0.0;
    float alpha = covered ? saturate(sum.a) : 0.0;
    float3 color = covered ? sum.rgb * alpha : sum.rgb;
    if (push.encodeSrgb != 0)
        color = pow(max(color, 0.0), 1.0 / 2.2);
    return float4(color, alpha);
}
