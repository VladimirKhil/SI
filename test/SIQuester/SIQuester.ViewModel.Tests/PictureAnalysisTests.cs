using SIQuester.ViewModel.Helpers;

namespace SIQuester.ViewModel.Tests;

/// <summary>
/// Tests for the picture analysis used by image compression: palette, comparison and picture kind.
/// </summary>
[TestFixture]
internal sealed class PictureAnalysisTests
{
    [Test]
    public void Quantize_FewColors_ShouldBeExact()
    {
        var (pixels, width, height) = CreatePicture(40, 30, (x, y) => x < 20 ? (255, 200, 10, 10) : (255, y * 8, 200, 10));

        var quantized = PaletteQuantizer.Quantize(pixels, width, height);

        Assert.Multiple(() =>
        {
            Assert.That(quantized.IsExact, Is.True);
            Assert.That(Restore(quantized), Is.EqualTo(pixels));
        });
    }

    [Test]
    public void Quantize_SoftShadow_ShouldKeepSemiTransparency()
    {
        // A colored disk with a soft shadow on a large transparent canvas: thousands of RGBA colors
        var (pixels, width, height) = CreatePicture(200, 200, (x, y) =>
        {
            var distance = Math.Sqrt((x - 100) * (x - 100) + (y - 100) * (y - 100));

            if (distance < 40)
            {
                return (255, (byte)(150 + x / 4), (byte)(60 + y / 3), 30);
            }

            var alpha = Math.Clamp(255 - (distance - 40) * 6, 0, 255);
            return ((byte)alpha, 0, 0, 0);
        });

        var quantized = PaletteQuantizer.Quantize(pixels, width, height);
        var restored = Restore(quantized);

        Assert.Multiple(() =>
        {
            Assert.That(quantized.IsExact, Is.False);
            Assert.That(quantized.Palette, Has.Length.LessThanOrEqualTo(256));
            Assert.That(PixelComparison.LooksLike(pixels, restored, width, height, 2.5), Is.True);
        });
    }

    [Test]
    public void LooksLike_ShouldRejectAlphaStepEvenOnSinglePixel()
    {
        var (pixels, width, height) = CreatePicture(100, 100, (x, y) => (128, 50, 50, 50));
        var changed = (byte[])pixels.Clone();
        changed[3] = 255; // one pixel became opaque

        Assert.That(PixelComparison.LooksLike(pixels, changed, width, height, 2.5), Is.False);
    }

    [Test]
    public void LooksLike_LargeTransparentArea_ShouldNotHideDamagedObject()
    {
        // A small object (2% of the area) on a transparent canvas, recolored
        var (pixels, width, height) = CreatePicture(500, 500, (x, y) => x < 70 && y < 70 ? (255, 200, 30, 30) : (0, 0, 0, 0));
        var (damaged, _, _) = CreatePicture(500, 500, (x, y) => x < 70 && y < 70 ? (255, 170, 60, 30) : (0, 0, 0, 0));

        Assert.That(PixelComparison.LooksLike(pixels, damaged, width, height, 2.5), Is.False);
    }

    [Test]
    public void Analyze_Screenshot_ShouldBeGraphics()
    {
        // Flat background with thin colored lines (text-like) and a little JPEG-like noise
        var random = new Random(1);
        var (pixels, width, height) = CreatePicture(400, 300, (x, y) => y % 12 < 2 && x % 7 < 4
            ? (255, 200, 20, 20)
            : (255, (byte)(240 + random.Next(3)), (byte)(240 + random.Next(3)), (byte)(240 + random.Next(3))));

        Assert.That(PictureTraits.Analyze(pixels, width, height).IsGraphics, Is.True);
    }

    [Test]
    public void Analyze_GrayscalePhoto_ShouldNotBeGraphics()
    {
        // Few colors (gray only), but grain everywhere
        var random = new Random(2);
        var (pixels, width, height) = CreatePicture(400, 300, (x, y) =>
        {
            var gray = (byte)Math.Clamp(x / 2 + random.Next(-12, 13), 0, 255);
            return (255, gray, gray, gray);
        });

        var traits = PictureTraits.Analyze(pixels, width, height);

        Assert.That(traits.IsGraphics, Is.False);
    }

    [Test]
    public void Analyze_SmoothPhoto_ShouldNotBeGraphics()
    {
        // Downscaled smooth photo: most neighbors are almost equal, but there are no sharp edges
        var (pixels, width, height) = CreatePicture(400, 300, (x, y) => (255, 60 + x / 3, 90 + y / 4, 150 - x / 5));

        Assert.That(PictureTraits.Analyze(pixels, width, height).IsGraphics, Is.False);
    }

    [Test]
    public void LooksLike_HeavyDitheringGrain_ShouldFail()
    {
        // Every pixel is ±8 off in a checkerboard: 2×2 blocks average out, the grain is still visible
        var (pixels, width, height) = CreatePicture(100, 100, (x, y) => (255, 128, 128, 128));
        var (grainy, _, _) = CreatePicture(100, 100, (x, y) => (x + y) % 2 == 0 ? (255, 136, 136, 136) : (255, 120, 120, 120));

        Assert.That(PixelComparison.LooksLike(pixels, grainy, width, height, 2.5), Is.False);
    }

    [Test]
    public void Analyze_DarkPhoto_ShouldBeDark()
    {
        var random = new Random(3);
        var (pixels, width, height) = CreatePicture(200, 200, (x, y) => (255, (byte)(20 + random.Next(20)), (byte)(15 + random.Next(20)), (byte)(30 + random.Next(20))));

        Assert.That(PictureTraits.Analyze(pixels, width, height).IsDark, Is.True);
    }

    private static (byte[], int, int) CreatePicture(int width, int height, Func<int, int, (int A, int R, int G, int B)> color)
    {
        var pixels = new byte[width * height * 4];

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (a, r, g, b) = color(x, y);
                var i = (y * width + x) * 4;
                pixels[i] = (byte)b;
                pixels[i + 1] = (byte)g;
                pixels[i + 2] = (byte)r;
                pixels[i + 3] = (byte)a;
            }
        }

        return (pixels, width, height);
    }

    private static byte[] Restore(QuantizedImage quantized)
    {
        var pixels = new byte[quantized.Indices.Length * 4];

        for (var p = 0; p < quantized.Indices.Length; p++)
        {
            var c = quantized.Palette[quantized.Indices[p]];
            pixels[p * 4] = (byte)c;
            pixels[p * 4 + 1] = (byte)(c >> 8);
            pixels[p * 4 + 2] = (byte)(c >> 16);
            pixels[p * 4 + 3] = (byte)(c >> 24);
        }

        return pixels;
    }
}
