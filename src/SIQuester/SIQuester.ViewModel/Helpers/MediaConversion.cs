using SIPackages;
using SIPackages.Models;

namespace SIQuester.ViewModel.Helpers;

/// <summary>
/// Sound and video formats SIGame doesn't play but that are converted to MP3 / MP4 when added to a pack.
/// </summary>
public static class MediaConversion
{
    public static readonly IReadOnlyDictionary<string, string[]> ConvertibleExtensions = new Dictionary<string, string[]>
    {
        [CollectionNames.AudioStorageName] = new[] { ".wav", ".m4a", ".aac", ".wma", ".flac", ".ogg", ".oga", ".weba", ".amr" },
        [CollectionNames.VideoStorageName] = new[] { ".mov", ".m4v", ".avi", ".wmv", ".mkv", ".webm", ".mpg", ".mpeg", ".3gp", ".ts" },
    };

    /// <summary>
    /// Finds the media collection for a file extension: first among the formats SIGame plays, then among convertible ones.
    /// </summary>
    public static string? TryGetCollectionName(string extension)
    {
        extension = extension.ToLowerInvariant();

        foreach (var item in Quality.FileExtensions)
        {
            if (item.Value.Contains(extension))
            {
                return item.Key;
            }
        }

        foreach (var item in ConvertibleExtensions)
        {
            if (item.Value.Contains(extension))
            {
                return item.Key;
            }
        }

        return null;
    }
}
