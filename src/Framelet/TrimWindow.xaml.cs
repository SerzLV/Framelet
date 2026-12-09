using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Framelet.Recording;

namespace Framelet;

/// <summary>
/// Cuts the start and end off a recording. The original stays as it is; the shorter copy is saved next to it.
/// </summary>
internal partial class TrimWindow : Window
{
    private const double HandleWidth = 12;
    private static readonly long MinimumLength = TimeSpan.FromMilliseconds(200).Ticks;
    private readonly string _source;
    private readonly long _duration;
    private readonly FramePreview _preview;
    private readonly CancellationTokenSource _cancel = new();
    private long _start;
    private long _end;
    private bool _draggingEnd;
    private bool _dragging;
    private bool _saving;

    internal TrimWindow(string source, TimeSpan duration)
    {
        _source = source;
        _duration = Math.Max(duration.Ticks, MinimumLength);
        _end = _duration;
        InitializeComponent();
        FileName.Text = Path.GetFileName(source);
        _preview = new FramePreview(source, (time, picture) => Dispatcher.InvokeAsync(() =>
        {
            if (picture is not null)
                Preview.Source = picture;
            PreviewTime.Text = Format(time);
        }));
        Loaded += (_, _) =>
        {
            Timeline.Focus();
            Update(showStart: true);
        };
        Closed += (_, _) =>
        {
            _cancel.Cancel();
            _preview.Dispose();
        };
    }

    /// <summary>The saved copy, once the user saved one.</summary>
    internal string? Result { get; private set; }

    internal TimeSpan Start => TimeSpan.FromTicks(_start);
    internal TimeSpan End => TimeSpan.FromTicks(_end);

    /// <summary>Sets the part to keep; for tests and the keyboard.</summary>
    internal void Select(TimeSpan start, TimeSpan end)
    {
        _end = Math.Clamp(end.Ticks, MinimumLength, _duration);
        _start = Math.Clamp(start.Ticks, 0, _end - MinimumLength);
        Update(showStart: true);
    }

    /// <summary>Writes the shorter copy and returns its path.</summary>
    internal async Task<string?> SaveAsync()
    {
        if (_saving)
            return null;
        _saving = true;
        SaveButton.IsEnabled = Timeline.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        StatusText.Text = UiText.Get("TrimSaving");
        var target = VideoEditing.NewPath(_source, "-trimmed", Path.GetExtension(_source));
        var progress = new Progress<double>(value => Progress.Value = value);
        try
        {
            var start = Start;
            var end = End;
            await Task.Run(() => VideoEditing.Trim(_source, target, start, end, progress, _cancel.Token));
            Result = target;
            return target;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
                                       or InvalidDataException or NotSupportedException or FormatException)
        {
            Trace.WriteLine(ex);
            StatusText.Text = UiText.Get("TrimFailed");
            Progress.Visibility = Visibility.Collapsed;
            SaveButton.IsEnabled = Timeline.IsEnabled = true;
            return null;
        }
        finally
        {
            _saving = false;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (await SaveAsync() is not null)
            DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cancel.Cancel();
        if (!_saving)
            DialogResult = false;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        e.Handled = true;
        _cancel.Cancel();
        if (!_saving)
            DialogResult = false;
    }

    private void Timeline_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Timeline.Focus();
        var time = TimeAt(e.GetPosition(Timeline).X);
        // The nearer handle moves; a click between them picks by distance.
        _draggingEnd = Math.Abs(time - _end) < Math.Abs(time - _start) || (time > _end);
        _dragging = Timeline.CaptureMouse();
        Move(time);
        e.Handled = true;
    }

    private void Timeline_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragging)
            Move(TimeAt(e.GetPosition(Timeline).X));
    }

    private void Timeline_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        Timeline.ReleaseMouseCapture();
    }

    private void Timeline_LostMouseCapture(object sender, MouseEventArgs e) => _dragging = false;

    private void Timeline_SizeChanged(object sender, SizeChangedEventArgs e) => Update(showStart: !_draggingEnd);

    private void Timeline_KeyDown(object sender, KeyEventArgs e)
    {
        var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? TimeSpan.FromSeconds(1).Ticks : TimeSpan.FromMilliseconds(100).Ticks;
        switch (e.Key)
        {
            case Key.Left:
                Move((_draggingEnd ? _end : _start) - step);
                break;
            case Key.Right:
                Move((_draggingEnd ? _end : _start) + step);
                break;
            case Key.Home:
                _draggingEnd = false;
                Update(showStart: true);
                break;
            case Key.End:
                _draggingEnd = true;
                Update(showStart: false);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Move(long time)
    {
        if (_draggingEnd)
            _end = Math.Clamp(time, _start + MinimumLength, _duration);
        else
            _start = Math.Clamp(time, 0, _end - MinimumLength);
        Update(showStart: !_draggingEnd);
    }

    private long TimeAt(double x)
    {
        var width = Math.Max(Timeline.ActualWidth - HandleWidth, 1);
        return (long)(Math.Clamp((x - HandleWidth / 2) / width, 0, 1) * _duration);
    }

    private double PositionOf(long time) => time / (double)_duration * Math.Max(Timeline.ActualWidth - HandleWidth, 1);

    private void Update(bool showStart)
    {
        var startX = PositionOf(_start);
        var endX = PositionOf(_end);
        Canvas.SetLeft(StartHandle, startX);
        Canvas.SetLeft(EndHandle, endX);
        Canvas.SetLeft(SelectedRange, startX + HandleWidth / 2);
        SelectedRange.Width = Math.Max(endX - startX, 0);
        var shown = showStart ? _start : _end;
        Canvas.SetLeft(Playhead, PositionOf(shown) + HandleWidth / 2 - 1);
        StartHandle.Opacity = showStart ? 1 : 0.65;
        EndHandle.Opacity = showStart ? 0.65 : 1;
        StartLabel.Text = UiText.Format("TrimStart", Format(_start));
        EndLabel.Text = UiText.Format("TrimEnd", Format(_end));
        LengthLabel.Text = UiText.Format("TrimLength", Format(_end - _start), Format(_duration));
        // The end handle shows the last picture that is kept, just before the cut.
        _preview.Request(showStart ? _start : Math.Max(_end - TimeSpan.FromMilliseconds(40).Ticks, 0));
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
        private readonly string _path;
        private readonly Action<long, BitmapSource?> _show;
        private readonly AutoResetEvent _wake = new(false);
        private readonly Thread _thread;
        private long _requested = -1;
        private volatile bool _stopped;

        internal FramePreview(string path, Action<long, BitmapSource?> show)
        {
            _path = path;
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

        private void Run()
        {
            Mp4Reader? video = null;
            List<(long Time, BitmapSource Picture)>? gif = null;
            try
            {
                if (_path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
                    gif = GifFrames.Read(_path).Select(frame => (frame.Time, frame.ToBitmap(PreviewWidth))).ToList();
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
                                           or InvalidDataException or NotSupportedException or FormatException or ArgumentException)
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
