// Post-processing split for temporal upscaling (B1):
// - resolveMain: resolves the HDR scene (IBL/SSR, SSAO, contact shadows, fog, volumetric, OIT) into a linear HDR
//   target and writes the OIT coverage as a reactive mask for the temporal upscaler.
// - tonemapMain: bloom, exposure, tonemapping, stock grading and HDR output expansion of the (temporally resolved)
//   linear colour into the display image. The alpha channel of the resolve target is a passthrough flag for the
//   display-referred debug views (0 = already display-referred).

import Common.Bindless;
import Common.Oit;
import Common.Environment;

struct PushConstants
{
    uint sceneTexture;      // Bindless slot of the HDR scene color
    uint oitAccum;          // Bindless slot of the OIT accumulation target
    uint oitReveal;         // Bindless slot of the OIT revealage target
    uint exposureTexture;   // Bindless slot of the 1x1 auto-exposure target
    uint bloomTexture;      // Bindless slot of the blurred HDR bloom target
    uint shadowMap;         // Bindless slot of the sun shadow map
    uint shadowDebug;       // 1: show the raw shadow map instead of the scene
    uint depthTexture;      // Bindless slot of the reversed-Z scene depth
    uint gbufferTexture;    // Bindless slot of the normal/gloss buffer
    uint gbuffer2Texture;   // Bindless slot of the F0/AO buffer
    float whitePoint;       // Hable tonemapping white point
    uint aoTexture;         // Bindless slot of the half-resolution SSAO (0 = none)
    FrameConstants* frame;  // Camera matrices for screen-space reflection
    // Stock post filters (Postprocess/Tonemapping/Filters.hlsli), from MyPostprocessSettings.Data:
    float4 grading0;        // x: contrast, y: brightness, z: saturation, w: vibrance
    float4 grading1;        // xyz: brightness factor RGB, w: sepia strength
    float4 sepiaDark;       // xyz: DarkColor, w: share of the AO applied to sunlit pixels
    float4 sepiaLight;      // xyz: LightColor, w: HDR output headroom (peak / paper white, 0 = SDR)
    float bloomMult;        // world MyPostprocessSettings.BloomMult (stock: exposed + bloom * BloomMult)
    uint volumetricTexture; // Bindless slot of the half-res volumetric in-scattering (0 = none); 128 bytes total
};

// Stock ApplyBasicFilters (brightness, contrast around 0.5, saturation matrix), VibranceFilter and
// SepiaFilter, applied after Hable to the display-referred colour as in Tonemapping/Main.hlsl.
float3 applyGrading(float3 color)
{
    color *= push.grading0.y * push.grading1.xyz;
    color = (color - 0.5) * push.grading0.x + 0.5;
    float saturationLuma = dot(color, float3(0.3086, 0.6094, 0.0820));
    color = lerp(float3(saturationLuma, saturationLuma, saturationLuma), color, push.grading0.z);

    float luminance = dot(color, float3(0.2126, 0.7152, 0.0722));
    float saturation = max(max(color.r, color.g), color.b) - min(min(color.r, color.g), color.b);
    float vibrance = push.grading0.w;
    float s = 1.0 + vibrance * (1.0 - sign(vibrance) * saturation);
    color = lerp(float3(luminance, luminance, luminance), color, s);

    if (push.grading1.w > 0.0)
    {
        float gray = dot(color, float3(0.2126, 0.7152, 0.0722));
        float3 sepia = lerp(push.sepiaDark.xyz, push.sepiaLight.xyz, gray);
        color = lerp(color, sepia, push.grading1.w);
    }
    return color;
}

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

struct VertexOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

struct ResolveOutput
{
    float4 color : SV_Target0;        // RGB: linear HDR; A: 1 = scene, 0 = display-referred debug passthrough
    float4 reactive : SV_Target1;     // R: particle/billboard coverage (no usable motion: FSR reactive mask, TAA fade)
    float4 transparency : SV_Target2; // R: glass coverage (FSR transparency & composition mask; history kept)
};

ResolveOutput resolveResult(float3 color, float alpha, float reactive, float transparency = 0.0)
{
    ResolveOutput output;
    output.color = float4(color, alpha);
    output.reactive = float4(reactive, 0.0, 0.0, 0.0);
    output.transparency = float4(transparency, 0.0, 0.0, 0.0);
    return output;
}

