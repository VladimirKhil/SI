using Notions;
using SI.Contracts;
using SICore.Clients;
using SICore.Contracts;
using SICore.Extensions;
using SICore.Helpers;
using SICore.Models;
using SICore.Network;
using SICore.Network.Clients;
using SICore.Network.Contracts;
using SICore.PlatformSpecific;
using SICore.Results;
using SICore.Services;
using SIData;
using SIPackages;
using SIPackages.Core;
using System.Globalization;
using System.Text;
using R = SICore.Properties.Resources;

namespace SICore;

/// <summary>
/// Defines a game actor. Responds to all game-related messages.
/// </summary>
public sealed class Game : MessageHandler
{
    private const string VideoAvatarUri = "https://vdo.ninja/";
    private const int MediaFinalizationTime = 30;

    /// <summary>
    /// Informs about showman and players changes (viewers changes are not reported).
    /// Raised asynchronously outside of the game lock, sequentially and in order of changes.
    /// </summary>
    public event Action<Game, PersonsChange>? PersonsChanged;

    private readonly Queue<PersonsChange> _personsChanges = new();
    private bool _isRaisingPersonsChanged;

    /// <summary>
    /// Informs the hosting environment that a person with provided name should be disconnected.
    /// </summary>
    public event Action<Game, string>? DisconnectRequested;
    private readonly GameActions _actions;

    private IPrimaryNode Master => (IPrimaryNode)_client.Node;

    private readonly ComputerAccount[] _defaultPlayers;
    private readonly ComputerAccount[] _defaultShowmans;

    private readonly IFileShare _fileShare;
    private readonly IAvatarHelper _avatarHelper;

    private readonly GameController _controller;

    public GameController Controller => _controller;

    private ILocalizer LO { get; }

    private readonly GameState _state;

    public GameState ClientData => _state;

    public Game(
        Client client,
        ILocalizer localizer,
        GameState state,
        GameActions actions,
        GameController controller,
        ComputerAccount[] defaultPlayers,
        ComputerAccount[] defaultShowmans,
        IFileShare fileShare,
        IAvatarHelper avatarHelper)
        : base(client)
    {
        _actions = actions;
        _controller = controller;
        LO = localizer;
        _state = state;

        _controller.AutoGame += AutoGame;

        _defaultPlayers = defaultPlayers;
        _defaultShowmans = defaultShowmans;

        _fileShare = fileShare;
        _avatarHelper = avatarHelper;

        Master.Unbanned += Master_Unbanned;
    }

    private void Master_Unbanned(string clientId) => _actions.SendMessageWithArgs(Messages.Unbanned, clientId);

    protected override void Dispose(bool disposing)
    {
        // Logic must be disposed before TaskLock
        Controller.Dispose();
        _state.TaskLock.Dispose();
        _state.TableInformStageLock.Dispose();

        base.Dispose(disposing);
    }

    /// <summary>
    /// Starts the game engine.
    /// </summary>
    public void Run()
    {
        Client.CurrentNode.SerializationError += CurrentServer_SerializationError;

        _controller.Run();

        foreach (var personName in _state.AllPersons.Keys)
        {
            if (personName == NetworkConstants.GameName)
            {
                continue;
            }

            Inform(personName);
        }
    }

    private void CurrentServer_SerializationError(Message message, Exception exc) => _client.Node.OnError(exc, true);

    /// <summary>
    /// Sends all current game data to the person.
    /// </summary>
    /// <param name="person">Receiver name.</param>
    private void Inform(string person = NetworkConstants.Everybody)
    {
        InformSettings(person);
        InformGameMetadata(person);
        InformPersons(person);
        InformAvatars(person);
        InformBanned(person);
    }

    private void InformGameMetadata(string person)
    {
        _actions.SendMessageToWithArgs(
            person,
            Messages.GameMetadata,
            _state.GameName,
            _controller.Engine.PackageName,
            _controller.Engine.ContactUri,
            _state.RoomSettings.VoiceChatUri);

        _actions.SendMessageToWithArgs(person, Messages.Hostname, _state.HostName ?? "");
    }

    private void OnSetOptions(Message message, string[] mparams)
    {
        if (message.Sender != _state.HostName)
        {
            return;
        }

        var rules = _state.Rules;
        var msg = new MessageBuilder(Messages.Options2, _state.HostName);
        var changed = false;

        for (var i = 1; i + 1 < mparams.Length; i += 2)
        {
            var optionName = mparams[i];
            var optionValue = mparams[i + 1];

            switch (optionName)
            {
                case nameof(RulesSettings.Oral):
                    if (bool.TryParse(optionValue, out var oral) && oral != rules.Oral)
                    {
                        rules.Oral = oral;
                        _state.IsOral = rules.Oral && _state.ShowMan.IsHuman;
                        msg.Add(optionName).Add(optionValue);
                        changed = true;
                    }

                    break;

                case nameof(RulesSettings.Managed):
                    if (bool.TryParse(optionValue, out var managed) && managed != rules.Managed)
                    {
                        rules.Managed = managed;
                        msg.Add(optionName).Add(optionValue);
                        changed = true;
                    }

                    break;

                case nameof(RulesSettings.DisplayAnswerOptionsLabels):
                    if (bool.TryParse(optionValue, out var displayAnswerOptionsLabels) && displayAnswerOptionsLabels != rules.DisplayAnswerOptionsLabels)
                    {
                        rules.DisplayAnswerOptionsLabels = displayAnswerOptionsLabels;
                        msg.Add(optionName).Add(optionValue);
                        changed = true;
                    }

                    break;

                case nameof(RulesSettings.FalseStart):
                    if (bool.TryParse(optionValue, out var falseStart) && falseStart != rules.FalseStart)
                    {
                        rules.FalseStart = falseStart;
                        msg.Add(optionName).Add(optionValue);
                        changed = true;
                    }

                    break;

                case nameof(RulesSettings.ReadingSpeed):
                    if (int.TryParse(optionValue, out var readingSpeed) && readingSpeed != rules.ReadingSpeed)
                    {
                        rules.ReadingSpeed = readingSpeed;
                        msg.Add(optionName).Add(optionValue);
                        changed = true;
                    }
                    
                    break;

                case nameof(RulesSettings.PartialText):
                    if (bool.TryParse(optionValue, out var partialText) && partialText != rules.PartialText)
                    {
                        rules.PartialText = partialText;
                        msg.Add(optionName).Add(optionValue);
                        changed = true;
                    }

                    break;

                case nameof(RulesSettings.PartialImages):
                    if (bool.TryParse(optionValue, out var partialImages) && partialImages != rules.PartialImages)
                    {
                        rules.PartialImages = partialImages;
                        msg.Add(optionName).Add(optionValue);
                        changed = true;
                    }

                    break;

                case nameof(RulesSettings.HideImageOnAnswerAndPause):
                    if (bool.TryParse(optionValue, out var hideImageOnAnswerAndPause) && hideImageOnAnswerAndPause != rules.HideImageOnAnswerAndPause)
                    {
                        rules.HideImageOnAnswerAndPause = hideImageOnAnswerAndPause;
                        msg.Add(optionName).Add(optionValue);
                        changed = true;
                    }

                    break;

                case nameof(AppSettingsCore.TimeSettings.PartialImageTime):
                case nameof(GameState.TimeSettings.PartialImage):
                    if (int.TryParse(optionValue, out var partialImageTime) && partialImageTime != _state.TimeSettings.PartialImage)
                    {
                        _state.TimeSettings.PartialImage = partialImageTime;
                        msg.Add(optionName).Add(optionValue);
                        changed = true;
                    }

                    break;

                case nameof(GameState.TimeSettings.ButtonBlocking):
                    if (int.TryParse(optionValue, out var buttonBlockingTime) && buttonBlockingTime != _state.TimeSettings.ButtonBlocking)
                    {
                        _state.TimeSettings.ButtonBlocking = buttonBlockingTime;
                        msg.Add(optionName).Add(optionValue);
                        changed = true;
                    }

                    break;

                case nameof(AppSettingsCore.UseApellations):
                case nameof(RulesSettings.UseAppellations):
                    if (bool.TryParse(optionValue, out var useApellations) && useApellations != rules.UseAppellations)
                    {
                        rules.UseAppellations = useApellations;
                        msg.Add(optionName).Add(optionValue);
                        changed = true;
                    }
                    
                    break;

                case nameof(RulesSettings.ValidateEqualAnswersSeparately):
                    if (bool.TryParse(optionValue, out var validateEqualAnswersSeparately)
                        && validateEqualAnswersSeparately != rules.ValidateEqualAnswersSeparately)
                    {
                        rules.ValidateEqualAnswersSeparately = validateEqualAnswersSeparately;
                        msg.Add(optionName).Add(optionValue);
                        changed = true;
                    }

                    break;

                default:
                    break;
            }
        }

        if (changed)
        {
            _actions.SendMessage(msg.Build());
        }
    }

    private void InformSettings(string person)
    {
        _actions.SendMessageToWithArgs(
            person,
            Messages.ComputerAccounts,
            string.Join(Message.ArgsSeparator, _defaultPlayers.Select(p => p.Name)));

        var maxPressingTime = _state.TimeSettings.ButtonPressing * 10;
        _actions.SendMessageToWithArgs(person, Messages.Timer, 1, MessageParams.Timer_MaxTime, maxPressingTime);

        _actions.SendMessageToWithArgs(person, Messages.SetJoinMode, _state.JoinMode);

        if (_state.HiddenPersons)
        {
            _actions.OnArenaMode();
        }

        _actions.InformOptions();
    }

    private void InformBanned(string person)
    {
        var banned = Master.Banned;

        if (banned.Any())
        {
            var messageBuilder = new MessageBuilder(Messages.BannedList);

            foreach (var item in banned)
            {
                messageBuilder.Add(item.Key).Add(item.Value);
            }

            _actions.SendMessage(messageBuilder.Build(), person);
        }
    }

    private void InformAvatars(string person)
    {
        if (_state.HiddenPersons)
        {
            return;
        }

        // Send persons avatars info
        if (person != NetworkConstants.Everybody)
        {
            InformAvatar(_state.ShowMan, person);

            foreach (var item in _state.Players)
            {
                InformAvatar(item, person);
            }
        }
        else
        {
            InformAvatar(_state.ShowMan);

            foreach (var item in _state.Players)
            {
                InformAvatar(item);
            }
        }
    }

    private void InformPersons(string person)
    {
        var hidePlayers = _state.HiddenPersons && person != _state.HostName;

        var isPlayer = _state.Players.Any(p => p.Name == person);
        var hiddenPlayerCount = isPlayer ? 1 : 0;
        var playerCount = hidePlayers ? hiddenPlayerCount : _state.Players.Count;

        var info = new StringBuilder(Messages.Info2)
            .Append(Message.ArgsSeparatorChar)
            .Append(playerCount)
            .Append(Message.ArgsSeparatorChar);

        AppendAccountExt(_state.ShowMan, info);

        info.Append(Message.ArgsSeparatorChar);

        foreach (var player in _state.Players)
        {
            if (hidePlayers && player.Name != person)
            {
                continue;
            }

            AppendAccountExt(player, info);

            info.Append(Message.ArgsSeparatorChar);
        }

        foreach (var viewer in _state.Viewers)
        {
            if (hidePlayers && viewer.Name != person)
            {
                continue;
            }

            AppendAccountExt(viewer, info);
            info.Append(Message.ArgsSeparatorChar);
        }

        var msg = info.ToString()[..(info.Length - 1)];

        _actions.SendMessage(msg, person);

        if (_state.HiddenPersons)
        {
            _actions.InformPlayerCount(person);
        }
    }

    private static void AppendAccountExt(ViewerAccount account, StringBuilder info)
    {
        info.Append(account.Name);
        info.Append(Message.ArgsSeparatorChar);
        info.Append(account.IsMale ? '+' : '-');
        info.Append(Message.ArgsSeparatorChar);
        info.Append(account.IsConnected ? '+' : '-');
        info.Append(Message.ArgsSeparatorChar);
        info.Append(account.IsHuman ? '+' : '-');
        info.Append(Message.ArgsSeparatorChar);

        info.Append(account is GamePersonAccount person && person.Ready ? '+' : '-');
    }

    public string GetSums()
    {
        var s = new StringBuilder();
        var total = _state.Players.Count;

        for (int i = 0; i < total; i++)
        {
            if (s.Length > 0)
            {
                s.Append(", ");
            }

            s.AppendFormat("{0}: {1}", _state.Players[i].Name, _state.Players[i].Sum);
        }

        return s.ToString();
    }

    public ConnectionPersonData[] GetInfo()
    {
        var result = new List<ConnectionPersonData>
        {
            CreatePersonData(_state.ShowMan, GameRole.Showman)
        };

        for (int i = 0; i < _state.Players.Count; i++)
        {
            result.Add(CreatePersonData(_state.Players[i], GameRole.Player));
        }

        for (int i = 0; i < _state.Viewers.Count; i++)
        {
            result.Add(CreatePersonData(_state.Viewers[i], GameRole.Viewer));
        }

        return result.ToArray();
    }

    private ConnectionPersonData CreatePersonData(ViewerAccount account, GameRole role)
    {
        var data = new ConnectionPersonData { Name = account.Name, Role = role, IsOnline = account.IsConnected };

        if (account.IsConnected
            && _state.Identities.TryGetValue(account.Name, out var identity)
            && Enum.TryParse<AuthSource>(identity.Provider, out var authSource))
        {
            data.AuthSource = authSource;
            data.UserId = identity.UserId;
        }

        return data;
    }

