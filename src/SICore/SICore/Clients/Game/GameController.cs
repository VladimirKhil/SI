using Notions;
using SICore.Clients;
using SICore.Clients.Game;
using SICore.Clients.Game.Plugins.Stakes;
using SICore.Clients.Other;
using SICore.Contracts;
using SICore.Extensions;
using SICore.Helpers;
using SICore.Models;
using SICore.Results;
using SIData;
using SIEngine.Rules;
using SIPackages;
using SIPackages.Core;
using SIPackages.Models;
using SIUI.Model;
using System.Text;
using Utils.Timers;
using R = SICore.Properties.Resources;

namespace SICore;

// TODO: split this class into aspect classes

/// <summary>
/// Executes SIGame controller implemented as a state machine.
/// </summary>
public sealed class GameController : ITaskRunHandler<Tasks>, IDisposable
{
    private const int MaxAnswerLength = 350;

    private const int DefaultAudioVideoTime = 1200; // maximum audio/video duration (120 s)

    private const int DefaultMediaTime = 50;

    /// <summary>
    /// Maximum number of oversized media notifications.
    /// </summary>
    public const int MaxMediaNotifications = 15;

    /// <summary>
    /// Frequency of partial prints per second.
    /// </summary>
    private const double PartialPrintFrequencyPerSecond = 0.5;

    /// <summary>
    /// Selects the answering player among button pressers
    /// </summary>
    private readonly AnswererRandomizer _answererRandomizer;

    /// <summary>
    /// Execution completion;
    /// </summary>
    private Action? _completion;

    /// <summary>
    /// Execution continuation.
    /// </summary>
    private Action? _continuation;

    internal void SetContinuation(Action continuation) => _continuation = continuation;

    internal void ClearContinuation() => _continuation = null;

    /// <summary>
    /// Minimum price in round.
    /// </summary>
    private int _minRoundPrice = 1;

    /// <summary>
    /// Maximum price in round.
    /// </summary>
    private int _maxRoundPrice = 1;

    public object? UserState { get; set; }

    private readonly GameActions _actions;

    private readonly ILocalizer LO; // TODO: localization must be removed from SICore

    internal event Action? AutoGame;

    private readonly HistoryLog _tasksHistory = new();

    public SIEngine.GameEngine Engine { get; } // TODO: remove dependency on GameEngine

    public event Action<GameController, GameStages, string, int, int>? StageChanged;

    public event Action<string, int, int>? AdShown;

    private bool ValidateAfterRightAnswer => _state.QuestionPlay.ValidateAfterRightAnswer || _state.Rules.GameMode == SI.Contracts.GameMode.Quiz;

    internal void OnStageChanged(
        GameStages stage,
        string stageName,
        int progressCurrent = 0,
        int progressTotal = 0) => StageChanged?.Invoke(this, stage, stageName, progressCurrent, progressTotal);

    internal void OnAdShown(int adId) =>
        AdShown?.Invoke(LO.Culture.TwoLetterISOLanguageName, adId, _state.AllPersons.Values.Count(p => p.IsHuman));

    private readonly IFileShare _fileShare;
    private readonly TaskRunner<Tasks> _taskRunner;

    private StopReason _stopReason = StopReason.None;

    internal StopReason StopReason => _stopReason;

    private int _leftTime;

    internal TaskRunner<Tasks> Runner => _taskRunner;

    internal IPinHelper? PinHelper { get; }

    internal StakesPlugin Stakes { get; }

    private readonly GameState _state;

    public GameController(
        GameState state,
        GameActions actions,
        SIEngine.GameEngine engine,
        ILocalizer localizer,
        IFileShare fileShare,
        IPinHelper? pinHelper)
    {
        _state = state;
        _actions = actions;
        Engine = engine;
        LO = localizer;
        _fileShare = fileShare;
        _taskRunner = new(this);
        PinHelper = pinHelper;
        Stakes = new StakesPlugin(state);
        _answererRandomizer = new AnswererRandomizer(Math.Max(1, state.Players.Count));
    }

    internal void Run()
    {
        _state.PackageDoc = Engine.Document;

        _state.GameResultInfo.Name = _state.GameName;
        _state.GameResultInfo.PackageName = Engine.PackageName;
        _state.GameResultInfo.PackageAuthors = Engine.Document.Package.Info.Authors.ToArray();
        _state.GameResultInfo.PackageAuthorsContacts = Engine.Document.Package.ContactUri;

        if (_state.RoomSettings.IsAutomatic)
        {
            // The game should be started automatically
            ScheduleExecution(Tasks.AutoGame, Constants.AutomaticGameStartDuration);
            _state.TimerStartTime[2] = DateTime.UtcNow;

            _actions.InformTimerGameStart(Constants.AutomaticGameStartDuration);
        }
    }

    internal void OnFinalRoundSkip()
    {
        _actions.ShowmanReplicNew(MessageCode.RoundSkippedNoPlayers);
        ScheduleExecution(Tasks.MoveNext, 15 + Random.Shared.Next(10), 1);
    }

    internal void OnContentScreenHtml(ContentItem contentItem)
    {
        _state.IsPartial = false;
        var globalUri = ShareMedia(contentItem);

        var defaultTime = DefaultMediaTime;

        if (globalUri != null)
        {
            _state.QuestionPlay.MediaContentCompletions[(contentItem.Type, globalUri)] = new Completion(_state.ActiveHumanMainPersonNames);
            _completion = ClearMediaContent;
            defaultTime = DefaultAudioVideoTime;
        }

        var (contentTime, isDefault) = GetContentItemDuration(contentItem, defaultTime);

        _state.AtomTime = contentTime;
        _state.AtomStart = DateTime.UtcNow;
        _state.IsPlayingMedia = true;
        _state.IsPlayingMediaPaused = false;
        _state.QuestionPlay.CollectMediaCompletions = isDefault;

        ScheduleExecution(Tasks.MoveNext, contentTime);

        _state.TimeThinking = 0.0;
    }

    internal bool ProcessNextAppellationRequest(bool stop)
    {
        var (appellationSource, isAppellationForRightAnswer) =
            _state.QuestionPlay.Appellations[_state.QuestionPlay.AppellationIndex++];

        _state.AppellationCallerIndex = -1;
        _state.AppelaerIndex = -1;

        if (isAppellationForRightAnswer)
        {
            for (var i = 0; i < _state.Players.Count; i++)
            {
                if (_state.Players[i].Name == appellationSource)
                {
                    for (var j = 0; j < _state.QuestionHistory.Count; j++)
                    {
                        var index = _state.QuestionHistory[j].PlayerIndex;

                        if (index == i)
                        {
                            if (!_state.QuestionHistory[j].IsRight)
                            {
                                _state.AppelaerIndex = index;
                            }

                            break;
                        }
                    }

                    break;
                }
            }
        }
        else
        {
            if (_state.Players.Count(p => p.IsConnected) <= 3)
            {
                // If there are 2 or 3 players, there are already 2 positive votes for the answer
                // from answered player and showman. And only 1 or 2 votes left.
                // So there is no chance to win a vote against the answer
                _actions.SendMessageToWithArgs(appellationSource, Messages.UserError, ErrorCode.AppellationFailedTooFewPlayers);
                return false;
            }

            for (var i = 0; i < _state.Players.Count; i++)
            {
                if (_state.Players[i].Name == appellationSource)
                {
                    _state.AppellationCallerIndex = i;
                    break;
                }
            }

            if (_state.AppellationCallerIndex == -1)
            {
                // Only players can appellate
                return false;
            }

            // Last person has right answer and is responsible for appellation
            var count = _state.QuestionHistory.Count;

            if (count > 0 && _state.QuestionHistory[count - 1].IsRight)
            {
                _state.AppelaerIndex = _state.QuestionHistory[count - 1].PlayerIndex;
            }
        }

        if (_state.AppelaerIndex != -1)
        {
            // Appellation started
            if (stop)
            {
                _state.QuestionPlay.AppellationState = AppellationState.Collecting; // To query other appellations
                Stop(StopReason.Appellation);
            }

            return true;
        }

        return false;
    }

    private void PostprocessQuestion(int taskTime = 1)
    {
        _tasksHistory.AddLogEntry("Engine_QuestionPostInfo: Appellation activated");

        _state.QuestionPlay.AppellationState = _state.Rules.UseAppellations ? AppellationState.Processing : AppellationState.None;
        _state.IsPlayingMedia = false;

        _state.InformStages &= ~(InformStages.Question | InformStages.Layout | InformStages.ContentShape);

        ScheduleExecution(Tasks.QuestionPostInfo, taskTime, force: true);

        if (_state.QuestionPlay.AppellationState != AppellationState.None && _state.QuestionPlay.Appellations.Any())
        {
            ProcessNextAppellationRequest(true);
        }
    }

    internal void OnPackage(Package package)
    {
        _state.Package = package;

        _state.Rounds = _state.Package.Rounds
            .Select((round, index) => new RoundInfo { Index = index, Name = round.Name })
            .ToArray();

        _actions.SendMessage(string.Join(Message.ArgsSeparator, Messages.PackageId, package.ID)); // TODO: REMOVE (replaced by PACKAGE_INFO message)
        _actions.InformRoundsNames();

        _state.InformStages |= InformStages.RoundNames;

        OnPackage(package, 1);
    }

    internal void OnGameThemes(IEnumerable<string> gameThemes)
    {
        var msg = new MessageBuilder(Messages.GameThemes).AddRange(gameThemes);
        _actions.SendVisualMessage(msg);
        _ = gameThemes.TryGetNonEnumeratedCount(out var count);
        ScheduleExecution(Tasks.MoveNext, Math.Max(40, 10 + 10 * count));
    }

    internal void OnRoundStart(Round round, QuestionSelectionStrategyType strategyType)
    {
        _state.Round = round;
        _state.CanMarkQuestion = false;
        _state.AnswererIndex = -1;
        _state.QuestionPlay.Clear();
        _state.ThemeDeleters = null;
        _state.RoundStrategy = strategyType;
        _state.QuestionCounter = 0;

        OnRound(round, 1);
        SetRoundPrices(round);
        RunRoundTimer();
    }

    private void SetRoundPrices(Round round)
    {
        _minRoundPrice = -1;
        _maxRoundPrice = 1;

        foreach (var theme in round.Themes)
        {
            foreach (var quest in theme.Questions)
            {
                var price = quest.Price;

                if (price > 0 && (price < _minRoundPrice || _minRoundPrice == -1))
                {
                    _minRoundPrice = price;
                }

                if (price > _maxRoundPrice)
                {
                    _maxRoundPrice = price;
                }
            }
        }

        _minRoundPrice = Math.Max(1, _minRoundPrice);
        _state.StakeStep = (int)Math.Pow(10, Math.Floor(Math.Log10(_minRoundPrice))); // Maximum power of 10 <= _minRoundPrice
    }

    internal void InitThemes(IEnumerable<Theme> themes, bool willPlayAllThemes, bool isFirstPlay, ThemesPlayMode playMode)
    {
        _state.TInfo.RoundInfo.Clear();

        foreach (var theme in themes)
        {
            _state.TInfo.RoundInfo.Add(new ThemeInfo { Name = theme.Name });
        }

        if (willPlayAllThemes)
        {
            var themesReplic = isFirstPlay
                ? $"{GetRandomString(LO[nameof(R.RoundThemes)])}. {LO[nameof(R.WeWillPlayAllOfThem)]}"
                : LO[nameof(R.LetsPlayNextTheme)];

            _actions.ShowmanReplic(themesReplic);
            _actions.ShowmanReplicNew(isFirstPlay ? MessageCode.AllThemesWillBePlayed : MessageCode.PlayingNextTheme);
        }

        _state.TableInformStageLock.WithLock(() =>
        {
            _actions.InformRoundThemesNames(playMode: playMode);
            _state.ThemeComments = themes.Select(theme => theme.Info.Comments.Text).ToArray();
            _state.InformStages |= InformStages.RoundThemesNames;
            _state.ThemesPlayMode = playMode;
            _state.LastVisualMessage = null;
        },
        5000);
    }

    /// <summary>
    /// Gets count of questions left to play in current round.
    /// </summary>
    internal int GetRoundActiveQuestionsCount() => _state.TInfo.RoundInfo.Sum(theme => theme.Questions.Count(QuestionHelper.IsActive));

    internal void OnQuestion(Question question)
    {
        _state.Question = question;
        _actions.SendVisualMessageWithArgs(Messages.Question, question.Price);

        InitQuestionState(_state.Question);
        ProceedToThemeAndQuestion();
    }

    internal void OnQuestionSelected(int themeIndex, int questionIndex)
    {
        if (_state.Round == null)
        {
            throw new InvalidOperationException("_data.Round == null");
        }

        _actions.SendMessageWithArgs(Messages.Choice, themeIndex, questionIndex);
        _state.InformStages |= InformStages.Question;

        _state.Theme = _state.Round.Themes[themeIndex];
        _state.Question = _state.Theme.Questions[questionIndex];

        _state.TInfo.RoundInfo[themeIndex].Questions[questionIndex].Price = Question.InvalidPrice;

        InitQuestionState(_state.Question);
        ProceedToThemeAndQuestion(20);
    }

    private void ProceedToThemeAndQuestion(int delay = 10, bool force = true) => ScheduleExecution(Tasks.QuestionStartInfo, delay, 1, force);

    private void InitQuestionState(Question question)
    {
        // TODO: move all to question play state
        _state.QuestionCounter++;
        _state.QuestionHistory.Clear();
        _state.PendingAnswererIndex = -1;
        _state.AnswererPressDuration = -1;
        _state.PendingAnswererIndicies.Clear();
        _state.IsQuestionAskPlaying = true;
        _state.IsPlayingMedia = false;
        _state.IsPlayingMediaPaused = false;
        _state.CurPriceRight = _state.CurPriceWrong = question.Price;
        _state.Order = Array.Empty<int>();
        _state.OrderIndex = -1;
        _state.AnswererIndex = -1;
        _state.CanMarkQuestion = false;
        _state.QuestionPlay.Clear();

        var key = _state.QuestionPlay.QuestionKey = $"{Engine.RoundIndex}:{_state.ThemeIndex}:{_state.QuestionIndex}";
        var humanPlayerCount = _state.Players.Where(pa => pa.IsHuman && pa.IsConnected).Count();
        _state.GameResultInfo.IncrementQuestionSeenCount(key, humanPlayerCount);
    }

    private string? GetCurrentQuestionReportText() =>
        _state.Question == null ? null : _state.PackageDoc?.GetQuestionReportText(_state.Question) ?? "";

    internal void OnContentScreenText(string text, bool waitForFinish, TimeSpan duration, bool isLast)
    {
        var contentTime = duration > TimeSpan.Zero ? (int)(duration.TotalMilliseconds / 100) : GetReadingDurationForTextLength(text.Length);

        if (_state.QuestionPlay.IsAnswer || !isLast && duration <= TimeSpan.Zero)
        {
            contentTime += _state.TimeSettings.Reflection * 10;
        }

        _state.AtomTime = contentTime;
        _state.AtomStart = DateTime.UtcNow;
        _state.UseBackgroundAudio = !waitForFinish;

        _state.IsPartial = waitForFinish && IsPartial();

        if (_state.IsPartial)
        {
            _state.Text = text;
            _actions.SendContentShape();
            _state.InformStages |= InformStages.ContentShape;
            _state.InitialPartialTextLength = 0;
            _state.PartialIterationCounter = 0;
            _state.TextLength = 0;
            ScheduleExecution(Tasks.PrintPartial, 1, force: true);
            return;
        }

        var message = string.Join(Message.ArgsSeparator, Messages.Content, ContentPlacements.Screen, 0, ContentTypes.Text, text.EscapeNewLines());
        _actions.SendContent(ContentPlacements.Screen, 0, "", ContentTypes.Text, "", text.EscapeNewLines());

        _state.ComplexVisualState ??= new IReadOnlyList<string>[1];
        _state.ComplexVisualState[0] = new string[] { message };

        _actions.SendMessage(message);

        var nextTime = !waitForFinish ? 1 : contentTime;

        ScheduleExecution(Tasks.MoveNext, nextTime);

        _state.TimeThinking = 0.0;
    }

    /// <summary>
    /// Should the question be displayed partially.
    /// </summary>
    private bool IsPartial() =>
        _state.QuestionPlay.UseButtons
            && !_state.Rules.FalseStart
            && _state.Rules.PartialText
            && !_state.QuestionPlay.IsAnswer;

    internal void OnContentReplicText(string text, bool waitForFinish, TimeSpan duration)
    {
        _state.IsPartial = false;
        // There is no need to send content for now, as we can send replic directly
        //_gameActions.SendMessageWithArgs(Messages.Content, ContentPlacements.Replic, 0, ContentTypes.Text, text.EscapeNewLines());
        _actions.ShowmanReplic(text);

        var atomTime = !waitForFinish ? 1 : (duration > TimeSpan.Zero ? (int)(duration.TotalMilliseconds / 100) : GetReadingDurationForTextLength(text.Length));

        _state.AtomTime = atomTime;
        _state.AtomStart = DateTime.UtcNow;

        ScheduleExecution(Tasks.MoveNext, atomTime);

        _state.TimeThinking = 0.0;
        _state.UseBackgroundAudio = !waitForFinish;
    }

    private (bool success, string? globalUri, string? localUri, string? error) TryShareContent(ContentItem contentItem)
    {
        if (_state.PackageDoc == null || _state.Package == null)
        {
            throw new InvalidOperationException("_data.Package == null; game not running");
        }

        if (!contentItem.IsRef) // External link
        {
            if (_state.Package.HasQualityControl)
            {
                return (false, null, null, LO[nameof(R.ExternalLinksForbidden)]);
            }

            var link = contentItem.Value;

            if (Uri.TryCreate(link, UriKind.Absolute, out _))
            {
                return (true, link, null, null);
            }

            // There is no file in the package and it's name is not a valid absolute uri.
            // So, considering that the file is missing

            return (false, link, null, null);
        }

        if (_state.Package.HasQualityControl)
        {
            var fileExtension = Path.GetExtension(contentItem.Value)?.ToLowerInvariant();

            if (Quality.FileExtensions.TryGetValue(contentItem.Type, out var allowedExtensions) && !allowedExtensions.Contains(fileExtension))
            {
                return (false, null, null, string.Format(LO[nameof(R.InvalidFileExtension)], contentItem.Value, fileExtension));
            }
        }

        var contentType = contentItem.Type;
        var mediaCategory = CollectionNames.TryGetCollectionName(contentType) ?? contentType;
        var media = _state.PackageDoc.TryGetMedia(contentItem);

        if (!media.HasValue || media.Value.Uri == null)
        {
            return (false, $"{mediaCategory}/{contentItem.Value}", null, null);
        }

        var fullUri = media.Value.Uri;
        var fileLength = media.Value.StreamLength;

        if (fileLength.HasValue)
        {
            var (success, error) = CheckFileLength(contentType, fileLength.Value);

            if (!success)
            {
                return (false, null, null, error);
            }
        }

        string globalUri;
        string? localUri;

        if (fullUri.Scheme == "file")
        {
            localUri = fullUri.AbsolutePath;
            var fileName = Path.GetFileName(localUri);
            globalUri = _fileShare.CreateResourceUri(ResourceKind.Package, new Uri($"{mediaCategory}/{fileName}", UriKind.Relative));
        }
        else
        {
            globalUri = fullUri.ToString();
            localUri = null;
        }

        return (true, globalUri, localUri, null);
    }

    private string? ShareMedia(ContentItem contentItem)
    {
        try
        {
            var (success, globalUri, _, error) = TryShareContent(contentItem);

            if (!success || globalUri == null)
            {
                var errorText = error ?? string.Format(LO[nameof(R.MediaNotFound)], globalUri);
                var message = string.Join(Message.ArgsSeparator, Messages.Content, ContentPlacements.Screen, 0, ContentTypes.Text, errorText);
                _actions.SendMessage(message);

                _actions.SendContent(ContentPlacements.Screen, 0, "", ContentTypes.Text, "", errorText);

                _state.ComplexVisualState ??= new IReadOnlyList<string>[1];
                _state.ComplexVisualState[0] = new string[] { message };

                return null;
            }

            _actions.SendVisualMessageWithArgs(
                Messages.Content,
                contentItem.Placement,
                0,
                contentItem.Type,
                globalUri);

            _actions.SendContent(
                contentItem.Placement,
                0,
                "",
                contentItem.Type,
                "",
                globalUri);

            return globalUri;
        }
        catch (Exception exc)
        {
            _state.Host.SendError(exc, true);
            return null;
        }
    }

