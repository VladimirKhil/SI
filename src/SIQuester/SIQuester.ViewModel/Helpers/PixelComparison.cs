namespace SIQuester.ViewModel.Helpers;

/// <summary>
/// Compares two BGRA pictures of the same size the way a viewer sees them.
/// </summary>
public static class PixelComparison
{
    /// <summary>
    /// Maximum alpha difference of a single pixel: more makes a visible step on a soft edge or shadow.
    /// </summary>
    public const int MaxPixelAlphaError = 40;

    /// <summary>
    /// The per-pixel average error may be this many times larger than the 2×2 block average (dithering).
    /// </summary>
    public const double PixelErrorFactor = 2;

    /// <summary>
    /// Checks that <paramref name="candidate" /> looks the same as <paramref name="original" />.
    /// </summary>
    /// <remarks>
    /// Colors are compared premultiplied by alpha (invisible pixels don't count) in 2×2 blocks, so light dithering,
    /// which the eye averages, does not fail the check, while banding and wrong colors do. Heavy dithering grain is
    /// limited by a separate per-pixel average.
    /// The average is taken over visible pixels only, so a large transparent area can't hide a damaged object.
    /// No pixel may change its alpha noticeably.
    /// </remarks>
    /// <param name="maxMeanColorError">Maximum average color error (0…255 per channel).</param>
    public static bool LooksLike(byte[] original, byte[] candidate, int width, int height, double maxMeanColorError)
    {
        if (original.Length != candidate.Length || original.Length != width * height * 4)
        {
            return false;
        }

        long alphaErrorSum = 0;
        long visiblePixels = 0;

        for (var i = 3; i < original.Length; i += 4)
        {
            var alphaError = Math.Abs(original[i] - candidate[i]);

            if (alphaError > MaxPixelAlphaError)
            {
                return false;
            }

            if (original[i] > 0 || candidate[i] > 0)
            {
                alphaErrorSum += alphaError;
                visiblePixels++;
            }
        }

        if (visiblePixels == 0)
        {
            return true;
        }

        if ((double)alphaErrorSum / visiblePixels > 3)
        {
            return false;
        }

        // Per pixel: dithering grain is averaged by the eye only up to a point; a grainy smooth photo must fail
        double pixelError = 0;

        for (var i = 0; i < original.Length; i += 4)
        {
            var a1 = original[i + 3] / 255.0;
            var a2 = candidate[i + 3] / 255.0;

            pixelError += (Math.Abs(original[i] * a1 - candidate[i] * a2)
                + Math.Abs(original[i + 1] * a1 - candidate[i + 1] * a2)
                + Math.Abs(original[i + 2] * a1 - candidate[i + 2] * a2)) / 3;
        }

        if (pixelError / visiblePixels > maxMeanColorError * PixelErrorFactor)
        {
            return false;
        }

        double colorError = 0;
        double visibleWeight = 0;

        for (var y = 0; y < height; y += 2)
        {
            for (var x = 0; x < width; x += 2)
            {
                double r1 = 0, g1 = 0, b1 = 0, r2 = 0, g2 = 0, b2 = 0, weight = 0;

                for (var dy = 0; dy < 2 && y + dy < height; dy++)
                {
                    for (var dx = 0; dx < 2 && x + dx < width; dx++)
                    {
                        var i = ((y + dy) * width + x + dx) * 4;
                        var a1 = original[i + 3] / 255.0;
                        var a2 = candidate[i + 3] / 255.0;

                        b1 += original[i] * a1;
                        g1 += original[i + 1] * a1;
                        r1 += original[i + 2] * a1;
                        b2 += candidate[i] * a2;
                        g2 += candidate[i + 1] * a2;
                        r2 += candidate[i + 2] * a2;
                        weight += Math.Max(a1, a2);
                    }
                }

                if (weight == 0)
                {
                    continue;
                }

                // Sum of block errors: equals the average block error × visible weight
                colorError += (Math.Abs(r1 - r2) + Math.Abs(g1 - g2) + Math.Abs(b1 - b2)) / 3;
                visibleWeight += weight;
            }
        }

        return colorError / visibleWeight <= maxMeanColorError;
    }
}