// The resolve pass carries the glass-only revealage slot (SceneTargets.GlassReveal) in the tonemap-only bloom field:
// the 128-byte push block is full.
uint glassRevealTexture() { return push.bloomTexture; }

[shader("vertex")]
VertexOutput vertexMain(uint vertexId : SV_VertexID)
{
    // Triangle covering the screen: (0,0) (2,0) (0,2) in uv
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    VertexOutput output;
    output.position = float4(uv * 2 - 1, 0, 1);
    output.uv = uv;
    return output;
}

// Shipped Postprocess/Tonemapping/Filters.hlsli: ToneMapFilmic_Hable
float hableCurve(float x)
{
    const float A = 0.15;
    const float B = 0.50;
    const float C = 0.10;
    const float D = 0.20;
    const float E = 0.02;
    const float F = 0.30;
    return ((x * (A * x + C * B) + D * E) / (x * (A * x + B) + D * F)) - E / F;
}

float3 hableCurve3(float3 x)
{
    const float A = 0.15;
    const float B = 0.50;
    const float C = 0.10;
    const float D = 0.20;
    const float E = 0.02;
    const float F = 0.30;
    return ((x * (A * x + C * B) + D * E) / (x * (A * x + B) + D * F)) - E / F;
}

// ACES filmic fit (Krzysztof Narkowicz), on the exposed linear colour.
float3 acesFilm(float3 x)
{
    return saturate((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14));
}

// AgX (Troy Sobotka) with the minimal 6th-order contrast fit: inset matrix, log2 encoding over [-12.47, 4.03] EV,
// sigmoid, outset matrix, display gamma 2.2 back to linear (the target encodes sRGB).
float3 agx(float3 x)
{
    x = max(x, 1e-10);
    float3 v = float3(0.842479062253094, 0.0423282422610123, 0.0423756549057051) * x.r +
               float3(0.0784335999999992, 0.878468636469772, 0.0784336) * x.g +
               float3(0.0792237451477643, 0.0791661274605434, 0.879142973793104) * x.b;
    const float minEv = -12.47393;
    const float maxEv = 4.026069;
    v = saturate((clamp(log2(max(v, 1e-10)), minEv, maxEv) - minEv) / (maxEv - minEv));
    float3 v2 = v * v;
    float3 v4 = v2 * v2;
    v = 15.5 * v4 * v2 - 40.14 * v4 * v + 31.96 * v4 - 6.868 * v2 * v + 0.4298 * v2 + 0.1191 * v - 0.00232;
    float3 o = float3(1.19687900512017, -0.0528968517574562, -0.0529716355144438) * v.r +
               float3(-0.0980208811401368, 1.15190312990417, -0.0980434501171241) * v.g +
               float3(-0.0990297440797205, -0.0989611768448433, 1.15107367264116) * v.b;
    return pow(saturate(o), 2.2);
}

float3 hable(float3 x, float whitePoint);

// Setting "Tonemapper" (renderSettings post2.x): 0 stock Hable, 1 ACES, 2 AgX. The game's exposure is calibrated for
// its Hable curve (with the world white point), which maps mid-grey much darker than ACES/AgX: the input is scaled so
// mid-grey (0.18) lands where stock puts it - the option changes the curve's shape (contrast, highlight roll-off),
// not the exposure.
float3 tonemap(float3 x, float whitePoint)
{
    int kind = int(renderSettings[0].post2.x + 0.5);
    if (kind == 0)
        return hable(x, whitePoint);
    // The mid-grey calibration below depends only on the white point: the CPU computes it once per frame
    // (VulkanRender.TonemapInputScale, post2.z). Per pixel, the AgX bisection cost 16 AgX evaluations: ~0.2 ms at 4K.
    float inputScale = renderSettings[0].post2.z;
    if (inputScale > 0.0)
        return kind == 1 ? acesFilm(x * inputScale) : agx(x * inputScale);
    float target = hable(float3(0.18, 0.18, 0.18), whitePoint).g;
    if (kind == 1)
    {
        // aces(y) = target: (2.51 - 2.43 t) y^2 + (0.03 - 0.59 t) y - 0.14 t = 0.
        float a = 2.51 - 2.43 * target;
        float b = 0.03 - 0.59 * target;
        float c = -0.14 * target;
        float y = (-b + sqrt(max(b * b - 4.0 * a * c, 0.0))) / (2.0 * max(a, 1e-4));
        return acesFilm(x * (y / 0.18));
    }
    // AgX: bisection on grey (monotonic) for the input that maps to the target.
    float lo = 1e-4;
    float hi = 16.0;
    [unroll]
    for (int i = 0; i < 16; i++)
    {
        float mid = sqrt(lo * hi);
        if (agx(float3(mid, mid, mid)).g < target)
            lo = mid;
        else
            hi = mid;
    }
    return agx(x * (sqrt(lo * hi) / 0.18));
}

