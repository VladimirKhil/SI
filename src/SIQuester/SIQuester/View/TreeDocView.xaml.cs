using SIPackages;
using SIQuester.Contracts;
using SIQuester.Helpers;
using SIQuester.Implementation;
using SIQuester.Model;
using SIQuester.ViewModel;
using SIQuester.ViewModel.PlatformSpecific;
using System.IO;
using System.Runtime.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml;

namespace SIQuester;

/// <summary>
/// Provides interaction logic for TreeDocView.xaml.
/// </summary>
public partial class TreeDocView : UserControl
{
    private bool _isDragging = false;

    private Point _startPoint;
    
    private readonly object _dragLock = new();

    public TreeDocView()
    {
        InitializeComponent();
        IsVisibleChanged += TreeDocView_IsVisibleChanged;
        Unloaded += (s, e) => { _insertionMark.Visibility = Visibility.Hidden; };
    }

    private void Main_DragLeave(object sender, DragEventArgs e)
    {
        // Hide insertion mark if drag leaves the control (for example when switching tabs)
        _insertionMark.Visibility = Visibility.Hidden;
        e.Handled = true;
    }

    // Ensure insertion mark is hidden when view becomes invisible/unloaded
    private void TreeDocView_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is bool visible && !visible)
        {
            _insertionMark.Visibility = Visibility.Hidden;
        }
    }

    private void Main_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is UIElement element && element.GetType().ToString() == "System.Windows.Controls.TextBoxView")
        {
            return;
        }

        _startPoint = e.GetPosition(null);

        PreviewMouseMove += MainWindow_PreviewMouseMove;
        PreviewMouseLeftButtonUp += DocumentView_PreviewMouseLeftButtonUp;
    }

    private void DocumentView_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        PreviewMouseMove -= MainWindow_PreviewMouseMove;
        PreviewMouseLeftButtonUp -= DocumentView_PreviewMouseLeftButtonUp;
    }

    private void MainWindow_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        FrameworkElement? host;

        lock (_dragLock)
        {
            if (_isDragging)
            {
                return;
            }

            var position = e.GetPosition(null);

            if (Math.Abs(position.X - _startPoint.X) <= SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(position.Y - _startPoint.Y) <= SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            host = AppSettings.Default.View == ViewMode.TreeFull
                ? VisualHelper.TryFindAncestor<TreeViewItem>((DependencyObject)e.OriginalSource)
                : VisualHelper.TryFindAncestor<Border>((DependencyObject)e.OriginalSource);

            if (host == null || host.DataContext == null || host.DataContext is PackageViewModel || host.DataContext is not IItemViewModel)
            {
                return;
            }

            if (AppSettings.Default.View == ViewMode.Flat && (host.DataContext is RoundViewModel || host.DataContext is ThemeViewModel))
            {
                return;
            }

            if (DataContext == null)
            {
                return;
            }

            _isDragging = true;
        }

        var active = (QDocument)DataContext;

        var item = ((IItemViewModel)host.DataContext).GetModel();

        InfoOwnerData itemData;

        try
        {
            itemData = new InfoOwnerData(active, (IItemViewModel)host.DataContext);
            DragManager.DoDrag(host, active, itemData);
        }
        catch (OutOfMemoryException)
        {
            MessageBox.Show(
                $"{Properties.Resources.DataCopyError}: {Properties.Resources.FileTooLarge}",
                App.ProductName,
                MessageBoxButton.OK,
                MessageBoxImage.Exclamation);
        }
        catch (InvalidOperationException)
        {

        }
        catch (Exception exc)
        {
            MessageBox.Show(
                $"{Properties.Resources.DataCopyError}: {exc.Message}",
                App.ProductName,
                MessageBoxButton.OK,
                MessageBoxImage.Exclamation);
        }
        finally
        {
            lock (_dragLock)
            {
                _isDragging = false;
            }

            e.Handled = true;

            PreviewMouseMove -= MainWindow_PreviewMouseMove;
            PreviewMouseLeftButtonUp -= DocumentView_PreviewMouseLeftButtonUp;
        }
    }

    private void Main_DragEnter(object sender, DragEventArgs e)
    {
        e.Effects = (e.Data.GetDataPresent(WellKnownDragFormats.FileName)
            || e.Data.GetDataPresent(WellKnownDragFormats.FileContents)
            || e.Data.GetDataPresent(typeof(InfoOwnerData))) ? e.AllowedEffects : DragDropEffects.None;

        e.Handled = true;
    }

    private void Main_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(InfoOwnerData)))
        {
            ScrollHelper.ScrollView(e);
            SetEffect(e);
        }
        else
        {
            e.Effects = e.AllowedEffects;
            e.Handled = true;
        }
    }

    internal void SetEffect(DragEventArgs e)
    {
        var treeViewItem = VisualHelper.TryFindAncestor<TreeViewItem>((DependencyObject)e.OriginalSource);

        if (treeViewItem == null)
        {
            e.Effects = DragDropEffects.None;
            _insertionMark.Visibility = Visibility.Hidden;
        }
        else
        {
            var format = WellKnownDragFormats.GetDragFormat(e);

            e.Effects =
                (treeViewItem.DataContext is PackageViewModel || treeViewItem.DataContext is RoundViewModel) &&
                    format == WellKnownDragFormats.Round ||
                (treeViewItem.DataContext is RoundViewModel || treeViewItem.DataContext is ThemeViewModel) &&
                    format == WellKnownDragFormats.Theme ||
                (treeViewItem.DataContext is ThemeViewModel || treeViewItem.DataContext is QuestionViewModel) &&
                    format == WellKnownDragFormats.Question
                ? DragDropEffects.Move
                : DragDropEffects.None;

            if (e.Effects == DragDropEffects.Move)
            {
                var isDroppingToParent = 
                    treeViewItem.DataContext is PackageViewModel && format == WellKnownDragFormats.Round ||
                    treeViewItem.DataContext is RoundViewModel && format == WellKnownDragFormats.Theme ||
                    treeViewItem.DataContext is ThemeViewModel && format == WellKnownDragFormats.Question;

                var treeViewItemPosition = treeViewItem.TranslatePoint(new Point(), _grid);

                var additionaHeight = treeViewItem.ActualHeight;

                if (isDroppingToParent)
                {
                    if (VisualTreeHelper.GetChild(VisualTreeHelper.GetChild(treeViewItem, 0), 0) is Border header)
                    {
                        additionaHeight = header.ActualHeight;
                    }
                }

                _insertionMark.Visibility = Visibility.Visible;
                _insertionMark.Margin = new Thickness(0, treeViewItemPosition.Y + additionaHeight, 0, 0);
            }
            else
            {
                _insertionMark.Visibility = Visibility.Hidden;
            }
        }

        e.Handled = true;
    }

    /// <summary>
    /// Adds dropped media files one by one. Large pictures are compressed in the background,
    /// so the drop finishes at once and the editor stays responsive.
    /// </summary>
    private static async void ImportDroppedMedia(object dataContext, List<string> files)
    {
        try
        {
            foreach (var file in files)
            {
                if (dataContext is ContentItemsViewModel contentItemsViewModel)
                {
                    await contentItemsViewModel.TryImportMediaAsync(file);
                }
                else if (dataContext is ThemeViewModel themeViewModel)
                {
                    await themeViewModel.TryImportMediaAsync(file);
                }
            }
        }
        catch (Exception exc)
        {
            MainViewModel.ShowError(exc);
        }
    }

    private void Main_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;

        try
        {
            _insertionMark.Visibility = Visibility.Hidden;

            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                if (e.Data.GetData(DataFormats.FileDrop) is not string[] files)
                {
                    return;
                }

                var itemsControl = VisualHelper.TryFindAncestor<ItemsControl>((DependencyObject)e.OriginalSource);

                if (itemsControl == null)
                {
                    e.Effects = DragDropEffects.None;
                    return;
                }

                var mediaFiles = new List<string>();

                foreach (var file in files)
                {
                    var longPathString = FileHelper.GetLongPathName(file);
                    var fileExtension = Path.GetExtension(longPathString);

                    switch (fileExtension)
                    {
                        case ".txt":
                            ((MainViewModel)Application.Current.MainWindow.DataContext).ImportTxt.Execute(longPathString);
                            break;

                        case ".siq":
                            ApplicationCommands.Open.Execute(longPathString, this);
                            break;

                        default:
                            mediaFiles.Add(longPathString);
                            break;
                    }
                }

                e.Effects = e.AllowedEffects;
                ImportDroppedMedia(itemsControl.DataContext, mediaFiles);
                return;
            }

            if (e.Data.GetDataPresent(WellKnownDragFormats.FileContents))
            {
                using (var contentStream = e.Data.GetData(WellKnownDragFormats.FileContents) as MemoryStream)
                {
                    ((MainViewModel)Application.Current.MainWindow.DataContext).ImportTxt.Execute(contentStream);
                }

                e.Effects = e.AllowedEffects;
                return;
            }

            var treeViewItem = VisualHelper.TryFindAncestor<TreeViewItem>((DependencyObject)e.OriginalSource);

            if (treeViewItem == null)
            {
                e.Effects = DragDropEffects.None;
                return;
            }

            var format = WellKnownDragFormats.GetDragFormat(e);

            InfoOwnerData dragData;

            try
            {
                dragData = (InfoOwnerData)e.Data.GetData(typeof(InfoOwnerData));
            }
            catch (SerializationException)
            {
                // TODO: log
                return;
            }

            var dataContext = ((IItemViewModel)treeViewItem.DataContext).GetModel();

            if (dataContext == null || dataContext.GetType().ToString() == format && Equals(dataContext, dragData.ItemData))
            {
                e.Effects = DragDropEffects.None;
                return;
            }

            var document = (QDocument)DataContext;

            e.Effects = DragDropEffects.Move;

            if (format == WellKnownDragFormats.Round)
            {
                Round round;

                if (dragData != null)
                {
                    round = (Round)dragData.GetItem();
                }
                else
                {
                    var value = e.Data.GetData(DataFormats.Serializable).ToString();

                    if (string.IsNullOrEmpty(value))
                    {
                        e.Effects = DragDropEffects.None;
                        return;
                    }

                    using var stringReader = new StringReader(value);
                    using var reader = XmlReader.Create(stringReader);
                    round = new Round();
                    round.ReadXml(reader);
                }

                RoundViewModel? roundViewModel = null;

                if (treeViewItem.DataContext is PackageViewModel package)
                {
                    roundViewModel = new RoundViewModel(round) { IsSelected = true };
                    package.Rounds.Insert(0, roundViewModel);

                    if (dragData != null)
                    {
                        document.ApplyData(dragData);
                    }

                    package.IsExpanded = true;
                }
                else if (treeViewItem.DataContext is RoundViewModel docRound && docRound.OwnerPackage != null)
                {
                    roundViewModel = new RoundViewModel(round) { IsSelected = true };

                    docRound.OwnerPackage.Rounds.Insert(
                        docRound.OwnerPackage.Rounds.IndexOf(docRound) + 1,
                        roundViewModel);
                    
                    if (dragData != null)
                    {
                        document.ApplyData(dragData);
                    }
                }

                if (roundViewModel != null && AppSettings.Default.ChangePriceOnMove && roundViewModel.OwnerPackage != null)
                {
                    var roundIndex = roundViewModel.OwnerPackage.Rounds.IndexOf(roundViewModel);
                    var basePrice = (roundIndex + 1) * AppSettings.Default.QuestionBase;

                    for (int i = 0; i < roundViewModel.Themes.Count; i++)
                    {
                        var themeViewModel = roundViewModel.Themes[i];

                        for (var j = 0; j < themeViewModel.Questions.Count; j++)
                        {
                            themeViewModel.Questions[j].Model.Price = basePrice * (j + 1);
                        }
                    }
                }
            }
            else if (format == WellKnownDragFormats.Theme)
            {
                Theme theme;

                if (dragData != null)
                {
                    theme = (Theme)dragData.GetItem();
                }
                else
                {
                    var value = e.Data.GetData(DataFormats.Serializable).ToString();

                    if (string.IsNullOrEmpty(value))
                    {
                        e.Effects = DragDropEffects.None;
                        return;
                    }

                    using var stringReader = new StringReader(value);
                    using var reader = XmlReader.Create(stringReader);
                    theme = new Theme();
                    theme.ReadXml(reader);
                }

                ThemeViewModel? themeViewModel = null;

                if (treeViewItem.DataContext is RoundViewModel docRound)
                {
                    themeViewModel = new ThemeViewModel(theme) { IsSelected = true };
                    docRound.Themes.Insert(0, themeViewModel);
                    
                    if (dragData != null)
                    {
                        document.ApplyData(dragData);
                    }

                    docRound.IsExpanded = true;
                }
                else if (treeViewItem.DataContext is ThemeViewModel docTheme && docTheme.OwnerRound != null)
                {
                    themeViewModel = new ThemeViewModel(theme) { IsSelected = true };
                    
                    docTheme.OwnerRound.Themes.Insert(
                        docTheme.OwnerRound.Themes.IndexOf(docTheme) + 1,
                        themeViewModel);
                    
                    if (dragData != null)
                    {
                        document.ApplyData(dragData);
                    }
                }

                if (themeViewModel != null && AppSettings.Default.ChangePriceOnMove && themeViewModel.OwnerRound?.OwnerPackage != null)
                {
                    var round = themeViewModel.OwnerRound;
                    var roundIndex = round.OwnerPackage.Rounds.IndexOf(round);
                    var basePrice = (roundIndex + 1) * AppSettings.Default.QuestionBase;

                    for (var i = 0; i < themeViewModel.Questions.Count; i++)
                    {
                        themeViewModel.Questions[i].Model.Price = basePrice * (i + 1);
                    }
                }
            }
            else if (format == WellKnownDragFormats.Question)
            {
                Question question;

                if (dragData != null)
                {
                    question = (Question)dragData.GetItem();
                }
                else
                {
                    var value = e.Data.GetData(DataFormats.Serializable).ToString();

                    if (string.IsNullOrEmpty(value))
                    {
                        e.Effects = DragDropEffects.None;
                        return;
                    }

                    using var stringReader = new StringReader(value);
                    using var reader = XmlReader.Create(stringReader);
                    question = new Question();
                    question.ReadXml(reader);
                }

                if (treeViewItem.DataContext is ThemeViewModel targetTheme)
                {
                    if (targetTheme.Questions.Any(questionViewModel => questionViewModel.Model == question))
                    {
                        question = question.Clone(); // That enables original question safe remove after drag finish
                    }

                    var currentPrices = targetTheme.CapturePrices();

                    targetTheme.Questions.Insert(0, new QuestionViewModel(question) { IsSelected = true });

                    if (AppSettings.Default.ChangePriceOnMove)
                    {
                        targetTheme.ResetPrices(currentPrices);
                    }

                    targetTheme.IsExpanded = true;

                    if (dragData != null)
                    {
                        document.ApplyData(dragData);
                    }
                }
                else if (treeViewItem.DataContext is QuestionViewModel targetQuestion)
                {
                    var targetOwnerTheme = targetQuestion.OwnerTheme;

                    if (targetQuestion.Model == question || targetOwnerTheme == null)
                    {
                        e.Effects = DragDropEffects.None;
                        return;
                    }

                    if (targetOwnerTheme.Questions.Any(questionViewModel => questionViewModel.Model == question))
                    {
                        question = question.Clone(); // That enables original question safe remove after drag finish
                    }

                    var currentPrices = targetOwnerTheme.CapturePrices();

                    var questionIndex = targetOwnerTheme.Questions.IndexOf(targetQuestion);
                    targetOwnerTheme.Questions.Insert(questionIndex + 1, new QuestionViewModel(question) { IsSelected = true });

                    if (AppSettings.Default.ChangePriceOnMove)
                    {
                        targetOwnerTheme.ResetPrices(currentPrices);
                    }

                    if (dragData != null)
                    {
                        document.ApplyData(dragData);
                    }
                }
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
        }
        catch (Exception ex)
        {
            PlatformManager.Instance.ShowErrorMessage(ex.Message);
        }
    }
}
