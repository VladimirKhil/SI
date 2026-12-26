using SIQuester.Helpers.MediaFoundation;
using SIQuester.Model;
using SIQuester.ViewModel.Helpers;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SIQuester.View.Dialogs;

/// <summary>
/// Cuts a fragment of a sound, evens out its loudness and adds fades; the result is saved as MP3.
/// Everything is done with the codecs built into Windows (Media Foundation).
/// </summary>
public partial class AudioEditorView : Window
{
    private const double FadeInSeconds = 0.5;
    private const double FadeOutSeconds = 1.5;
    private const double MinFragmentSeconds = 0.1;

    private readonly string _path;
    private readonly string _title;
    private readonly MediaPlayer _player = new();
    private readonly DispatcherTimer _playTimer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly List<string> _previewFiles = new();

    private AudioClip? _clip;
    private CancellationTokenSource? _loudnessCancellation;
    private double _playFrom;
    private bool _playing;
    private bool _busy;

    /// <summary>
    /// Processed MP3 file (when the window was closed with "Save").
    /// </summary>
    public string? ResultPath { get; private set; }

    public AudioEditorView(string path, string title)
    {
        _path = path;
        _title = title;

        InitializeComponent();

        Title = $"{Properties.Resources.AudioEditTitle} — {title}";

        Waveform.SelectionChanged += OnSelectionChanged;
        _playTimer.Tick += (_, _) => Waveform.Playhead = _playFrom + _player.Position.TotalSeconds;
        _player.MediaEnded += (_, _) => StopPlaying();
        _player.MediaFailed += (_, _) => StopPlaying();

        Loaded += async (_, _) => await LoadAsync();
        Closed += (_, _) => Cleanup();
    }

    private async Task LoadAsync()
    {
        try
        {
            _clip = await Task.Run(() => MediaFoundationCodec.DecodeAudio(_path));
        }
        catch (Exception exc)
        {
            MessageBox.Show(this, string.Format(Properties.Resources.AudioEditError, exc.Message), AppSettings.ProductName, MessageBoxButton.OK, MessageBoxImage.Exclamation);
            Close();
            return;
        }

        var clip = _clip;
        var peaks = await Task.Run(() => AudioProcessing.GetWaveform(clip, 2000));

        Waveform.SetWaveform(peaks, clip.Duration.TotalSeconds);
        LoadingPanel.Visibility = Visibility.Collapsed;
        ListenButton.IsEnabled = true;
        SaveButton.IsEnabled = true;

        OnSelectionChanged();
    }

    private void OnSelectionChanged()
    {
        StartBox.Text = FormatTime(Waveform.SelectionStart);
        EndBox.Text = FormatTime(Waveform.SelectionEnd);
        LengthText.Text = FormatTime(Waveform.SelectionEnd - Waveform.SelectionStart);

        if (_playing)
        {
            StopPlaying();
        }

        UpdateLoudnessLater();
    }

    private void Options_Changed(object sender, RoutedEventArgs e) => UpdateLoudnessLater();

