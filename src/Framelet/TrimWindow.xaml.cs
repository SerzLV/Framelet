using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Framelet.Recording;

namespace Framelet;

/// <summary>
/// Cuts the start and end off a recording and removes parts from the middle. The original stays as it is; the edited
/// copy is saved next to it.
/// </summary>
internal partial class TrimWindow : Window
{
    private const double HandleWidth = 12;
    private const double GripDistance = 8;
    private static readonly long MinimumLength = TimeSpan.FromMilliseconds(200).Ticks;
    private static readonly long ShortestCut = TimeSpan.FromMilliseconds(100).Ticks;
    private static readonly long LastPicture = TimeSpan.FromMilliseconds(40).Ticks;
    private static readonly Brush CutFill = Frozen(Color.FromArgb(0x8C, 0x5A, 0x1E, 0x24));
    private static readonly Brush CutEdge = Frozen(Color.FromRgb(0xFF, 0x5A, 0x5F));
    private readonly string _source;
    private readonly long _duration;
    private readonly FramePreview _preview;
    private readonly CancellationTokenSource _cancel = new();
    private readonly List<CutRange> _cuts = [];
    private readonly List<UIElement> _cutVisuals = [];
    private long _start;
    private long _end;
    private long _playhead;
    private Grip _grip = Grip.Start;
    private CutRange? _gripCut;
    private long _grabDelta;
    private bool _dragging;
    private bool _saving;
    private bool _closed;
    private Task? _running;

    /// <summary>What the mouse or the arrow keys move.</summary>
    private enum Grip { Playhead, Start, End, CutStart, CutEnd }

    private sealed class CutRange(long start, long end)
    {
        internal long Start = start;
        internal long End = end;
        internal TimeRange Range => new(Start, End);
    }

    internal TrimWindow(string source, TimeSpan duration, RecordingTrack? track = null, int width = 0, int height = 0)
    {
        _source = source;
        _track = track;
        _videoWidth = width;
        _videoHeight = height;
        _duration = Math.Max(duration.Ticks, MinimumLength);
        _end = _duration;
        InitializeComponent();
        FileName.Text = Path.GetFileName(source);
        InitializeEffects();
        _preview = new FramePreview(source, _duration, (time, picture) => Dispatcher.InvokeAsync(() =>
        {
            if (picture is not null)
                Preview.Source = picture;
            PreviewTime.Text = Format(time);
        }));
        Loaded += (_, _) =>
        {
            Timeline.Focus();
            Update();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            StopPlayer();
            _cancel.Cancel();
            _preview.Dispose();
            // Framelet may be quitting: give a cancelled save a moment to remove its unfinished file.
            try
            {
                _running?.Wait(TimeSpan.FromSeconds(3));
            }
            catch (AggregateException)
            {
            }
        };
    }

    /// <summary>The saved copy, once the user saved one.</summary>
    internal string? Result { get; private set; }

    internal TimeSpan Start => TimeSpan.FromTicks(_start);
    internal TimeSpan End => TimeSpan.FromTicks(_end);
    internal TimeSpan PlayheadTime => TimeSpan.FromTicks(_playhead);

    /// <summary>The parts that go into the copy, in order.</summary>
    internal List<TimeRange> KeptParts => VideoEditing.KeptParts(_start, _end, _cuts.Select(cut => cut.Range));

    internal int CutCount => _cuts.Count;

    /// <summary>Sets the part to keep; for tests and the keyboard.</summary>
    internal void Select(TimeSpan start, TimeSpan end)
    {
        _end = Math.Clamp(end.Ticks, MinimumLength, _duration);
        _start = Math.Clamp(start.Ticks, 0, _end - MinimumLength);
        _grip = Grip.Start;
        _playhead = _start;
        Update();
    }

    /// <summary>Moves the playhead, as a click on the timeline does.</summary>
    internal void Seek(TimeSpan time)
    {
        _grip = Grip.Playhead;
        _playhead = Math.Clamp(time.Ticks, 0, _duration);
        Update();
    }

