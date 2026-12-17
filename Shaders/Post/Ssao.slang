// Screen-space ambient occlusion (horizon-style, in the spirit of the stock HBAO pass, which Space
// Engineers enables by default). Half resolution: each pixel reconstructs its camera-relative position from
// the resolved reverse-Z depth and its normal from the G-buffer, then marches 8 rotated directions x 4 steps
// within a world-space radius. The composite blurs it depth-aware and applies it mainly to ambient light.

import Common.Bindless;
import Common.Environment;
#if defined(RAY_TRACING)
import Common.Lighting;
#endif

struct PushConstants
{
    FrameConstants* frame;
    uint depthTexture;      // resolved reverse-Z scene depth
    uint normalTexture;     // G-buffer: xyz world normal * 0.5 + 0.5, w gloss
    float radius;           // world-space radius (m)
    float bias;             // angle bias (stock HBAO Bias)
    float intensity;
    float pixelScale;       // full-resolution pixels per metre at 1 m view distance
    float2 fullResolution;
    uint rtRays;            // ray-traced AO: rays per pixel (0 = screen-space AO); RAY_TRACING variant only
    float rtRadius;         // ray length (m)
    float power;            // AO exponent (stock HBAO+ PowerExponent)
    uint frameIndex;        // ray-traced AO: frame counter for the low-discrepancy sample sequence
    uint checkerboard;      // ray-traced AO: 1 = every other texel per frame (the SVGF history carries the others)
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

float3 reconstruct(FrameConstants frame, float2 uv, float depth)
{
    float4 clip = float4(uv * 2.0 - 1.0, depth, 1.0);
    float4 p = float4(dot(clip, frame.invViewProj0), dot(clip, frame.invViewProj1),
                      dot(clip, frame.invViewProj2), dot(clip, frame.invViewProj3));
    return p.xyz / p.w;
}

uint hash(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

float aoCore(VertexOutput input)
{
    FrameConstants frame = *push.frame;
    float depth = sampleTextureLevel(push.depthTexture, SamplerSlot.PointClamp, input.uv, 0.0).r;
    if (depth <= 0.0)
        return 1.0;

    float3 position = reconstruct(frame, input.uv, depth);
    float viewDistance = max(length(position), 0.05);
    float4 encoded = sampleTextureLevel(push.normalTexture, SamplerSlot.PointClamp, input.uv, 0.0);
    if (dot(encoded.xyz, encoded.xyz) < 0.01)
        return 1.0;
    float3 normal = normalize(encoded.xyz * 2.0 - 1.0);
    if (dot(normal, -position) < 0.0)
        normal = -normal;

    float rtAo = 1.0;
#if defined(RAY_TRACING)
    // Ray-traced AO (Phase 6): cosine-distributed rays over the hemisphere up to rtRadius with the alpha test; also sees
    // occluders off screen or hidden behind the surface in depth, which the screen-space march cannot. The pattern
    // changes every frame (seeded from the TAA jitter) so TAA averages the noise; the composite blurs depth-aware.
    if (push.rtRays > 0u && frame.tlas != 0)
    {
        uint2 rtPixel = uint2(input.position.xy);
        uint rtSeed = hash(rtPixel.x * 1973u + rtPixel.y * 9277u);
        float2 rtOffset = float2(float(rtSeed & 0xffffu), float(rtSeed >> 16)) / 65536.0;
        float3 tangent = normalize(abs(normal.y) < 0.99 ? cross(normal, float3(0, 1, 0)) : cross(normal, float3(1, 0, 0)));
        float3 bitangent = cross(normal, tangent);
        RayDesc ray;
        ray.Origin = position + normal * (0.01 + viewDistance * 2e-4);
        // The terrain acceleration structures are built from coarser clipmap cells than the rasterised terrain, so at distance
        // the visible surface can lie metres below the BLAS mesh: every ray then starts inside it and "hits" at once, which
        // blacked out whole mid-distance terrain areas (found with an isolated stock comparison, 2026-11-01). The ray starts
        // further out as the view distance grows (the AO term itself is hardly visible there).
        ray.TMin = min(viewDistance * 0.02, push.rtRadius * 0.6);
        ray.TMax = push.rtRadius;
        float hits = 0.0;
        for (uint r = 0u; r < push.rtRays; r++)
        {
            // R2 low-discrepancy sequence, scrambled per texel, advanced every frame (lower variance than hashed noise).
            float2 u = frac(rtOffset + float(push.frameIndex * push.rtRays + r) * float2(0.7548776662466927, 0.5698402909980532));
            float u1 = u.x;
            float sinTheta = sqrt(u1);
            float phi = 6.2831853 * u.y;
            ray.Direction = tangent * (cos(phi) * sinTheta) + bitangent * (sin(phi) * sinTheta) +
                            normal * sqrt(max(1.0 - u1, 0.0));
            if (rtOccluded(push.frame, ray))
                hits += 1.0;
        }
        rtAo = saturate(1.0 - push.intensity * 0.6 * hits / float(push.rtRays));
    }
#endif

    // Radius in full-resolution pixels; very distant pixels get a tiny radius and contribute little.
    float radiusPixels = min(push.radius * push.pixelScale / viewDistance, 96.0);
    if (radiusPixels < 1.0)
    {
        float farAo = pow(rtAo, push.power);
        return farAo;
    }

    uint2 pixel = uint2(input.position.xy);
    uint seed = hash(pixel.x * 1973u + pixel.y * 9277u);
    float rotation = float(seed & 0xffffu) / 65536.0;
    float jitter = float((seed >> 16) & 0xffffu) / 65536.0;
    float2 invResolution = 1.0 / max(push.fullResolution, float2(1.0, 1.0));
    float radiusSq = push.radius * push.radius;

    const int Directions = 8;
    const int Steps = 4;
    float occlusion = 0.0;
    for (int d = 0; d < Directions; d++)
    {
        float angle = (d + rotation) * (6.2831853 / Directions);
        float2 direction = float2(cos(angle), sin(angle));
        for (int s = 0; s < Steps; s++)
        {
            float2 offset = direction * radiusPixels * ((s + jitter) / Steps);
            float2 sampleUv = input.uv + offset * invResolution;
            if (any(sampleUv < 0.0) || any(sampleUv > 1.0))
                continue;
            float sampleDepth = sampleTextureLevel(push.depthTexture, SamplerSlot.PointClamp, sampleUv, 0.0).r;
            if (sampleDepth <= 0.0)
                continue;
            float3 v = reconstruct(frame, sampleUv, sampleDepth) - position;
            float distanceSq = dot(v, v);
            float cosine = dot(normal, v) * rsqrt(max(distanceSq, 1e-6));
            float falloff = saturate(1.0 - distanceSq / radiusSq);
            occlusion += max(cosine - push.bias, 0.0) * falloff;
        }
    }

    // With ray-traced AO the screen-space term still covers what is not in the acceleration structures (grass blades,
    // foliage cards): the darker of the two.
    float ao = min(saturate(1.0 - push.intensity * occlusion / (Directions * Steps)), rtAo);
    ao = pow(ao, push.power);
    return ao;
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    // Ray-traced AO is 1-2 rays per half-resolution texel: this is the RAW estimate, accumulated and filtered by
    // Scene/Denoise.slang (SvgfDenoiser). The screen-space AO (no ray tracing) is smooth enough to be used as is.
    // Checkerboard (2026-12-17, as Scene/RtGi.slang): alpha 0.5 = not computed this frame, Scene/Denoise.slang keeps
    // the reprojected history.
    if (push.rtRays > 0u && push.checkerboard != 0u &&
        ((uint(input.position.x) + uint(input.position.y) + push.frameIndex) & 1u) != 0u)
        return float4(1.0, 1.0, 1.0, 0.5);
    float ao = aoCore(input);
    return float4(ao, ao, ao, 1.0);
}
