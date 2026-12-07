using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace Framelet;

public partial class MainWindow
{
    private enum UpdateState { Idle, Checking, Latest, Available, Failed }

    private readonly DispatcherTimer _updateTimer = new() { Interval = UpdateCheck.FirstDelay };
    private UpdateState _updateState;
    private Version? _availableUpdate;
    private bool _checkingUpdates;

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

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_checkingUpdates)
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
        var available = _updateState == UpdateState.Available && _availableUpdate is not null;
        UpdateBadge.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        UpdateSetting.IsChecked = _preferences.CheckUpdates;
        UpdateStatus.Text = _updateState switch
        {
            UpdateState.Checking => UiText.Get("UpdateChecking"),
            UpdateState.Latest => UiText.Get("UpdateLatest"),
            UpdateState.Available when available => UiText.Format("UpdateAvailable", _availableUpdate!.ToString(3)),
            UpdateState.Failed => UiText.Get("UpdateFailed"),
            _ => ""
        };
        UpdateStatus.Visibility = UpdateStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateStatus.Foreground = (System.Windows.Media.Brush)FindResource(available ? "Accent" : "Muted");
        UpdateAction.Content = UiText.Get(available ? "UpdateOpenRelease" : "UpdateCheckNow");
        UpdateAction.IsEnabled = _updateState != UpdateState.Checking;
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
        if (_updateState != UpdateState.Available)
        {
            await CheckForUpdatesAsync(manual: true);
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
}
