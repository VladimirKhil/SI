using System.Buffers.Binary;
using System.Text;

namespace SIQuester.ViewModel.Helpers;

/// <summary>
/// Defines an image container recognized by its content (magic bytes), not by the file extension.
/// </summary>
public enum ImageContainer
{
    Unknown,
    Jpeg,
    Png,
    Gif,
    WebP,
    Bmp,
    Tiff,
    Ico,

    /// <summary>
    /// HEIF family (AVIF, HEIC).
    /// </summary>
    IsoBmff,

    JpegXl,
}

/// <summary>
/// Describes an image file by its bytes: real container, animation and EXIF orientation.
/// </summary>
/// <remarks>
/// Packages often contain files with a wrong extension (a GIF saved as .jpg and so on),
/// so the extension can't be trusted when deciding whether a picture may be re-encoded.
/// The file is read through the stream piece by piece (chunk headers are skipped with Seek),
/// so a large file is never loaded into memory as a whole.
/// </remarks>
/// <param name="Container">Real image container.</param>
/// <param name="IsAnimated">
/// The picture has (or may have) several frames: re-encoding its first frame would destroy the animation.
/// Also true when a container that can be animated is broken and can't be fully checked.
/// </param>
/// <param name="ExifOrientation">EXIF orientation (1 = as stored; 2…8 = mirrored and/or rotated).</param>
public sealed record ImageFileInfo(ImageContainer Container, bool IsAnimated, int ExifOrientation)
{
    private const int TagOrientation = 0x0112;

    private const int TiffTypeShort = 3;

    /// <summary>
    /// Maximum metadata block (EXIF) that is read into memory.
    /// </summary>
    private const int MaxMetadataLength = 1 << 20;

    private static readonly string[] SequenceBrands = ["avis", "msf1", "hevs", "hevc", "hevx"];

    /// <summary>
    /// Reads image file info from its content.
    /// </summary>
    public static ImageFileInfo Read(ReadOnlySpan<byte> data) => Read(new MemoryStream(data.ToArray(), false));

    /// <summary>
    /// Reads image file info from a seekable stream (its position is changed).
    /// </summary>
    public static ImageFileInfo Read(Stream stream)
    {
        var header = new byte[32];
        var headerLength = ReadAt(stream, 0, header);
        var container = DetectContainer(header.AsSpan(0, headerLength));

        try
        {
            return container switch
            {
                ImageContainer.Jpeg => new(container, false, ReadJpegOrientation(stream)),
                ImageContainer.Png => ReadPng(stream),
                ImageContainer.Gif => new(container, IsGifAnimated(stream), 1),
                ImageContainer.WebP => ReadWebP(stream),

                // AVIF / HEIC: image sequences have their own brands. A single-track animation without such a brand
                // is caught by the frame count of the decoder
                ImageContainer.IsoBmff => new(container, HasSequenceBrand(stream), 1),

                // The animation flag is deep inside a bit-packed header: don't risk it
                ImageContainer.JpegXl => new(container, true, 1),

                ImageContainer.Tiff => new(container, false, ReadTiffOrientation(stream, 0, stream.Length)),
                _ => new(container, false, 1),
            };
        }
        catch (Exception exc) when (exc is EndOfStreamException or ArgumentException or IndexOutOfRangeException or IOException)
        {
            // Broken file: if the format can be animated, it is safer to leave it as is
            return new(container, CanBeAnimated(container), 1);
        }
    }

    private static bool CanBeAnimated(ImageContainer container) =>
        container is ImageContainer.Gif or ImageContainer.Png or ImageContainer.WebP or ImageContainer.IsoBmff or ImageContainer.JpegXl;

    private static ImageContainer DetectContainer(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((byte[])[0xFF, 0xD8, 0xFF]))
        {
            return ImageContainer.Jpeg;
        }

