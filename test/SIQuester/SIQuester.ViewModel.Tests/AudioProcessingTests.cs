using SIQuester.ViewModel.Helpers;

namespace SIQuester.ViewModel.Tests;

/// <summary>
/// Tests for sound processing: loudness measurement, trimming, normalization, limiter and fades.
/// </summary>
[TestFixture]
internal sealed class AudioProcessingTests
{
    private static AudioClip Sine(double amplitude, double seconds, int sampleRate = 48000, int channels = 2, double frequency = 997)
    {
        var frames = (int)(seconds * sampleRate);
        var samples = new float[frames * channels];

        for (var f = 0; f < frames; f++)
        {
            var v = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * f / sampleRate));

            for (var c = 0; c < channels; c++)
            {
                samples[f * channels + c] = v;
            }
        }

        return new AudioClip(samples, sampleRate, channels);
    }

    [Test]
    public void MeasureLoudness_FullScaleSineInOneChannel_IsMinus3Lufs()
    {
        // BS.1770: a 0 dBFS 997 Hz sine in one channel reads -3.01 LKFS
        var loudness = AudioProcessing.MeasureLoudness(Sine(1.0, 5, channels: 1));

        Assert.That(loudness, Is.Not.Null);
        Assert.That(loudness!.Value, Is.EqualTo(-3.01).Within(0.1));
    }

    [TestCase(44100)]
    [TestCase(22050)]
    public void MeasureLoudness_DoesNotDependOnSampleRate(int sampleRate)
    {
        var reference = AudioProcessing.MeasureLoudness(Sine(0.5, 5, 48000))!.Value;
        var loudness = AudioProcessing.MeasureLoudness(Sine(0.5, 5, sampleRate))!.Value;

        Assert.That(loudness, Is.EqualTo(reference).Within(0.2));
    }

    [Test]
    public void MeasureLoudness_Silence_IsNull()
    {
        var silence = new AudioClip(new float[48000 * 2], 48000, 2);
        Assert.That(AudioProcessing.MeasureLoudness(silence), Is.Null);
    }

    [Test]
    public void Process_QuietAndLoudTracks_EndUpEquallyLoud()
    {
        var quiet = AudioProcessing.Process(Sine(0.05, 5), new AudioEditOptions()).Clip;
        var loud = AudioProcessing.Process(Sine(0.6, 5), new AudioEditOptions()).Clip;

        var quietLufs = AudioProcessing.MeasureLoudness(quiet)!.Value;
        var loudLufs = AudioProcessing.MeasureLoudness(loud)!.Value;

        Assert.That(quietLufs, Is.EqualTo(AudioProcessing.DefaultTargetLufs).Within(0.5));
        Assert.That(loudLufs, Is.EqualTo(AudioProcessing.DefaultTargetLufs).Within(0.5));
    }

    [Test]
    public void Process_NeverExceedsPeakCeiling()
    {
        // Quiet sound with a loud click: the boost must not make the click clip
        var clip = Sine(0.05, 5);
        clip.Samples[48000 * 2] = 0.99f;

        var result = AudioProcessing.Process(clip, new AudioEditOptions());

        Assert.That(result.Limited, Is.True);
        Assert.That(AudioProcessing.GetPeak(result.Clip), Is.LessThanOrEqualTo((float)AudioProcessing.PeakCeiling + 1e-4f));
    }

    [Test]
    public void Process_BoostIsLimited()
    {
        var result = AudioProcessing.Process(Sine(0.001, 3), new AudioEditOptions());
        Assert.That(result.GainDb, Is.EqualTo(AudioProcessing.MaxBoostDb));
    }

    [Test]
    public void Process_WithoutNormalization_KeepsLevel()
    {
        var clip = Sine(0.3, 2);
        var result = AudioProcessing.Process(clip, new AudioEditOptions { Normalize = false });

        Assert.That(result.GainDb, Is.Zero);
        Assert.That(result.Clip.Samples, Is.EqualTo(clip.Samples));
    }

    [Test]
    public void Process_DoesNotChangeSource()
    {
        var clip = Sine(0.05, 2);
        var copy = (float[])clip.Samples.Clone();

        AudioProcessing.Process(clip, new AudioEditOptions { Start = TimeSpan.FromSeconds(0.5), FadeInSeconds = 0.2 });

        Assert.That(clip.Samples, Is.EqualTo(copy));
    }

    [Test]
    public void Trim_CutsFragment()
    {
        var clip = Sine(0.5, 10, 1000, 2);
        var result = AudioProcessing.Trim(clip, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));

        Assert.That(result.FrameCount, Is.EqualTo(3000));
        Assert.That(result.Samples[0], Is.EqualTo(clip.Samples[2000 * 2]));
        Assert.That(result.Samples[^1], Is.EqualTo(clip.Samples[5000 * 2 - 1]));
    }

    [Test]
    public void Trim_OutOfRange_IsClamped()
    {
        var clip = Sine(0.5, 2, 1000);
        var result = AudioProcessing.Trim(clip, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(100));

        Assert.That(result.FrameCount, Is.EqualTo(1000));
    }

    [Test]
    public void Process_Fades_StartAndEndAtZero()
    {
        var clip = new AudioClip(Enumerable.Repeat(0.5f, 48000 * 3 * 2).ToArray(), 48000, 2);
        var result = AudioProcessing.Process(clip, new AudioEditOptions { Normalize = false, FadeInSeconds = 0.5, FadeOutSeconds = 1 }).Clip;

        Assert.That(result.Samples[0], Is.Zero);
        Assert.That(Math.Abs(result.Samples[^1]), Is.LessThan(0.001f));
        Assert.That(result.Samples[48000 * 2 * 3 / 2], Is.EqualTo(0.5f)); // middle untouched
    }

    [Test]
    public void ResampleForMp3_ChangesUnsupportedRate()
    {
        var clip = Sine(0.5, 1, 22050);
        var result = AudioProcessing.ResampleForMp3(clip);

        Assert.That(result.SampleRate, Is.EqualTo(44100));
        Assert.That(result.FrameCount, Is.EqualTo(44100));
        Assert.That(AudioProcessing.ResampleForMp3(Sine(0.5, 1, 48000)).SampleRate, Is.EqualTo(48000));
    }

    [Test]
    public void DownmixToStereo_SixChannels()
    {
        var clip = new AudioClip(Enumerable.Repeat(0.1f, 6 * 100).ToArray(), 48000, 6);
        var result = AudioProcessing.DownmixToStereo(clip);

        Assert.That(result.Channels, Is.EqualTo(2));
        Assert.That(result.FrameCount, Is.EqualTo(100));
    }

    [Test]
    public void WriteWav_HasCorrectHeader()
    {
        var clip = Sine(0.5, 1, 8000, 1);
        using var stream = new MemoryStream();

        AudioProcessing.WriteWav(clip, stream);

        var bytes = stream.ToArray();
        Assert.That(bytes.Length, Is.EqualTo(44 + 8000 * 2));
        Assert.That(System.Text.Encoding.ASCII.GetString(bytes, 0, 4), Is.EqualTo("RIFF"));
        Assert.That(BitConverter.ToInt32(bytes, 24), Is.EqualTo(8000));
    }

    [Test]
    public void GetWaveform_ReturnsBuckets()
    {
        var peaks = AudioProcessing.GetWaveform(Sine(0.5, 2), 100);

        Assert.That(peaks, Has.Length.EqualTo(100));
        Assert.That(peaks.Max(), Is.EqualTo(0.5f).Within(0.01f));
    }
}