float3 hable(float3 x, float whitePoint)
{
    float whiteScale = 1.0 / hableCurve(max(whitePoint, 0.01));
    return hableCurve3(x) * whiteScale;
}

float3 reconstructPosition(float2 uv, float depth, FrameConstants frame)
{
    float4 ndc = float4(uv * 2.0 - 1.0, depth, 1.0);
    float4 world = float4(dot(ndc, frame.invViewProj0),
                          dot(ndc, frame.invViewProj1),
                          dot(ndc, frame.invViewProj2),
                          dot(ndc, frame.invViewProj3));
    return world.xyz / max(world.w, 1e-6);
}


// Screen-space reflection: marches the reflected ray through the depth buffer and samples the
// opaque scene color. This supplies block/ship reflections that a skybox-only IBL cannot.
// Screen-space contact shadows (renderSettings.post2.y = strength, 0 = off): marches the depth buffer towards the sun for
// a short distance and returns how occluded the surface is (0..1). Catches the fine detail the cascade maps lose
// (junctions, small greebles, grass blades against walls). Thin occluders only: a hit must be closer to the camera than
// the ray point by less than the thickness, so far geometry in front of the ray does not shadow it.
float contactShadow(float3 viewPosition, float3 normal, float3 toSun, float2 pixel, float depthMeters)
{
    float length = lerp(0.45, 1.6, saturate(depthMeters / 60.0));
    float thickness = 0.12 + length * 0.35;
    // Interleaved gradient noise offset by the projection jitter, which changes every frame: a fixed per-pixel pattern
    // was a screen-door that TAA/FSR could not average (shadow review 2026-12-17). Without TAA the jitter is 0.
    float frameOffset = frac(abs(push.frame.jitter.x) * 4096.0 + abs(push.frame.jitter.y) * 1931.0) * 5.588238;
    float noise = frac(52.9829189 * frac(dot(pixel + frameOffset, float2(0.06711056, 0.00583715))));
    float3 origin = viewPosition + normal * (0.01 + depthMeters * 0.0006);
    float occlusion = 0.0;
    const int Steps = 12;
    [unroll]
    for (int i = 0; i < Steps; i++)
    {
        float t = (float(i) + noise) / float(Steps) * length;
        float3 p = origin + toSun * (t + 0.02);
        float4 clip = float4(dot(float4(p, 1.0), push.frame.viewProj0),
                             dot(float4(p, 1.0), push.frame.viewProj1),
                             dot(float4(p, 1.0), push.frame.viewProj2),
                             dot(float4(p, 1.0), push.frame.viewProj3));
        if (clip.w <= 1e-5)
            break;
        float2 sampleUv = clip.xy / clip.w * 0.5 + 0.5;
        if (any(sampleUv < 0.0) || any(sampleUv > 1.0))
            break;
        float storedDepth = sampleTexture(push.depthTexture, SamplerSlot.PointClamp, sampleUv).r;
        if (storedDepth <= 0.00001)
            continue;
        float3 surface = reconstructPosition(sampleUv, storedDepth, *push.frame);
        float difference = dot(p, p) > 0.0 ? sqrt(dot(p, p)) - sqrt(dot(surface, surface)) : 0.0;
        // The surface is in front of the ray point (difference > 0) by more than a bias and less than the thickness.
        float bias = 0.015 + t * 0.06 + depthMeters * 0.0008;
        if (difference > bias && difference < thickness)
            occlusion = max(occlusion, 1.0 - t / length * 0.5);
    }
    return occlusion;
}