    /// <summary>
    /// Measures the loudness of the selected fragment a moment after the selection stops changing.
    /// </summary>
    private async void UpdateLoudnessLater()
    {
        if (_clip == null || LoudnessText == null)
        {
            return;
        }

        _loudnessCancellation?.Cancel();
        var cancellation = _loudnessCancellation = new CancellationTokenSource();

        if (NormalizeBox.IsChecked != true)
        {
            LoudnessText.Text = "";
            return;
        }

        var clip = _clip;
        var start = TimeSpan.FromSeconds(Waveform.SelectionStart);
        var end = TimeSpan.FromSeconds(Waveform.SelectionEnd);

        try
        {
            await Task.Delay(250, cancellation.Token);
            var lufs = await Task.Run(() => AudioProcessing.MeasureLoudness(AudioProcessing.Trim(clip, start, end)), cancellation.Token);

            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            if (!lufs.HasValue)
            {
                LoudnessText.Text = Properties.Resources.AudioEditSilence;
                return;
            }

            var gain = Math.Clamp(AudioProcessing.DefaultTargetLufs - lufs.Value, AudioProcessing.MaxCutDb, AudioProcessing.MaxBoostDb);
            LoudnessText.Text = string.Format(CultureInfo.CurrentCulture, Properties.Resources.AudioEditLoudness, lufs.Value, lufs.Value + gain, gain);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private AudioEditOptions GetOptions() => new()
    {
        Start = TimeSpan.FromSeconds(Waveform.SelectionStart),
        End = TimeSpan.FromSeconds(Waveform.SelectionEnd),
        Normalize = NormalizeBox.IsChecked == true,
        FadeInSeconds = FadeInBox.IsChecked == true ? FadeInSeconds : 0,
        FadeOutSeconds = FadeOutBox.IsChecked == true ? FadeOutSeconds : 0,
    };

    private bool CheckFragment()
    {
        if (Waveform.SelectionEnd - Waveform.SelectionStart >= MinFragmentSeconds)
        {
            return true;
        }

        MessageBox.Show(this, Properties.Resources.AudioEditTooShort, AppSettings.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    private async void Listen_Click(object sender, RoutedEventArgs e)
    {
        if (_playing)
        {
            StopPlaying();
            return;
        }

        if (_clip == null || _busy || !CheckFragment())
        {
            return;
        }

        var clip = _clip;
        var options = GetOptions();

        SetBusy(true);

        try
        {
            // Listen to the result itself (with the new loudness and fades), not to the original file
            var previewPath = await Task.Run(() =>
            {
                var result = AudioProcessing.Process(clip, options).Clip;
                var path = MediaProcessing.CreateOutputPath(_title, ".wav");

                using (var stream = File.Create(path))
                {
                    AudioProcessing.WriteWav(result, stream);
                }

                return path;
            });

            _previewFiles.Add(previewPath);

            _playFrom = Waveform.SelectionStart;
            _player.Open(new Uri(previewPath));
            _player.Play();
            _playTimer.Start();
            _playing = true;

            ListenGlyph.Text = "\uE71A";
            ListenText.Text = Properties.Resources.AudioEditStop;
        }
        catch (Exception exc)
        {
            MessageBox.Show(this, string.Format(Properties.Resources.AudioEditError, exc.Message), AppSettings.ProductName, MessageBoxButton.OK, MessageBoxImage.Exclamation);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void StopPlaying()
    {
        _player.Stop();
        _player.Close();
        _playTimer.Stop();
        _playing = false;
        Waveform.Playhead = double.NaN;

        ListenGlyph.Text = "\uE768";
        ListenText.Text = Properties.Resources.AudioEditListen;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_clip == null || _busy || !CheckFragment())
        {
            return;
        }

        StopPlaying();

        var clip = _clip;
        var options = GetOptions();

        SetBusy(true);
        LoadingText.Text = Properties.Resources.AudioEditSaving;
        LoadingPanel.Visibility = Visibility.Visible;

        try
        {
            ResultPath = await Task.Run(() => MediaProcessing.SaveMp3(AudioProcessing.Process(clip, options).Clip, _title));
            DialogResult = true;
        }
        catch (Exception exc)
        {
            LoadingPanel.Visibility = Visibility.Collapsed;
            MessageBox.Show(this, string.Format(Properties.Resources.AudioEditError, exc.Message), AppSettings.ProductName, MessageBoxButton.OK, MessageBoxImage.Exclamation);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        SaveButton.IsEnabled = !busy;
        ListenButton.IsEnabled = !busy;
        Cursor = busy ? Cursors.Wait : null;
    }

    private void TimeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            TimeBox_Commit(sender, e);
            e.Handled = true;
        }
    }

    private void TimeBox_Commit(object sender, RoutedEventArgs e)
    {
        if (_clip == null)
        {
            return;
        }

        var start = TryParseTime(StartBox.Text) ?? Waveform.SelectionStart;
        var end = TryParseTime(EndBox.Text) ?? Waveform.SelectionEnd;

        Waveform.SetSelection(start, end);
        OnSelectionChanged();
    }

    private void Cleanup()
    {
        _loudnessCancellation?.Cancel();
        _playTimer.Stop();
        _player.Close();

        foreach (var file in _previewFiles)
        {
            try
            {
                File.Delete(file);
                Directory.Delete(Path.GetDirectoryName(file)!);
            }
            catch
            {
                // removed with the temp folder on exit anyway
            }
        }
    }

    /// <summary>
    /// 83.45 → "1:23.4".
    /// </summary>
    internal static string FormatTime(double seconds)
    {
        seconds = Math.Max(0, seconds);
        var minutes = (int)(seconds / 60);
        var rest = seconds - minutes * 60;
        return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00.0}", minutes, Math.Floor(rest * 10) / 10);
    }

    /// <summary>
    /// Reads "1:23.4", "1:23,4", "83.4" or "83".
    /// </summary>
    internal static double? TryParseTime(string text)
    {
        text = text.Trim().Replace(',', '.');

        if (text.Length == 0)
        {
            return null;
        }

        var parts = text.Split(':');
        double total = 0;

        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < 0)
            {
                return null;
            }

            total = total * 60 + value;
        }

        return total;
    }
}
