namespace SIQuester.ViewModel.Helpers;

/// <summary>
/// Picture reduced to a palette: up to 256 colors with full 8-bit alpha in each palette entry.
/// </summary>
/// <param name="Palette">Palette colors as 0xAARRGGBB.</param>
/// <param name="Indices">Palette index of every pixel, row by row.</param>
/// <param name="IsExact">The picture had no more colors than the palette: nothing was lost.</param>
public sealed record QuantizedImage(uint[] Palette, byte[] Indices, bool IsExact);

/// <summary>
/// Reduces a BGRA picture to an 8-bit palette (median cut in RGBA space + Floyd–Steinberg dithering).
/// </summary>
/// <remarks>
/// The WIC palette converter uses a hard alpha threshold, so soft shadows and antialiased edges are lost.
/// Here every palette entry has its own alpha, so semi-transparency survives (a PNG with PLTE + tRNS).
/// </remarks>
public static class PaletteQuantizer
{
    private const int MaxPaletteSize = 256;

    /// <summary>
    /// Diffused error is limited so that a single wrong pixel can't start a visible streak.
    /// </summary>
    private const float MaxDiffusedError = 32f;

    /// <summary>
    /// Quantizes a picture.
    /// </summary>
    /// <param name="bgra">Pixels (B, G, R, A per pixel), row by row without padding.</param>
    /// <param name="width">Picture width.</param>
    /// <param name="height">Picture height.</param>
    public static QuantizedImage Quantize(byte[] bgra, int width, int height)
    {
        if (bgra.Length != width * height * 4)
        {
            throw new ArgumentException("Pixel buffer size does not match the picture size", nameof(bgra));
        }

        return TryQuantizeExactly(bgra) ?? QuantizeApproximately(bgra, width, height);
    }

    /// <summary>
    /// Pictures with up to 256 colors (all fully transparent pixels count as one) get an exact palette.
    /// </summary>
    private static QuantizedImage? TryQuantizeExactly(byte[] bgra)
    {
        var indexOf = new Dictionary<uint, byte>();
        var palette = new List<uint>();
        var indices = new byte[bgra.Length / 4];

        for (int i = 0, p = 0; i < bgra.Length; i += 4, p++)
        {
            var color = ToArgb(bgra, i);

            if (!indexOf.TryGetValue(color, out var index))
            {
                if (palette.Count == MaxPaletteSize)
                {
                    return null;
                }

                index = (byte)palette.Count;
                indexOf[color] = index;
                palette.Add(color);
            }

            indices[p] = index;
        }

        return new QuantizedImage(palette.ToArray(), indices, true);
    }

    private static QuantizedImage QuantizeApproximately(byte[] bgra, int width, int height)
    {
        // Histogram over 5 bits per channel (RGBA): far fewer entries than pixels
        var buckets = new Dictionary<int, Bucket>();
        var hasTransparent = false;

        for (var i = 0; i < bgra.Length; i += 4)
        {
            var a = bgra[i + 3];

            if (a == 0)
            {
                hasTransparent = true;
                continue;
            }

            var key = (a >> 3) << 15 | (bgra[i + 2] >> 3) << 10 | (bgra[i + 1] >> 3) << 5 | (bgra[i] >> 3);

            if (!buckets.TryGetValue(key, out var bucket))
            {
                buckets[key] = bucket = new Bucket(key);
            }

            bucket.Add(bgra[i + 2], bgra[i + 1], bgra[i], a);
        }

        var palette = new List<uint>();

        if (hasTransparent)
        {
            palette.Add(0); // fully transparent
        }

        foreach (var box in MedianCut(buckets.Values.ToArray(), MaxPaletteSize - palette.Count))
        {
            palette.Add(box.AverageColor());
        }

        var paletteArray = palette.ToArray();
        var indices = Dither(bgra, width, height, paletteArray, hasTransparent);

        return new QuantizedImage(paletteArray, indices, false);
    }

    private static List<Box> MedianCut(Bucket[] buckets, int colorCount)
    {
        var boxes = new List<Box>();

        if (buckets.Length == 0)
        {
            return boxes;
        }

        boxes.Add(new Box(buckets));

        while (boxes.Count < colorCount)
        {
            // The box with the largest spread weighted by its pixel count is split first
            Box? target = null;
            double bestScore = 0;

            foreach (var box in boxes)
            {
                if (box.Buckets.Length < 2)
                {
                    continue;
                }

                var score = box.LargestRange * Math.Sqrt(box.Weight);

                if (score > bestScore)
                {
                    bestScore = score;
                    target = box;
                }
            }

            if (target == null)
            {
                break; // every box is a single color
            }

            boxes.Remove(target);
            var (left, right) = target.Split();
            boxes.Add(left);
            boxes.Add(right);
        }

        return boxes;
    }

