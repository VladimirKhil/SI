using SIQuester.ViewModel.Helpers;
using System.IO;
using System.Runtime.InteropServices;

namespace SIQuester.Helpers.MediaFoundation;

/// <summary>
/// Decodes and encodes media with Windows Media Foundation (built into Windows 8 and later):
/// any sound Windows can play → samples → MP3; any video Windows can play → MP4 (H.264 + AAC).
/// Call from a background (MTA) thread.
/// </summary>
internal static class MediaFoundationCodec
{
    private const long TicksPerSecond = 10_000_000;

    /// <summary>
    /// Video is made to fit this frame (SIGame shows it in a window anyway).
    /// </summary>
    private const int MaxVideoWidth = 1920;
    private const int MaxVideoHeight = 1080;

    /// <summary>
    /// AAC encoder accepts 12000, 16000, 20000 or 24000 bytes per second; 16000 = 128 kbit/s.
    /// </summary>
    private const int AacBytesPerSecond = 16000;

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

    /// <summary>
    /// Converts a video into MP4 (H.264 + AAC) that fits <paramref name="maxBytes" /> when possible.
    /// </summary>
    public static void TranscodeToMp4(string inputPath, string outputPath, long maxBytes, CancellationToken cancellationToken = default)
    {
        using var mf = MF.Start();

        long? videoBitrate = null;

        // One more try with a lower bitrate if the first result is too big
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }

            videoBitrate = TranscodeToMp4Core(inputPath, outputPath, maxBytes, videoBitrate, cancellationToken);

            var size = new FileInfo(outputPath).Length;

            if (size <= maxBytes || videoBitrate <= MinVideoBitrate)
            {
                return;
            }

