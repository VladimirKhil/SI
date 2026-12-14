using NSubstitute;
using NUnit.Framework;
using SICore.Contracts;
using SICore.Models;
using SICore.Network.Clients;
using SIData;
using SIEngine;
using SIEngine.Core;
using SIEngine.Rules;
using SIPackages;
using SIPackages.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Utils.Timers;

namespace SICore.Tests;

[TestFixture]
public sealed class BackDuringAppellationTests
{
    [TestCase(Tasks.QuestionPostInfo, false, false)]
    [TestCase(Tasks.QuestionPostInfo, true, false)]
    [TestCase(Tasks.AskToSelectQuestion, false, false)]
    [TestCase(Tasks.AskToSelectQuestion, true, false)]
    [TestCase(Tasks.QuestionPostInfo, false, true)]
    [TestCase(Tasks.QuestionPostInfo, true, true)]
    public void Back_AbandonsAppellationAndRestoresQuestion(Tasks interruptedTask, bool paused, bool lastQuestion)
    {
        using var fixture = new Fixture(lastQuestion);
        fixture.FinishQuestion();
        fixture.StartAppellation(interruptedTask, paused);

        fixture.MoveBack(Tasks.WaitAppellationDecision);

        Assert.Multiple(() =>
        {
            Assert.That(fixture.Engine.Stage, Is.EqualTo(SIEngine.GameStage.SelectingQuestion));
            fixture.PlayHandler.DidNotReceive().OnQuestionAborted();
            fixture.PlayHandler.Received(1).OnQuestionRestored(0, 0, 100);
            Assert.That(fixture.SelectionCount, Is.EqualTo(2));
            Assert.That(fixture.Runner.OldTasks, Is.Empty);
            Assert.That(fixture.AppellationState, Is.EqualTo(AppellationState.None));
            Assert.That(fixture.PendingAppellations, Is.Empty);
            Assert.That(fixture.State.Decision, Is.EqualTo(DecisionType.None));
            Assert.That(fixture.State.AppelaerIndex, Is.EqualTo(-1));
            Assert.That(fixture.State.AppellationAwaitedVoteCount, Is.Zero);
            Assert.That(fixture.VotePending, Is.False);
            Assert.That(fixture.State.Players[0].Sum, Is.EqualTo(250));
            Assert.That(fixture.Messages.Count(message => message == Messages.Cancel), Is.EqualTo(1));
            Assert.That(fixture.Messages.Count(message => message == $"{Messages.Appellation}\n-"), Is.EqualTo(1));
            Assert.That(fixture.Messages, Does.Not.Contain(Messages.QuestionEnd));
        });
        fixture.Host.DidNotReceive().SendError(Arg.Any<Exception>(), Arg.Any<bool>());

        fixture.SelectQuestion();
        Assert.That(fixture.Engine.Stage, Is.EqualTo(SIEngine.GameStage.QuestionType));
        Assert.That(fixture.State.Players[0].Sum, Is.EqualTo(250));
    }

    [Test]
    public void Back_FromPendingQuestionWithoutAppellation_DoesNotSendQuestionEnd()
    {
        using var fixture = new Fixture();
        fixture.FinishQuestion();

        fixture.MoveBack(Tasks.QuestionPostInfo);

        Assert.That(fixture.Messages, Does.Not.Contain(Messages.QuestionEnd));
        Assert.That(fixture.Messages.Any(message => message.StartsWith(Messages.Appellation)), Is.False);
        fixture.PlayHandler.Received(1).OnQuestionRestored(0, 0, 100);
    }

    [TestCase(StopReason.Appellation, false)]
    [TestCase(StopReason.Decision, false)]
    [TestCase(StopReason.Appellation, true)]
    [TestCase(StopReason.Decision, true)]
    public void Back_OverridesPendingAppellationStop(StopReason pendingReason, bool lastQuestion)
    {
        using var fixture = new Fixture(lastQuestion);
        fixture.FinishQuestion();
        fixture.StartAppellation(Tasks.QuestionPostInfo, false);

        Assert.That(fixture.RequestMove(MoveDirections.Back, pendingReason), Is.True);
        fixture.RunTask(Tasks.WaitAppellationDecision);

        Assert.That(fixture.Runner.OldTasks, Is.Empty);
        Assert.That(fixture.AppellationState, Is.EqualTo(AppellationState.None));
        fixture.PlayHandler.DidNotReceive().OnQuestionAborted();
        fixture.PlayHandler.Received(1).OnQuestionRestored(0, 0, 100);
    }

