using SIPackages;
using SIPackages.Models;
using SIQuester.Model;
using SIQuester.ViewModel.Helpers;
using System.IO;

namespace SIQuester.Helpers.MediaFoundation;

/// <summary>
/// Sound and video processing for the package: conversion to MP3 / MP4 and loudness normalization.
/// Methods are blocking: call them from a background thread.
/// </summary>
internal static class MediaProcessing
{
    /// <summary>
    /// A sound within ±1 dB of the target loudness is left as is (no needless re-encoding).
    /// </summary>
    private const double NormalizationToleranceDb = 1.0;

    /// <summary>
    /// Converts a sound into MP3 (bringing it to the common loudness if <paramref name="normalize" />).
    /// </summary>
    public static string ConvertAudio(string path, bool normalize, CancellationToken cancellationToken)
    {
        var clip = MediaFoundationCodec.DecodeAudio(path, cancellationToken);

        if (normalize)
        {
            clip = AudioProcessing.Process(clip, new AudioEditOptions { Normalize = true }).Clip;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return SaveMp3(clip, path);
    }

    /// <summary>
    /// Converts a video into MP4 that fits the SIGame size limit.
    /// </summary>
    public static string ConvertVideo(string path, CancellationToken cancellationToken)
    {
        var output = CreateOutputPath(path, ".mp4");
        var maxBytes = Quality.FileSizeMb[CollectionNames.VideoStorageName] * 1024L * 1024L;

        try
        {
            MediaFoundationCodec.TranscodeToMp4(path, output, maxBytes, cancellationToken);
        }
        catch
        {
            TryDelete(output);
            throw;
        }

        return output;
    }

    /// <summary>
    /// Brings a sound to the common loudness. Returns null when it is already fine or is silent.
    /// </summary>
    public static string? Normalize(string path, CancellationToken cancellationToken)
    {
        var clip = MediaFoundationCodec.DecodeAudio(path, cancellationToken);
        var gain = AudioProcessing.GetNormalizationGain(clip);

        if (!gain.HasValue)
        {
            return null;
        }

        var clipping = AudioProcessing.GetPeak(clip) > 1.0f;

        if (Math.Abs(gain.Value) < NormalizationToleranceDb && !clipping)
        {
            return null;
        }

        var result = AudioProcessing.Process(clip, new AudioEditOptions { Normalize = true }).Clip;
        cancellationToken.ThrowIfCancellationRequested();
        return SaveMp3(result, path);
    }

    /// <summary>
    /// Saves the sound into a temporary MP3 named after <paramref name="sourcePath" />.
    /// The bitrate is lowered for long sounds so that the file fits the SIGame limit (5 MB).
    /// </summary>
    public static string SaveMp3(AudioClip clip, string sourcePath)
    {
        var maxBytes = Quality.FileSizeMb[CollectionNames.AudioStorageName] * 1024L * 1024L;
        var seconds = clip.Duration.TotalSeconds;
        var bitrate = seconds * 192_000 / 8 < maxBytes * 0.95 ? 192 : 128;

        var output = CreateOutputPath(sourcePath, ".mp3");

        try
        {
            MediaFoundationCodec.EncodeMp3(clip, output, bitrate);
        }
        catch
        {
            TryDelete(output);
            throw;
        }

        return output;
    }

    public static string CreateOutputPath(string source, string extension)
    {
        var dir = Path.Combine(Path.GetTempPath(), AppSettings.ProductName, AppSettings.MediaFolderName, Guid.NewGuid().ToString());
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, Path.GetFileNameWithoutExtension(source) + extension);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // a temp file; it is removed with the temp folder on exit anyway
        }
    }
}
