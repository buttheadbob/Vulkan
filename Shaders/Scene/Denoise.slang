// Spatiotemporal variance-guided denoiser (SVGF-style) for the stochastic ray-traced terms (GI, AO), shared by both.
//
// The trace pass writes a noisy per-texel estimate (raw). Per frame:
//   temporalMain  reprojects the previous frame (depth + normal consistency), accumulates colour and the first/second
//                 luminance moments with an alpha of max(1 / history length, alphaMin), clamps incoming samples to the
//                 history's own variance (fireflies), and estimates the variance (temporal once the history is long enough,
//                 spatial 5x5 for fresh pixels). Writes: accumulated colour (rgb) + variance (a), moments (m1, m2, length),
//                 guide (normal.xyz, view depth) of this frame.
//   atrousMain    one iteration of a 5x5 a-trous wavelet filter (step 1, 2, 4 texels) with edge-stopping on depth, normal
//                 and luminance, the luminance tolerance scaled by the filtered standard deviation: noisy pixels (little
//                 history, disocclusions) are blurred widely, converged ones stay sharp. The first iteration's output is the
//                 next frame's history (SVGF); the last writes the consumer's texture (rgb, a = view depth).
// One pixel of full resolution represents each texel: its centre (the trace uses the same pixel), so the normal / depth
// used here describe what was traced.

import Common.Bindless;
import Common.Environment;

