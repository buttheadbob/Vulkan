// Temporal anti-aliasing resolve. Runs at output resolution on the linear HDR resolve (Post/Composite.slang
// resolveMain), accumulating into an RGBA16F history before tonemapping:
// - motion: models write their own NDC motion into the velocity target; everything else (terrain, sky, grass,
//   atmosphere) is reprojected from the scene depth and the camera (static-world assumption);
// - history: Catmull-Rom (5-tap bilinear approximation) sampled at the reprojected position;
// - rejection: the history is clipped towards the 3x3 neighbourhood's min/max in YCoCg, dropped when the
//   reprojected position leaves the screen or the history is invalid, and faded by the OIT reactive mask;
// - blend: 1/10 of the current frame, weighted by exposed/tonemapped luminance (HDR highlights count less).
// Temporal upscaling (inputSize < outputSize): the resolve is at the scene resolution. Each output pixel
// reconstructs the current frame from the 3x3 jittered scene samples around it (Gaussian ~ Blackman-Harris), takes
// the neighbourhood statistics from the same samples, and weights the current frame by how close the nearest
// sample lies to the output pixel centre, so detail accumulates over the jitter sequence.

import Common.Bindless;
import Common.Environment;

struct PushConstants
{
    FrameConstants* frame;
    uint currentTexture;   // tonemapped composite (sRGB view: samples are linear)
    uint historyTexture;   // previous TAA output (linear RGBA16F)
    uint velocityTexture;  // NDC motion (current - previous); x < -50 = unset
    uint depthTexture;     // resolved reverse-Z scene depth
    float2 outputSize;
    float2 inputSize;      // composite (scene) resolution; equals outputSize without upscaling
    uint historyValid;
    float currentWeight;
    uint debugMode;        // VULKAN_TAA_DEBUG=1: motion view (red = model motion, green = depth reprojection)
    uint reactiveTexture;  // OIT/transparency coverage (0 = none): those pixels must not smear
    uint exposureTexture;  // 1x1 auto-exposure target, used for the HDR luminance weighting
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

float3 rgbToYCoCg(float3 c)
{
    return float3(0.25 * c.r + 0.5 * c.g + 0.25 * c.b, 0.5 * c.r - 0.5 * c.b, -0.25 * c.r + 0.5 * c.g - 0.25 * c.b);
}

float3 yCoCgToRgb(float3 c)
{
    return float3(c.x + c.y - c.z, c.x + c.z, c.x - c.y - c.z);
}

// Catmull-Rom history sample with 5 bilinear taps (corners dropped).
float3 sampleHistory(float2 uv)
{
    float2 texSize = push.outputSize;
    float2 position = uv * texSize;
    float2 center = floor(position - 0.5) + 0.5;
    float2 f = position - center;
    float2 f2 = f * f;
    float2 f3 = f2 * f;
    float2 w0 = -0.5 * f3 + f2 - 0.5 * f;
    float2 w1 = 1.5 * f3 - 2.5 * f2 + 1.0;
    float2 w2 = -1.5 * f3 + 2.0 * f2 + 0.5 * f;
    float2 w3 = 0.5 * f3 - 0.5 * f2;
    float2 w12 = w1 + w2;
    float2 tc0 = (center - 1.0) / texSize;
    float2 tc3 = (center + 2.0) / texSize;
    float2 tc12 = (center + w2 / w12) / texSize;

    float3 result = 0.0;
    result += sampleTextureLevel(push.historyTexture, SamplerSlot.LinearClamp, float2(tc12.x, tc0.y), 0.0).rgb * (w12.x * w0.y);
    result += sampleTextureLevel(push.historyTexture, SamplerSlot.LinearClamp, float2(tc0.x, tc12.y), 0.0).rgb * (w0.x * w12.y);
    result += sampleTextureLevel(push.historyTexture, SamplerSlot.LinearClamp, float2(tc12.x, tc12.y), 0.0).rgb * (w12.x * w12.y);
    result += sampleTextureLevel(push.historyTexture, SamplerSlot.LinearClamp, float2(tc3.x, tc12.y), 0.0).rgb * (w3.x * w12.y);
    result += sampleTextureLevel(push.historyTexture, SamplerSlot.LinearClamp, float2(tc12.x, tc3.y), 0.0).rgb * (w12.x * w3.y);
    float weight = w12.x * w0.y + w0.x * w12.y + w12.x * w12.y + w3.x * w12.y + w12.x * w3.y;
    return max(result / max(weight, 1e-4), 0.0);
}

// NDC motion of the scene point under this pixel: the model's own motion if it wrote one, otherwise the camera
// reprojection of the depth (homogeneous, so sky pixels at infinite depth reproject by rotation only).
float2 motionAt(FrameConstants frame, float2 uv)
{
    float2 motion = sampleTextureLevel(push.velocityTexture, SamplerSlot.PointClamp, uv, 0.0).xy;
    if (motion.x > -50.0)
        return motion;

    float depth = sampleTextureLevel(push.depthTexture, SamplerSlot.PointClamp, uv, 0.0).r;
    float4 clip = float4(uv * 2.0 - 1.0, depth, 1.0);
    float4 world = float4(dot(clip, frame.invViewProj0), dot(clip, frame.invViewProj1),
                          dot(clip, frame.invViewProj2), dot(clip, frame.invViewProj3));
    float4 previousPosition = float4(world.xyz + frame.cameraDelta.xyz * world.w, world.w);
    float4 previousClip = float4(dot(previousPosition, frame.prevViewProj0), dot(previousPosition, frame.prevViewProj1),
                                 dot(previousPosition, frame.prevViewProj2), dot(previousPosition, frame.prevViewProj3));
    float2 currentNdc = clip.xy - frame.jitter.xy;
    float2 previousNdc = previousClip.xy / (abs(previousClip.w) > 1e-6 ? previousClip.w : 1e-6);
    return currentNdc - previousNdc;
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    FrameConstants frame = *push.frame;
    int2 pixel = int2(input.position.xy);
    if (push.debugMode == 1)
    {
        float2 written = sampleTextureLevel(push.velocityTexture, SamplerSlot.PointClamp, input.uv, 0.0).xy;
        float pixels = length(motionAt(frame, input.uv) * 0.5 * push.outputSize);
        float level = saturate(pixels / 64.0);
        return written.x > -50.0 ? float4(level, 0.1, 0.0, 1.0) : float4(0.0, level, 0.1, 1.0);
    }
    // VULKAN_TAA_DEBUG=2: raw values, display-referred (alpha 0 bypasses exposure/tonemap).
    // r = motion pixels / 64, g = model velocity written (1) or sentinel (0), b = depth * 100.
    if (push.debugMode == 2)
    {
        float2 written = sampleTextureLevel(push.velocityTexture, SamplerSlot.PointClamp, input.uv, 0.0).xy;
        float depth = sampleTextureLevel(push.depthTexture, SamplerSlot.PointClamp, input.uv, 0.0).r;
        float pixels = length(motionAt(frame, input.uv) * 0.5 * push.outputSize);
        return float4(saturate(pixels / 64.0), written.x > -50.0 ? 1.0 : 0.0, saturate(depth * 100.0), 0.0);
    }
    // VULKAN_TAA_DEBUG=3: signed motion in render pixels, display-referred: r = 0.5 + x/8, g = 0.5 + y/8
    // (x right, y down, previous minus current like FSR's input), b = 1 where the model wrote its own velocity.
    if (push.debugMode == 3)
    {
        float2 written = sampleTextureLevel(push.velocityTexture, SamplerSlot.PointClamp, input.uv, 0.0).xy;
        float2 pixels = -0.5 * motionAt(frame, input.uv) * push.inputSize;
        return float4(saturate(0.5 + pixels / 8.0), written.x > -50.0 ? 1.0 : 0.0, 0.0);
    }
    float3 current;
    float currentAlpha = 1.0;
    float3 neighbourhoodMin = 1e9;
    float3 neighbourhoodMax = -1e9;
    float confidence = 1.0;
    bool upscale = any(push.inputSize != push.outputSize);
    if (!upscale)
    {
        float4 currentSample = textures[NonUniformResourceIndex(push.currentTexture)].Load(int3(pixel, 0));
        current = currentSample.rgb;
        currentAlpha = currentSample.a;
        // Display-referred debug views carry alpha 0: copy them through untouched, never into the history.
        if (currentAlpha < 0.5)
            return float4(current, 0.0);
        if (push.historyValid == 0)
            return float4(current, currentAlpha);

        // Neighbourhood min/max in YCoCg (Karis clipping): a tighter, more stable history bound than mean/sigma.
        int2 size = int2(push.outputSize);
        [unroll]
        for (int y = -1; y <= 1; y++)
        {
            [unroll]
            for (int x = -1; x <= 1; x++)
            {
                int2 p = clamp(pixel + int2(x, y), int2(0, 0), size - 1);
                float3 c = rgbToYCoCg(textures[NonUniformResourceIndex(push.currentTexture)].Load(int3(p, 0)).rgb);
                neighbourhoodMin = min(neighbourhoodMin, c);
                neighbourhoodMax = max(neighbourhoodMax, c);
            }
        }
    }
    else
    {
        // Output pixel centre in the jittered scene pixel grid (geometry moved by +jitter in NDC).
        float2 scenePosition = input.uv * push.inputSize + frame.jitter.xy * 0.5 * push.inputSize;
        int2 nearest = int2(floor(scenePosition));
        int2 size = int2(push.inputSize);
        float2 outputPerScene = push.outputSize / push.inputSize;
        float2 frac = scenePosition - floor(scenePosition);
        // 4x4 Catmull-Rom reconstruction of the low-resolution scene at the output pixel: unlike the old 3x3
        // Gaussian it keeps thin grid lines and edges (slight negative lobes), at 16 bilinear-free loads.
        float2 f2 = frac * frac;
        float2 f3 = f2 * frac;
        float4 wx = float4(-0.5 * f3.x + f2.x - 0.5 * frac.x,
                           1.5 * f3.x - 2.5 * f2.x + 1.0,
                           -1.5 * f3.x + 2.0 * f2.x + 0.5 * frac.x,
                           0.5 * f3.x - 0.5 * f2.x);
        float4 wy = float4(-0.5 * f3.y + f2.y - 0.5 * frac.y,
                           1.5 * f3.y - 2.5 * f2.y + 1.0,
                           -1.5 * f3.y + 2.0 * f2.y + 0.5 * frac.y,
                           0.5 * f3.y - 0.5 * f2.y);
        int2 base = int2(floor(scenePosition)) - 1;
        Texture2D currentTex = textures[NonUniformResourceIndex(push.currentTexture)];
        float3 sum = 0.0;
        float weightSum = 0.0;
        float nearestDistance = 1e9;
        [unroll]
        for (int y = 0; y < 4; y++)
        {
            [unroll]
            for (int x = 0; x < 4; x++)
            {
                int2 p = clamp(base + int2(x, y), int2(0, 0), size - 1);
                float3 c = currentTex.Load(int3(p, 0)).rgb;
                float weight = wx[x] * wy[y];
                sum += c * weight;
                weightSum += weight;
                float3 ycocg = rgbToYCoCg(c);
                neighbourhoodMin = min(neighbourhoodMin, ycocg);
                neighbourhoodMax = max(neighbourhoodMax, ycocg);
                // Distance in output pixels: a sample on the output pixel centre gives full confidence.
                float2 offset = (float2(p) + 0.5) - scenePosition;
                nearestDistance = min(nearestDistance, dot(offset * outputPerScene, offset * outputPerScene));
            }
        }
        float4 centreSample = currentTex.Load(int3(clamp(nearest, int2(0, 0), size - 1), 0));
        currentAlpha = centreSample.a;
        if (currentAlpha < 0.5)
            return float4(centreSample.rgb, 0.0);
        current = max(sum / max(weightSum, 1e-4), 0.0);
        confidence = exp(-2.29 * nearestDistance);
        if (push.historyValid == 0)
            return float4(current, currentAlpha);
    }

    float2 uv = input.uv;
    float2 motion = motionAt(frame, uv);
    if (upscale)
    {
        // Sub-pixel depth/velocity noise is reprojection noise, not motion: snap it to zero so the upscaled
        // history stays locked on static block seams (below one render pixel it is invisible).
        float2 motionPixels = motion * 0.5 * push.inputSize;
        if (dot(motionPixels, motionPixels) < 0.25 * 0.25)
            motion = float2(0.0, 0.0);
    }
    float2 historyUv = uv - motion * 0.5;
    if (any(historyUv < 0.0) || any(historyUv > 1.0))
        return float4(current, currentAlpha);

    // OIT/transparency coverage: the resolve wrote it as a reactive mask. Fade the history out there instead of
    // relying on the neighbourhood clamp (glass/particles have no reliable motion vectors).
    float reactive = push.reactiveTexture != 0
        ? saturate(sampleTextureLevel(push.reactiveTexture, SamplerSlot.LinearClamp, uv, 0.0).r)
        : 0.0;

    // Min/max clipping: pull the history into the current neighbourhood box.
    float3 history = rgbToYCoCg(sampleHistory(historyUv));
    history = clamp(history, neighbourhoodMin, neighbourhoodMax);
    float3 currentYCoCg = rgbToYCoCg(current);

    // Luminance-weighted blend (Karis): bright, unstable samples count less. The resolve is linear HDR, so the
    // weight uses the exposed, tonemapped luminance instead of the raw radiance (1/(1+HDR) would freeze the
    // history on bright highlights).
    float exposure = push.exposureTexture != 0
        ? sampleTextureLevel(push.exposureTexture, SamplerSlot.PointClamp, float2(0.5, 0.5), 0.0).r
        : 1.0;
    float currentLuma = max(currentYCoCg.x * exposure, 0.0);
    float historyLuma = max(history.x * exposure, 0.0);
    // Upscaling: a sample far from this output pixel contributes little. The floor keeps the current frame
    // responsive; a low floor (0.15) made the history dominate at 59 % (ghosting and a soft image).
    float currentWeight = push.currentWeight * (upscale ? max(confidence, 0.5) : 1.0);
    float historyWeight = (1.0 - currentWeight) * (1.0 - reactive);
    currentWeight /= 1.0 + currentLuma / (1.0 + currentLuma);
    historyWeight /= 1.0 + historyLuma / (1.0 + historyLuma);
    if (historyWeight <= 1e-6)
        return float4(current, currentAlpha);
    float3 resolved = (currentYCoCg * currentWeight + history * historyWeight) / (currentWeight + historyWeight);
    return float4(max(yCoCgToRgb(resolved), 0.0), currentAlpha);
}