        if (data.StartsWith((byte[])[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return ImageContainer.Png;
        }

        if (Ascii(data, 0, "GIF8"))
        {
            return ImageContainer.Gif;
        }

        if (Ascii(data, 0, "RIFF") && Ascii(data, 8, "WEBP"))
        {
            return ImageContainer.WebP;
        }

        if (Ascii(data, 4, "ftyp"))
        {
            return ImageContainer.IsoBmff;
        }

        if (data.StartsWith((byte[])[0xFF, 0x0A]) || data.StartsWith((byte[])[0, 0, 0, 0x0C, (byte)'J', (byte)'X', (byte)'L', (byte)' ']))
        {
            return ImageContainer.JpegXl;
        }

        if (data.StartsWith((byte[])[(byte)'I', (byte)'I', 0x2A, 0]) || data.StartsWith((byte[])[(byte)'M', (byte)'M', 0, 0x2A]))
        {
            return ImageContainer.Tiff;
        }

        if (Ascii(data, 0, "BM"))
        {
            return ImageContainer.Bmp;
        }

        if (data.StartsWith((byte[])[0, 0, 1, 0]))
        {
            return ImageContainer.Ico;
        }

        return ImageContainer.Unknown;
    }

    private static ImageFileInfo ReadPng(Stream stream)
    {
        var isAnimated = false;
        var orientation = 1;
        var sawImageData = false;
        var chunk = new byte[8];
        long offset = 8;

        while (true)
        {
            if (ReadAt(stream, offset, chunk) < 8)
            {
                break; // truncated
            }

            var length = BinaryPrimitives.ReadUInt32BigEndian(chunk);
            var type = Encoding.ASCII.GetString(chunk, 4, 4);
            var body = offset + 8;

            if (body + length > stream.Length)
            {
                break; // truncated or broken chunk
            }

            switch (type)
            {
                case "acTL" when length >= 4:
                    // APNG: num_frames
                    isAnimated = BinaryPrimitives.ReadUInt32BigEndian(ReadBlock(stream, body, 4)) > 1;
                    break;

                case "eXIf":
                    orientation = ReadTiffOrientation(stream, body, length);
                    break;

                case "IDAT":
                    sawImageData = true;
                    break;

                case "IEND":
                    return new(ImageContainer.Png, isAnimated, orientation);
            }

            offset = body + length + 4; // + CRC
        }

        // The chunk chain is broken. acTL must precede the image data: if the data was not reached, animation is unknown
        if (!sawImageData)
        {
            isAnimated = true;
        }

        // eXIf may follow the broken chunk: look for it directly
        if (orientation == 1)
        {
            var exif = FindAscii(stream, offset, "eXIf");

            if (exif > 0)
            {
                orientation = ReadTiffOrientation(stream, exif + 4, stream.Length - exif - 4);
            }
        }

        return new(ImageContainer.Png, isAnimated, orientation);
    }

    private static ImageFileInfo ReadWebP(Stream stream)
    {
        var isAnimated = false;
        var hasExtendedHeader = false;
        var orientation = 1;
        var chunk = new byte[8];
        long offset = 12;

        while (ReadAt(stream, offset, chunk) == 8)
        {
            var type = Encoding.ASCII.GetString(chunk, 0, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(4));
            var body = offset + 8;

            if (body + length > stream.Length)
            {
                // Broken chain. The extended header (VP8X) tells about animation for sure;
                // a simple image (VP8 / VP8L) is a single chunk; anything else is unknown
                return new(ImageContainer.WebP, isAnimated || !hasExtendedHeader && offset > 12, orientation);
            }

            switch (type)
            {
                case "VP8X" when length >= 1:
                    hasExtendedHeader = true;
                    isAnimated |= (ReadBlock(stream, body, 1)[0] & 0x02) != 0; // animation flag
                    break;

                case "ANIM":
                case "ANMF":
                    isAnimated = true;
                    break;

                case "EXIF":
                    var exifOffset = body;
                    var exifLength = (long)length;

                    if (Ascii(ReadBlock(stream, body, (int)Math.Min(6, length)), 0, "Exif"))
                    {
                        exifOffset += 6;
                        exifLength -= 6;
                    }

                    orientation = ReadTiffOrientation(stream, exifOffset, exifLength);
                    break;
            }

            offset = body + length + (length & 1); // chunks are padded to an even size
        }

        return new(ImageContainer.WebP, isAnimated, orientation);
    }

    private static bool HasSequenceBrand(Stream stream)
    {
        var size = BinaryPrimitives.ReadUInt32BigEndian(ReadBlock(stream, 0, 4));
        var box = ReadBlock(stream, 0, (int)Math.Clamp(size, 16, 1024));

        // major brand at 8, minor version at 12, compatible brands from 16
        for (var offset = 8; offset + 4 <= box.Length; offset += offset == 8 ? 8 : 4)
        {
            var brand = Encoding.ASCII.GetString(box, offset, 4);

            if (SequenceBrands.Contains(brand))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Walks GIF blocks (without reading image data) and stops at the second frame.
    /// </summary>
    private static bool IsGifAnimated(Stream stream)
    {
        var flags = ReadBlock(stream, 10, 1)[0];
        long offset = 13; // header + logical screen descriptor

        if ((flags & 0x80) != 0)
        {
            offset += 3 * (1 << ((flags & 0x07) + 1)); // global color table
        }

        var frames = 0;

        while (true)
        {
            var block = ReadBlock(stream, offset, 1)[0];

            switch (block)
            {
                case 0x21: // extension
                    offset = SkipSubBlocks(stream, offset + 2);
                    break;

                case 0x2C: // image descriptor
                    if (++frames > 1)
                    {
                        return true;
                    }

                    var imageFlags = ReadBlock(stream, offset + 9, 1)[0];
                    offset += 10;

                    if ((imageFlags & 0x80) != 0)
                    {
                        offset += 3 * (1 << ((imageFlags & 0x07) + 1)); // local color table
                    }

                    offset = SkipSubBlocks(stream, offset + 1); // LZW minimum code size, then data
                    break;

                case 0x3B: // trailer
                    return false;

                default:
                    throw new EndOfStreamException("Broken GIF block");
            }
        }
    }

    private static long SkipSubBlocks(Stream stream, long offset)
    {
        while (true)
        {
            var size = ReadBlock(stream, offset, 1)[0];
            offset += 1 + size;

            if (size == 0)
            {
                return offset;
            }
        }
    }

    private static int ReadJpegOrientation(Stream stream)
    {
        var marker = new byte[4];
        long offset = 2;

        while (ReadAt(stream, offset, marker) == 4)
        {
            if (marker[0] != 0xFF)
            {
                break;
            }

            if (marker[1] == 0xFF)
            {
                offset++; // fill byte
                continue;
            }

            if (marker[1] == 0xD9 || marker[1] == 0xDA)
            {
                break; // end of image / start of scan: no more metadata
            }

            var length = (marker[2] << 8) | marker[3];

            if (length < 2)
            {
                break;
            }

            if (marker[1] == 0xE1 && length > 8 && Ascii(ReadBlock(stream, offset + 4, 6), 0, "Exif"))
            {
                return ReadTiffOrientation(stream, offset + 10, length - 8);
            }

            offset += 2 + length;
        }

        return 1;
    }

    /// <summary>
    /// Reads the orientation tag (SHORT, count 1) from the first IFD of TIFF-structured EXIF data.
    /// </summary>
    private static int ReadTiffOrientation(Stream stream, long start, long length)
    {
        if (length < 8)
        {
            return 1;
        }

        var tiff = ReadBlock(stream, start, (int)Math.Min(length, MaxMetadataLength), allowShort: true);

        if (tiff.Length < 8)
        {
            return 1;
        }

        bool bigEndian;

        if (tiff[0] == 'I' && tiff[1] == 'I')
        {
            bigEndian = false;
        }
        else if (tiff[0] == 'M' && tiff[1] == 'M')
        {
            bigEndian = true;
        }
        else
        {
            return 1;
        }

        var ifd = ReadUInt32(tiff, 4, bigEndian);

        if (ifd + 2 > tiff.Length)
        {
            // A real TIFF may keep its first IFD far from the start: read it from the stream
            if (start + ifd + 2 > stream.Length || ifd > int.MaxValue)
            {
                return 1;
            }

            var count = ReadUInt16(ReadBlock(stream, start + ifd, 2), 0, bigEndian);
            tiff = ReadBlock(stream, start + ifd, 2 + count * 12, allowShort: true);
            return FindOrientation(tiff, 0, bigEndian);
        }

        return FindOrientation(tiff, (int)ifd, bigEndian);
    }

    private static int FindOrientation(byte[] tiff, int ifd, bool bigEndian)
    {
        if (ifd + 2 > tiff.Length)
        {
            return 1;
        }

        var count = ReadUInt16(tiff, ifd, bigEndian);

        for (var i = 0; i < count; i++)
        {
            var entry = ifd + 2 + i * 12;

            if (entry + 12 > tiff.Length)
            {
                break;
            }

            if (ReadUInt16(tiff, entry, bigEndian) != TagOrientation)
            {
                continue;
            }

            if (ReadUInt16(tiff, entry + 2, bigEndian) != TiffTypeShort || ReadUInt32(tiff, entry + 4, bigEndian) != 1)
            {
                return 1; // malformed tag
            }

            var value = ReadUInt16(tiff, entry + 8, bigEndian);
            return value is >= 1 and <= 8 ? value : 1;
        }

        return 1;
    }

    /// <summary>
    /// Finds ASCII text in the stream starting from the offset (reads it in small pieces).
    /// </summary>
    /// <returns>Text offset or -1.</returns>
    private static long FindAscii(Stream stream, long offset, string text)
    {
        var pattern = Encoding.ASCII.GetBytes(text);
        var buffer = new byte[64 * 1024];

        while (offset < stream.Length)
        {
            var read = ReadAt(stream, offset, buffer);

            if (read < pattern.Length)
            {
                break;
            }

            var index = buffer.AsSpan(0, read).IndexOf(pattern);

            if (index >= 0)
            {
                return offset + index;
            }

            offset += read - pattern.Length + 1;
        }

        return -1;
    }

    private static int ReadAt(Stream stream, long offset, byte[] buffer)
    {
        if (offset < 0 || offset >= stream.Length)
        {
            return 0;
        }

        stream.Position = offset;
        var total = 0;

        while (total < buffer.Length)
        {
            var read = stream.Read(buffer, total, buffer.Length - total);

            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static byte[] ReadBlock(Stream stream, long offset, int length, bool allowShort = false)
    {
        var buffer = new byte[Math.Max(0, length)];
        var read = ReadAt(stream, offset, buffer);

        if (read < length)
        {
            if (!allowShort)
            {
                throw new EndOfStreamException();
            }

            Array.Resize(ref buffer, read);
        }

        return buffer;
    }

    private static bool Ascii(ReadOnlySpan<byte> data, int offset, string text)
    {
        if (offset + text.Length > data.Length)
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (data[offset + i] != text[i])
            {
                return false;
            }
        }

        return true;
    }

    private static uint ReadUInt32(byte[] data, int offset, bool bigEndian) => bigEndian
        ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset))
        : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));

    private static ushort ReadUInt16(byte[] data, int offset, bool bigEndian) => bigEndian
        ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset))
        : BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
}
