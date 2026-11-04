// Environment probe prefiltering (Phase 3 leftover): each mip >= 1 of the live probe cube is the radiance convolved
// with the specular lobe its gloss uses (composite: mip = (1 - gloss) * maxMip; stock Phong exponent
// (-10 / log2(gloss * 0.968 + 0.03))^2, Lighting.slang specularPhong), instead of a box-filtered downsample.
// Filtered importance sampling (Krivanek & Colbert): Phong-lobe samples around the normal (= view = reflection
// direction), each read from the box-filtered source chain at the mip matching its solid angle.

import Common.Bindless;

struct PushConstants
{
    uint source;        // bindless cube slot: box-filtered copy of the probe
    uint face;
    uint mip;
    uint sampleCount;
    float specExp;      // Phong exponent of this mip's gloss
    float resolution;   // source mip 0 size
    float sourceMips;
    float pad;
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

// Vulkan cube face orientation (s right, t down in the face image).
float3 faceDirection(uint face, float2 uv)
{
    float s = uv.x * 2.0 - 1.0;
    float t = uv.y * 2.0 - 1.0;
    if (face == 0u) return float3(1.0, -t, -s);
    if (face == 1u) return float3(-1.0, -t, s);
    if (face == 2u) return float3(s, 1.0, t);
    if (face == 3u) return float3(s, -1.0, -t);
    if (face == 4u) return float3(s, -t, 1.0);
    return float3(-s, -t, -1.0);
}

float radicalInverse(uint bits)
{
    bits = (bits << 16u) | (bits >> 16u);
    bits = ((bits & 0x55555555u) << 1u) | ((bits & 0xAAAAAAAAu) >> 1u);
    bits = ((bits & 0x33333333u) << 2u) | ((bits & 0xCCCCCCCCu) >> 2u);
    bits = ((bits & 0x0F0F0F0Fu) << 4u) | ((bits & 0xF0F0F0F0u) >> 4u);
    bits = ((bits & 0x00FF00FFu) << 8u) | ((bits & 0xFF00FF00u) >> 8u);
    return float(bits) * 2.3283064365386963e-10;
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    float3 n = normalize(faceDirection(push.face, input.uv));
    float3 up = abs(n.y) < 0.999 ? float3(0, 1, 0) : float3(1, 0, 0);
    float3 tangent = normalize(cross(up, n));
    float3 bitangent = cross(n, tangent);
    float texelSolidAngle = 4.0 * 3.14159265 / (6.0 * push.resolution * push.resolution);
    float maxLod = push.sourceMips - 1.0;

    float3 sum = 0.0;
    float weight = 0.0;
    for (uint i = 0u; i < push.sampleCount; i++)
    {
        float2 xi = float2(float(i) / float(push.sampleCount), radicalInverse(i));
        // Phong lobe around n: cos(theta) = xi^(1 / (n + 1)), pdf = (n + 1) / (2 pi) cos^n.
        float cosTheta = pow(xi.x, 1.0 / (push.specExp + 1.0));
        float sinTheta = sqrt(max(1.0 - cosTheta * cosTheta, 0.0));
        float phi = 6.2831853 * xi.y;
        float3 l = tangent * (cos(phi) * sinTheta) + bitangent * (sin(phi) * sinTheta) + n * cosTheta;
        float pdf = (push.specExp + 1.0) / 6.2831853 * pow(cosTheta, push.specExp);
        float sampleSolidAngle = 1.0 / (float(push.sampleCount) * max(pdf, 1e-6));
        float lod = clamp(0.5 * log2(sampleSolidAngle / texelSolidAngle) + 1.0, 0.0, maxLod);
        sum += sampleCube(push.source, SamplerSlot.LinearClamp, l, lod).rgb;
        weight += 1.0;
    }
    return float4(sum / max(weight, 1.0), 1.0);
}
