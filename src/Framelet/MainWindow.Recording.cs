using System.Diagnostics;
using System.Windows;
using Framelet.Recording;
using Drawing = System.Drawing;

namespace Framelet;

public partial class MainWindow
{
    private const int MinimumRecordingSide = 16;
    private RecordingWindow? _recording;

    /// <summary>Starts a recording: choose the area, then the panel asks for the format and sound. Again stops it.</summary>
    private async Task ToggleRecordingAsync()
    {
        if (_recording is { } active)
        {
            await active.ToggleAsync();
            return;
        }
        if (_busy)
            return;

        Drawing.Rectangle? area = null;
        var returnOnCancel = false;
        await RunOperation(async () =>
        {
            CaptureNotice.Dismiss();
            returnOnCancel = IsVisible && WindowState != WindowState.Minimized;
            CloseSettings();
            CloseRename(returnFocus: false);
            Hide();
            try
            {
                await Task.Delay(65);
                Native.DwmFlush();
                area = (await SelectRegionAsync(CaptureMode.Recording))?.Snapshot.Bounds;
            }
            catch
            {
                ShowWorkspace();
                throw;
            }
        }, capturing: true);

        if (area is not { } bounds)
        {
            ReportCaptureCanceled(returnOnCancel);
            return;
        }
        if (bounds.Width < MinimumRecordingSide || bounds.Height < MinimumRecordingSide)
        {
            ReportRecording("RecordAreaTooSmall", bounds, returnOnCancel, error: true);
            return;
        }

        var format = _preferences.RecordingFormat == "gif" ? RecordingFormat.Gif : RecordingFormat.Mp4;
        var shortcut = _registered.ContainsKey(RecordShortcutId) ? CaptureGesture(RecordShortcutId).Display() : null;
        var window = new RecordingWindow(bounds, format, _preferences.RecordMicrophone, _preferences.RecordSystemAudio,
            _history.RecordingsFolder, shortcut, RememberRecordingChoice, RecordingSettings(bounds));
        _recording = window;
        RecordingResult? result;
        try
        {
            result = await window.RunAsync();
        }
        catch (UserFacingException ex)
        {
            Trace.WriteLine(ex);
            ReportRecording(ex.ResourceKey, bounds, returnOnCancel, error: true);
            return;
        }
        finally
        {
            _recording = null;
        }

        if (result is not null)
        {
            Report(UiText.Format("RecordSavedAs", Path.GetFileName(result.Path)));
            RecordingResultWindow.Show(result, bounds);
            if (result.Track is { } track)
                await Task.Run(() => _history.SaveTrack(result.Path, track));
            await AddRecordingToHistoryAsync(result.Path);
        }
        else
            ReportRecording(window.Discarded ? "RecordDiscarded" : "CaptureCanceled", bounds, returnOnCancel);
    }

    private async Task AddRecordingToHistoryAsync(string path)
    {
        try
        {
            await EnsureHistoryLoadedAsync();
            if (await Task.Run(() => _history.ReadRecording(path)) is { } item)
                AddRecent(item);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
        }
    }

    private void ReportRecording(string key, Drawing.Rectangle area, bool showWorkspace, bool error = false)
    {
        var message = UiText.Get(key);
        Report(message, error);
        if (showWorkspace)
            ShowWorkspace();
        else
            CaptureNotice.Show(message, area);
    }

    /// <summary>The frame rates, quality and pointer highlight chosen in Settings.</summary>
    private RecordingOptions RecordingSettings(Drawing.Rectangle bounds) => new(bounds, RecordingFormat.Mp4,
        _preferences.RecordMicrophone, _preferences.RecordSystemAudio, _preferences.RecordingFps, _preferences.GifFps,
        Enum.TryParse<RecordingQuality>(_preferences.RecordingQuality, ignoreCase: true, out var quality) ? quality : RecordingQuality.Standard,
        _preferences.HighlightPointer);

    private void RememberRecordingChoice(RecordingFormat format, bool microphone, bool speakers)
        => TrySavePreferences(_preferences with
        {
            RecordingFormat = format == RecordingFormat.Gif ? "gif" : "mp4",
            RecordMicrophone = microphone,
            RecordSystemAudio = speakers
        });
}
