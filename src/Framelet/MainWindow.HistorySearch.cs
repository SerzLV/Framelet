using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Framelet;

public partial class MainWindow
{
    private static readonly TimeSpan IndexStartIdle = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IndexContinueIdle = TimeSpan.FromSeconds(3);
    private readonly DispatcherTimer _backgroundIndexTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private HistoryQuery _historyQuery = new("");
    private bool _indexingInBackground;

    private void InitializeHistorySearch()
    {
        _backgroundIndexTimer.Tick += (_, _) => StartBackgroundIndex();
        _backgroundIndexTimer.Start();
        UpdateHistoryFilterLabel();
        InitializeHistoryTabs();
    }

    private void FocusHistorySearch()
    {
        HistorySearch.Focus();
        HistorySearch.SelectAll();
    }

    private HistoryQuery ReadHistoryQuery()
    {
        var period = HistoryToday.IsChecked == true ? HistoryPeriod.Today
            : HistoryWeek.IsChecked == true ? HistoryPeriod.Week
            : HistoryMonth.IsChecked == true ? HistoryPeriod.Month : HistoryPeriod.Any;
        var kinds = new List<ContactKind[]>();
        if (_historyTab == HistoryTab.Videos)
            return new HistoryQuery(HistorySearch.Text, period, kinds);
        if (HistoryHasAmount.IsChecked == true)
            kinds.Add([ContactKind.Amount, ContactKind.TotalAmount]);
        if (HistoryHasIban.IsChecked == true)
            kinds.Add([ContactKind.Iban]);
        if (HistoryHasEmail.IsChecked == true)
            kinds.Add([ContactKind.Email]);
        return new HistoryQuery(HistorySearch.Text, period, kinds);
    }

    private void OpenHistoryFilters_Click(object sender, RoutedEventArgs e) => HistoryFilters.IsOpen = true;

    private void HistoryFilter_Click(object sender, RoutedEventArgs e)
    {
        UpdateHistoryFilterLabel();
        FilterHistory();
        UpdateHistoryIndex();
    }

    private void ResetHistoryFilters_Click(object sender, RoutedEventArgs e)
    {
        HistoryAnyDate.IsChecked = true;
        HistoryHasAmount.IsChecked = HistoryHasIban.IsChecked = HistoryHasEmail.IsChecked = false;
        HistoryFilter_Click(sender, e);
    }

    private void UpdateHistoryFilterLabel()
    {
        var count = new[] { HistoryHasAmount, HistoryHasIban, HistoryHasEmail }.Count(choice => choice.IsChecked == true)
            + (HistoryAnyDate.IsChecked == true ? 0 : 1);
        HistoryFilterLabel.Text = count == 0 ? UiText.Get("HistoryFilters") : UiText.Format("HistoryFiltersCount", count);
        HistoryFilterLabel.SetResourceReference(TextBlock.ForegroundProperty, count == 0 ? "Text" : "Accent");
        HistoryFilterReset.IsEnabled = count > 0;
    }

    private SearchSnippet? HistorySnippet(HistoryItem item) =>
        _historyQuery.NeedsText && !item.IsVideo ? _historyQuery.Snippet(_historyText.GetValueOrDefault(item)) : null;

    private async void StartBackgroundIndex()
    {
        if (!CanIndexInBackground(IndexStartIdle) || _busy || _historyIndexRequest is not null || _historyIndexUnavailable)
            return;

        await EnsureHistoryLoadedAsync();
        if (_historyIndexRequest is not null || _historyText.Count >= _historyImageCount)
            return;
        _indexingInBackground = true;
        try
        {
            await IndexHistoryTextAsync();
        }
        finally
        {
            _indexingInBackground = false;
        }
        // The recognition engine is large, so it does not stay loaded in the tray.
        if (!IsVisible && _historyIndexRequest is null && !_busy)
            OcrService.ReleaseIdleEngine();
    }

    private bool CanIndexInBackground(TimeSpan idle) => !_quitting && _preferences.BackgroundIndex && _preferences.KeepHistory
        && SystemParameters.PowerLineStatus != PowerLineStatus.Offline && Native.IdleTime() >= idle;
}