    [Test]
    public void Back_OverridesAppellationBeforeTaskIsSaved()
    {
        using var fixture = new Fixture();
        fixture.FinishQuestion();
        fixture.StartAppellation(Tasks.QuestionPostInfo, false);
        fixture.Runner.ClearOldTasks();

        Assert.That(fixture.RequestMove(MoveDirections.Back, StopReason.Appellation), Is.True);
        fixture.RunTask(Tasks.QuestionPostInfo);

        Assert.That(fixture.Runner.OldTasks, Is.Empty);
        Assert.That(fixture.AppellationState, Is.EqualTo(AppellationState.None));
        Assert.That(fixture.Messages, Does.Not.Contain(Messages.QuestionEnd));
        fixture.PlayHandler.DidNotReceive().OnQuestionAborted();
        fixture.PlayHandler.Received(1).OnQuestionRestored(0, 0, 100);
        fixture.Host.DidNotReceive().SendError(Arg.Any<Exception>(), Arg.Any<bool>());
    }

    [Test]
    public void Next_DoesNotOverridePendingAppellationDecision()
    {
        using var fixture = new Fixture();
        fixture.FinishQuestion();
        fixture.StartAppellation(Tasks.QuestionPostInfo, false);

        Assert.That(fixture.RequestMove(MoveDirections.Next, StopReason.Decision), Is.False);
        Assert.That(fixture.Runner.OldTasks.Single().Item1, Is.EqualTo(Tasks.QuestionPostInfo));
        Assert.That(fixture.AppellationState, Is.EqualTo(AppellationState.Collecting));
    }

    [Test]
    public void Back_DoesNotOverridePendingAnswerValidation()
    {
        using var fixture = new Fixture();
        fixture.StartQuestion();
        fixture.State.Decision = DecisionType.AnswerValidating;

        Assert.That(fixture.RequestMove(MoveDirections.Back, StopReason.Decision), Is.False);
        Assert.That(fixture.State.Decision, Is.EqualTo(DecisionType.AnswerValidating));
    }

    [Test]
    public void AppellationCompletionWithoutBack_ResumesSavedTask()
    {
        using var fixture = new Fixture();
        fixture.FinishQuestion();
        fixture.StartAppellation(Tasks.QuestionPostInfo, true);
        fixture.State.AppelaerIndex = -1;

        fixture.Controller.ExecuteTask(Tasks.CheckAppellation, 0);

        Assert.That(fixture.Runner.OldTasks, Is.Empty);
        Assert.That(fixture.Runner.CurrentTask, Is.EqualTo(Tasks.QuestionPostInfo));
        Assert.That(fixture.Messages.Count(message => message == $"{Messages.Appellation}\n-"), Is.EqualTo(1));
        Assert.That(fixture.Messages.Any(message => message == Messages.QuestionEnd), Is.False);
        fixture.Host.DidNotReceive().SendError(Arg.Any<Exception>(), Arg.Any<bool>());
    }

    [Test]
    public void Back_AbortsActiveQuestionAndSchedulesContinuation()
    {
        using var fixture = new Fixture();
        fixture.StartQuestion();

        fixture.MoveBack(Tasks.MoveNext);

        fixture.PlayHandler.Received(1).OnQuestionAborted();
        fixture.PlayHandler.Received(1).OnQuestionRestored(0, 0, 100);
        Assert.That(fixture.Messages.Count(message => message == Messages.QuestionEnd), Is.EqualTo(1));
        Assert.That(fixture.Runner.CurrentTask, Is.EqualTo(Tasks.MoveNext));
        Assert.That(fixture.SelectionCount, Is.EqualTo(1));
        fixture.Host.DidNotReceive().SendError(Arg.Any<Exception>(), Arg.Any<bool>());
    }

