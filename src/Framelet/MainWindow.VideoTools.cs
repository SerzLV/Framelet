using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Framelet.Recording;

namespace Framelet;

/// <summary>History actions for recordings: trim a copy and turn an MP4 into a GIF.</summary>
public partial class MainWindow
{
    private readonly HashSet<string> _convertingVideos = new(StringComparer.OrdinalIgnoreCase);
    // Conversions stop when Framelet closes, and closing waits for them so no unfinished ".part" file stays behind.
    private readonly CancellationTokenSource _videoJobs = new();
    private readonly List<Task> _runningVideoJobs = [];

    private async void TrimHistory_Click(object sender, RoutedEventArgs e)
    {
        StopHistoryHover();
        if (sender is not MenuItem { DataContext: HistoryCard { Item: { IsVideo: true } video } })
            return;
        if (!File.Exists(video.FilePath))
        {
            Report(UiText.Get("RecordOpenFailed"), true);
            return;
        }

        var track = await Task.Run(() => _history.LoadTrack(video.FilePath));
        var window = new TrimWindow(video.FilePath, video.Duration, track, video.Width, video.Height) { Owner = this };
        if (window.ShowDialog() == true && window.Result is { } trimmed)
        {
            if (window.SavedTrack is { } saved)
                await Task.Run(() => _history.SaveTrack(trimmed, saved));
            await AddRecordingToHistoryAsync(trimmed);
            Report(UiText.Format("TrimSaved", Path.GetFileName(trimmed)));
        }
    }

    private async void SaveHistoryAsGif_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: HistoryCard { Item: { IsMp4: true } video } })
            await SaveAsGifAsync(video.FilePath);
    }

    /// <summary>Writes a GIF next to the MP4, showing progress in the status bar. Captures keep working meanwhile.</summary>
    internal async Task<string?> SaveAsGifAsync(string source)
    {
        if (!_convertingVideos.Add(source))
            return null;
        var target = VideoEditing.NewPath(source, "", ".gif");
        var name = Path.GetFileName(target);
        var shown = -1;
        var progress = new Progress<double>(value =>
        {
            var percent = (int)(value * 100);
            if (percent == shown)
                return;
            shown = percent;
            Report(UiText.Format("GifConverting", name, percent));
        });
        try
        {
            Report(UiText.Format("GifConverting", name, 0));
            var rate = new RecordingOptions(default, RecordingFormat.Gif, false, false, GifFramesPerSecond: _preferences.GifFps).FramesPerSecond;
            var job = Task.Run(() => VideoEditing.Mp4ToGif(source, target, rate, progress, _videoJobs.Token));
            _runningVideoJobs.Add(job);
            try
            {
                await job;
            }
            finally
            {
                _runningVideoJobs.Remove(job);
            }
            await AddRecordingToHistoryAsync(target);
            var size = new FileInfo(target).Length;
            Report(UiText.Format("GifSaved", name, UiText.Format("RecordSizeMegabytes", size / 1_048_576d)));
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
            Report(UiText.Get("GifConvertFailed"), true);
            return null;
        }
        finally
        {
            _convertingVideos.Remove(source);
        }
    }

    /// <summary>Stops running conversions and gives them a moment to remove their unfinished files.</summary>
    private void StopVideoJobs()
    {
        _videoJobs.Cancel();
        try
        {
            Task.WaitAll([.. _runningVideoJobs], TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
            // They were cancelled or failed; either way they have cleaned up after themselves.
        }
    }
}
