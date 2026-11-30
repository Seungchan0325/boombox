namespace Boombox.Core;

/// <summary>
/// Turns a small album cover into a soft, dark backdrop for the now-playing view. It's computed once
/// per track on the CPU, so showing it costs no more than showing a picture.
/// </summary>
public static class BackdropBlur
{
    /// <summary>
    /// Brightest allowed pixel, as WCAG relative luminance (linear light). White text needs 0.183 or
    /// less for a contrast of 4.5:1. This is well below that, so dimmed lines stay readable too.
    /// Plain luma won't do here: it's too low for saturated colors.
    /// </summary>
    public const float MaxLuminance = 0.06f;

    private const float Saturation = 0.95f;
    private const float TargetAverageLuma = 0.16f;
    private const float NeutralMix = 0.4f;
    private static readonly float[] NeutralBgr = [28 / 255f, 23 / 255f, 20 / 255f];

    /// <param name="source">Square BGRA8 pixels, <paramref name="sourceSize"/> per side.</param>
    /// <returns>Opaque BGRA8 pixels, <paramref name="outputSize"/> per side.</returns>
    public static byte[] Render(byte[] source, int sourceSize, int outputSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(outputSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(source.Length, sourceSize * sourceSize * 4);

        var pixels = new float[sourceSize * sourceSize * 3];
        for (var i = 0; i < sourceSize * sourceSize; i++)
        {
            for (var c = 0; c < 3; c++)
            {
                pixels[(i * 3) + c] = source[(i * 4) + c] / 255f;
            }
        }

        // Three box blurs are close to a Gaussian.
        var radius = Math.Max(1, sourceSize / 6);
        for (var pass = 0; pass < 3; pass++)
        {
            pixels = Blur(pixels, sourceSize, radius, horizontal: true);
            pixels = Blur(pixels, sourceSize, radius, horizontal: false);
        }

        Grade(pixels);
        return Enlarge(pixels, sourceSize, outputSize);
    }

    private static float[] Blur(float[] input, int size, int radius, bool horizontal)
    {
        var output = new float[input.Length];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                for (var c = 0; c < 3; c++)
                {
                    var sum = 0f;
                    for (var offset = -radius; offset <= radius; offset++)
                    {
                        var sx = horizontal ? Math.Clamp(x + offset, 0, size - 1) : x;
                        var sy = horizontal ? y : Math.Clamp(y + offset, 0, size - 1);
                        sum += input[(((sy * size) + sx) * 3) + c];
                    }

                    output[(((y * size) + x) * 3) + c] = sum / ((radius * 2) + 1);
                }
            }
        }

        return output;
    }

    private static void Grade(float[] pixels)
    {
        var total = 0f;
        for (var i = 0; i < pixels.Length; i += 3)
        {
            total += Luma(pixels, i);
        }

        var average = total / (pixels.Length / 3);
        var exposure = average > TargetAverageLuma ? TargetAverageLuma / average : 1f;

        for (var i = 0; i < pixels.Length; i += 3)
        {
            var luma = Luma(pixels, i);
            for (var c = 0; c < 3; c++)
            {
                var saturated = Math.Clamp(luma + ((pixels[i + c] - luma) * Saturation), 0f, 1f) * exposure;
                pixels[i + c] = saturated + ((NeutralBgr[c] - saturated) * NeutralMix);
            }

            // Scaling all channels together lowers the brightness without changing the hue. The sRGB
            // curve isn't an exact power, so it can take a few steps.
            for (var luminance = Luminance(pixels, i); luminance > MaxLuminance; luminance = Luminance(pixels, i))
            {
                var scale = Math.Min(0.995f, MathF.Pow(MaxLuminance / luminance, 1 / 2.4f));
                for (var c = 0; c < 3; c++)
                {
                    pixels[i + c] *= scale;
                }
            }
        }
    }

    private static float Luminance(float[] bgr, int i)
        => (0.0722f * ToLinear(bgr[i])) + (0.7152f * ToLinear(bgr[i + 1])) + (0.2126f * ToLinear(bgr[i + 2]));

    private static float ToLinear(float value)
        => value <= 0.04045f ? value / 12.92f : MathF.Pow((value + 0.055f) / 1.055f, 2.4f);

    private static float Luma(float[] bgr, int i) => (0.0722f * bgr[i]) + (0.7152f * bgr[i + 1]) + (0.2126f * bgr[i + 2]);

    private static byte[] Enlarge(float[] pixels, int size, int outputSize)
    {
        var output = new byte[outputSize * outputSize * 4];

        // Fixed seed: the same cover always gives the same backdrop.
        var random = new Random(1);
        for (var y = 0; y < outputSize; y++)
        {
            var (y0, y1, ty) = Sample(y, size, outputSize);
            for (var x = 0; x < outputSize; x++)
            {
                var (x0, x1, tx) = Sample(x, size, outputSize);

                // Half a level of noise hides the banding dark gradients otherwise show.
                var dither = random.NextSingle() - 0.5f;
                var target = ((y * outputSize) + x) * 4;
                for (var c = 0; c < 3; c++)
                {
                    var top = Lerp(pixels[(((y0 * size) + x0) * 3) + c], pixels[(((y0 * size) + x1) * 3) + c], tx);
                    var bottom = Lerp(pixels[(((y1 * size) + x0) * 3) + c], pixels[(((y1 * size) + x1) * 3) + c], tx);
                    output[target + c] = (byte)Math.Clamp((Lerp(top, bottom, ty) * 255f) + dither + 0.5f, 0f, 255f);
                }

                output[target + 3] = 255;
            }
        }

        return output;
    }

    /// <summary>The two source pixels around an output pixel, and a smooth blend between them.</summary>
    private static (int First, int Second, float Blend) Sample(int position, int size, int outputSize)
    {
        var exact = Math.Clamp(((position + 0.5f) * size / outputSize) - 0.5f, 0f, size - 1);
        var first = (int)exact;
        return (first, Math.Min(first + 1, size - 1), exact - first);
    }

    private static float Lerp(float a, float b, float t) => a + ((b - a) * t);
}
