using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Framelet.Recording;
using Microsoft.Win32;

namespace Framelet;

/// <summary>The Recording tab in Settings: where videos are saved, frame rates, MP4 quality and the pointer highlight.</summary>
public partial class MainWindow
{
    private RecordingQuality SavedRecordingQuality
        => Enum.TryParse<RecordingQuality>(_preferences.RecordingQuality, ignoreCase: true, out var quality) ? quality : RecordingQuality.Standard;

    private void RefreshRecordingSettings()
    {
        RecordingFolderPath.Text = _history.RecordingsFolder;
        ResetRecordingFolderButton.IsEnabled = !string.Equals(_history.RecordingsFolder, _history.DefaultRecordingsFolder,
            StringComparison.OrdinalIgnoreCase);
        var probe = new RecordingOptions(default, RecordingFormat.Mp4, false, false, _preferences.RecordingFps, _preferences.GifFps,
            SavedRecordingQuality);
        Check(Mp4RateOptions, probe.FramesPerSecond.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Check(GifRateOptions, (probe with { Format = RecordingFormat.Gif }).FramesPerSecond.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Check(QualityOptions, SavedRecordingQuality.ToString());
        HighlightPointerSetting.IsChecked = _preferences.HighlightPointer;
        // A full HD screen gives a feel for the size; the encoder keeps close to this rate.
        var bitrate = Mp4Writer.Bitrate(1920, 1080, probe.FramesPerSecond, SavedRecordingQuality);
        RecordingQualityHint.Text = UiText.Format("RecordingQualityHint", Math.Round(bitrate / 8d * 60 / 1_048_576));

        static void Check(Panel options, string tag)
        {
            foreach (var option in options.Children.OfType<ToggleButton>())
                option.IsChecked = Equals(option.Tag, tag);
        }
    }

    private void RecordingSetting_Click(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag as string;
        var group = (sender as RadioButton)?.GroupName;
        var desired = group switch
        {
            "Mp4Rate" when int.TryParse(tag, out var rate) => _preferences with { RecordingFps = rate },
            "GifRate" when int.TryParse(tag, out var rate) => _preferences with { GifFps = rate },
            "Mp4Quality" when Enum.TryParse<RecordingQuality>(tag, out var quality)
                => _preferences with { RecordingQuality = quality == RecordingQuality.Standard ? null : quality.ToString() },
            _ when ReferenceEquals(sender, HighlightPointerSetting) => _preferences with { HighlightPointer = HighlightPointerSetting.IsChecked == true },
            _ => _preferences
        };
        if (desired != _preferences)
            TrySavePreferences(desired);
        RefreshRecordingSettings();
    }

    private async void ChooseRecordingFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = UiText.Get("ChooseStorageFolder"),
            InitialDirectory = Directory.Exists(_history.RecordingsFolder) ? _history.RecordingsFolder : "",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
            await SetRecordingFolderAsync(dialog.FolderName);
    }

    private async void ResetRecordingFolder_Click(object sender, RoutedEventArgs e)
        => await SetRecordingFolderAsync(_history.DefaultRecordingsFolder);

    private async void OpenRecordingFolder_Click(object sender, RoutedEventArgs e) =>
        await RunOperation(() =>
        {
            Directory.CreateDirectory(_history.RecordingsFolder);
            Process.Start(new ProcessStartInfo(_history.RecordingsFolder) { UseShellExecute = true });
            return Task.CompletedTask;
        });

    private Task SetRecordingFolderAsync(string path)
    {
        return RunOperation(async () =>
        {
            if (_recording is not null)
            {
                Report(UiText.Get("RecordingFolderBusy"), true);
                return;
            }
            await EnsureHistoryLoadedAsync();
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (string.Equals(folder, _history.RecordingsFolder, StringComparison.OrdinalIgnoreCase))
                return;

            await Task.Run(() =>
            {
                Directory.CreateDirectory(folder);
                var probe = Path.Combine(folder, $".framelet-{Guid.NewGuid():N}.tmp");
                using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose);
            });

            // Recordings already made stay in history: the folders used before are still listed.
            var listed = (_preferences.RecordingFolders ?? []).Append(_history.RecordingsFolder).Append(folder)
                .Where(value => !string.Equals(value, _history.DefaultRecordingsFolder, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var desired = _preferences with
            {
                RecordingFolder = string.Equals(folder, _history.DefaultRecordingsFolder, StringComparison.OrdinalIgnoreCase) ? null : folder,
                RecordingFolders = listed
            };
            if (!TrySavePreferences(desired))
                return;

            _history.ConfigureStorage(_preferences);
            RefreshRecordingSettings();
            RefreshHistory(await Task.Run(_history.Load));
            Report(UiText.Get("RecordingFolderChanged"));
        });
    }
}
