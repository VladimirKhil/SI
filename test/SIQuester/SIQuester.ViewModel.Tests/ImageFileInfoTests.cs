using SIQuester.ViewModel.Helpers;

namespace SIQuester.ViewModel.Tests;

/// <summary>
/// Tests for recognizing pictures by content: real format, animation and EXIF orientation.
/// </summary>
[TestFixture]
internal sealed class ImageFileInfoTests
{
    private const string StaticGif = "R0lGODdhBAAEAIEAAP8AAAAAAAAAAAAAACwAAAAABAAEAAAICQABCBxIsCCAgAA7";

    private const string AnimatedGif = "R0lGODdhBAAEAIEAAP8AAAAAAAAAAAAAACwAAAAABAAEAAAICQABCBxIsCCAgAAh+QQBAAABACwAAAAABAAEAIEAAP8AAAAAAAAAAAAICQABCBxIsCCAgAA7";

    private const string StaticPng = "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAEElEQVR4nGP8z4AATAxEcQAz0QEHOoQ+uAAAAABJRU5ErkJggg==";

    private const string AnimatedPng = "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAACGFjVEwAAAACAAAAAPONk3AAAAAaZmNUTAAAAAAAAAAEAAAABAAAAAAAAAAAAAAAAQAAZkfFsAAAABBJREFUeJxj/M+AAEwMRHEAM9EBBzqEPrgAAAAaZmNUTAAAAAEAAAAEAAAABAAAAAAAAAAAAAAAAQAA/TQvZAAAABhmZEFUAAAAAnicY2Rg+M8AA0wMSAA3BwAx0wEHhrHizAAAAABJRU5ErkJggg==";

    private const string StaticWebP = "UklGRjwAAABXRUJQVlA4IDAAAADQAQCdASoEAAQAAUAmJaACdLoB+AADsAD+8ut//NgVzXPv9//S4P0uD9Lg/9KQAAA=";

    private const string AnimatedWebP = "UklGRsQAAABXRUJQVlA4WAoAAAACAAAAAwAAAwAAQU5JTQYAAAAAAAAAAABBTk1GSgAAAAAAAAAAAAMAAAMAAAAAAAJWUDggMgAAADABAJ0BKgQABAABQCYloAADcAD+8ut///mwP/bz/wR6Af//0uD//pcH//S4P/SkAAAAQU5NRkYAAAAAAAAAAAADAAADAAAAAAAAVlA4IC4AAAA0AQCdASoEAAQAAAAmJaAAA3AA/vtV4///S4P/+lwf/9Lg/9Lg//rV5Vesq6AA";

    private const string JpegOrientation6 = "/9j/4AAQSkZJRgABAQAAAQABAAD/4QAiRXhpZgAATU0AKgAAAAgAAQESAAMAAAABAAYAAAAAAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAAEAAQDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDi6KKK+ZP3E//Z";

    private const string PngOrientation8 = "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAGmVYSWZNTQAqAAAACAABARIAAwAAAAEACAAAAAAAAIZYMDQAAAAQSURBVHicY/zPgABMDERxADPRAQc6hD64AAAAAElFTkSuQmCC";

    private const string WebPOrientation3 = "UklGRnAAAABXRUJQVlA4WAoAAAAIAAAAAwAAAwAAVlA4IDAAAADQAQCdASoEAAQAAUAmJaACdLoB+AADsAD+8ut//NgVzXPv9//S4P0uD9Lg/9KQAABFWElGGgAAAE1NACoAAAAIAAEBEgADAAAAAQADAAAAAAAA";

    private const string TiffOrientation5 = "SUkqAAgAAAALAAABBAABAAAABAAAAAEBBAABAAAABAAAAAIBAwADAAAAkgAAAAMBAwABAAAAAQAAAAYBAwABAAAAAgAAABEBBAABAAAAmAAAABIBAwABAAAABQAAABUBAwABAAAAAwAAABYBBAABAAAABAAAABcBBAABAAAAMAAAABwBAwABAAAAAQAAAAAAAAAIAAgACAD/AAD/AAD/AAD/AAD/AAD/AAD/AAD/AAD/AAD/AAD/AAD/AAD/AAD/AAD/AAD/AAA=";