    private (bool success, string? error) CheckFileLength(string contentType, long fileLength)
    {
        int? maxRecommendedFileLength = contentType == ContentTypes.Image ? _state.Host.MaxImageSizeKb
            : (contentType == ContentTypes.Audio ? _state.Host.MaxAudioSizeKb
            : (contentType == ContentTypes.Video ? _state.Host.MaxVideoSizeKb
            : null));

        if (!maxRecommendedFileLength.HasValue || fileLength <= (long)maxRecommendedFileLength * 1024)
        {
            return (true, null);
        }

        var fileLocation = $"{_state.Theme?.Name}, {_state.Question?.Price}";

        if (_state.Package.HasQualityControl)
        {
            var error = string.Format(LO[nameof(R.OversizedFileForbidden)], R.File, fileLocation, maxRecommendedFileLength);
            return (false, error);
        }

        // Notify users that the media file is too large and could be downloaded slowly
        var errorMessage = string.Format(LO[nameof(R.OversizedFile)], R.File, fileLocation, maxRecommendedFileLength);
        _actions.SendMessageWithArgs(Messages.UserError, ErrorCode.OversizedFile, contentType, maxRecommendedFileLength);

        if (_state.OversizedMediaNotificationsCount < MaxMediaNotifications)
        {
            _state.OversizedMediaNotificationsCount++;

            // Show message on table
            _actions.SendMessageWithArgs(Messages.Atom_Hint, errorMessage);
        }

        return (true, null);
    }

    internal void OnContentScreenImage(ContentItem contentItem)
    {
        _state.IsPartial = false;
        ShareMedia(contentItem);

        // TODO: provide this flag to client as part of the CONTENT message
        var partialImage = _state.Rules.PartialImages && !_state.Rules.FalseStart && _state.QuestionPlay.UseButtons && !_state.QuestionPlay.IsAnswer;

        var renderTime = partialImage ? Math.Max(0, _state.TimeSettings.PartialImage * 10) : 0;

        var (waitTime, _) = GetContentItemDuration(contentItem, _state.TimeSettings.Image * 10);

        var contentTime = renderTime + waitTime;

        _state.AtomTime = contentTime;
        _state.AtomStart = DateTime.UtcNow;

        ScheduleExecution(Tasks.MoveNext, contentTime);

        _state.TimeThinking = 0.0;
        _state.UseBackgroundAudio = !contentItem.WaitForFinish;
    }

    private int GetPointRightAnswerTime() => Math.Max(_state.TimeSettings.Image, _state.TimeSettings.Reflection) * 10;

    private static (int, bool) GetContentItemDuration(ContentItem contentItem, int defaultValue) =>
        contentItem.WaitForFinish
            ? (contentItem.Duration > TimeSpan.Zero ? ((int)(contentItem.Duration.TotalMilliseconds / 100), false) : (defaultValue, true))
            : (1, false);

    private void ClearMediaContent() => _state.QuestionPlay.MediaContentCompletions.Clear();

    internal void OnContentBackgroundAudio(ContentItem contentItem)
    {
        _state.IsPartial = false;
        var globalUri = ShareMedia(contentItem);

        var defaultTime = DefaultMediaTime;

        if (globalUri != null)
        {
            _state.QuestionPlay.MediaContentCompletions[(contentItem.Type, globalUri)] = new Completion(_state.ActiveHumanMainPersonNames);
            _completion = ClearMediaContent;
            defaultTime = DefaultAudioVideoTime;
        }

        var (contentTime, isDefault) = GetContentItemDuration(contentItem, defaultTime);

        _state.AtomTime = contentTime;
        _state.AtomStart = DateTime.UtcNow;
        _state.IsPlayingMedia = true;
        _state.IsPlayingMediaPaused = false;
        _state.QuestionPlay.CollectMediaCompletions = isDefault;

        ScheduleExecution(Tasks.MoveNext, contentTime);

        _state.TimeThinking = 0.0;
    }

    internal void OnContentScreenVideo(ContentItem contentItem)
    {
        _state.IsPartial = false;
        var globalUri = ShareMedia(contentItem);

        var defaultTime = DefaultMediaTime;

        if (globalUri != null)
        {
            _state.QuestionPlay.MediaContentCompletions[(contentItem.Type, globalUri)] = new Completion(_state.ActiveHumanMainPersonNames);
            _completion = ClearMediaContent;
            defaultTime = DefaultAudioVideoTime;
        }

        var (contentTime, isDefault) = GetContentItemDuration(contentItem, defaultTime);

        _state.AtomTime = contentTime;
        _state.AtomStart = DateTime.UtcNow;
        _state.IsPlayingMedia = true;
        _state.IsPlayingMediaPaused = false;
        _state.QuestionPlay.CollectMediaCompletions = isDefault;

        ScheduleExecution(Tasks.MoveNext, contentTime);

        _state.TimeThinking = 0.0;
    }

    // Let's add a random offset so it will be difficult to press the button in advance (before the frame appears)
    internal void AskToPress() => ScheduleExecution(Tasks.AskToTry, 1 + (_state.Rules.Managed ? 0 : Random.Shared.Next(10)), force: true);

    internal void AskDirectAnswer() => ScheduleExecution(Tasks.AskAnswer, 1, force: true);

    internal void OnRoundEnded()
    {
        _state.IsQuestionAskPlaying = false;
        _state.IsPlayingMedia = false;

        _actions.InformSums();
        _actions.SendMessage(Messages.Stop); // Timers STOP

        _state.IsThinking = false;

        _state.IsWaiting = false;
        _state.Decision = DecisionType.None;

        _state.InformStages &= ~(InformStages.RoundContent |
            InformStages.RoundThemesNames |
            InformStages.RoundThemesComments |
            InformStages.Table |
            InformStages.Theme |
            InformStages.Question |
            InformStages.Layout |
            InformStages.ContentShape);

        // This is quite ugly bit here but as we interrupt normal flow we need to cut continuation
        // (or we could replace it with a normal move)
        ClearContinuation();

        if (_state.TInfo.Pause)
        {
            OnPauseCore(false);
        }

        _taskRunner.ClearOldTasks();

        PlanExecution(Tasks.MoveNext, _state.Rules.Managed ? 1 : 40, force: true);
    }

    internal void OnPauseCore(bool isPauseEnabled)
    {
        // Game host or showman requested a game pause

        if (isPauseEnabled)
        {
            if (_state.TInfo.Pause)
            {
                return;
            }

            if (Stop(StopReason.Pause))
            {
                _state.TInfo.Pause = true;
                AddHistory("Pause activated");
            }

            return;
        }

        if (StopReason == StopReason.Pause)
        {
            // We are currently moving into pause mode. Resuming
            _state.TInfo.Pause = false;
            AddHistory("Immediate pause resume");
            CancelStop();
            return;
        }

        if (!_state.TInfo.Pause)
        {
            return;
        }

        _state.TInfo.Pause = false;

        var pauseDuration = DateTime.UtcNow.Subtract(_state.PauseStartTime);

        var times = new int[Constants.TimersCount];

        for (var i = 0; i < Constants.TimersCount; i++)
        {
            times[i] = (int)(_state.PauseStartTime.Subtract(_state.TimerStartTime[i]).TotalMilliseconds / 100);
            _state.TimerStartTime[i] = _state.TimerStartTime[i].Add(pauseDuration);
        }

        if (_state.IsPlayingMediaPaused)
        {
            _state.IsPlayingMediaPaused = false;
            _state.IsPlayingMedia = true;
        }

        if (_state.IsThinkingPaused)
        {
            _state.IsThinkingPaused = false;
            _state.IsThinking = true;
        }

        AddHistory($"Pause resumed ({Runner.PrintOldTasks()} {StopReason})");

        try
        {
            var maxPressingTime = (_state.QuestionPlay.AnswerDuration ?? _state.TimeSettings.ButtonPressing) * 10;
            times[1] = maxPressingTime - ResumeExecution();
        }
        catch (Exception exc)
        {
            throw new Exception($"Resume execution error: {PrintHistory()}", exc);
        }

        if (StopReason == StopReason.Decision)
        {
            RescheduleTask(); // Decision could be ready
        }

        _actions.SendMessageWithArgs(Messages.Pause, isPauseEnabled ? '+' : '-', times[0], times[1], times[2]);
    }

    internal void OnRoundEmpty() => _actions.SendMessage(Messages.RoundEnd, "empty");

    internal void OnRoundTimeout() => _actions.SendMessage(Messages.RoundEnd, "timeout");

    internal void OnRoundEndedManually() => _actions.SendMessage(Messages.RoundEnd, "manual");

    internal void OnThemeDeleted(int themeIndex)
    {
        if (themeIndex < 0 || themeIndex >= _state.TInfo.RoundInfo.Count)
        {
            var errorMessage = new StringBuilder(themeIndex.ToString())
                .Append(' ')
                .Append(string.Join("|", _state.TInfo.RoundInfo.Select(t => $"({t.Name != QuestionHelper.InvalidThemeName} {t.Questions.Count})")))
                .Append(' ')
                .Append(_state.ThemeIndexToDelete);

            throw new ArgumentException(errorMessage.ToString(), nameof(themeIndex));
        }

        if (_state.ThemeDeleters == null || _state.ThemeDeleters.IsEmpty())
        {
            throw new InvalidOperationException("_data.ThemeDeleters are undefined");
        }

        _state.TInfo.RoundInfo[themeIndex].Name = QuestionHelper.InvalidThemeName;

        _actions.SendMessageWithArgs(Messages.Out, themeIndex);

        var playerIndex = _state.ThemeDeleters.Current.PlayerIndex;
        var themeName = _state.TInfo.RoundInfo[themeIndex].Name;

        ScheduleExecution(Tasks.MoveNext, 10);
    }

    internal void AnnounceFinalTheme(Question question)
    {
        _actions.SendMessageWithArgs(Messages.QuestionCaption, _state.Theme.Name);
        _actions.SendThemeInfo(overridenQuestionCount: 1);

        InitQuestionState(question);
        ProceedToThemeAndQuestion(force: false);
    }

    internal void OnEndGame()
    {
        // Clearing the table
        _actions.SendMessage(Messages.Stop);

        FillReport();
        ScheduleExecution(Tasks.Winner, _state.Rules.Managed ? 1 : 15 + Random.Shared.Next(10), force: true);
    }

    public void Dispose() =>
        _state.TaskLock.WithLock(
            () =>
            {
                _taskRunner.Dispose();

                if (_state.Stage != GameStage.Before)
                {
                    SendReport();
                }

                Engine.Dispose();
            },
            5000);

    private void SendReport()
    {
        if (_state.ReportSent)
        {
            return;
        }

        FillReport();

        var reviewers = _state.GameResultInfo.Reviews.Keys;

        foreach (var reviewer in reviewers)
        {
            if (string.IsNullOrEmpty(_state.GameResultInfo.Reviews[reviewer]))
            {
                _state.GameResultInfo.Reviews.Remove(reviewer);
            }
        }

        _state.Host.SaveReport(_state.GameResultInfo);
        _state.ReportSent = true;
    }

    private void FillReport()
    {
        if (_state.GameResultInfo.Duration > TimeSpan.Zero)
        {
            return;
        }

        for (var i = 0; i < _state.Players.Count; i++)
        {
            _state.GameResultInfo.Results[_state.Players[i].Name] = _state.Players[i].Sum;
        }

        _state.GameResultInfo.Duration = DateTimeOffset.UtcNow.Subtract(_state.GameResultInfo.StartTime);
    }

    internal bool Stop(StopReason reason)
    {
        if (_stopReason != StopReason.None)
        {
            if (reason == StopReason.Move
                && _state.MoveDirection == MoveDirections.Back
                && (_stopReason == StopReason.Appellation
                    || _stopReason == StopReason.Decision && _state.Decision == DecisionType.Appellation))
            {
                _tasksHistory.AddLogEntry($"Back overrides pending {_stopReason} for appellation");
            }
            else
            {
                _tasksHistory.AddLogEntry($"Stop skipped. Current reason: {_stopReason}, new reason: {reason}");
                return false;
            }
        }

        if (reason == StopReason.Decision)
        {
            _state.IsWaiting = false; // Preventing double message processing
        }
        else if (reason == StopReason.Appellation && _state.IsWaiting)
        {
            StopWaiting();
        }

        _stopReason = reason;

        if (reason == StopReason.Pause || reason == StopReason.Appellation)
        {
            _leftTime = (int)((_taskRunner.FinishingTime - DateTime.UtcNow).TotalMilliseconds / 100);
        }

        _taskRunner.RescheduleTask();

        return true;
    }

    internal void RescheduleTask(int taskTime = 1)
    {
        _tasksHistory.AddLogEntry(nameof(RescheduleTask));
        _taskRunner.RescheduleTask(taskTime);
    }

    internal void CancelStop() => _stopReason = StopReason.None;

    /// <summary>
    /// Processes decision been made.
    /// </summary>
    private bool OnDecision() => _state.Decision switch
    {
        DecisionType.StarterChoosing => OnDecisionStarterChoosing(),
        DecisionType.QuestionSelection => OnDecisionQuestionSelection(),
        DecisionType.ThemeSelection => OnDecisionThemeSelection(),
        DecisionType.Answering => OnDecisionAnswering(),
        DecisionType.AnswerValidating => OnDecisionAnswerValidating(),
        DecisionType.QuestionAnswererSelection => OnDecisionQuestionAnswererSelection(),
        DecisionType.QuestionPriceSelection => OnDecisionQuestionPriceSelection(),
        DecisionType.NextPersonStakeMaking => OnDecisionNextPersonStakeMaking(),
        DecisionType.StakeMaking => OnDecisionStakeMaking(),
        DecisionType.NextPersonFinalThemeDeleting => OnDecisionNextPersonFinalThemeDeleting(),
        DecisionType.ThemeDeleting => OnDecisionThemeDeleting(),
        DecisionType.HiddenStakeMaking => OnDecisionHiddenStakeMaking(),
        DecisionType.Appellation => OnDecisionAppellation(),
        _ => false,
    };

    private bool OnDecisionQuestionSelection()
    {
        if (_state.ThemeIndex == -1
            || _state.ThemeIndex >= _state.TInfo.RoundInfo.Count
            || _state.QuestionIndex == -1
            || _state.QuestionIndex >= _state.TInfo.RoundInfo[_state.ThemeIndex].Questions.Count
            || !_state.TInfo.RoundInfo[_state.ThemeIndex].Questions[_state.QuestionIndex].IsActive())
        {
            return false;
        }

        StopWaiting();
        ScheduleExecution(Tasks.MoveNext, 1, force: true);
        return true;
    }

    private bool OnDecisionThemeSelection()
    {
        if (!_state.ThemeSelectionOptions.Contains(_state.ThemeIndex))
        {
            return false;
        }

        StopWaiting();
        ScheduleExecution(Tasks.MoveNext, 1, force: true);
        return true;
    }

    private bool OnDecisionQuestionAnswererSelection()
    {
        if (_state.Answerer == null)
        {
            return false;
        }

        StopWaiting();

        _state.ChooserIndex = _state.AnswererIndex;
        _actions.SendMessageWithArgs(Messages.SetChooser, _state.ChooserIndex, "+");
        ScheduleExecution(Tasks.MoveNext, 10);
        return true;
    }

    private bool OnDecisionQuestionPriceSelection()
    {
        if (_state.CurPriceRight == -1)
        {
            return false;
        }

        StopWaiting();

        _state.CurPriceWrong = _state.CurPriceRight;

        _actions.SendMessageWithArgs(Messages.PersonStake, _state.AnswererIndex, 1, _state.CurPriceRight);
        _actions.SendMessageWithArgs(Messages.SetChooser, _state.ChooserIndex, "+");

        ScheduleExecution(Tasks.MoveNext, 20);

        return true;
    }

    private bool OnDecisionHiddenStakeMaking()
    {
        if (_state.HiddenStakerCount != 0)
        {
            return false;
        }

        StopWaiting();
        ProceedToHiddenStakesQuestion();

        return true;
    }

    private void ProceedToHiddenStakesQuestion()
    {
        _actions.ShowmanReplicNew(MessageCode.HiddenStakesMade);
        ScheduleExecution(Tasks.MoveNext, 20);
    }

    private bool OnDecisionNextPersonFinalThemeDeleting()
    {
        if (_state.ThemeDeleters == null || _state.ThemeDeleters.Current.PlayerIndex == -1)
        {
            return false;
        }

        StopWaiting();
        var deleterName = _state.Players[_state.ThemeDeleters.Current.PlayerIndex].Name;
        _actions.ShowmanReplicNew(MessageCode.ThemeDeletes, deleterName);
        _state.ThemeDeleters.MoveBack();
        ScheduleExecution(Tasks.AskToDelete, 1);
        return true;
    }

    private bool OnDecisionAppellation()
    {
        StopWaiting();
        ScheduleExecution(Tasks.CheckAppellation, 10);
        return true;
    }

    private bool OnDecisionThemeDeleting()
    {
        if (_state.ThemeIndexToDelete == -1)
        {
            return false;
        }

        StopWaiting();
        ScheduleExecution(Tasks.MoveNext, 1, force: true);
        return true;
    }

    private bool OnDecisionStakeMaking()
    {
        if (!_state.StakeType.HasValue)
        {
            return false;
        }

        StopWaiting();

        if (_state.OrderIndex == -1)
        {
            throw new ArgumentException($"{nameof(_state.OrderIndex)} == -1! {_state.OrderHistory}", nameof(_state.OrderIndex));
        }

        var playerIndex = _state.Order[_state.OrderIndex];

        if (playerIndex < 0 || playerIndex >= _state.Players.Count)
        {
            throw new ArgumentException($"{nameof(playerIndex)} == ${playerIndex} but it must be in [0; ${_state.Players.Count - 1}]! ${_state.OrderHistory}", nameof(playerIndex));
        }

        var stakeMaking = string.Join(",", _state.Players.Select(p => p.StakeMaking));
        var stakeSum = _state.StakeType == StakeMode.Sum ? _state.StakeSum.ToString() : "";
        _state.OrderHistory.Append($"Stake received: {playerIndex} {_state.StakeType.Value} {stakeSum} {stakeMaking}").AppendLine();

        if (_state.StakeType == StakeMode.Nominal)
        {
            _state.Stake = _state.CurPriceRight;
            _state.Stakes.StakerIndex = playerIndex;
        }
        else if (_state.StakeType == StakeMode.Sum)
        {
            _state.Stake = _state.StakeSum;
            _state.Stakes.StakerIndex = playerIndex;
        }
        else if (_state.StakeType == StakeMode.Pass)
        {
            _state.Players[playerIndex].StakeMaking = false;
            var passMsg = new MessageBuilder(Messages.PlayerState, PlayerState.Pass, playerIndex);
            _actions.SendMessage(passMsg.ToString());
        }
        else
        {
            _state.Stake = _state.Players[playerIndex].Sum;
            _state.Stakes.StakerIndex = playerIndex;
            _state.AllIn = true;
        }

        var printedStakeType = _state.StakeType == StakeMode.Nominal ? StakeMode.Sum : _state.StakeType;

        var stakeMessage = new MessageBuilder(Messages.PersonStake, playerIndex, (int)printedStakeType);

        if (printedStakeType == StakeMode.Sum)
        {
            stakeMessage.Add(_state.Stake);
        }

        _actions.SendMessage(stakeMessage.Build());

        if (_state.StakeType != StakeMode.Pass)
        {
            for (var i = 0; i < _state.Players.Count; i++)
            {
                var player = _state.Players[i];

                if (i != _state.Stakes.StakerIndex && player.StakeMaking && player.Sum <= _state.Stake)
                {
                    player.StakeMaking = false;
                    _actions.SendMessageWithArgs(Messages.PersonStake, i, 2);
                }
            }
        }

        var stakeMaking2 = string.Join(",", _state.Players.Select(p => p.StakeMaking));
        _state.OrderHistory.Append($"Stake making updated: {stakeMaking2}").AppendLine();

        if (TryDetectStakesWinner())
        {
            return true;
        }

        var stakerCount = _state.Players.Count(p => p.StakeMaking);

        if (stakerCount == 0)
        {
            _tasksHistory.AddLogEntry("Skipping question");
            _state.SkipQuestion?.Invoke();
            ScheduleExecution(Tasks.MoveNext, 10);

            return true;
        }

        ScheduleExecution(Tasks.AskStake, 5);
        return true;
    }

