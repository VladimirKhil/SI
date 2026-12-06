using SIPackages;
using SIPackages.Core;
using SIQuester.Model;
using SIQuester.ViewModel.Helpers;
using SIQuester.ViewModel.Properties;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using Utils.Commands;

namespace SIQuester.ViewModel;

/// <summary>
/// Defines a round view model.
/// </summary>
public sealed class RoundViewModel : ItemViewModel<Round>
{
    public PackageViewModel? OwnerPackage { get; set; }

    public override IItemViewModel? Owner => OwnerPackage;

    public ObservableCollection<ThemeViewModel> Themes { get; } = new();

    public override ICommand Add { get; protected set; }

    public override string AddHeader => Resources.AddTheme;

    public override ICommand? Remove { get; protected set; }

    public ICommand Clone { get; private set; }

    public ICommand AddTheme { get; private set; }

    /// <summary>
    /// Round type choice key meaning "special round type with a custom name".
    /// </summary>
    /// <remarks>Not a valid round type name, so it never collides with a real one.</remarks>
    public const string SpecialTypeChoice = "*";

    private bool _isSpecialTypeChosen;

    /// <summary>
    /// Round type selected in the editor: <see cref="RoundTypes.Standart" />, <see cref="RoundTypes.Final" />
    /// or <see cref="SpecialTypeChoice" /> for any other (custom) round type.
    /// </summary>
    public string TypeChoice
    {
        get => IsSpecialType ? SpecialTypeChoice : NormalizeKnownType(Model.Type)!;
        set
        {
            if (value == SpecialTypeChoice)
            {
                // The package type stays unchanged until a name for the special type is entered
                if (!_isSpecialTypeChosen)
                {
                    _isSpecialTypeChosen = true;
                    OnTypeChanged();
                }

                return;
            }

            _isSpecialTypeChosen = false;

            if (NormalizeKnownType(Model.Type) != value)
            {
                Model.Type = value; // Model change notification calls OnTypeChanged()
            }
            else
            {
                OnTypeChanged();
            }
        }
    }

    /// <summary>
    /// Is the round type a special (custom) one.
    /// </summary>
    public bool IsSpecialType => _isSpecialTypeChosen || NormalizeKnownType(Model.Type) == null;

    /// <summary>
    /// Name of the special round type that is written to the package.
    /// </summary>
    public string SpecialTypeName
    {
        get => NormalizeKnownType(Model.Type) == null ? Model.Type : "";
        set
        {
            var name = (value ?? "").Trim();

            if (name.Length == 0)
            {
                // Empty round type is not allowed; keep the previous one
                OnPropertyChanged();
                return;
            }

            Model.Type = name;
        }
    }

    /// <summary>
    /// Maps a well-known round type to its editor choice key.
    /// </summary>
    /// <returns>Choice key or null for a custom round type.</returns>
    private static string? NormalizeKnownType(string type) => type switch
    {
        RoundTypes.Standart or RoundTypes.Table => RoundTypes.Standart,
        RoundTypes.Final or RoundTypes.ThemeList => RoundTypes.Final,
        _ => null
    };

    private void Model_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Round.Type))
        {
            if (NormalizeKnownType(Model.Type) != null)
            {
                // Typing a well-known type name (or undoing to it) switches the choice back
                _isSpecialTypeChosen = false;
            }

            OnTypeChanged();
        }
    }

    private void OnTypeChanged()
    {
        OnPropertyChanged(nameof(TypeChoice));
        OnPropertyChanged(nameof(IsSpecialType));
        OnPropertyChanged(nameof(SpecialTypeName));
    }

    public RoundViewModel(Round round)
        : base(round)
    {
        foreach (var theme in round.Themes)
        {
            Themes.Add(new ThemeViewModel(theme) { OwnerRound = this });
        }

        Themes.CollectionChanged += Themes_CollectionChanged;
        Model.PropertyChanged += Model_PropertyChanged;

        Clone = new SimpleCommand(CloneRound_Executed);
        Remove = new SimpleCommand(RemoveRound_Executed);
        Add = AddTheme = new SimpleCommand(AddTheme_Executed);
    }

    private void Themes_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
            case NotifyCollectionChangedAction.Replace:
                for (int i = e.NewStartingIndex; i < e.NewStartingIndex + e.NewItems.Count; i++)
                {
                    if (Themes[i].OwnerRound != null)
                        throw new Exception("An attempt was made to add an already bound theme");

                    Themes[i].OwnerRound = this;
                    Model.Themes.Insert(i, Themes[i].Model);
                }
                break;

            case NotifyCollectionChangedAction.Remove:
                foreach (ThemeViewModel theme in e.OldItems)
                {
                    theme.OwnerRound = null;
                    Model.Themes.RemoveAt(e.OldStartingIndex);

                    OwnerPackage.Document.ClearLinks(theme);
                }
                break;

            case NotifyCollectionChangedAction.Reset:
                Model.Themes.Clear();
                foreach (ThemeViewModel question in Themes)
                {
                    question.OwnerRound = this;
                    Model.Themes.Add(question.Model);
                }
                break;
        }
    }

    private void CloneRound_Executed(object? arg)
    {
        var newRound = Model.Clone();
        var newRoundViewModel = new RoundViewModel(newRound);
        OwnerPackage.Rounds.Add(newRoundViewModel);
        OwnerPackage.Document.Navigate.Execute(newRoundViewModel);
    }

    private void RemoveRound_Executed(object? arg)
    {
        var ownerPackage = OwnerPackage;

        if (ownerPackage == null)
        {
            return;
        }

        var ownerDocument = ownerPackage.Document;

        try
        {
            var index = ownerPackage.Rounds.IndexOf(this);
            var isActive = ownerDocument.ActiveNode == this;

            using var change = ownerDocument.OperationsManager.BeginComplexChange();
            ownerPackage.Rounds.Remove(this);
            change.Commit();

            if (isActive)
            {
                ownerDocument.Navigate.Execute(index < ownerPackage.Rounds.Count ? ownerPackage.Rounds[index] : ownerPackage);
            }
        }
        catch (Exception ex)
        {
            PlatformSpecific.PlatformManager.Instance.ShowErrorMessage(ex.Message);
        }
    }

    private void AddTheme_Executed(object? arg)
    {
        var document = OwnerPackage.Document;

        try
        {
            var theme = new Theme { Name = "" };
            var themeViewModel = new ThemeViewModel(theme);

            using (var change = document.OperationsManager.BeginComplexChange())
            {
                Themes.Add(themeViewModel);

                if (AppSettings.Default.CreateQuestionsWithTheme)
                {
                    for (int i = 0; i < 5; i++)
                    {
                        var question = PackageItemsHelper.CreateQuestion((i + 1) * AppSettings.Default.QuestionBase);
                        themeViewModel.Questions.Add(new QuestionViewModel(question));
                    }
                }

                change.Commit();
            }

            QDocument.ActivatedObject = themeViewModel;
            document.Navigate.Execute(themeViewModel);
        }
        catch (Exception exc)
        {
            PlatformSpecific.PlatformManager.Instance.Inform(exc.Message, true);
        }
    }

    protected override void UpdateCosts(CostSetter costSetter)
    {
        var document = OwnerPackage.Document;

        using var change = document.OperationsManager.BeginComplexChange();

        base.UpdateCosts(costSetter);

        foreach (var th in Themes)
        {
            th.UpdateCostsCore(costSetter);
        }

        change.Commit();
    }
}
