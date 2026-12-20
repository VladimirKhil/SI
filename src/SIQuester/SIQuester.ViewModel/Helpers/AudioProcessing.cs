namespace SIQuester.ViewModel.Helpers;

/// <summary>
/// Decoded sound: interleaved float samples in the range [-1; 1].
/// </summary>
public sealed class AudioClip
{
    public AudioClip(float[] samples, int sampleRate, int channels)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        if (channels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channels));
        }

        Samples = samples;
        SampleRate = sampleRate;
        Channels = channels;
    }

    /// <summary>
    /// Interleaved samples (L R L R … for stereo).
    /// </summary>
    public float[] Samples { get; }

    public int SampleRate { get; }

    public int Channels { get; }

    /// <summary>
    /// Number of frames (samples per channel).
    /// </summary>
    public int FrameCount => Samples.Length / Channels;

    public TimeSpan Duration => TimeSpan.FromSeconds((double)FrameCount / SampleRate);
}

/// <summary>
/// What to do with a sound: cut a fragment, even out the loudness, fade in and out.
/// </summary>
public sealed record AudioEditOptions
{
    /// <summary>
    /// Fragment start (null — from the beginning).
    /// </summary>
    public TimeSpan? Start { get; init; }

    /// <summary>
    /// Fragment end (null — to the end).
    /// </summary>
    public TimeSpan? End { get; init; }

    /// <summary>
    /// Bring the loudness to <see cref="TargetLufs" />.
    /// </summary>
    public bool Normalize { get; init; } = true;

    /// <summary>
    /// Target integrated loudness (EBU R128 / ITU-R BS.1770), LUFS.
    /// </summary>
    public double TargetLufs { get; init; } = AudioProcessing.DefaultTargetLufs;

    /// <summary>
    /// Fade-in length, seconds (0 — none).
    /// </summary>
    public double FadeInSeconds { get; init; }

    /// <summary>
    /// Fade-out length, seconds (0 — none).
    /// </summary>
    public double FadeOutSeconds { get; init; }
}

/// <summary>
/// Result of <see cref="AudioProcessing.Process" />.
/// </summary>
public sealed record AudioEditResult(AudioClip Clip, double? SourceLufs, double GainDb, bool Limited);

/// <summary>
/// Sound processing without external libraries: loudness measurement (ITU-R BS.1770 with EBU R128 gating),
/// trimming, gain with a peak limiter, fades, resampling and downmix. Decoding and encoding are platform-specific.
/// </summary>
public static class AudioProcessing
{
    /// <summary>
    /// Target loudness: the usual level of music on streaming services, loud enough for a game and leaves room for peaks.
    /// </summary>
    public const double DefaultTargetLufs = -16.0;

    /// <summary>
    /// Peaks never go above this level (-1 dBFS) so that MP3 encoding doesn't clip.
    /// </summary>
    public const double PeakCeiling = 0.891;

    /// <summary>
    /// Quiet tracks are raised by 12 dB at most, so that noise doesn't become loud.
    /// </summary>
    public const double MaxBoostDb = 12.0;

    public const double MaxCutDb = -24.0;

    /// <summary>
    /// Short fade at a cut point so that the sound doesn't start or stop with a click.
    /// </summary>
    private const double CutFadeSeconds = 0.005;

    /// <summary>
    /// Sample rates the MP3 encoder accepts.
    /// </summary>
    public static readonly int[] Mp3SampleRates = { 32000, 44100, 48000 };

    /// <summary>
    /// Processes the sound: trim → loudness → limiter → fades.
    /// </summary>
    public static AudioEditResult Process(AudioClip source, AudioEditOptions options)
    {
        var clip = Trim(source, options.Start, options.End);
        var samples = (float[])clip.Samples.Clone();
        var work = new AudioClip(samples, clip.SampleRate, clip.Channels);

        double? lufs = null;
        var gainDb = 0.0;
        var limited = false;

        if (options.Normalize)
        {
            lufs = MeasureLoudness(work);

            if (lufs.HasValue)
            {
                gainDb = Math.Clamp(options.TargetLufs - lufs.Value, MaxCutDb, MaxBoostDb);
                ApplyGain(samples, gainDb);
            }

            limited = Limit(work, PeakCeiling);
        }

        var trimmedStart = options.Start.HasValue && options.Start.Value > TimeSpan.Zero;
        var trimmedEnd = options.End.HasValue && options.End.Value < source.Duration;

        var fadeIn = Math.Max(options.FadeInSeconds, trimmedStart ? CutFadeSeconds : 0);
        var fadeOut = Math.Max(options.FadeOutSeconds, trimmedEnd ? CutFadeSeconds : 0);

        Fade(work, fadeIn, fadeOut);

        return new AudioEditResult(work, lufs, gainDb, limited);
    }

