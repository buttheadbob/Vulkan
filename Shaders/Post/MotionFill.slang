// Fills a complete FSR motion-vector texture: previous UV minus current UV at render resolution, with the
// projection jitter excluded (AMD's FSR 3.1 sample convention; the dispatch scale is the render size).
// Model pixels keep the velocity they wrote, every other pixel is reprojected from depth and the camera (the same
// math as Post/Taa.slang motionAt). TAA can fall back to depth in its own shader, but FSR reads the texture
// directly and cannot interpret the -100 "unset" sentinel.
import Common.Bindless;
import Common.Environment;

struct PushConstants
{
    uint depthTexture;
    uint velocityTexture;
    FrameConstants* frame;
    float deadzonePixels; // sub-pixel motion below this is reprojection noise; snap it to zero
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

// NDC (current - previous, Vulkan Y-down) to FSR's UV motion (previous - current): UV = NDC * 0.5 + 0.5.
float2 fsrMotion(float2 ndcCurrentMinusPrevious)
{
    return -0.5 * ndcCurrentMinusPrevious;
}

// Sub-pixel reprojection noise (depth/jitter precision) makes FSR treat static pixels as moving: its motion
// divergence then rejects the history and high-contrast block seams shimmer. Snapping sub-pixel motion to zero
// is invisible (it is below one output pixel) and keeps the history stable.
float2 stabilizeMotion(float2 uvMotion, float2 renderSize, float deadzonePixels)
{
    float2 pixels = uvMotion * renderSize;
    return dot(pixels, pixels) < deadzonePixels * deadzonePixels ? float2(0.0, 0.0) : uvMotion;
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    FrameConstants frame = *push.frame;
    float2 renderSize = frame.backgroundParams.yz;
    float2 written = sampleTextureLevel(push.velocityTexture, SamplerSlot.PointClamp, input.uv, 0.0).xy;
    if (written.x > -50.0)
        return float4(stabilizeMotion(fsrMotion(written), renderSize, push.deadzonePixels), 0.0, 0.0);

    float depth = sampleTextureLevel(push.depthTexture, SamplerSlot.PointClamp, input.uv, 0.0).r;
    float4 clip = float4(input.uv * 2.0 - 1.0, depth, 1.0);
    float4 world = float4(dot(clip, frame.invViewProj0), dot(clip, frame.invViewProj1),
                          dot(clip, frame.invViewProj2), dot(clip, frame.invViewProj3));
    float4 previousPosition = float4(world.xyz + frame.cameraDelta.xyz * world.w, world.w);
    float4 previousClip = float4(dot(previousPosition, frame.prevViewProj0), dot(previousPosition, frame.prevViewProj1),
                                 dot(previousPosition, frame.prevViewProj2), dot(previousPosition, frame.prevViewProj3));
    float2 currentNdc = clip.xy - frame.jitter.xy;
    float2 previousNdc = previousClip.xy / (abs(previousClip.w) > 1e-6 ? previousClip.w : 1e-6);
    float2 motion = fsrMotion(currentNdc - previousNdc);
    return float4(stabilizeMotion(motion, renderSize, push.deadzonePixels), 0.0, 0.0);
}