    /// <summary>Removes <paramref name="start"/>..<paramref name="end"/> from the copy, joining it with cuts it touches.</summary>
    internal void CutOut(TimeSpan start, TimeSpan end)
    {
        var from = Math.Clamp(start.Ticks, 0, _duration);
        var to = Math.Clamp(end.Ticks, from, _duration);
        if (to - from < ShortestCut)
            return;
        foreach (var touching in _cuts.Where(cut => cut.Start <= to && cut.End >= from).ToList())
        {
            from = Math.Min(from, touching.Start);
            to = Math.Max(to, touching.End);
            _cuts.Remove(touching);
        }
        var added = new CutRange(from, to);
        _cuts.Add(added);
        _cuts.Sort((a, b) => a.Start.CompareTo(b.Start));
        _grip = Grip.CutEnd;
        _gripCut = added;
        _playhead = to;
        Update();
    }

    /// <summary>Cuts a short stretch from the playhead on, or puts back the cut the playhead is in.</summary>
    internal void ToggleCut()
    {
        if (CutAt(_playhead) is { } inside)
        {
            _cuts.Remove(inside);
            _grip = Grip.Playhead;
            _gripCut = null;
            Update();
            return;
        }
        var length = Math.Clamp(_duration / 10, TimeSpan.FromMilliseconds(500).Ticks, TimeSpan.FromSeconds(2).Ticks);
        var from = _playhead;
        var to = Math.Min(from + length, _duration);
        if (to - from < length)
            from = Math.Max(0, to - length);
        CutOut(TimeSpan.FromTicks(from), TimeSpan.FromTicks(to));
    }