    private AuthenticationResult AuthenticateCore(
        string name,
        bool isMale,
        GameRole role,
        string? password,
        string? authProvider = null,
        string? externalUserId = null,
        string[]? badges = null)
    {
        if (_state.JoinMode == JoinMode.Forbidden)
        {
            return AuthenticationResult.Forbidden;
        }

        if (_state.JoinMode == JoinMode.OnlyViewer && role != GameRole.Viewer)
        {
            return AuthenticationResult.ForbiddenRole;
        }

        if ((!_state.HiddenPersons || name == _state.HostName)
            && !string.IsNullOrEmpty(_state.RoomSettings.Password)
            && _state.RoomSettings.Password != password)
        {
            return AuthenticationResult.WrongPassword;
        }

        if (_state.AllPersons.ContainsKey(name))
        {
            return AuthenticationResult.NameIsOccupied;
        }

        var index = -1;
        IEnumerable<ViewerAccount>? accountsToSearch;

        switch (role)
        {
            case GameRole.Showman:
                accountsToSearch = new ViewerAccount[1] { _state.ShowMan };
                break;

            case GameRole.Player:
                accountsToSearch = _state.Players;

                if (_state.HostName == name) // Host is joining
                {
                    var players = _state.Players;

                    for (var i = 0; i < players.Count; i++)
                    {
                        if (players[i].Name == name)
                        {
                            index = i;
                            break;
                        }
                    }

                    if (index < 0)
                    {
                        return AuthenticationResult.PositionNotFound;
                    }
                }

                break;

            default: // Viewer
                accountsToSearch = _state.Viewers.Concat(
                    new ViewerAccount[] { new(Constants.FreePlace, false, false) { IsHuman = true } });

                break;
        }

        var found = false;

        if (index > -1)
        {
            var accounts = accountsToSearch.ToArray();

            var result = TryAuthenticateAccount(role, name, isMale, index, accounts[index], authProvider, externalUserId, badges);

            if (result.HasValue)
            {
                if (!result.Value)
                {
                    return AuthenticationResult.PlaceIsOccupied;
                }
                else
                {
                    found = true;
                }
            }
        }
        else
        {
            foreach (var account in accountsToSearch)
            {
                index++;

                var result = TryAuthenticateAccount(role, name, isMale, index, account, authProvider, externalUserId, badges);

                if (result.HasValue)
                {
                    if (!result.Value)
                    {
                        return AuthenticationResult.PlaceIsOccupied;
                    }
                    else
                    {
                        found = true;
                        break;
                    }
                }
            }
        }

        if (!found)
        {
            return AuthenticationResult.FreePlaceNotFound;
        }

        return AuthenticationResult.Ok;
    }

    /// <summary>
    /// Authenticates person in the game.
    /// </summary>
    public AuthenticationResult Authenticate(
        string name,
        bool isMale,
        GameRole role,
        string? password) =>
        _state.TaskLock.WithLock(() => AuthenticateCore(name, isMale, role, password));

    /// <summary>
    /// Authenticates person in the game asynchronously.
    /// </summary>
    public ValueTask<AuthenticationResult> AuthenticateAsync(
        string name,
        bool isMale,
        GameRole role,
        string? password,
        CancellationToken cancellationToken = default,
        string? authProvider = null,
        string? externalUserId = null,
        string[]? badges = null) =>
        _state.TaskLock.WithLockAsync(
            () => AuthenticateCore(name, isMale, role, password, authProvider, externalUserId, badges),
            cancellationToken);

    [Obsolete]
    private string GetAuthenticationErrorMessage(AuthenticationResult result) =>
        result switch
        {
            AuthenticationResult.Forbidden => LO[nameof(R.JoinForbidden)],
            AuthenticationResult.ForbiddenRole => LO[nameof(R.JoinRoleForbidden)],
            AuthenticationResult.WrongPassword => LO[nameof(R.WrongPassword)],
            AuthenticationResult.NameIsOccupied => LO[nameof(R.PersonWithSuchNameIsAlreadyInGame)],
            AuthenticationResult.PositionNotFound => LO[nameof(R.PositionNotFoundByIndex)],
            AuthenticationResult.PlaceIsOccupied => LO[nameof(R.PlaceIsOccupied)],
            AuthenticationResult.FreePlaceNotFound => LO[nameof(R.NoFreePlaceForName)],
            _ => "",
        };

    /// <summary>
    /// Processed received message.
    /// </summary>
    /// <param name="message">Received message.</param>
    public override ValueTask OnMessageReceivedAsync(Message message) =>
        _state.TaskLock.WithLockAsync(() =>
        {
            if (string.IsNullOrEmpty(message.Text))
            {
                return;
            }

            Controller.AddHistory($"[{message.Text}@{message.Sender}]");

            var args = message.Text.Split(Message.ArgsSeparatorChar);

            try
            {
                // Action according to protocol
                switch (args[0])
                {
                    case Messages.GameInfo: // TODO: will be deprecated after switching to SIGame 8
                        #region GameInfo

                        // Информация о текущей игре для подключающихся по сети
                        var res = new StringBuilder();
                        
                        res.Append(Messages.GameInfo);
                        res.Append(Message.ArgsSeparatorChar).Append(_state.RoomSettings.Name);
                        res.Append(Message.ArgsSeparatorChar).Append(_state.HostName);
                        res.Append(Message.ArgsSeparatorChar).Append(_state.Players.Count);

                        res.Append(Message.ArgsSeparatorChar).Append(_state.ShowMan.Name);
                        res.Append(Message.ArgsSeparatorChar).Append(_state.ShowMan.IsConnected ? '+' : '-');
                        res.Append(Message.ArgsSeparatorChar).Append('-');

                        for (int i = 0; i < _state.Players.Count; i++)
                        {
                            res.Append(Message.ArgsSeparatorChar).Append(_state.Players[i].Name);
                            res.Append(Message.ArgsSeparatorChar).Append(_state.Players[i].IsConnected ? '+' : '-');
                            res.Append(Message.ArgsSeparatorChar).Append('-');
                        }

                        for (int i = 0; i < _state.Viewers.Count; i++)
                        {
                            res.Append(Message.ArgsSeparatorChar).Append(_state.Viewers[i].Name);
                            res.Append(Message.ArgsSeparatorChar).Append(_state.Viewers[i].IsConnected ? '+' : '-');
                            res.Append(Message.ArgsSeparatorChar).Append('-');
                        }

                        _actions.SendMessage(res.ToString(), message.Sender);

                        #endregion
                        break;

                    case Messages.Connect: // TODO: will be deprecated after switching to SIGame 8
                        OnConnect(message, args);
                        break;

                    case SystemMessages.Disconnect: // TODO: will be deprecated after switching to SIGame 8
                        OnDisconnect(args);
                        break;

                    case Messages.Info:
                        OnInfo(message.Sender);
                        break;

                    case Messages.Config:
                        OnConfig(message, args);
                        break;

                    case Messages.SetOptions:
                        OnSetOptions(message, args);
                        break;

                    case Messages.SetChooser:
                        OnSetChooser(message, args);
                        break;

                    case Messages.SetJoinMode:
                        OnSetJoinMode(message, args);
                        break;

                    case Messages.Seat:
                        OnSeat(message, args);
                        break;

                    case Messages.Pause:
                        OnPause(message, args);
                        break;

                    case Messages.Start:
                        OnStart(message.Sender);
                        break;

                    case Messages.Ready:
                        OnReady(message, args);
                        break;

                    case Messages.Pin:
                        if (message.Sender == _state.HostName)
                        {
                            OnPin(message.Sender);
                        }
                        break;

                    case Messages.Avatar:
                        OnAvatar(message, args);
                        break;

                    case Messages.Choice:
                        OnChoice(message, args);
                        break;

                    case Messages.SelectTheme:
                        OnSelectTheme(message, args);
                        break;

                    case Messages.Toggle:
                        OnToggle(message, args);
                        break;

                    case Messages.I:
                        OnButtonPress(message.Sender, args.Length > 1 && int.TryParse(args[1], out var pressDuration) ? pressDuration : -1);
                        break;

                    case Messages.Pass:
                        OnPass(message);
                        break;

                    case Messages.AnswerVersion:
                        OnAnswerVersion(message, args);
                        break;

                    case Messages.Answer:
                        OnAnswer(message, args);
                        break;

                    case Messages.MediaLoaded:
                        OnMediaLoaded(message);
                        break;

                    case Messages.Atom:
                    case Messages.MediaCompleted:
                        OnMediaCompleted(message.Sender, args);
                        break;

                    case Messages.MediaPreloadProgress:
                        OnMediaPreloadProgress(message, args);
                        break;

                    case Messages.IsRight:
                        OnIsRight(message, args);
                        break;

                    case Messages.SelectPlayer:
                        {
                            if (_state.IsWaiting
                                && _state.DecisionMakers.Contains(message.Sender)
                                && args.Length > 1
                                && int.TryParse(args[1], out var playerIndex)
                                && playerIndex > -1
                                && playerIndex < _state.Players.Count
                                && _state.Players[playerIndex].Flag)
                            {
                                OnSelectedPlayer(playerIndex, message.Sender);
                            }
                        }
                        break;

                    case Messages.SetStake:
                        OnSetStake(message, args);
                        break;

                    case Messages.Delete:
                        OnDelete(message, args);
                        break;

                    case Messages.Apellate:
                        OnAppellation(message, args);
                        break;

                    case Messages.Change:
                        OnChanged(message, args);
                        break;

                    case Messages.Move:
                        OnMove(message, args);
                        break;

                    case Messages.Kick:
                        OnKick(message, args);
                        break;

                    case Messages.Ban:
                        OnBan(message, args);
                        break;

                    case Messages.Unban:
                        OnUnban(message, args);
                        break;

                    case Messages.SetHost:
                        OnSetHost(message, args);
                        break;

                    case Messages.Mark:
                        OnMark(args);
                        break;

                    case Messages.Validate:
                        OnValidate(message, args);
                        break;

                    case Messages.Leaderboard:
                        OnLeaderboard(message);
                        break;
                }
            }
            catch (Exception exc)
            {
                _client.Node.OnError(new Exception(message.Text, exc), true);
            }
        }, 5000);

    private void OnLeaderboard(Message message)
    {
        if (message.Sender != _state.HostName)
        {
            return;
        }

        _actions.ShowLeaderboard();
    }

    private void OnSetJoinMode(Message message, string[] args)
    {
        if (message.Sender != _state.HostName || args.Length <= 1 || !Enum.TryParse<JoinMode>(args[1], out var joinMode))
        {
            return;
        }

        _state.JoinMode = joinMode;
        _actions.SendMessageWithArgs(Messages.SetJoinMode, args[1], "+");
    }

    private void OnSeat(Message message, string[] args)
    {
        if (_state.JoinMode == JoinMode.OnlyViewer || args.Length <= 1)
        {
            return;
        }

        var viewer = _state.Viewers.FirstOrDefault(v => v.Name == message.Sender);

        if (viewer == null)
        {
            return;
        }

        var isPlayer = args[1] == Constants.Player;
        var index = 0;

        GamePersonAccount account;

        if (isPlayer)
        {
            if (args.Length <= 2 || !int.TryParse(args[2], out index) || index < 0 || index >= _state.Players.Count)
            {
                return;
            }

            account = _state.Players[index];
        }
        else if (args[1] == Constants.Showman)
        {
            account = _state.ShowMan;
        }
        else
        {
            return;
        }

        if (!account.IsHuman || account.IsConnected)
        {
            return;
        }

        var oldName = account.Name;

        if (!SetHumanPerson(isPlayer, account, viewer.Name, index))
        {
            return;
        }

        _actions.ConfigSet(args[1], index.ToString(), viewer.Name, viewer.IsMale);
        OnPersonsChanged(PersonsChangeKind.Joined, CreatePlaceChange(isPlayer, index, oldName));
    }

    private void OnMark(string[] args)
    {
        if (!_state.CanMarkQuestion || args.Length < 3)
        {
            return;
        }

        _state.GameResultInfo.ComplainedQuestions.Add(new QuestionReport
        {
            ThemeName = _state.Theme.Name,
            QuestionText = _state.Question == null ? null : _state.PackageDoc?.GetQuestionReportText(_state.Question) ?? "",
            ReportText = args[2]
        });
    }

    private void OnValidate(Message message, string[] args)
    {
        if (message.Sender != _state.ShowMan.Name || args.Length <= 2)
        {
            return;
        }

        var answer = args[1];
        var validationStatus = args[2] == "+";
        var validationFactor = args.Length > 3 && double.TryParse(args[3], CultureInfo.InvariantCulture, out var factor) && factor >= 0.0 ? factor : 1.0;

        // The showman validates answers in the order they have been asked,
        // so the verdict belongs to the earliest pending validation of this answer
        var validation = _state.QuestionPlay.Validations.FirstOrDefault(
            validation => validation.Answer == answer && !validation.Verdict.HasValue);

        if (validation == null)
        {
            return;
        }

        validation.Verdict = (validationStatus, validationFactor);

        if (Controller.TryFinishRace())
        {
            return;
        }

        if (_state.Decision == DecisionType.AnswerValidating && _state.QuestionPlay.Validations.All(v => v.Verdict.HasValue))
        {
            Controller.StopWaiting();
            Controller.ScheduleExecution(Tasks.MoveNext, 1, 1, true); // _controller.Stop(StopReason.Decision); not needed here
        }
    }

