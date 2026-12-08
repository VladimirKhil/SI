using Microsoft.Extensions.DependencyInjection;
using SIPackages;
using SIQuester.ViewModel.Contracts;
using SIQuester.ViewModel.Tests.Helpers;
using SIQuester.ViewModel.Tests.Mocks;

namespace SIQuester.ViewModel.Tests;

/// <summary>
/// Tests for preparing media files before adding: large pictures are compressed in a background thread.
/// </summary>
[TestFixture]
internal sealed class MediaPreparationTests
{
    private IServiceProvider _serviceProvider = null!;
    private IDocumentViewModelFactory _documentFactory = null!;
    private string _tempDirectory = null!;

    [SetUp]
    public void Setup()
    {
        _serviceProvider = TestHelper.CreateServiceProvider();
        _documentFactory = _serviceProvider.GetRequiredService<IDocumentViewModelFactory>();
        _tempDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempDirectory);
    }

    [TearDown]
    public void TearDown()
    {
        if (_serviceProvider is IDisposable disposable)
        {
            disposable.Dispose();
        }

        try
        {
            Directory.Delete(_tempDirectory, true);
        }
        catch (IOException)
        {
            // The document may still hold a pending file open
        }
    }

    [Test]
    public async Task PrepareFileAsync_LargePicture_ShouldCompressInBackgroundAndKeepName()
    {
        var qDocument = _documentFactory.CreateViewModelFor(SIDocument.Create("Test Package", "Test Author"), "Test Package");
        var path = Path.Combine(_tempDirectory, "photo.png");
        File.WriteAllBytes(path, new byte[2 * 1024 * 1024]);

        var callingThread = Environment.CurrentManagedThreadId;
        var prepared = await qDocument.Images.PrepareFileAsync(path);

        Assert.Multiple(() =>
        {
            Assert.That(prepared.Path, Is.Not.EqualTo(path));
            Assert.That(prepared.Name, Is.EqualTo("photo.jpg"));
            Assert.That(PlatformManagerMock.LastShrinkThreadId, Is.Not.EqualTo(callingThread));
            Assert.That(qDocument.IsProgress, Is.False);
        });

        var item = qDocument.Images.AddFile(prepared);

        Assert.That(item.Model.Name, Is.EqualTo("photo.jpg"));
    }

    [Test]
    public async Task PrepareFileAsync_SmallPicture_ShouldReturnItAsIs()
    {
        var qDocument = _documentFactory.CreateViewModelFor(SIDocument.Create("Test Package", "Test Author"), "Test Package");
        var path = Path.Combine(_tempDirectory, "small.png");
        File.WriteAllBytes(path, new byte[1000]);

        var prepared = await qDocument.Images.PrepareFileAsync(path);

        Assert.That(prepared, Is.EqualTo(new PreparedMediaFile(path, null)));
    }
}
