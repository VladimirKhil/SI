using System.Text;

namespace SIQuester.ViewModel.Helpers;

/// <summary>
/// Finds out the real format of a media file from its first bytes, so that a file saved from the pack
/// gets the extension that matches its contents (e.g. ".mp3" or ".mp4") even when its name in the pack
/// has no extension or a wrong one.
/// </summary>
public static class MediaFileFormat
{
    /// <summary>
    /// How many first bytes of the file <see cref="DetectExtension" /> needs.
    /// </summary>
    public const int HeaderLength = 64;

    /// <summary>
    /// Extensions that mean the same format: a name that already has one of them is kept.
    /// </summary>
    private static readonly string[][] SameFormat =
    {
        new[] { ".jpg", ".jpeg", ".jpe", ".jfif" },
        new[] { ".mp4", ".m4v" },
        new[] { ".m4a", ".m4b", ".mp4" },
        new[] { ".ogg", ".oga" },
        new[] { ".tif", ".tiff" },
        new[] { ".mkv", ".webm" },
        new[] { ".mpg", ".mpeg" },
        new[] { ".html", ".htm" },
    };

    /// <summary>
    /// Extensions that look like a media file extension (and can be replaced with the right one).
    /// </summary>
    private static readonly HashSet<string> KnownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".gif", ".webp", ".avif", ".bmp", ".tif", ".tiff", ".ico", ".heic", ".svg",
        ".mp3", ".opus", ".ogg", ".oga", ".wav", ".flac", ".aac", ".m4a", ".m4b", ".wma", ".mid", ".midi", ".amr",
        ".mp4", ".m4v", ".webm", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".mpg", ".mpeg", ".3gp",
        ".html", ".htm", ".bin", ".dat", ".tmp",
    };

    /// <summary>
    /// Reads up to <see cref="HeaderLength" /> first bytes of the stream.
    /// </summary>
    public static byte[] ReadHeader(Stream stream)
    {
        var buffer = new byte[HeaderLength];
        var read = 0;

        while (read < buffer.Length)
        {
            var count = stream.Read(buffer, read, buffer.Length - read);

            if (count == 0)
            {
                break;
            }

            read += count;
        }

        return read == buffer.Length ? buffer : buffer[..read];
    }

    /// <summary>
    /// Returns the extension (with a dot, lower case) of the format found in the file header, or null when it is unknown.
    /// </summary>
    public static string? DetectExtension(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4)
        {
            return null;
        }

        // Pictures
        if (StartsWith(header, 0, 0x89, 0x50, 0x4E, 0x47))
        {
            return ".png";
        }

        if (StartsWith(header, 0, 0xFF, 0xD8, 0xFF))
        {
            return ".jpg";
        }

        if (StartsWith(header, 0, "GIF8"))
        {
            return ".gif";
        }

        if (StartsWith(header, 0, "RIFF") && header.Length >= 12)
        {
            if (StartsWith(header, 8, "WEBP"))
            {
                return ".webp";
            }

            if (StartsWith(header, 8, "WAVE"))
            {
                return ".wav";
            }

            if (StartsWith(header, 8, "AVI "))
            {
                return ".avi";
            }

            return null;
        }

        // ISO media (MP4, M4A, MOV, AVIF, HEIC, 3GP): "....ftyp<brand>"
        if (header.Length >= 12 && StartsWith(header, 4, "ftyp"))
        {
            var brand = Encoding.ASCII.GetString(header.Slice(8, 4)).ToLowerInvariant();

            return brand switch
            {
                "m4a " or "m4b " or "m4p " or "f4a " => ".m4a",
                "avif" or "avis" => ".avif",
                "heic" or "heix" or "mif1" or "msf1" or "hevc" => ".heic",
                "qt  " => ".mov",
                _ when brand.StartsWith("3g") => ".3gp",
                _ => ".mp4",
            };
        }

        // Audio
        if (StartsWith(header, 0, "ID3"))
        {
            return ".mp3";
        }

        if (StartsWith(header, 0, "OggS"))
        {
            return header.IndexOf("OpusHead"u8) >= 0 ? ".opus" : ".ogg";
        }

        if (StartsWith(header, 0, "fLaC"))
        {
            return ".flac";
        }

        if (StartsWith(header, 0, "MThd"))
        {
            return ".mid";
        }

        if (StartsWith(header, 0, "#!AMR"))
        {
            return ".amr";
        }

        if (header[0] == 0xFF)
        {
            // ADTS AAC: 12 sync bits, layer 00
            if ((header[1] & 0xF6) == 0xF0)
            {
                return ".aac";
            }

            // MPEG audio frame: 11 sync bits; layer III = MP3 (layers I and II are also played as .mp3)
            if ((header[1] & 0xE0) == 0xE0 && (header[1] & 0x06) != 0)
            {
                return ".mp3";
            }
        }

        // Windows Media (ASF)
        if (StartsWith(header, 0, 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11))
        {
            return ".wmv";
        }

        // Video
        if (StartsWith(header, 0, 0x1A, 0x45, 0xDF, 0xA3))
        {
            return header.IndexOf("webm"u8) >= 0 ? ".webm" : ".mkv";
        }

        if (StartsWith(header, 0, "FLV"))
        {
            return ".flv";
        }

        if (StartsWith(header, 0, 0x00, 0x00, 0x01, 0xBA) || StartsWith(header, 0, 0x00, 0x00, 0x01, 0xB3))
        {
            return ".mpg";
        }

        // Rarer pictures go last: their signatures are short
        if (StartsWith(header, 0, "BM") && header.Length >= 14)
        {
            return ".bmp";
        }

        if (StartsWith(header, 0, 0x49, 0x49, 0x2A, 0x00) || StartsWith(header, 0, 0x4D, 0x4D, 0x00, 0x2A))
        {
            return ".tif";
        }

        if (StartsWith(header, 0, 0x00, 0x00, 0x01, 0x00))
        {
            return ".ico";
        }

        return null;
    }

    /// <summary>
    /// Makes a file name to offer in the "Save as" dialog: removes characters Windows does not allow in names
    /// and makes the extension match the real format of the file.
    /// </summary>
    /// <param name="name">File name in the pack (may contain a path, have no extension or a wrong one).</param>
    /// <param name="header">First bytes of the file (see <see cref="ReadHeader" />).</param>
    /// <param name="extension">Extension of the result (with a dot), or an empty string when it is unknown.</param>
    public static string MakeSaveFileName(string? name, ReadOnlySpan<byte> header, out string extension)
    {
        var fileName = CleanFileName(name);
        var currentExtension = GetExtension(fileName);
        var detected = DetectExtension(header);

        if (detected == null || IsSameFormat(currentExtension, detected))
        {
            extension = currentExtension;
            return fileName;
        }

        extension = detected;

        var baseName = currentExtension.Length > 0 && KnownExtensions.Contains(currentExtension)
            ? fileName[..^currentExtension.Length]
            : fileName;

        if (baseName.Length == 0)
        {
            baseName = "media";
        }

        return baseName + detected;
    }

    /// <summary>
    /// Builds the "Save as" dialog filter for the extension (null when the format is unknown).
    /// </summary>
    public static Dictionary<string, string>? MakeSaveFilter(string extension) =>
        extension.Length == 0
            ? null
            : new Dictionary<string, string> { [$"{extension.TrimStart('.').ToUpperInvariant()} (*{extension})"] = extension.TrimStart('.') };

    /// <summary>
    /// Adds the extension when the user removed it in the dialog: a file without it does not open anywhere.
    /// </summary>
    public static string EnsureExtension(string path, string extension) =>
        extension.Length > 0 && Path.GetExtension(path).Length == 0 ? path + extension : path;

    private static string CleanFileName(string? name)
    {
        // The name may be a path inside the pack or a link: only the last part is the name
        var fileName = (name ?? "").Trim().TrimStart('@');
        var slash = fileName.LastIndexOfAny(new[] { '/', '\\' });

        if (slash >= 0)
        {
            fileName = fileName[(slash + 1)..];
        }

        // Characters like ? * : " < > | turn the Windows "Save as" dialog name into a search pattern
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars()) { '?', '*', ':', '"', '<', '>', '|', '/', '\\' };
        var builder = new StringBuilder(fileName.Length);

        foreach (var c in fileName)
        {
            builder.Append(invalid.Contains(c) || char.IsControl(c) ? '_' : c);
        }

        // Windows does not allow names that end with a dot or a space
        return builder.ToString().TrimEnd('.', ' ');
    }

    /// <summary>
    /// Extension of the name, only if it looks like a real one (short, letters and digits).
    /// </summary>
    private static string GetExtension(string fileName)
    {
        var dot = fileName.LastIndexOf('.');

        if (dot <= 0 || dot == fileName.Length - 1)
        {
            return "";
        }

        var extension = fileName[dot..];

        return extension.Length <= 6 && extension.Skip(1).All(char.IsAsciiLetterOrDigit) ? extension.ToLowerInvariant() : "";
    }

    private static bool IsSameFormat(string currentExtension, string detected) =>
        currentExtension == detected || SameFormat.Any(group => group.Contains(currentExtension) && group.Contains(detected));

    private static bool StartsWith(ReadOnlySpan<byte> data, int offset, string ascii) =>
        data.Length >= offset + ascii.Length && data.Slice(offset, ascii.Length).SequenceEqual(Encoding.ASCII.GetBytes(ascii));

    private static bool StartsWith(ReadOnlySpan<byte> data, int offset, params byte[] bytes) =>
        data.Length >= offset + bytes.Length && data.Slice(offset, bytes.Length).SequenceEqual(bytes);
}