            videoBitrate = Math.Max(MinVideoBitrate, (long)(videoBitrate.Value * 0.85 * maxBytes / size));
        }
    }

    private const long MinVideoBitrate = 250_000;
    private const long MaxVideoBitrate = 5_000_000;

    private static long TranscodeToMp4Core(string inputPath, string outputPath, long maxBytes, long? videoBitrate, CancellationToken cancellationToken)
    {
        IMFAttributes? readerAttributes = null;
        IMFAttributes? writerAttributes = null;
        IMFSourceReader? reader = null;
        IMFSinkWriter? writer = null;
        var types = new List<object>();

        try
        {
            MF.MFCreateAttributes(out readerAttributes, 1);
            readerAttributes.Set(MF.SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, 1);
            MF.MFCreateSourceReaderFromURL(inputPath, readerAttributes, out reader);

            reader.SetStreamSelection(MF.SourceReaderAllStreams, false);
            reader.SetStreamSelection(MF.SourceReaderFirstVideoStream, true);

            var hasAudio = true;

            try
            {
                reader.SetStreamSelection(MF.SourceReaderFirstAudioStream, true);
            }
            catch (COMException)
            {
                hasAudio = false;
            }

            // ----- Video: decode to NV12 (scaled to fit 1920×1080, even size), encode to H.264 -----

            Check(reader.GetNativeMediaType(MF.SourceReaderFirstVideoStream, 0, out var nativeVideo));
            types.Add(nativeVideo);

            var (width, height) = nativeVideo.GetPair(MF.MT_FRAME_SIZE, 1280, 720);
            var (rateNum, rateDen) = nativeVideo.GetPair(MF.MT_FRAME_RATE, 30, 1);
            var (parNum, parDen) = nativeVideo.GetPair(MF.MT_PIXEL_ASPECT_RATIO, 1, 1);

            if (rateNum <= 0 || rateDen <= 0)
            {
                (rateNum, rateDen) = (30, 1);
            }

            if (parNum <= 0 || parDen <= 0)
            {
                (parNum, parDen) = (1, 1);
            }

            var scale = Math.Min(1.0, Math.Min((double)MaxVideoWidth / width, (double)MaxVideoHeight / height));
            width = Math.Max(2, (int)(width * scale) & ~1);
            height = Math.Max(2, (int)(height * scale) & ~1);

            MF.MFCreateMediaType(out var videoRequest);
            types.Add(videoRequest);
            videoRequest.Set(MF.MT_MAJOR_TYPE, MF.MediaType_Video);
            videoRequest.Set(MF.MT_SUBTYPE, MF.VideoFormat_NV12);
            videoRequest.Set(MF.MT_FRAME_SIZE, width, height);
            videoRequest.Set(MF.MT_FRAME_RATE, rateNum, rateDen);
            videoRequest.Set(MF.MT_PIXEL_ASPECT_RATIO, parNum, parDen);
            videoRequest.Set(MF.MT_INTERLACE_MODE, MF.VideoInterlaceProgressive);
            Check(reader.SetCurrentMediaType(MF.SourceReaderFirstVideoStream, IntPtr.Zero, videoRequest));

            reader.GetCurrentMediaType(MF.SourceReaderFirstVideoStream, out var videoInput);
            types.Add(videoInput);

            // ----- Audio: decode to 16-bit PCM stereo 44.1/48 kHz, encode to AAC -----

            IMFMediaType? audioInput = null;

            if (hasAudio)
            {
                audioInput = TrySetPcmOutput(reader, types);

                if (audioInput == null)
                {
                    reader.SetStreamSelection(MF.SourceReaderFirstAudioStream, false);
                    hasAudio = false;
                }
            }

            // ----- Bitrate that fits the size limit -----

            if (!videoBitrate.HasValue)
            {
                var durationSeconds = MF.GetDuration(reader) / (double)TicksPerSecond;
                var budget = maxBytes * 8 * 0.92;

                videoBitrate = durationSeconds > 0
                    ? (long)(budget / durationSeconds - (hasAudio ? AacBytesPerSecond * 8 : 0))
                    : 2_500_000;
            }

            videoBitrate = Math.Clamp(videoBitrate.Value, MinVideoBitrate, MaxVideoBitrate);

            // ----- Writer -----

            MF.MFCreateAttributes(out writerAttributes, 2);
            writerAttributes.Set(MF.TRANSCODE_CONTAINERTYPE, MF.ContainerType_MPEG4);
            writerAttributes.Set(MF.READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
            MF.MFCreateSinkWriterFromURL(outputPath, IntPtr.Zero, writerAttributes, out writer);

            MF.MFCreateMediaType(out var videoOutput);
            types.Add(videoOutput);
            videoOutput.Set(MF.MT_MAJOR_TYPE, MF.MediaType_Video);
            videoOutput.Set(MF.MT_SUBTYPE, MF.VideoFormat_H264);
            videoOutput.Set(MF.MT_AVG_BITRATE, (int)videoBitrate.Value);
            videoOutput.Set(MF.MT_FRAME_SIZE, width, height);
            videoOutput.Set(MF.MT_FRAME_RATE, rateNum, rateDen);
            videoOutput.Set(MF.MT_PIXEL_ASPECT_RATIO, parNum, parDen);
            videoOutput.Set(MF.MT_INTERLACE_MODE, MF.VideoInterlaceProgressive);
            videoOutput.Set(MF.MT_MPEG2_PROFILE, MF.H264ProfileMain);
            writer.AddStream(videoOutput, out var videoStream);
            writer.SetInputMediaType(videoStream, videoInput, null);

            var audioStream = -1;

            if (hasAudio && audioInput != null)
            {
                var sampleRate = audioInput.GetInt(MF.MT_AUDIO_SAMPLES_PER_SECOND, 48000);
                var channels = audioInput.GetInt(MF.MT_AUDIO_NUM_CHANNELS, 2);

                MF.MFCreateMediaType(out var audioOutput);
                types.Add(audioOutput);
                audioOutput.Set(MF.MT_MAJOR_TYPE, MF.MediaType_Audio);
                audioOutput.Set(MF.MT_SUBTYPE, MF.AudioFormat_AAC);
                audioOutput.Set(MF.MT_AUDIO_BITS_PER_SAMPLE, 16);
                audioOutput.Set(MF.MT_AUDIO_SAMPLES_PER_SECOND, sampleRate);
                audioOutput.Set(MF.MT_AUDIO_NUM_CHANNELS, channels);
                audioOutput.Set(MF.MT_AUDIO_AVG_BYTES_PER_SECOND, AacBytesPerSecond);
                writer.AddStream(audioOutput, out audioStream);
                writer.SetInputMediaType(audioStream, audioInput, null);
            }

            writer.BeginWriting();

            // Read video and audio in turn, always the one that is behind, so that the file stays interleaved
            var videoDone = false;
            var audioDone = !hasAudio;
            long videoTime = 0, audioTime = 0;

            while (!videoDone || !audioDone)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var readVideo = !videoDone && (audioDone || videoTime <= audioTime);
                var readerStream = readVideo ? MF.SourceReaderFirstVideoStream : MF.SourceReaderFirstAudioStream;
                var writerStream = readVideo ? videoStream : audioStream;

                reader.ReadSample(readerStream, 0, out _, out var flags, out var timestamp, out var sample);

                try
                {
                    if ((flags & MF.ReaderFlagError) != 0)
                    {
                        throw new InvalidOperationException("Media Foundation: read error");
                    }

                    if ((flags & MF.ReaderFlagStreamTick) != 0)
                    {
                        writer.SendStreamTick(writerStream, timestamp);
                    }

                    if (sample != null)
                    {
                        writer.WriteSample(writerStream, sample);
                    }
                }
                finally
                {
                    MF.Release(sample);
                }

                if (readVideo)
                {
                    videoTime = Math.Max(videoTime, timestamp);
                    videoDone |= (flags & MF.ReaderFlagEndOfStream) != 0;
                }
                else
                {
                    audioTime = Math.Max(audioTime, timestamp);
                    audioDone |= (flags & MF.ReaderFlagEndOfStream) != 0;
                }
            }

            writer.Finalize_();
            return videoBitrate.Value;
        }
        finally
        {
            foreach (var type in types)
            {
                MF.Release(type);
            }

            MF.Release(writer);
            MF.Release(reader);
            MF.Release(writerAttributes);
            MF.Release(readerAttributes);
        }
    }

    /// <summary>
    /// Asks the reader for 16-bit PCM stereo at 48 or 44.1 kHz (what the AAC encoder takes). Null if it can't.
    /// </summary>
    private static IMFMediaType? TrySetPcmOutput(IMFSourceReader reader, List<object> types)
    {
        var nativeRate = 48000;

        if (reader.GetNativeMediaType(MF.SourceReaderFirstAudioStream, 0, out var native) >= 0)
        {
            types.Add(native);
            nativeRate = native.GetInt(MF.MT_AUDIO_SAMPLES_PER_SECOND, 48000);
        }

        var rates = nativeRate == 44100 ? new[] { 44100, 48000 } : new[] { 48000, 44100 };

        foreach (var rate in rates)
        {
            var request = CreatePcmType(rate, 2);
            types.Add(request);

            if (reader.SetCurrentMediaType(MF.SourceReaderFirstAudioStream, IntPtr.Zero, request) >= 0)
            {
                reader.GetCurrentMediaType(MF.SourceReaderFirstAudioStream, out var current);
                types.Add(current);
                return current;
            }
        }

        return null;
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
