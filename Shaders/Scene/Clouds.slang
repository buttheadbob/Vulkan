// Planet cloud layers. Port of the stock Transparent/Clouds/Clouds.hlsl: the layer model is a
// scaled/rotated sphere; the color texture is sampled at the mesh UV, the alpha mask at uv * 2,
// alpha fades with distance, and the cloud color is lit with the same cheap directional term as
// the stock shader. Layers blend after the atmosphere into the HDR scene with depth testing.

import Common.Bindless;
import Common.Environment;

struct CloudVertex
{
    [[vk::location(0)]] float4 position;
    [[vk::location(1)]] float2 uv;
    [[vk::location(2)]] uint packedNormal;
};

struct PushConstants
{
    FrameConstants* frame;
    float4 world0;
    float4 world1;
    float4 world2;
    float4 world3;
    float4 color;
    uint colorTexture;
    uint alphaTexture;
    float layerScale;
    uint debugMode;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

struct VertexOutput
{
    float4 position : SV_Position;
    float3 normal : TEXCOORD0;
    float2 uv : TEXCOORD1;
    float3 worldPosition : TEXCOORD2;
};

// Same packing as the model normal stream and Voxel.slang.
float3 unpackNormal(uint packed)
{
    uint2 p = uint2(packed & 0xFFFF, packed >> 16);
    float zsign = -1.0;
    if (p.x > 32767)
    {
        zsign = 1.0;
        p.x &= 0x7FFF;
    }
    float2 xy = float2(p) / 32767.0;
    xy = 2.0 * xy - 1.0;
    return float3(xy, zsign * sqrt(saturate(1.0 - dot(xy, xy))));
}

[shader("vertex")]
VertexOutput vertexMain(CloudVertex vertex)
{
    float4 world = float4(dot(vertex.position, push.world0),
                          dot(vertex.position, push.world1),
                          dot(vertex.position, push.world2),
                          1.0);
    // world0..2 are the columns of the row-vector world matrix (positions use dot(p, worldN)), so the
    // matching direction transform is mul(v, transpose(rows)); without the transpose, normals and
    // tangents got the inverse rotation on every non-axis-aligned grid.
    float3x3 rotation = transpose(float3x3(push.world0.xyz, push.world1.xyz, push.world2.xyz));
    float3 normal = normalize(mul(unpackNormal(vertex.packedNormal), rotation));

    VertexOutput output;
    output.position = float4(dot(world, push.frame->viewProj0),
                             dot(world, push.frame->viewProj1),
                             dot(world, push.frame->viewProj2),
                             dot(world, push.frame->viewProj3));
    output.normal = normal;
    output.uv = vertex.uv;
    output.worldPosition = world.xyz;
    return output;
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    float alpha = sampleTexture(push.alphaTexture, SamplerSlot.LinearWrap, input.uv * 2.0).r *
                  push.color.w * 0.5;
    if (alpha < 0.001)
        discard;

    float distance = length(input.worldPosition);
    float scale = max(push.layerScale, 1.0);
    alpha *= pow(min(distance / (scale / 12.0), 1.0), 3.0);

    float3 cloudColor = sampleTexture(push.colorTexture, SamplerSlot.AnisotropicWrap, input.uv).rgb *
                        push.color.rgb;
    float shading = pow(saturate(-dot(input.normal, push.frame->sunDirection.xyz) + 0.3), 3.0) + 0.001;
    if (push.debugMode == 1)
        return float4(1.0, 0.0, 0.0, saturate(alpha * 4.0));
    return float4(cloudColor * shading, saturate(alpha));
}
