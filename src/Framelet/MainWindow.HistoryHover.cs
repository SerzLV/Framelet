using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Framelet.Recording;

namespace Framelet;

/// <summary>Plays a recording silently inside its history card while the pointer rests on it.</summary>
public partial class MainWindow
{
    // Long enough that moving the pointer across the list does not start every video on the way.
    private static readonly TimeSpan HoverDelay = TimeSpan.FromMilliseconds(400);
    private const int HoverGifWidth = 420;
    private static readonly long HoverGifLength = TimeSpan.FromSeconds(12).Ticks;
    private DispatcherTimer? _hoverTimer;
    private Button? _hoverTile;
    private HoverPlayback? _hover;

    private void HistoryTile_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        StopHistoryHover();
        if (sender is not Button { DataContext: HistoryCard { Item.IsVideo: true, Selection: HistoryCardSelection.Inactive } } tile)
            return;
        _hoverTile = tile;
        _hoverTimer ??= CreateHoverTimer();
        _hoverTimer.Start();
    }

    private void HistoryTile_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (ReferenceEquals(sender, _hoverTile))
            StopHistoryHover();
    }

    private DispatcherTimer CreateHoverTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = HoverDelay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_hoverTile is { IsMouseOver: true } tile && tile.DataContext is HistoryCard { Item: { IsVideo: true } item })
                _hover = HoverPlayback.Start(tile, item.FilePath);
        };
        return timer;
    }

    /// <summary>Stops the preview, for example when the pointer leaves the card or the list scrolls.</summary>
    private void StopHistoryHover()
    {
        _hoverTimer?.Stop();
        _hoverTile = null;
        _hover?.Stop();
        _hover = null;
    }

    /// <summary>True while a card is playing its recording; for tests.</summary>
    internal bool IsHistoryHoverPlaying => _hover?.IsPlaying == true;

    private sealed class HoverPlayback
    {
        private readonly Panel _host;
        private readonly FrameworkElement _view;
        private readonly CancellationTokenSource _cancel = new();
        private DispatcherTimer? _gifTimer;

        private HoverPlayback(Panel host, FrameworkElement view)
        {
            _host = host;
            _view = view;
        }

        internal bool IsPlaying { get; private set; }

        internal static HoverPlayback? Start(Button tile, string path)
        {
            if (FindFrame(tile)?.Child is not Panel host || !File.Exists(path))
                return null;
            return path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ? StartGif(host, path) : StartMp4(host, path);
        }

        private static HoverPlayback StartMp4(Panel host, string path)
        {
            var media = new MediaElement
            {
                LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close, IsMuted = true, Volume = 0,
                Stretch = Stretch.Uniform, Opacity = 0, IsHitTestVisible = false
            };
            RenderOptions.SetBitmapScalingMode(media, BitmapScalingMode.HighQuality);
            var playback = new HoverPlayback(host, media);
            media.MediaOpened += (_, _) =>
            {
                playback.IsPlaying = true;
                FadeIn(media);
            };
            media.MediaEnded += (_, _) =>
            {
                media.Position = TimeSpan.Zero;
                media.Play();
            };
            // Windows without the media components cannot play here; the still picture stays.
            media.MediaFailed += (_, args) =>
            {
                Trace.WriteLine(args.ErrorException);
                playback.Stop();
            };
            host.Children.Add(media);
            media.Source = new Uri(path);
            media.Play();
            return playback;
        }

        private static HoverPlayback StartGif(Panel host, string path)
        {
            var image = new Image { Stretch = Stretch.Uniform, Opacity = 0, IsHitTestVisible = false };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            var playback = new HoverPlayback(host, image);
            host.Children.Add(image);
            _ = playback.PlayGifAsync(image, path);
            return playback;
        }

        private async Task PlayGifAsync(Image image, string path)
        {
            List<(BitmapSource Picture, TimeSpan Shown)> frames;
            try
            {
                var cancel = _cancel.Token;
                frames = await Task.Run(() =>
                {
                    // Each frame is shrunk as it is decoded, so only small pictures are ever kept.
                    var decoded = GifFrames.Read(path, cancel).TakeWhile(frame => frame.Time < HoverGifLength)
                        .Select(frame => (frame.Time, Picture: frame.ToBitmap(HoverGifWidth))).ToList();
                    return decoded.Select((frame, index) => (frame.Picture,
                        TimeSpan.FromTicks(Math.Max((index + 1 < decoded.Count ? decoded[index + 1].Time : frame.Time + 1_000_000) - frame.Time,
                            200_000)))).ToList();
                }, cancel);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException
                                           or NotSupportedException or FormatException or ArgumentException
                                           or System.Runtime.InteropServices.COMException or OutOfMemoryException)
            {
                Trace.WriteLine(ex);
                return;
            }
            if (_cancel.IsCancellationRequested || frames.Count < 2)
                return;

            var index = 0;
            image.Source = frames[0].Picture;
            IsPlaying = true;
            FadeIn(image);
            _gifTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = frames[0].Shown };
            _gifTimer.Tick += (_, _) =>
            {
                index = (index + 1) % frames.Count;
                image.Source = frames[index].Picture;
                _gifTimer.Interval = frames[index].Shown;
            };
            _gifTimer.Start();
        }

        internal void Stop()
        {
            IsPlaying = false;
            _cancel.Cancel();
            _gifTimer?.Stop();
            if (_view is MediaElement media)
            {
                media.Stop();
                media.Close();
                media.Source = null;
            }
            _host.Children.Remove(_view);
        }

        private static void FadeIn(UIElement element)
            => element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));

        private static Border? FindFrame(DependencyObject parent)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is Border { Name: "ThumbnailFrame" } frame)
                    return frame;
                if (FindFrame(child) is { } found)
                    return found;
            }
            return null;
        }
    }
}
