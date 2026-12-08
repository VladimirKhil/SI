using SIPackages;
using SIQuester.Model;
using SIQuester.ViewModel.Helpers;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SIQuester.Helpers;

/// <summary>
/// Makes pictures fit the SIGame size limit (1 MB) with the built-in WPF (WIC) codecs. Audio and video are not compressed.
/// </summary>
/// <remarks>
/// The limit is a hard one: a package with quality control does not accept a larger file, so a file that is
/// only slightly larger is still compressed. The search starts from the full screen size and the highest quality,
/// so such a file loses almost nothing.
/// </remarks>
internal static class MediaShrinker
{
    /// <summary>
    /// Frame the picture is fitted into. Pictures are shown in the game window, so pixels beyond Full HD
    /// (in either direction) only take bytes that could go to quality.
    /// </summary>
    private const int MaxWidth = 1920;

    private const int MaxHeight = 1080;

    /// <summary>
    /// The picture is never made smaller than this (long side). If it does not fit even then, the original
    /// file is kept, and the user decides what to do.
    /// </summary>
    private const int MinLongSide = 800;

    /// <summary>
    /// Downscale step when no encoding fits at the current size.
    /// </summary>
    private const double ScaleStep = 0.85;

    /// <summary>
    /// JPEG quality range for photos. Below the minimum, artifacts become visible, so the picture is downscaled instead.
    /// </summary>
    private const int MinPhotoJpegQuality = 70;

    /// <summary>
    /// Minimum JPEG quality for dark photos: smooth dark areas show banding and blocks earlier.
    /// </summary>
    private const int MinDarkPhotoJpegQuality = 80;

    /// <summary>
    /// Minimum JPEG quality for graphics (text, screenshots, diagrams): WPF always uses 4:2:0 chroma subsampling,
    /// so lower qualities blur colored text and thin lines.
    /// </summary>
    private const int MinGraphicsJpegQuality = 85;

    private const int MaxJpegQuality = 92;

    /// <summary>
    /// Pictures whose every pixel has at least this alpha are treated as opaque (flattened onto black).
    /// </summary>
    private const byte NearlyOpaqueAlpha = 250;

    /// <summary>
    /// Maximum average color error (0…255 per channel) for a 256-color palette version to be accepted.
    /// </summary>
    private const double MaxPaletteColorError = 2.5;

