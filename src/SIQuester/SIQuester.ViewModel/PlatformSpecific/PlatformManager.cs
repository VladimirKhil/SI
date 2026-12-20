using SIPackages;
using SIQuester.Model;
using SIQuester.ViewModel.Contracts;
using SIQuester.ViewModel.Model;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

namespace SIQuester.ViewModel.PlatformSpecific;

/// <summary>
/// Логика, различающаяся на разных платформах
/// </summary>
public abstract class PlatformManager
{
    public static PlatformManager Instance;

    /// <summary>
    /// Gets well-known font family names.
    /// </summary>
    public abstract string[] FontFamilies { get; }

    protected PlatformManager()
    {
        Instance = this;
    }

    public abstract Tuple<int, int, int>? GetCurrentItemSelectionArea();

    /// <summary>
    /// Creates document preview image and saves it to file.
    /// </summary>
    /// <param name="document">Document to process.</param>
    public abstract void CreatePreview(SIDocument document);

    public abstract string[]? ShowOpenUI();

    public abstract string[]? ShowMediaOpenUI(string mediaCategory, bool allowAnyFile, bool multiselect = true);

    public abstract bool ShowSaveUI(
        string? title,
        string defaultExtension,
        Dictionary<string, string>? filter,
        [NotNullWhen(true)] ref string? filename);

    public abstract bool ShowExportUI(
        string title,
        Dictionary<string, string> filter,
        [NotNullWhen(true)] ref string? filename,
        ref int filterIndex,
        out Encoding encoding,
        out bool start);

    public abstract string? ShowImportUI(string fileExtension, string fileFilter);

    public abstract string? SelectSearchFolder();

    public abstract IMedia PrepareMedia(IMedia media, string type);

    public abstract void ClearMedia(IEnumerable<string> media);

    public abstract string? AskText(string title, bool multiline = false);

    public abstract IEnumerable<string>? AskTags(ItemsViewModel<string> tags);

    public abstract IFlowDocumentWrapper BuildDocument(SIDocument doc, ExportFormats format);

    public abstract void ExportTable(SIDocument doc, string filename);

    public abstract void ShowHelp();

    public abstract void AddToRecentCategory(string fileName);

    public abstract void ShowErrorMessage(string message);

    public abstract void ShowExclamationMessage(string message);

    public abstract void ShowSelectOptionDialog(string message, params UserOption[] options);

    public abstract void Inform(string message, bool exclamation = false);

    public abstract bool Confirm(string message);

    public abstract bool? ConfirmWithCancel(string message);

    public abstract bool ConfirmExclamationWithWindow(string message);

    public abstract void Exit();

    public abstract string CompressImage(string imageUri);

    /// <summary>
    /// Converts a sound or video SIGame can't play (WAV, M4A, OGG, WebM, MOV…) into MP3 / MP4 with the codecs built into the system.
    /// </summary>
    /// <param name="filePath">Source file.</param>
    /// <param name="collectionName">Media collection (Audio or Video).</param>
    /// <returns>Converted copy, or null when conversion is not supported here or was cancelled.</returns>
    public virtual string? ConvertMedia(string filePath, string collectionName) => null;

    /// <summary>
    /// Brings a sound to the common loudness (see <see cref="Helpers.AudioProcessing.DefaultTargetLufs" />).
    /// </summary>
    /// <returns>Processed MP3 copy, or null when the sound is fine as is or can't be processed.</returns>
    public virtual string? NormalizeAudio(string filePath) => null;

    /// <summary>
    /// Shows the window to cut a fragment of a sound and even out its loudness.
    /// </summary>
    /// <param name="filePath">Sound file.</param>
    /// <param name="title">File name for the window title.</param>
    /// <returns>Processed MP3 file, or null if the user cancelled.</returns>
    public virtual string? EditAudio(string filePath, string title) => null;

    public abstract void CopyInfo(object info);

    public abstract Dictionary<string, JsonElement>? PasteInfo();

    public abstract IDisposable ShowProgressDialog();
}
