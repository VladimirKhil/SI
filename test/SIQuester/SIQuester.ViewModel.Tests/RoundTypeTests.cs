using Microsoft.Extensions.DependencyInjection;
using SIPackages;
using SIPackages.Core;
using SIQuester.ViewModel.Contracts;
using SIQuester.ViewModel.Tests.Helpers;

namespace SIQuester.ViewModel.Tests;

/// <summary>
/// Tests for the round type editor: well-known types and a special (custom) type.
/// </summary>
[TestFixture]
internal sealed class RoundTypeTests
{
    private IServiceProvider _serviceProvider = null!;
    private IDocumentViewModelFactory _documentFactory = null!;

    [SetUp]
    public void Setup()
    {
        _serviceProvider = TestHelper.CreateServiceProvider();
        _documentFactory = _serviceProvider.GetRequiredService<IDocumentViewModelFactory>();
    }

    [TearDown]
    public void TearDown()
    {
        if (_serviceProvider is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    [TestCase(RoundTypes.Standart, RoundTypes.Standart)]
    [TestCase(RoundTypes.Table, RoundTypes.Standart)]
    [TestCase(RoundTypes.Final, RoundTypes.Final)]
    [TestCase(RoundTypes.ThemeList, RoundTypes.Final)]
    public void KnownType_ShouldBeChosenFromList(string type, string expectedChoice)
    {
        var round = CreateRound(type);

        Assert.That(round.TypeChoice, Is.EqualTo(expectedChoice));
        Assert.That(round.IsSpecialType, Is.False);
        Assert.That(round.SpecialTypeName, Is.Empty);
    }

    [Test]
    public void UnknownTypeFromPackage_ShouldBeShownAsSpecial()
    {
        var round = CreateRound("blitz");

        Assert.That(round.TypeChoice, Is.EqualTo(RoundViewModel.SpecialTypeChoice));
        Assert.That(round.IsSpecialType, Is.True);
        Assert.That(round.SpecialTypeName, Is.EqualTo("blitz"));
    }

    [Test]
    public void ChoosingSpecial_ShouldKeepTypeUntilNameIsEntered()
    {
        var round = CreateRound(RoundTypes.Standart);

        round.TypeChoice = RoundViewModel.SpecialTypeChoice;

        Assert.That(round.IsSpecialType, Is.True);
        Assert.That(round.Model.Type, Is.EqualTo(RoundTypes.Standart));

        round.SpecialTypeName = "  blitz ";

        Assert.That(round.Model.Type, Is.EqualTo("blitz"));
        Assert.That(round.TypeChoice, Is.EqualTo(RoundViewModel.SpecialTypeChoice));
    }

    [Test]
    public void EmptySpecialName_ShouldNotChangeType()
    {
        var round = CreateRound("blitz");

        round.SpecialTypeName = "   ";

        Assert.That(round.Model.Type, Is.EqualTo("blitz"));
    }

    [Test]
    public void ChoosingKnownTypeAfterSpecial_ShouldWriteIt()
    {
        var round = CreateRound("blitz");

        round.TypeChoice = RoundTypes.Final;

        Assert.That(round.Model.Type, Is.EqualTo(RoundTypes.Final));
        Assert.That(round.IsSpecialType, Is.False);
    }

    [Test]
    public void SpecialType_Undo_ShouldRestorePreviousType()
    {
        var document = SIDocument.Create("Test Package", "Test Author");
        document.Package.Rounds.Add(new Round { Name = "Round 1", Type = RoundTypes.Standart });
        var qDocument = _documentFactory.CreateViewModelFor(document, "Test Package");
        var round = qDocument.Package.Rounds[0];

        round.TypeChoice = RoundViewModel.SpecialTypeChoice;
        round.SpecialTypeName = "blitz";
        qDocument.OperationsManager.Undo.Execute(null);

        Assert.That(round.Model.Type, Is.EqualTo(RoundTypes.Standart));
        Assert.That(round.TypeChoice, Is.EqualTo(RoundTypes.Standart));
        Assert.That(round.IsSpecialType, Is.False);
    }

    private static RoundViewModel CreateRound(string type) => new(new Round { Name = "Round", Type = type });
}
