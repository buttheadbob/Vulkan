// Camera-facing transparent billboards (thruster flames, particles, glares) into the OIT targets.
// Positions are already camera-relative. One quad per instance, six vertices.

import Common.Bindless;
import Common.Environment;
import Common.Oit;

// Must match ClientPlugin/Render/Scene/BillboardPass.cs
struct BillboardInstance
{
    float4 p0;       // top-left
    float4 p1;       // top-right
    float4 p2;       // bottom-right
    float4 p3;       // bottom-left
    float4 color;    // linear RGBA (intensity already applied to RGB)
    float4 uvRect;   // xy: offset, zw: size
    uint texture;
    uint flags;      // 1: alpha cutout, 2: single-channel texture (BC4/R8), 64: triangle (see vertexMain), 128: clip space
    float alphaCutout;
    float softScale;     // stock SoftParticleDistanceScale (billboard x material)
};

struct PushConstants
{
    BillboardInstance* instances;
    FrameConstants* frame;
    uint count;
    uint depthTexture;   // main view: resolved reverse-Z scene depth (manual test + soft fade); 0 = probe
    float nearPlane;
    uint encodeSrgb;     // direct pass into a UNORM swapchain: encode the output to sRGB in the shader
    uint* visibility;    // main view: per actor record visible this frame (occlusion); null = off
    float2 depthScale;   // render-target pixel -> scene-depth pixel (LDR/PostPP draw at the swapchain size)
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

struct VertexOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
    float3 worldPosition : TEXCOORD1;
    float4 color : TEXCOORD2;
    uint texture : TEXCOORD3;
    uint flags : TEXCOORD4;
    float alphaCutout : TEXCOORD5;
    nointerpolation float softScale : TEXCOORD6;
};

