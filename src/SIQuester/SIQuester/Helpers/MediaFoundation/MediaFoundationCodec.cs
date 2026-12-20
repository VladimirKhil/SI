using SIQuester.ViewModel.Helpers;
using System.IO;
using System.Runtime.InteropServices;

namespace SIQuester.Helpers.MediaFoundation;

/// <summary>
/// Decodes and encodes sound with Windows Media Foundation (built into Windows 8 and later):
/// any sound Windows can play → samples → MP3.
/// Call from a background (MTA) thread.
/// </summary>
internal static class MediaFoundationCodec
{
    private const long TicksPerSecond = 10_000_000;

    /// <summary>
    /// Decodes the whole audio track of a file into float samples (stereo at most).
    /// </summary>
    public static AudioClip DecodeAudio(string path, CancellationToken cancellationToken = default)
    {
        using var mf = MF.Start();

        IMFSourceReader? reader = null;
        IMFMediaType? requested = null;
        IMFMediaType? current = null;

        try
        {
            MF.MFCreateSourceReaderFromURL(path, null, out reader);

            reader.SetStreamSelection(MF.SourceReaderAllStreams, false);

            try
            {
                reader.SetStreamSelection(MF.SourceReaderFirstAudioStream, true);
            }
            catch (COMException exc) when (exc.HResult == MF.E_InvalidStreamNumber)
            {
                throw new InvalidOperationException(NoAudioTrackMessage, exc);
            }

            MF.MFCreateMediaType(out requested);
            requested.Set(MF.MT_MAJOR_TYPE, MF.MediaType_Audio);
            requested.Set(MF.MT_SUBTYPE, MF.AudioFormat_Float);
            Check(reader.SetCurrentMediaType(MF.SourceReaderFirstAudioStream, IntPtr.Zero, requested));

            reader.GetCurrentMediaType(MF.SourceReaderFirstAudioStream, out current);
            var channels = current.GetInt(MF.MT_AUDIO_NUM_CHANNELS, 2);
            var sampleRate = current.GetInt(MF.MT_AUDIO_SAMPLES_PER_SECOND, 44100);

            var duration = MF.GetDuration(reader);
            var capacity = duration > 0 ? (int)Math.Min(int.MaxValue / 2, duration * sampleRate / TicksPerSecond * channels + sampleRate) : sampleRate * channels * 60;
            var samples = new float[Math.Max(1024, capacity)];
            var count = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                reader.ReadSample(MF.SourceReaderFirstAudioStream, 0, out _, out var flags, out _, out var sample);

                if ((flags & MF.ReaderFlagError) != 0)
                {
                    MF.Release(sample);
                    throw new InvalidOperationException("Media Foundation: read error");
                }

                if (sample != null)
                {
                    try
                    {
                        sample.ConvertToContiguousBuffer(out var buffer);

                        try
                        {
                            buffer.Lock(out var data, out _, out var length);

                            try
                            {
                                var n = length / sizeof(float);

                                if (count + n > samples.Length)
                                {
                                    Array.Resize(ref samples, Math.Max(samples.Length * 2, count + n));
                                }

                                Marshal.Copy(data, samples, count, n);
                                count += n;
                            }
                            finally
                            {
                                buffer.Unlock();
                            }
                        }
                        finally
                        {
                            MF.Release(buffer);
                        }
                    }
                    finally
                    {
                        MF.Release(sample);
                    }
                }

                if ((flags & MF.ReaderFlagEndOfStream) != 0)
                {
                    break;
                }
            }

            count -= count % channels;
            Array.Resize(ref samples, count);

            return AudioProcessing.DownmixToStereo(new AudioClip(samples, sampleRate, channels));
        }
        finally
        {
            MF.Release(current);
            MF.Release(requested);
            MF.Release(reader);
        }
    }

    /// <summary>
    /// Encodes the sound into an MP3 file. Mono is written as stereo (the encoder is most reliable with it).
    /// </summary>
    public static void EncodeMp3(AudioClip clip, string outputPath, int bitrateKbps = 192)
    {
        clip = AudioProcessing.ResampleForMp3(clip);

        if (clip.Channels == 1)
        {
            var stereo = new float[clip.Samples.Length * 2];

            for (var i = 0; i < clip.Samples.Length; i++)
            {
                stereo[i * 2] = stereo[i * 2 + 1] = clip.Samples[i];
            }

            clip = new AudioClip(stereo, clip.SampleRate, 2);
        }

        using var mf = MF.Start();

        // The encoder doesn't take every bitrate: try the asked one, then the usual ones below it
        var bitrates = new[] { bitrateKbps, 192, 160, 128 }.Where(b => b <= bitrateKbps).Distinct().ToArray();
        Exception? lastError = null;

        foreach (var bitrate in bitrates)
        {
            try
            {
                if (File.Exists(outputPath))
                {
                    File.Delete(outputPath);
                }

                EncodeMp3Core(clip, outputPath, bitrate);
                return;
            }
            catch (COMException exc)
            {
                lastError = exc;
            }
        }

        throw new InvalidOperationException("Media Foundation: MP3 encoder is not available", lastError);
    }

    private static void EncodeMp3Core(AudioClip clip, string outputPath, int bitrateKbps)
    {
        IMFAttributes? attributes = null;
        IMFSinkWriter? writer = null;
        IMFMediaType? outputType = null;
        IMFMediaType? inputType = null;

        try
        {
            MF.MFCreateAttributes(out attributes, 1);
            attributes.Set(MF.TRANSCODE_CONTAINERTYPE, MF.ContainerType_MP3);
            MF.MFCreateSinkWriterFromURL(outputPath, IntPtr.Zero, attributes, out writer);

            MF.MFCreateMediaType(out outputType);
            outputType.Set(MF.MT_MAJOR_TYPE, MF.MediaType_Audio);
            outputType.Set(MF.MT_SUBTYPE, MF.AudioFormat_MP3);
            outputType.Set(MF.MT_AUDIO_SAMPLES_PER_SECOND, clip.SampleRate);
            outputType.Set(MF.MT_AUDIO_NUM_CHANNELS, clip.Channels);
            outputType.Set(MF.MT_AUDIO_AVG_BYTES_PER_SECOND, bitrateKbps * 1000 / 8);
            writer.AddStream(outputType, out var streamIndex);

            inputType = CreatePcmType(clip.SampleRate, clip.Channels);
            writer.SetInputMediaType(streamIndex, inputType, null);

            writer.BeginWriting();
            WritePcm(writer, streamIndex, clip);
            writer.Finalize_();
        }
        finally
        {
            MF.Release(inputType);
            MF.Release(outputType);
            MF.Release(writer);
            MF.Release(attributes);
        }
    }

    private static IMFMediaType CreatePcmType(int sampleRate, int channels)
    {
        MF.MFCreateMediaType(out var type);
        type.Set(MF.MT_MAJOR_TYPE, MF.MediaType_Audio);
        type.Set(MF.MT_SUBTYPE, MF.AudioFormat_PCM);
        type.Set(MF.MT_AUDIO_SAMPLES_PER_SECOND, sampleRate);
        type.Set(MF.MT_AUDIO_NUM_CHANNELS, channels);
        type.Set(MF.MT_AUDIO_BITS_PER_SAMPLE, 16);
        type.Set(MF.MT_AUDIO_BLOCK_ALIGNMENT, channels * 2);
        type.Set(MF.MT_AUDIO_AVG_BYTES_PER_SECOND, sampleRate * channels * 2);
        type.Set(MF.MT_ALL_SAMPLES_INDEPENDENT, 1);
        return type;
    }

    private static void WritePcm(IMFSinkWriter writer, int streamIndex, AudioClip clip)
    {
        var framesPerChunk = clip.SampleRate / 10; // 100 ms
        var frames = clip.FrameCount;

        for (var start = 0; start < frames; start += framesPerChunk)
        {
            var n = Math.Min(framesPerChunk, frames - start);
            var bytes = AudioProcessing.ToPcm16(clip.Samples, start * clip.Channels, n * clip.Channels);

            MF.MFCreateMemoryBuffer(bytes.Length, out var buffer);
            IMFSample? sample = null;

            try
            {
                buffer.Lock(out var data, out _, out _);

                try
                {
                    Marshal.Copy(bytes, 0, data, bytes.Length);
                }
                finally
                {
                    buffer.Unlock();
                }

                buffer.SetCurrentLength(bytes.Length);

                MF.MFCreateSample(out sample);
                sample.AddBuffer(buffer);
                sample.SetSampleTime(start * TicksPerSecond / clip.SampleRate);
                sample.SetSampleDuration(n * TicksPerSecond / clip.SampleRate);
                writer.WriteSample(streamIndex, sample);
            }
            finally
            {
                MF.Release(sample);
                MF.Release(buffer);
            }
        }
    }

    private static void Check(int hr)
    {
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }
    }

    private static string NoAudioTrackMessage => Properties.Resources.MediaNoAudioTrack;
}
