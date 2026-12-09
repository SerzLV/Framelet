using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace Framelet;

public partial class MainWindow
{
    private enum UpdateState { Idle, Checking, Latest, Available, Installing, Failed, InstallFailed }

    private readonly DispatcherTimer _updateTimer = new() { Interval = UpdateCheck.FirstDelay };
    private UpdateState _updateState;
    private UpdatePackage? _availableUpdate;
    private bool _checkingUpdates;
    private double _updateProgress;

    private void InitializeUpdates()
    {
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = UpdateCheck.Interval;
            await CheckForUpdatesAsync(manual: false);
        };
        RefreshUpdateStatus();
    }

    private void ScheduleUpdateChecks()
    {
        _updateTimer.Stop();
        if (_preferences.CheckUpdates)
            _updateTimer.Start();
    }

    /// <summary>True when the update can replace this EXE; otherwise the release page is opened.</summary>
    private bool CanInstallUpdate => _availableUpdate is { CanInstall: true } && UpdateInstaller.InstallableExecutable is not null;

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_checkingUpdates || _updateState == UpdateState.Installing)
            return;

        _checkingUpdates = true;
        var previous = _updateState;
        if (manual)
            SetUpdateState(UpdateState.Checking);
        try
        {
            _availableUpdate = await UpdateCheck.FindNewerAsync();
            SetUpdateState(_availableUpdate is null ? UpdateState.Latest : UpdateState.Available);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
            or InvalidDataException or IOException)
        {
            Trace.WriteLine(ex);
            // A failed background check keeps what the last successful one found.
            SetUpdateState(manual ? UpdateState.Failed : previous);
        }
        finally
        {
            _checkingUpdates = false;
        }
    }

    private void SetUpdateState(UpdateState state)
    {
        _updateState = state;
        RefreshUpdateStatus();
    }

    private void RefreshUpdateStatus()
    {
        var available = _updateState is UpdateState.Available or UpdateState.Installing or UpdateState.InstallFailed
                        && _availableUpdate is not null;
        UpdateBadge.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        UpdateSetting.IsChecked = _preferences.CheckUpdates;
        var version = _availableUpdate?.Version.ToString(3) ?? "";
        UpdateStatus.Text = _updateState switch
        {
            UpdateState.Checking => UiText.Get("UpdateChecking"),
            UpdateState.Latest => UiText.Get("UpdateLatest"),
            UpdateState.Available when available => UiText.Format(CanInstallUpdate ? "UpdateReady" : "UpdateAvailable", version),
            UpdateState.Installing => UiText.Format("UpdateDownloading", version, (int)(_updateProgress * 100)),
            UpdateState.InstallFailed => UiText.Get("UpdateInstallFailed"),
            UpdateState.Failed => UiText.Get("UpdateFailed"),
            _ => ""
        };
        UpdateStatus.Visibility = UpdateStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateStatus.Foreground = (System.Windows.Media.Brush)FindResource(
            _updateState == UpdateState.InstallFailed ? "Muted" : available ? "Accent" : "Muted");
        UpdateAction.Content = UiText.Get(!available ? "UpdateCheckNow"
            : CanInstallUpdate && _updateState != UpdateState.InstallFailed ? "UpdateInstall" : "UpdateOpenRelease");
        UpdateAction.IsEnabled = _updateState is not (UpdateState.Checking or UpdateState.Installing);
    }

    private void UpdateSetting_Click(object sender, RoutedEventArgs e)
    {
        var enabled = UpdateSetting.IsChecked == true;
        if (TrySavePreferences(_preferences with { CheckUpdates = enabled }))
        {
            _updateTimer.Interval = UpdateCheck.FirstDelay;
            ScheduleUpdateChecks();
        }
        RefreshUpdateStatus();
    }

    private async void UpdateAction_Click(object sender, RoutedEventArgs e)
    {
        if (_updateState is not (UpdateState.Available or UpdateState.InstallFailed))
        {
            await CheckForUpdatesAsync(manual: true);
            return;
        }
        if (_updateState == UpdateState.Available && CanInstallUpdate)
        {
            await InstallUpdateAsync();
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(UpdateCheck.ReleasesPage) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Trace.WriteLine(ex);
            Report(UiText.Get("UpdateOpenFailed"), true);
        }
    }

    /// <summary>Downloads and checks the new EXE, then closes Framelet so the new version starts in its place.</summary>
    private async Task InstallUpdateAsync()
    {
        if (_availableUpdate is not { } package || UpdateInstaller.InstallableExecutable is not { } executable)
            return;

        _updateProgress = 0;
        SetUpdateState(UpdateState.Installing);
        var progress = new Progress<double>(value =>
        {
            if ((int)(value * 100) == (int)(_updateProgress * 100))
                return;
            _updateProgress = value;
            RefreshUpdateStatus();
        });
        string? download = null;
        try
        {
            download = await UpdateInstaller.DownloadAsync(package, executable, progress, CancellationToken.None);
            // The same care as quitting from the tray: a recording is saved and unsaved edits are asked about.
            if (_recording is { } recording)
                await recording.FinishAsync();
            if (!await SaveBeforeLeavingAsync())
            {
                File.Delete(download);
                SetUpdateState(UpdateState.Available);
                return;
            }

            UpdateInstaller.Replace(executable, download);
            download = null;
            try
            {
                UpdateInstaller.Start(executable, tray: !IsVisible);
            }
            catch
            {
                UpdateInstaller.Restore(executable);
                throw;
            }
            _quitting = true;
            Close();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException
                                       or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Trace.WriteLine(ex);
            if (download is not null)
                UpdateInstaller.RemoveLeftovers(executable);
            SetUpdateState(UpdateState.InstallFailed);
            Report(UiText.Get("UpdateInstallFailed"), true);
        }
    }

    /// <summary>Says which version just started after an update.</summary>
    internal void ReportUpdated()
    {
        var message = UiText.Format("UpdateInstalled", UpdateCheck.Current.ToString(3));
        Report(message);
        if (!IsVisible)
            CaptureNotice.Show(message);
    }
}