[shader("vertex")]
VertexOutput vertexMain(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
{
    BillboardInstance billboard = push.instances[instanceId];
    float4 position;
    float2 uv;
    // Stock MyThrustFlameAnimator: flames of an occluded owner are not drawn (flags bits 8..31 = record + 1).
    uint record = billboard.flags >> 8;
    bool occluded = push.visibility != nullptr && record != 0 && push.visibility[record - 1] == 0;
    // Thruster point glows (flag 4) stand in for stock's per-flame occlusion query: the glow is dropped when the
    // scene is nearer than the nozzle at its centre pixel and around it (3x3, 2 px apart). Line flames are not
    // tested here, so a long flame from a hidden thruster still shows where it reaches past the hull.
    if (!occluded && (billboard.flags & 4u) != 0 && record != 0 && push.depthTexture != 0)
    {
        FrameConstants f = *push.frame;
        float4 center = float4((billboard.p0.xyz + billboard.p2.xyz) * 0.5, 1.0);
        float4 cc = float4(dot(center, f.viewProj0), dot(center, f.viewProj1), dot(center, f.viewProj2),
                           dot(center, f.viewProj3));
        if (cc.w > 1e-4)
        {
            float2 ndc = cc.xy / cc.w;
            float centerDepth = cc.z / cc.w;
            uint width, height;
            textures[NonUniformResourceIndex(push.depthTexture)].GetDimensions(width, height);
            int2 pixel = int2((ndc * 0.5 + 0.5) * float2(width, height));
            bool anyVisible = false;
            [unroll]
            for (int y = -1; y <= 1; y++)
            {
                [unroll]
                for (int x = -1; x <= 1; x++)
                {
                    int2 p = clamp(pixel + int2(x, y) * 2, int2(0, 0), int2(width, height) - 1);
                    float sceneDepth = textures[NonUniformResourceIndex(push.depthTexture)].Load(int3(p, 0)).r;
                    if (sceneDepth <= centerDepth + 1e-7) // reverse-Z: nothing nearer in front of the nozzle here
                        anyVisible = true;
                }
            }
            occluded = !anyVisible;
        }
    }
    // VULKAN_DEBUG_THRUSTERS (flag 16): show the occlusion state instead (magenta visible, cyan occluded).
    if ((billboard.flags & 16u) != 0)
    {
        billboard.color = occluded ? float4(0.0, 50.0, 50.0, 1.0) : float4(50.0, 0.0, 50.0, 1.0);
        occluded = false;
    }
    if (occluded)
    {
        VertexOutput hidden = (VertexOutput)0;
        hidden.position = float4(2.0, 2.0, 2.0, 1.0); // outside the clip volume
        return hidden;
    }

    // Flag 64: MyTriangleBillboard (stock: V3 = P0, so the second triangle is degenerate). Explicit UVs
    // uv0 = uvRect.xy, uv1 = uvRect.zw, uv2 = (p0.w, p1.w), not offset by the material UV rect.
    if ((billboard.flags & 64u) != 0)
    {
        float2 uvs[3] = { billboard.uvRect.xy, billboard.uvRect.zw, float2(billboard.p0.w, billboard.p1.w) };
        uint corner = vertexId == 1 ? 1u : ((vertexId == 2 || vertexId == 4) ? 2u : 0u);
        position = float4(corner == 0 ? billboard.p0.xyz : (corner == 1 ? billboard.p1.xyz : billboard.p2.xyz), 1.0);
        uv = uvs[corner];
        billboard.uvRect = float4(0.0, 0.0, 1.0, 1.0);
    }
    else if (vertexId == 0)
    {
        position = billboard.p0;
        uv = float2(0.0, 0.0);
    }
    else if (vertexId == 1)
    {
        position = billboard.p1;
        uv = float2(1.0, 0.0);
    }
    else if (vertexId == 2 || vertexId == 4)
    {
        position = billboard.p2;
        uv = float2(1.0, 1.0);
    }
    else if (vertexId == 3)
    {
        position = billboard.p0;
        uv = float2(0.0, 0.0);
    }
    else
    {
        position = billboard.p3;
        uv = float2(0.0, 1.0);
    }

    FrameConstants frame = *push.frame;
    float4 clip = float4(dot(position, frame.viewProj0),
                         dot(position, frame.viewProj1),
                         dot(position, frame.viewProj2),
                         dot(position, frame.viewProj3));
    // Flag 128: custom view projection (block-builder rotation hints); positions are already clip space.
    if ((billboard.flags & 128u) != 0)
        clip = position;

    VertexOutput output;
    output.position = clip;
    output.uv = billboard.uvRect.xy + uv * billboard.uvRect.zw;
    output.worldPosition = position.xyz;
    output.color = billboard.color;
    output.texture = billboard.texture;
    output.flags = billboard.flags;
    output.alphaCutout = billboard.alphaCutout;
    output.softScale = billboard.softScale;
    return output;
}

struct FragmentOutput
{
    float4 accum : SV_Target0;  // premultiplied by alpha * weight, additive
    float reveal : SV_Target1;  // alpha; the reveal target blends dst *= (1 - src)
};

[shader("fragment")]
FragmentOutput fragmentMain(VertexOutput input)
{
    // Stock Billboards.hlsl SOFT_PARTICLE (CalcSoftParticle): hidden fragments are rejected against the scene depth
    // and the billboard fades over softScale * 0.3 m in front of the surface behind it.
    float softFade = 1.0;
    if (push.depthTexture != 0 && (input.flags & 48u) == 0)
    {
        float sceneDepth = textures[NonUniformResourceIndex(push.depthTexture)].Load(int3(int2(input.position.xy), 0)).r;
        float particleDepth = input.position.z;
        if (sceneDepth > particleDepth + 1e-7)
            discard; // reverse-Z: the opaque surface is nearer
        if (input.softScale > 0.0 && sceneDepth > 0.0)
        {
            float sceneEye = push.nearPlane / sceneDepth;
            float particleEye = push.nearPlane / max(particleDepth, 1e-8);
            softFade = saturate((sceneEye - particleEye) / (input.softScale * 0.3));
            if (softFade <= 0.0)
                discard;
        }
    }

    float4 texel = sampleTexture(input.texture, SamplerSlot.LinearClamp, input.uv);
    if ((input.flags & 2u) != 0)
        texel = texel.rrrr;

    float4 color = texel * input.color;
    float sourceAlpha = saturate(max(texel.r, max(texel.g, texel.b)));
    if ((input.flags & 1u) != 0)
        clip(color.a - input.alphaCutout);

    float alpha = saturate(color.a);
    if ((input.flags & 12u) != 0)
        alpha = sourceAlpha;
    if ((input.flags & 4u) != 0)
    {
        bool ion = color.b > color.r;
        float core = smoothstep(ion ? 0.72 : 0.86, 1.0, sourceAlpha);
        float luminance = dot(color.rgb, float3(0.2126, 0.7152, 0.0722));
        color.rgb = lerp(color.rgb, luminance.xxx, core * (ion ? 0.4 : 0.18));
    }
    color.rgb *= softFade;
    alpha *= softFade;
    float distanceToCamera = length(input.worldPosition);
    // Stock weighting (Common/Oit.slang), shared with glass, particles and glass decals.
    float weight = oitWeight(alpha, distanceToCamera, 1.0);

    FragmentOutput output;
    output.accum = float4(color.rgb * weight, alpha * weight);
    output.reveal = alpha;
    return output;
}

// Reflection-probe variant: a single additive HDR color target instead of OIT accumulation and
// revealage. This is how thruster flames, particle glows and light billboards become visible in
// the dynamic cubemap (the opaque probe pass cannot see them).
[shader("fragment")]
float4 fragmentProbe(VertexOutput input) : SV_Target0
{
    float4 texel = sampleTexture(input.texture, SamplerSlot.LinearClamp, input.uv);
    if ((input.flags & 2u) != 0)
        texel = texel.rrrr;

    float4 color = texel * input.color;
    float sourceAlpha = saturate(max(texel.r, max(texel.g, texel.b)));
    if ((input.flags & 1u) != 0)
        clip(color.a - input.alphaCutout);

    float alpha = saturate(color.a);
    if ((input.flags & 12u) != 0)
        alpha = sourceAlpha;
    if ((input.flags & 4u) != 0)
    {
        bool ion = color.b > color.r;
        float core = smoothstep(ion ? 0.72 : 0.86, 1.0, sourceAlpha);
        float luminance = dot(color.rgb, float3(0.2126, 0.7152, 0.0722));
        color.rgb = lerp(color.rgb, luminance.xxx, core * (ion ? 0.4 : 0.18));
    }

    return float4(color.rgb * alpha, 1.0);
}

// Stock non-OIT billboard buckets (MyBillboardRenderer): AdditiveBottom / AdditiveTop add into the HDR scene
// (BlendAdditive; Top ignores depth = flag 32), LDR / PostPP blend premultiplied over the tonemapped image
// (BlendAlphaPremult). Stock Billboards.hlsl CalculateColor: texture * colour * soft-particle fade, written as is.
[shader("fragment")]
float4 fragmentDirect(VertexOutput input) : SV_Target0
{
    float softFade = 1.0;
    if (push.depthTexture != 0 && (input.flags & 48u) == 0)
    {
        int2 depthPixel = int2(input.position.xy * push.depthScale);
        float sceneDepth = textures[NonUniformResourceIndex(push.depthTexture)].Load(int3(depthPixel, 0)).r;
        float particleDepth = input.position.z;
        if (sceneDepth > particleDepth + 1e-7)
            discard;
        if (input.softScale > 0.0 && sceneDepth > 0.0)
        {
            float sceneEye = push.nearPlane / sceneDepth;
            float particleEye = push.nearPlane / max(particleDepth, 1e-8);
            softFade = saturate((sceneEye - particleEye) / (input.softScale * 0.3));
            if (softFade <= 0.0)
                discard;
        }
    }

    float4 texel = sampleTexture(input.texture, SamplerSlot.LinearClamp, input.uv);
    if ((input.flags & 2u) != 0)
        texel = texel.rrrr;
    float4 color = texel * input.color;
    if ((input.flags & 1u) != 0)
    {
        float cutout = step(input.alphaCutout, color.a);
        color = float4(cutout * color.rgb, cutout);
    }
    color *= softFade;
    if (push.encodeSrgb != 0)
    {
        float3 c = saturate(color.rgb);
        color.rgb = select(c <= 0.0031308, c * 12.92, 1.055 * pow(c, 1.0 / 2.4) - 0.055);
    }
    return color;
}