struct PushConstants
{
    FrameConstants* frame;
    uint2* rawBuffer;       // temporal: the estimate as a buffer (four half floats per texel) instead of rawTexture
    uint rawTexture;        // temporal: this frame's noisy estimate (rgb)
    uint inputTexture;      // atrous: previous iteration (rgb, a = variance)
    uint historyTexture;    // temporal: accumulated colour of the previous frame (0 = none)
    uint momentsTexture;    // temporal: previous moments
    uint guideTexture;      // temporal: previous guide; atrous: this frame's guide
    uint depthTexture;      // full-resolution reverse-Z depth
    uint gbufferTexture;    // full-resolution G-buffer (xyz normal * 0.5 + 0.5)
    uint step;              // full-resolution pixels per texel
    uint iteration;         // atrous: 0, 1, 2 (sample distance 1, 2, 4 texels)
    uint finalPass;         // atrous: write the view depth into alpha for the consumer
    uint rawWidth;          // size of the estimate
    uint rawHeight;
    float alphaMin;         // lowest blend weight of a new sample (longest averaging window)
    float sigmaLuma;        // luminance edge-stopping tolerance in standard deviations
    float maxRadiance;      // clamp of a raw sample without usable history
    float varianceFloor;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

struct VertexOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
VertexOutput vertexMain(uint vertexId : SV_VertexID)
{
    VertexOutput output;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    output.uv = uv;
    output.position = float4(uv * 2.0 - 1.0, 0.0, 1.0);
    return output;
}

float lumaOf(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

float4 loadRaw(int2 texel)
{
    if (push.rawBuffer == nullptr)
        return textures[NonUniformResourceIndex(push.rawTexture)].Load(int3(texel, 0));
    uint2 p = push.rawBuffer[uint(texel.y) * push.rawWidth + uint(texel.x)];
    return float4(f16tof32(p.x & 0xffffu), f16tof32(p.x >> 16), f16tof32(p.y & 0xffffu), f16tof32(p.y >> 16));
}

struct TemporalOutput
{
    float4 color : SV_Target0;   // rgb accumulated, a variance
    float4 moments : SV_Target1; // m1, m2, history length, 0
    float4 guide : SV_Target2;   // normal.xyz, view depth (0 = no surface)
};

[shader("fragment")]
TemporalOutput temporalMain(VertexOutput input)
{
    FrameConstants* frame = push.frame;
    TemporalOutput result;
    result.color = float4(0.0, 0.0, 0.0, 0.0);
    result.moments = float4(0.0, 0.0, 0.0, 0.0);
    result.guide = float4(0.0, 0.0, 1.0, 0.0);

    uint fullWidth, fullHeight;
    textures[NonUniformResourceIndex(push.depthTexture)].GetDimensions(fullWidth, fullHeight);
    int2 texel = int2(input.position.xy);
    int2 pixel = min(texel * int(push.step) + int(push.step / 2u), int2(fullWidth - 1, fullHeight - 1));
    float depth = textures[NonUniformResourceIndex(push.depthTexture)].Load(int3(pixel, 0)).r;
    if (depth <= 0.0)
        return result; // sky

    float2 uv = (float2(pixel) + 0.5) / float2(fullWidth, fullHeight);
    float4 clip = float4(uv * 2.0 - 1.0, depth, 1.0);
    float4 world = float4(dot(clip, frame->invViewProj0), dot(clip, frame->invViewProj1),
                          dot(clip, frame->invViewProj2), dot(clip, frame->invViewProj3));
    float3 position = world.xyz / world.w;
    float viewDepth = dot(position, frame->cameraForward.xyz);
    float4 gbuffer = textures[NonUniformResourceIndex(push.gbufferTexture)].Load(int3(pixel, 0));
    if (dot(gbuffer.xyz, gbuffer.xyz) < 0.01)
        return result;
    float3 normal = normalize(gbuffer.xyz * 2.0 - 1.0);
    if (dot(normal, -position) < 0.0)
        normal = -normal;
    result.guide = float4(normal, viewDepth);

    float4 rawSample = loadRaw(texel);
    float3 raw = rawSample.rgb;
    // Checkerboard tracing (Scene/RtGi.slang): alpha 0.5 = not traced this frame. The history carries the texel; a
    // fresh texel (no history) takes the mean of its traced axial neighbours.
    bool skipped = abs(rawSample.a - 0.5) < 0.25;

    // ---- reproject the history (4 bilinear taps, each checked for depth and normal consistency) ----
    float3 history = float3(0.0, 0.0, 0.0);
    float m1History = 0.0;
    float m2History = 0.0;
    float lengthHistory = 0.0;
    float weightSum = 0.0;
    if (push.historyTexture != 0u)
    {
        float4 previous = float4(position + frame->cameraDelta.xyz, 1.0);
        float4 previousClip = float4(dot(previous, frame->prevViewProj0), dot(previous, frame->prevViewProj1),
                                     dot(previous, frame->prevViewProj2), dot(previous, frame->prevViewProj3));
        if (previousClip.w > 1e-3)
        {
            float2 previousUv = previousFrameUv(*frame, previousClip);
            if (all(previousUv > 0.0) && all(previousUv < 1.0))
            {
                uint width, height;
                textures[NonUniformResourceIndex(push.historyTexture)].GetDimensions(width, height);
                float2 p = previousUv * float2(width, height) - 0.5;
                int2 base = int2(floor(p));
                float2 f = p - floor(p);
                float tolerance = 0.03 * previousClip.w + 0.05;
                [unroll]
                for (int dy = 0; dy <= 1; dy++)
                {
                    [unroll]
                    for (int dx = 0; dx <= 1; dx++)
                    {
                        int2 tap = clamp(base + int2(dx, dy), int2(0, 0), int2(width - 1, height - 1));
                        float4 guidePrevious = textures[NonUniformResourceIndex(push.guideTexture)].Load(int3(tap, 0));
                        if (abs(guidePrevious.a - previousClip.w) > tolerance || dot(guidePrevious.xyz, normal) < 0.85)
                            continue;
                        float w = (dx == 0 ? 1.0 - f.x : f.x) * (dy == 0 ? 1.0 - f.y : f.y);
                        float4 colorTap = textures[NonUniformResourceIndex(push.historyTexture)].Load(int3(tap, 0));
                        float4 momentTap = textures[NonUniformResourceIndex(push.momentsTexture)].Load(int3(tap, 0));
                        history += colorTap.rgb * w;
                        m1History += momentTap.x * w;
                        m2History += momentTap.y * w;
                        lengthHistory += momentTap.z * w;
                        weightSum += w;
                    }
                }
            }
        }
    }
    bool valid = weightSum > 0.01;
    if (valid)
    {
        float inv = 1.0 / weightSum;
        history *= inv;
        m1History *= inv;
        m2History *= inv;
        lengthHistory *= inv;
    }
    if (skipped)
    {
        if (valid)
        {
            result.color = float4(history, max(max(m2History - m1History * m1History, 0.0), push.varianceFloor));
            result.moments = float4(m1History, m2History, lengthHistory, 0.0);
            return result;
        }
        float3 neighbourSum = 0.0;
        float neighbourCount = 0.0;
        const int2 axial[4] = { int2(1, 0), int2(-1, 0), int2(0, 1), int2(0, -1) };
        [unroll]
        for (int n = 0; n < 4; n++)
        {
            int2 tap = clamp(texel + axial[n], int2(0, 0), int2(push.rawWidth - 1, push.rawHeight - 1));
            float4 neighbour = loadRaw(tap);
            if (neighbour.a > 0.75)
            {
                neighbourSum += neighbour.rgb;
                neighbourCount += 1.0;
            }
        }
        raw = neighbourCount > 0.0 ? neighbourSum / neighbourCount : float3(0.0, 0.0, 0.0);
    }

    // ---- firefly clamp: a sample far outside what this pixel's history says is possible is pulled in ----
    float sigmaHistory = sqrt(max(m2History - m1History * m1History, 0.0));
    if (valid && lengthHistory >= 4.0)
    {
        float range = 3.0 * sigmaHistory + 0.05;
        raw = clamp(raw, history - range, history + range);
    }
    else
    {
        raw = clamp(raw, float3(-push.maxRadiance), float3(push.maxRadiance));
    }

    // ---- accumulate ----
    float alpha = valid ? max(1.0 / (lengthHistory + 1.0), push.alphaMin) : 1.0;
    float3 color = valid ? lerp(history, raw, alpha) : raw;
    float l = lumaOf(raw);
    float m1 = valid ? lerp(m1History, l, alpha) : l;
    float m2 = valid ? lerp(m2History, l * l, alpha) : l * l;
    float newLength = valid ? min(lengthHistory + 1.0, 255.0) : 1.0;

    float variance;
    if (newLength >= 4.0)
        variance = max(m2 - m1 * m1, 0.0);
    else
    {
        // Fresh pixel: spatial estimate from the raw samples around it (5x5).
        float sum = 0.0;
        float sumSquares = 0.0;
        float count = 0.0;
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                int2 tap = clamp(texel + int2(dx, dy), int2(0, 0), int2(push.rawWidth - 1, push.rawHeight - 1));
                float lt = lumaOf(loadRaw(tap).rgb);
                sum += lt;
                sumSquares += lt * lt;
                count += 1.0;
            }
        }
        float mean = sum / count;
        variance = max(sumSquares / count - mean * mean, 0.0);
    }
    variance = max(variance, push.varianceFloor);