    private void OnPin(string hostName)
    {
        var pin = Controller.PinHelper?.GeneratePin() ?? 0;
        _actions.SendMessageToWithArgs(hostName, Messages.Pin, pin);
    }

    private void OnSelectedPlayer(int playerIndex, string messageSender)
    {
        switch (_state.Decision)
        {
            case DecisionType.StarterChoosing:
                _state.ChooserIndex = playerIndex;
                _controller.Stop(StopReason.Decision);
                break;

            case DecisionType.NextPersonStakeMaking:
                _state.Order[_state.OrderIndex] = playerIndex;
                Controller.CheckOrder(_state.OrderIndex);
                _controller.Stop(StopReason.Decision);
                break;

            case DecisionType.NextPersonFinalThemeDeleting:
                _state.ThemeDeleters?.Current.SetIndex(playerIndex);
                _controller.Stop(StopReason.Decision);
                break;

            case DecisionType.QuestionAnswererSelection:
                _state.AnswererIndex = playerIndex;
                _state.QuestionPlay.SetSingleAnswerer(playerIndex);

                if (_state.IsOralNow)
                {
                    _actions.Cancel(messageSender == _state.ShowMan.Name ? _state.Chooser.Name : _state.ShowMan.Name);
                }

                _controller.Stop(StopReason.Decision);
                break;

            default:
                return;
        }
    }

    private void OnChoice(Message message, string[] args)
    {
        if (!_state.IsWaiting
            || _state.Decision != DecisionType.QuestionSelection
            || args.Length != 3
            || _state.Chooser == null
            || message.Sender != _state.Chooser.Name
                && (!_state.IsOralNow || message.Sender != _state.ShowMan.Name))
        {
            return;
        }

        if (!int.TryParse(args[1], out var themeIndex) || !int.TryParse(args[2], out var questionIndex))
        {
            return;
        }

        if (themeIndex < 0 || themeIndex >= _state.TInfo.RoundInfo.Count)
        {
            return;
        }

        if (questionIndex < 0 || questionIndex >= _state.TInfo.RoundInfo[themeIndex].Questions.Count)
        {
            return;
        }

        if (!_state.TInfo.RoundInfo[themeIndex].Questions[questionIndex].IsActive())
        {
            return;
        }

        _state.ThemeIndex = themeIndex;
        _state.QuestionIndex = questionIndex;

        if (_state.IsOralNow)
        {
            _actions.Cancel(_state.ShowMan.Name);
        }

        if (Controller.CanPlayerAct())
        {
            _actions.Cancel(_state.Chooser.Name);
        }

        _controller.Stop(StopReason.Decision);
    }

    private void OnSelectTheme(Message message, string[] args)
    {
        if (!_state.IsWaiting
            || _state.Decision != DecisionType.ThemeSelection
            || args.Length != 2
            || _state.Chooser == null
            || message.Sender != _state.Chooser.Name
                && (!_state.IsOralNow || message.Sender != _state.ShowMan.Name))
        {
            return;
        }

        if (!int.TryParse(args[1], out var themeIndex) || !_state.ThemeSelectionOptions.Contains(themeIndex))
        {
            return;
        }

        _state.ThemeIndex = themeIndex;

        if (_state.IsOralNow)
        {
            _actions.Cancel(_state.ShowMan.Name);
        }

        if (Controller.CanPlayerAct())
        {
            _actions.Cancel(_state.Chooser.Name);
        }

        _controller.Stop(StopReason.Decision);
    }

    private void OnSetChooser(Message message, string[] args)
    {
        if (message.Sender != _state.ShowMan.Name || args.Length <= 1)
        {
            return;
        }

        if (!int.TryParse(args[1], out int playerIndex) || playerIndex <= -1 || playerIndex >= _state.Players.Count)
        {
            return;
        }

        if (_state.ChooserIndex == playerIndex)
        {
            return;
        }

        var isChoosingNow = _controller.Runner.PendingTask == Tasks.WaitChoose;

        if (isChoosingNow)
        {
            _controller.StopWaiting();

            if (_state.IsOralNow)
            {
                _actions.Cancel(_state.ShowMan.Name);
            }

            if (_state.Chooser != null && Controller.CanPlayerAct())
            {
                _actions.Cancel(_state.Chooser.Name);
            }
        }

        _state.ChooserIndex = playerIndex;
        _actions.SendMessageWithArgs(Messages.SetChooser, _state.ChooserIndex, "-", "+");

        if (isChoosingNow)
        {
            _controller.PlanExecution(Tasks.AskToSelectQuestion, 10);
        }
    }

    private void OnMediaLoaded(Message message) => _actions.SendMessageToWithArgs(_state.ShowMan.Name, Messages.MediaLoaded, message.Sender);