    private bool OnDecisionAnswerValidating()
    {
        if (!_state.ShowmanDecision)
        {
            return false;
        }

        if (_state.Answerer == null)
        {
            throw new Exception("_data.Answerer == null");
        }

        StopWaiting();

        int updateSum;
        var multipleAnswerers = HaveMultipleAnswerers();

        if (_state.Answerer.AnswerIsRight)
        {
            var canonicalAnswer = _state.Question?.Right.FirstOrDefault();
            var isAnswerCanonical = canonicalAnswer != null && (_state.Answerer.Answer ?? "").Simplify().Contains(canonicalAnswer.Simplify());
            var questionText = GetCurrentQuestionReportText();

            if (canonicalAnswer != null && !isAnswerCanonical && _state.Theme != null)
            {
                _state.GameResultInfo.AcceptedAnswers.Add(new QuestionReport
                {
                    ThemeName = _state.Theme.Name,
                    QuestionText = questionText,
                    ReportText = _state.Answerer.Answer
                });
            }

            RegisterQuestionAnswerStatistics(_state.Answerer, isRight: true);

            if (!_state.QuestionPlay.HiddenStakes)
            {
                var outcome = _state.CurPriceRight;
                updateSum = (int)(outcome * _state.Answerer.AnswerValidationFactor);

                if (!_state.HiddenPersons)
                {
                    _actions.ShowmanReplicNew(MessageCode.RightAnswer, outcome, _state.Answerer.AnswerValidationFactor);
                }

                _actions.OnPlayerOutcome(_state.AnswererIndex, true, updateSum);
                AddRightSum(_state.Answerer, updateSum);
                _actions.InformSums();

                if (multipleAnswerers)
                {
                    if (_state.QuestionPlay.IsRace)
                    {
                        // Answers are judged in the order they have been given, so the first right one is the winner
                        if (_state.QuestionPlay.RaceWinnerIndex == -1)
                        {
                            _state.QuestionPlay.RaceWinnerIndex = _state.AnswererIndex;
                        }

                        GiveTurnToRaceWinner(_state.AnswererIndex);
                    }

                    ScheduleExecution(Tasks.Announce, _state.HiddenPersons ? 1 : 15);
                }
                else
                {
                    if (GetTurnSwitchingStrategy() == TurnSwitchingStrategy.ByRightAnswerOnButton &&
                        _state.QuestionPlay.UseButtons &&
                        _state.ChooserIndex != _state.AnswererIndex)
                    {
                        _state.ChooserIndex = _state.AnswererIndex;
                        _actions.SendMessageWithArgs(Messages.SetChooser, _state.ChooserIndex);
                    }

                    // TODO: many of these lines are redundand in Special questions
                    _state.IsQuestionAskPlaying = false;

                    _state.IsThinking = false;
                    _actions.SendMessageWithArgs(Messages.Timer, 1, MessageParams.Timer_Stop);

                    MoveToAnswer(); // Question is answered correctly
                    ScheduleExecution(Tasks.MoveNext, 1, force: true);
                }
            }
            else
            {
                if (!_state.HiddenPersons)
                {
                    _actions.ShowmanReplicNew(MessageCode.RightAnswer);
                }

                _state.PlayerIsRight = true;
                updateSum = _state.Answerer.PersonalStake;
                ScheduleExecution(Tasks.AnnounceStake, 15);
            }
        }
        else
        {
            var s = new StringBuilder();

            if (_state.Answerer.Answer != "-")
            {
                s.Append(GetRandomString(LO[nameof(R.Wrong)])).Append(' ');
            }

            var outcome = _state.CurPriceWrong;

            if (_state.QuestionPlay.AnswerOptions != null && _state.Answerer.Answer != null)
            {
                var answerIndex = Array.FindIndex(_state.QuestionPlay.AnswerOptions, o => o.Label == _state.Answerer.Answer);

                if (answerIndex > -1)
                {
                    _actions.SendMessageWithArgs(Messages.ContentState, ContentPlacements.Screen, answerIndex + 1, ItemState.Wrong);
                }

                if (!HaveMultipleAnswerers())
                {
                    _state.QuestionPlay.UsedAnswerOptions.Add(_state.Answerer.Answer);
                }
            }

            RegisterQuestionAnswerStatistics(_state.Answerer, isRight: false);

            var questionText = GetCurrentQuestionReportText();

            if (!_state.QuestionPlay.HiddenStakes)
            {
                if (_state.Answerer.AnswerValidationFactor == 0)
                {
                    _actions.SendMessageWithArgs(Messages.Pass, _state.AnswererIndex);
                    updateSum = -1;
                }
                else
                {
                    updateSum = (int)(outcome * _state.Answerer.AnswerValidationFactor);
                    _actions.OnPlayerOutcome(_state.AnswererIndex, false, updateSum);

                    if (!_state.HiddenPersons)
                    {
                        _actions.ShowmanReplicNew(MessageCode.WrongAnswer, outcome, _state.Answerer.AnswerValidationFactor);
                    }

                    SubtractWrongSum(_state.Answerer, updateSum);
                    _actions.InformSums();

                    if (_state.Answerer.IsHuman && _state.Theme != null)
                    {
                        _state.GameResultInfo.RejectedAnswers.Add(new QuestionReport
                        {
                            ThemeName = _state.Theme.Name,
                            QuestionText = questionText,
                            ReportText = _state.Answerer.Answer
                        });
                    }
                }

                if (multipleAnswerers)
                {
                    ScheduleExecution(Tasks.Announce, 15);
                }
                else
                {
                    _state.Answerer.CanPress = false;
                    ScheduleExecution(Tasks.ContinueQuestion, 1);
                }
            }
            else
            {
                if (!_state.HiddenPersons)
                {
                    _actions.ShowmanReplicNew(MessageCode.WrongAnswer);
                }

                _state.PlayerIsRight = false;
                updateSum = _state.Answerer.PersonalStake;

                ScheduleExecution(Tasks.AnnounceStake, 15);
            }
        }

        if (updateSum >= 0)
        {
            var answerResult = new AnswerResult(_state.AnswererIndex, _state.Answerer.AnswerIsRight, updateSum);
            _state.QuestionHistory.Add(answerResult);
        }

        return true;
    }

    internal TurnSwitchingStrategy GetTurnSwitchingStrategy() => _state.Rules.GameMode switch
    {
        SI.Contracts.GameMode.Classic => TurnSwitchingStrategy.ByRightAnswerOnButton,
        SI.Contracts.GameMode.Sequential => TurnSwitchingStrategy.Never,
        SI.Contracts.GameMode.Quiz => TurnSwitchingStrategy.Never,
        SI.Contracts.GameMode.TurnTaking => TurnSwitchingStrategy.Sequentially,
        _ => TurnSwitchingStrategy.Never,
    };

    /// <summary>
    /// Skips left question part and moves directly to answer.
    /// </summary>
    internal void MoveToAnswer()
    {
        if (_state.IsQuestionFinished)
        {
            return;
        }

        if (_state.QuestionPlay.AnswerOptions != null)
        {
            _continuation = null; // Erase AskAnswer continuation (TODO: very difficult to track everywhere - can this be simplified?)
        }

        Engine.MoveToAnswer();
    }

    /// <summary>
    /// Tries to continue question play.
    /// </summary>
    public void ContinueQuestion()
    {
        if (!_state.QuestionPlay.UseButtons)
        {
            // No need to move to answer as special questions could be different
            // TODO: in the future there could be situations when special questions could be unfinished here
            ScheduleExecution(Tasks.WaitTry, 20);
            return;
        }

        var canAnybodyPress = _state.Players.Any(player => player.CanPress && player.IsConnected);

        if (!canAnybodyPress)
        {
            MoveToAnswer();
            ScheduleExecution(Tasks.WaitTry, 20, force: true);
            return;
        }

        if (_state.QuestionPlay.AnswerOptions != null)
        {
            var oneOptionLeft = _state.QuestionPlay.UsedAnswerOptions.Count + 1 == _state.QuestionPlay.AnswerOptions.Length;

            if (oneOptionLeft)
            {
                MoveToAnswer();
                ScheduleExecution(Tasks.WaitTry, 20, force: true);
                return;
            }
        }

        _state.PendingAnswererIndex = -1;
        _state.AnswererPressDuration = -1;
        _state.PendingAnswererIndicies.Clear();

        _actions.SendMessage(Messages.Resume); // To resume the media

        if (_state.Rules.FalseStart || _state.IsQuestionFinished)
        {
            ScheduleExecution(Tasks.AskToTry, 1, 1, true);
            return;
        }

        _actions.SendMessageWithArgs(Messages.Try, MessageParams.Try_NotFinished);
        _state.IsPlayingMedia = _state.IsPlayingMediaPaused;

        // Resume question playing
        if (_state.IsPartial)
        {
            _state.InitialPartialTextLength = _state.TextLength;
            _state.PartialIterationCounter = 0;
            ScheduleExecution(Tasks.PrintPartial, 5, force: true);
        }
        else
        {
            var waitTime = _state.IsPlayingMedia && _state.QuestionPlay.MediaContentCompletions.All(p => p.Value.Current > 0)
                ? 30
                : _state.AtomTime;

            ScheduleExecution(Tasks.MoveNext, waitTime, force: true);
        }

        SendTryToPlayers();
        _state.Decision = DecisionType.Pressing;
    }

    private bool OnDecisionNextPersonStakeMaking()
    {
        var playerIndex = _state.Order[_state.OrderIndex];
        if (playerIndex == -1)
        {
            return false;
        }

        if (playerIndex >= _state.Players.Count)
        {
            throw new ArgumentException($"{nameof(playerIndex)} {playerIndex} must be in [0;{_state.Players.Count - 1}]");
        }

        StopWaiting();

        var s = $"{LO[nameof(R.StakeMakes)]} {_state.Players[playerIndex].Name}";
        _actions.ShowmanReplic(s);
        _actions.ShowmanReplicNew(MessageCode.StakeMakes, _state.Players[playerIndex].Name);

        _state.OrderIndex--;
        ScheduleExecution(Tasks.AskStake, 10);
        return true;
    }

    private bool OnDecisionStarterChoosing()
    {
        if (_state.ChooserIndex == -1)
        {
            return false;
        }

        StopWaiting();
        _actions.SendMessageWithArgs(Messages.SetChooser, _state.ChooserIndex, "-", "INITIAL");
        ScheduleExecution(Tasks.MoveNext, 20);

        return true;
    }

    private void RunRoundTimer()
    {
        _state.TimerStartTime[0] = DateTime.UtcNow;
        _actions.SendMessageWithArgs(Messages.Timer, 0, MessageParams.Timer_Go, _state.TimeSettings.Round * 10);
    }

    private bool OnDecisionAnswering()
    {
        if (!HaveMultipleAnswerers())
        {
            if (_state.Answerer == null || string.IsNullOrEmpty(_state.Answerer.Answer))
            {
                return false;
            }

            StopWaiting();

            if (_state.QuestionPlay.AnswerOptions != null)
            {
                var answerIndex = Array.FindIndex(_state.QuestionPlay.AnswerOptions, o => o.Label == _state.Answerer.Answer);

                if (answerIndex > -1)
                {
                    _actions.SendMessageWithArgs(Messages.ContentState, ContentPlacements.Screen, answerIndex + 1, ItemState.Active);
                }

                ScheduleExecution(Tasks.AskRight, 15, force: true);
                return true;
            }
            else
            {
                _actions.OnPlayerAnswer(_state.AnswererIndex, _state.Answerer.Answer);
            }

            if (_state.IsOralNow)
            {
                AskRight();
            }
            else
            {
                ScheduleExecution(Tasks.AskRight, 15, force: true);
            }

            return true;
        }

        StopWaiting();

        if (!_state.HiddenPersons)
        {
            _actions.ShowmanReplicNew(MessageCode.PlayerAnswers);
        }

        IEnumerable<int> answererIndicies = _state.QuestionPlay.IsRace
            // Race answers are judged in the order they have been given
            ? _state.QuestionPlay.AnswerOrder.Concat(_state.QuestionPlay.AnswererIndicies.Except(_state.QuestionPlay.AnswerOrder))
            : _state.QuestionPlay.AnswererIndicies.OrderBy(index => _state.Players[index].Sum);

        _state.AnnouncedAnswerersEnumerator = new CustomEnumerator<int>(answererIndicies);

        if (ValidateAfterRightAnswer)
        {
            if (!_state.HiddenPersons)
            {
                var m = new MessageBuilder(Messages.Answers).AddRange(_state.Players.Select(p => p.Answer ?? ""));
                _actions.SendMessage(m.ToString());
            }

            if (!_state.QuestionPlay.ValidateAfterRightAnswer && _state.QuestionPlay.Validations.Any(v => !v.Verdict.HasValue))
            {
                // We need to wait for showman decision on the several answers validity
                var waitTime = _state.TimeSettings.ShowmanDecision * 10;
                ScheduleExecution(Tasks.MoveNext, waitTime); // Not WaitRight
                WaitFor(DecisionType.AnswerValidating, waitTime, -1);
                return true;
            }

            ScheduleExecution(Tasks.MoveNext, 30, 1, true);
            return true;
        }

        ScheduleExecution(Tasks.Announce, _state.HiddenPersons ? 1 : 15);
        return true;
    }

    public bool HaveMultipleAnswerers() => _state.QuestionPlay.AreMultipleAnswerers;

    public void StopWaiting()
    {
        _state.IsWaiting = false;
        _state.Decision = DecisionType.None;

        _actions.SendMessageWithArgs(Messages.Timer, 2, MessageParams.Timer_Stop);
    }

    internal string PrintHistory() => _tasksHistory.ToString();

    // TODO: currently PlanExecution() is used for interruptions and ScheduleExecution() for normal tasks flow
    // Think about using a universal scheduler which will be able to handle both cases

    internal void PlanExecution(Tasks task, double taskTime, int arg = 0, bool force = false)
    {
        _tasksHistory.AddLogEntry($"PlanExecution {task} {taskTime} {arg} ({_state.TInfo.Pause})");

        if (_taskRunner.IsExecutionPaused)
        {
            _taskRunner.UpdatePausedTask(task, arg, (int)taskTime);
        }
        else
        {
            _taskRunner.ScheduleExecution(task, taskTime, arg, force || ShouldRunTimer());
        }
    }

    internal void ScheduleExecution(Tasks task, double taskTime, int arg = 0, bool force = false)
    {
        if (_state.IsDeferringAnswer)
        {
            // AskAnswerDeferred task cannot be avoided
            _tasksHistory.AddLogEntry($"AskAnswerDeferred task blocks scheduling ({_taskRunner.CurrentTask}): {task} {arg} {taskTime / 10}");
            return;
        }

        _tasksHistory.AddLogEntry($"Scheduled ({_taskRunner.CurrentTask}): {task} {arg} {taskTime / 10}");
        _taskRunner.ScheduleExecution(task, taskTime, arg, force || ShouldRunTimer());
    }

    private bool ShouldRunTimer() => !_state.Rules.Managed || _state.HostName == null || !_state.AllPersons.ContainsKey(_state.HostName);

    /// <summary>
    /// Executes current task of the game state machine.
    /// </summary>
    public void ExecuteTask(Tasks task, int arg)
    {
        try
        {
            _state.TaskLock.WithLock(() =>
            {
                if (Engine == null) // disposed
                {
                    return;
                }

                if (_stopReason != StopReason.None)
                {
                    var (stop, newTask) = ProcessStopReason(task, arg);

                    if (stop)
                    {
                        _tasksHistory.AddLogEntry("Execution stopped");
                        return;
                    }

                    _tasksHistory.AddLogEntry($"Execution proceed with task {newTask}");
                    task = newTask;
                }

                _tasksHistory.AddLogEntry($"{task}:{arg}");

                // Special catch for hanging old tasks
                if (task == Tasks.AskToSelectQuestion && _taskRunner.OldTasks.Any())
                {
                    static string oldTaskPrinter(Tuple<Tasks, int, int> t) => $"{t.Item1}:{t.Item2}";

                    _state.Host.SendError(
                        new Exception(
                            $"Hanging old tasks: {string.Join(", ", _taskRunner.OldTasks.Select(oldTaskPrinter))};" +
                            $" Task: {task}, param: {arg}, history: {_tasksHistory}"),
                        true);

                    _taskRunner.ClearOldTasks();
                }

                switch (task)
                {
                    case Tasks.MoveNext:
                        MoveNext();
                        break;

                    case Tasks.StartGame:
                        OnStartGame();
                        break;

                    case Tasks.Package:
                        OnPackage(_state.Package, arg);
                        break;

                    case Tasks.Round:
                        OnRound(_state.Round, arg);
                        break;

                    case Tasks.RoundTheme:
                        OnRoundTheme(arg);
                        break;

                    case Tasks.AskFirst:
                        GiveMoveToPlayerWithMinimumScore();
                        break;

                    case Tasks.WaitFirst:
                        WaitFirst();
                        break;

                    case Tasks.AskToSelectTheme:
                        OnAskToSelectTheme();
                        break;

                    case Tasks.WaitSelectTheme:
                        OnWaitSelectTheme();
                        break;

                    case Tasks.AskToSelectQuestion:
                        OnAskToSelectQuestion();
                        break;

                    case Tasks.WaitChoose:
                        WaitChoose();
                        break;

                    case Tasks.QuestionStartInfo:
                        OnQuestionStartInfo(arg);
                        break;

                    case Tasks.AskStake:
                        AskStake(true);
                        break;

                    case Tasks.WaitNext:
                        WaitNext(arg == 0);
                        break;

                    case Tasks.WaitStake:
                        WaitStake();
                        break;

                    case Tasks.AnnounceStakesWinner:
                        OnAnnounceStakesWinner();
                        break;

                    case Tasks.AskToSelectQuestionAnswerer:
                        AskToSelectQuestionAnswerer();
                        break;

                    case Tasks.WaitQuestionAnswererSelection:
                        WaitQuestionAnswererSelection();
                        break;

                    case Tasks.AskToSelectQuestionPrice:
                        AskToSelectQuestionPrice();
                        break;

                    case Tasks.WaitSelectQuestionPrice:
                        WaitSelectQuestionPrice();
                        break;

                    case Tasks.PrintPartial:
                        PrintPartial();
                        break;

                    case Tasks.ShowNextAnswerOption:
                        ShowNextAnswerOption(arg);
                        break;

                    case Tasks.AskToTry:
                        AskToTry(arg);
                        break;

                    case Tasks.WaitTry:
                        WaitTry();
                        break;

                    case Tasks.AskAnswer:
                        AskAnswer();
                        break;

                    case Tasks.AskAnswerDeferred:
                        AskAnswerDeferred();
                        break;

                    case Tasks.WaitAnswer:
                        WaitAnswer();
                        break;

                    case Tasks.AskRight:
                        AskRight();
                        break;

                    case Tasks.WaitRight:
                        WaitRight();
                        break;

                    case Tasks.ContinueQuestion:
                        ContinueQuestion();
                        break;

                    case Tasks.QuestionPostInfo:
                        QuestionSourcesAndComments();
                        break;

                    case Tasks.StartAppellation:
                        OnStartAppellation();
                        break;

                    case Tasks.WaitAppellationDecision:
                        WaitAppellationDecision();
                        break;

                    case Tasks.CheckAppellation:
                        OnCheckAppellation();
                        break;

                    case Tasks.AskToDelete:
                        AskToDelete();
                        break;

                    case Tasks.WaitDelete:
                        WaitDelete();
                        break;

                    case Tasks.WaitHiddenStake:
                        WaitHiddenStake();
                        break;

                    case Tasks.Announce:
                        Announce();
                        break;

                    case Tasks.AnnounceStake:
                        AnnounceStake();
                        break;

                    case Tasks.AnnouncePlayerStakeWithAutomaticAnswerValidation:
                        OnAnnouncePlayerStakeWithAutomaticAnswerValidation();
                        break;

                    case Tasks.Winner:
                        Winner();
                        break;

                    case Tasks.GoodLuck:
                        GoodLuck();
                        break;

                    case Tasks.AutoGame:
                        AutoGame?.Invoke();
                        break;
                }
            },
            5000);
        }
        catch (Exception exc)
        {
            _state.Host.SendError(new Exception($"Task: {task}, param: {arg}, history: {_tasksHistory}", exc));
            ScheduleExecution(Tasks.NoTask, 10);
            _state.MoveNextBlocked = true;
            _actions.SendMessageWithArgs(Messages.GameError);
        }
    }

    private void OnRoundTheme(int themeIndex)
    {
        if (themeIndex < 0 || themeIndex >= _state.TInfo.RoundInfo.Count)
        {
            throw new ArgumentException($"{nameof(themeIndex)} {themeIndex} must be in [0;{_state.TInfo.RoundInfo.Count - 1}]");
        }

        _actions.SendThemeInfo(themeIndex, true);

        if (themeIndex + 1 < _state.TInfo.RoundInfo.Count)
        {
            ScheduleExecution(Tasks.RoundTheme, 19, themeIndex + 1);
        }
        else
        {
            InformTable();
            _state.ThemesPlayMode = ThemesPlayMode.None;
            ScheduleExecution(Tasks.AskFirst, 19);
        }
    }

    private void InformTable() => _state.TableInformStageLock.WithLock(
        () =>
        {
            _actions.InformTable();
            _state.InformStages |= InformStages.Table;
        },
        5000);

    private void AskAnswerDeferred()
    {
        _state.Decision = DecisionType.None;
        _state.IsDeferringAnswer = false;

        if (!PrepareForAskAnswer())
        {
            ScheduleExecution(Tasks.ContinueQuestion, 1);
            return;
        }

        ScheduleExecution(Tasks.AskAnswer, 1, force: true);
    }

