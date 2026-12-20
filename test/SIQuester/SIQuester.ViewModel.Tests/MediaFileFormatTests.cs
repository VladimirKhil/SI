using SIQuester.ViewModel.Helpers;
using System.Text;

namespace SIQuester.ViewModel.Tests;

public sealed class MediaFileFormatTests
{
    private static byte[] Header(params byte[] bytes)
    {
        var header = new byte[MediaFileFormat.HeaderLength];
        bytes.CopyTo(header, 0);
        return header;
    }

    private static byte[] Header(string ascii) => Header(Encoding.ASCII.GetBytes(ascii));

    [TestCase("song", "song.mp3")]
    [TestCase("song.mp3", "song.mp3")]
    [TestCase("song.bin", "song.mp3")]
    [TestCase("song.mp4", "song.mp3")]
    [TestCase("01. Track", "01. Track.mp3")]
    [TestCase("Who?", "Who_.mp3")]
    public void Mp3_GetsMp3Extension(string name, string expected)
    {
        Assert.That(MediaFileFormat.MakeSaveFileName(name, Header("ID3\u0003"), out var extension), Is.EqualTo(expected));
        Assert.That(extension, Is.EqualTo(".mp3"));
    }

    [Test]
    public void Mp3WithoutId3_IsDetected() =>
        Assert.That(MediaFileFormat.DetectExtension(Header(0xFF, 0xFB, 0x90, 0x00)), Is.EqualTo(".mp3"));

    [TestCase("clip", "clip.mp4")]
    [TestCase("clip.mp3", "clip.mp4")]
    [TestCase("clip.m4v", "clip.m4v")]
    public void Mp4_GetsMp4Extension(string name, string expected) =>
        Assert.That(MediaFileFormat.MakeSaveFileName(name, Header("\0\0\0 ftypisom"), out _), Is.EqualTo(expected));

    [Test]
    public void Opus_IsDetected() =>
        Assert.That(MediaFileFormat.DetectExtension(Header("OggS\0\u0002xxxxxxxxxxxxxxxxxxxxxxOpusHead")), Is.EqualTo(".opus"));

    [TestCase("pic.jpeg")]
    [TestCase("pic.jpg")]
    public void JpegName_IsKept(string name) =>
        Assert.That(MediaFileFormat.MakeSaveFileName(name, Header(0xFF, 0xD8, 0xFF, 0xE0), out _), Is.EqualTo(name));

    [Test]
    public void UnknownFormat_KeepsName()
    {
        Assert.That(MediaFileFormat.MakeSaveFileName("data.mp3", Header("hello world"), out var extension), Is.EqualTo("data.mp3"));
        Assert.That(extension, Is.EqualTo(".mp3"));
    }

    [Test]
    public void PathInName_IsRemoved() =>
        Assert.That(MediaFileFormat.MakeSaveFileName("@Audio/a.wav", Header("RIFF\0\0\0\0WAVE"), out _), Is.EqualTo("a.wav"));

    [Test]
    public void EnsureExtension_AddsMissingExtension()
    {
        Assert.That(MediaFileFormat.EnsureExtension(@"C:\x\song", ".mp3"), Is.EqualTo(@"C:\x\song.mp3"));
        Assert.That(MediaFileFormat.EnsureExtension(@"C:\x\song.mp3", ".mp3"), Is.EqualTo(@"C:\x\song.mp3"));
    }
}
