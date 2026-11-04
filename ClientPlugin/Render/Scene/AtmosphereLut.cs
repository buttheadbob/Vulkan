using System;
using System.Threading.Tasks;

namespace ClientPlugin.Render.Scene;

// Stock atmosphere density LUT (Transparent/Atmosphere/AtmospherePrecompute.hlsl, AtmosphereCommon.hlsli): a 512 x 128
// R32G32_Float table of the Rayleigh/Mie optical depth from a point at a height along a direction to the atmosphere top,
// integrated with 100 steps. The shader looks it up (GetUvFromPoints) to get the sun transmittance of every in-scatter
// sample. It is ported EXACTLY, including its quirks, because they shape the stock sky: GetPointsFromUv builds the end
// point with sinTheta = 1 - |cosTheta| (not sqrt(1 - cos^2)) while the lookup uses the real angle, and the start height
// of ComputeOpticalDepth is not divided by the atmosphere scale factor. Rays that dip below the ground keep integrating
// through (negative heights = huge densities), which is what blacks out the twilight glow at night.
internal static class AtmosphereLut
{
    public const int Width = 512;
    public const int Height = 128;
    private const int Steps = 100;

    // groundRadius / atmosphereRadius: stock RadiusGround / RadiusAtmosphere (planet-scaled units, as the shader's
    // ground/atmosphere radii); atmosphereScale: AtmosphereScaleFactor; rayleighHeight / mieHeight: HeightScaleRayleighMie.
    public static Task<float[]> ComputeAsync(double groundRadius, double atmosphereRadius, double atmosphereScale,
        double rayleighHeight, double mieHeight) =>
        Task.Run(() => Compute(groundRadius, atmosphereRadius, atmosphereScale, rayleighHeight, mieHeight));

    public static float[] Compute(double ground, double atmosphere, double atmosphereScale, double rayleighHeight,
        double mieHeight)
    {
        var data = new float[Width * Height * 2];
        rayleighHeight = Math.Max(rayleighHeight, 1.0);
        mieHeight = Math.Max(mieHeight, 1.0);
        Parallel.For(0, Height, y =>
        {
            for (var x = 0; x < Width; x++)
            {
                var u = x / (double)(Width - 1);
                var v = y / (double)(Height - 1);
                // GetPointsFromUv
                var height = u * (atmosphere - ground) * atmosphereScale + ground;
                var cosTheta = 2.0 * v - 1.0;
                var sinTheta = 1.0 - Math.Sqrt(cosTheta * cosTheta);
                var p = height * cosTheta;
                var q = height * height - atmosphere * atmosphere;
                var dist = p * p - q;
                var rc = -p + Math.Sign(dist) * Math.Sqrt(Math.Abs(dist));
                var p1y = height;
                var p2x = rc * sinTheta;
                var p2y = rc * cosTheta + height;

                // ComputeOpticalDepth(P1, P2, 100), planet centre at the origin, P1 = (0, height, 0), P2 in the xy plane.
                var dx = p2x;
                var dy = p2y - p1y;
                var rayLength = Math.Sqrt(dx * dx + dy * dy);
                double rayleigh = 0.0;
                double mie = 0.0;
                if (rayLength >= 0.01)
                {
                    dx /= rayLength;
                    dy /= rayLength;
                    var startHeight = height - ground; // not divided by the atmosphere scale (stock quirk)
                    var stepLength = rayLength / Steps;
                    rayleigh = Math.Exp(-startHeight / rayleighHeight) * stepLength;
                    mie = Math.Exp(-startHeight / mieHeight) * stepLength;
                    var previous = 0.0;
                    for (var i = 1; i <= Steps; i++)
                    {
                        var partial = stepLength * i;
                        var px = dx * partial;
                        var py = p1y + dy * partial;
                        var step = partial - previous;
                        previous = partial;
                        var h = (Math.Sqrt(px * px + py * py) - ground) / atmosphereScale;
                        rayleigh += 2.0 * step * Math.Exp(-h / rayleighHeight);
                        mie += 2.0 * step * Math.Exp(-h / mieHeight);
                    }
                    rayleigh *= 0.5;
                    mie *= 0.5;
                }
                var index = (y * Width + x) * 2;
                data[index] = (float)Math.Min(rayleigh, 1e30);
                data[index + 1] = (float)Math.Min(mie, 1e30);
            }
        });
        return data;
    }
}
