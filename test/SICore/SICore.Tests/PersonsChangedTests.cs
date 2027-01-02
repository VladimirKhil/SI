using NSubstitute;
using NUnit.Framework;
using SI.Contracts;
using SICore.Contracts;
using SICore.Models;
using SICore.Network;
using SICore.Network.Clients;
using SICore.Network.Servers;
using SIData;
using SIPackages;
using SIPackages.Core;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SICore.Tests;

[TestFixture]
public sealed class PersonsChangedTests
{
    private const string HostName = "Host";

    [Test]
    public async Task Join_ReportsPlaceAndSnapshot_ViewersAreIgnored()
    {
        var (_, game) = CreateGame();
        var changes = Channel.CreateUnbounded<PersonsChange>();
        game.PersonsChanged += (_, change) => changes.Writer.TryWrite(change);

        game.Authenticate("Viewer", false, GameRole.Viewer, null);
        game.Authenticate("A", false, GameRole.Player, null);

        var change = await changes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(change.Kind, Is.EqualTo(PersonsChangeKind.Joined));
        Assert.That(change.Places, Is.EqualTo(new[] { new PersonPlaceChange(GameRole.Player, 0, Constants.FreePlace, "A") }));
        Assert.That(change.Persons.Select(p => p.Name), Is.EqualTo(new[] { Constants.FreePlace, "A", Constants.FreePlace }));
        Assert.That(changes.Reader.TryRead(out _), Is.False);
    }

    [Test]
    public async Task Handler_IsCalledOutsideOfGameLock()
    {
        var (_, game) = CreateGame();
        var result = new TaskCompletionSource<AuthenticationResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        game.PersonsChanged += (_, _) =>
        {
            result.TrySetResult(game.Authenticate("Viewer", false, GameRole.Viewer, null));
        };

        game.Authenticate("A", false, GameRole.Player, null);

        Assert.That(await result.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(AuthenticationResult.Ok));
    }

    [Test]
    public async Task SlowHandler_DoesNotBlockChanges_AndEventsStayOrdered()
    {
        var (_, game) = CreateGame();
        using var release = new ManualResetEventSlim();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = Channel.CreateUnbounded<PersonsChange>();
        game.PersonsChanged += (_, change) =>
        {
            if (change.Places[0].NewName == "A")
            {
                firstStarted.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            }

            received.Writer.TryWrite(change);
        };

        try
        {
            var firstAuthentication = Task.Run(() => game.Authenticate("A", false, GameRole.Player, null));
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(await firstAuthentication.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(AuthenticationResult.Ok));
            Assert.That(await Task.Run(() => game.Authenticate("B", false, GameRole.Player, null))
                .WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(AuthenticationResult.Ok));
        }
        finally
        {
            release.Set();
        }

        var first = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var second = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(first.Places[0].NewName, Is.EqualTo("A"));
        Assert.That(second.Places[0].NewName, Is.EqualTo("B"));
        Assert.That(first.Persons[2].Name, Is.EqualTo(Constants.FreePlace));
        Assert.That(second.Persons[2].Name, Is.EqualTo("B"));
    }

    [Test]
    public async Task HostCommands_ReportSwapAndFreedPlace()
    {
        var (node, game) = CreateGame();

        var host = new Client(HostName);
        host.ConnectTo(node);
        await AuthenticateAsync(game, HostName, GameRole.Showman);
        await AuthenticateAsync(game, "A", GameRole.Player);

        var swap = await SendAsync(game, host, Messages.Config, MessageParams.Config_Set, Constants.Player, "0", HostName);

        Assert.That(swap.Kind, Is.EqualTo(PersonsChangeKind.Replaced));
        Assert.That(swap.Places, Is.EqualTo(new[]
        {
            new PersonPlaceChange(GameRole.Player, 0, "A", HostName),
            new PersonPlaceChange(GameRole.Showman, -1, HostName, "A")
        }));

        var freed = await SendAsync(game, host, Messages.Config, MessageParams.Config_Free, Constants.Player, "0");

        Assert.That(freed.Kind, Is.EqualTo(PersonsChangeKind.Freed));
        Assert.That(freed.Places, Is.EqualTo(new[] { new PersonPlaceChange(GameRole.Player, 0, HostName, Constants.FreePlace) }));
    }

    [Test]
    public async Task Disconnect_ReportsPlayerAndError_ButNotViewer()
    {
        var (_, game) = CreateGame();
        await AuthenticateAsync(game, "A", GameRole.Player);
        Assert.That(game.Authenticate("Viewer", false, GameRole.Viewer, null), Is.EqualTo(AuthenticationResult.Ok));

        var changes = Channel.CreateUnbounded<PersonsChange>();
        game.PersonsChanged += (_, change) => changes.Writer.TryWrite(change);

        await game.OnMessageReceivedAsync(new Message(
            string.Join(Message.ArgsSeparator, SystemMessages.Disconnect, "Viewer", "-"), "", NetworkConstants.GameName));
        await game.OnMessageReceivedAsync(new Message(
            string.Join(Message.ArgsSeparator, SystemMessages.Disconnect, "A", "+"), "", NetworkConstants.GameName));

        var change = await changes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(change.Kind, Is.EqualTo(PersonsChangeKind.Disconnected));
        Assert.That(change.WithError, Is.True);
        Assert.That(change.Places, Is.EqualTo(new[] { new PersonPlaceChange(GameRole.Player, 0, "A", Constants.FreePlace) }));
        Assert.That(change.Persons[1].IsOnline, Is.False);
        Assert.That(changes.Reader.TryRead(out _), Is.False);
    }

    private static async Task AuthenticateAsync(Game game, string name, GameRole role)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(Game _, PersonsChange change) => result.TrySetResult();
        game.PersonsChanged += OnChanged;
        try
        {
            Assert.That(game.Authenticate(name, false, role, null), Is.EqualTo(AuthenticationResult.Ok));
            await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            game.PersonsChanged -= OnChanged;
        }
    }

    private static async Task<PersonsChange> SendAsync(Game game, Client sender, params object[] args)
    {
        var result = new TaskCompletionSource<PersonsChange>();
        void OnChanged(Game _, PersonsChange change) => result.TrySetResult(change);

        game.PersonsChanged += OnChanged;

        try
        {
            sender.SendMessage(string.Join(Message.ArgsSeparator, args), receiver: NetworkConstants.GameName);
            return await result.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            game.PersonsChanged -= OnChanged;
        }
    }

    private static (PrimaryNode, Game) CreateGame()
    {
        var node = new PrimaryNode(new Network.Configuration.NodeConfiguration());

        var document = SIDocument.Create("Test Package", "Test Author");
        var round = new Round { Name = "Round 1", Type = RoundTypes.Standart };
        document.Package.Rounds.Add(round);

        SI.Contracts.Models.Account FreePlace() =>
            new() { Type = SI.Contracts.Models.AccountType.Human, Name = Constants.FreePlace };

        var game = GameRunner.CreateGame(
            node,
            new RoomSettings { HostName = HostName, Showman = FreePlace(), Players = [FreePlace(), FreePlace()] },
            new SI.Contracts.TimeSettings(),
            new RulesSettings(),
            "en-US",
            document,
            Substitute.For<IGameHost>(),
            Substitute.For<IFileShare>(),
            Array.Empty<ComputerAccount>(),
            Array.Empty<ComputerAccount>(),
            Array.Empty<ComputerAccount>(),
            Substitute.For<IAvatarHelper>(),
            null,
            null);

        game.Run();

        return (node, game);
    }
}