    /// <remarks>
    /// You should return `true` only when you have scheduled a new task.
    /// </remarks>
    private (bool, Tasks) ProcessStopReason(Tasks task, int arg)
    {
        var stop = true;
        var newTask = task;

        var stopReasonDetails = _stopReason == StopReason.Move
            ? _state.MoveDirection.ToString()
            : (_stopReason == StopReason.Decision ? _state.Decision.ToString() : "");

        _tasksHistory.AddLogEntry($"StopReason {_stopReason} {stopReasonDetails}");

        // Interrupt standard execution and try to do something urgent
        switch (_stopReason)
        {
            case StopReason.Pause:
                _tasksHistory.AddLogEntry($"Pause PauseExecution {task} {arg} {_taskRunner.PrintOldTasks()}");
                _taskRunner.PauseExecution(task, arg, _leftTime);

                _state.PauseStartTime = DateTime.UtcNow;

                if (_state.IsPlayingMedia)
                {
                    _state.IsPlayingMediaPaused = true;
                    _state.IsPlayingMedia = false;
                }

                if (_state.IsThinking)
                {
                    var startTime = _state.TimerStartTime[1];

                    _state.TimeThinking += _state.PauseStartTime.Subtract(startTime).TotalMilliseconds / 100;
                    _state.IsThinkingPaused = true;
                    _state.IsThinking = false;
                }

                var times = new int[Constants.TimersCount];

                for (var i = 0; i < Constants.TimersCount; i++)
                {
                    times[i] = (int)(_state.PauseStartTime.Subtract(_state.TimerStartTime[i]).TotalMilliseconds / 100);
                }

                _actions.SendMessageWithArgs(Messages.Pause, '+', times[0], times[1], times[2]);
                break;

            case StopReason.Decision:
                stop = OnDecision();
                break;

            case StopReason.Answer:
                stop = PrepareForAskAnswer();

                if (stop)
                {
                    ScheduleExecution(Tasks.AskAnswer, 1, force: true);
                }
                break;

            case StopReason.Appellation:
                var savedTask = task switch
                {
                    Tasks.WaitChoose => Tasks.AskToSelectQuestion,
                    Tasks.WaitSelectTheme => Tasks.AskToSelectTheme,
                    Tasks.WaitDelete => Tasks.AskToDelete,
                    _ => task
                };

                _tasksHistory.AddLogEntry($"Appellation PauseExecution {savedTask} {arg} ({_taskRunner.PrintOldTasks()})");

                _taskRunner.PauseExecution(savedTask, arg, _leftTime);
                ScheduleExecution(Tasks.StartAppellation, 10);
                break;

            case StopReason.Move:
                switch (_state.MoveDirection)
                {
                    case MoveDirections.RoundBack:
                        if (Engine.CanMoveBackRound)
                        {
                            stop = Engine.MoveBackRound();

                            if (!stop)
                            {
                                _stopReason = StopReason.None;
                                return (true, task);
                            }
                        }
                        else
                        {
                            stop = false;
                        }

                        break;

                    case MoveDirections.Back:
                        if (Engine.CanMoveBack)
                        {
                            CancelQuestionInterruptionForBack();

                            if (_completion != null)
                            {
                                _completion();
                                _completion = null;
                            }

                            _continuation = null;
                            _state.IsPartial = false;
                            _state.IsPlayingMedia = false;
                            _state.IsPlayingMediaPaused = false;
                            _state.MoveNextBlocked = false;

                            stop = Engine.MoveBack();

                            _stopReason = StopReason.None;
                            return (stop, newTask);
                        }
                        else
                        {
                            stop = false;
                        }
                        break;

                    case MoveDirections.Next:
                        // Just perform the current task, no additional processing is required
                        stop = false;

                        if (task == Tasks.PrintPartial) // Skip partial printing
                        {
                            var subText = _state.Text[_state.TextLength..];

                            _actions.SendMessageWithArgs(Messages.ContentAppend, ContentPlacements.Screen, 0, ContentTypes.Text, subText.EscapeNewLines());

                            newTask = Tasks.MoveNext;
                        }
                        else if (task == Tasks.RoundTheme && !_state.Rules.Managed) // Skip all round themes
                        {
                            for (var themeIndex = arg; themeIndex < _state.TInfo.RoundInfo.Count; themeIndex++)
                            {
                                _actions.SendThemeInfo(themeIndex, true);
                            }

                            InformTable();
                            _state.ThemesPlayMode = ThemesPlayMode.None;
                            newTask = Tasks.AskFirst;
                        }

                        break;

                    case MoveDirections.RoundNext:
                        if (Engine.CanMoveNextRound)
                        {
                            stop = Engine.MoveNextRound();

                            if (!stop)
                            {
                                _stopReason = StopReason.None;
                                return (true, task);
                            }
                        }
                        else
                        {
                            stop = false;
                        }
                        break;

                    case MoveDirections.Round:
                        if (Engine.CanMoveNextRound || Engine.CanMoveBackRound)
                        {
                            stop = Engine.MoveToRound(_state.TargetRoundIndex);

                            if (!stop)
                            {
                                _stopReason = StopReason.None;
                                return (true, task);
                            }
                        }
                        else
                        {
                            stop = false;
                        }
                        break;

                    default:
                        stop = false;
                        break;
                }

                if (stop)
                {
                    ScheduleExecution(Tasks.MoveNext, _state.MoveDirection == MoveDirections.Next ? 10 : 30);
                }

                break;

            case StopReason.Wait:
                // TODO: if someone overrides Task after that
                // That's very fragile logic. Think about alternatives
                // The order of calls is important here!
                ScheduleExecution(Tasks.AskAnswerDeferred, _state.WaitInterval, force: true);
                _state.IsDeferringAnswer = true;
                break;
        }

        _stopReason = StopReason.None;

        return (stop, newTask);
    }

    private void CancelQuestionInterruptionForBack()
    {
        if (_state.QuestionPlay.AppellationState != AppellationState.None)
        {
            _actions.SendAppellationCancellationsToActivePlayers();

            if (_state.Decision == DecisionType.Appellation)
            {
                StopWaiting();
            }

            _actions.SendMessageWithArgs(Messages.Appellation, '-');
            _state.QuestionPlay.AppellationState = AppellationState.None;
            _state.QuestionPlay.Appellations.Clear();
            _state.QuestionPlay.AppellationIndex = 0;
            _state.AppelaerIndex = -1;
            _state.AppellationCallerIndex = -1;
            _state.AppellationAwaitedVoteCount = 0;
            _state.AppellationTotalVoteCount = 0;
            _state.AppellationPositiveVoteCount = 0;
            _state.AppellationNegativeVoteCount = 0;
            _taskRunner.ClearOldTasks();
        }
    }

    private void GoodLuck()
    {
        _state.Stage = GameStage.After;
        OnStageChanged(GameStages.Finished, LO[nameof(R.StageFinished)]);
        _actions.InformStage();

        SendStatistics();
        AskForPlayerReviews();
    }

    private void SendStatistics()
    {
        if (_state.HiddenPersons)
        {
            return;
        }

        var msg = new MessageBuilder(Messages.GameStatistics);

        foreach (var (name, statistic) in _state.Statistics)
        {
            msg.AddRange(name, statistic.RightAnswerCount, statistic.WrongAnswerCount, statistic.RightTotal, statistic.WrongTotal);
        }

        _actions.SendVisualMessage(msg.Build());
    }

    private void AskForPlayerReviews()
    {
        _state.ReportsCount = _state.Players.Count;
        _state.GameResultInfo.Reviews.Clear();
        _state.GameResultInfo.Completed = true;

        _actions.AskReview();
        SendReport();
    }

    private void WaitRight()
    {
        _actions.Cancel(_state.ShowMan.Name);

        if (_state.Answerer == null)
        {
            ScheduleExecution(Tasks.MoveNext, 10);
            return;
        }

        if (_state.Question == null)
        {
            throw new ArgumentException("_data.Question == null");
        }

        var answer = _state.Answerer.Answer;
        var isRight = answer != null && AnswerChecker.IsAnswerRight(answer, _state.Question.Right);

        _state.Answerer.AnswerIsRight = isRight;
        _state.Answerer.AnswerValidationFactor = 1.0;

        _state.ShowmanDecision = true;
        OnDecision();
    }

    internal void AddHistory(string message) => _tasksHistory.AddLogEntry(message);

    private void WaitSelectQuestionPrice()
    {
        if (_state.AnswererIndex == -1 || _state.Answerer == null)
        {
            throw new ArgumentException($"{nameof(_state.AnswererIndex)} == -1", nameof(_state.AnswererIndex));
        }

        if (_state.StakeRange == null)
        {
            throw new ArgumentException($"{nameof(_state.StakeRange)} == null", nameof(_state.StakeRange));
        }

        _actions.Cancel(_state.Answerer.Name);

        if (_state.IsOralNow)
        {
            _actions.Cancel(_state.ShowMan.Name);
        }

        _state.CurPriceRight = _state.StakeRange.Minimum;
        _state.CurPriceWrong = _state.StakeRange.Minimum;

        OnDecision();
    }

    private void WaitAppellationDecision()
    {
        _actions.SendAppellationCancellationsToActivePlayers();
        OnDecision();
    }

    private void MoveNext()
    {
        if (_completion != null)
        {
            _completion();
            _completion = null;
        }

        if (_continuation != null)
        {
            _continuation();
            _continuation = null;
            return;
        }

        Engine?.MoveNext();
        _state.MoveNextBlocked = false;

        _tasksHistory.AddLogEntry($"Moved -> {Engine?.Stage}");
    }

    private void OnAnnounceStakesWinner()
    {
        var stakerIndex = _state.Stakes.StakerIndex;

        if (stakerIndex == -1)
        {
            throw new ArgumentException($"{nameof(OnAnnounceStakesWinner)}: {nameof(stakerIndex)} == -1 {_state.OrderHistory}", nameof(stakerIndex));
        }

        _state.ChooserIndex = stakerIndex;
        _state.AnswererIndex = stakerIndex;
        _state.QuestionPlay.SetSingleAnswerer(stakerIndex);
        _state.CurPriceRight = _state.Stake;
        _state.CurPriceWrong = _state.Stake;

        _actions.SendMessageWithArgs(Messages.SetChooser, _state.ChooserIndex, "+", "ANNOUNCE");
        ScheduleExecution(Tasks.MoveNext, 15 + Random.Shared.Next(10));
    }

    private void WaitNext(bool isSelectingStaker)
    {
        _actions.Cancel(_state.ShowMan.Name);
        _actions.SendMessageWithArgs(Messages.Timer, 2, MessageParams.Timer_Stop);

        if (!isSelectingStaker && _state.ThemeDeleters != null && _state.ThemeDeleters.IsEmpty())
        {
            throw new InvalidOperationException("_data.ThemeDeleters are empty");
        }

        var playerIndex = isSelectingStaker ? _state.Order[_state.OrderIndex] : _state.ThemeDeleters?.Current.PlayerIndex;

        if (playerIndex == -1) // The showman has not made a decision
        {
            var candidates = _state.Players.Where(p => p.Flag).ToArray();

            if (candidates.Length == 0)
            {
                throw new Exception(
                    "Wait next error (candidates.Length == 0): " +
                    (isSelectingStaker ? "" : _state.ThemeDeleters?.GetRemoveLog()));
            }

            var index = Random.Shared.Next(candidates.Length);
            var newPlayerIndex = _state.Players.IndexOf(candidates[index]);

            if (isSelectingStaker)
            {
                _state.Order[_state.OrderIndex] = newPlayerIndex;
                CheckOrder(_state.OrderIndex);
            }
            else
            {
                try
                {
                    _state.ThemeDeleters?.Current.SetIndex(newPlayerIndex);
                }
                catch (Exception exc)
                {
                    throw new Exception($"Wait delete error ({newPlayerIndex}): " + _state.ThemeDeleters?.GetRemoveLog(), exc);
                }
            }
        }

        OnDecision();
    }

    private void WaitStake()
    {
        if (_state.OrderIndex == -1)
        {
            throw new ArgumentException($"{nameof(_state.OrderIndex)} == -1: {_state.OrderHistory}");
        }

        var playerIndex = _state.Order[_state.OrderIndex];

        if (playerIndex < 0 || playerIndex >= _state.Players.Count)
        {
            throw new ArgumentException($"{nameof(playerIndex)} {playerIndex} must be in [0; {_state.Players.Count - 1}]: {_state.OrderHistory}");
        }

        _actions.Cancel(_state.Players[playerIndex].Name);

        if (_state.IsOralNow)
        {
            _actions.Cancel(_state.ShowMan.Name);
        }

        _actions.SendMessageWithArgs(Messages.Timer, 2, MessageParams.Timer_Stop);
        _state.StakeType = _state.StakeModes.HasFlag(StakeModes.Pass) ? StakeMode.Pass : StakeMode.Nominal;

        OnDecision();
    }

    private void AskToSelectQuestionPrice()
    {
        var answerer = _state.Answerer ?? throw new InvalidOperationException("Answerer not defined");
        var stakeRange = _state.StakeRange ?? throw new InvalidOperationException("Stake range not defined");

        var waitTime = _state.TimeSettings.StakeMaking * 10;

        _state.IsOralNow = _state.IsOral && answerer.IsHuman;

        if (CanPlayerAct() && !answerer.IsConnected)
        {
            waitTime = 20;
        }

        _state.StakeModes = StakeModes.Stake;
        AskToMakeStake(StakeReason.Simple, answerer.Name, stakeRange);

        ScheduleExecution(Tasks.WaitSelectQuestionPrice, waitTime);
        WaitFor(DecisionType.QuestionPriceSelection, waitTime, _state.AnswererIndex);
    }

    private void WaitFirst()
    {
        _actions.Cancel(_state.ShowMan.Name);

        if (_state.ChooserIndex == -1)
        {
            _state.ChooserIndex = _state.Players.SelectRandom(p => p.Flag);
        }

        OnDecision();
    }

    private void WaitAnswer()
    {
        if (_state.Round == null)
        {
            throw new ArgumentNullException(nameof(_state.Round));
        }

        if (!HaveMultipleAnswerers())
        {
            if (_state.Answerer == null)
            {
                ScheduleExecution(Tasks.MoveNext, 10);
                return;
            }

            _actions.Cancel(_state.Answerer.Name);

            if (string.IsNullOrEmpty(_state.Answerer.Answer))
            {
                _state.Answerer.Answer = "-";
                _state.Answerer.AnswerIsWrong = !_state.IsOralNow;
            }
        }
        else
        {
            if (_state.QuestionPlay.ActiveValidationCount > 0 && _state.Rules.GameMode != SI.Contracts.GameMode.Quiz) // TODO: think about more elegant solution
            {
                _actions.Cancel(_state.ShowMan.Name); // Cancel validation
            }

            for (var i = 0; i < _state.Players.Count; i++)
            {
                if (_state.QuestionPlay.AnswererIndicies.Contains(i) && string.IsNullOrEmpty(_state.Players[i].Answer))
                {
                    _state.Players[i].Answer = "-";
                    _state.Players[i].AnswerIsWrong = true;
                }

                _actions.Cancel(_state.Players[i].Name);
            }

            _state.IsWaiting = true;
        }

        OnDecision();
    }

    private void WaitQuestionAnswererSelection()
    {
        _actions.Cancel(_state.Chooser.Name);

        if (_state.IsOralNow)
        {
            _actions.Cancel(_state.ShowMan.Name);
        }

        var index = _state.Players.SelectRandomOnIndex(index => index != _state.ChooserIndex);

        _state.AnswererIndex = index;
        _state.QuestionPlay.SetSingleAnswerer(index);

        OnDecision();
    }

    private void WaitTry()
    {
        _state.IsThinking = false;
        _state.Decision = DecisionType.None;

        if (_state.QuestionPlay.UseButtons)
        {
            _actions.SendMessageWithArgs(Messages.EndTry, MessageParams.EndTry_All); // Timer 1 STOP
        }

        ScheduleExecution(Tasks.MoveNext, 1, force: true);

        _state.IsQuestionAskPlaying = false;
    }

    private void WaitHiddenStake()
    {
        _actions.SendMessageWithArgs(Messages.Timer, 2, MessageParams.Timer_Stop);

        for (var i = 0; i < _state.Players.Count; i++)
        {
            if (_state.QuestionPlay.AnswererIndicies.Contains(i) && _state.Players[i].PersonalStake == -1)
            {
                _actions.Cancel(_state.Players[i].Name);
                _state.Players[i].PersonalStake = 1;

                _actions.SendMessageWithArgs(Messages.PersonFinalStake, i);
            }
        }

        _state.HiddenStakerCount = 0;
        OnDecision();
    }

    private void OnAnnouncePlayerStakeWithAutomaticAnswerValidation()
    {
        if (_state.AnnouncedAnswerersEnumerator == null || !_state.AnnouncedAnswerersEnumerator.MoveNext())
        {
            PostprocessQuestion();
            return;
        }

        var answererIndex = _state.AnnouncedAnswerersEnumerator.Current;
        _state.AnswererIndex = answererIndex;

        var answerer = _state.Players[answererIndex];
        var playerAnswer = answerer.Answer ?? "";
        _state.PlayerIsRight = ValidateAnswerAutomatically(answererIndex, playerAnswer, answerer.AnswerIsWrong);

        RegisterQuestionAnswerStatistics(answerer, _state.PlayerIsRight);

        AnnounceStakeCore();
        ScheduleExecution(Tasks.AnnouncePlayerStakeWithAutomaticAnswerValidation, 15);
    }

    private bool ValidateAnswerAutomatically(int playerIndex, string playerAnswer, bool answerIsWrongByDefault)
    {
        var rightAnswers = _state.QuestionPlay.RightAnswers;
        var rightAnswer = rightAnswers.FirstOrDefault() ?? "";
        var deviation = _state.QuestionPlay.AnswerDeviation;

        return _state.QuestionPlay.AnswerType switch
        {
            AnswerType.Options => playerAnswer == rightAnswer,
            AnswerType.Number => AnswerChecker.IsNumberAnswerRight(playerAnswer, rightAnswer, deviation),
            AnswerType.Point => AnswerChecker.IsPointAnswerRight(playerAnswer, rightAnswer, Math.Max(0.02, deviation)),
            AnswerType.Client => !answerIsWrongByDefault,
            // Text
            _ => FindAnswerVerdict(playerIndex, playerAnswer) is (bool, double) verdict
                ? verdict.IsRight
                : AnswerChecker.IsAnswerRight(playerAnswer, rightAnswers),
        };
    }

    private void AnnounceStake()
    {
        AnnounceStakeCore();
        ScheduleExecution(Tasks.Announce, 15);
    }

    private void AnnounceStakeCore()
    {
        var answerer = _state.Answerer;

        if (answerer == null)
        {
            throw new ArgumentException($"{nameof(answerer)} == null", nameof(answerer));
        }

        var stake = answerer.PersonalStake;

        if (_state.PlayerIsRight)
        {
            AddRightSum(answerer, stake);
        }
        else
        {
            SubtractWrongSum(answerer, stake);
        }

        _actions.OnPlayerOutcome(_state.AnswererIndex, _state.PlayerIsRight, stake);
        _actions.InformSums();

        _actions.SendMessageWithArgs(Messages.PersonStake, _state.AnswererIndex, 1, stake);
    }

    private void AskHiddenStakes()
    {
        var s = GetRandomString(LO[nameof(R.MakeStake)]);
        _actions.ShowmanReplic(s);

        _state.HiddenStakerCount = 0;
        var stakers = new List<(string, StakeSettings)>();

        for (var i = 0; i < _state.Players.Count; i++)
        {
            if (_state.QuestionPlay.AnswererIndicies.Contains(i))
            {
                if (_state.Players[i].Sum <= 1)
                {
                    _state.Players[i].PersonalStake = 1; // only one choice
                    _actions.SendMessageWithArgs(Messages.PersonFinalStake, i);
                    continue;
                }

                _state.Players[i].PersonalStake = -1;
                _state.HiddenStakerCount++;

                stakers.Add((_state.Players[i].Name, new(1, _state.Players[i].Sum, 1)));
            }
        }

        if (_state.HiddenStakerCount == 0)
        {
            ProceedToHiddenStakesQuestion();
            return;
        }

        _state.IsOralNow = false;
        _state.StakeModes = StakeModes.Stake;
        AskToMakeStake(StakeReason.Hidden, stakers);

        var waitTime = _state.TimeSettings.StakeMaking * 10;
        ScheduleExecution(Tasks.WaitHiddenStake, waitTime);
        WaitFor(DecisionType.HiddenStakeMaking, waitTime, -2);
    }

    private void WaitDelete()
    {
        _actions.Cancel(_state.ActivePlayer.Name);

        if (_state.IsOralNow)
        {
            _actions.Cancel(_state.ShowMan.Name);
        }

        _actions.SendMessageWithArgs(Messages.Timer, 2, MessageParams.Timer_Stop);

        _state.ThemeIndexToDelete = _state.TInfo.RoundInfo.SelectRandom(item => item.Name != null);

        OnDecision();
    }

    private void Winner()
    {
        if (!_state.HiddenPersons)
        {
            var winnerScore = _state.Players.Max(player => player.Sum);
            var winnerCount = _state.Players.Count(player => player.Sum == winnerScore);

            if (winnerCount == 1)
            {
                for (var i = 0; i < _state.Players.Count; i++)
                {
                    if (_state.Players[i].Sum == winnerScore)
                    {
                        _actions.SendMessageWithArgs(Messages.Winner, i);
                        break;
                    }
                }
            }
            else
            {
                _actions.SendMessageWithArgs(Messages.Winner, -1);
            }
        }

        ScheduleExecution(Tasks.GoodLuck, _state.Rules.Managed ? 1 : 20 + Random.Shared.Next(10), force: true);
    }

    private void AskToTry(int arg)
    {
        if (_state.Players.All(p => !p.CanPress))
        {
            ScheduleExecution(Tasks.WaitTry, 3, force: true);
            return;
        }

        var resumePressing = arg == 1;

        if (_state.Rules.FalseStart || resumePressing)
        {
            _actions.SendMessage(Messages.Try);
        }

        SendTryToPlayers();

        var maxTime = (_state.QuestionPlay.AnswerDuration ?? _state.TimeSettings.ButtonPressing) * 10;

        _state.TimerStartTime[1] = DateTime.UtcNow;
        _state.IsThinking = true;

        if (resumePressing)
        {
            _actions.SendMessageWithArgs(Messages.Timer, 1, MessageParams.Timer_Resume);
        }
        else
        {
            _actions.SendMessageWithArgs(Messages.Timer, 1, MessageParams.Timer_Go, maxTime);
        }

        _state.Decision = DecisionType.Pressing;

        ScheduleExecution(Tasks.WaitTry, Math.Max(maxTime - _state.TimeThinking, 10));
    }