    [TestCase(StaticGif, ImageContainer.Gif, false)]
    [TestCase(AnimatedGif, ImageContainer.Gif, true)]
    [TestCase(StaticPng, ImageContainer.Png, false)]
    [TestCase(AnimatedPng, ImageContainer.Png, true)]
    [TestCase(StaticWebP, ImageContainer.WebP, false)]
    [TestCase(AnimatedWebP, ImageContainer.WebP, true)]
    [TestCase(JpegOrientation6, ImageContainer.Jpeg, false)]
    public void Read_ShouldDetectFormatAndAnimationByContent(string base64, ImageContainer container, bool isAnimated)
    {
        var info = ImageFileInfo.Read(Convert.FromBase64String(base64));

        Assert.Multiple(() =>
        {
            Assert.That(info.Container, Is.EqualTo(container));
            Assert.That(info.IsAnimated, Is.EqualTo(isAnimated));
        });
    }

    private const string PngExifAfterBrokenData = "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpf///8ElEQVR4nGP8z4AATAxEcQAz0QEHOoQ+uAAAABplWElmTU0AKgAAAAgAAQESAAMAAAABAAgAAAAAAACGWDA0AAAAAElFTkSuQmCC";

    [TestCase(JpegOrientation6, 6)]
    [TestCase(PngOrientation8, 8)]
    [TestCase(WebPOrientation3, 3)]
    [TestCase(TiffOrientation5, 5)]
    [TestCase(StaticPng, 1)]
    [TestCase(PngExifAfterBrokenData, 8)]
    public void Read_ShouldReadExifOrientation(string base64, int orientation)
    {
        Assert.That(ImageFileInfo.Read(Convert.FromBase64String(base64)).ExifOrientation, Is.EqualTo(orientation));
    }

    [TestCase("avif", false)]
    [TestCase("avis", true)]
    [TestCase("heic", false)]
    [TestCase("msf1", true)]
    [TestCase("hevc", true)]
    [TestCase("hevx", true)]
    public void Read_ShouldDetectHeifSequences(string brand, bool isAnimated)
    {
        // ftyp box: size, "ftyp", major brand, minor version, compatible brands
        var data = new byte[] { 0, 0, 0, 24 }
            .Concat("ftyp"u8.ToArray())
            .Concat(System.Text.Encoding.ASCII.GetBytes(brand))
            .Concat(new byte[] { 0, 0, 0, 0 })
            .Concat("mif1"u8.ToArray())
            .Concat(System.Text.Encoding.ASCII.GetBytes(brand))
            .ToArray();

        var info = ImageFileInfo.Read(data);

        Assert.Multiple(() =>
        {
            Assert.That(info.Container, Is.EqualTo(ImageContainer.IsoBmff));
            Assert.That(info.IsAnimated, Is.EqualTo(isAnimated));
        });
    }

    [Test]
    public void Read_ShouldNotFailOnBrokenFiles()
    {
        var gif = Convert.FromBase64String(AnimatedGif);
        var truncated = gif[..20];

        Assert.Multiple(() =>
        {
            Assert.That(ImageFileInfo.Read(truncated).Container, Is.EqualTo(ImageContainer.Gif));

            // A broken file of a format that can be animated is left as is
            Assert.That(ImageFileInfo.Read(truncated).IsAnimated, Is.True);
            Assert.That(ImageFileInfo.Read(Convert.FromBase64String(StaticPng)[..40]).IsAnimated, Is.True);
            Assert.That(ImageFileInfo.Read(new byte[] { 1, 2, 3 }).Container, Is.EqualTo(ImageContainer.Unknown));
            Assert.That(ImageFileInfo.Read([]).Container, Is.EqualTo(ImageContainer.Unknown));
        });
    }
}
