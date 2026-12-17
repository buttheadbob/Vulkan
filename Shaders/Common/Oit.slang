// Shared weighted-blended OIT weight (stock Transparent/OIT/Globals.hlsli WeightedOITCendos). Every writer of the
// OIT targets (glass, billboards, particles, glass decals) must use the same function: the resolve averages
// sum(colour x weight) / sum(alpha x weight), so a writer with a much larger weight scale (the McGuire distance
// weight reached 3000 near the camera) swamps everything layered with it.
// linearDistance: distance from the camera in metres; alpha: coverage; factor: per-writer weight factor (stock
// OITWeightFactor for particles, 1 otherwise).
public float oitWeight(float alpha, float linearDistance, float factor)
{
    float invZ = (1.0 + (3.0 - linearDistance) / 200.0) * alpha;
    return clamp(pow(abs(invZ), 32.0), 0.01, 1.0) * factor;
}

// Resolve-side average colour of the weighted OIT accumulation. The RGBA16F accumulation overflows to +Inf under dense
// bright effects (firework streaks reach ~10^4 per fragment; eight overlapping ones exceed 65504) and Inf/Inf is NaN:
// Hable/TAA/FSR then turn it into black blocks or spread it. Stock's OIT/Resolve.hlsl clamps the average too.
public float3 oitAverage(float4 accum)
{
    float3 color = accum.rgb / max(accum.a, 1e-4);
    color = select(isnan(color), float3(0.0, 0.0, 0.0), color);
    return clamp(color, 0.0, 65504.0);
}