    private void SendTryToPlayers()
    {
        for (var i = 0; i < _state.Players.Count; i++)
        {
            if (_state.Players[i].CanPress)
            {
                _actions.SendMessage(Messages.YouTry, _state.Players[i].Name);
            }
        }
    }

    private void WaitChoose()
    {
        _actions.Cancel(_state.Chooser.Name);

        if (_state.IsOralNow)
        {
            _actions.Cancel(_state.ShowMan.Name);
        }

        var canChooseTheme = _state.TInfo.RoundInfo.Select(t => t.Questions.Any(QuestionHelper.IsActive)).ToArray();
        var numberOfThemes = canChooseTheme.Count(can => can);

        if (numberOfThemes == 0)
        {
            throw new Exception($"numberOfThemes == 0! GetRoundActiveQuestionsCount: {GetRoundActiveQuestionsCount()}");
        }

        // Random theme index selection
        var k1 = Random.Shared.Next(numberOfThemes);
        var i = -1;

        do if (canChooseTheme[++i]) k1--; while (k1 >= 0);

        var theme = _state.TInfo.RoundInfo[i];
        var numberOfQuestions = theme.Questions.Count(QuestionHelper.IsActive);

        // Random question index selection
        var k2 = Random.Shared.Next(numberOfQuestions);
        var j = -1;

        do if (theme.Questions[++j].IsActive()) k2--; while (k2 >= 0);

        _state.ThemeIndex = i;
        _state.QuestionIndex = j;

        OnDecision();
    }

    private void OnQuestionStartInfo(int arg)
    {
        var authors = _state.PackageDoc.ResolveAuthors(_state.Question.Info.Authors);

        if (authors.Length > 0)
        {
            var msg = new MessageBuilder(Messages.QuestionAuthors).AddRange(authors);
            _actions.SendMessage(msg.ToString());
        }

        var themeComments = _state.Theme.Info.Comments.Text;

        if (themeComments.Length > 0)
        {
            _actions.SendMessageWithArgs(Messages.ThemeComments, themeComments.EscapeNewLines()); // TODO: REMOVE: replaced by THEME message
        }

        ScheduleExecution(Tasks.MoveNext, 1, arg + 1, force: true);
    }

    internal void OnQuestionType(string typeName, bool isDefault)
    {
        _state.QuestionTypeSettings.TryGetValue(typeName, out var questionTypeRules);

        var isNoRisk = questionTypeRules?.PenaltyType == PenaltyType.None;

        if (isNoRisk)
        {
            _state.CurPriceWrong = 0;
        }

        _actions.SendVisualMessageWithArgs(Messages.QType, typeName, isDefault, isNoRisk);
        ScheduleExecution(Tasks.MoveNext, isDefault ? 1 : 22, force: true);
    }

    internal void OnUnsupportedQuestion()
    {
        _actions.ShowmanReplicNew(MessageCode.UnsupportedQuestion);
        _state.SkipQuestion?.Invoke();
        ScheduleExecution(Tasks.MoveNext, 150, 1);
    }

    private void PrintPartial()
    {
        var text = _state.Text;

        // TODO: try to avoid getting here when such condition is met
        if (_state.TextLength >= text.Length)
        {
            _state.TimeThinking = 0.0;
            ScheduleExecution(Tasks.MoveNext, 1, force: true);
            return;
        }

        _state.PartialIterationCounter++;

        var newTextLength = Math.Min(
            _state.InitialPartialTextLength
                + (int)(_state.Rules.ReadingSpeed * PartialPrintFrequencyPerSecond * _state.PartialIterationCounter),
            text.Length);

        if (newTextLength > _state.TextLength)
        {
            var printingLength = newTextLength - _state.TextLength;

            // Align to next space position
            while (_state.TextLength + printingLength < text.Length && !char.IsWhiteSpace(text[_state.TextLength + printingLength]))
            {
                printingLength++;
            }

            var subText = text.Substring(_state.TextLength, printingLength);

            _actions.SendMessageWithArgs(Messages.ContentAppend, ContentPlacements.Screen, 0, ContentTypes.Text, subText.EscapeNewLines());

            _state.TextLength += printingLength;
        }

        if (_state.TextLength < text.Length)
        {
            _state.AtomTime -= (int)(10 * PartialPrintFrequencyPerSecond);
            ScheduleExecution(Tasks.PrintPartial, 10 * PartialPrintFrequencyPerSecond, force: true);
        }
        else
        {
            _state.TimeThinking = 0.0;
            ScheduleExecution(Tasks.MoveNext, Math.Max(_state.AtomTime, 10));
        }
    }

    private void QuestionSourcesAndComments()
    {
        var informed = false;

        var textTime = 1;

        _actions.SendMessageWithArgs(Messages.QuestionEnd); // Should be here because only here question is fully processed

        var sources = _state.PackageDoc.ResolveSources(_state.Question.Info.Sources);

        if (sources.Count > 0)
        {
            var msg = new MessageBuilder(Messages.QuestionSources).AddRange(sources);
            _actions.SendMessage(msg.Build());
        }

        var comments = _state.Question.Info.Comments.Text;

        if (comments.Length > 0)
        {
            _actions.SendVisualMessageWithArgs(Messages.QuestionComments, comments.EscapeNewLines());
            textTime = GetReadingDurationForTextLength(comments.Length);
            informed = true;
        }

        ScheduleExecution(Tasks.MoveNext, textTime, force: !informed);
    }

    private int GetReadingDurationForTextLength(int textLength)
    {
        var readingSpeed = Math.Max(1, _state.Rules.ReadingSpeed);
        return Math.Max(1, 10 * textLength / readingSpeed);
    }

    internal void Announce()
    {
        if (_state.AnnouncedAnswerersEnumerator == null || !_state.AnnouncedAnswerersEnumerator.MoveNext())
        {
            ScheduleExecution(Tasks.MoveNext, 15, 1, true);
            return;
        }

        var answererIndex = _state.AnnouncedAnswerersEnumerator.Current;

        if (_state.QuestionPlay.IsRace && !IsRaceAnswerAccepted(answererIndex))
        {
            _actions.SendMessageWithArgs(Messages.Pass, answererIndex);
            ScheduleExecution(Tasks.Announce, 1, force: true);
            return;
        }

        _state.AnswererIndex = answererIndex;
        var playerAnswer = _state.Answerer?.Answer;

        _actions.OnPlayerAnswer(answererIndex, playerAnswer ?? "");

        if (ValidateAfterRightAnswer)
        {
            ScheduleExecution(Tasks.Announce, 25, force: true);
        }
        else
        {
            ScheduleExecution(Tasks.AskRight, _state.HiddenPersons ? 1 : 35, force: true);
        }
    }

    internal bool PrepareForAskAnswer()
    {
        var buttonPressMode = _state.Rules.ButtonPressMode;

        if (buttonPressMode == SI.Contracts.ButtonPressMode.RandomWithinInterval)
        {
            // Filter out disconnected players and vacant seats
            _state.PendingAnswererIndicies.RemoveAll(i =>
                i < 0 || i >= _state.Players.Count ||
                !_state.Players[i].IsConnected ||
                _state.Players[i].Name == Constants.FreePlace);

            // If all pressing players have disconnected, continue the question
            if (_state.PendingAnswererIndicies.Count == 0)
            {
                DumpButtonPressError("_data.PendingAnswererIndicies.Count == 0");
                return false;
            }

            _answererRandomizer.SetPlayersCount(_state.Players.Count(player => player.IsConnected));

            var candidates = _state.PendingAnswererIndicies
                .Select(i => _state.Players[i].Name)
                .ToList();

            // IMPORTANT: The randomizer must be called even with a single candidate
            // so that they are recorded as the previous winner.
            var winnerName = _answererRandomizer.ChooseAnswerer(candidates);

            _state.PendingAnswererIndex = _state.PendingAnswererIndicies
                .First(i => _state.Players[i].Name == winnerName);
        }

        if (_state.PendingAnswererIndex < 0 || _state.PendingAnswererIndex >= _state.Players.Count)
        {
            DumpButtonPressError($"_data.PendingAnswererIndex = {_state.PendingAnswererIndex}; _data.Players.Count = {_state.Players.Count}");
            return false;
        }

        _state.AnswererIndex = _state.PendingAnswererIndex;
        _state.QuestionPlay.SetSingleAnswerer(_state.PendingAnswererIndex);

        if (!_state.Rules.FalseStart)
        {
            // Stop question reading
            if (!_state.IsQuestionFinished)
            {
                var timeDiff = (int)DateTime.UtcNow.Subtract(_state.AtomStart).TotalSeconds * 10;
                _state.AtomTime = Math.Max(1, _state.AtomTime - timeDiff);
            }
        }

        if (_state.IsThinking)
        {
            var startTime = _state.TimerStartTime[1];
            var currentTime = DateTime.UtcNow;

            _state.TimeThinking += currentTime.Subtract(startTime).TotalMilliseconds / 100;
        }

        var answerer = _state.Answerer;

        if (answerer == null)
        {
            DumpButtonPressError("answerer == null");
            return false;
        }

        answerer.CanPress = false;

        _state.IsThinking = false;

        _actions.SendMessageWithArgs(Messages.Timer, 1, MessageParams.Timer_Pause, (int)_state.TimeThinking);

        _state.IsPlayingMediaPaused = _state.IsPlayingMedia;
        _state.IsPlayingMedia = false;

        return true;
    }

    internal void DumpButtonPressError(string reason)
    {
        var pressMode = _state.Rules.ButtonPressMode;
        _state.Host.SendError(new Exception($"{reason} {pressMode}"));
    }

    private void OnStartGame()
    {
        _actions.ShowmanReplicNew(MessageCode.ShowmanGreeting);
        ScheduleExecution(Tasks.MoveNext, 20, 0);
    }

    private void OnAskToSelectTheme()
    {
        if (_state.ChooserIndex == -1)
        {
            _state.ChooserIndex = DetectPlayerIndexWithLowestSum();
        }

        if (_state.Chooser == null)
        {
            throw new Exception("_data.Chooser == null");
        }

        _actions.ShowmanReplicNew(MessageCode.SelectTheme, _state.Chooser.Name);

        _state.ThemeIndex = -1;

        var time = _state.TimeSettings.ThemeSelection * 10;
        var message = new MessageBuilder(Messages.AskSelectTheme).Add('+').AddRange(_state.ThemeSelectionOptions.Cast<object>()).ToString();
        _state.IsOralNow = _state.IsOral && _state.Chooser.IsHuman;

        if (_state.IsOralNow)
        {
            _actions.SendMessage(message, _state.ShowMan.Name);
        }
        else if (!_state.Chooser.IsConnected)
        {
            time = 20;
        }

        if (CanPlayerAct())
        {
            _actions.SendMessage(message, _state.Chooser.Name);
        }

        ScheduleExecution(Tasks.WaitSelectTheme, time);
        WaitFor(DecisionType.ThemeSelection, time, _state.ChooserIndex);
    }

    private void OnWaitSelectTheme()
    {
        if (_state.Chooser != null)
        {
            _actions.Cancel(_state.Chooser.Name);
        }

        if (_state.IsOralNow)
        {
            _actions.Cancel(_state.ShowMan.Name);
        }

        _state.ThemeIndex = _state.ThemeSelectionOptions.ElementAt(Random.Shared.Next(_state.ThemeSelectionOptions.Count));
        OnDecision();
    }

    internal void SwitchChooser()
    {
        _state.ChooserIndex = (_state.ChooserIndex + 1) % _state.Players.Count;
        _actions.SendMessageWithArgs(Messages.SetChooser, _state.ChooserIndex);
    }

    private void OnAskToSelectQuestion()
    {
        _actions.InformSums();
        _actions.SendVisualMessage(Messages.ShowTable);

        if (_state.Chooser == null)
        {
            throw new Exception("_data.Chooser == null");
        }

        if (_actions.Client.CurrentNode == null)
        {
            throw new Exception("_actor.Client.CurrentServer == null");
        }

        var activeQuestionsCount = GetRoundActiveQuestionsCount();

        if (activeQuestionsCount == 0)
        {
            throw new Exception($"activeQuestionsCount == 0 {Engine.Stage}");
        }

        _actions.ShowmanReplicNew(MessageCode.SelectQuestion, _state.Chooser.Name);

        _state.ThemeIndex = -1;
        _state.QuestionIndex = -1;

        int time;

        if (activeQuestionsCount > 1)
        {
            time = _state.TimeSettings.QuestionSelection * 10;

            var message = $"{Messages.Choose}{Message.ArgsSeparatorChar}1";
            _state.IsOralNow = _state.IsOral && _state.Chooser.IsHuman;

            if (_state.IsOralNow)
            {
                _actions.SendMessage(message, _state.ShowMan.Name);
            }
            else if (!_state.Chooser.IsConnected)
            {
                time = 20;
            }

            if (CanPlayerAct())
            {
                _actions.SendMessage(message, _state.Chooser.Name);
            }
        }
        else
        {
            time = 20;
        }

        ScheduleExecution(Tasks.WaitChoose, time);
        WaitFor(DecisionType.QuestionSelection, time, _state.ChooserIndex);
    }

    internal bool CanPlayerAct() => !_state.IsOralNow || _state.Rules.OralPlayersActions;

    private void AskToSelectQuestionAnswerer()
    {
        if (_state.Chooser == null)
        {
            throw new Exception("_data.Chooser == null");
        }

        _actions.ShowmanReplicNew(MessageCode.SelectPlayer, _state.Chooser.Name);
        _state.AnswererIndex = -1;

        var waitTime = _state.TimeSettings.PlayerSelection * 10;

        _state.IsOralNow = _state.IsOral && _state.Chooser.IsHuman;
        var playerSelectors = new List<string>();

        if (_state.IsOralNow)
        {
            playerSelectors.Add(_state.ShowMan.Name);
        }
        else if (!_state.Chooser.IsConnected)
        {
            waitTime = 20;
        }

        if (CanPlayerAct() && _state.Chooser != null)
        {
            playerSelectors.Add(_state.Chooser.Name);
        }

        AskToSelectPlayer(SelectPlayerReason.Answerer, playerSelectors.ToArray());
        ScheduleExecution(Tasks.WaitQuestionAnswererSelection, waitTime);
        WaitFor(DecisionType.QuestionAnswererSelection, waitTime, _state.ChooserIndex);
    }

    /// <summary>
    /// Finds players with minimum sum.
    /// If there is only one player, they got the move.
    /// Otherwise ask showman to select moving player.
    /// </summary>
    private void GiveMoveToPlayerWithMinimumScore()
    {
        var candidates = GetLowestSumPlayerIndices();

        if (candidates.Count == 1)
        {
            _state.ChooserIndex = candidates[0];
            _state.IsWaiting = true;
            _state.Decision = DecisionType.StarterChoosing;
            OnDecision();
        }
        else if (!_state.ShowMan.IsConnected || _state.HiddenPersons)
        {
            _state.ChooserIndex = candidates[Random.Shared.Next(candidates.Count)];
            _state.IsWaiting = true;
            _state.Decision = DecisionType.StarterChoosing;
            OnDecision();
        }
        else
        {
            for (var i = 0; i < _state.Players.Count; i++)
            {
                _state.Players[i].Flag = candidates.Contains(i);
            }

            _actions.SendVisualMessage(Messages.ShowTable); // Everybody will see the table during showman's decision
            _state.ChooserIndex = -1;

            AskToSelectPlayer(SelectPlayerReason.Chooser, _state.ShowMan.Name);

            var waitTime = _state.TimeSettings.ShowmanDecision * 10;
            ScheduleExecution(Tasks.WaitFirst, waitTime);
            WaitFor(DecisionType.StarterChoosing, waitTime, -1);
        }
    }

    private void AskToSelectPlayer(SelectPlayerReason reason, params string[] selectors)
    {
        var msg = new MessageBuilder(Messages.AskSelectPlayer, reason);

        for (var i = 0; i < _state.Players.Count; i++)
        {
            msg.Add(_state.Players[i].Flag ? '+' : '-');
        }

        foreach (var selector in selectors)
        {
            _actions.SendMessage(msg.ToString(), selector);
        }

        _state.DecisionMakers.Clear();
        _state.DecisionMakers.AddRange(selectors);
    }

    /// <summary>
    /// Finds the verdict the showman has already given to the current answerer answer.
    /// </summary>
    private (bool IsRight, double Factor)? FindAnswerVerdict()
    {
        var answer = _state.Answerer?.Answer;

        if (answer == null)
        {
            return null;
        }

        return FindAnswerVerdict(_state.AnswererIndex, answer);
    }

    /// <summary>
    /// Finds the verdict the showman has already given to the player answer.
    /// </summary>
    /// <param name="playerIndex">Index of the player that has provided the answer.</param>
    /// <param name="answer">Player answer.</param>
    private (bool IsRight, double Factor)? FindAnswerVerdict(int playerIndex, string answer)
    {
        var validation = _state.Rules.ValidateEqualAnswersSeparately
            ? _state.QuestionPlay.Validations.FirstOrDefault(
                validation => validation.PlayerIndex == playerIndex && validation.Answer == answer)
            : _state.QuestionPlay.Validations.FirstOrDefault(validation => validation.Answer == answer);

        return validation?.Verdict;
    }

    private void AskRight()
    {
        if (_state.Answerer == null)
        {
            throw new InvalidOperationException("Answerer is null");
        }

        if (_state.QuestionPlay.AnswerType == AnswerType.Options)
        {
            _state.IsWaiting = true;
            _state.Decision = DecisionType.AnswerValidating;

            var rightAnswer = _state.Question?.Right.FirstOrDefault() ?? "";
            var playerAnswer = _state.Answerer.Answer ?? "";

            _state.Answerer.AnswerIsRight = playerAnswer == rightAnswer;
            _state.Answerer.AnswerValidationFactor = 1.0;
            _state.ShowmanDecision = true;

            OnDecision();
        }
        else if (!_state.Answerer.IsHuman || _state.Answerer.AnswerIsWrong || _state.QuestionPlay.AnswerType == AnswerType.Client)
        {
            _state.IsWaiting = true;
            _state.Decision = DecisionType.AnswerValidating;

            _state.Answerer.AnswerIsRight = !_state.Answerer.AnswerIsWrong;
            _state.Answerer.AnswerValidationFactor = 1.0;
            _state.ShowmanDecision = true;

            OnDecision();
        }
        else if (FindAnswerVerdict() is (bool, double) verdict)
        {
            _state.IsWaiting = true;
            _state.Decision = DecisionType.AnswerValidating;

            _state.Answerer.AnswerIsRight = verdict.IsRight;
            _state.Answerer.AnswerValidationFactor = verdict.Factor;
            _state.ShowmanDecision = true;

            OnDecision();
        }
        else if (_state.QuestionPlay.AnswerType == AnswerType.Number)
        {
            _state.IsWaiting = true;
            _state.Decision = DecisionType.AnswerValidating;

            var rightAnswer = _state.Question?.Right.FirstOrDefault() ?? "";
            var playerAnswer = _state.Answerer.Answer ?? "";
            var deviation = _state.QuestionPlay.AnswerDeviation;

            _state.Answerer.AnswerIsRight = AnswerChecker.IsNumberAnswerRight(playerAnswer, rightAnswer, deviation);
            _state.Answerer.AnswerValidationFactor = 1.0;
            _state.ShowmanDecision = true;
            OnDecision();
        }
        else if (_state.QuestionPlay.AnswerType == AnswerType.Point)
        {
            _state.IsWaiting = true;
            _state.Decision = DecisionType.AnswerValidating;

            var rightAnswer = _state.Question?.Right.FirstOrDefault() ?? "";
            var playerAnswer = _state.Answerer.Answer ?? "";
            var deviation = Math.Max(0.02, _state.QuestionPlay.AnswerDeviation);

            _state.Answerer.AnswerIsRight = AnswerChecker.IsPointAnswerRight(playerAnswer, rightAnswer, deviation);
            _state.Answerer.AnswerValidationFactor = 1.0;
            _state.ShowmanDecision = true;
            OnDecision();
        }
        else
        {
            _state.ShowmanDecision = false;

            if (!_state.IsOralNow || HaveMultipleAnswerers())
            {
                SendAnswersInfoToShowman(_state.Answerer.Answer ?? "");
            }

            var waitTime = _state.TimeSettings.ShowmanDecision * 10;
            ScheduleExecution(Tasks.WaitRight, waitTime);
            WaitFor(DecisionType.AnswerValidating, waitTime, -1);
        }
    }

    private void SendAnswersInfoToShowman(string? answer)
    {
        var answerer = _state.Answerer;

        if (answerer == null)
        {
            return;
        }

        _actions.SendMessage(
            BuildValidation2Message(answerer.Name, answer, !_state.QuestionPlay.FlexiblePrice),
            _state.ShowMan.Name);
    }