float3 screenSpaceReflection(float2 uv, float3 viewPosition, float3 normal, float gloss, float3 f0,
    out float hit)
{
    hit = 0.0;
    if (renderSettings[0].post.z < -0.5)
        return 0.0;
    // Only trace surfaces that actually reflect: opaque dielectrics (f0 ~= 0.04) have a negligible
    // specular lobe, and tracing every glossy painted block was both wrong and expensive. Glass
    // uses the separate transparent SSR path.
    float metallic = smoothstep(0.15, 0.5, max(f0.r, max(f0.g, f0.b)));
    if (gloss < 0.55 || metallic < 0.05 || length(viewPosition) < 0.1)
        return 0.0;

    float3 start = viewPosition + normal * 0.05;
    float3 ray = normalize(reflect(normalize(viewPosition), normal));
    float previousError = 1e9;

    int steps = 16 + int(saturate(renderSettings[0].post.w)) * 12;
    [unroll]
    for (int i = 1; i <= 40; i++)
    {
        if (i > steps)
            break;
        float t = float(i) * 0.25;
        float3 p = start + ray * t;
        float4 clip = float4(dot(float4(p, 1.0), push.frame.viewProj0),
                             dot(float4(p, 1.0), push.frame.viewProj1),
                             dot(float4(p, 1.0), push.frame.viewProj2),
                             dot(float4(p, 1.0), push.frame.viewProj3));
        if (clip.w <= 1e-5)
            break;

        float2 sampleUv = clip.xy / clip.w * 0.5 + 0.5;
        if (any(sampleUv < 0.0) || any(sampleUv > 1.0))
            break;

        float storedDepth = sampleTexture(push.depthTexture, SamplerSlot.PointClamp, sampleUv).r;
        if (storedDepth <= 0.00001)
            break;

        float3 surface = reconstructPosition(sampleUv, storedDepth, *push.frame);
        float error = length(surface - p);
        // Tight tolerance: 0.8 m accepted hits on the wrong block when reflecting nearby ship parts.
        float tolerance = 0.12 + t * 0.012;
        if (error < tolerance)
        {
            float3 reflected = sampleTexture(push.sceneTexture, SamplerSlot.LinearClamp, sampleUv).rgb;
            float strength = saturate((gloss - 0.45) / 0.55);
            float weight = saturate(strength * metallic);
            float2 edge = smoothstep(0.0, 0.08, uv) * smoothstep(0.0, 0.08, 1.0 - uv);
            hit = edge.x * edge.y * weight;
            return reflected;
        }

        // Stop once the ray passes behind the depth surface between two samples.
        if (error > previousError * 2.5 && t > 1.0)
            break;
        previousError = error;
    }

    return 0.0;
}