    [Test]
    public void BackWithinQuestion_DoesNotAbortQuestion()
    {
        using var fixture = new Fixture();
        fixture.StartQuestion();
        fixture.QuestionEngine.CanMoveBack.Returns(true);
        fixture.QuestionEngine.MoveBack().Returns(true);

        fixture.MoveBack(Tasks.MoveNext);

        fixture.QuestionEngine.Received(1).MoveBack();
        fixture.PlayHandler.DidNotReceive().OnQuestionAborted();
        Assert.That(fixture.Messages, Does.Not.Contain(Messages.QuestionEnd));
        Assert.That(fixture.Engine.Stage, Is.EqualTo(SIEngine.GameStage.Question));
        fixture.Host.DidNotReceive().SendError(Arg.Any<Exception>(), Arg.Any<bool>());
    }

    [TestCase(false)]
    [TestCase(true)]
    public void BackDuringActiveQuestion_CancelsCollectedAppellation(bool rewindContent)
    {
        using var fixture = new Fixture();
        fixture.StartQuestion();
        fixture.CollectAppellation();
        fixture.QuestionEngine.CanMoveBack.Returns(rewindContent);
        fixture.QuestionEngine.MoveBack().Returns(true);

        fixture.MoveBack(Tasks.MoveNext);

        Assert.That(fixture.AppellationState, Is.EqualTo(AppellationState.None));
        Assert.That(fixture.PendingAppellations, Is.Empty);
        Assert.That(fixture.Messages.Count(message => message == $"{Messages.Appellation}\n-"), Is.EqualTo(1));
        Assert.That(fixture.Messages.Count(message => message == Messages.QuestionEnd), Is.EqualTo(rewindContent ? 0 : 1));
        Assert.That(fixture.State.Players[0].Sum, Is.EqualTo(250));
        fixture.Host.DidNotReceive().SendError(Arg.Any<Exception>(), Arg.Any<bool>());
    }