    /// <summary>
    /// CMYK profile shipped with Windows (U.S. Web Coated SWOP): used for CMYK pictures without their own profile.
    /// </summary>
    private static readonly string SystemCmykProfile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "spool", "drivers", "color", "RSWOP.icm");

    /// <summary>
    /// Returns a compressed copy that fits <paramref name="maxBytes" />, or null when it can't be done
    /// (or isn't needed): then the original file must be used.
    /// </summary>
    public static string? Shrink(string path, string collectionName, long maxBytes) => collectionName switch
    {
        CollectionNames.ImagesStorageName => ShrinkImage(path, maxBytes),
        _ => null
    };

    // ----- Pictures -----

    /// <summary>
    /// Re-encodes the picture so that it fits the limit with the best possible quality:
    /// lossless PNG or a 256-color palette PNG for graphics, JPEG with the highest fitting quality for photos;
    /// the picture is downscaled only when nothing fits at the current size.
    /// Animated pictures and pictures that already fit are left as is.
    /// </summary>
    private static string? ShrinkImage(string path, long maxBytes)
    {
        try
        {
            // FileStream: no Uri parsing of paths with '#', '%' and so on, and the file is not loaded into memory
            // as a whole: the header check seeks over the chunks, the decoder reads what it needs
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);

            if (stream.Length <= maxBytes)
            {
                return null; // Fits already: re-encoding could only lose quality
            }

            // The real format, not the extension: GIF saved as .jpg, APNG, animated WebP etc.
            var info = ImageFileInfo.Read(stream);

            if (info.IsAnimated)
            {
                return null; // Re-encoding one frame would destroy the animation
            }

            stream.Position = 0;

            // IgnoreColorProfile: RGB pixels stay in the original color space, and its ICC profile is written
            // to the new file (see Encode), so no color conversion happens at all
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);

            // Several frames are fine only for icons and multi-page TIFF. For any other format (GIF, WebP or HEIF
            // through system codecs) it is an animation that the header check did not see
            if (decoder.Frames.Count == 0
                || decoder.Frames.Count > 1 && info.Container is not (ImageContainer.Ico or ImageContainer.Tiff))
            {
                return null;
            }

            var frame = PickMainFrame(decoder.Frames);
            var colorContexts = GetColorContexts(frame);

            // Windows metadata has EXIF only for JPEG / TIFF; other decoders throw on the query
            var orientation = info.ExifOrientation != 1 || info.Container is not (ImageContainer.Jpeg or ImageContainer.Tiff)
                ? info.ExifOrientation
                : ReadExifOrientation(frame);

            // The picture is decoded once, straight to screen size; later downscale steps start from this copy
            var image = RenderFitted(frame, orientation);

            // A lossless original (screenshot, drawing) is worth trying as lossless PNG first
            var isLosslessSource = info.Container is ImageContainer.Png or ImageContainer.Bmp or ImageContainer.Gif or ImageContainer.Tiff;

            var result = Compress(image, maxBytes, isLosslessSource, colorContexts);

            if (result == null)
            {
                return null;
            }

            var output = CreateOutputPath(result.Value.Extension);
            File.WriteAllBytes(output, result.Value.Data);
            return output;
        }
        catch
        {
            return null; // format not supported by Windows codecs or a broken file
        }
    }

    /// <summary>
    /// Decodes the frame turned by its EXIF orientation and fitted into the screen frame
    /// (a vertical photo gets 1080 px in height, not 1920).
    /// </summary>
    private static Pixels RenderFitted(BitmapFrame frame, int orientation)
    {
        var width = orientation >= 5 ? frame.PixelHeight : frame.PixelWidth;
        var height = orientation >= 5 ? frame.PixelWidth : frame.PixelHeight;
        var scale = Math.Min(1.0, Math.Min((double)MaxWidth / width, (double)MaxHeight / height));

        if (frame.Format == PixelFormats.Cmyk32)
        {
            // A plain CMYK → RGB conversion makes colors oversaturated: use the picture's own profile
            // or the standard one. The new file is sRGB
            var converted = ConvertCmykToSrgb(frame);

            if (converted != null)
            {
                try
                {
                    return Pixels.From(Scale(ApplyExifOrientation(converted, orientation), scale));
                }
                catch
                {
                    // The profile can't be applied: plain conversion below
                }
            }
        }

        return Pixels.From(Scale(ApplyExifOrientation(frame, orientation), scale));
    }

    private static BitmapSource? ConvertCmykToSrgb(BitmapFrame frame)
    {
        ColorContext? cmykProfile = null;

        try
        {
            if (frame.ColorContexts is { Count: > 0 } contexts)
            {
                cmykProfile = contexts[0];
            }
        }
        catch
        {
            // Broken embedded profile
        }

        try
        {
            if (cmykProfile == null && File.Exists(SystemCmykProfile))
            {
                cmykProfile = new ColorContext(new Uri(SystemCmykProfile));
            }

            return cmykProfile == null
                ? null
                : new ColorConvertedBitmap(frame, cmykProfile, new ColorContext(PixelFormats.Bgra32), PixelFormats.Bgra32);
        }
        catch
        {
            return null;
        }
    }

    private static (byte[] Data, string Extension)? Compress(
        Pixels fitted,
        long maxBytes,
        bool isLosslessSource,
        ReadOnlyCollection<ColorContext>? colorContexts)
    {
        var minAlpha = fitted.GetMinAlpha();

        // Almost opaque (alpha 250…254, e.g. a photo exported with an alpha channel): flatten it onto black.
        // The difference is invisible, there is no fringe, and the picture can be a full-size JPEG
        if (minAlpha is >= NearlyOpaqueAlpha and < 255)
        {
            fitted.Flatten();
        }

        var hasTransparency = minAlpha < NearlyOpaqueAlpha;

        // The picture is analyzed once, at screen size (not at its original size: less memory)
        var traits = PictureTraits.Analyze(fitted.Data, fitted.Width, fitted.Height);

        var minJpegQuality = traits.IsGraphics ? MinGraphicsJpegQuality
            : traits.IsDark ? MinDarkPhotoJpegQuality
            : MinPhotoJpegQuality;

        var state = new CompressionState(maxBytes, colorContexts)
        {
            TryLosslessPng = traits.IsGraphics || isLosslessSource,
            TryPalette = hasTransparency || traits.IsGraphics,
            MinJpegQuality = minJpegQuality,
        };

        var minScale = Math.Min(1.0, (double)MinLongSide / Math.Max(fitted.Width, fitted.Height));
        var scale = 1.0;
        var image = fitted;

        while (true)
        {
            var data = hasTransparency ? EncodeWithTransparency(image, state) : EncodeOpaque(image, state);

            if (data != null)
            {
                return data;
            }

            if (scale <= minScale + 1e-6)
            {
                return null; // Would become too small: keep the original
            }

            scale = Math.Max(minScale, scale * ScaleStep);
            image = Pixels.From(Scale(fitted.ToPremultipliedBitmap(), scale));
        }
    }

    /// <summary>
    /// Settings and findings shared by the downscale steps.
    /// </summary>
    private sealed class CompressionState(long maxBytes, ReadOnlyCollection<ColorContext>? colorContexts)
    {
        public long MaxBytes { get; } = maxBytes;

        public ReadOnlyCollection<ColorContext>? ColorContexts { get; } = colorContexts;

        public bool TryLosslessPng { get; init; }

        /// <summary>
        /// Turned off when the palette version did not look like the original: a smaller copy of the same picture
        /// would most likely fail too, and the check is expensive.
        /// </summary>
        public bool TryPalette { get; set; }

        public int MinJpegQuality { get; init; }
    }

    /// <summary>
    /// PNG keeps the transparency: full color first, then a 256-color palette (several times smaller).
    /// </summary>
    private static (byte[], string)? EncodeWithTransparency(Pixels image, CompressionState state)
    {
        var png = Encode(() => new PngBitmapEncoder(), image.ToBitmap(), state.ColorContexts);

        if (png.Length <= state.MaxBytes)
        {
            return (png, ".png");
        }

        var palette = TryEncodePalettePng(image, state);
        return palette != null ? (palette, ".png") : null;
    }

    /// <summary>
    /// Graphics and lossless originals: lossless PNG first. Graphics: then a 256-color palette PNG if it looks the same.
    /// Then JPEG.
    /// </summary>
    private static (byte[], string)? EncodeOpaque(Pixels image, CompressionState state)
    {
        var opaque = new FormatConvertedBitmap(image.ToBitmap(), PixelFormats.Bgr24, null, 0);

        if (state.TryLosslessPng)
        {
            var png = Encode(() => new PngBitmapEncoder(), opaque, state.ColorContexts);

            if (png.Length <= state.MaxBytes)
            {
                return (png, ".png");
            }
        }

        var palette = TryEncodePalettePng(image, state);

        if (palette != null)
        {
            return (palette, ".png");
        }

        var jpeg = EncodeBestJpeg(opaque, state.MaxBytes, state.MinJpegQuality, state.ColorContexts);
        return jpeg != null ? (jpeg, ".jpg") : null;
    }

    /// <summary>
    /// 8-bit palette PNG (up to 256 colors, each with its own alpha, so soft edges and shadows survive).
    /// Exact when the picture has no more than 256 colors; otherwise accepted only if it looks the same as the original.
    /// </summary>
    /// <returns>Encoded picture or null when it does not fit or differs noticeably.</returns>
    private static byte[]? TryEncodePalettePng(Pixels image, CompressionState state)
    {
        if (!state.TryPalette)
        {
            return null;
        }

        var quantized = PaletteQuantizer.Quantize(image.Data, image.Width, image.Height);

        var colors = quantized.Palette
            .Select(c => Color.FromArgb((byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c))
            .ToList();

        var indexed = BitmapSource.Create(
            image.Width,
            image.Height,
            96,
            96,
            PixelFormats.Indexed8,
            new BitmapPalette(colors),
            quantized.Indices,
            image.Width);

        var png = Encode(() => new PngBitmapEncoder(), indexed, state.ColorContexts);

        // Check what was actually written (palette transparency included), not what was meant to be written
        var decoded = Pixels.From(BitmapDecoder.Create(new MemoryStream(png), BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0]);

        if (!PixelComparison.LooksLike(image.Data, decoded.Data, image.Width, image.Height, MaxPaletteColorError))
        {
            state.TryPalette = false;
            return null;
        }

        return png.Length <= state.MaxBytes ? png : null;
    }

    /// <summary>
    /// Finds the highest JPEG quality at which the picture fits <paramref name="maxBytes" /> (binary search,
    /// about five encodings).
    /// </summary>
    /// <returns>Encoded picture or null when it does not fit even at <paramref name="minQuality" />.</returns>
    private static byte[]? EncodeBestJpeg(BitmapSource frame, long maxBytes, int minQuality, ReadOnlyCollection<ColorContext>? colorContexts)
    {
        // One encoding is enough to see that this size needs downscaling
        var best = EncodeJpeg(frame, minQuality, colorContexts);

        if (best.Length > maxBytes)
        {
            return null;
        }

        int low = minQuality, high = MaxJpegQuality; // low always fits

        while (low < high)
        {
            var quality = (low + high + 1) / 2;
            var data = EncodeJpeg(frame, quality, colorContexts);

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

    private static byte[] EncodeJpeg(BitmapSource frame, int quality, ReadOnlyCollection<ColorContext>? colorContexts) =>
        Encode(() => new JpegBitmapEncoder { QualityLevel = quality }, frame, colorContexts);

    /// <summary>
    /// The largest frame: for .ico and multi-page .tiff the first frame may be a tiny icon.
    /// </summary>
    private static BitmapFrame PickMainFrame(ReadOnlyCollection<BitmapFrame> frames)
    {
        var best = frames[0];

        foreach (var frame in frames)
        {
            if ((long)frame.PixelWidth * frame.PixelHeight > (long)best.PixelWidth * best.PixelHeight)
            {
                best = frame;
            }
        }

        return best;
    }

    private static ReadOnlyCollection<ColorContext>? GetColorContexts(BitmapFrame frame)
    {
        // The new file is always RGB: a CMYK or gray profile would describe other pixels
        // (CMYK pictures are converted to sRGB with their profile instead)
        var format = frame.Format;

        if (format == PixelFormats.Cmyk32
            || format == PixelFormats.Gray2 || format == PixelFormats.Gray4 || format == PixelFormats.Gray8
            || format == PixelFormats.Gray16 || format == PixelFormats.Gray32Float || format == PixelFormats.BlackWhite)
        {
            return null;
        }

        try
        {
            return frame.ColorContexts is { Count: > 0 } contexts ? contexts : null;
        }
        catch
        {
            return null; // Broken profile: write the picture without it
        }
    }

    /// <summary>
    /// EXIF orientation through Windows metadata (fallback when the file bytes have none).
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
    /// Turns the picture so that it looks the way the EXIF orientation says it should
    /// (the new file has no EXIF, so the pixels themselves are turned).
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

    private static BitmapSource Scale(BitmapSource source, double scale) =>
        scale < 0.999 ? new TransformedBitmap(source, new ScaleTransform(scale, scale)) : source;

    /// <summary>
    /// Encodes the picture and keeps its ICC color profile, so colors of P3 / Adobe RGB photos don't fade.
    /// </summary>
    private static byte[] Encode(Func<BitmapEncoder> createEncoder, BitmapSource frame, ReadOnlyCollection<ColorContext>? colorContexts)
    {
        if (colorContexts != null)
        {
            try
            {
                return EncodeFrame(createEncoder(), BitmapFrame.Create(frame, null, null, colorContexts));
            }
            catch
            {
                // The encoder can't store this profile: write without it
            }
        }

        return EncodeFrame(createEncoder(), BitmapFrame.Create(frame));
    }

    private static byte[] EncodeFrame(BitmapEncoder encoder, BitmapFrame frame)
    {
        encoder.Frames.Add(frame);
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Creates a file in the SIQuester temporary media folder (deleted when SIQuester closes).
    /// The file can't be deleted earlier: the package keeps it open until it is saved, and undo needs it.
    /// </summary>
    private static string CreateOutputPath(string extension)
    {
        var dir = Path.Combine(Path.GetTempPath(), AppSettings.ProductName, AppSettings.MediaFolderName);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, Guid.NewGuid().ToString("N") + extension);
    }

    /// <summary>
    /// BGRA pixels of a picture at screen size.
    /// </summary>
    private sealed class Pixels
    {
        public int Width { get; }

        public int Height { get; }

        public byte[] Data { get; }

        private BitmapSource? _bitmap;

        private Pixels(int width, int height, byte[] data)
        {
            Width = width;
            Height = height;
            Data = data;
        }

        public static Pixels From(BitmapSource source)
        {
            var bgra = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var stride = bgra.PixelWidth * 4;
            var data = new byte[stride * bgra.PixelHeight];
            bgra.CopyPixels(data, stride, 0);
            return new Pixels(bgra.PixelWidth, bgra.PixelHeight, data);
        }

        /// <summary>
        /// The pixels as a bitmap (created once, reused by all encodings of this size).
        /// </summary>
        public BitmapSource ToBitmap()
        {
            if (_bitmap == null)
            {
                _bitmap = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, Data, Width * 4);
                _bitmap.Freeze();
            }

            return _bitmap;
        }

        /// <summary>
        /// The pixels with premultiplied alpha: resampling them does not bleed the color of transparent pixels
        /// into soft edges.
        /// </summary>
        public BitmapSource ToPremultipliedBitmap()
        {
            var premultiplied = new FormatConvertedBitmap(ToBitmap(), PixelFormats.Pbgra32, null, 0);
            premultiplied.Freeze();
            return premultiplied;
        }

        /// <summary>
        /// The lowest alpha of all pixels (255 = fully opaque picture).
        /// </summary>
        public byte GetMinAlpha()
        {
            byte min = 255;

            for (var i = 3; i < Data.Length && min > 0; i += 4)
            {
                if (Data[i] < min)
                {
                    min = Data[i];
                }
            }

            return min;
        }

        /// <summary>
        /// Composites the picture onto black and makes it fully opaque (no fringe, unlike dropping the alpha).
        /// </summary>
        public void Flatten()
        {
            for (var i = 0; i < Data.Length; i += 4)
            {
                var alpha = Data[i + 3];

                if (alpha == 255)
                {
                    continue;
                }

                Data[i] = (byte)(Data[i] * alpha / 255);
                Data[i + 1] = (byte)(Data[i + 1] * alpha / 255);
                Data[i + 2] = (byte)(Data[i + 2] * alpha / 255);
                Data[i + 3] = 255;
            }

            _bitmap = null;
        }
    }
}
