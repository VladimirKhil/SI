using SIPackages;
using SIQuester.Model;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SIQuester.Helpers;

/// <summary>
/// Makes pictures fit the SIGame size limit (1 MB) with the built-in WPF codecs. Audio and video are not compressed.
/// </summary>
internal static class MediaShrinker
{
    /// <summary>
    /// Returns a compressed copy that fits <paramref name="maxBytes" />, or null when it can't be done.
    /// </summary>
    public static string? Shrink(string path, string collectionName, long maxBytes) => collectionName switch
    {
        CollectionNames.ImagesStorageName => ShrinkImage(path, maxBytes),
        _ => null
    };

    // ----- Pictures -----

    /// <summary>
    /// Longest side of a compressed picture. Pictures are shown in the game window, so Full HD is enough,
    /// and every byte saved on extra pixels goes to quality.
    /// </summary>
    private const int MaxLongSide = 1920;

    /// <summary>
    /// JPEG quality range. Below the minimum, artifacts become visible, so the picture is downscaled instead.
    /// </summary>
    private const int MinJpegQuality = 70;

    private const int MaxJpegQuality = 92;

    /// <summary>
    /// Downscale step when the picture does not fit even at the minimum quality.
    /// </summary>
    private const double ScaleStep = 0.85;

    /// <summary>
    /// Re-encodes the picture: keeps the largest size (up to <see cref="MaxLongSide" />) at which it fits with
    /// acceptable quality, then picks the highest JPEG quality that still fits.
    /// Pictures with transparency stay PNG; others become JPEG. Animated GIF and AVIF are left as is.
    /// </summary>
    private static string? ShrinkImage(string path, long maxBytes)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();

        if (extension is ".gif" or ".avif")
        {
            return null; // would lose animation / no encoder
        }

        BitmapSource source;

        try
        {
            var decoder = BitmapDecoder.Create(new Uri(path), BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];

            // Phone photos are often stored sideways with an EXIF "rotate me" tag; the new file has no tags,
            // so turn the pixels themselves
            source = ApplyExifOrientation(frame, ReadExifOrientation(frame));
        }
        catch
        {
            return null; // format not supported by Windows codecs
        }

        var keepTransparency = HasTransparency(source);

        // Larger than a screen makes no sense in the game
        var longSide = Math.Max(source.PixelWidth, source.PixelHeight);
        var scale = Math.Min(1.0, (double)MaxLongSide / longSide);

        for (var attempt = 0; attempt < 16; attempt++)
        {
            BitmapSource frame = scale < 0.999
                ? new TransformedBitmap(source, new ScaleTransform(scale, scale))
                : source;

            var data = keepTransparency
                ? Encode(new PngBitmapEncoder(), frame)
                : EncodeBestJpeg(new FormatConvertedBitmap(frame, PixelFormats.Bgr24, null, 0), maxBytes);

            if (data != null && data.Length <= maxBytes)
            {
                var output = CreateOutputPath(path, keepTransparency ? ".png" : ".jpg");
                File.WriteAllBytes(output, data);
                return output;
            }

            scale *= ScaleStep;
        }

        return null;
    }

    /// <summary>
    /// Finds the highest JPEG quality at which the picture fits <paramref name="maxBytes" /> (binary search,
    /// about five encodings).
    /// </summary>
    /// <returns>Encoded picture or null when it does not fit even at <see cref="MinJpegQuality" />.</returns>
    private static byte[]? EncodeBestJpeg(BitmapSource frame, long maxBytes)
    {
        // One encoding is enough to see that this size needs downscaling
        var best = EncodeJpeg(frame, MinJpegQuality);

        if (best.Length > maxBytes)
        {
            return null;
        }

        int low = MinJpegQuality, high = MaxJpegQuality; // low always fits

        while (low < high)
        {
            var quality = (low + high + 1) / 2;
            var data = EncodeJpeg(frame, quality);

            if (data.Length <= maxBytes)
            {
                low = quality;
                best = data;
            }
            else
            {
                high = quality - 1;
            }
        }

        return best;
    }

    private static byte[] EncodeJpeg(BitmapSource frame, int quality) =>
        Encode(new JpegBitmapEncoder { QualityLevel = quality }, frame);

    /// <summary>
    /// EXIF orientation (1 = as stored; 2…8 = mirrored and/or rotated), 1 when there is no tag.
    /// </summary>
    private static int ReadExifOrientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata metadata && metadata.GetQuery("System.Photo.Orientation") is ushort value)
            {
                return value;
            }
        }
        catch
        {
            // No readable metadata
        }

        return 1;
    }

    /// <summary>
    /// Turns the picture so that it looks the way the EXIF orientation says it should.
    /// </summary>
    private static BitmapSource ApplyExifOrientation(BitmapSource source, int orientation)
    {
        Transform? transform = orientation switch
        {
            2 => new ScaleTransform(-1, 1), // mirrored
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1), // mirrored upside down
            5 => new TransformGroup { Children = { new RotateTransform(90), new ScaleTransform(-1, 1) } },
            6 => new RotateTransform(90),
            7 => new TransformGroup { Children = { new RotateTransform(90), new ScaleTransform(1, -1) } },
            8 => new RotateTransform(270),
            _ => null,
        };

        return transform == null ? source : new TransformedBitmap(source, transform);
    }

    private static byte[] Encode(BitmapEncoder encoder, BitmapSource frame)
    {
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Whether the picture really uses transparency (an alpha channel alone is not enough).
    /// </summary>
    private static bool HasTransparency(BitmapSource source)
    {
        var format = source.Format;

        if (format != PixelFormats.Bgra32 && format != PixelFormats.Pbgra32 && format != PixelFormats.Prgba64
            && format != PixelFormats.Rgba64 && format != PixelFormats.Prgba128Float && format != PixelFormats.Rgba128Float
            && format != PixelFormats.Indexed1 && format != PixelFormats.Indexed2 && format != PixelFormats.Indexed4 && format != PixelFormats.Indexed8)
        {
            return false;
        }

        var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = bgra.PixelWidth * 4;
        var pixels = new byte[stride * bgra.PixelHeight];
        bgra.CopyPixels(pixels, stride, 0);

        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] < 250)
            {
                return true;
            }
        }

        return false;
    }

    private static string CreateOutputPath(string source, string extension)
    {
        var dir = Path.Combine(Path.GetTempPath(), AppSettings.ProductName, AppSettings.MediaFolderName, Guid.NewGuid().ToString());
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, Path.GetFileNameWithoutExtension(source) + extension);
    }
}