    internal string BuildValidation2Message(string name, string? answer, bool allowPriceModifications, bool isCheckingForTheRight = true)
    {
        var question = _state.Question ?? throw new InvalidOperationException("Question is null");

        var rightAnswers = question.Right;
        var wrongAnswers = question.Wrong;

        ICollection<string> appellatedAnswers = Array.Empty<string>();

        if (_state.PackageStatisticsProvider != null && !_state.ShowMan.IsHuman)
        {
            appellatedAnswers = _state.PackageStatisticsProvider.GetAppellatedAnswers(
                Engine.RoundIndex,
                _state.ThemeIndex,
                _state.QuestionIndex);
        }

        // TODO: switch to AskValidation message; support oral answer flag; move whole method to _gameActions
        return new MessageBuilder(
            Messages.Validation2,
            name,
            answer ?? "🗣",
            isCheckingForTheRight ? '+' : '-',
            allowPriceModifications ? '+' : '-',
            rightAnswers.Count + appellatedAnswers.Count)
            .AddRange(rightAnswers)
            .AddRange(appellatedAnswers)
            .AddRange(wrongAnswers)
            .Build();
    }

    private void AskAnswer()
    {
        if (HaveMultipleAnswerers())
        {
            var answerTime = _state.QuestionPlay.AnswerDuration ?? _state.TimeSettings.HiddenAnswering;

            _actions.SendMessageWithArgs(Messages.FinalThink, answerTime);

            // Bots cannot play mini-games, and their instant answer would finish the race before people start playing
            var skipBots = _state.QuestionPlay.IsRace && _state.QuestionPlay.AnswerType == AnswerType.Client;
            var answerCount = 0;

            for (var i = 0; i < _state.Players.Count; i++)
            {
                if (_state.QuestionPlay.AnswererIndicies.Contains(i))
                {
                    _state.Players[i].Answer = "";

                    if (skipBots && !_state.Players[i].IsHuman)
                    {
                        _state.Players[i].Flag = false;
                        continue;
                    }

                    _state.Players[i].Flag = true;
                    _actions.AskAnswer(_state.Players[i].Name, _state.QuestionPlay.AnswerType, _state.QuestionPlay.IsRace);
                    answerCount++;
                }
            }

            var waitTime = answerTime * 10;

            _state.AnswerCount = answerCount;
            ScheduleExecution(Tasks.WaitAnswer, waitTime, force: true);
            WaitFor(DecisionType.Answering, waitTime, -2, false);
            return;
        }

        if (_state.Answerer == null)
        {
            ScheduleExecution(Tasks.MoveNext, 10);
            return;
        }

        var useButtons = _state.QuestionPlay.UseButtons;

        if (useButtons)
        {
            _actions.SendMessageWithArgs(Messages.EndTry, _state.AnswererIndex);
        }
        else
        {
            _actions.SendMessageWithArgs(Messages.StopPlay);
        }

        var waitAnswerTime = useButtons ? _state.TimeSettings.Answering * 10 : (_state.QuestionPlay.AnswerDuration ?? _state.TimeSettings.SoloAnswering) * 10;

        var useAnswerOptions = _state.QuestionPlay.AnswerOptions != null;
        var useClientManagedAnswer = _state.QuestionPlay.AnswerType == AnswerType.Client;
        _state.IsOralNow = _state.IsOral && _state.Answerer.IsHuman;

        if (useAnswerOptions || _state.QuestionPlay.AnswerType == AnswerType.Point)
        {
            if (_state.IsOralNow)
            {
                _actions.SendMessage(Messages.Answer, _state.ShowMan.Name);
            }

            if (CanPlayerAct())
            {
                _actions.AskAnswer(_state.Answerer.Name, _state.QuestionPlay.AnswerType);
            }
            else
            {
                _actions.SendMessage(Messages.OralAnswer, _state.Answerer.Name);
            }
        }
        else
        {
            if (useClientManagedAnswer)
            {
                _actions.AskAnswer(_state.Answerer.Name, _state.QuestionPlay.AnswerType);
            }
            else if (_state.IsOralNow)
            {
                // Showman accepts answer orally
                SendAnswersInfoToShowman(null);
                _actions.SendMessage(Messages.OralAnswer, _state.Answerer.Name);
            }
            else // The only place where we do not check CanPlayerAct()
            {
                _actions.AskAnswer(_state.Answerer.Name, _state.QuestionPlay.AnswerType);
            }
        }

        _actions.ShowmanReplicNew(useAnswerOptions ? MessageCode.SelectAnswerOption : MessageCode.Answer, _state.Answerer.Name);

        _state.Answerer.Answer = "";

        var buttonPressMode = _state.Rules.ButtonPressMode;

        if (buttonPressMode != SI.Contracts.ButtonPressMode.FirstWins)
        {
            InformWrongTries();
        }

        _state.AnswerCount = 1;
        ScheduleExecution(Tasks.WaitAnswer, waitAnswerTime);
        WaitFor(DecisionType.Answering, waitAnswerTime, _state.AnswererIndex);
    }

    internal void SendQuestionAnswersToShowman()
    {
        var question = _state.Question;

        if (question == null || _state.QuestionPlay.AnswerOptions != null)
        {
            return;
        }

        var rightAnswers = question.Right;
        var wrongAnswers = question.Wrong;

        ICollection<string> appellatedAnswers = Array.Empty<string>();

        if (_state.PackageStatisticsProvider != null && !_state.ShowMan.IsHuman)
        {
            appellatedAnswers = _state.PackageStatisticsProvider.GetAppellatedAnswers(
                Engine.RoundIndex,
                _state.ThemeIndex,
                _state.QuestionIndex);
        }

        var message = new MessageBuilder(Messages.QuestionAnswers, rightAnswers.Count + appellatedAnswers.Count)
            .AddRange(rightAnswers)
            .AddRange(appellatedAnswers)
            .AddRange(wrongAnswers)
            .Build();

        _actions.SendMessage(message, _state.ShowMan.Name);
    }

    private void InformWrongTries()
    {
        for (var i = 0; i < _state.PendingAnswererIndicies.Count; i++)
        {
            var playerIndex = _state.PendingAnswererIndicies[i];

            if (playerIndex == _state.PendingAnswererIndex)
            {
                continue;
            }

            _actions.SendMessageWithArgs(Messages.PlayerState, PlayerState.Lost, playerIndex);
        }
    }

    private void AskToDelete()
    {
        int playerIndex = -1;

        try
        {
            _state.ThemeDeleters.MoveNext();
            var currentDeleter = _state.ThemeDeleters.Current;

            if (currentDeleter.PlayerIndex == -1)
            {
                var indicies = currentDeleter.PossibleIndicies;

                if (indicies.Count > 1)
                {
                    RequestForCurrentDeleter(indicies);
                    return;
                }
                else if (indicies.Count == 0)
                {
                    throw new Exception("indicies.Count == 0: " + _state.ThemeDeleters.GetRemoveLog());
                }

                currentDeleter.SetIndex(indicies.First());
            }

            playerIndex = currentDeleter.PlayerIndex;

            if (playerIndex < -1 || playerIndex >= _state.Players.Count)
            {
                throw new ArgumentException($"{nameof(playerIndex)}: {_state.ThemeDeleters.GetRemoveLog()}");
            }

            _state.ActivePlayer = _state.Players[playerIndex];

            RequestForThemeDelete();
        }
        catch (Exception exc)
        {
            _state.Host.SendError(new Exception(string.Format("AskToDelete {0}/{1}/{2}", _state.ThemeDeleters.Current.PlayerIndex, playerIndex, _state.Players.Count), exc));
        }
    }

    private void RequestForThemeDelete()
    {
        _actions.ShowmanReplicNew(MessageCode.DeleteTheme, _state.ActivePlayer.Name);

        var message = string.Join(Message.ArgsSeparator, Messages.Choose, 2);
        _state.IsOralNow = _state.IsOral && _state.ActivePlayer.IsHuman;

        var waitTime = _state.TimeSettings.ThemeSelection * 10;

        if (_state.IsOralNow)
        {
            _actions.SendMessage(message, _state.ShowMan.Name);
        }
        else if (!_state.ActivePlayer.IsConnected)
        {
            waitTime = 20;
        }

        if (CanPlayerAct())
        {
            _actions.SendMessage(message, _state.ActivePlayer.Name);
        }

        _state.ThemeIndexToDelete = -1;
        ScheduleExecution(Tasks.WaitDelete, waitTime);
        WaitFor(DecisionType.ThemeDeleting, waitTime, _state.Players.IndexOf(_state.ActivePlayer));
    }

    private void RequestForCurrentDeleter(ICollection<int> indicies)
    {
        for (var i = 0; i < _state.Players.Count; i++)
        {
            _state.Players[i].Flag = indicies.Contains(i);
        }

        AskToSelectPlayer(SelectPlayerReason.Deleter, _state.ShowMan.Name);

        var waitTime = _state.TimeSettings.ShowmanDecision * 10;
        ScheduleExecution(Tasks.WaitNext, waitTime, 1);
        WaitFor(DecisionType.NextPersonFinalThemeDeleting, waitTime, -1);
    }

    /// <summary>
    /// Определить следующего ставящего
    /// </summary>
    /// <returns>Стоит ли продолжать выполнение</returns>
    private bool DetectNextStaker()
    {
        var candidatesAll = Enumerable.Range(0, _state.Order.Length).Except(_state.Order).ToArray(); // Незадействованные игроки

        if (_state.OrderIndex < _state.Order.Length - 1)
        {
            // Ещё есть, из кого выбирать

            // Сначала отбросим тех, у кого недостаточно денег для ставки
            var candidates = candidatesAll.Where(n => _state.Players[n].StakeMaking);

            if (candidates.Count() > 1)
            {
                // У кандидатов должна быть минимальная сумма
                var minSum = candidates.Min(n => _state.Players[n].Sum);
                candidates = candidates.Where(n => _state.Players[n].Sum == minSum);
            }

            if (!candidates.Any()) // Никто из оставшихся не может перебить ставку
            {
                var ind = _state.OrderIndex;

                if (_state.OrderIndex + candidatesAll.Length > _state.Order.Length)
                {
                    throw new InvalidOperationException(
                        $"Invalid order index. Order index: {_state.OrderIndex}; " +
                        $"candidates length: {candidatesAll.Length}; order length: {_state.Order.Length}");
                }

                for (var i = 0; i < candidatesAll.Length; i++)
                {
                    _state.Order[ind + i] = candidatesAll[i];
                    CheckOrder(ind + i);
                    _state.Players[candidatesAll[i]].StakeMaking = false;
                }

                var passMsg = new MessageBuilder(Messages.PlayerState, PlayerState.Pass).AddRange(candidatesAll.Select(i => (object)i));
                _actions.SendMessage(passMsg.ToString());

                if (TryDetectStakesWinner())
                {
                    return false;
                }

                _state.OrderIndex = -1;
                AskStake(false);
                return false;
            }

            _state.IsWaiting = false;

            if (candidates.Count() == 1)
            {
                _state.Order[_state.OrderIndex] = candidates.First();
                CheckOrder(_state.OrderIndex);
            }
            else
            {
                // Showman should choose the next staker
                for (var i = 0; i < _state.Players.Count; i++)
                {
                    _state.Players[i].Flag = candidates.Contains(i);
                }

                AskToSelectPlayer(SelectPlayerReason.Staker, _state.ShowMan.Name);
                _state.OrderHistory.AppendLine("Asking showman for the next staker");

                var time = _state.TimeSettings.ShowmanDecision * 10;
                ScheduleExecution(Tasks.WaitNext, time);
                WaitFor(DecisionType.NextPersonStakeMaking, time, -1);
                return false;
            }
        }
        else
        {
            // Остался последний игрок, выбор очевиден
            var leftIndex = candidatesAll[0];
            _state.Order[_state.OrderIndex] = leftIndex;
            CheckOrder(_state.OrderIndex);
        }

        return true;
    }

    public void CheckOrder(int index)
    {
        if (index < 0 || index >= _state.Order.Length)
        {
            throw new ArgumentException($"Value {index} must be in [0; {_state.Order.Length}]", nameof(index));
        }

        var checkedValue = _state.Order[index];

        if (checkedValue == -1)
        {
            throw new Exception("_data.Order[index] == -1");
        }

        for (var i = 0; i < _state.Order.Length; i++)
        {
            var value = _state.Order[i];

            if (value == -1 || i == index)
            {
                continue;
            }

            if (checkedValue == value)
            {
                throw new Exception($"_data.Order contains at least two occurences of {checkedValue}!");
            }
        }
    }

    private void AskStake(bool canDetectNextStakerGuard)
    {
        var cost = _state.Question.Price;

        try
        {
            _state.OrderHistory
                .Append($"AskStake: Order = {string.Join(",", _state.Order)};")
                .Append($" OrderIndex = {_state.OrderIndex};")
                .Append($" StakeMaking = {string.Join(",", _state.Players.Select(p => p.StakeMaking))}")
                .AppendLine();

            IncrementOrderIndex();

            if (_state.Order[_state.OrderIndex] == -1) // Необходимо определить следующего ставящего
            {
                if (!canDetectNextStakerGuard)
                {
                    throw new Exception("!canDetectNextStaker");
                }

                if (!DetectNextStaker())
                {
                    return;
                }

                _state.OrderHistory.Append($"NextStaker = {_state.Order[_state.OrderIndex]}").AppendLine();
            }

            var playerIndex = _state.Order[_state.OrderIndex];

            var others = _state.Players.Where((p, index) => index != playerIndex); // Other players

            if (others.All(p => !p.StakeMaking) && _state.Stake > -1) // Others cannot make stakes
            {
                // Staker cannot raise anymore
                ScheduleExecution(Tasks.AnnounceStakesWinner, 10);
                return;
            }

            if (playerIndex < 0 || playerIndex >= _state.Players.Count)
            {
                throw new ArgumentException($"Bad {nameof(playerIndex)} value {playerIndex}! It must be in [0; {_state.Players.Count - 1}]");
            }

            var activePlayer = _state.Players[playerIndex];
            var playerMoney = activePlayer.Sum;

            if (_state.Stake != -1 && playerMoney <= _state.Stake || !activePlayer.StakeMaking) // Could not make stakes
            {
                if (activePlayer.StakeMaking)
                {
                    activePlayer.StakeMaking = false;
                    _actions.SendMessageWithArgs(Messages.PersonStake, playerIndex, 2);
                }

                if (TryDetectStakesWinner())
                {
                    return;
                }

                ScheduleExecution(Tasks.AskStake, 5);
                return;
            }

            // Detecting possible stake outcomes

            // Only nominal
            if (_state.Stake == -1 && (playerMoney < cost || playerMoney == cost && others.All(p => playerMoney >= p.Sum)))
            {
                _state.Stakes.StakerIndex = playerIndex;
                _state.Stake = cost;
                _actions.SendMessageWithArgs(Messages.PersonStake, playerIndex, 1, cost);
                ScheduleExecution(Tasks.AskStake, 5, force: true);
                return;
            }

            _state.ActivePlayer = activePlayer;
            _state.IsOralNow = _state.IsOral && _state.ActivePlayer.IsHuman;

            var waitTime = _state.TimeSettings.StakeMaking * 10;

            if (CanPlayerAct() && !_state.ActivePlayer.IsConnected)
            {
                waitTime = 20;
            }

            var minimumStakeNew = _state.Stake != -1 ? _state.Stake + _state.StakeStep : cost;
            var minimumStakeAlignedNew = (int)Math.Ceiling((double)minimumStakeNew / _state.StakeStep) * _state.StakeStep;

            _state.StakeModes = StakeModes.AllIn;

            if (_state.Stake != -1)
            {
                _state.StakeModes |= StakeModes.Pass;
            }

            if (!_state.AllIn && playerMoney >= minimumStakeAlignedNew)
            {
                _state.StakeModes |= StakeModes.Stake;
            }

            var stakeLimit = new StakeSettings(minimumStakeAlignedNew, _state.ActivePlayer.Sum, _state.StakeStep);
            AskToMakeStake(StakeReason.HighestPlays, _state.ActivePlayer.Name, stakeLimit);

            _state.StakeType = null;
            _state.StakeSum = -1;
            ScheduleExecution(Tasks.WaitStake, waitTime);
            WaitFor(DecisionType.StakeMaking, waitTime, _state.Players.IndexOf(_state.ActivePlayer));
        }
        catch (Exception exc)
        {
            var orders = string.Join(",", _state.Order);
            var sums = string.Join(",", _state.Players.Select(p => p.Sum));
            var stakeMaking = string.Join(",", _state.Players.Select(p => p.StakeMaking));
            throw new Exception($"AskStake error {sums} {stakeMaking} {orders} {_state.Stake} {_state.OrderIndex} {_state.Players.Count} {_state.OrderHistory}", exc);
        }
    }

    internal bool TryDetectStakesWinner()
    {
        var stakerCount = _state.Players.Count(p => p.StakeMaking);

        if (stakerCount == 1) // Answerer is detected
        {
            for (var i = 0; i < _state.Players.Count; i++)
            {
                if (_state.Players[i].StakeMaking)
                {
                    _state.Stakes.StakerIndex = i;
                }
            }

            PlanExecution(Tasks.AnnounceStakesWinner, 10); // Using PlanExecution() as we could be interrupting normal flow
            return true;
        }

        return false;
    }

    private void AskToMakeStake(StakeReason reason, string name, StakeSettings limit)
    {
        _actions.ShowmanReplicNew(MessageCode.MakeStake, name);
        AskToMakeStake(reason, new[] { (name, limit) });
    }

    private void AskToMakeStake(StakeReason reason, IEnumerable<(string name, StakeSettings limit)> persons)
    {
        _state.DecisionMakers.Clear();
        _state.StakeLimits.Clear();

        foreach (var (name, limit) in persons)
        {
            var stakeMessage = new MessageBuilder(Messages.AskStake, _state.StakeModes, limit.Minimum, limit.Maximum, limit.Step, reason);

            if (CanPlayerAct())
            {
                _actions.SendMessage(stakeMessage.Build(), name);
            }

            if (_state.IsOralNow)
            {
                stakeMessage.Add(name);
                _actions.SendMessage(stakeMessage.Build(), _state.ShowMan.Name);
            }

            _state.DecisionMakers.Add(name);
            _state.StakeLimits[name] = limit;
        }

        if (_state.IsOralNow)
        {
            _state.DecisionMakers.Add(_state.ShowMan.Name);
        }
    }

    private void IncrementOrderIndex()
    {
        var breakerGuard = 20; // Temp var

        var initialOrderIndex = _state.OrderIndex == -1 ? _state.Order.Length - 1 : _state.OrderIndex;

        // TODO: Rewrite as for
        do
        {
            _state.OrderIndex++;

            if (_state.OrderIndex == _state.Order.Length)
            {
                _state.OrderIndex = 0;
            }

            breakerGuard--;

            if (breakerGuard == 0)
            {
                throw new Exception($"{nameof(breakerGuard)} == {breakerGuard} ({initialOrderIndex})");
            }

        } while (_state.OrderIndex != initialOrderIndex &&
            _state.Order[_state.OrderIndex] != -1 &&
            !_state.Players[_state.Order[_state.OrderIndex]].StakeMaking);

        if (_state.OrderIndex == initialOrderIndex)
        {
            throw new Exception($"{nameof(_state.OrderIndex)} == {nameof(initialOrderIndex)} ({initialOrderIndex})");
        }

        _state.OrderHistory.AppendFormat("New order index: {0}", _state.OrderIndex).AppendLine();
    }

    private void OnStartAppellation()
    {
        if (_state.AppelaerIndex < 0 ||
            _state.AppelaerIndex >= _state.Players.Count ||
            _state.AppellationCallerIndex != -1 && (_state.AppellationCallerIndex < 0 || _state.AppellationCallerIndex >= _state.Players.Count))
        {
            _tasksHistory.AddLogEntry($"OnStartAppellation resumed ({_taskRunner.PrintOldTasks()})");
            ResumeExecution(40);
            return;
        }

        _actions.SendMessageWithArgs(Messages.Appellation, '+');

        var appelaer = _state.Players[_state.AppelaerIndex];
        var isAppellationForRightAnswer = _state.AppellationCallerIndex == -1;
        var appellationSource = isAppellationForRightAnswer ? appelaer : _state.Players[_state.AppellationCallerIndex];

        _actions.ShowmanReplicNew(isAppellationForRightAnswer ? MessageCode.AppellationFor : MessageCode.AppellationAgainst, appellationSource, appelaer);

        var validation2Message = BuildValidation2Message(appelaer.Name, appelaer.Answer ?? "", false, isAppellationForRightAnswer);

        _state.AppellationAwaitedVoteCount = 0;
        _state.AppellationTotalVoteCount = _state.Players.Count(p => p.IsConnected) + 1; // players and showman
        _state.AppellationPositiveVoteCount = 0;
        _state.AppellationNegativeVoteCount = 0;

        // Showman vote
        if (isAppellationForRightAnswer)
        {
            _state.AppellationNegativeVoteCount++;
        }
        else
        {
            _state.AppellationPositiveVoteCount++;
        }

        for (var i = 0; i < _state.Players.Count; i++)
        {
            if (i == _state.AppelaerIndex)
            {
                _state.Players[i].AppellationFlag = false;
                _state.AppellationPositiveVoteCount++;
            }
            else if (!isAppellationForRightAnswer && i == _state.AppellationCallerIndex)
            {
                _state.Players[i].AppellationFlag = false;
                _state.AppellationNegativeVoteCount++;
                _actions.SendMessageWithArgs(Messages.PlayerState, PlayerState.HasAnswered, i);
            }
            else if (_state.Players[i].IsConnected)
            {
                _state.AppellationAwaitedVoteCount++;
                _state.Players[i].AppellationFlag = true;
                _actions.SendMessage(validation2Message, _state.Players[i].Name);
            }
        }

        var waitTime = _state.AppellationAwaitedVoteCount > 0 ? _state.TimeSettings.Appellation * 10 : 1;
        ScheduleExecution(Tasks.WaitAppellationDecision, waitTime);
        WaitFor(DecisionType.Appellation, waitTime, -2);
    }

