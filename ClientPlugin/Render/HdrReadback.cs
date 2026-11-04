using System;
using Vortice.Vulkan;

namespace ClientPlugin.Render;

// Captures in HDR mode read the linear RGBA16F display image (paper white = 1.0): converted here to 8-bit sRGB RGBA
// (highlights above paper white clip), so screenshots and test captures look like the SDR image.
internal static unsafe class HdrReadback
{
    public static int BytesPerPixel(VkFormat format) => format == VkFormat.R16G16B16A16Sfloat ? 8 : 4;

    public static void ToSrgb8(void* source, byte[] target, int pixelCount)
    {
        var half = (ushort*)source;
        for (var i = 0; i < pixelCount; i++)
        {
            for (var c = 0; c < 3; c++)
                target[i * 4 + c] = Encode(HalfToFloat(half[i * 4 + c]));
            target[i * 4 + 3] = 255;
        }
    }

    // IEEE 754 binary16 -> float without System.Half (not in .NET Framework 4.8, the Pulsar Legacy runtime).
    private static float HalfToFloat(ushort h)
    {
        var sign = (h & 0x8000) != 0 ? -1f : 1f;
        var exponent = (h >> 10) & 0x1F;
        var mantissa = h & 0x3FF;
        if (exponent == 0)
            return sign * mantissa * (1f / 16777216f); // subnormal: m * 2^-24
        if (exponent == 31)
            return mantissa == 0 ? sign * float.PositiveInfinity : float.NaN;
        return sign * (1f + mantissa / 1024f) * MathF.Pow(2f, exponent - 15);
    }

    private static byte Encode(float linear)
    {
        if (!(linear > 0f))
            return 0;
        if (linear >= 1f)
            return 255;
        var srgb = linear <= 0.0031308f ? linear * 12.92f : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)(srgb * 255f + 0.5f), 0, 255);
    }
}