    /// <summary>Writes the edited copy and returns its path.</summary>
    internal async Task<string?> SaveAsync()
    {
        var parts = KeptParts;
        if (_saving || parts.Sum(part => part.Length) < MinimumLength)
            return null;
        _saving = true;
        Pause();
        SaveButton.IsEnabled = CutButton.IsEnabled = Timeline.IsEnabled = ZoomButton.IsEnabled = HideButton.IsEnabled = Lanes.IsEnabled = false;
        SetDrawingHidden(false);
        SetDrawTool(null);
        DrawPanel.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        StatusText.Text = UiText.Get("TrimSaving");
        var effects = Effects;
        var target = VideoEditing.NewPath(_source, parts.Count > 1 || !effects.IsEmpty ? "-edited" : "-trimmed", Path.GetExtension(_source));
        var progress = new Progress<double>(value => Progress.Value = value);
        try
        {
            _running = Task.Run(() => VideoEditing.Cut(_source, target, parts, progress, _cancel.Token, effects.IsEmpty ? null : effects));
            await _running;
            Result = target;
            // A zoomed copy shows different pixels, so the pointer positions would no longer match it.
            SavedTrack = effects.Zooms.Count == 0 ? _track?.Remap(parts) : null;
            return target;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
                                       or InvalidDataException or NotSupportedException or FormatException or ArgumentException)
        {
            Trace.WriteLine(ex);
            StatusText.Text = UiText.Get("TrimFailed");
            Progress.Visibility = Visibility.Collapsed;
            SaveButton.IsEnabled = CutButton.IsEnabled = Timeline.IsEnabled = Lanes.IsEnabled = DrawPanel.IsEnabled = true;
            ZoomButton.IsEnabled = HideButton.IsEnabled = _videoWidth > 0 && _videoHeight > 0;
            return null;
        }
        finally
        {
            _saving = false;
            UpdateHistoryButtons();
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var saved = await SaveAsync();
        if (_closed)
            return;
        if (saved is not null)
            DialogResult = true;
        // Cancel or Esc during saving stopped the copy; the window closes as it would have before.
        else if (_cancel.IsCancellationRequested)
            DialogResult = false;
    }

    private void Cut_Click(object sender, RoutedEventArgs e)
    {
        ToggleCut();
        Timeline.Focus();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cancel.Cancel();
        if (!_saving)
            DialogResult = false;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HandleHistoryKey(e))
        {
            e.Handled = true;
            return;
        }
        // Keys typed into a text on the picture are the text box's own.
        if (_surface?.IsEditingText == true)
            return;
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && !_saving)
        {
            TogglePlay();
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Delete or Key.Back && _selected is not null && !_saving && RemoveSelected())
        {
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape)
            return;
        e.Handled = true;
        // Esc first stops selecting an area or drawing; only then does it close the window.
        if (_drawingHidden && !_saving)
        {
            SetDrawingHidden(false);
            return;
        }
        if (_drawTool is not null && !_saving)
        {
            SetDrawTool(null);
            return;
        }
        _cancel.Cancel();
        if (!_saving)
            DialogResult = false;
    }

    private void Timeline_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Pause();
        Timeline.Focus();
        _selected = null;
        var x = e.GetPosition(Timeline).X;
        (_grip, _gripCut) = GripAt(x);
        // A grabbed handle keeps its distance to the pointer, so it does not jump; a click elsewhere moves the playhead there.
        _grabDelta = _grip == Grip.Playhead ? 0 : TimeAt(x) - GripTime();
        _dragging = Timeline.CaptureMouse();
        Move(TimeAt(x) - _grabDelta);
        e.Handled = true;
    }

    private void Timeline_MouseMove(object sender, MouseEventArgs e)
    {
        var x = e.GetPosition(Timeline).X;
        if (_dragging)
        {
            Move(TimeAt(x) - _grabDelta);
            return;
        }
        Timeline.Cursor = GripAt(x).Grip == Grip.Playhead ? Cursors.Hand : Cursors.SizeWE;
    }

    private void Timeline_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        Timeline.ReleaseMouseCapture();
        RecordChange();
        UpdateHistoryButtons();
    }

    private void Timeline_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _dragging = false;
        RecordChange();
        UpdateHistoryButtons();
    }

    private void Timeline_SizeChanged(object sender, SizeChangedEventArgs e) => Update();

    private void Timeline_KeyDown(object sender, KeyEventArgs e)
    {
        var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? TimeSpan.FromSeconds(1).Ticks : TimeSpan.FromMilliseconds(100).Ticks;
        switch (e.Key)
        {
            case Key.Left:
                Move(GripTime() - step);
                break;
            case Key.Right:
                Move(GripTime() + step);
                break;
            case Key.Home:
                _grip = Grip.Start;
                _playhead = _start;
                Update();
                break;
            case Key.End:
                _grip = Grip.End;
                _playhead = Math.Max(_end - LastPicture, 0);
                Update();
                break;
            case Key.X:
                ToggleCut();
                break;
            case Key.Z:
                ToggleZoom();
                break;
            case Key.H when HideButton.IsEnabled:
                SetDrawingHidden(!_drawingHidden);
                break;
            case var key when Keyboard.Modifiers == ModifierKeys.None && EditorSurface.ToolForKey(key) is { } tool && DrawTools.Contains(tool):
                SetDrawTool(tool);
                break;
            case Key.Delete or Key.Back when RemoveSelected():
                break;
            case Key.Delete or Key.Back when CutAt(_playhead) is not null:
                ToggleCut();
                break;
            default:
                return;
        }
        // Only keys that do something stop playback; Shift or Ctrl on their own do not.
        Pause();
        e.Handled = true;
    }

    /// <summary>The handle or cut edge within reach of <paramref name="x"/>; the playhead when there is none.</summary>
    private (Grip Grip, CutRange? Cut) GripAt(double x)
    {
        var best = (Grip: Grip.Playhead, Cut: (CutRange?)null);
        var nearest = GripDistance;
        void Consider(Grip grip, CutRange? cut, long time)
        {
            var distance = Math.Abs(PositionOf(time) + HandleWidth / 2 - x);
            if (distance < nearest)
            {
                nearest = distance;
                best = (grip, cut);
            }
        }
        // Cut edges come first and win ties, so a cut placed against a handle can still be adjusted.
        nearest += 0.001;
        foreach (var cut in _cuts)
        {
            Consider(Grip.CutStart, cut, cut.Start);
            Consider(Grip.CutEnd, cut, cut.End);
        }
        Consider(Grip.Start, null, _start);
        Consider(Grip.End, null, _end);
        return best;
    }

    private long GripTime() => _grip switch
    {
        Grip.Start => _start,
        Grip.End => _end,
        Grip.CutStart => _gripCut!.Start,
        Grip.CutEnd => _gripCut!.End,
        _ => _playhead
    };

    private void Move(long time)
    {
        switch (_grip)
        {
            case Grip.Start:
                _start = Math.Clamp(time, 0, _end - MinimumLength);
                _playhead = _start;
                break;
            case Grip.End:
                _end = Math.Clamp(time, _start + MinimumLength, _duration);
                // The end handle shows the last picture that is kept, just before the cut.
                _playhead = Math.Max(_end - LastPicture, 0);
                break;
            case Grip.CutStart when _gripCut is { } cut:
                var lower = _cuts.Where(other => other.End <= cut.Start && other != cut).Select(other => other.End).DefaultIfEmpty(0).Max();
                cut.Start = Math.Clamp(time, lower, cut.End - ShortestCut);
                _playhead = Math.Max(cut.Start - LastPicture, 0);
                break;
            case Grip.CutEnd when _gripCut is { } cut:
                var upper = _cuts.Where(other => other.Start >= cut.End && other != cut).Select(other => other.Start).DefaultIfEmpty(_duration).Min();
                cut.End = Math.Clamp(time, cut.Start + ShortestCut, upper);
                _playhead = cut.End;
                break;
            default:
                _grip = Grip.Playhead;
                _playhead = Math.Clamp(time, 0, _duration);
                break;
        }
        Update();
    }

    private CutRange? CutAt(long time) => _cuts.FirstOrDefault(cut => time >= cut.Start && time < cut.End);

    private long TimeAt(double x)
    {
        var width = Math.Max(Timeline.ActualWidth - HandleWidth, 1);
        return (long)(Math.Clamp((x - HandleWidth / 2) / width, 0, 1) * _duration);
    }

    private double PositionOf(long time) => time / (double)_duration * Math.Max(Timeline.ActualWidth - HandleWidth, 1);

    private void Update()
    {
        var startX = PositionOf(_start);
        var endX = PositionOf(_end);
        Canvas.SetLeft(StartHandle, startX);
        Canvas.SetLeft(EndHandle, endX);
        Canvas.SetLeft(SelectedRange, startX + HandleWidth / 2);
        SelectedRange.Width = Math.Max(endX - startX, 0);
        Canvas.SetLeft(Playhead, PositionOf(_playhead) + HandleWidth / 2 - 1);
        StartHandle.Opacity = _grip == Grip.Start ? 1 : 0.7;
        EndHandle.Opacity = _grip == Grip.End ? 1 : 0.7;
        DrawCuts();

        var kept = KeptParts.Sum(part => part.Length);
        StartLabel.Text = UiText.Format("TrimStart", Format(_start));
        EndLabel.Text = UiText.Format("TrimEnd", Format(_end));
        LengthLabel.Text = _cuts.Count == 0
            ? UiText.Format("TrimLength", Format(kept), Format(_duration))
            : UiText.Format("TrimLengthCuts", Format(kept), Format(_duration), _cuts.Count);
        var inside = CutAt(_playhead) is not null;
        CutButtonText.SetResourceReference(TextBlock.TextProperty, UiText.Key(inside ? "TrimRestore" : "TrimCut"));
        CutButtonIcon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, inside ? "UndoIcon" : "CutIcon");
        if (!_saving)
            SaveButton.IsEnabled = kept >= MinimumLength;
        UpdateEffects();
        RecordChange();
        UpdateHistoryButtons();
        UpdatePlayButton();
        if (!PlayerShowsPicture)
            _preview.Request(_playhead);
    }

    private void DrawCuts()
    {
        foreach (var visual in _cutVisuals)
            TimelineCanvas.Children.Remove(visual);
        _cutVisuals.Clear();
        // Cuts sit above the kept range and below the handles and the playhead.
        var index = TimelineCanvas.Children.IndexOf(SelectedRange) + 1;
        foreach (var cut in _cuts)
        {
            var left = PositionOf(cut.Start) + HandleWidth / 2;
            var width = Math.Max(PositionOf(cut.End) + HandleWidth / 2 - left, 2);
            var active = cut == _gripCut && _grip is Grip.CutStart or Grip.CutEnd;
            var band = new Border
            {
                Width = width, Height = 30, Background = CutFill, CornerRadius = new CornerRadius(3),
                BorderBrush = CutEdge, BorderThickness = new Thickness(0, active ? 2 : 1, 0, active ? 2 : 1)
            };
            Canvas.SetLeft(band, left);
            Canvas.SetTop(band, 7);
            _cutVisuals.Add(band);
            foreach (var (edge, grip) in new[] { (cut.Start, Grip.CutStart), (cut.End, Grip.CutEnd) })
            {
                var bar = new Border
                {
                    Width = 4, Height = 36, CornerRadius = new CornerRadius(2), Background = CutEdge,
                    Opacity = cut == _gripCut && _grip == grip ? 1 : 0.8
                };
                Canvas.SetLeft(bar, PositionOf(edge) + HandleWidth / 2 - 2);
                Canvas.SetTop(bar, 4);
                _cutVisuals.Add(bar);
            }
        }
        foreach (var visual in _cutVisuals)
            TimelineCanvas.Children.Insert(index++, visual);
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    internal static string Format(long ticks)
    {
        var time = TimeSpan.FromTicks(Math.Max(ticks, 0));
        return time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss\.f", CultureInfo.InvariantCulture)
            : time.ToString(@"m\:ss\.f", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Decodes the picture at the requested moment on its own thread. Only the latest request matters, so dragging a
    /// handle never queues up work.
    /// </summary>
    private sealed class FramePreview : IDisposable
    {
        private const int PreviewWidth = 960;
        // Long GIFs keep only some frames for the preview, so a minute of full HD does not take gigabytes.
        private const long GifPreviewBudget = 160L * 1024 * 1024;
        private readonly long _duration;
        private readonly string _path;
        private readonly Action<long, BitmapSource?> _show;
        private readonly AutoResetEvent _wake = new(false);
        private readonly Thread _thread;
        private long _requested = -1;
        private volatile bool _stopped;

        internal FramePreview(string path, long duration, Action<long, BitmapSource?> show)
        {
            _path = path;
            _duration = duration;
            _show = show;
            _thread = new Thread(Run) { IsBackground = true, Name = "Framelet trim preview" };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        internal void Request(long time)
        {
            Interlocked.Exchange(ref _requested, time);
            _wake.Set();
        }

        /// <summary>
        /// The GIF's pictures for the preview. When all of them would not fit in <see cref="GifPreviewBudget"/>, frames
        /// are kept at even steps, so dragging still shows the picture to within a fraction of a second.
        /// </summary>
        private List<(long Time, BitmapSource Picture)> LoadGif()
        {
            var kept = new List<(long Time, BitmapSource Picture)>();
            var step = -1L;
            var next = 0L;
            foreach (var frame in GifFrames.Read(_path))
            {
                if (_stopped)
                    break;
                if (frame.Time < next && kept.Count > 0)
                    continue;
                var picture = frame.ToBitmap(PreviewWidth);
                if (step < 0)
                {
                    var frameBytes = Math.Max((long)picture.PixelWidth * picture.PixelHeight * 4, 1);
                    step = _duration / Math.Max(GifPreviewBudget / frameBytes, 30);
                }
                kept.Add((frame.Time, picture));
                next = frame.Time + step;
            }
            return kept;
        }

        private void Run()
        {
            Mp4Reader? video = null;
            List<(long Time, BitmapSource Picture)>? gif = null;
            try
            {
                if (_path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
                    gif = LoadGif();
                else
                    video = Mp4Reader.OpenVideo(_path);

                while (!_stopped)
                {
                    _wake.WaitOne();
                    var time = Interlocked.Exchange(ref _requested, -1);
                    if (_stopped || time < 0)
                        continue;
                    var picture = gif is not null
                        ? gif.LastOrDefault(frame => frame.Time <= time).Picture ?? gif.FirstOrDefault().Picture
                        : video!.FrameAt(time)?.ToBitmap(PreviewWidth);
                    _show(time, picture);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
                                           or InvalidDataException or NotSupportedException or FormatException or ArgumentException
                                           or OutOfMemoryException)
            {
                // Without a preview the handles and times still work.
                Trace.WriteLine(ex);
            }
            finally
            {
                video?.Dispose();
            }
        }

        public void Dispose()
        {
            _stopped = true;
            _wake.Set();
        }
    }
}