    internal int ResumeExecution(int resumeTime = 0) => _taskRunner.ResumeExecution(resumeTime, ShouldRunTimer());

    private void OnCheckAppellation()
    {
        try
        {
            if (_state.AppelaerIndex < 0 || _state.AppelaerIndex >= _state.Players.Count)
            {
                _tasksHistory.AddLogEntry($"CheckAppellation resumed ({_taskRunner.PrintOldTasks()})");
                return;
            }

            var votingForRight = _state.AppellationCallerIndex == -1;
            var positiveVoteCount = _state.AppellationPositiveVoteCount;
            var negativeVoteCount = _state.AppellationNegativeVoteCount;

            if (votingForRight && positiveVoteCount <= negativeVoteCount || !votingForRight && positiveVoteCount >= negativeVoteCount)
            {
                _actions.ShowmanReplic($"{LO[nameof(R.ApellationDenied)]}!");
                _actions.ShowmanReplicNew(MessageCode.AppellationRejected);
                _tasksHistory.AddLogEntry($"CheckAppellation denied and resumed normally ({_taskRunner.PrintOldTasks()})");
                return;
            }

            // Commit appellation
            _actions.ShowmanReplic($"{LO[nameof(R.ApellationAccepted)]}!");
            _actions.ShowmanReplicNew(MessageCode.AppellationAccepted);

            if (votingForRight)
            {
                ApplyAppellationForRightAnswer();
            }

            UpdatePlayersSumsAfterAppellation(votingForRight);

            _actions.InformSums();

            _tasksHistory.AddLogEntry($"CheckAppellation resumed normally ({_taskRunner.PrintOldTasks()})");
        }
        finally
        {
            if (_state.QuestionPlay.AppellationIndex >= _state.QuestionPlay.Appellations.Count || !ProcessNextAppellationRequest(false))
            {
                _actions.SendMessageWithArgs(Messages.Appellation, '-');
                ResumeExecution(40);
            }
            else
            {
                ScheduleExecution(Tasks.StartAppellation, 10);
            }
        }
    }

    private void ApplyAppellationForRightAnswer()
    {
        var appelaer = _state.Players[_state.AppelaerIndex];

        var themeName = _state.Theme.Name;
        var questionText = GetCurrentQuestionReportText();

        // Add appellated answer to game report
        var answerInfo = _state.GameResultInfo.RejectedAnswers.FirstOrDefault(
            answer =>
                answer.ThemeName == themeName
                && answer.QuestionText == questionText
                && answer.ReportText == appelaer.Answer);

        if (answerInfo != null)
        {
            _state.GameResultInfo.RejectedAnswers.Remove(answerInfo);
        }

        _state.GameResultInfo.ApellatedAnswers.Add(new QuestionReport
        {
            ThemeName = themeName,
            QuestionText = questionText,
            ReportText = appelaer.Answer
        });
    }

    private void UpdatePlayersSumsAfterAppellation(bool isVotingForRightAnswer)
    {
        var change = false;
        var singleAnswerer = !HaveMultipleAnswerers();

        var right = new List<object>();
        var wrong = new List<object>();
        var passed = new List<object>();

        // Track for positive appellation cleanup
        var appelaerHistoryIndex = -1;

        for (var i = 0; i < _state.QuestionHistory.Count; i++)
        {
            var historyItem = _state.QuestionHistory[i];
            var index = historyItem.PlayerIndex;

            if (index < 0 || index >= _state.Players.Count)
            {
                continue;
            }

            var player = _state.Players[index];

            if (isVotingForRightAnswer && singleAnswerer && index != _state.AppelaerIndex)
            {
                if (!change)
                {
                    continue;
                }

                if (historyItem.IsRight)
                {
                    UndoRightSum(player, historyItem.Sum);

                    // Clear all negative appellations when positive outcome is being reverted
                    _state.QuestionPlay.Appellations.RemoveAll(appellation => !appellation.Item2);
                }
                else
                {
                    UndoWrongSum(player, historyItem.Sum);
                }

                passed.Add(index);
            }
            else if (index == _state.AppelaerIndex)
            {
                if (singleAnswerer)
                {
                    change = true;

                    if (historyItem.IsRight)
                    {
                        // Negative appellation: changing right to wrong
                        UndoRightSum(player, historyItem.Sum);
                        SubtractWrongSum(player, _state.CurPriceWrong);

                        wrong.Add(index);
                    }
                    else
                    {
                        // Positive appellation: changing wrong to right
                        appelaerHistoryIndex = i;

                        UndoWrongSum(player, historyItem.Sum);
                        AddRightSum(player, _state.CurPriceRight);

                        right.Add(index);

                        // TODO: that should be handled by question selection strategy
                        if (Engine.CanMoveBack) // Not the beginning of a round
                        {
                            _state.ChooserIndex = index;
                            _actions.SendMessageWithArgs(Messages.SetChooser, _state.ChooserIndex);
                        }
                    }
                }
                else
                {
                    var stake = player.PersonalStake;

                    if (historyItem.IsRight)
                    {
                        UndoRightSum(player, historyItem.Sum);
                        SubtractWrongSum(player, stake);

                        wrong.Add(index);
                    }
                    else
                    {
                        UndoWrongSum(player, historyItem.Sum);
                        AddRightSum(player, stake);

                        right.Add(index);
                    }
                }
            }
        }

        // After processing all players, cleanup for positive appellations
        if (appelaerHistoryIndex >= 0)
        {
            // Collect player indices that will be removed from history
            var removedPlayerIndices = new HashSet<int>();
            for (var i = appelaerHistoryIndex + 1; i < _state.QuestionHistory.Count; i++)
            {
                removedPlayerIndices.Add(_state.QuestionHistory[i].PlayerIndex);
            }

            // Remove all entries after the appelaer from QuestionHistory
            if (_state.QuestionHistory.Count > appelaerHistoryIndex + 1)
            {
                _state.QuestionHistory.RemoveRange(appelaerHistoryIndex + 1, _state.QuestionHistory.Count - appelaerHistoryIndex - 1);
            }

            // Remove pending positive appellations for removed players
            _state.QuestionPlay.Appellations.RemoveAll(appellation =>
            {
                var (appellationSource, isAppellationForRightAnswer) = appellation;

                if (!isAppellationForRightAnswer)
                {
                    // Negative appellations were already cleared if positive outcome was reverted
                    return false;
                }

                // Remove positive appellations for removed players
                for (var i = 0; i < _state.Players.Count; i++)
                {
                    if (_state.Players[i].Name == appellationSource && removedPlayerIndices.Contains(i))
                    {
                        return true;
                    }
                }

                return false;
            });
        }

        if (right.Any())
        {
            var rightMsg = new MessageBuilder(Messages.PlayerState, PlayerState.Right).AddRange(right);
            _actions.SendMessage(rightMsg.ToString());
        }

        if (wrong.Any())
        {
            var wrongMsg = new MessageBuilder(Messages.PlayerState, PlayerState.Wrong).AddRange(wrong);
            _actions.SendMessage(wrongMsg.ToString());
        }

        if (passed.Any())
        {
            var passMsg = new MessageBuilder(Messages.PlayerState, PlayerState.Pass).AddRange(passed);
            _actions.SendMessage(passMsg.ToString());
        }
    }

    private void WaitFor(DecisionType decision, int time, int person, bool isWaiting = true)
    {
        _state.TimerStartTime[2] = DateTime.UtcNow;

        _state.IsWaiting = isWaiting;
        _state.Decision = decision;

        _actions.SendMessageWithArgs(Messages.Timer, 2, MessageParams.Timer_Go, time, person);
    }

    private void OnPackage(Package package, int stage)
    {
        var informed = false;

        var baseTime = 0;

        if (stage == 1)
        {
            var authors = _state.PackageDoc.ResolveAuthors(package.Info.Authors);

            if (package.Name != Constants.RandomIndicator && authors.Length > 0)
            {
                informed = true;
                var msg = new MessageBuilder(Messages.PackageAuthors).AddRange(authors);
                _actions.SendVisualMessage(msg);
                baseTime = 40;
            }
            else
            {
                stage++;
            }
        }

        if (stage == 2)
        {
            var packageName = package.Name == Constants.RandomIndicator ? LO[nameof(R.RandomPackageName)] : package.Name;

            informed = true;

            var messageBuilder = new MessageBuilder(Messages.Package).Add(packageName);

            var logoItem = package.LogoItem;

            if (logoItem != null)
            {
                var (success, globalUri, _, error) = TryShareContent(logoItem);

                if (success && globalUri != null)
                {
                    messageBuilder.Add(ContentTypes.Image).Add(globalUri);
                }
                else if (error != null)
                {
                    messageBuilder.Add(ContentTypes.Text).Add(error);
                }
            }

            _actions.SendVisualMessage(messageBuilder);
            baseTime = 40;

            var sources = _state.PackageDoc.ResolveSources(package.Info.Sources);

            if (sources.Count > 0)
            {
                var msg = new MessageBuilder(Messages.PackageSources).AddRange(sources);
                _actions.SendMessage(msg.ToString());
            }

            if (!string.IsNullOrWhiteSpace(package.Date))
            {
                _actions.SendMessageWithArgs(Messages.PackageDate, package.Date);
            }
        }

        if (stage == 3)
        {
            if (package.Info.Comments.Text.Length > 0 && package.Name != Constants.RandomIndicator)
            {
                informed = true;
                _actions.SendVisualMessageWithArgs(Messages.PackageComments, package.Info.Comments.Text.EscapeNewLines());

                baseTime = GetReadingDurationForTextLength(package.Info.Comments.Text.Length);
            }
            else
            {
                stage++;
            }
        }

        if (stage == 4)
        {
            if (!string.IsNullOrWhiteSpace(package.Restriction))
            {
                _actions.SendMessageWithArgs(Messages.PackageRestrictions, package.Restriction);
            }

            stage++;
        }

        if (stage < 4)
        {
            ScheduleExecution(Tasks.Package, baseTime + 15, stage + 1, force: !informed);
        }
        else if (informed)
        {
            ScheduleExecution(Tasks.MoveNext, 10);
        }
        else
        {
            ScheduleExecution(Tasks.MoveNext, 1, force: !informed);
        }
    }

    private void OnRound(Round round, int stage)
    {
        var informed = false;
        var baseTime = 20;

        if (stage == 1)
        {
            informed = true;
            _actions.InformSums();

            var roundIndex = Engine.RoundIndex;
            var roundName = round.Name;

            _state.Stage = GameStage.Round;
            OnStageChanged(GameStages.Round, roundName, roundIndex + 1, _state.Rounds.Length);

            _actions.InformRound(roundName, roundIndex, _state.RoundStrategy);
            _actions.InformRoundContent();
            _state.InformStages |= InformStages.RoundContent;

            var authors = _state.PackageDoc.ResolveAuthors(round.Info.Authors);

            if (authors.Length > 0)
            {
                var msg = new MessageBuilder(Messages.RoundAuthors).AddRange(authors);
                _actions.SendMessage(msg.ToString());
            }

            var sources = _state.PackageDoc.ResolveSources(round.Info.Sources);

            if (sources.Count > 0)
            {
                var msg = new MessageBuilder(Messages.RoundSources).AddRange(sources);
                _actions.SendMessage(msg.ToString());
            }
        }

        if (stage == 2)
        {
            if (round.Info.Comments.Text.Length > 0)
            {
                informed = true;
                _actions.SendVisualMessageWithArgs(Messages.RoundComments, round.Info.Comments.Text.EscapeNewLines());

                baseTime = GetReadingDurationForTextLength(round.Info.Comments.Text.Length);
            }
            else
            {
                stage++;
            }
        }

        var adShown = false;

        if (stage == 3)
        {
            // Showing advertisement
            try
            {
                var ad = _state.Host.GetAd(LO.Culture.TwoLetterISOLanguageName, out int adId);

                if (!string.IsNullOrEmpty(ad))
                {
                    informed = true;

                    _actions.SendMessageWithArgs(Messages.Ads, ad);

#if !DEBUG
                    // Advertisement could not be skipped
                    _state.MoveNextBlocked = !_state.Rules.Managed;
#endif
                    adShown = true;

                    OnAdShown(adId);
                }
                else
                {
                    stage++;
                }
            }
            catch (Exception exc)
            {
                _state.Host.SendError(exc);
                stage++;
            }
        }

        if (stage < 3)
        {
            ScheduleExecution(Tasks.Round, baseTime + Random.Shared.Next(10), stage + 1);
        }
        else if (informed)
        {
            ScheduleExecution(Tasks.MoveNext, (adShown ? 40 : 20) + Random.Shared.Next(10));
        }
        else
        {
            ScheduleExecution(Tasks.MoveNext, 1, force: true);
        }
    }

    internal void SetAnswererAsActive()
    {
        _state.AnswererIndex = _state.ChooserIndex;
        _state.QuestionPlay.SetSingleAnswerer(_state.ChooserIndex);

        _actions.SendMessageWithArgs(Messages.SetChooser, _state.ChooserIndex, '+');

        ScheduleExecution(Tasks.MoveNext, 5);
    }

    internal void SetAnswererByActive(bool canGiveThemselves)
    {
        if (_state.ChooserIndex == -1)
        {
            _state.ChooserIndex = DetectPlayerIndexWithLowestSum();
        }

        if (_state.Chooser == null)
        {
            throw new InvalidOperationException("_data.Chooser == null");
        }

        for (var i = 0; i < _state.Players.Count; i++)
        {
            _state.Players[i].Flag = true;
        }

        if (!canGiveThemselves)
        {
            _state.Chooser.Flag = false;
        }

        var optionCount = _state.Players.Count(player => player.Flag);

        if (optionCount == 1 || _state.HiddenPersons)
        {
            var playerIndex = 0;

            if (_state.HiddenPersons)
            {
                playerIndex = _state.Players.SelectRandom(p => p.Flag);
            }
            else
            {
                for (var i = 0; i < _state.Players.Count; i++)
                {
                    if (_state.Players[i].Flag)
                    {
                        playerIndex = i;
                        break;
                    }
                }
            }

            _state.ChooserIndex = _state.AnswererIndex = playerIndex;
            _state.QuestionPlay.SetSingleAnswerer(playerIndex);
            _actions.SendMessageWithArgs(Messages.SetChooser, _state.ChooserIndex);

            _actions.ShowmanReplic($"{_state.Answerer.Name}, {LO[nameof(R.CatIsYours)]}!");
            ScheduleExecution(Tasks.MoveNext, 10);
        }
        else
        {
            ScheduleExecution(Tasks.AskToSelectQuestionAnswerer, 10 + Random.Shared.Next(10), force: true);
        }
    }

    internal void SetAnswerersAll()
    {
        var allConnectedIndicies = new List<int>();
        var allDisconnectedIndicies = new List<int>();

        var hasConnectedPlayers = _state.Players.Any(p => p.IsConnected);

        for (var i = 0; i < _state.Players.Count; i++)
        {
            if (_state.Players[i].IsConnected || !hasConnectedPlayers)
            {
                allConnectedIndicies.Add(i);
            }
            else
            {
                allDisconnectedIndicies.Add(i);
            }
        }

        _state.QuestionPlay.SetMultipleAnswerers(allConnectedIndicies);
        _actions.InformPlayerState(PlayerState.Answering, allConnectedIndicies);

        if (allDisconnectedIndicies.Count > 0)
        {
            _actions.InformPlayerState(PlayerState.Pass, allDisconnectedIndicies);
        }

        ScheduleExecution(Tasks.MoveNext, 5);
    }

    /// <summary>
    /// Finishes the race if its winner is already known: all answers given before the winner's one have been judged wrong.
    /// </summary>
    /// <returns>True if the answering stage has been finished.</returns>
    internal bool TryFinishRace()
    {
        if (!_state.QuestionPlay.IsRace || _state.QuestionPlay.RaceWinnerIndex != -1)
        {
            return false;
        }

        var winnerIndex = FindRaceWinner(false);

        if (winnerIndex == -1)
        {
            return false;
        }

        _state.QuestionPlay.RaceWinnerIndex = winnerIndex;

        // Answers given after the winner's one are not judged so they do not need validation
        if (_state.QuestionPlay.ActiveValidationCount > 0)
        {
            if (_state.Rules.GameMode != SI.Contracts.GameMode.Quiz)
            {
                _actions.Cancel(_state.ShowMan.Name);
            }

            _state.QuestionPlay.Validations.RemoveAll(validation => !validation.Verdict.HasValue);
        }

        if (_state.Decision != DecisionType.Answering)
        {
            return false;
        }

        foreach (var player in _state.Players)
        {
            player.Flag = false; // No more answers are accepted
        }

        ScheduleExecution(Tasks.WaitAnswer, 1, force: true);
        return true;
    }

    /// <summary>
    /// Finds the player who has given the first right answer in the race.
    /// </summary>
    /// <param name="isFinal">Should pending text answers be checked automatically instead of waiting for the showman verdict.</param>
    /// <returns>Winner index or -1 if the winner is unknown yet.</returns>
    private int FindRaceWinner(bool isFinal)
    {
        foreach (var playerIndex in _state.QuestionPlay.AnswerOrder)
        {
            var player = _state.Players[playerIndex];
            var answer = player.Answer ?? "";

            var isRight = !isFinal && player.IsHuman && !player.AnswerIsWrong && _state.QuestionPlay.AnswerType == AnswerType.Text
                ? FindAnswerVerdict(playerIndex, answer)?.IsRight // Text answers wait for the showman verdict
                : ValidateAnswerAutomatically(playerIndex, answer, player.AnswerIsWrong);

            if (!isRight.HasValue)
            {
                return -1; // An earlier answer has not been validated yet
            }

            if (isRight.Value)
            {
                return playerIndex;
            }
        }

        return -1;
    }

    /// <summary>
    /// Checks whether the player answer is judged in the race: the player has answered not later than the winner.
    /// </summary>
    /// <param name="playerIndex">Player index.</param>
    private bool IsRaceAnswerAccepted(int playerIndex)
    {
        var answerPosition = _state.QuestionPlay.AnswerOrder.IndexOf(playerIndex);

        if (answerPosition == -1)
        {
            return false; // The player has not answered
        }

        var winnerPosition = _state.QuestionPlay.AnswerOrder.IndexOf(_state.QuestionPlay.RaceWinnerIndex);

        return winnerPosition == -1 || answerPosition <= winnerPosition;
    }

    private void GiveTurnToRaceWinner(int playerIndex)
    {
        if (GetTurnSwitchingStrategy() == TurnSwitchingStrategy.ByRightAnswerOnButton && _state.ChooserIndex != playerIndex)
        {
            _state.ChooserIndex = playerIndex;
            _actions.SendMessageWithArgs(Messages.SetChooser, _state.ChooserIndex);
        }
    }

    internal void OnButtonPressStart()
    {
        _state.Decision = DecisionType.Pressing;
        _actions.SendMessageWithArgs(Messages.Try, MessageParams.Try_NotFinished);

        SendTryToPlayers();
    }

    internal void OnSetTheme(string themeName)
    {
        if (string.IsNullOrWhiteSpace(themeName))
        {
            themeName = _state.Theme?.Name ?? "";
        }

        _actions.SendMessageWithArgs(Messages.QuestionCaption, themeName);
        _actions.ShowmanReplicNew(MessageCode.Theme, themeName);

        ScheduleExecution(Tasks.MoveNext, 30);
    }

    // TODO: think about always using only complex answers as simple answer is a subset of a complex one
    internal void OnSimpleAnswer(string answer)
    {
        var normalizedAnswer = answer.LeaveFirst(MaxAnswerLength);
        _actions.OnRightAnswer(AnswerType.Text, normalizedAnswer);

        var answerTime = GetReadingDurationForTextLength(normalizedAnswer.Length)
            + _state.TimeSettings.Reflection * 10;

        ScheduleExecution(Tasks.MoveNext, answerTime);
    }

    // TODO: There are two different messages to inform right answer options - refactor this

    internal void OnComplexAnswer()
    {
        var answer = _state.QuestionPlay.RightAnswers.FirstOrDefault() ?? "";

        if (_state.QuestionPlay.AnswerOptions != null)
        {
            OnRightAnswerOptionCore(answer);
            var answerIndex = Array.FindIndex(_state.QuestionPlay.AnswerOptions, o => o.Label == answer);

            if (answerIndex > -1)
            {
                _actions.SendMessageWithArgs(Messages.ContentState, ContentPlacements.Screen, answerIndex + 1, ItemState.Right);
            }
        }

        _actions.SendMessageWithArgs(Messages.RightAnswerStart, ContentTypes.Text, answer);
    }