    result.color = float4(color, variance);
    result.moments = float4(m1, m2, newLength, 0.0);
    return result;
}

[shader("fragment")]
float4 atrousMain(VertexOutput input) : SV_Target0
{
    uint width, height;
    textures[NonUniformResourceIndex(push.inputTexture)].GetDimensions(width, height);
    int2 texel = int2(input.position.xy);
    float4 center = textures[NonUniformResourceIndex(push.inputTexture)].Load(int3(texel, 0));
    float4 guide = textures[NonUniformResourceIndex(push.guideTexture)].Load(int3(texel, 0));
    if (guide.a <= 0.0)
        return float4(center.rgb, 0.0); // sky / no surface: view depth 0 never matches a fragment

    // Standard deviation at the centre from the variance filtered with its four neighbours (SVGF uses 3x3): a single noisy
    // variance estimate would make the luminance tolerance itself noisy.
    const int2 axial[4] = { int2(1, 0), int2(-1, 0), int2(0, 1), int2(0, -1) };
    float varianceSum = center.a * 4.0;
    [unroll]
    for (int n = 0; n < 4; n++)
    {
        int2 tap = clamp(texel + axial[n], int2(0, 0), int2(width - 1, height - 1));
        varianceSum += textures[NonUniformResourceIndex(push.inputTexture)].Load(int3(tap, 0)).a * 2.0;
    }
    float sigma = sqrt(max(varianceSum / 12.0, 0.0));
    float centerLuma = lumaOf(center.rgb);

    const float kernel[5] = { 1.0 / 16.0, 1.0 / 4.0, 3.0 / 8.0, 1.0 / 4.0, 1.0 / 16.0 };
    int stride = 1 << push.iteration;
    // The centre is loaded already (all its edge weights are 1). The four corners are left out: 1.6 % of the kernel's weight
    // for 8 of the fetches, and this pass is limited by its fetches.
    float centerWeight = kernel[2] * kernel[2];
    float3 colorSum = center.rgb * centerWeight;
    float varianceOut = center.a * centerWeight * centerWeight;
    float weightSum = centerWeight;
    [unroll]
    for (int dy = -2; dy <= 2; dy++)
    {
        [unroll]
        for (int dx = -2; dx <= 2; dx++)
        {
            if ((dx == 0 && dy == 0) || abs(dx) + abs(dy) == 4)
                continue;
            int2 tap = texel + int2(dx, dy) * stride;
            if (any(tap < int2(0, 0)) || any(tap >= int2(width, height)))
                continue;
            float4 q = textures[NonUniformResourceIndex(push.inputTexture)].Load(int3(tap, 0));
            float4 gq = textures[NonUniformResourceIndex(push.guideTexture)].Load(int3(tap, 0));
            if (gq.a <= 0.0)
                continue;
            float distance = length(float2(dx, dy) * float(stride));
            float depthWeight = exp(-abs(gq.a - guide.a) / (0.02 * guide.a * max(distance, 1.0) + 1e-3));
            float normalWeight = pow(saturate(dot(guide.xyz, gq.xyz)), 64.0);
            float lumaWeight = exp(-abs(centerLuma - lumaOf(q.rgb)) / (push.sigmaLuma * sigma + 1e-4));
            float w = kernel[dx + 2] * kernel[dy + 2] * depthWeight * normalWeight * lumaWeight;
            colorSum += q.rgb * w;
            varianceOut += q.a * w * w;
            weightSum += w;
        }
    }
    float3 color = colorSum / weightSum;
    float variance = varianceOut / (weightSum * weightSum);
    return float4(color, push.finalPass != 0u ? guide.a : variance);
}
