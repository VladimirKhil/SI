using Microsoft.Extensions.Logging;
using SIPackages;
using SIPackages.Core;
using SIPackages.Models;
using SIQuester.Model;
using SIQuester.ViewModel.Contracts;
using SIQuester.ViewModel.Helpers;
using SIQuester.ViewModel.Model;
using SIQuester.ViewModel.PlatformSpecific;
using SIQuester.ViewModel.Properties;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using Utils.Commands;

namespace SIQuester.ViewModel;

/// <summary>
/// Defines sorting field options for media storage.
/// </summary>
public enum MediaSortField
{
    Name,
    Size
}

/// <summary>
/// Defines sorting direction options.
/// </summary>
public enum SortDirection
{
    Ascending,
    Descending
}

/// <summary>
/// Defines a media storage view model.
/// </summary>
public sealed class MediaStorageViewModel : WorkspaceViewModel
{
    private readonly QDocument _document;

    private readonly int _internalId = Random.Shared.Next();

    /// <summary>
    /// Добавленные файлы
    /// </summary>
    private readonly List<MediaItemViewModel> _added = new();

    /// <summary>
    /// Удалённые файлы
    /// </summary>
    private readonly List<MediaItemViewModel> _removed = new();

    /// <summary>
    /// Переименованные файлы
    /// </summary>
    private readonly List<Tuple<string, string>> _renamed = new();

    /// <summary>
    /// Пути для файлов, ещё не загруженных в коллекцию (не закоммиченных)
    /// </summary>
    private readonly Dictionary<MediaItemViewModel, Tuple<string, FileStream>> _streams = new();

    // _streams is accessed from both UI and thread-pool threads (media loading), so all access must be guarded
    private readonly Lock _streamsLock = new();

    private KeyValuePair<MediaItemViewModel, Tuple<string, FileStream>> FindPendingStream(string name)
    {
        lock (_streamsLock)
        {
            return _streams.FirstOrDefault(n => n.Key.Model.Name == name);
        }
    }
    private readonly Dictionary<MediaItemViewModel, Tuple<string, FileStream>> _removedStreams = new();

    private bool _blockFlag = false;

    private bool _hasPendingChanges = false;

    private bool _sortingScheduled = false;

    public bool HasPendingChanges
    {
        get => _hasPendingChanges;
        set
        {
            if (_hasPendingChanges != value)
            {
                _hasPendingChanges = value;
                OnPropertyChanged();

                if (_hasPendingChanges)
                {
                    HasChanged?.Invoke();
                }
            }
        }
    }

    internal event Action<IChange>? Changed;

    internal void OnChanged(IChange change) => Changed?.Invoke(change);

    /// <summary>
    /// Collection files.
    /// </summary>
    public ObservableCollection<MediaItemViewModel> Files { get; } = new();

    private MediaItemViewModel? _currentFile = null;

    /// <summary>
    /// Current selected file.
    /// </summary>
    public MediaItemViewModel? CurrentFile
    {
        get => _currentFile;
        set
        {
            if (_currentFile != value)
            {
                _currentFile = value;
                OnPropertyChanged();
            }
        }
    }

    public ICommand AddItem { get; private set; }

    public ICommand DeleteItem { get; private set; }

    /// <summary>
    /// Compresses media item.
    /// </summary>
    public ICommand CompressItem { get; private set; }

    /// <summary>
    /// Opens the window to cut a fragment of a sound and even out its loudness.
    /// </summary>
    public SimpleCommand EditAudioItem { get; }

    /// <summary>
    /// Navigates to media item usage.
    /// </summary>
    public ICommand NavigateToUsage { get; }

    private readonly string _header;

    private readonly string _name;

    internal string Name => _name;

    public override string Header => _header;

    public event Action? HasChanged;

    private readonly ILogger<MediaStorageViewModel> _logger;

    private string _filter = "";