    private static byte[] Dither(byte[] bgra, int width, int height, uint[] palette, bool hasTransparent)
    {
        var indices = new byte[width * height];
        var cache = new Dictionary<int, byte>();

        // Error rows: current and next, 3 color channels, one extra pixel on each side
        var current = new float[(width + 2) * 3];
        var next = new float[(width + 2) * 3];

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var a = bgra[i + 3];

                if (a == 0 && hasTransparent)
                {
                    indices[y * width + x] = 0;
                    continue;
                }

                var e = (x + 1) * 3;
                var r = Clamp(bgra[i + 2] + current[e]);
                var g = Clamp(bgra[i + 1] + current[e + 1]);
                var b = Clamp(bgra[i] + current[e + 2]);

                var key = a << 18 | (r >> 2) << 12 | (g >> 2) << 6 | (b >> 2);

                if (!cache.TryGetValue(key, out var index))
                {
                    index = FindNearest(palette, r, g, b, a, hasTransparent ? 1 : 0);
                    cache[key] = index;
                }

                indices[y * width + x] = index;

                var chosen = palette[index];

                // Errors of almost invisible pixels matter less
                var weight = a / 255f;
                Diffuse(current, next, e, (r - (int)((chosen >> 16) & 0xFF)) * weight, 0);
                Diffuse(current, next, e, (g - (int)((chosen >> 8) & 0xFF)) * weight, 1);
                Diffuse(current, next, e, (b - (int)(chosen & 0xFF)) * weight, 2);
            }

            (current, next) = (next, current);
            Array.Clear(next);
        }

        return indices;
    }

    private static void Diffuse(float[] current, float[] next, int e, float error, int channel)
    {
        error = Math.Clamp(error, -MaxDiffusedError, MaxDiffusedError);

        current[e + 3 + channel] += error * 7 / 16;
        next[e - 3 + channel] += error * 3 / 16;
        next[e + channel] += error * 5 / 16;
        next[e + 3 + channel] += error * 1 / 16;
    }

    /// <summary>
    /// Nearest palette entry by what is visible: premultiplied color plus alpha.
    /// </summary>
    private static byte FindNearest(uint[] palette, int r, int g, int b, int a, int start)
    {
        var best = start;
        var bestDistance = long.MaxValue;
        var pr = r * a;
        var pg = g * a;
        var pb = b * a;

        for (var i = start; i < palette.Length; i++)
        {
            var c = palette[i];
            var ca = (int)(c >> 24);
            var dr = (pr - (int)((c >> 16) & 0xFF) * ca) / 255;
            var dg = (pg - (int)((c >> 8) & 0xFF) * ca) / 255;
            var db = (pb - (int)(c & 0xFF) * ca) / 255;
            var da = a - ca;

            // Alpha errors are weighted heavily: a wrong alpha on an antialiased edge is a visible step
            var distance = (long)dr * dr + (long)dg * dg + (long)db * db + 16L * da * da;

            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }

        return (byte)best;
    }

    private static int Clamp(float value) => (int)Math.Clamp(MathF.Round(value), 0, 255);

    private static uint ToArgb(byte[] bgra, int i) =>
        bgra[i + 3] == 0 ? 0u : (uint)(bgra[i + 3] << 24 | bgra[i + 2] << 16 | bgra[i + 1] << 8 | bgra[i]);

    private sealed class Bucket(int key)
    {
        public int Key { get; } = key;

        public long Count;
        public long SumR;
        public long SumG;
        public long SumB;
        public long SumA;

        /// <summary>
        /// 5-bit coordinate of a channel: 0 = A, 1 = R, 2 = G, 3 = B.
        /// </summary>
        public int Coordinate(int channel) => (Key >> (15 - channel * 5)) & 0x1F;

        public void Add(int r, int g, int b, int a)
        {
            Count++;
            SumR += r;
            SumG += g;
            SumB += b;
            SumA += a;
        }
    }

    private sealed class Box
    {
        public Bucket[] Buckets { get; }

        public long Weight { get; }

        public int LargestRange { get; }

        private readonly int _largestChannel;

        public Box(Bucket[] buckets)
        {
            Buckets = buckets;
            Weight = buckets.Sum(b => b.Count);

            for (var channel = 0; channel < 4; channel++)
            {
                int min = int.MaxValue, max = int.MinValue;

                foreach (var bucket in buckets)
                {
                    var value = bucket.Coordinate(channel);
                    min = Math.Min(min, value);
                    max = Math.Max(max, value);
                }

                // Alpha differences are more visible on edges: count them twice
                var range = (max - min) * (channel == 0 ? 2 : 1);

                if (range > LargestRange)
                {
                    LargestRange = range;
                    _largestChannel = channel;
                }
            }
        }

        /// <summary>
        /// Splits the box at the weighted median of its widest channel.
        /// </summary>
        public (Box, Box) Split()
        {
            var sorted = Buckets.OrderBy(b => b.Coordinate(_largestChannel)).ToArray();
            var half = Weight / 2;
            long accumulated = 0;
            var splitAt = 1;

            for (var i = 0; i < sorted.Length - 1; i++)
            {
                accumulated += sorted[i].Count;

                if (accumulated >= half)
                {
                    splitAt = i + 1;
                    break;
                }

                splitAt = i + 1;
            }

            return (new Box(sorted[..splitAt]), new Box(sorted[splitAt..]));
        }

        public uint AverageColor()
        {
            long count = 0, r = 0, g = 0, b = 0, a = 0;

            foreach (var bucket in Buckets)
            {
                count += bucket.Count;
                r += bucket.SumR;
                g += bucket.SumG;
                b += bucket.SumB;
                a += bucket.SumA;
            }

            return (uint)((a / count) << 24 | (r / count) << 16 | (g / count) << 8 | (b / count));
        }
    }
}