    /// <summary>
    /// Gain (dB) that brings the sound to the target loudness, or null when it can't be measured (silence).
    /// </summary>
    public static double? GetNormalizationGain(AudioClip clip, double targetLufs = DefaultTargetLufs)
    {
        var lufs = MeasureLoudness(clip);
        return lufs.HasValue ? Math.Clamp(targetLufs - lufs.Value, MaxCutDb, MaxBoostDb) : null;
    }

    /// <summary>
    /// Copies the fragment [start; end).
    /// </summary>
    public static AudioClip Trim(AudioClip clip, TimeSpan? start, TimeSpan? end)
    {
        var frames = clip.FrameCount;
        var from = start.HasValue ? (int)Math.Clamp(Math.Round(start.Value.TotalSeconds * clip.SampleRate), 0, frames) : 0;
        var to = end.HasValue ? (int)Math.Clamp(Math.Round(end.Value.TotalSeconds * clip.SampleRate), 0, frames) : frames;

        if (to < from)
        {
            (from, to) = (to, from);
        }

        if (from == 0 && to == frames)
        {
            return clip;
        }

        var result = new float[(to - from) * clip.Channels];
        Array.Copy(clip.Samples, from * clip.Channels, result, 0, result.Length);
        return new AudioClip(result, clip.SampleRate, clip.Channels);
    }