[shader("fragment")]
ResolveOutput resolveMain(VertexOutput input) : SV_Target0
{
    // Validation view: show the raw sun shadow map (reverse-Z depth) stretched over the screen.
    // Empty texels are 0; casters are brighter towards the near plane.
    if (push.shadowDebug == 1)
    {
        float depth = sampleTexture(push.shadowMap, SamplerSlot.PointClamp, input.uv).r;
        float value = saturate(depth * 4.0);
        return resolveResult(value.xxx, 0.0, 0.0);
    }

    if (push.shadowDebug == 2 || push.shadowDebug == 3)
    {
        float d = sampleTexture(push.depthTexture, SamplerSlot.PointClamp, input.uv).r;
        float4 gb = sampleTexture(push.gbufferTexture, SamplerSlot.PointClamp, input.uv);
        if (d <= 0.00001 || dot(gb.xyz, gb.xyz) <= 0.01)
            return resolveResult(0.0, 0.0, 0.0);
        float3 vp = reconstructPosition(input.uv, d, *push.frame);
        float hit;
        float4 gb2Debug = sampleTexture(push.gbuffer2Texture, SamplerSlot.PointClamp, input.uv);
        float3 r = screenSpaceReflection(input.uv, vp, normalize(gb.xyz * 2.0 - 1.0), gb.w, gb2Debug.rgb, hit);
        if (push.shadowDebug == 3)
            return resolveResult(saturate(r * 8.0), 0.0, 0.0);
        return resolveResult(hit > 0.5 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0), 0.0, 0.0);
    }

    float4 sceneSample = sampleTexture(push.sceneTexture, SamplerSlot.LinearClamp, input.uv);
    float3 color = sceneSample.rgb;

    float depth = sampleTexture(push.depthTexture, SamplerSlot.PointClamp, input.uv).r;
    float4 gbuffer = sampleTexture(push.gbufferTexture, SamplerSlot.PointClamp, input.uv);
    float3 normal = normalize(gbuffer.xyz * 2.0 - 1.0);
    float3 viewPosition = 0.0;
    if (depth > 0.00001 && dot(gbuffer.xyz, gbuffer.xyz) > 0.01)
    {
        viewPosition = reconstructPosition(input.uv, depth, *push.frame);
        float4 gbuffer2 = sampleTexture(push.gbuffer2Texture, SamplerSlot.PointClamp, input.uv);
        float3 f0 = gbuffer2.rgb;
        float ao = gbuffer2.a;
        float gloss = gbuffer.w;
        // The gloss channel of painted armour carries per-texel grain; it steers the probe blur level and the Fresnel/BRDF
        // weight, so on rough surfaces it read as speckle (measured 2026-11-04: constant gloss removed it, stock is smooth).
        // A rough surface's lobe averages it: filter gloss over neighbouring pixels of the same surface (depth and normal
        // agree), more strongly the rougher the surface; mirrors (gloss > ~0.9) keep their texel detail.
        {
            uint gw, gh;
            textures[NonUniformResourceIndex(push.depthTexture)].GetDimensions(gw, gh);
            float2 texel = 1.0 / float2(gw, gh);
            float sum = gloss;
            float weightSum = 1.0;
            [unroll]
            for (int i = 0; i < 8; i++)
            {
                float2 dir = float2((i & 1) == 0 ? ((i & 2) == 0 ? 1.0 : -1.0) : 0.0,
                                    (i & 1) == 1 ? ((i & 2) == 0 ? 1.0 : -1.0) : 0.0);
                if (i >= 4)
                    dir = float2((i & 1) == 0 ? 1.0 : -1.0, (i & 2) == 0 ? 1.0 : -1.0) * 0.7071;
                float2 uv = input.uv + dir * texel * 2.5;
                float nd = sampleTexture(push.depthTexture, SamplerSlot.PointClamp, uv).r;
                float4 ng = sampleTexture(push.gbufferTexture, SamplerSlot.PointClamp, uv);
                float w = (abs(nd - depth) < depth * 0.02 ? 1.0 : 0.0) *
                          (dot(normalize(ng.xyz * 2.0 - 1.0), normal) > 0.9 ? 1.0 : 0.0);
                sum += ng.w * w;
                weightSum += w;
            }
            gloss = lerp(sum / weightSum, gloss, smoothstep(0.82, 0.95, gloss));
        }
        float3 toCamera = normalize(-viewPosition);
        // Two-sided opaque surfaces must reflect the hemisphere they actually face.
        if (dot(normal, toCamera) < 0.0)
            normal = -normal;
        float nov = saturate(dot(normal, toCamera));
        // (A geometric-normal lookup for rough surfaces was tried 2026-11-04 and removed: depth-derivative normals are flat per
        // triangle and faceted curved blocks, e.g. conveyor tubes. The speckle fix is the gloss filter below.)
        float3 reflection = reflect(-toCamera, normal);
        // The probe faces are captured with the standard Vulkan cubemap orientation, so no axis
        // correction is applied here.
        float maxMip = max(push.frame.skyboxParams.y - 1.0, 0.0);
        // Specular antialiasing: normal-map/detail edges produce wildly different reflection
        // directions per pixel, which reads as glitter along block edges. Bias the lookup wider
        // where the normal changes quickly: REMOVED. The ddx/ddy(normal) bias treated the fine grain of painted armour normal
        // maps as edge glitter and jittered the probe blur level per pixel (speckle on flat painted surfaces; a dead zone still
        // let part of it through). Measured 2026-11-04 against stock: removing it leaves the surface smooth like stock.
        // The receiver distance selects the reflection quality tier smoothly. Near surfaces use
        // low mips; far surfaces blend into high mips of the same probe (no sky-only far cube).
        float mip = min(reflectionMipForDistance(*push.frame, gloss, length(viewPosition)), maxMip);
        float3 prefiltered = iblColor(*push.frame, reflection, mip);
        // The live scene probe is captured at the camera and is bright and colourful inside a lit ship: used for every surface it
        // added a neutral grey fill to painted blocks and red/blue washes to floors, and the result changed drastically with a
        // few metres of movement (measured 2026-11-04 against vanilla: with the probe term off the room matches vanilla's
        // cyan-lit look; vanilla uses only the static skybox environment for ambient specular). Non-mirror surfaces therefore
        // use the static, position-independent environment cube; only glossy surfaces (reflections of rooms and ships) use the
        // live probe.
        uint staticSlot = push.frame.iblPad & 0xffffffu;
        if (push.frame.iblProbe != 0 && staticSlot != 0u)
        {
            float staticLevels = max(float(push.frame.iblPad >> 24) - 1.0, 0.0);
            float3 staticIbl = sampleCube(staticSlot, SamplerSlot.LinearClamp,
                                          applySkyboxOrientation(*push.frame, reflection),
                                          saturate(1.0 - gloss) * staticLevels).rgb;
            prefiltered = lerp(staticIbl, prefiltered, smoothstep(0.7, 0.92, gloss));
        }
        // Phase 6: ray-traced reflections replace the probe on glossy surfaces (exact, also off-screen objects);
        // rough surfaces keep the prefiltered probe.
        if (push.frame.rtReflections != 0)
        {
            // A traced ray is a perfect mirror; surfaces that are not near-mirror (painted blocks, gloss 0.5-0.8) must keep
            // the roughness-filtered probe, or every dull panel reads as a mirror. The trace threshold (RtReflectionPass
            // MinGloss) sits inside the blend band; below full gloss the reflection is also blurred by the roughness
            // (a few taps whose radius grows as gloss falls), approximating the specular lobe.
            float4 rt = sampleTexture(push.frame.rtReflections, SamplerSlot.LinearClamp, input.uv);
            float blurRadius = saturate(1.0 - gloss) * 0.012; // fraction of the screen height
            if (blurRadius > 0.0008)
            {
                [unroll]
                for (int i = 0; i < 4; i++)
                {
                    float2 offset = float2((i & 1) == 0 ? 1.0 : -1.0, (i & 2) == 0 ? 1.0 : -1.0) * blurRadius;
                    rt += sampleTexture(push.frame.rtReflections, SamplerSlot.LinearClamp, input.uv + offset);
                }
                rt *= 0.2;
            }
            prefiltered = lerp(prefiltered, rt.rgb / max(rt.a, 1e-3), rt.a * smoothstep(0.72, 0.92, gloss));
        }
        float2 brdf = sampleTexture(push.frame.brdfLut, SamplerSlot.LinearClamp,
                                    float2(gloss, nov)).rg;
        // Stock AmbientSpecular applies to all opaque materials, not only metals. For painted
        // dielectrics F0 ~= 0.04 this stays subtle but picks up the colour of the ground/planet
        // below, which is exactly the green/white underside lighting we want.
        float3 ibl = prefiltered * (f0 * brdf.x + brdf.y) * push.frame.skyboxParams.w * ao *
                     renderSettings[0].tuning1.z;
        // SSR remains a metal/high-gloss-only optional sharpening pass; it is off by default.
        float metallic = smoothstep(0.15, 0.5, max(f0.r, max(f0.g, f0.b)));
        float ssrMask = metallic * smoothstep(0.0, 0.45, saturate(sceneSample.a));
        float hit;
        float3 ssr = screenSpaceReflection(input.uv, viewPosition, normal, gloss, f0, hit) *
                     (renderSettings[0].tuning1.z * ssrMask);
        hit *= ssrMask;
        color += lerp(ibl, ssr, hit);
    }

    // Screen-space ambient occlusion (stock HBAO equivalent): a depth-aware 3x3 blur of the half-resolution
    // AO, applied fully where the sun is shadowed (ambient-lit) and only partly on sunlit pixels, since in a
    // forward renderer ambient and direct light are already combined here.
    if (push.aoTexture != 0 && depth > 0.00001)
    {
        uint aoWidth, aoHeight;
        textures[NonUniformResourceIndex(push.aoTexture)].GetDimensions(aoWidth, aoHeight);
        float2 aoTexel = 1.0 / float2(max(aoWidth, 1u), max(aoHeight, 1u));
        float centerLinear = 1.0 / max(depth, 1e-8);
        float aoSum = 0.0;
        float weightSum = 0.0;
        for (int y = -1; y <= 1; y++)
        {
            for (int x = -1; x <= 1; x++)
            {
                float2 sampleUv = input.uv + float2(x, y) * aoTexel;
                float sampleDepth = sampleTexture(push.depthTexture, SamplerSlot.PointClamp, sampleUv).r;
                float sampleLinear = 1.0 / max(sampleDepth, 1e-8);
                float weight = sampleDepth > 0.0
                    ? exp(-abs(sampleLinear - centerLinear) / (centerLinear * 0.03))
                    : 0.0;
                aoSum += sampleTexture(push.aoTexture, SamplerSlot.LinearClamp, sampleUv).r * weight;
                weightSum += weight;
            }
        }
        float ao = weightSum > 1e-4 ? aoSum / weightSum : 1.0;
        // Debug view 43 (VULKAN_DEBUG_VIEW=43): the blurred ambient occlusion (screen-space or ray-traced) as grey.
        if ((int)push.frame.colorizeHsv.w == 43)
            return resolveResult(ao.xxx, 0.0, 0.0);
        float aoWeight = lerp(1.0, push.sepiaDark.w, saturate(sceneSample.a));
        color *= lerp(1.0, ao, aoWeight);
    }

    // Contact shadows (see contactShadow): only where the sun reaches the surface (alpha = sun visibility), applied to
    // the lit colour like the ambient occlusion above (a forward renderer has no separate direct term here).
    // With ray-traced sun shadows Medium/High the per-pixel shadow ray already resolves contact detail (the review of
    // 2026-12-17 found the screen-space march doubled the darkening there); the march stays for cascades-only setups.
    float contactStrength = push.frame->tlas != 0 && push.frame->rtShadowQuality >= 2 ? 0.0 : renderSettings[0].post2.y;
    if (contactStrength > 0.0 && depth > 0.00001 && sceneSample.a > 0.02 && dot(gbuffer.xyz, gbuffer.xyz) > 0.01)
    {
        float distanceMeters = length(viewPosition);
        float fade = 1.0 - smoothstep(60.0, 120.0, distanceMeters);
        float3 toSun = -normalize(push.frame.sunDirection.xyz);
        float3 faceNormal = normal;
        if (dot(faceNormal, -viewPosition) < 0.0)
            faceNormal = -faceNormal;
        float facing = saturate(dot(faceNormal, toSun) * 4.0);
        if (fade > 0.0 && facing > 0.0)
        {
            float contact = contactShadow(viewPosition, faceNormal, toSun, input.position.xy, distanceMeters);
            if ((int)push.frame.colorizeHsv.w == 45)
                return resolveResult((1.0 - contact).xxx, 0.0, 0.0);
            color *= 1.0 - contactStrength * 0.85 * contact * fade * facing * saturate(sceneSample.a);
        }
    }

    // Debug view 36 (VULKAN_DEBUG_VIEW=36, with ray-traced reflections on): the RT reflection target holds the scene
    // shaded through the reflection hit shading along primary camera rays (Scene/RtReflections.slang), for a pixel
    // comparison of hit shading against the rasterised scene (run once with and once without the view).
    int primaryRtView = (int)push.frame.colorizeHsv.w;
    // 41: left half traced (as 36), right half the normal image - same frame, camera and exposure.
    if (((primaryRtView >= 36 && primaryRtView <= 40) || ((primaryRtView == 41 || primaryRtView == 42) && input.uv.x < 0.5)) &&
        push.frame.rtReflections != 0)
        color = sampleTexture(push.frame.rtReflections, SamplerSlot.LinearClamp, input.uv).rgb;

    // Debug view 77: which pixels cast rays. Red: reflection ray, green: faces the sun (shadow mask ray), blue: surface.
    if (primaryRtView == 77)
        return resolveResult(float3(
            push.frame.rtReflections != 0 && sampleTexture(push.frame.rtReflections, SamplerSlot.PointClamp, input.uv).a > 0.5
                ? 1.0 : 0.0,
            depth > 0.0 && dot(gbuffer.xyz * 2.0 - 1.0, -push.frame.sunDirection.xyz) > 0.0 ? 1.0 : 0.0,
            depth > 0.0 ? 1.0 : 0.0), 0.0, 0.0);

    // Sky pixels: the Fog.sky haze is applied to the skybox itself (Scene/Skybox.slang), before the atmosphere.
    if (depth > 0.00001)
    {
        float3 fogPosition = reconstructPosition(input.uv, depth, *push.frame);
        color = applyFog(*push.frame, color, length(fogPosition), push.frame->fogParams.y);
    }
    // Phase 6 volumetric lighting: sun light scattered along the view ray (shadowed: light shafts), after the fog.
    if (push.volumetricTexture != 0)
    {
        float3 inscatter = sampleTexture(push.volumetricTexture, SamplerSlot.LinearClamp, input.uv).rgb;
        if ((int)push.frame.colorizeHsv.w == 44) // debug view 44: the in-scattering alone, x8
            return resolveResult(saturate(inscatter * 8.0 * sampleTexture(push.exposureTexture, SamplerSlot.PointClamp,
                                                                            float2(0.5, 0.5)).r), 0.0, 0.0);
        color += inscatter;
    }

    // Order-independent transparency: accum holds premultiplied color/alpha sums, reveal is the
    // remaining visibility of the opaque scene.
    float4 accum = sampleTexture(push.oitAccum, SamplerSlot.LinearClamp, input.uv);
    float reveal = saturate(sampleTexture(push.oitReveal, SamplerSlot.LinearClamp, input.uv).r);
    float3 oitColor = oitAverage(accum);
    float oitAlpha = 1.0 - reveal;
    color = color * (1.0 - oitAlpha) + oitColor * oitAlpha;

    // Linear HDR result for the temporal upscaler. Glass is drawn on surfaces with valid motion (the hull behind it,
    // static panes): it goes into the transparency & composition mask, where FSR tightens its history clamp but keeps
    // accumulating (as a reactive mask it reset FSR's accumulation every frame and glass edges never anti-aliased).
    // Particles/billboards have no motion vectors: their coverage (total revealage / glass revealage) is the reactive
    // mask. FSR recommends clamping the maximum reactivity to ~0.9.
    float glassReveal = glassRevealTexture() != 0u
        ? saturate(sampleTexture(glassRevealTexture(), SamplerSlot.PointClamp, input.uv).r)
        : 1.0;
    float effectReveal = glassReveal > 0.02 ? saturate(reveal / glassReveal) : 1.0;
    return resolveResult(color, 1.0, min(1.0 - effectReveal, 0.9), min(1.0 - glassReveal, 0.9));
}

