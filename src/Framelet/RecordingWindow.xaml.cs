using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Framelet.Recording;
using Drawing = System.Drawing;

namespace Framelet;

/// <summary>
/// The floating panel for a screen recording: choose MP4 or GIF and the sound, count down, then show the time with
/// Pause, Stop and Delete. The panel and the frame around the area stay out of the recording.
/// </summary>
internal partial class RecordingWindow : Window
{
    private enum Stage { Setup, Countdown, Recording, Saving, Done }

    // Chats and trackers often refuse files above 25 MB; the panel warns a little before that.
    internal const long LargeGif = 20L * 1024 * 1024;
    private static readonly System.Windows.Media.Brush WarningBrush = CreateWarningBrush();

    private static System.Windows.Media.Brush CreateWarningBrush()
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xC4, 0x6B));
        brush.Freeze();
        return brush;
    }

    private readonly Drawing.Rectangle _area;
    private readonly string _folder;
    private readonly string? _stopShortcut;
    private readonly Action<RecordingFormat, bool, bool> _remember;
    private readonly RecordingOptions? _settings;
    private readonly TaskCompletionSource<RecordingResult?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private RecordingFrame? _frame;
    private RecordingSketch? _sketch;
    private ScreenRecorder? _recorder;
    private CancellationTokenSource? _countdown;
    private Stage _stage;
    private bool _positionedByUser;

    internal RecordingWindow(Drawing.Rectangle area, RecordingFormat format, bool microphone, bool speakers, string folder,
        string? stopShortcut, Action<RecordingFormat, bool, bool> remember, RecordingOptions? settings = null)
    {
        _area = area;
        _folder = folder;
        _stopShortcut = stopShortcut;
        _remember = remember;
        _settings = settings;
        InitializeComponent();
        Mp4Format.IsChecked = format == RecordingFormat.Mp4;
        GifFormat.IsChecked = format == RecordingFormat.Gif;
        MicrophoneToggle.IsChecked = microphone;
        SpeakersToggle.IsChecked = speakers;
        UpdateSetup();
        _clock.Tick += (_, _) => UpdateElapsed();
        SourceInitialized += (_, _) => CaptureExclusion.Apply(new WindowInteropHelper(this).Handle);
        SizeChanged += (_, _) => Place();
        Closed += (_, _) =>
        {
            _clock.Stop();
            _countdown?.Cancel();
            _frame?.Close();
            CloseSketch();
            _result.TrySetResult(null);
        };
    }

    /// <summary>True when the user deleted the recording instead of keeping it.</summary>
    internal bool Discarded { get; private set; }

    internal RecordingFormat Format => GifFormat.IsChecked == true ? RecordingFormat.Gif : RecordingFormat.Mp4;
    internal bool IsRecording => _stage == Stage.Recording;

    /// <summary>Shows the panel and completes with the saved file, or null when nothing was kept.</summary>
    internal async Task<RecordingResult?> RunAsync()
    {
        try
        {
            Show();
            Place();
            Activate();
            StartButton.Focus();
            return await _result.Task;
        }
        finally
        {
            _stage = Stage.Done;
            if (IsVisible)
                Close();
        }
    }

    /// <summary>The recording shortcut: start from the panel, or stop a running recording.</summary>
    internal Task ToggleAsync() => _stage switch
    {
        Stage.Setup => StartAsync(),
        Stage.Recording => StopAsync(),
        _ => Task.CompletedTask
    };

    /// <summary>Finishes a running recording, for example when Framelet exits.</summary>
    internal Task FinishAsync() => _stage switch
    {
        Stage.Recording => StopAsync(),
        Stage.Saving => _result.Task,
        _ => CancelAsync()
    };

    private void Format_Click(object sender, RoutedEventArgs e)
    {
        UpdateSetup();
        Remember();
    }

    private void Sound_Click(object sender, RoutedEventArgs e)
    {
        UpdateSetup();
        Remember();
    }

    private void Remember() => _remember(Format, MicrophoneToggle.IsChecked == true, SpeakersToggle.IsChecked == true);

    private void UpdateSetup()
    {
        var gif = Format == RecordingFormat.Gif;
        MicrophoneToggle.IsEnabled = SpeakersToggle.IsEnabled = !gif;
        MicrophoneMuted.Visibility = gif || MicrophoneToggle.IsChecked != true ? Visibility.Visible : Visibility.Collapsed;
        SpeakersMuted.Visibility = gif || SpeakersToggle.IsChecked != true ? Visibility.Visible : Visibility.Collapsed;
        MicrophoneToggle.ToolTip = gif ? UiText.Get("RecordGifNoSound")
            : UiText.Get(MicrophoneToggle.IsChecked == true ? "RecordMicrophoneOn" : "RecordMicrophoneOff");
        SpeakersToggle.ToolTip = gif ? UiText.Get("RecordGifNoSound")
            : UiText.Get(SpeakersToggle.IsChecked == true ? "RecordSystemAudioOn" : "RecordSystemAudioOff");
        // A disabled toggle shows no tooltip unless asked to.
        ToolTipService.SetShowOnDisabled(MicrophoneToggle, true);
        ToolTipService.SetShowOnDisabled(SpeakersToggle, true);
        SetupHint.Text = gif ? UiText.Get("RecordGifHint") : UiText.Get(
            MicrophoneToggle.IsChecked == true && SpeakersToggle.IsChecked == true ? "RecordMp4BothHint"
            : MicrophoneToggle.IsChecked == true ? "RecordMp4MicrophoneHint"
            : SpeakersToggle.IsChecked == true ? "RecordMp4SpeakersHint"
            : "RecordMp4SilentHint");
    }

    private async void Start_Click(object sender, RoutedEventArgs e) => await StartAsync();

    private async Task StartAsync()
    {
        if (_stage != Stage.Setup)
            return;

        ShowError(null);
        SetStage(Stage.Countdown);
        using (var countdown = new CancellationTokenSource())
        {
            _countdown = countdown;
            try
            {
                for (var second = 3; second > 0; second--)
                {
                    CountdownDigit.Text = second.ToString(CultureInfo.CurrentCulture);
                    await Task.Delay(1000, countdown.Token);
                }
            }
            catch (TaskCanceledException)
            {
                if (_stage == Stage.Countdown)
                    SetStage(Stage.Setup);
                return;
            }
            finally
            {
                _countdown = null;
            }
        }

        var options = (_settings ?? new RecordingOptions(_area, Format, false, false)) with
        {
            Bounds = _area, Format = Format, Microphone = MicrophoneToggle.IsChecked == true, SystemAudio = SpeakersToggle.IsChecked == true
        };
        try
        {
            _recorder = await ScreenRecorder.StartAsync(options, RecordingFiles.NewPath(_folder, Format));
        }
        catch (Exception ex) when (ex is UserFacingException or IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
            SetStage(Stage.Setup);
            ShowError(UiText.Get(ex is UserFacingException known ? known.ResourceKey : "RecordFileFailed"));
            return;
        }
        if (_stage != Stage.Countdown)
        {
            // The panel was closed while the devices were opening.
            await _recorder.DiscardAsync();
            return;
        }

        _recorder.Failed += ex => Dispatcher.InvokeAsync(() => FailAsync(ex));
        _recorder.AudioLost += kind => Dispatcher.InvokeAsync(() =>
            ShowError(UiText.Get(kind == AudioSourceKind.Microphone ? "RecordMicrophoneLost" : "RecordSpeakersLost")));
        SetStage(Stage.Recording);
        _frame = new RecordingFrame(_area);
        _frame.Show();
        _clock.Start();
        UpdateElapsed();
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is null || _stage != Stage.Recording)
            return;
        if (_recorder.IsPaused)
            _recorder.Resume();
        else
            _recorder.Pause();
        var paused = _recorder.IsPaused;
        PauseLabel.Text = UiText.Get(paused ? "RecordResume" : "RecordPause");
        PauseIcon.Data = (System.Windows.Media.Geometry)FindResource(paused ? "PlayIcon" : "PauseIcon");
        RecordingDot.Opacity = paused ? 0.35 : 1;
        _frame?.SetPaused(paused);
        UpdateElapsed();
    }

    private async void Stop_Click(object sender, RoutedEventArgs e) => await StopAsync();

    private async Task StopAsync()
    {
        if (_recorder is not { } recorder || _stage != Stage.Recording)
            return;

        SetStage(Stage.Saving);
        try
        {
            _result.TrySetResult(await recorder.StopAsync());
        }
        catch (Exception ex) when (ex is UserFacingException or IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
            _result.TrySetException(ex is UserFacingException ? ex : new UserFacingException("RecordFileFailed"));
        }
    }

    private async void Discard_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not { } recorder || _stage != Stage.Recording)
            return;
        SetStage(Stage.Saving);
        await recorder.DiscardAsync();
        Discarded = true;
        _result.TrySetResult(null);
    }

    private async Task FailAsync(Exception error)
    {
        if (_recorder is not { } recorder || _stage is not (Stage.Recording or Stage.Saving))
            return;
        SetStage(Stage.Saving);
        await recorder.DiscardAsync();
        _result.TrySetException(error);
    }

    private async Task CancelAsync()
    {
        _countdown?.Cancel();
        if (_recorder is { } recorder && _stage is Stage.Recording)
        {
            SetStage(Stage.Saving);
            await recorder.DiscardAsync();
        }
        _result.TrySetResult(null);
    }

    private async void Close_Click(object sender, RoutedEventArgs e) => await CancelAsync();

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        e.Handled = true;
        if (_stage == Stage.Countdown)
            _countdown?.Cancel();
        else if (_stage == Stage.Setup)
            await CancelAsync();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;
        e.Handled = true;
        DragMove();
        _positionedByUser = true;
    }

    private void Place()
    {
        if (!_positionedByUser && IsLoaded)
            Displays.PlaceOutside(new WindowInteropHelper(this).Handle, _area);
    }

    private void SetStage(Stage stage)
    {
        _stage = stage;
        SetupPanel.Visibility = stage == Stage.Setup ? Visibility.Visible : Visibility.Collapsed;
        CountdownPanel.Visibility = stage == Stage.Countdown ? Visibility.Visible : Visibility.Collapsed;
        RecordingPanel.Visibility = stage is Stage.Recording or Stage.Saving ? Visibility.Visible : Visibility.Collapsed;
        DrawPanel.Visibility = stage == Stage.Recording ? Visibility.Visible : Visibility.Collapsed;
        CloseButton.Visibility = stage is Stage.Setup or Stage.Countdown ? Visibility.Visible : Visibility.Collapsed;
        RecordingDot.Visibility = stage is Stage.Recording or Stage.Saving ? Visibility.Visible : Visibility.Collapsed;
        TitleIcon.Visibility = RecordingDot.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        PauseButton.IsEnabled = StopButton.IsEnabled = DiscardButton.IsEnabled = stage == Stage.Recording;
        Heading.Text = UiText.Get(stage == Stage.Saving ? "RecordSaving" : "RecordTitle");
        if (stage == Stage.Saving)
        {
            _clock.Stop();
            _frame?.Close();
            _frame = null;
            CloseSketch();
        }
    }

    private void UpdateElapsed()
    {
        if (_recorder is null)
            return;
        var elapsed = _recorder.Elapsed;
        ElapsedText.Text = elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : elapsed.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
        var size = _recorder.FileSize;
        SizeText.Text = size > 0 ? UiText.Format("RecordSizeMegabytes", size / 1_048_576d) : "";
        var largeGif = _recorder.Options.Format == RecordingFormat.Gif && size >= LargeGif;
        SizeText.Foreground = largeGif ? WarningBrush : (System.Windows.Media.Brush)FindResource("Muted");
        RecordingHint.Text = _recorder.IsPaused ? UiText.Get("RecordPaused")
            : largeGif ? UiText.Get("RecordGifLarge")
            : _stopShortcut is null ? UiText.Get(_recorder.Options.Format == RecordingFormat.Gif ? "RecordingGif" : "RecordingMp4")
            : UiText.Format("RecordStopShortcut", _stopShortcut);
    }

    /// <summary>The layer for drawing over the area, made the first time it is needed.</summary>
    internal RecordingSketch? Sketch => _sketch;

    private void DrawToggle_Click(object sender, RoutedEventArgs e) => SetDrawing(DrawToggle.IsChecked == true);

    /// <summary>Turns drawing over the recorded area on or off. Drawings stay on screen and in the video until cleared.</summary>
    internal void SetDrawing(bool drawing)
    {
        if (_stage != Stage.Recording)
        {
            DrawToggle.IsChecked = false;
            return;
        }
        if (_sketch is null)
        {
            if (!drawing)
                return;
            _sketch = new RecordingSketch(_area);
            _sketch.LayerChanged += layer =>
            {
                if (_recorder is { } recorder)
                    recorder.Sketch = layer;
                UpdateDrawingButtons();
            };
            _sketch.DrawingChanged += ShowDrawing;
            _sketch.ToolChanged += tool =>
            {
                foreach (var button in DrawTools.Children.OfType<RadioButton>())
                    button.IsChecked = Equals(button.Tag, tool.ToString());
            };
            // The layer covers the area; the panel must stay above it even when the panel sits inside the area.
            _sketch.Activated += (_, _) => KeepPanelOnTop();
        }
        _sketch.SetDrawing(drawing);
        KeepPanelOnTop();
    }

    private void ShowDrawing(bool drawing)
    {
        DrawToggle.IsChecked = drawing;
        DrawTools.Visibility = DrawColors.Visibility = drawing ? Visibility.Visible : Visibility.Collapsed;
        DrawToggleText.SetResourceReference(TextBlock.TextProperty, UiText.Key(drawing ? "RecordDrawOn" : "RecordDraw"));
        UpdateDrawingButtons();
    }

    private void DrawTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string name } && Enum.TryParse<EditorTool>(name, out var tool))
            _sketch?.SetTool(tool);
    }

    private void DrawColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string hex } && _sketch is { } sketch)
        {
            sketch.Editor.SetInk((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
            sketch.Refresh();
        }
    }

    private void UndoDrawing_Click(object sender, RoutedEventArgs e) => _sketch?.Undo();

    private void ClearDrawing_Click(object sender, RoutedEventArgs e) => _sketch?.ClearAll();

    private void UpdateDrawingButtons()
    {
        UndoDrawingButton.IsEnabled = _sketch?.Editor.CanUndo == true;
        ClearDrawingButton.IsEnabled = _sketch?.Editor.HasAnnotations == true;
    }

    private void KeepPanelOnTop()
    {
        const uint noSize = 0x0001, noMove = 0x0002, noActivate = 0x0010;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
            Native.SetWindowPos(handle, new IntPtr(-1), 0, 0, 0, 0, noSize | noMove | noActivate);
    }

    private void CloseSketch()
    {
        if (_sketch is null)
            return;
        _sketch.Close();
        _sketch = null;
        if (_recorder is { } recorder)
            recorder.Sketch = null;
    }

    private void ShowError(string? message)
    {
        ErrorText.Text = message ?? "";
        ErrorText.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }
}

/// <summary>Where recordings are saved: Videos\Framelet, with a name that does not replace an existing file.</summary>
internal static class RecordingFiles
{
    internal static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Framelet");

    internal static string NewPath(string folder, RecordingFormat format)
    {
        var extension = format == RecordingFormat.Gif ? ".gif" : ".mp4";
        var stem = "Framelet-" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        var path = Path.Combine(folder, stem + extension);
        for (var suffix = 2; File.Exists(path) || File.Exists(path + ".part"); suffix++)
            path = Path.Combine(folder, $"{stem}-{suffix}{extension}");
        return path;
    }
}