    private void OnMediaPreloadProgress(Message message, string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out var progress) || progress < 0 || progress > 100 || _state.HiddenPersons)
        {
            return;
        }
        
        _actions.InformMediaPreloadProgress(message.Sender, progress);
    }

    private void OnToggle(Message message, string[] args)
    {
        if (_state.TableController == null)
        {
            return;
        }

        if (message.Sender != _state.ShowMan.Name || args.Length < 3)
        {
            return;
        }

        if (!int.TryParse(args[1], out var themeIndex) || !int.TryParse(args[2], out var questionIndex))
        {
            return;
        }

        if (themeIndex < 0 || themeIndex >= _state.TInfo.RoundInfo.Count)
        {
            return;
        }

        if (questionIndex < 0 || questionIndex >= _state.TInfo.RoundInfo[themeIndex].Questions.Count)
        {
            return;
        }

        var question = _state.TInfo.RoundInfo[themeIndex].Questions[questionIndex];

        if (question.IsActive())
        {
            if (!_state.TableController.RemoveQuestion(themeIndex, questionIndex))
            {
                return;
            }

            var oldPrice = question.Price;
            question.Price = Question.InvalidPrice;
            _actions.SendMessageWithArgs(Messages.Toggle, themeIndex, questionIndex, Question.InvalidPrice);
        }
        else
        {
            if (!_state.TableController.RestoreQuestion(themeIndex, questionIndex))
            {
                return;
            }
        }
    }

    private void OnKick(Message message, string[] args)
    {
        if (message.Sender != _state.HostName || args.Length <= 1)
        {
            return;
        }

        var clientName = args[1];

        if (!_state.AllPersons.TryGetValue(clientName, out var person))
        {
            return;
        }

        if (person.Name == message.Sender)
        {
            _actions.SendMessageToWithArgs(message.Sender, Messages.UserError, ErrorCode.CannotKickYourSelf);
            return;
        }

        if (!person.IsHuman)
        {
            _actions.SendMessageToWithArgs(message.Sender, Messages.UserError, ErrorCode.CannotKickBots);
            return;
        }

        _actions.SendMessageToWithArgs(clientName, Messages.YouAreKicked);
        OnDisconnectRequested(clientName);

        var clientId = Master.Kick(clientName);

        if (clientId.Length > 0)
        {
            if (!_state.HiddenPersons)
            {
                _actions.SendMessageWithArgs(Messages.Banned, clientId, clientName);
            }
            else
            {
                _actions.SendMessageToWithArgs(_state.ShowMan.Name, Messages.Banned, clientId, clientName);
            }
        }
    }

    private void OnBan(Message message, string[] args)
    {
        if (message.Sender != _state.HostName || args.Length <= 1)
        {
            return;
        }

        var clientName = args[1];

        if (!_state.AllPersons.TryGetValue(clientName, out var person))
        {
            return;
        }

        if (person.Name == message.Sender)
        {
            _actions.SendMessageToWithArgs(message.Sender, Messages.UserError, ErrorCode.CannotKickYourSelf);
            return;
        }

        if (!person.IsHuman)
        {
            _actions.SendMessageToWithArgs(message.Sender, Messages.UserError, ErrorCode.CannotKickBots);
            return;
        }

        _actions.SendMessageToWithArgs(clientName, Messages.YouAreKicked);
        OnDisconnectRequested(clientName);

        var clientId = Master.Kick(clientName, true);

        if (clientId.Length > 0)
        {
            if (!_state.HiddenPersons)
            {
                _actions.SendMessageWithArgs(Messages.Banned, clientId, clientName);
            }
            else
            {
                _actions.SendMessageToWithArgs(_state.ShowMan.Name, Messages.Banned, clientId, clientName);
            }
        }
    }

    private void OnSetHost(Message message, string[] args)
    {
        if (_state.HiddenPersons)
        {
            return;
        }

        if (message.Sender != _state.HostName || args.Length <= 1)
        {
            return;
        }

        var clientName = args[1];

        if (!_state.AllPersons.TryGetValue(clientName, out var person))
        {
            return;
        }

        if (person.Name == message.Sender)
        {
            _actions.SendMessageToWithArgs(message.Sender, Messages.UserError, ErrorCode.CannotSetHostToYourself);
            return;
        }

        if (!person.IsHuman)
        {
            _actions.SendMessageToWithArgs(message.Sender, Messages.UserError, ErrorCode.CannotSetHostToBots);
            return;
        }

        UpdateHostName(person.Name, message.Sender);
    }

    private void OnUnban(Message message, string[] args)
    {
        if (message.Sender != _state.HostName || args.Length <= 1)
        {
            return;
        }

        var clientId = args[1];
        Master.Unban(clientId);
    }

    private void OnAvatar(Message message, string[] args)
    {
        if (args.Length < 3)
        {
            return;
        }

        var contentType = args[1];
        var avatarUri = args[2];
        var person = _state.MainPersons.FirstOrDefault(item => message.Sender == item.Name);

        if (person == null)
        {
            return;
        }

        if (contentType == ContentTypes.Image)
        {
            person.Picture = avatarUri;
        }
        else if (contentType == ContentTypes.Video && (avatarUri.Length == 0 || avatarUri.StartsWith(VideoAvatarUri)))
        {
            person.AvatarVideoUri = avatarUri;
        }
        else
        {
            return;
        }

        InformAvatar(person);
    }

    private void OnSetStake(Message message, string[] args)
    {
        if (!_state.IsWaiting
            || !_state.DecisionMakers.Contains(message.Sender)
            || args.Length <= 1
            || !Enum.TryParse<StakeModes>(args[1], out var stakeMode)
            || (_state.StakeModes & stakeMode) <= 0)
        {
            return;
        }

        var stakerName = message.Sender == _state.ShowMan.Name ? _state.DecisionMakers.First() : message.Sender;

        if (!_state.StakeLimits.TryGetValue(stakerName, out var stakeLimit))
        {
            return;
        }

        var stakeSum = 0;

        if (stakeMode == StakeModes.Stake)
        {
            if (args.Length < 2 || !int.TryParse(args[2], out stakeSum))
            {
                return;
            }

            if (stakeSum < stakeLimit.Minimum
                || stakeSum > stakeLimit.Maximum
                || stakeLimit.Step != 0 && stakeSum != stakeLimit.Maximum && (stakeSum - stakeLimit.Minimum) % stakeLimit.Step != 0)
            {
                return;
            }
        }

        switch (_state.Decision)
        {
            case DecisionType.StakeMaking:
                _state.StakeType = FromStakeMode(stakeMode);
                _state.StakeSum = stakeSum;
                _controller.Stop(StopReason.Decision);
                break;

            case DecisionType.QuestionPriceSelection:
                _state.CurPriceRight = stakeSum;
                _controller.Stop(StopReason.Decision);
                break;

            case DecisionType.HiddenStakeMaking:
                for (var i = 0; i < _state.Players.Count; i++)
                {
                    var player = _state.Players[i];

                    if (stakerName == player.Name)
                    {
                        player.PersonalStake = stakeSum;
                        _state.HiddenStakerCount--;
                        _state.StakeLimits.Remove(stakerName);

                        _actions.SendMessageWithArgs(Messages.PersonFinalStake, i);
                        break;
                    }
                }

                if (_state.HiddenStakerCount == 0)
                {
                    _controller.Stop(StopReason.Decision);
                }

                break;
        }

        if (_state.IsOralNow)
        {
            if (message.Sender == _state.ShowMan.Name)
            {
                if (Controller.CanPlayerAct())
                {
                    _actions.Cancel(stakerName);
                }
            }
            else
            {
                _actions.Cancel(_state.ShowMan.Name);
            }
        }
    }

    private static StakeMode? FromStakeMode(StakeModes stakeMode) =>
        stakeMode switch
        {
            StakeModes.AllIn => StakeMode.AllIn,
            StakeModes.Pass => StakeMode.Pass,
            _ => StakeMode.Sum
        };

    private void OnInfo(string person)
    {
        Inform(person);
        InformIdentities(person);
        InformReady(person);
        _actions.InformSums(person);
        InformGameStage(person);
    }

    private void InformIdentities(string person)
    {
        if (_state.HiddenPersons)
        {
            return;
        }

        foreach (var (personName, identity) in _state.Identities.Where(i => _state.AllPersons.ContainsKey(i.Key)))
        {
            _actions.InformUserIdentity(personName, identity.Provider, identity.UserId, identity.Badges, person);
        }
    }

    private void InformReady(string person)
    {
        if (_state.HiddenPersons)
        {
            return;
        }

        foreach (var item in _state.MainPersons)
        {
            if (item.Ready)
            {
                _actions.SendMessage($"{Messages.Ready}\n{item.Name}", person);
            }
        }
    }

    private void InformGameStage(string person)
    {
        var roundIndex = _controller.Engine.RoundIndex;
        _actions.InformStageInfo(person, roundIndex);
        _actions.InformQuestionCounter(_state.QuestionCounter, person);

        if ((_state.InformStages & InformStages.RoundNames) > 0)
        {
            _actions.InformRoundsNames(person);
        }

        // To save traffic, do not send round content info on reconnection
        //if ((ClientData.InformStages & InformStages.RoundContent) > 0)
        //{
        //    _gameActions.InformRoundContent(person);
        //}

        if ((_state.InformStages & InformStages.RoundThemesNames) > 0)
        {
            _actions.InformRoundThemesNames(person, _state.ThemesPlayMode);
        }

        if ((_state.InformStages & InformStages.RoundThemesComments) > 0)
        {
            _actions.InformRoundThemesComments(person);
        }

        if ((_state.InformStages & InformStages.Table) > 0)
        {
            _actions.InformTable(person);
        }

        if ((_state.InformStages & InformStages.Theme) > 0)
        {
            _actions.InformTheme(person);
        }

        if ((_state.InformStages & InformStages.Question) > 0 && _state.Question != null)
        {
            _actions.SendMessageToWithArgs(person, Messages.Choice, _state.ThemeIndex, _state.QuestionIndex, _state.Question.Price);
        }

        if ((_state.InformStages & InformStages.Layout) > 0)
        {
            _actions.InformLayout(person);
            // TODO: send already displayed answer options and their state
        }

        if ((_state.InformStages & InformStages.ContentShape) > 0)
        {
            _actions.SendContentShape(person);
            // TODO: send already displayed content part
        }

        if (_state.Stage == GameStage.Before && _state.RoomSettings.IsAutomatic)
        {
            var leftTimeBeforeStart = Constants.AutomaticGameStartDuration - (int)(DateTime.UtcNow - _state.TimerStartTime[2]).TotalSeconds * 10;

            if (leftTimeBeforeStart > 0)
            {
                _actions.InformTimerGameStart(leftTimeBeforeStart, person);
            }
        }

        // Send last visual message to restore table state for reconnected player
        if (_state.ComplexVisualState != null)
        {
            foreach (var visualMessageList in _state.ComplexVisualState)
            {
                if (visualMessageList == null)
                {
                    continue;
                }

                foreach (var visualMessage in visualMessageList)
                {
                    _actions.SendMessage(visualMessage, person);
                }
            }
        }
        else if (!string.IsNullOrEmpty(_state.LastVisualMessage))
        {
            _actions.SendMessage(_state.LastVisualMessage, person);
        }

        if (_state.Stage == GameStage.Round) // TODO: keep all timers state on server and send it to client on reconnection
        {
            _actions.SendMessageWithArgs(Messages.Timer, 0, MessageParams.Timer_Go, _state.TimeSettings.Round * 10);
        }

        _actions.SendMessageToWithArgs(person, Messages.Pause, _state.TInfo.Pause ? '+' : '-', 0, 0, 0); // TODO: fill time values

        if (_state.Decision == DecisionType.Appellation)
        {
            var canProcessAppellation = _state.Players.Any(p => p.Name == person && p.AppellationFlag);

            if (canProcessAppellation)
            {
                _actions.SendMessageToWithArgs(person, Messages.Appellation, '+');
            }
        }
        else if (_state.Decision == DecisionType.Pressing)
        {
            var personIsPlayerAndCanPress = _state.Players.Any(p => p.Name == person && p.Flag);

            if (personIsPlayerAndCanPress)
            {
                _actions.SendMessageToWithArgs(person, Messages.Try);
            }
        }
        else if (_state.Decision == DecisionType.AnswerValidating)
        {
            if (person == _state.ShowMan.Name)
            {
                var answerer = _state.Answerer;

                if (answerer != null)
                {
                    var answer = answerer.Answer ?? "";

                    _actions.SendMessage(
                        _controller.BuildValidation2Message(answerer.Name, answer, !_state.QuestionPlay.FlexiblePrice),
                        _state.ShowMan.Name);
                }
            }
        }
        // TODO: support all other decision types with appropriate messages. It is much better to implement uviversal waiting cache and resend required messages

        if (_state.ChooserIndex != -1)
        {
            _actions.SendMessageToWithArgs(person, Messages.SetChooser, _state.ChooserIndex, "-", "INITIAL");
        }
    }

    private void OnDelete(Message message, string[] args)
    {
        if (!_state.IsWaiting ||
            _state.Decision != DecisionType.ThemeDeleting ||
            _state.ActivePlayer == null ||
            message.Sender != _state.ActivePlayer.Name && (!_state.IsOralNow || message.Sender != _state.ShowMan.Name))
        {
            return;
        }

        if (!int.TryParse(args[1], out int themeIndex) || themeIndex <= -1 || themeIndex >= _state.TInfo.RoundInfo.Count)
        {
            return;
        }

        if (_state.TInfo.RoundInfo[themeIndex].Name == QuestionHelper.InvalidThemeName)
        {
            return;
        }

        _state.ThemeIndexToDelete = themeIndex;

        if (_state.IsOralNow)
        {
            _actions.Cancel(_state.ShowMan.Name);
        }

        if (Controller.CanPlayerAct())
        {
            _actions.Cancel(_state.ActivePlayer.Name);
        }

        _controller.Stop(StopReason.Decision);
    }

    private void OnDisconnect(string[] args)
    {
        if (args.Length < 3 || !_state.AllPersons.TryGetValue(args[1], out var account))
        {
            return;
        }

        var withError = args[2] == "+";

        _actions.InformDisconnected(account.Name);
        _state.Identities.Remove(account.Name);

        _state.BeginUpdatePersons($"Disconnected {account.Name}");

        var oldName = account.Name;
        var isViewer = false;

        try
        {
            account.IsConnected = false;
            isViewer = _state.Viewers.Remove(account);

            if (!isViewer)
            {
                var isBefore = _state.Stage == GameStage.Before;

                if (account is GamePersonAccount person)
                {
                    person.Name = Constants.FreePlace;
                    person.Picture = "";

                    if (isBefore)
                    {
                        person.Ready = false;
                    }
                }
            }
        }
        finally
        {
            _state.EndUpdatePersons();
        }

        if (!isViewer)
        {
            var isPlayer = !ReferenceEquals(account, _state.ShowMan);
            var index = isPlayer ? _state.Players.FindIndex(p => ReferenceEquals(p, account)) : -1;

            OnPersonsChanged(PersonsChangeKind.Disconnected, CreatePlaceChange(isPlayer, index, oldName), withError);
        }

        if (_state.HiddenPersons && _state.Players.Contains(account))
        {
            _actions.InformPlayerCount();
        }

        if (args[1] == _state.HostName && !_state.HiddenPersons)
        {
            // A new host must be assigned if possible.
            // The host is assigned randomly

            SelectNewHost();

            if (_state.Rules.Managed && !_controller.Runner.IsRunning)
            {
                if (_controller.StopReason == StopReason.Pause || _state.TInfo.Pause)
                {
                    _controller.AddHistory("Managed game pause autoremoved");
                    _controller.OnPauseCore(false);
                    return;
                }

                _controller.AddHistory("Managed game move autostarted");

                _state.MoveDirection = MoveDirections.Next;
                _controller.Stop(StopReason.Move);
            }
        }

    }

    [Obsolete]
    private void OnConnect(Message message, string[] args)
    {
        if (args.Length < 4)
        {
            return;
        }

        var role = args[1] == Constants.Showman ? GameRole.Showman :
                   args[1] == Constants.Player ? GameRole.Player : GameRole.Viewer;
        
        var name = args[2];
        var isMale = args[3] == "m";

        var result = AuthenticateCore(name, isMale, role, null);

        if (result != AuthenticationResult.Ok)
        {
            var msg = new MessageBuilder(SystemMessages.Refuse, GetAuthenticationErrorMessage(result)).Build();
            _actions.SendMessage(msg, message.Sender);
            return;
        }

        Master.AuthenticateConnection(message.Sender[1..], name);
        _actions.SendMessage(Messages.Accepted, message.Sender);
    }

    private void SelectNewHost()
    {
        static bool canBeHost(ViewerAccount account) => account.IsHuman && account.IsConnected;

        string? newHostName = null;

        if (canBeHost(_state.ShowMan))
        {
            newHostName = _state.ShowMan.Name;
        }
        else
        {
            var availablePlayers = _state.Players.Where(canBeHost).ToArray();

            if (availablePlayers.Length > 0)
            {
                var index = Random.Shared.Next(availablePlayers.Length);
                newHostName = availablePlayers[index].Name;
            }
            else
            {
                var availableViewers = _state.Viewers.Where(canBeHost).ToArray();

                if (availableViewers.Length > 0)
                {
                    var index = Random.Shared.Next(availableViewers.Length);
                    newHostName = availableViewers[index].Name;
                }
            }
        }

        UpdateHostName(newHostName);
    }

    private void UpdateHostName(string? newHostName, string source = "")
    {
        _state.HostName = newHostName;
        _actions.SendMessageWithArgs(Messages.Hostname, newHostName ?? "", source);
    }

    private void OnAppellation(Message message, string[] args)
    {
        if (_state.QuestionPlay.AppellationState == AppellationState.None)
        {
            return;
        }

        var isAppellationForRightAnswer = args.Length == 1 || args[1] == "+";
        var appellationSource = message.Sender;

        if (isAppellationForRightAnswer)
        {
            var found = false;

            foreach (var answerResult in _state.QuestionHistory)
            {
                if (answerResult.PlayerIndex < 0 || answerResult.PlayerIndex >= _state.Players.Count)
                {
                    continue;
                }

                var player = _state.Players[answerResult.PlayerIndex];

                if (player.Name == appellationSource && !answerResult.IsRight)
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                // Appellation for right answer, but no wrong answers found
                return;
            }
        }
        else // appellation against right answer
        {
            if (_controller.HaveMultipleAnswerers())
            {
                return; // Appellation for wrong answer not allowed when multiple answerers
            }

            var found = false;

            for (var i = 0; i < _state.Players.Count; i++)
            {
                if (_state.Players[i].Name == appellationSource)
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                // Appellation for wrong answer, but player not found
                return;
            }

            if (!_state.QuestionHistory.Any(result => result.IsRight))
            {
                // Appellation for wrong answer, but no right answers found
                return;
            }
        }

        if (_state.QuestionPlay.Appellations.Any(a => a.Item1 == appellationSource || !a.Item2 && !isAppellationForRightAnswer))
        {
            // Appellation already exists for this source or appellation for wrong answer already given
            return;
        }

        _state.QuestionPlay.Appellations.Add((appellationSource, isAppellationForRightAnswer));

        _actions.SendMessageWithArgs(Messages.PlayerAppellating, appellationSource);

        if (_state.QuestionPlay.AppellationState == AppellationState.Collecting)
        {
            return;
        }

        _controller.ProcessNextAppellationRequest(true);
    }

    private void OnChanged(Message message, string[] args)
    {
        if (message.Sender != _state.ShowMan.Name || args.Length != 3)
        {
            return;
        }

        if (!int.TryParse(args[1], out var playerIndex) ||
            !int.TryParse(args[2], out var sum) ||
            playerIndex < 1 ||
            playerIndex > _state.Players.Count)
        {
            return;
        }

        var player = _state.Players[playerIndex - 1];
        player.Sum = sum;

        if (!_state.HiddenPersons)
        {
            _actions.SendMessageWithArgs(Messages.PlayerScoreChanged, playerIndex - 1, sum);
        }
        else
        {
            _actions.SendMessageToWithArgs(player.Name, Messages.PlayerScoreChanged, 0, sum);
        }
            
        _actions.InformSums();

        _controller.AddHistory($"Sum change: {playerIndex - 1} = {sum}");
    }

    private void OnMove(Message message, string[] args)
    {
        if (message.Sender != _state.HostName && message.Sender != _state.ShowMan.Name || args.Length <= 1)
        {
            return;
        }

        if (!int.TryParse(args[1], out int direction))
        {
            return;
        }

        var moveDirection = (MoveDirections)direction;

        if (moveDirection < MoveDirections.RoundBack || moveDirection > MoveDirections.Round)
        {
            return;
        }

        switch (moveDirection)
        {
            case MoveDirections.RoundBack:
                if (!_controller.Engine.CanMoveBackRound)
                {
                    return;
                }

                break;

            case MoveDirections.Back:
                if (!_controller.Engine.CanMoveBack)
                {
                    return;
                }

                break;

            case MoveDirections.Next:
                if (_state.MoveNextBlocked)
                {
                    return;
                }

                break;

            case MoveDirections.RoundNext:
                if (!_controller.Engine.CanMoveNextRound)
                {
                    return;
                }

                break;

            case MoveDirections.Round:
                if (!_controller.Engine.CanMoveNextRound && !_controller.Engine.CanMoveBackRound ||
                    _state.Package == null ||
                    args.Length <= 2 ||
                    !int.TryParse(args[2], out int roundIndex) ||
                    roundIndex < 0 ||
                    roundIndex >= _state.Rounds.Length ||
                    _state.Rounds[roundIndex].Index == _controller.Engine.RoundIndex)
                {
                    return;
                }

                _state.TargetRoundIndex = _state.Rounds[roundIndex].Index;
                break;
        }

        // Resume paused game
        if (_state.TInfo.Pause)
        {
            _controller.OnPauseCore(false);

            if (moveDirection == MoveDirections.Next)
            {
                return;
            }
        }

        _controller.AddHistory($"Move started: {moveDirection}");

        _state.MoveDirection = moveDirection;
        _controller.Stop(StopReason.Move);
    }

    private void OnReady(Message message, string[] args)
    {
        if (_state.Stage != GameStage.Before)
        {
            return;
        }

        var readyAll = true;
        var found = false;
        var toReady = args.Length == 1 || args[1] == "+";

        foreach (var item in _state.MainPersons)
        {
            if (message.Sender == item.Name && (toReady && !item.Ready || !toReady && item.Ready))
            {
                item.Ready = toReady;
                found = true;
            }

            readyAll = readyAll && item.Ready;
        }

        if (found && !_state.HiddenPersons)
        {
            _actions.OnReady(message.Sender, toReady);
        }

        if (readyAll)
        {
            StartGame();
        }
        else if (_state.RoomSettings.IsAutomatic)
        {
            if (_state.Players.All(player => player.IsConnected))
            {
                StartGame();
            }
        }
    }

    private void OnPause(Message message, string[] args)
    {
        if (message.Sender != _state.HostName && message.Sender != _state.ShowMan.Name || args.Length <= 1)
        {
            return;
        }

        _controller.OnPauseCore(args[1] == "+");
    }

    private void OnMediaCompleted(string sender, string[] args)
    {
        if (!_state.QuestionPlay.CollectMediaCompletions)
        {
            return;
        }

        Completion? completion;
        var completions = _state.QuestionPlay.MediaContentCompletions;

        if (args.Length > 2)
        {
            var contentType = args[1];
            var contentValue = args[2];

            if (!completions.TryGetValue((contentType, contentValue), out completion))
            {
                return;
            }
        }
        else if (completions.Count == 0)
        {
            return;
        }
        else
        {
            completion = completions.Values.First();
        }

        // Only human showman and players are tracked; repeated completions are ignored
        if (!completion.TryComplete(sender))
        {
            return;
        }

        if (!_state.IsPlayingMedia || _state.TInfo.Pause)
        {
            return;
        }

        if (completion.IsComplete)
        {
            _state.IsPlayingMedia = false;
            _controller.RescheduleTask();
        }
        else if (completion.Current * 2 >= completion.Total)
        {
            // 50% reached: start or rewind the finalization timer on each new completion
            _controller.RescheduleTask(MediaFinalizationTime);
        }
    }

    private void OnAnswerVersion(Message message, string[] args)
    {
        if (_state.Decision != DecisionType.Answering || args[1].Length == 0)
        {
            return;
        }

        if (Controller.HaveMultipleAnswerers())
        {
            for (var i = 0; i < _state.Players.Count; i++)
            {
                if (_state.Players[i].Name == message.Sender && _state.QuestionPlay.AnswererIndicies.Contains(i))
                {
                    _state.Players[i].Answer = args[1];
                    return;
                }
            }

            return;
        }

        var answerer = _state.Answerer;
        
        if (!_state.IsWaiting || answerer == null || !answerer.IsHuman || answerer.Name != message.Sender)
        {
            return;
        }

        answerer.Answer = args[1];
    }

    private void OnAnswer(Message message, string[] args)
    {
        if (_state.Decision != DecisionType.Answering)
        {
            return;
        }

        if (Controller.HaveMultipleAnswerers())
        {
            _state.AnswererIndex = -1; // TODO: do not use AnswererIndex here - update player answer directly

            for (var i = 0; i < _state.Players.Count; i++)
            {
                if (_state.Players[i].Name == message.Sender
                    && _state.QuestionPlay.AnswererIndicies.Contains(i)
                    && _state.Players[i].Flag)
                {
                    _state.AnswererIndex = i;
                    _state.Players[i].Flag = false;
                    _state.QuestionPlay.AnswerOrder.Add(i);

                    _actions.InformPlayerState(PlayerState.HasAnswered, i);

                    if (_state.QuestionPlay.AnswerOptions == null
                        && _state.QuestionPlay.AnswerType == AnswerType.Text
                        && _state.Players[i].IsHuman
                        && args[1].Length > 0)
                    {
                        var answer = args[1];

                        if (!_state.Rules.ValidateEqualAnswersSeparately
                            && _state.QuestionPlay.Validations.Any(validation => validation.Answer == answer))
                        {
                            break; // The verdict for the equal answer is applied automatically
                        }

                        _state.QuestionPlay.Validations.Add(new AnswerValidation(i, answer));
                        _actions.AskValidate(_state.ShowMan.Name, i, answer, !_state.QuestionPlay.FlexiblePrice);
                    }

                    break;
                }
            }

            if (_state.AnswererIndex == -1)
            {
                return;
            }
        }
        else if (!_state.IsWaiting
            || _state.Answerer != null
                && _state.Answerer.Name != message.Sender
                && !(_state.IsOralNow && message.Sender == _state.ShowMan.Name))
        {
            return;
        }

        if (_state.Answerer == null || _state.Question == null)
        {
            return;
        }

        if (!_state.Answerer.IsHuman)
        {
            var isSure = args.Length > 2 && args[2] == "+";

            if (args[1] == MessageParams.Answer_Right)
            {
                if (_state.QuestionPlay.AnswerOptions != null)
                {
                    var rightLabel = _state.Question.Right.FirstOrDefault();
                    _state.Answerer.Answer = rightLabel;
                }
                else
                {
                    _state.Answerer.Answer = (_state.Question.Right.FirstOrDefault() ?? "(...)").GrowFirstLetter();
                    _state.Answerer.AnswerIsWrong = false;
                }
            }
            else if (_state.QuestionPlay.AnswerOptions != null)
            {
                var rightLabel = _state.Question.Right.FirstOrDefault();
                var wrongOptions = _state.QuestionPlay.AnswerOptions.Where(o => o.Label != rightLabel && !_state.QuestionPlay.UsedAnswerOptions.Contains(o.Label)).ToArray();
                var wrong = wrongOptions[Random.Shared.Next(wrongOptions.Length)];

                _state.Answerer.Answer = wrong.Label;
            }
            else
            {
                _state.Answerer.AnswerIsWrong = true;

                var restwrong = new List<string>();

                foreach (var wrong in _state.Question.Wrong)
                {
                    if (!_state.QuestionPlay.UsedWrongVersions.Contains(wrong))
                    {
                        restwrong.Add(wrong);
                    }
                }

                if (restwrong.Count == 0 && _state.PackageStatisticsProvider != null)
                {
                    var rejectedAnswers = _state.PackageStatisticsProvider.GetRejectedAnswers(Controller.Engine.RoundIndex, _state.ThemeIndex, _state.QuestionIndex);

                    foreach (var wrong in rejectedAnswers)
                    {
                        if (!_state.QuestionPlay.UsedWrongVersions.Contains(wrong))
                        {
                            restwrong.Add(wrong);
                        }
                    }
                }

                if (restwrong.Count == 0)
                {
                    restwrong.Add("-");
                }

                var wrongIndex = Random.Shared.Next(restwrong.Count);

                if (!Controller.HaveMultipleAnswerers())
                {
                    _state.QuestionPlay.UsedWrongVersions.Add(restwrong[wrongIndex]);
                }

                _state.Answerer.Answer = restwrong[wrongIndex].GrowFirstLetter();
            }
        }
        else
        {
            if (_state.QuestionPlay.AnswerType == AnswerType.Client)
            {
                _state.Answerer.Answer = args[1] == MessageParams.Answer_Right ? "+" : "-";
                _state.Answerer.AnswerIsWrong = args[1] != MessageParams.Answer_Right;
            }
            else if (args[1].Length > 0)
            {
                _state.Answerer.Answer = args[1];
                _state.Answerer.AnswerIsWrong = false;
            }
            else
            {
                _state.Answerer.Answer = "-";
                _state.Answerer.AnswerIsWrong = true;
            }

            if (_state.IsOralNow)
            {
                if (message.Sender == _state.ShowMan.Name)
                {
                    if (_state.Answerer != null)
                    {
                        _actions.Cancel(_state.Answerer.Name);
                    }
                }
                else if (!Controller.HaveMultipleAnswerers())
                {
                    _actions.Cancel(_state.ShowMan.Name);
                }
            }
        }

        _state.AnswerCount--;

        if (_controller.TryFinishRace())
        {
            return;
        }

        if (_state.AnswerCount == 0)
        {
            _controller.Stop(StopReason.Decision);
        }
    }

    private void OnIsRight(Message message, string[] args)
    {
        if (!_state.IsWaiting || args.Length <= 1)
        {
            return;
        }

        if ((_state.Decision == DecisionType.AnswerValidating || _state.IsOralNow && _state.Decision == DecisionType.Answering) &&
            _state.ShowMan != null &&
            message.Sender == _state.ShowMan.Name &&
            _state.Answerer != null)
        {
            _state.Decision = DecisionType.AnswerValidating;
            _state.Answerer.AnswerIsRight = args[1] == "+";
            _state.Answerer.AnswerValidationFactor = args.Length > 2 && double.TryParse(args[2], CultureInfo.InvariantCulture, out var factor) && factor >= 0.0 ? factor : 1.0;
            _state.ShowmanDecision = true;

            if (_state.Answerer != null
                && _state.IsOralNow
                && (_state.QuestionPlay.AnswerOptions == null || !_state.Rules.OralPlayersActions))
            {
                // Cancelling Oral Answer player mode
                _actions.Cancel(_state.Answerer.Name);
            }

            _controller.Stop(StopReason.Decision);
            return;
        }

        if (_state.Decision == DecisionType.Appellation)
        {
            for (var i = 0; i < _state.Players.Count; i++)
            {
                if (_state.Players[i].AppellationFlag && _state.Players[i].Name == message.Sender)
                {
                    if (args[1] == "+")
                    {
                        _state.AppellationPositiveVoteCount++;
                    }
                    else
                    {
                        _state.AppellationNegativeVoteCount++;
                    }

                    _state.Players[i].AppellationFlag = false;
                    _state.AppellationAwaitedVoteCount--;
                    _actions.SendMessageWithArgs(Messages.PlayerState, PlayerState.HasAnswered, i);
                    break;
                }
            }

            if (_state.AppellationAwaitedVoteCount == 0)
            {
                _controller.Stop(StopReason.Decision);
            }

            var halfVoteCount = _state.AppellationTotalVoteCount / 2;

            if (_state.AppellationPositiveVoteCount > halfVoteCount || _state.AppellationNegativeVoteCount > halfVoteCount)
            {
                _actions.SendAppellationCancellationsToActivePlayers();
                _controller.Stop(StopReason.Decision);
            }
        }
    }

    private void OnPass(Message message)
    {
        if (!_state.IsQuestionAskPlaying) // TODO: this condition looks ugly and unnecessary
        {
            return;
        }

        if (_state.Decision == DecisionType.Answering && _state.QuestionPlay.IsRace)
        {
            OnRacePass(message.Sender);
            return;
        }

        var nextTask = Controller.Runner.PendingTask;

        if (nextTask == Tasks.AskStake
            || _state.Decision == DecisionType.StakeMaking
            || _state.Decision == DecisionType.NextPersonStakeMaking)
        {
            // Sending pass in stakes in advance
            if (_state.Decision == DecisionType.StakeMaking && _state.ActivePlayer?.Name == message.Sender)
            {
                return; // Currently making stake player can pass with the standard button
            }

            // Stake making pass
            for (var i = 0; i < _state.Players.Count; i++)
            {
                var player = _state.Players[i];

                if (player.Name == message.Sender)
                {
                    if (player.StakeMaking && i != _state.Stakes.StakerIndex) // Current stakes winner cannot pass
                    {
                        player.StakeMaking = false;

                        _state.OrderHistory.Append("Player passed on stakes making: ")
                            .Append(i)
                            .Append(' ')
                            .Append(_state.ActivePlayer?.StakeMaking)
                            .AppendLine();

                        // TODO: leave only one pass message
                        _actions.SendMessageWithArgs(Messages.Pass, i);
                        _actions.SendMessageWithArgs(Messages.PersonStake, i, 2);

                        if (nextTask == Tasks.AskStake
                            && _state.ActivePlayer != null
                            && _state.ActivePlayer.StakeMaking)
                        {
                            // We do not interrupt DecisionType.StakeMaking of the current player
                            Controller.TryDetectStakesWinner();
                        }
                        else if (_state.Decision == DecisionType.NextPersonStakeMaking)
                        {
                            player.Flag = false;
                            var possibleStakers = _state.Players.Where(p => p.Flag).ToList();

                            if (possibleStakers.Count == 1)
                            {
                                var stakerIndex = _state.Players.IndexOf(possibleStakers[0]);
                                _state.Order[_state.OrderIndex] = stakerIndex;
                                Controller.CheckOrder(_state.OrderIndex);
                                _actions.Cancel(_state.ShowMan.Name);
                                _controller.Stop(StopReason.Decision);
                            }
                        }
                    }

                    break;
                }
            }

            return;
        }

        var canPressChanged = false;

        // Player can pass while somebody is answering
        // so accepting pass and moving to answer are separate actions
        for (var i = 0; i < _state.Players.Count; i++)
        {
            var player = _state.Players[i];

            if (player.Name == message.Sender && player.CanPress)
            {
                player.CanPress = false;

                if (!_state.HiddenPersons)
                {
                    _actions.SendMessageWithArgs(Messages.Pass, i);
                }

                canPressChanged = true;
                break;
            }
        }

        // The answerer has already been detected (the button has been pressed) but has not been asked for the answer yet.
        // Moving to answer here would override the pending Tasks.AskAnswer/Tasks.AskAnswerDeferred task
        // and the answerer would lose their answer.
        // These indicies are reset in InitQuestionState() and ContinueQuestion(),
        // so the question is still finished by ContinueQuestion() when nobody can press anymore
        var answererIsPending = _state.PendingAnswererIndex != -1 || _state.PendingAnswererIndicies.Count > 0;

        if (canPressChanged
            && !answererIsPending
            && _state.Players.All(p => !p.CanPress || !p.IsConnected)
            && (_state.Decision == DecisionType.None || _state.Decision == DecisionType.Pressing) // TODO: Can this state be described in a more clear way?
            && !_state.TInfo.Pause
            && !_state.QuestionPlay.IsAnswer)
        {
            _controller.MoveToAnswer();
            _controller.ScheduleExecution(Tasks.WaitTry, 1, force: true);
        }
    }

    /// <summary>
    /// Handles player refusal to answer in the "firstCorrect" completion mode.
    /// The player gets the same outcome as a player who has not answered, but the answering stage does not wait for them anymore.
    /// </summary>
    /// <param name="playerName">Passing player name.</param>
    private void OnRacePass(string playerName)
    {
        for (var i = 0; i < _state.Players.Count; i++)
        {
            var player = _state.Players[i];

            if (player.Name != playerName)
            {
                continue;
            }

            if (!player.Flag || !_state.QuestionPlay.AnswererIndicies.Contains(i))
            {
                return; // The player has already answered or passed, or the race is already finished
            }

            player.Flag = false;
            _actions.SendMessageWithArgs(Messages.Pass, i);
            _state.AnswerCount--;

            if (_state.AnswerCount == 0)
            {
                _controller.Stop(StopReason.Decision);
            }

            return;
        }
    }

    /// <summary>
    /// Handles player button press.
    /// </summary>
    /// <param name="playerName">Pressed player name.</param>
    /// <param name="pressDurationMs">Player reaction time.</param>
    private void OnButtonPress(string playerName, int pressDurationMs)
    {
        if (_state.TInfo.Pause)
        {
            return;
        }

        if (_state.Decision != DecisionType.Pressing)
        {
            // Just show that the player has misfired the button
            HandlePlayerMisfire(playerName);
            return;
        }

        // Detect possible answerer
        var answererIndex = DetectAnswererIndex(playerName);

        if (answererIndex == -1)
        {
            return;
        }

        var buttonPressMode = _state.Rules.ButtonPressMode;

        switch (buttonPressMode)
        {
            case SI.Contracts.ButtonPressMode.FirstWins:
                ProcessAnswerer_FirstWinsServer(answererIndex);
                break;

            case SI.Contracts.ButtonPressMode.RandomWithinInterval:
                ProcessAnswerer_RandomWithinInterval(answererIndex);
                break;

            case SI.Contracts.ButtonPressMode.FirstWinsClient:
                ProcessAnswerer_FirstWinsClient(answererIndex, pressDurationMs);
                break;

            default:
                break;
        }
    }

    private void ProcessAnswerer_FirstWinsServer(int answererIndex)
    {
        _state.PendingAnswererIndex = answererIndex;

        if (_controller.Stop(StopReason.Answer))
        {
            _state.Decision = DecisionType.None;
        }
    }

    private void ProcessAnswerer_RandomWithinInterval(int answererIndex)
    {
        if (!_state.PendingAnswererIndicies.Contains(answererIndex))
        {
            _state.PendingAnswererIndicies.Add(answererIndex);
        }

        if (!_state.IsDeferringAnswer)
        {            
            _state.WaitInterval = Math.Max(1, Math.Min(30, _state.TimeSettings.ButtonsAccepting / 100));
            _controller.Stop(StopReason.Wait);
        }
    }

    private void ProcessAnswerer_FirstWinsClient(int answererIndex, int pressDurationMs)
    {
        if (_state.PendingAnswererIndex == -1 || pressDurationMs > 0 && pressDurationMs < _state.AnswererPressDuration)
        {
            _state.PendingAnswererIndex = answererIndex;
            _state.AnswererPressDuration = pressDurationMs > 0 ? pressDurationMs : _state.TimeSettings.ButtonsAccepting;
        }
        else
        {
            _state.PendingAnswererIndicies.Add(answererIndex);
        }

        if (!_state.IsDeferringAnswer)
        {
            _state.WaitInterval = _state.TimeSettings.ButtonsAccepting / 100;
            _controller.Stop(StopReason.Wait);
        }
    }

    private int DetectAnswererIndex(string playerName)
    {
        var answererIndex = -1;
        var blockingButtonTime = _state.TimeSettings.ButtonBlocking;

        for (var i = 0; i < _state.Players.Count; i++)
        {
            var player = _state.Players[i];

            if (player.Name == playerName)
            {
                if (!player.CanPress)
                {
                    break;
                }

                if (DateTime.UtcNow.Subtract(player.LastBadTryTime).TotalSeconds < blockingButtonTime)
                {
                    break;
                }

                answererIndex = i;
                break;
            }
        }

        return answererIndex;
    }

    private void HandlePlayerMisfire(string playerName)
    {
        for (var i = 0; i < _state.Players.Count; i++)
        {
            var player = _state.Players[i];

            if (player.Name == playerName)
            {
                if (_state.Answerer != player)
                {
                    if (player.CanPress)
                    {
                        player.LastBadTryTime = DateTime.UtcNow;
                        _actions.SendMessageWithArgs(Messages.PlayerState, PlayerState.Lost, i);
                    }
                }

                return;
            }
        }
    }

    private void OnDisconnectRequested(string person) => DisconnectRequested?.Invoke(this, person);

    /// <summary>
    /// Updates game configuration.
    /// </summary>
    private void OnConfig(Message message, string[] args)
    {
        if (message.Sender != _state.HostName || args.Length <= 1)
        {
            return;
        }

        if (_state.HostName == null || !_state.AllPersons.TryGetValue(_state.HostName, out var host))
        {
            return;
        }

        switch (args[1])
        {
            case MessageParams.Config_AddTable:
                AddTable(message, host);
                break;

            case MessageParams.Config_DeleteTable:
                DeleteTable(message, args, host);
                break;

            case MessageParams.Config_Free:
                FreeTable(message, args, host);
                break;

            case MessageParams.Config_Set:
                SetPerson(message, args, host);
                break;

            case MessageParams.Config_ChangeType:
                if (args.Length > 2)
                {
                    ChangePersonType(args[2], args.Length < 4 ? "" : args[3], host);
                }
                break;
        }
    }

    private void AddTable(Message message, Account host)
    {
        if (_state.Players.Count >= Constants.MaxPlayers)
        {
            return;
        }

        var newAccount = new ViewerAccount(Constants.FreePlace, false, false) { IsHuman = true };

        _state.BeginUpdatePersons("AddTable " + message.Text);

        try
        {
            _state.Players.Add(new GamePlayerAccount(newAccount));
            Controller.AddHistory($"Player added (total: {_state.Players.Count})");
        }
        finally
        {
            _state.EndUpdatePersons();
        }

        var info = new StringBuilder(Messages.Config).Append(Message.ArgsSeparatorChar)
            .Append(MessageParams.Config_AddTable).Append(Message.ArgsSeparatorChar);

        AppendAccountExt(newAccount, info);

        _actions.SendMessage(info.ToString());

        OnPersonsChanged(
            PersonsChangeKind.TableAdded,
            new PersonPlaceChange(GameRole.Player, _state.Players.Count - 1, null, newAccount.Name));
    }

    private void DeleteTable(Message message, string[] args, Account host)
    {
        if (args.Length <= 2)
        {
            return;
        }

        var indexStr = args[2];

        if (_state.Players.Count <= 2
            || !int.TryParse(indexStr, out int index)
            || index <= -1
            || index >= _state.Players.Count)
        {
            return;
        }

        var account = _state.Players[index];
        var isOnline = account.IsConnected;
        var oldName = account.Name;

        _state.BeginUpdatePersons("DeleteTable " + message.Text);

        try
        {
            _state.Players.RemoveAt(index);
            Controller.AddHistory($"Player removed at {index}; AnswererIndex: {_state.AnswererIndex}");

            try
            {
                DropPlayerIndex(index);
            }
            catch (Exception exc)
            {
                throw new InvalidOperationException(
                    $"DropPlayerIndex error. Persons history: {_state.PersonsUpdateHistory}; logic history: {Controller.PrintHistory()}; stake history: {_state.OrderHistory}",
                    exc);
            }

            if (isOnline && account.IsHuman)
            {
                _state.Viewers.Add(account);
            }
        }
        finally
        {
            _state.EndUpdatePersons();
        }

        if (!account.IsHuman)
        {
            // Удалить клиента компьютерного игрока
            if (!_client.Node.DeleteClient(account.Name))
            {
                _client.Node.OnError(new Exception($"Cannot delete client {account.Name}"), true);
            }
            else if (_client.Node.Contains(account.Name))
            {
                _client.Node.OnError(new Exception($"Client {account.Name} was deleted but is still present on the server!"), true);
            }
        }

        _actions.SendMessageWithArgs(Messages.Config, MessageParams.Config_DeleteTable, index);

        if (_state.Stage == GameStage.Before)
        {
            var readyAll = _state.MainPersons.All(p => p.Ready);

            if (readyAll)
            {
                 StartGame();
            }
        }

        OnPersonsChanged(PersonsChangeKind.TableRemoved, new PersonPlaceChange(GameRole.Player, index, oldName, null));
    }

    /// <summary>
    /// Correctly removes player from the game adjusting game state.
    /// </summary>
    /// <param name="playerIndex">Index of the player to remove.</param>
    private void DropPlayerIndex(int playerIndex)
    {
        if (_state.ChooserIndex > playerIndex)
        {
            _state.ChooserIndex--;
        }
        else if (_state.ChooserIndex == playerIndex)
        {
            DropCurrentChooser();
        }

        _state.QuestionPlay.RemovePlayer(playerIndex);

        if (_state.AnswererIndex > playerIndex)
        {
            _state.AnswererIndex--;
            Controller.AddHistory($"AnswererIndex reduced to {_state.AnswererIndex}");
        }
        else if (_state.AnswererIndex == playerIndex)
        {
            DropCurrentAnswerer();
        }

        if (_state.AppelaerIndex > playerIndex)
        {
            _state.AppelaerIndex--;
        }
        else if (_state.AppelaerIndex == playerIndex)
        {
            DropCurrentAppelaer();
        }

        if (Controller.Stakes.HandlePlayerDrop(playerIndex))
        {
            Controller.AddHistory($"StakerIndex set to {_state.Stakes.StakerIndex}");
        }

        // TODO: move to stakes.HandlePlayerDrop()
        if (_state.Question != null
            && _state.QuestionTypeName == QuestionTypes.Stake
            && _state.Order.Length > 0)
        {
            DropPlayerFromStakes(playerIndex);
        }

        if (Controller.HaveMultipleAnswerers())
        {
            DropPlayerFromAnnouncing(playerIndex);
        }

        DropPlayerFromThemeDeleters(playerIndex);
        DropPlayerFromQuestionHistory(playerIndex);
        ValidatePlayers();

        if (!_state.IsWaiting)
        {
            return;
        }

        switch (_state.Decision)
        {
            case DecisionType.StarterChoosing:
                // Asking again
                _actions.Cancel(_state.ShowMan.Name);
                _controller.StopWaiting();
                _controller.PlanExecution(Tasks.AskFirst, 20);
                break;
        }
    }

    private void DropPlayerFromThemeDeleters(int playerIndex)
    {
        var themeDeleters = _state.ThemeDeleters;

        if (themeDeleters == null)
        {
            return;
        }

        Controller.AddHistory($"ThemeDeleters before remove: {themeDeleters}");
        themeDeleters.RemoveAt(playerIndex);
        Controller.AddHistory($"ThemeDeleters removed: {playerIndex}; result: {themeDeleters}");

        if (!_state.IsWaiting)
        {
            return;
        }

        if (_state.Decision == DecisionType.NextPersonFinalThemeDeleting)
        {
            if (themeDeleters.IsEmpty())
            {
                _controller.StopWaiting();
                _state.MoveDirection = MoveDirections.RoundNext;
                _controller.Stop(StopReason.Move);
            }
            else
            {
                var indicies = themeDeleters.Current.PossibleIndicies;
                var hasAnyFlag = false;

                for (var i = 0; i < _state.Players.Count; i++)
                {
                    _state.Players[i].Flag = indicies.Contains(i);
                    hasAnyFlag = true;
                }

                if (!hasAnyFlag)
                {
                    _controller.PlanExecution(Tasks.AskToDelete, 10);
                }
            }
        }
        else if (_state.Decision == DecisionType.ThemeDeleting)
        {
            if (themeDeleters.IsEmpty())
            {
                _controller.StopWaiting();
                _state.MoveDirection = MoveDirections.RoundNext;
                _controller.Stop(StopReason.Move);
            }
        }
    }

    private void DropPlayerFromQuestionHistory(int playerIndex)
    {
        var newHistory = new List<AnswerResult>();

        for (var i = 0; i < _state.QuestionHistory.Count; i++)
        {
            var answerResult = _state.QuestionHistory[i];

            if (answerResult.PlayerIndex == playerIndex)
            {
                continue;
            }

            var newPlayerIndex = answerResult.PlayerIndex - (answerResult.PlayerIndex > playerIndex ? 1 : 0);
            newHistory.Add(new AnswerResult(newPlayerIndex, answerResult.IsRight, answerResult.Sum));
        }

        _state.QuestionHistory.Clear();
        _state.QuestionHistory.AddRange(newHistory);
    }

    private void ValidatePlayers()
    {
        var playersAreValid = _state.PlayersValidator == null || _state.PlayersValidator();

        if (playersAreValid)
        {
            return;
        }

        _controller.StopWaiting();
        _state.MoveDirection = MoveDirections.RoundNext;
        _controller.Stop(StopReason.Move);
    }

    private void DropPlayerFromStakes(int playerIndex)
    {
        var currentOrder = _state.Order;
        var currentOrderIndex = _state.OrderIndex;
        var currentStaker = currentOrderIndex == -1 ? -1 : currentOrder[currentOrderIndex];

        _state.OrderHistory
            .Append("DropPlayerFromStakes. Before ")
            .Append(playerIndex)
            .Append(' ')
            .Append(string.Join(",", currentOrder))
            .AppendFormat(" {0}", _state.OrderIndex)
            .AppendLine();

        var newOrder = new int[_state.Players.Count];

        for (int i = 0, j = 0; i < currentOrder.Length; i++)
        {
            if (currentOrder[i] == playerIndex)
            {
                if (_state.OrderIndex >= i)
                {
                    _state.OrderIndex--; // -1 - OK
                }
            }
            else
            {
                newOrder[j++] = currentOrder[i] - (currentOrder[i] > playerIndex ? 1 : 0);

                if (j == newOrder.Length)
                {
                    break;
                }
            }
        }

        if (_state.OrderIndex == currentOrder.Length - 1)
        {
            _state.OrderIndex = newOrder.Length - 1;
        }

        _state.Order = newOrder;

        _state.OrderHistory
            .Append("DropPlayerFromStakes. After ")
            .Append(string.Join(",", newOrder))
            .AppendFormat(" {0}", _state.OrderIndex)
            .AppendLine();

        if (!_state.Players.Any(p => p.StakeMaking))
        {
            Controller.AddHistory("Last staker dropped");
            _state.SkipQuestion?.Invoke();
            Controller.PlanExecution(Tasks.MoveNext, 20, 1);
        }
        else if (currentOrderIndex != -1 && _state.OrderIndex == -1
            || currentStaker != -1 && _state.Order[_state.OrderIndex] == -1)
        {
            Controller.AddHistory("Current staker dropped");

            if (_state.Decision == DecisionType.StakeMaking || _state.Decision == DecisionType.NextPersonStakeMaking)
            {
                // Staker has been deleted. We need to move game further
                if (_state.IsOralNow || _state.Decision == DecisionType.NextPersonStakeMaking)
                {
                    _actions.Cancel(_state.ShowMan.Name);
                }

                ContinueMakingStakes();
            }
        }
        else if (_state.Decision == DecisionType.NextPersonStakeMaking)
        {
            _actions.Cancel(_state.ShowMan.Name);
            ContinueMakingStakes();
        }
    }

    private void DropCurrentChooser()
    {
        // Give turn to player with least score
        _state.ChooserIndex = _controller.DetectPlayerIndexWithLowestSum();
    }

    private void DropCurrentAppelaer()
    {
        _state.AppelaerIndex = -1;
        Controller.AddHistory($"AppelaerIndex dropped");

        if (_state.Decision == DecisionType.Appellation)
        {
            _actions.SendAppellationCancellationsToActivePlayers();
            _controller.Stop(StopReason.Decision);
        }
    }

    /// <summary>
    /// Correctly removes current answerer from the game.
    /// </summary>
    private void DropCurrentAnswerer()
    {
        // Drop answerer index
        _state.AnswererIndex = -1;

        if (!_state.IsQuestionAskPlaying)
        {
            return;
        }

        var nextTask = Controller.Runner.PendingTask;

        Controller.AddHistory(
            $"AnswererIndex dropped; nextTask = {nextTask};" +
            $" ClientData.Decision = {_state.Decision}");

        if ((_state.Decision == DecisionType.Answering ||
            _state.Decision == DecisionType.AnswerValidating) && !Controller.HaveMultipleAnswerers())
        {
            // Answerer has been dropped. The game should be moved forward
            Controller.StopWaiting();

            _actions.Cancel(_state.ShowMan.Name);

            Controller.PlanExecution(Tasks.ContinueQuestion, 1);
        }
        else if (nextTask == Tasks.AskRight || nextTask == Tasks.WaitRight)
        {
            _actions.Cancel(_state.ShowMan.Name);

            // Player has been removed after giving answer. But the answer has not been validated by showman yet
            if (_state.QuestionPlay.AnswererIndicies.Count == 0)
            {
                Controller.PlanExecution(Tasks.ContinueQuestion, 1);
            }
            else
            {
                Controller.PlanExecution(Tasks.Announce, 15);
            }
        }
        else if (_state.QuestionPlay.AnswererIndicies.Count == 0 && !_state.QuestionPlay.UseButtons)
        {
            _state.SkipQuestion?.Invoke();
            Controller.PlanExecution(Tasks.MoveNext, 20, 1);
        }
        else if (nextTask == Tasks.AnnounceStake)
        {
            Controller.PlanExecution(Tasks.Announce, 15);
        }
    }

    private void DropPlayerFromAnnouncing(int index)
    {
        if (_state.AnnouncedAnswerersEnumerator == null)
        {
            return;
        }

        Controller.AddHistory($"AnnouncedAnswerersEnumerator before update: {_state.AnnouncedAnswerersEnumerator}");
        _state.AnnouncedAnswerersEnumerator.Update(CustomEnumeratorUpdaters.RemoveByIndex(index));
        Controller.AddHistory($"AnnouncedAnswerersEnumerator after update: {_state.AnnouncedAnswerersEnumerator}");
    }

    private void ContinueMakingStakes()
    {
        Controller.AddHistory("ContinueMakingStakes");

        var previousDecision = _state.Decision;
        Controller.StopWaiting(); // Drops ClientData.Decision

        if (Controller.TryDetectStakesWinner())
        {
            if (_state.Stake == -1)
            {
                _state.Stake = _state.CurPriceRight;
            }

            return;
        }

        if (_state.OrderIndex > -1 && previousDecision == DecisionType.NextPersonStakeMaking)
        {
            Controller.AddHistory("Rolling order index back");
            _state.OrderIndex--;
        }

        Controller.PlanExecution(Tasks.AskStake, 20);
    }

    private void FreeTable(Message message, string[] args, Account host)
    {
        if (args.Length <= 2)
        {
            return;
        }

        var personType = args[2];

        GamePersonAccount account;
        int index = -1;
        var isPlayer = personType == Constants.Player;

        if (isPlayer)
        {
            if (args.Length < 4)
            {
                return;
            }

            var indexStr = args[3];

            if (!int.TryParse(indexStr, out index) || index < 0 || index >= _state.Players.Count)
            {
                return;
            }

            account = _state.Players[index];
        }
        else
        {
            account = _state.ShowMan;
        }

        if (!account.IsConnected || !account.IsHuman)
        {
            return;
        }

        var newAccount = new Account { IsHuman = true, Name = Constants.FreePlace };
        var oldName = account.Name;

        _state.BeginUpdatePersons("FreeTable " + message.Text);

        try
        {
            if (isPlayer)
            {
                _state.Players[index] = new GamePlayerAccount(newAccount);
                InheritAccountState(_state.Players[index], account);
            }
            else
            {
                _state.ShowMan = new GamePersonAccount(newAccount);
            }

            account.Ready = false;

            _state.Viewers.Add(account);
        }
        finally
        {
            _state.EndUpdatePersons();
        }

        foreach (var item in _state.MainPersons)
        {
            if (item.Ready)
            {
                _actions.SendMessage($"{Messages.Ready}\n{item.Name}", message.Sender);
            }
        }

        _actions.SendMessageWithArgs(Messages.Config, MessageParams.Config_Free, args[2], args[3]);

        OnPersonsChanged(PersonsChangeKind.Freed, CreatePlaceChange(isPlayer, index, oldName));
    }

    private static void InheritAccountState(GamePlayerAccount gamePlayerAccount, ViewerAccount account)
    {
        if (account is not GamePlayerAccount playerAccount)
        {
            return;
        }

        gamePlayerAccount.Flag = playerAccount.Flag;
        gamePlayerAccount.AppellationFlag = playerAccount.AppellationFlag;
        gamePlayerAccount.StakeMaking = playerAccount.StakeMaking;
        gamePlayerAccount.CanPress = playerAccount.CanPress;
        gamePlayerAccount.InGame = playerAccount.InGame;
        // TODO: think about inheriting other properties
    }

    private void SetPerson(Message message, string[] args, Account host)
    {
        if (args.Length <= 4)
        {
            return;
        }

        var personType = args[2];
        var replacer = args[4];

        // Who is replaced
        GamePersonAccount account;
        int index = -1;

        var isPlayer = personType == Constants.Player;

        if (isPlayer)
        {
            var indexStr = args[3];

            if (!int.TryParse(indexStr, out index) || index < 0 || index >= _state.Players.Count)
            {
                return;
            }

            account = _state.Players[index];
        }
        else
        {
            account = _state.ShowMan;
        }

        var oldName = account.Name;
        GamePersonAccount? newAccount;
        PersonPlaceChange? swappedPlace = null;

        if (!account.IsHuman)
        {
            if (_state.AllPersons.ContainsKey(replacer))
            {
                _actions.SendMessageToWithArgs(message.Sender, Messages.UserError, ErrorCode.PersonAlreadyExists);
                return;
            }

            _state.BeginUpdatePersons($"SetComputerPerson {account.Name} {account.IsConnected} {replacer} {index}");

            try
            {
                newAccount = isPlayer
                    ? ReplaceComputerPlayer(index, account.Name, replacer)
                    : ReplaceComputerShowman(account.Name, replacer);

                if (newAccount is GamePlayerAccount playerAccount)
                {
                    InheritAccountState(playerAccount, account);
                }
            }
            finally
            {
                _state.EndUpdatePersons();
            }

            if (newAccount == null)
            {
                return;
            }
        }
        else
        {
            var isShowmanSwapped = _state.ShowMan.Name == replacer && _state.ShowMan.IsHuman;
            var swappedIndex = isShowmanSwapped ? -1 : _state.Players.FindIndex(p => p.Name == replacer && p.IsHuman);

            if (!SetHumanPerson(isPlayer, account, replacer, index))
            {
                return;
            }

            newAccount = account;

            if (isShowmanSwapped || swappedIndex > -1)
            {
                swappedPlace = CreatePlaceChange(!isShowmanSwapped, swappedIndex, replacer);
            }
        }

        _actions.ConfigSet(args[2], args[3], args[4], account.IsMale);

        InformAvatar(newAccount);

        var place = CreatePlaceChange(isPlayer, index, oldName);

        OnPersonsChanged(
            PersonsChangeKind.Replaced,
            swappedPlace == null ? new[] { place } : new[] { place, swappedPlace });
    }

    internal GamePersonAccount? ReplaceComputerShowman(string oldName, string replacer)
    {
        for (var j = 0; j < _defaultShowmans.Length; j++)
        {
            if (_defaultShowmans[j].Name == replacer)
            {
                _client.Node.DeleteClient(oldName);

                return CreateNewComputerShowman(_defaultShowmans[j]);
            }
        }

        _client.Node.OnError(new Exception($"Default showman with name {replacer} not found"), true);
        return null;
    }

    internal GamePlayerAccount? ReplaceComputerPlayer(int index, string oldName, string replacer)
    {
        for (var j = 0; j < _defaultPlayers.Length; j++)
        {
            if (_defaultPlayers[j].Name == replacer)
            {
                _client.Node.DeleteClient(oldName);

                return CreateNewComputerPlayer(index, _defaultPlayers[j]);
            }
        }

        _client.Node.OnError(new Exception($"Default player with name {replacer} not found"), true);
        return null;
    }

    internal bool SetHumanPerson(bool isPlayer, GamePersonAccount account, string replacer, int index)
    {
        int otherIndex = -1;
        // Who replaces
        ViewerAccount? otherAccount = null;

        _state.BeginUpdatePersons($"SetHumanPerson {account.Name} {account.IsConnected} {replacer} {index}");

        try
        {
            if (_state.ShowMan.Name == replacer && _state.ShowMan.IsHuman)
            {
                otherAccount = _state.ShowMan;

                _state.ShowMan = new GamePersonAccount(account)
                {
                    Ready = account.Ready,
                    IsConnected = account.IsConnected,
                };

                Controller.SendQuestionAnswersToShowman();
            }
            else
            {
                for (var i = 0; i < _state.Players.Count; i++)
                {
                    if (_state.Players[i].Name == replacer && _state.Players[i].IsHuman)
                    {
                        otherAccount = _state.Players[i];

                        _state.Players[i] = new GamePlayerAccount(account)
                        {
                            Ready = account.Ready,
                            IsConnected = account.IsConnected,
                            Flag = _state.Players[i].Flag,
                            Sum = _state.Players[i].Sum
                        };

                        InheritAccountState(_state.Players[i], otherAccount);

                        otherIndex = i;
                        break;
                    }
                }

                if (otherIndex == -1)
                {
                    for (var i = 0; i < _state.Viewers.Count; i++)
                    {
                        if (_state.Viewers[i].Name == replacer) // always IsHuman
                        {
                            otherAccount = _state.Viewers[i];
                            otherIndex = i;

                            if (account.IsConnected)
                            {
                                _state.Viewers[i] = new ViewerAccount(account) { IsConnected = true };
                            }
                            else
                            {
                                _state.Viewers.RemoveAt(i);
                            }

                            break;
                        }
                    }
                }

                if (otherIndex == -1 || otherAccount == null)
                {
                    return false;
                }
            }

            // Human account is replaced by another human account
            var otherPerson = otherAccount as GamePersonAccount;

            if (isPlayer)
            {
                var previousPlayer = _state.Players[index];

                _state.Players[index] = new GamePlayerAccount(otherAccount)
                {
                    IsConnected = otherAccount.IsConnected,
                    Sum = previousPlayer.Sum
                };

                InheritAccountState(_state.Players[index], previousPlayer);

                if (otherPerson != null)
                {
                    _state.Players[index].Ready = otherPerson.Ready;
                }
            }
            else
            {
                _state.ShowMan = new GamePersonAccount(otherAccount)
                {
                    IsConnected = otherAccount.IsConnected,
                };

                if (otherPerson != null)
                {
                    _state.ShowMan.Ready = otherPerson.Ready;
                }

                Controller.SendQuestionAnswersToShowman();
            }

            InformAvatar(otherAccount);
            return true;
        }
        finally
        {
            _state.EndUpdatePersons();
        }
    }

    internal void ChangePersonType(string personType, string indexStr, ViewerAccount? responsePerson)
    {
        GamePersonAccount account;
        int index = -1;

        var isPlayer = personType == Constants.Player;

        if (isPlayer)
        {
            if (!int.TryParse(indexStr, out index) || index < 0 || index >= _state.Players.Count)
            {
                return;
            }

            account = _state.Players[index];
        }
        else
        {
            account = _state.ShowMan;
        }

        if (account == null)
        {
            _state.Host.LogWarning("ChangePersonType: account == null");
            return;
        }

        var newType = !account.IsHuman;
        var oldName = account.Name;
        string newName = "";
        bool newIsMale = true;

        ViewerAccount? newAcc;

        _state.BeginUpdatePersons($"ChangePersonType {personType} {indexStr}");

        try
        {
            if (account.IsConnected && account.IsHuman)
            {
                _state.Viewers.Add(account);
            }

            if (!account.IsHuman)
            {
                if (!_client.Node.DeleteClient(account.Name))
                {
                    _client.Node.OnError(new Exception($"Cannot delete client {account.Name}"), true);
                }
                else if (_client.Node.Contains(account.Name))
                {
                    _client.Node.OnError(new Exception($"Client {account.Name} was deleted but is still present on the server!"), true);
                }

                account.IsHuman = true;
                newName = account.Name = Constants.FreePlace;
                account.Picture = "";
                account.Ready = false;
                account.IsConnected = false;

                if (!isPlayer)
                {
                    _state.IsOral = _state.Rules.Oral && _state.ShowMan.IsHuman;
                }
            }
            else if (isPlayer)
            {
                if (_defaultPlayers == null)
                {
                    return;
                }

                var visited = new List<int>();

                for (var i = 0; i < _state.Players.Count; i++)
                {
                    if (i != index && _state.Players[i].IsConnected)
                    {
                        for (var j = 0; j < _defaultPlayers.Length; j++)
                        {
                            if (_defaultPlayers[j].Name == _state.Players[i].Name)
                            {
                                visited.Add(j);
                                break;
                            }
                        }
                    }
                }

                var rand = Random.Shared.Next(_defaultPlayers.Length - visited.Count - 1);

                while (visited.Contains(rand))
                {
                    rand++;
                }

                var compPlayer = _defaultPlayers[rand];
                var newPlayerAccount = CreateNewComputerPlayer(index, compPlayer);
                InheritAccountState(newPlayerAccount, account);
                newAcc = newPlayerAccount;
                newName = newAcc.Name;
                newIsMale = newAcc.IsMale;
            }
            else
            {
                var showman = new ComputerAccount(_defaultShowmans[0]);
                var name = showman.Name;
                var nameIndex = 0;

                while (nameIndex < Constants.MaxPlayers && _state.AllPersons.ContainsKey(name))
                {
                    name = $"{showman.Name} {nameIndex++}";
                }

                showman.Name = name;

                newAcc = CreateNewComputerShowman(showman);
                newName = newAcc.Name;
                newIsMale = newAcc.IsMale;

                _state.IsOral = _state.Rules.Oral && _state.ShowMan.IsHuman;
            }
        }
        finally
        {
            _state.EndUpdatePersons();
        }

        foreach (var item in _state.MainPersons)
        {
            if (item.Ready)
            {
                _actions.SendMessage($"{Messages.Ready}\n{item.Name}");
            }
        }

        _actions.SendMessageWithArgs(Messages.Config, MessageParams.Config_ChangeType, personType, index, newType ? '+' : '-', newName, newIsMale ? '+' : '-');
        OnPersonsChanged(PersonsChangeKind.TypeChanged, CreatePlaceChange(isPlayer, index, oldName));
    }

    private GamePlayerAccount CreateNewComputerPlayer(int index, ComputerAccount account)
    {
        var newAccount = new GamePlayerAccount
        {
            IsHuman = false,
            Name = account.Name,
            IsMale = account.IsMale,
            Picture = account.Picture,
            IsConnected = true
        };

        _state.Players[index] = newAccount;

        var playerClient = Network.Clients.Client.Create(newAccount.Name, _client.Node);
        var state = new PersonState(account.Picture);
        var actions = new PersonActions(playerClient);
        var controller = new PersonComputerController(state, actions, new Intelligence(account), GameRole.Player);
        _ = new Player(playerClient, controller, actions, state);

        OnInfo(newAccount.Name);

        return newAccount;
    }

    private GamePersonAccount CreateNewComputerShowman(ComputerAccount account)
    {
        if (_state.Host == null)
        {
            throw new InvalidOperationException($"{nameof(CreateNewComputerShowman)}: this.ClientData.BackLink == null");
        }

        var newAccount = new GamePersonAccount
        {
            IsHuman = false,
            Name = account.Name,
            IsMale = account.IsMale,
            Picture = account.Picture,
            IsConnected = true
        };

        _state.ShowMan = newAccount;

        var showmanClient = Network.Clients.Client.Create(newAccount.Name, _client.Node);
        var state = new PersonState(account.Picture);
        var actions = new PersonActions(showmanClient);
        
        var controller = new PersonComputerController(
            state,
            actions,
            new Intelligence(account),
            GameRole.Showman);
        
        var showman = new Showman(showmanClient, controller, actions, state);

        OnInfo(newAccount.Name);
        Controller.SendQuestionAnswersToShowman();

        return newAccount;
    }

    internal void OnStart(string sender)
    {
        if (sender != _state.HostName || _state.Stage != GameStage.Before)
        {
            return;
        }

        StartGame();
    }

    private void StartGame()
    {
        _state.Stage = GameStage.Begin;
        _state.GameResultInfo.StartTime = DateTimeOffset.UtcNow;

        _controller.OnStageChanged(GameStages.Started, "");
        _actions.InformStage();

        _state.IsOral = _state.Rules.Oral && _state.ShowMan.IsHuman;

        _controller.ScheduleExecution(Tasks.StartGame, 1, 1);
    }

    private void ShareIdentities(string name, string? authProvider, string? externalUserId, string[]? badges)
    {
        if (_state.HiddenPersons)
        {
            return;
        }

        if (string.IsNullOrEmpty(authProvider) || string.IsNullOrEmpty(externalUserId))
        {
            _state.Identities.Remove(name);
            return;
        }

        var personBadges = badges ?? [];
        _state.Identities[name] = (authProvider, externalUserId, personBadges);
        _actions.InformUserIdentity(name, authProvider, externalUserId, personBadges, NetworkConstants.Everybody);
    }

    private bool? TryAuthenticateAccount(
        GameRole role,
        string name,
        bool isMale,
        int index,
        ViewerAccount account,
        string? authProvider = null,
        string? externalUserId = null,
        string[]? badges = null)
    {
        if (account.IsConnected)
        {
            return account.Name == name ? false : null;
        }

        var oldName = account.Name;
        _state.BeginUpdatePersons($"Connected {name} as {role} at {index}");

        try
        {
            var append = role == GameRole.Viewer && account.Name == Constants.FreePlace;

            account.Name = name;
            account.IsMale = isMale;
            account.Picture = "";
            account.IsConnected = true;

            if (append)
            {
                _state.Viewers.Add(new ViewerAccount(account) { IsConnected = account.IsConnected });
            }
        }
        finally
        {
            _state.EndUpdatePersons();
        }

        _actions.InformConnected(name, role, index, isMale);
        ShareIdentities(name, authProvider, externalUserId, badges);

        if (_state.HiddenPersons && role == GameRole.Player)
        {
            _actions.InformPlayerCount();
        }

        if (_state.HostName == null && !_state.RoomSettings.IsAutomatic)
        {
            UpdateHostName(name);
        }

        if (role == GameRole.Showman)
        {
            Controller.SendQuestionAnswersToShowman();
        }

        if (role != GameRole.Viewer)
        {
            OnPersonsChanged(
                PersonsChangeKind.Joined,
                CreatePlaceChange(role == GameRole.Player, index, oldName));
        }

        return true;
    }

    private PersonPlaceChange CreatePlaceChange(bool isPlayer, int index, string oldName) =>
        isPlayer
            ? new PersonPlaceChange(GameRole.Player, index, oldName, _state.Players[index].Name)
            : new PersonPlaceChange(GameRole.Showman, -1, oldName, _state.ShowMan.Name);

    private void OnPersonsChanged(PersonsChangeKind kind, PersonPlaceChange place, bool withError = false) =>
        OnPersonsChanged(kind, new[] { place }, withError);

    // Called under the game lock; the dispatcher takes the same lock before extracting a batch.
    private void OnPersonsChanged(PersonsChangeKind kind, PersonPlaceChange[] places, bool withError = false)
    {
        var persons = _state.Players
            .Select(p => CreatePersonData(p, GameRole.Player))
            .Prepend(CreatePersonData(_state.ShowMan, GameRole.Showman))
            .ToArray();

        _personsChanges.Enqueue(new PersonsChange(kind, places, persons, withError));

        if (!_isRaisingPersonsChanged)
        {
            _isRaisingPersonsChanged = true;
            _ = Task.Run(RaisePersonsChangedAsync);
        }
    }

    private async Task RaisePersonsChangedAsync()
    {
        try
        {
            while (true)
            {
                var changes = await _state.TaskLock.WithLockAsync(() =>
                {
                    if (_personsChanges.Count == 0)
                    {
                        _isRaisingPersonsChanged = false;
                        return Array.Empty<PersonsChange>();
                    }

                    var batch = _personsChanges.ToArray();
                    _personsChanges.Clear();
                    return batch;
                });

                if (changes.Length == 0)
                {
                    return;
                }

                foreach (var change in changes)
                {
                    try
                    {
                        PersonsChanged?.Invoke(this, change);
                    }
                    catch (Exception exc)
                    {
                        _client.Node.OnError(exc, true);
                    }
                }
            }
        }
        catch (Exception exc)
        {
            _client.Node.OnError(exc, true);
        }
    }

    private void InformAvatar(ViewerAccount account)
    {
        if (_state.HiddenPersons)
        {
            return;
        }

        foreach (var personName in _state.AllPersons.Keys)
        {
            if (personName != NetworkConstants.GameName)
            {
                InformAvatar(account, personName);
            }
        }
    }

    private void InformAvatar(ViewerAccount account, string receiver)
    {
        if (!string.IsNullOrEmpty(account.Picture))
        {
            var link = CreateUri(account.Name, account.Picture, receiver);

            if (link != null)
            {
                _actions.SendMessageToWithArgs(receiver, Messages.Avatar, account.Name, ContentTypes.Image, link);
            }
        }

        if (!string.IsNullOrEmpty(account.AvatarVideoUri))
        {
            _actions.SendMessageToWithArgs(receiver, Messages.Avatar, account.Name, ContentTypes.Video, account.AvatarVideoUri);
        }
    }

    private string? CreateUri(string personName, string avatarUri, string receiver)
    {
        var local = _client.Node.Contains(receiver);

        if (!Uri.TryCreate(avatarUri, UriKind.RelativeOrAbsolute, out var uri))
        {
            return null;
        }

        if (!uri.IsAbsoluteUri || uri.Scheme == "file" && !CoreManager.Instance.FileExists(avatarUri))
        {
            return null;
        }

        var remote = !local && uri.Scheme == "file";
        var isUri = avatarUri.StartsWith("URI: ");

        if (isUri || remote)
        {
            string path;

            if (isUri)
            {
                path = avatarUri[5..];
            }
            else
            {
                if (!_state.Host.AreCustomAvatarsSupported)
                {
                    return null;
                }

                var complexName = $"{(personName != null ? personName + "_" : "")}{Path.GetFileName(avatarUri)}";

                if (!_avatarHelper.FileExists(complexName))
                {
                    _avatarHelper.AddFile(avatarUri, complexName);
                }

                path = _fileShare.CreateResourceUri(ResourceKind.Avatar, new Uri(complexName, UriKind.Relative));
            }

            return path;
        }
        else
        {
            return avatarUri;
        }
    }

    /// <summary>
    /// Начать игру даже при отсутствии участников (заполнив пустые слоты ботами)
    /// </summary>
    internal void AutoGame()
    {
        // Заполняем пустые слоты ботами
        for (var i = 0; i < _state.Players.Count; i++)
        {
            if (!_state.Players[i].IsConnected)
            {
                ChangePersonType(Constants.Player, i.ToString(), null);
            }
        }

        StartGame();
    }
}