[shader("fragment")]
float4 tonemapMain(VertexOutput input) : SV_Target0
{
    // Tonemap the (temporally resolved) linear HDR image: bloom, exposure, Hable/ACES/AgX and stock grading.
    // The resolve alpha flags display-referred debug views, which must bypass exposure and tonemapping.
    float4 resolved = sampleTexture(push.sceneTexture, SamplerSlot.LinearClamp, input.uv);
    // push.shadowDebug == 2: the source is a display image (VULKAN_FSR_DEBUG: FSR's mask panels, exact values).
    if (resolved.a < 0.5 || push.shadowDebug == 2u)
        return float4(resolved.rgb, 1.0);

    float3 color = resolved.rgb;
    float3 bloom = sampleTexture(push.bloomTexture, SamplerSlot.LinearClamp, input.uv).rgb;
    color += bloom * push.bloomMult * renderSettings[0].post.y;

    float exposure = sampleTexture(push.exposureTexture, SamplerSlot.PointClamp, float2(0.5, 0.5)).r;
    float3 graded = saturate(applyGrading(tonemap(color * exposure, push.whitePoint)));
    float hdrHeadroom = push.sepiaLight.w;
    if (hdrHeadroom > 1.0)
    {
        // HDR output: the SDR image up to ~paper white, then highlights expand towards the peak. The expansion is
        // driven by the scene luminance above the Hable white point region (pre-tonemap), applied to the tonemapped
        // colour so hue and grading stay as in SDR.
        float sceneLuminance = dot(color * exposure, float3(0.2126, 0.7152, 0.0722));
        float whiteLuminance = max(push.whitePoint * 0.35, 1e-3);
        float over = max(sceneLuminance / whiteLuminance - 1.0, 0.0);
        float expansion = 1.0 + (hdrHeadroom - 1.0) * (over / (over + 2.0)); // Reinhard-style roll-off
        float gradedLuminance = dot(graded, float3(0.2126, 0.7152, 0.0722));
        graded *= lerp(1.0, expansion, smoothstep(0.55, 0.95, gradedLuminance));
        return float4(graded, 1);
    }
    return float4(graded, 1);
}
