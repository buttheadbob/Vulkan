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