    public static void ApplyGain(float[] samples, double gainDb)
    {
        if (gainDb == 0)
        {
            return;
        }

        var k = (float)Math.Pow(10, gainDb / 20);

        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] *= k;
        }
    }

    public static float GetPeak(AudioClip clip)
    {
        var peak = 0f;

        foreach (var s in clip.Samples)
        {
            var a = Math.Abs(s);

            if (a > peak)
            {
                peak = a;
            }
        }

        return peak;
    }

    /// <summary>
    /// Peak limiter: lowers the gain smoothly around the peaks that exceed <paramref name="ceiling" />
    /// (5 ms look-ahead, 100 ms release). Returns true if anything was limited.
    /// </summary>
    public static bool Limit(AudioClip clip, double ceiling)
    {
        var samples = clip.Samples;
        var channels = clip.Channels;
        var frames = clip.FrameCount;

        if (frames == 0 || GetPeak(clip) <= ceiling)
        {
            return false;
        }

        var gain = new float[frames];

        for (var f = 0; f < frames; f++)
        {
            var peak = 0f;

            for (var c = 0; c < channels; c++)
            {
                peak = Math.Max(peak, Math.Abs(samples[f * channels + c]));
            }

            gain[f] = peak > ceiling ? (float)(ceiling / peak) : 1f;
        }

        // The gain goes down linearly before a peak (attack)...
        var attackStep = 1f / Math.Max(1, (int)(0.005 * clip.SampleRate));

        for (var f = frames - 2; f >= 0; f--)
        {
            gain[f] = Math.Min(gain[f], gain[f + 1] + attackStep);
        }

        // ...and comes back slowly after it (release)
        var releaseStep = 1f / Math.Max(1, (int)(0.1 * clip.SampleRate));

        for (var f = 1; f < frames; f++)
        {
            gain[f] = Math.Min(gain[f], gain[f - 1] + releaseStep);
        }

        for (var f = 0; f < frames; f++)
        {
            for (var c = 0; c < channels; c++)
            {
                samples[f * channels + c] *= gain[f];
            }
        }

        return true;
    }

    /// <summary>
    /// Linear fade-in and fade-out (in place).
    /// </summary>
    public static void Fade(AudioClip clip, double fadeInSeconds, double fadeOutSeconds)
    {
        var frames = clip.FrameCount;
        var channels = clip.Channels;
        var samples = clip.Samples;

        var fadeIn = Math.Min(frames, (int)(fadeInSeconds * clip.SampleRate));

        for (var f = 0; f < fadeIn; f++)
        {
            var k = (float)f / fadeIn;

            for (var c = 0; c < channels; c++)
            {
                samples[f * channels + c] *= k;
            }
        }

        var fadeOut = Math.Min(frames, (int)(fadeOutSeconds * clip.SampleRate));

        for (var i = 0; i < fadeOut; i++)
        {
            var f = frames - 1 - i;
            var k = (float)i / fadeOut;

            for (var c = 0; c < channels; c++)
            {
                samples[f * channels + c] *= k;
            }
        }
    }

    /// <summary>
    /// Integrated loudness in LUFS (ITU-R BS.1770-4: K-weighting, 400 ms blocks with 75 % overlap,
    /// absolute gate -70 LUFS and relative gate -10 LU). Null for silence.
    /// </summary>
    public static double? MeasureLoudness(AudioClip clip)
    {
        var channels = clip.Channels;
        var frames = clip.FrameCount;

        if (frames == 0)
        {
            return null;
        }

        // K-weighted squares, summed over channels (all channels have weight 1: we only deal with mono and stereo)
        var power = new double[frames];

        for (var c = 0; c < channels; c++)
        {
            var shelf = KWeighting.CreateShelf(clip.SampleRate);
            var highPass = KWeighting.CreateHighPass(clip.SampleRate);

            for (var f = 0; f < frames; f++)
            {
                var y = highPass.Process(shelf.Process(clip.Samples[f * channels + c]));
                power[f] += y * y;
            }
        }

        var blockSize = (int)(0.4 * clip.SampleRate);
        var step = blockSize / 4;
        var blocks = new List<double>();

        if (frames < blockSize)
        {
            blocks.Add(power.Average());
        }
        else
        {
            // Prefix sums make every block O(1)
            var prefix = new double[frames + 1];

            for (var f = 0; f < frames; f++)
            {
                prefix[f + 1] = prefix[f] + power[f];
            }

            for (var start = 0; start + blockSize <= frames; start += step)
            {
                blocks.Add((prefix[start + blockSize] - prefix[start]) / blockSize);
            }
        }

        static double ToLufs(double meanSquare) => -0.691 + 10 * Math.Log10(meanSquare);

        const double AbsoluteGate = -70.0;
        var aboveAbsolute = blocks.Where(z => z > 0 && ToLufs(z) > AbsoluteGate).ToArray();

        if (aboveAbsolute.Length == 0)
        {
            return null;
        }

        var relativeGate = ToLufs(aboveAbsolute.Average()) - 10.0;
        var gated = aboveAbsolute.Where(z => ToLufs(z) > relativeGate).ToArray();

        return gated.Length == 0 ? null : ToLufs(gated.Average());
    }

    /// <summary>
    /// Mixes more than two channels down to stereo (or keeps mono / stereo as is).
    /// </summary>
    public static AudioClip DownmixToStereo(AudioClip clip)
    {
        if (clip.Channels <= 2)
        {
            return clip;
        }

        var frames = clip.FrameCount;
        var channels = clip.Channels;
        var result = new float[frames * 2];

        for (var f = 0; f < frames; f++)
        {
            float left = 0, right = 0;

            for (var c = 0; c < channels; c++)
            {
                var s = clip.Samples[f * channels + c];

                // Even channels go left, odd go right; the center (index 2 in the usual 5.1 order) goes to both
                if (c == 2)
                {
                    left += s * 0.707f;
                    right += s * 0.707f;
                }
                else if (c % 2 == 0)
                {
                    left += s;
                }
                else
                {
                    right += s;
                }
            }

            var scale = 2f / channels;
            result[f * 2] = left * scale;
            result[f * 2 + 1] = right * scale;
        }

        return new AudioClip(result, clip.SampleRate, 2);
    }

    /// <summary>
    /// Converts the sound to a sample rate the MP3 encoder accepts (32, 44.1 or 48 kHz), with linear interpolation.
    /// </summary>
    public static AudioClip ResampleForMp3(AudioClip clip)
    {
        if (Mp3SampleRates.Contains(clip.SampleRate))
        {
            return clip;
        }

        var target = clip.SampleRate > 44100 ? 48000 : 44100;
        return Resample(clip, target);
    }

    public static AudioClip Resample(AudioClip clip, int targetRate)
    {
        if (clip.SampleRate == targetRate)
        {
            return clip;
        }

        var channels = clip.Channels;
        var frames = clip.FrameCount;
        var newFrames = (int)((long)frames * targetRate / clip.SampleRate);
        var result = new float[newFrames * channels];
        var ratio = (double)clip.SampleRate / targetRate;

        for (var f = 0; f < newFrames; f++)
        {
            var pos = f * ratio;
            var i0 = (int)pos;
            var i1 = Math.Min(i0 + 1, frames - 1);
            var t = (float)(pos - i0);

            for (var c = 0; c < channels; c++)
            {
                var a = clip.Samples[i0 * channels + c];
                var b = clip.Samples[i1 * channels + c];
                result[f * channels + c] = a + (b - a) * t;
            }
        }

        return new AudioClip(result, targetRate, channels);
    }

    /// <summary>
    /// Converts to 16-bit PCM bytes (little-endian), with clamping.
    /// </summary>
    public static byte[] ToPcm16(float[] samples, int offset, int count)
    {
        var bytes = new byte[count * 2];

        for (var i = 0; i < count; i++)
        {
            var v = (int)Math.Round(Math.Clamp(samples[offset + i], -1f, 1f) * 32767f);
            bytes[i * 2] = (byte)v;
            bytes[i * 2 + 1] = (byte)(v >> 8);
        }

        return bytes;
    }

    /// <summary>
    /// Writes a 16-bit PCM WAV file (used for listening to the result before saving).
    /// </summary>
    public static void WriteWav(AudioClip clip, Stream stream)
    {
        var data = ToPcm16(clip.Samples, 0, clip.Samples.Length);
        using var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true);

        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + data.Length);
        writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)clip.Channels);
        writer.Write(clip.SampleRate);
        writer.Write(clip.SampleRate * clip.Channels * 2);
        writer.Write((short)(clip.Channels * 2));
        writer.Write((short)16);
        writer.Write("data"u8.ToArray());
        writer.Write(data.Length);
        writer.Write(data);
    }

    /// <summary>
    /// Waveform for drawing: the maximum absolute value in each of <paramref name="buckets" /> equal parts.
    /// </summary>
    public static float[] GetWaveform(AudioClip clip, int buckets)
    {
        var result = new float[Math.Max(1, buckets)];
        var frames = clip.FrameCount;

        if (frames == 0)
        {
            return result;
        }

        var channels = clip.Channels;

        for (var b = 0; b < result.Length; b++)
        {
            var from = (int)((long)frames * b / result.Length);
            var to = Math.Max(from + 1, (int)((long)frames * (b + 1) / result.Length));
            var peak = 0f;

            for (var i = from * channels; i < Math.Min(to, frames) * channels; i++)
            {
                peak = Math.Max(peak, Math.Abs(clip.Samples[i]));
            }

            result[b] = peak;
        }

        return result;
    }

    /// <summary>
    /// Biquad filter (direct form I).
    /// </summary>
    private sealed class Biquad
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;

        public Biquad(double b0, double b1, double b2, double a1, double a2)
        {
            _b0 = b0;
            _b1 = b1;
            _b2 = b2;
            _a1 = a1;
            _a2 = a2;
        }

        public double Process(double x)
        {
            var y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1;
            _x1 = x;
            _y2 = _y1;
            _y1 = y;
            return y;
        }
    }

    /// <summary>
    /// K-weighting filters of BS.1770 for any sample rate (same formulas as libebur128).
    /// </summary>
    private static class KWeighting
    {
        public static Biquad CreateShelf(int sampleRate)
        {
            const double F0 = 1681.974450955533;
            const double G = 3.999843853973347;
            const double Q = 0.7071752369554196;

            var k = Math.Tan(Math.PI * F0 / sampleRate);
            var vh = Math.Pow(10.0, G / 20.0);
            var vb = Math.Pow(vh, 0.4996667741545416);
            var a0 = 1.0 + k / Q + k * k;

            return new Biquad(
                (vh + vb * k / Q + k * k) / a0,
                2.0 * (k * k - vh) / a0,
                (vh - vb * k / Q + k * k) / a0,
                2.0 * (k * k - 1.0) / a0,
                (1.0 - k / Q + k * k) / a0);
        }

        public static Biquad CreateHighPass(int sampleRate)
        {
            const double F0 = 38.13547087602444;
            const double Q = 0.5003270373238773;

            var k = Math.Tan(Math.PI * F0 / sampleRate);
            var a0 = 1.0 + k / Q + k * k;

            return new Biquad(1.0, -2.0, 1.0, 2.0 * (k * k - 1.0) / a0, (1.0 - k / Q + k * k) / a0);
        }
    }
}