    internal bool WaitForPointRightAnswer()
    {
        if (_state.QuestionPlay.AnswerType != AnswerType.Point)
        {
            return false;
        }

        ScheduleExecution(Tasks.MoveNext, GetPointRightAnswerTime());
        return true;
    }

    internal void OnRightAnswerOption(string rightOptionLabel)
    {
        OnRightAnswerOptionCore(rightOptionLabel);
        _actions.OnRightAnswer(AnswerType.Text, rightOptionLabel);
        var answerTime = Math.Max(2, _state.TimeSettings.Reflection) * 10;
        ScheduleExecution(Tasks.MoveNext, answerTime);
    }

    internal void OnRightAnswerOptionCore(string rightOptionLabel)
    {
        OnLayout();

        if (_state.QuestionPlay.AnswerOptions != null && !_state.QuestionPlay.AnswerOptionsShown)
        {
            for (var i = 0; i < _state.QuestionPlay.AnswerOptions.Length; i++)
            {
                InformAnswerOption(i);
            }

            _state.QuestionPlay.AnswerOptionsShown = true;
        }

        _state.RightOptionLabel = rightOptionLabel;
    }

    internal void OnRightAnswerPoint(string rightAnswer)
    {
        _actions.OnRightAnswer(AnswerType.Point, rightAnswer);
        ScheduleExecution(Tasks.MoveNext, GetPointRightAnswerTime());
    }

    internal void OnLayout()
    {
        if (_state.QuestionPlay.LayoutShown)
        {
            return;
        }

        if (_state.QuestionPlay.AnswerOptions != null)
        {
            OnAnswerOptions();
        }
        else if (_state.QuestionPlay.AnswerType == AnswerType.Point)
        {
            OnOverlayLayout();
        }

        _state.QuestionPlay.LayoutShown = true;
    }

    private bool DetectRoundTimeout()
    {
        var roundDuration = DateTime.UtcNow.Subtract(_state.TimerStartTime[0]).TotalMilliseconds / 100;

        if (_state.Stage == GameStage.Round && roundDuration >= _state.TimeSettings.Round * 10)
        {
            // Round timeout
            _actions.SendMessageWithArgs(Messages.Timer, 0, MessageParams.Timer_Stop);
            return true;
        }

        return false;
    }

    internal bool OnQuestionEnd()
    {
        var timeout = DetectRoundTimeout();
        var nextTaskTime = 1;

        if (HaveMultipleAnswerers() && ValidateAfterRightAnswer)
        {
            var validationResult = ValidatePlayersAnswers();

            if (validationResult.HasValue)
            {
                if (validationResult == true)
                {
                    return timeout;
                }

                nextTaskTime = _state.HiddenPersons ? 1 : 30;
            }
        }

        PostprocessQuestion(nextTaskTime);
        return timeout;
    }

    internal void OnQuestionAborted()
    {
        _state.IsPlayingMedia = false;
        _state.InformStages &= ~(InformStages.Question | InformStages.Layout | InformStages.ContentShape);

        _actions.SendMessageWithArgs(Messages.QuestionEnd);
        _continuation = null;
        ScheduleExecution(Tasks.MoveNext, 1, force: true);
    }

    private bool? ValidatePlayersAnswers()
    {
        if (_state.AnnouncedAnswerersEnumerator != null)
        {
            _state.AnnouncedAnswerersEnumerator.Reset();

            if (_state.QuestionPlay.HiddenStakes)
            {
                ScheduleExecution(Tasks.AnnouncePlayerStakeWithAutomaticAnswerValidation, 1);
                return true;
            }
            else
            {
                ValidateAnswersAndCalculateOutcomes();
                return false;
            }
        }

        return null;
    }

    private void ValidateAnswersAndCalculateOutcomes()
    {
        if (_state.AnnouncedAnswerersEnumerator == null)
        {
            return;
        }

        if (_state.QuestionPlay.IsRace && _state.QuestionPlay.RaceWinnerIndex == -1)
        {
            _state.QuestionPlay.RaceWinnerIndex = FindRaceWinner(true);
        }

        while (_state.AnnouncedAnswerersEnumerator.MoveNext())
        {
            var answererIndex = _state.AnnouncedAnswerersEnumerator.Current;

            if (answererIndex < 0 || answererIndex >= _state.Players.Count)
            {
                continue;
            }

            if (_state.QuestionPlay.IsRace && !IsRaceAnswerAccepted(answererIndex))
            {
                _actions.SendMessageWithArgs(Messages.Pass, answererIndex);
                continue;
            }

            var answerer = _state.Players[answererIndex];
            var playerAnswer = answerer.Answer ?? "";
            var isRight = ValidateAnswerAutomatically(answererIndex, playerAnswer, answerer.AnswerIsWrong);

            RegisterQuestionAnswerStatistics(answerer, isRight);

            int outcome;

            if (isRight)
            {
                AddRightSum(answerer, _state.CurPriceRight);
                outcome = _state.CurPriceRight;

                if (_state.QuestionPlay.IsRace)
                {
                    GiveTurnToRaceWinner(answererIndex);
                }
            }
            else
            {
                SubtractWrongSum(answerer, _state.CurPriceWrong);
                outcome = _state.CurPriceWrong;
            }

            _actions.OnPlayerOutcome(answererIndex, isRight, outcome);
        }

        _actions.InformSums();
    }

    // TODO: OnAnnouncePrice and OnSelectPrice should utilize the same selection strategy
    internal void OnAnnouncePrice(NumberSet availableRange)
    {
        if (availableRange.Maximum == 0)
        {
            _actions.SendMessageWithArgs(Messages.QuestionPriceRange, 0);
        }
        else if (availableRange.Minimum == availableRange.Maximum)
        {
            _actions.SendMessageWithArgs(Messages.QuestionPriceRange, availableRange.Minimum);
        }
        else if (availableRange.Step > 0)
        {
            _actions.SendMessageWithArgs(Messages.QuestionPriceRange, availableRange.Minimum, availableRange.Maximum, availableRange.Step);
        }
        else
        {
            _actions.SendMessageWithArgs(Messages.QuestionPriceRange, availableRange.Minimum, availableRange.Maximum);
        }

        ScheduleExecution(Tasks.MoveNext, 20);
    }

    internal void OnSelectPrice(NumberSet availableRange)
    {
        if (availableRange.Maximum == 0)
        {
            if (_minRoundPrice == _maxRoundPrice)
            {
                _state.CurPriceRight = _minRoundPrice;
                _state.CurPriceWrong = _state.CurPriceRight;
                _actions.SendMessageWithArgs(Messages.PersonStake, _state.AnswererIndex, 1, _state.CurPriceRight);
                ScheduleExecution(Tasks.MoveNext, 1);
            }
            else
            {
                _state.CurPriceRight = -1;
                _state.StakeRange = new StakeSettings(_minRoundPrice, _maxRoundPrice, _maxRoundPrice - _minRoundPrice);

                ScheduleExecution(Tasks.AskToSelectQuestionPrice, 1, force: true);
            }
        }
        else if (availableRange.Minimum == availableRange.Maximum)
        {
            _state.CurPriceWrong = _state.CurPriceRight = availableRange.Minimum;
            _actions.SendMessageWithArgs(Messages.PersonStake, _state.AnswererIndex, 1, _state.CurPriceRight);
            ScheduleExecution(Tasks.MoveNext, 1);
        }
        else
        {
            _state.CurPriceRight = -1;
            _state.StakeRange = new StakeSettings(availableRange.Minimum, availableRange.Maximum, availableRange.Step);

            ScheduleExecution(Tasks.AskToSelectQuestionPrice, 1, force: true);
        }
    }

    internal void SetAnswererByHighestVisibleStake()
    {
        if (_state.Question == null)
        {
            throw new InvalidOperationException("_data.Question == null");
        }

        var nominal = _state.Question.Price;

        if (_state.ChooserIndex == -1)
        {
            _state.ChooserIndex = DetectPlayerIndexWithLowestSum(); // TODO: set chooser index at the beginning of round
        }

        _state.Order = new int[_state.Players.Count];
        var passes = new List<object>();

        for (var i = 0; i < _state.Players.Count; i++)
        {
            var canMakeStake = i == _state.ChooserIndex || _state.Players[i].Sum > nominal;
            _state.Players[i].StakeMaking = canMakeStake;
            _state.Order[i] = -1;

            if (!canMakeStake)
            {
                passes.Add(i);
            }
        }

        if (passes.Count > 0)
        {
            var passMsg = new MessageBuilder(Messages.PlayerState, PlayerState.Pass).AddRange(passes);
            _actions.SendMessage(passMsg.ToString());
        }

        _state.Stake = -1;
        Stakes.Reset(_state.ChooserIndex);
        _state.Order[0] = _state.ChooserIndex;
        _state.OrderHistory.Clear();

        _state.OrderHistory.Append("Stake making. Initial state. ")
            .AppendLine()
            .Append("Sums: ")
            .Append(string.Join(",", _state.Players.Select(p => p.Sum)))
            .AppendLine()
            .Append("StakeMaking: ")
            .Append(string.Join(",", _state.Players.Select(p => p.StakeMaking)))
            .AppendLine()
            .Append(" Order: ")
            .Append(string.Join(",", _state.Order))
            .AppendLine()
            .Append(" Nominal: ")
            .Append(_state.CurPriceRight)
            .AppendLine();

        _state.AllIn = false;
        _state.OrderIndex = -1;
        ScheduleExecution(Tasks.AskStake, 10);
    }

    internal int DetectPlayerIndexWithLowestSum() => GetLowestSumPlayerIndices()[0];

    private List<int> GetLowestSumPlayerIndices()
    {
        var hasConnectedPlayers = _state.Players.Any(p => p.IsConnected);
        var minSum = _state.Players.Where(p => p.IsConnected || !hasConnectedPlayers).Min(p => p.Sum);

        return [.. Enumerable.Range(0, _state.Players.Count).Where(i => _state.Players[i].Sum == minSum && (_state.Players[i].IsConnected || !hasConnectedPlayers))];
    }

    internal void SetAnswerersByAllHiddenStakes()
    {
        var answerers = new List<int>();
        var passes = new List<int>();

        var hasConnectedPlayers = _state.Players.Any(p => p.IsConnected);

        for (var i = 0; i < _state.Players.Count; i++)
        {
            if ((!hasConnectedPlayers || _state.Players[i].IsConnected) &&
                (_state.Players[i].Sum > 0 || _state.Rules.AllowEveryoneToPlayHiddenStakes))
            {
                answerers.Add(i);
            }
            else
            {
                passes.Add(i);
            }
        }

        _actions.InformPlayerState(PlayerState.Answering, answerers);

        if (passes.Count > 0)
        {
            _actions.InformPlayerState(PlayerState.Pass, passes);
        }

        _state.QuestionPlay.SetMultipleAnswerers(answerers);
        _state.QuestionPlay.HiddenStakes = true;
        AskHiddenStakes();
    }

    internal void OnMultiplyPrice()
    {
        if (_state.ChooserIndex == -1)
        {
            _state.ChooserIndex = DetectPlayerIndexWithLowestSum(); // TODO: set chooser index at the beginning of round
        }

        var factor = _state.Rules.QuestionForYourselfFactor;

        var delay = 20;

        if (factor != 1)
        {
            _state.CurPriceRight *= factor;
            _state.CurPriceWrong *= factor;

            _actions.ShowmanReplicNew(MessageCode.PriceMultiplication, factor);
            delay += 20;
        }

        _actions.SendMessageWithArgs(Messages.PersonStake, _state.AnswererIndex, 1, _state.CurPriceRight, _state.CurPriceWrong);

        ScheduleExecution(Tasks.MoveNext, delay);
    }

    internal void AcceptQuestion()
    {
        if (_state.Answerer == null)
        {
            throw new InvalidOperationException("_data.Answerer == null");
        }

        _actions.ShowmanReplicNew(MessageCode.IncomeWithoutAnswering);
        _actions.OnPlayerOutcome(_state.AnswererIndex, true, _state.CurPriceRight);

        AddRightSum(_state.Answerer, _state.CurPriceRight);
        _state.ChooserIndex = _state.AnswererIndex;
        _actions.SendMessageWithArgs(Messages.SetChooser, _state.ChooserIndex);
        _actions.InformSums();

        _state.SkipQuestion?.Invoke();
        ScheduleExecution(Tasks.MoveNext, 20, 1);
    }

    internal void OnAnswerOptions()
    {
        _actions.InformLayout();
        _state.InformStages |= InformStages.Layout;
        _state.LastVisualMessage = null;
        _state.ComplexVisualState = new IReadOnlyList<string>[1 + (_state.QuestionPlay.AnswerOptions?.Length ?? 0)];
    }

    internal void OnOverlayLayout()
    {
        _actions.InformLayout();
        _state.InformStages |= InformStages.Layout;
    }

    internal void ShowAnswerOptions(Action? continuation, bool force)
    {
        if (_state.QuestionPlay.AnswerOptions == null)
        {
            throw new InvalidOperationException("AnswerOptions == null");
        }

        var nextTask = _state.QuestionPlay.AnswerOptions.Length > 0 ? Tasks.ShowNextAnswerOption : Tasks.MoveNext;
        ScheduleExecution(nextTask, 1, 0, force);
        _continuation = continuation;
    }

    internal void ShowNextAnswerOption(int optionIndex)
    {
        int contentDuration = InformAnswerOption(optionIndex);

        var nextTask = optionIndex + 1 < _state.QuestionPlay.AnswerOptions.Length ? Tasks.ShowNextAnswerOption : Tasks.MoveNext;
        ScheduleExecution(nextTask, _state.Rules.DisplayAnswerOptionsOneByOne ? contentDuration : 1, optionIndex + 1);
    }

    internal int InformAnswerOption(int optionIndex)
    {
        if (_state.QuestionPlay.AnswerOptions == null)
        {
            throw new InvalidOperationException("AnswerOptions == null");
        }

        var answerOption = _state.QuestionPlay.AnswerOptions[optionIndex];

        var messageBuilder = new MessageBuilder(Messages.Content)
            .Add(ContentPlacements.Screen)
            .Add(optionIndex + 1)
            .Add(answerOption.Label);

        int contentDuration;

        var contentType = answerOption.Content.Type;
        string contentValue;

        if (contentType == ContentTypes.Text)
        {
            contentValue = answerOption.Content.Value.EscapeNewLines();
            messageBuilder.Add(ContentTypes.Text).Add(contentValue);
            contentDuration = Math.Max(10, GetReadingDurationForTextLength(answerOption.Content.Value.Length));
        }
        else
        {
            var (success, globalUri, _, error) = TryShareContent(answerOption.Content);

            if (!success || globalUri == null)
            {
                contentType = ContentTypes.Text;
                contentValue = error ?? string.Format(LO[nameof(R.MediaNotFound)], globalUri);
                messageBuilder.Add(ContentTypes.Text).Add(contentValue);
            }
            else
            {
                contentValue = globalUri;
                messageBuilder.Add(contentType).Add(contentValue);
            }

            contentDuration = 10;
        }

        _actions.SendContent(
            ContentPlacements.Screen,
            optionIndex + 1,
            answerOption.Label,
            contentType,
            "",
            contentValue);

        _actions.SendMessage(messageBuilder.ToString());

        if (_state.ComplexVisualState != null && optionIndex + 1 < _state.ComplexVisualState.Length)
        {
            _state.ComplexVisualState[optionIndex + 1] = new string[] { messageBuilder.ToString() };
        }

        return contentDuration;
    }

    internal void OnComplexContent(Dictionary<string, List<ContentItem>> contentTable, bool isLast)
    {
        var contentTime = -1;
        var registeredMediaPlay = false;
        var visualState = new List<string>();

        foreach (var (placement, contentList) in contentTable)
        {
            var contentListDuration = 0;

            var messageBuilder = new MessageBuilder(Messages.Content).Add(placement);
            var content = new List<(string Type, string Value)>();

            foreach (var contentItem in contentList)
            {
                messageBuilder.Add(0); // LayoutId = 0 for this content

                int duration;

                if (contentItem.Type == ContentTypes.Text)
                {
                    messageBuilder.Add(contentItem.Type).Add(contentItem.Value.EscapeNewLines());
                    content.Add((contentItem.Type, contentItem.Value.EscapeNewLines()));

                    duration = contentItem.Duration > TimeSpan.Zero
                        ? (int)(contentItem.Duration.TotalMilliseconds / 100)
                        : GetContentItemDefaultDuration(contentItem);

                    if (_state.QuestionPlay.IsAnswer || !isLast && contentItem.Duration <= TimeSpan.Zero)
                    {
                        duration += _state.TimeSettings.Reflection * 10;
                    }
                }
                else
                {
                    var (success, globalUri, _, error) = TryShareContent(contentItem);

                    if (!success || globalUri == null)
                    {
                        var errorText = error ?? string.Format(LO[nameof(R.MediaNotFound)], globalUri);
                        messageBuilder.Add(ContentTypes.Text).Add(errorText);
                        content.Add((ContentTypes.Text, errorText));
                        duration = DefaultMediaTime;
                    }
                    else
                    {
                        messageBuilder.Add(contentItem.Type).Add(globalUri);
                        content.Add((contentItem.Type, globalUri));

                        if ((contentItem.Type == ContentTypes.Audio || contentItem.Type == ContentTypes.Video) && !registeredMediaPlay)
                        {
                            registeredMediaPlay = true;
                            _state.IsPlayingMedia = true;
                            _state.IsPlayingMediaPaused = false;

                            _state.QuestionPlay.MediaContentCompletions[(contentItem.Type, globalUri)] = new Completion(_state.ActiveHumanMainPersonNames);
                            _state.QuestionPlay.CollectMediaCompletions = contentItem.Duration <= TimeSpan.Zero;
                            _completion = ClearMediaContent;
                        }

                        duration = contentItem.Duration > TimeSpan.Zero
                            ? (int)(contentItem.Duration.TotalMilliseconds / 100)
                            : GetContentItemDefaultDuration(contentItem);
                    }
                }

                contentListDuration += duration;
            }

            var message = messageBuilder.ToString();
            _actions.SendMessage(message);
            _actions.SendContent(placement, 0, "", content);
            visualState.Add(message);

            contentTime = Math.Max(contentTime, contentListDuration);
        }

        _state.ComplexVisualState ??= new IReadOnlyList<string>[1];
        _state.ComplexVisualState[0] = visualState;
        _state.IsPartial = false;
        _state.AtomStart = DateTime.UtcNow;
        _state.AtomTime = contentTime;
        ScheduleExecution(Tasks.MoveNext, contentTime);
        _state.TimeThinking = 0.0;
    }

    private static string GetRandomString(string resource) => Random.Shared.GetRandomString(resource);

    private int GetContentItemDefaultDuration(ContentItem contentItem) => contentItem.Type switch
    {
        ContentTypes.Text => GetReadingDurationForTextLength(contentItem.Value.Length),
        ContentTypes.Image or ContentTypes.Html => _state.TimeSettings.Image * 10,
        ContentTypes.Audio or ContentTypes.Video => DefaultAudioVideoTime,
        _ => 0,
    };

    private void RegisterQuestionAnswerStatistics(GamePlayerAccount player, bool isRight)
    {
        if (!player.IsHuman)
        {
            return;
        }

        if (isRight)
        {
            _state.GameResultInfo.IncrementQuestionCorrectCount(_state.QuestionPlay.QuestionKey);
        }
        else
        {
            _state.GameResultInfo.IncrementQuestionWrongCount(_state.QuestionPlay.QuestionKey);
        }
    }

    private void AddRightSum(GamePlayerAccount player, int sum)
    {
        player.Sum += sum;

        var statistic = GetStatistic(player.Name);

        statistic.RightAnswerCount++;
        statistic.RightTotal += sum;
    }

    private void SubtractWrongSum(GamePlayerAccount player, int sum)
    {
        player.Sum -= sum;

        var statistic = GetStatistic(player.Name);
        statistic.WrongAnswerCount++;
        statistic.WrongTotal += sum;
    }

    private void UndoRightSum(GamePlayerAccount player, int sum)
    {
        player.Sum -= sum;

        var statistic = GetStatistic(player.Name);
        statistic.RightAnswerCount--;
        statistic.RightTotal -= sum;
    }

    private void UndoWrongSum(GamePlayerAccount player, int sum)
    {
        player.Sum += sum;

        var statistic = GetStatistic(player.Name);
        statistic.WrongAnswerCount--;
        statistic.WrongTotal -= sum;
    }

    private PlayerStatistic GetStatistic(string name)
    {
        if (!_state.Statistics.TryGetValue(name, out var statistic))
        {
            _state.Statistics[name] = statistic = new PlayerStatistic();
        }

        return statistic;
    }

    internal void OnNumericAnswer() => _actions.InformAnswerDeviation(_state.QuestionPlay.AnswerDeviation);

    internal void OnQuestionStart()
    {
        SendQuestionAnswersToShowman();

        var question = _state.Question;

        if (question != null && question.Info.ShowmanComments != null && question.Info.ShowmanComments.Text.Length > 0)
        {
            _actions.SendVisualMessageWithArgs(Messages.ShowmanComments, question.Info.ShowmanComments.Text.EscapeNewLines());
        }
    }
}