    /// <summary>
    /// Storage files names filter.
    /// </summary>
    public string Filter
    {
        get => _filter;
        set
        {
            if (_filter != value)
            {
                _filter = value;
                OnPropertyChanged();
            }
        }
    }

    private MediaSortField _sortField = MediaSortField.Name;
    private SortDirection _sortDirection = SortDirection.Ascending;

    /// <summary>
    /// Current sort field (Name or Size).
    /// </summary>
    public MediaSortField SortField
    {
        get => _sortField;
        set
        {
            if (_sortField != value)
            {
                _sortField = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Current sort direction (Ascending or Descending).
    /// </summary>
    public SortDirection SortDirection
    {
        get => _sortDirection;
        set
        {
            if (_sortDirection != value)
            {
                _sortDirection = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Available sort fields.
    /// </summary>
    public MediaSortField[] SortFields { get; } = new[] { MediaSortField.Name, MediaSortField.Size };

    /// <summary>
    /// Available sort directions.
    /// </summary>
    public SortDirection[] SortDirections { get; } = new[] { SortDirection.Ascending, SortDirection.Descending };

    public MediaStorageViewModel(QDocument document, DataCollection collection, string header, ILogger<MediaStorageViewModel> logger, bool canCompress = false)
    {
        _document = document;
        _header = header;
        _name = collection.Name;
        _logger = logger;

        FillFiles(collection);

        AddItem = new SimpleCommand(AddItem_Executed);
        DeleteItem = new SimpleCommand(Delete_Executed);
        CompressItem = new SimpleCommand(CompressItem_Executed) { CanBeExecuted = canCompress };
        EditAudioItem = new SimpleCommand(EditAudioItem_Executed) { CanBeExecuted = _name == CollectionNames.AudioStorageName };
        NavigateToUsage = new SimpleCommand(NavigateToUsage_Executed);
    }

    private void FillFiles(DataCollection collection)
    {
        foreach (var item in collection)
        {
            var named = CreateItem(item);
            Files.Add(named);
        }

        // Apply initial sorting after all items are loaded
        ApplySorting();
    }

    private MediaItemViewModel CreateItem(string item)
    {
        var named = new MediaItemViewModel(new Named(item), _name, () => Wrap(item));
        named.Model.PropertyChanged += Named_PropertyChanged;
        
        // Subscribe to media loading completion for re-sorting if needed
        named.PropertyChanged += MediaItem_PropertyChanged;
        
        // Trigger MediaSource loading for proper sorting
        _ = named.LoadMediaAsync();
        
        return named;
    }

    private async void MediaItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // If MediaSource is loaded and we're sorting by size, re-apply sorting
        if (e.PropertyName == nameof(MediaItemViewModel.MediaSource) && 
            _sortField == MediaSortField.Size &&
            !_sortingScheduled)
        {
            _sortingScheduled = true;
            
            // Schedule re-sorting to avoid multiple rapid updates
            await Task.Delay(100);
            
            if (_sortField == MediaSortField.Size) // Check again in case sort field changed
            {
                ApplySorting();
            }
            
            _sortingScheduled = false;
        }
    }

    private void Named_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_blockFlag || sender == null)
        {
            return;
        }

        var ext = (ExtendedPropertyChangedEventArgs<string>)e;
        var item = (Named)sender;

        if (Files.Count(obj => obj.Model.Name == item.Name) > 1)
        {
            SafeRename(item, ext.OldValue);
            return;
        }

        var newValue = item.Name;
        var renamedExisting = !_added.Any(mi => mi.Model == item);
        Tuple<string, string>? tuple = null;

        if (renamedExisting)
        {
            tuple = Tuple.Create(ext.OldValue, item.Name.Replace("%", ""));
            _renamed.Add(tuple);
        }

        var contentType = CollectionNames.TryGetContentType(_name) ?? _name;
        _document.RenameContentReference(contentType, ext.OldValue, item.Name);

        OnChanged(new CustomChange(
            () =>
            {
                if (renamedExisting)
                {
                    var found = false;

                    for (int i = _renamed.Count - 1; i >= 0; i--)
                    {
                        if (_renamed[i] == tuple)
                        {
                            _renamed.RemoveAt(i);
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        _renamed.Add(Tuple.Create(item.Name, ext.OldValue));
                        HasPendingChanges = IsChanged();
                    }
                }

                SafeRename(item, ext.OldValue);
                _document.RenameContentReference(contentType, item.Name, ext.OldValue);
            },
            () =>
            {
                SafeRename(item, newValue);
                _document.RenameContentReference(contentType, ext.OldValue, item.Name);

                if (renamedExisting && tuple != null)
                {
                    var last = _renamed.LastOrDefault();

                    if (last != null && last.Item1 == tuple.Item2 && last.Item2 == tuple.Item1)
                    {
                        _renamed.RemoveAt(_renamed.Count - 1);
                    }
                    else
                    {
                        _renamed.Add(tuple);
                    }

                    HasPendingChanges = IsChanged();
                }
            }));

        HasPendingChanges = IsChanged();
    }

    private void SafeRename(Named item, string name)
    {
        _blockFlag = true;

        try
        {
            item.Name = name;
        }
        finally
        {
            _blockFlag = false;
        }
    }

    private bool IsChanged() => _added.Count > 0 || _removed.Count > 0 || _renamed.Count > 0;

    private void Delete_Executed(object? arg)
    {
        if (arg == null)
        {
            return;
        }

        try
        {
            var item = (MediaItemViewModel)arg;
            PreviewRemove(item);

            OnChanged(new CustomChange(
                () =>
                {
                    if (_removed.Contains(item))
                    {
                        _removed.Remove(item);
                    }
                    else if (_removedStreams.ContainsKey(item))
                    {
                        _added.Add(item);
                        lock (_streamsLock)
                        {
                            _streams.Add(item, _removedStreams[item]);
                        }

                        _removedStreams.Remove(item);
                    }
                    else
                    {
                        return; // file was removed and removal has been committed
                    }

                    Files.Add(item);
                    OnPropertyChanged(nameof(Files));

                    HasPendingChanges = IsChanged();
                },
                () =>
                {
                    PreviewRemove(item);
                    HasPendingChanges = IsChanged();
                }));

            HasPendingChanges = IsChanged();
        }
        catch (Exception exc)
        {
            OnError(exc);
        }
    }

    private void CompressItem_Executed(object? arg)
    {
        if (arg is not MediaItemViewModel item || item.MediaSource == null)
        {
            return;
        }

        try
        {
            var sourceUri = item.MediaSource.Uri;
            var newUri = PlatformManager.Instance.CompressImage(sourceUri);

            if (newUri != sourceUri)
            {
                ReplaceItem(item, newUri);
            }
        }
        catch (Exception ex)
        {
            OnError(ex);
        }
    }

    private void EditAudioItem_Executed(object? arg)
    {
        if (arg is MediaItemViewModel item)
        {
            EditAudio(item);
        }
    }

    /// <summary>
    /// Shows the trim / loudness window for a sound of this collection and puts the result in place of the original file.
    /// </summary>
    /// <returns>The new item, or null if nothing changed.</returns>
    public MediaItemViewModel? EditAudio(MediaItemViewModel item)
    {
        try
        {
            var sourceUri = item.MediaSource?.Uri ?? Wrap(item.Name).Uri;

            if (!File.Exists(sourceUri))
            {
                return null;
            }

            var newUri = PlatformManager.Instance.EditAudio(sourceUri, item.Name);
            return newUri == null ? null : ReplaceItem(item, newUri);
        }
        catch (Exception ex)
        {
            OnError(ex);
            return null;
        }
    }

    /// <summary>
    /// Replaces the file of an item (with undo). If the new file has another extension (e.g. .opus → .mp3),
    /// the item is renamed and the questions that use it are updated.
    /// </summary>
    private MediaItemViewModel ReplaceItem(MediaItemViewModel item, string newUri)
    {
        var sourceUri = item.MediaSource?.Uri ?? Wrap(item.Name).Uri;
        var oldName = item.Name;
        var newName = oldName;
        var newExtension = Path.GetExtension(newUri);

        if (!string.Equals(Path.GetExtension(oldName), newExtension, StringComparison.OrdinalIgnoreCase))
        {
            newName = FileHelper.GenerateUniqueFileName(
                Path.ChangeExtension(oldName, newExtension),
                name => Files.Any(f => f.Model.Name == name));
        }

        var contentType = CollectionNames.TryGetContentType(_name) ?? _name;
        var newItem = CreateItem(newName);
        var currentIndex = Files.IndexOf(item);
        var returnToCurrent = CurrentFile == item;

        PreviewRemove(item);
        PreviewAdd(newItem, newUri, currentIndex);
        newItem.ReloadMedia();

        if (newName != oldName)
        {
            _document.RenameContentReference(contentType, oldName, newName);
        }

        HasPendingChanges = IsChanged();

        if (returnToCurrent)
        {
            CurrentFile = newItem;
        }

        OnChanged(new CustomChange(
            () =>
            {
                var returnToCurrent = CurrentFile == newItem;

                PreviewRemove(newItem);
                PreviewAdd(item, sourceUri);

                if (newName != oldName)
                {
                    _document.RenameContentReference(contentType, newName, oldName);
                }

                HasPendingChanges = IsChanged();

                if (returnToCurrent)
                {
                    CurrentFile = item;
                }
            },
            () =>
            {
                var returnToCurrent = CurrentFile == item;

                PreviewRemove(item);
                PreviewAdd(newItem, newUri);

                if (newName != oldName)
                {
                    _document.RenameContentReference(contentType, oldName, newName);
                }

                HasPendingChanges = IsChanged();

                if (returnToCurrent)
                {
                    CurrentFile = newItem;
                }
            }));

        return newItem;
    }

    private void NavigateToUsage_Executed(object? arg)
    {
        if (arg == null)
        {
            return;
        }

        var item = (MediaItemViewModel)arg;
        var logo = _document.Package.Model.LogoItem;

        if (logo != null && item.Name == logo.Value)
        {
            _document.Navigate.Execute(_document.Package);
            return;
        }

        foreach (var round in _document.Package.Rounds)
        {
            foreach (var theme in round.Themes)
            {
                foreach (var question in theme.Questions)
                {
                    foreach (var content in question.Model.GetContent())
                    {
                        if (content.Value == item.Name)
                        {
                            _document.Navigate.Execute(question);
                            return;
                        }
                    }
                }
            }
        }
    }

    private void PreviewRemove(MediaItemViewModel item)
    {
        if (!Files.Contains(item))
        {
            return;
        }

        // Clean up event subscriptions
        item.Model.PropertyChanged -= Named_PropertyChanged;
        item.PropertyChanged -= MediaItem_PropertyChanged;

        if (_added.Contains(item))
        {
            _added.Remove(item);
            lock (_streamsLock)
            {
                _removedStreams.Add(item, _streams[item]);
                _streams.Remove(item);
            }
        }
        else
        {
            _removed.Add(item);
        }

        Files.Remove(item);
        OnPropertyChanged(nameof(Files));
    }

    public async Task CommitAsync(DataCollection collection, CancellationToken cancellationToken = default)
    {
        foreach (var item in _removed.ToArray())
        {
            collection.RemoveFile(item.Model.Name);
            item.Model.PropertyChanged -= Named_PropertyChanged;
            item.PropertyChanged -= MediaItem_PropertyChanged;
            _removed.Remove(item);
        }

        foreach (var item in _removedStreams)
        {
            item.Value.Item2.Dispose();
        }
        _removedStreams.Clear();

        foreach (var item in _added.ToArray())
        {
            try
            {
                FileStream stream;

                lock (_streamsLock)
                {
                    stream = _streams[item].Item2;
                }

                using var fs = stream;
                await collection.AddFileAsync(item.Model.Name, fs, cancellationToken);
            }
            catch (Exception exc)
            {
                OnError(exc);
            }
            
            _added.Remove(item);

            lock (_streamsLock)
            {
                _streams.Remove(item);
            }
        }

        foreach (var item in _renamed.ToArray())
        {
            await collection.RenameFileAsync(item.Item1, item.Item2, cancellationToken);
            _renamed.Remove(item);
        }

        HasPendingChanges = false;
    }

    public async Task ApplyToAsync(DataCollection collection, bool final = false)
    {
        foreach (var item in _removed.ToArray())
        {
            collection.RemoveFile(item.Model.Name);
        }

        foreach (var item in _added.ToArray())
        {
            FileStream fs;

            lock (_streamsLock)
            {
                fs = _streams[item].Item2;
            }

            if (final)
            {
                using (fs)
                {
                    await collection.AddFileAsync(item.Model.Name, fs);
                }
            }
            else
            {
                await collection.AddFileAsync(item.Model.Name, fs);
                fs.Position = 0;
            }
        }

        foreach (var item in _renamed.ToArray())
        {
            await collection.RenameFileAsync(item.Item1, item.Item2);
        }

        if (final)
        {
            _added.Clear();
            _removed.Clear();
            _renamed.Clear();
        }
    }

    private void AddItem_Executed(object? arg)
    {
        var multiselect = arg is not bool b || b;
        var files = PlatformManager.Instance.ShowMediaOpenUI(_name, !_document.Package.HasQualityControl, multiselect);

        if (files == null)
        {
            return;
        }

        foreach (var file in files)
        {
            try
            {
                AddFile(file, process: true);
            }
            catch (Exception exc)
            {
                OnError(exc);
            }
        }

        HasPendingChanges = IsChanged();
    }

    /// <summary>
    /// Adds a file to the collection.
    /// </summary>
    /// <param name="file">File path.</param>
    /// <param name="name">Name in the package (by default — the file name).</param>
    /// <param name="process">The user adds the file: convert sound and video SIGame doesn't play into MP3 / MP4 and bring
    /// a sound to the common loudness (the name may get another extension, so callers that keep their own reference
    /// to the name must leave it off).</param>
    public MediaItemViewModel AddFile(string file, string? name = null, bool process = false)
    {
        if (process && File.Exists(file))
        {
            var processed = ProcessAddedFile(file);

            if (processed != file)
            {
                // The format may change (e.g. WAV → MP3): keep the given name but with the new extension
                name = Path.ChangeExtension(name ?? Path.GetFileName(file), Path.GetExtension(processed));
                file = processed;
            }
        }

        if (_document.Package.HasQualityControl)
        {
            ValidateFileExtensionAndSize(file);
        }

        var localName = name ?? Path.GetFileName(file).Replace("%", "");
        var uniqueName = FileHelper.GenerateUniqueFileName(localName, name => Files.Any(f => f.Model.Name == name));

        var item = CreateItem(uniqueName);
        PreviewAdd(item, file);

        // CreateItem started loading before the file was registered: load again so size and preview are known
        item.ReloadMedia();

        OnChanged(new CustomChange(
            () =>
            {
                PreviewRemove(item);
                HasPendingChanges = IsChanged();
            },
            () =>
            {
                PreviewAdd(item, file);
                HasPendingChanges = IsChanged();
            }));

        return item;
    }

    /// <summary>
    /// Sound and video in formats SIGame doesn't play (WAV, M4A, OGG, WebM, MOV…) are converted to MP3 / MP4;
    /// sounds are brought to the common loudness when the setting is on.
    /// </summary>
    /// <returns>The file to add: the original one or a processed copy.</returns>
    private string ProcessAddedFile(string file)
    {
        if ((_name == CollectionNames.AudioStorageName || _name == CollectionNames.VideoStorageName)
            && !Quality.FileExtensions[_name].Contains(Path.GetExtension(file).ToLowerInvariant()))
        {
            return PlatformManager.Instance.ConvertMedia(file, _name) ?? file;
        }

        if (_name == CollectionNames.AudioStorageName && AppSettings.Default.NormalizeAudioOnAdd)
        {
            return PlatformManager.Instance.NormalizeAudio(file) ?? file;
        }

        return file;
    }

    private void ValidateFileExtensionAndSize(string fileName)
    {
        var fileExtensions = Quality.FileExtensions[_name];
        var extension = Path.GetExtension(fileName).ToLowerInvariant();

        if (!fileExtensions.Contains(extension))
        {
            throw new InvalidOperationException(
                string.Format(
                    Resources.InvalidFileExtension,
                    fileName,
                    extension,
                    string.Join(", ", fileExtensions)));
        }

        var maximumSize = Quality.FileSizeMb[_name];

        if (new FileInfo(fileName).Length > maximumSize * 1024 * 1024)
        {
            throw new InvalidOperationException(
                string.Format(
                    Resources.InvalidFileSize,
                    fileName,
                    maximumSize));
        }
    }

    private void PreviewAdd(MediaItemViewModel item, string path, int index = -1)
    {
        if (_removed.Contains(item))
        {
            _removed.Remove(item);
        }
        else
        {
            FileStream fileStream;

            try
            {
                fileStream = File.OpenRead(path);
            }
            catch (Exception exc)
            {
                _logger.LogWarning(exc, "PreviewAdd error: {error}", exc.Message);
                OnError(exc);
                return;
            }

            _added.Add(item);
            lock (_streamsLock)
            {
                _streams[item] = Tuple.Create(path, fileStream);
            }

            if (_removedStreams.ContainsKey(item))
            {
                _removedStreams.Remove(item);
            }
        }

        if (index == -1)
        {
            Files.Add(item);
        }
        else
        {
            Files.Insert(index, item);
        }

        OnPropertyChanged(nameof(Files));

        HasPendingChanges = IsChanged();
    }

    internal long GetLength(string link) =>
        _document.Lock.WithLock(
            () =>
            {
                var collection = _document.GetInternalCollection(_name);
                return collection.GetFileLength(link);
            });

    // TODO: switch from IMedia to MediaInfo struct
    internal IMedia Wrap(string link)
    {
        // TODO: not a very effective way of handling pending renamed files, but other ways are more complex
        foreach (var item in _renamed)
        {
            if (item.Item2 == link)
            {
                link = item.Item1;
                break;
            }    
        }

        var pendingStream = FindPendingStream(link);

        if (pendingStream.Key != null)
        {
            return new Media(pendingStream.Value.Item1, pendingStream.Value.Item2.Length);
        }

        return _document.Lock.WithLock(
            () =>
            {
                var collection = _document.GetInternalCollection(_name); // This value cannot be cached as internal collection link can eventually change 

                return PlatformManager.Instance.PrepareMedia(
                    new Media(
                        () => collection.GetFile(link) ?? throw new FileNotFoundException(string.Format(Resources.ObjectNotFound, link), link),
                        () => collection.GetFileLength(link),
                        _internalId + link),
                    collection.Name);
            });
    }

    internal StreamInfo? TryGetStreamInfo(string link)
    {
        foreach (var item in _renamed)
        {
            if (item.Item2 == link)
            {
                link = item.Item1;
                break;
            }
        }

        var pendingStream = FindPendingStream(link);

        if (pendingStream.Key != null)
        {
            var fileInfo = new FileInfo(pendingStream.Value.Item1);
            return new StreamInfo(File.OpenRead(fileInfo.FullName), fileInfo.Length);
        }

        return _document.Lock.WithLock(
            () =>
            {
                var collection = _document.GetInternalCollection(_name);
                return collection.GetFile(link);
            });
    }

    /// <summary>
    /// Tries to get global file path for a media file.
    /// </summary>
    /// <param name="mediaItem">Media file.</param>
    /// <returns>Global file path for media file or null.</returns>
    internal string? TryGetFilePath(MediaItemViewModel mediaItem)
    {
        var pendingStream = FindPendingStream(mediaItem.Model.Name);

        if (pendingStream.Key != null)
        {
            return pendingStream.Value.Item1;
        }

        return null;
    }

    /// <summary>
    /// Tries to get stream for a media file.
    /// </summary>
    /// <param name="mediaItem">Media file.</param>
    internal Stream? TryGetStream(MediaItemViewModel mediaItem)
    {
        var collection = _document.GetInternalCollection(_name);
        var streamInfo = collection.GetFile(mediaItem.Model.Name);
        return streamInfo?.Stream;
    }

    internal StorageChanges GetChanges() => new()
    {
        Added = GetAddedPaths(),
        Removed = _removed.Select(item => item.Model.Name).ToArray(),
        Renamed = _renamed.ToDictionary(item => item.Item1, item => item.Item2)
    };

    private string[] GetAddedPaths()
    {
        lock (_streamsLock)
        {
            return _added.Select(item => _streams[item].Item1).ToArray();
        }
    }

    internal void RestoreChanges(StorageChanges storageChanges)
    {
        foreach (var item in storageChanges.Added)
        {
            AddFile(item);
        }

        foreach (var item in storageChanges.Removed)
        {
            var mediaItem = Files.FirstOrDefault(f => f.Model.Name == item);

            if (mediaItem != null)
            {
                PreviewRemove(mediaItem);
            }
        }

        foreach (var item in storageChanges.Renamed)
        {
            _renamed.Add(Tuple.Create(item.Key, item.Value));
        }
    }

    /// <summary>
    /// Applies current sorting to the Files collection.
    /// </summary>
    private void ApplySorting()
    {
        if (Files.Count == 0)
        {
            return;
        }

        var sortedFiles = _sortField switch
        {
            MediaSortField.Name => _sortDirection == SortDirection.Ascending
                ? Files.OrderBy(f => f.Model.Name).ToList()
                : Files.OrderByDescending(f => f.Model.Name).ToList(),
            MediaSortField.Size => _sortDirection == SortDirection.Ascending
                ? Files.OrderBy(f => GetMediaSize(f)).ToList()
                : Files.OrderByDescending(f => GetMediaSize(f)).ToList(),
            _ => Files.ToList()
        };

        // Clear and refill to maintain proper collection change notifications
        var selectedFile = CurrentFile;
        Files.Clear();
        
        foreach (var file in sortedFiles)
        {
            Files.Add(file);
        }

        // Restore selection if it was set
        if (selectedFile != null && Files.Contains(selectedFile))
        {
            CurrentFile = selectedFile;
        }
    }

    /// <summary>
    /// Gets the size of media item, with fallback for pending streams and file system lookup.
    /// </summary>
    /// <param name="mediaItem">Media item to get size for.</param>
    /// <returns>Size in bytes, or 0 if not available.</returns>
    private long GetMediaSize(MediaItemViewModel mediaItem)
    {
        // First try to get size from loaded MediaSource
        if (mediaItem.MediaSource != null)
        {
            return mediaItem.MediaSource.StreamLength;
        }

        // Try to get size from pending stream
        Tuple<string, FileStream>? pendingStream;

        lock (_streamsLock)
        {
            _streams.TryGetValue(mediaItem, out pendingStream);
        }

        if (pendingStream != null)
        {
            return pendingStream.Item2.Length;
        }

        // Fallback: try to get size using the document's GetLength method
        try
        {
            return GetLength(mediaItem.Model.Name);
        }
        catch
        {
            // If all else fails, return 0
            return 0;
        }
    }
}