    [Test]
    public void UnavailableBack_DoesNotCancelAppellation()
    {
        using var fixture = new Fixture();
        fixture.StartAppellation(Tasks.QuestionPostInfo, false);

        fixture.MoveBack(Tasks.NoTask);

        Assert.That(fixture.Runner.OldTasks.Single().Item1, Is.EqualTo(Tasks.QuestionPostInfo));
        Assert.That(fixture.AppellationState, Is.EqualTo(AppellationState.Collecting));
        Assert.That(fixture.Messages, Is.Empty);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Client _client = new("game");
        private readonly object _questionPlay;
        private readonly bool _lastQuestion;
        private Action<int, int> _selectQuestion;

        public IGameHost Host { get; } = Substitute.For<IGameHost>();
        public ISIEnginePlayHandler PlayHandler { get; } = Substitute.For<ISIEnginePlayHandler>();
        public IQuestionEngine QuestionEngine { get; } = Substitute.For<IQuestionEngine>();
        public GameState State { get; }
        public GameEngine Engine { get; }
        public GameController Controller { get; }
        public TaskRunner<Tasks> Runner { get; }
        public List<string> Messages { get; } = new();
        public int SelectionCount { get; private set; }

        public AppellationState AppellationState =>
            (AppellationState)_questionPlay.GetType().GetProperty("AppellationState").GetValue(_questionPlay);

        public bool VotePending => (bool)typeof(GamePlayerAccount)
            .GetProperty("AppellationFlag", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(State.Players[0]);

        public List<(string, bool)> PendingAppellations => (List<(string, bool)>)_questionPlay.GetType()
            .GetProperty("Appellations", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_questionPlay);

        public Fixture(bool lastQuestion = false)
        {
            _lastQuestion = lastQuestion;
            var document = SIDocument.Create("Package", "Author");
            var round = new Round { Name = "Round", Type = RoundTypes.Standart };
            var theme = new Theme { Name = "Theme" };
            theme.Questions.Add(new Question { Price = 100 });

            if (!lastQuestion)
            {
                theme.Questions.Add(new Question { Price = 200 });
            }

            round.Themes.Add(theme);
            document.Package.Rounds.Add(round);

            QuestionEngine.PlayNext().Returns(false);
            var factory = Substitute.For<IQuestionEngineFactory>();
            factory.CreateEngine(Arg.Any<Question>(), Arg.Any<QuestionEngineOptions>()).Returns(QuestionEngine);

            PlayHandler.When(handler => handler.AskForQuestionSelection(
                Arg.Any<IReadOnlyCollection<(int, int)>>(), Arg.Any<Action<int, int>>()))
                .Do(call =>
                {
                    SelectionCount++;
                    _selectQuestion = call.Arg<Action<int, int>>();
                });

            Engine = new GameEngine(document, WellKnownGameRules.Classic, () => new EngineOptions(), PlayHandler, factory);
            State = new GameState(Host, new GamePersonAccount(new Account { Name = "Host" }), null, "en-US",
                new SI.Contracts.RoomSettings { Showman = new SI.Contracts.Models.Account() },
                new SI.Contracts.TimeSettings(), new SI.Contracts.RulesSettings(), null);
            State.Players.Add(new GamePlayerAccount(new Account { Name = "Player" }) { Sum = 250 });
            var fileShare = Substitute.For<IFileShare>();
            _client.SendingMessage += (_, message) => Messages.Add(message.Text);
            Controller = new GameController(State, new GameActions(_client, State, fileShare), Engine,
                Substitute.For<ILocalizer>(), fileShare, null);
            PlayHandler.When(handler => handler.OnQuestionAborted()).Do(_ =>
                typeof(GameController).GetMethod("OnQuestionAborted", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(Controller, null));
            Runner = (TaskRunner<Tasks>)typeof(GameController).GetField("_taskRunner", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(Controller);
            _questionPlay = typeof(GameState).GetProperty("QuestionPlay", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(State);
        }

        public void StartQuestion()
        {
            for (var i = 0; i < 5; i++)
            {
                Engine.MoveNext();
            }

            Assert.That(_selectQuestion, Is.Not.Null);
            SelectQuestion();
            Engine.MoveNext();
            Assert.That(Engine.Stage, Is.EqualTo(SIEngine.GameStage.Question));
        }

        public void FinishQuestion()
        {
            StartQuestion();
            Engine.MoveNext();
            Assert.That(Engine.Stage, Is.EqualTo(_lastQuestion ? SIEngine.GameStage.EndRound : SIEngine.GameStage.SelectingQuestion));
            Assert.That(Engine.CanMoveBack, Is.True);
        }

        public void SelectQuestion() => _selectQuestion(0, 0);

        public void CollectAppellation()
        {
            _questionPlay.GetType().GetProperty("AppellationState").SetValue(_questionPlay, AppellationState.Collecting);
            PendingAppellations.Add(("Player", true));
        }

        public void StartAppellation(Tasks interruptedTask, bool paused)
        {
            _questionPlay.GetType().GetProperty("AppellationState").SetValue(_questionPlay, AppellationState.Collecting);
            PendingAppellations.Add(("Player", true));
            _questionPlay.GetType().GetProperty("AppellationIndex", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(_questionPlay, 1);
            State.Decision = DecisionType.Appellation;
            State.AppelaerIndex = 0;
            State.AppellationAwaitedVoteCount = 1;
            typeof(GamePlayerAccount).GetProperty("AppellationFlag", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(State.Players[0], true);
            Runner.PauseExecution(interruptedTask, 0, 10);

            if (paused)
            {
                Runner.PauseExecution(Tasks.WaitAppellationDecision, 0, 10);
                Runner.ResumeExecution(runTimer: false);
            }
        }

        public void MoveBack(Tasks currentTask)
        {
            State.MoveDirection = MoveDirections.Back;
            typeof(GameController).GetField("_stopReason", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(Controller, StopReason.Move);
            RunTask(currentTask);
        }

        public void RunTask(Tasks task)
        {
            Runner.ScheduleExecution(task, 1, runTimer: false);
            Controller.ExecuteTask(task, 0);
        }

        public bool RequestMove(MoveDirections direction, StopReason pendingReason)
        {
            State.MoveDirection = direction;
            typeof(GameController).GetField("_stopReason", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(Controller, pendingReason);
            return (bool)typeof(GameController).GetMethod("Stop", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(Controller, new object[] { StopReason.Move });
        }

        public void Dispose()
        {
            Controller.Dispose();
            _client.Dispose();
        }
    }
}
