using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Framelet;

internal enum HistoryTab { All, Images, Videos }

public partial class MainWindow
{
    /// <summary>Recordings have no recognized text, so search finds them by name only.</summary>
    private static readonly HistoryText RecordingText = new("", "", new HashSet<ContactKind>());
    private HistoryTab _historyTab;
    private int _historyImageCount;

    private void InitializeHistoryTabs()
    {
        _historyTab = Enum.TryParse<HistoryTab>(_preferences.HistoryTab, out var tab) && Enum.IsDefined(tab) ? tab : HistoryTab.All;
        HistoryAllTab.IsChecked = _historyTab == HistoryTab.All;
        HistoryImagesTab.IsChecked = _historyTab == HistoryTab.Images;
        HistoryVideosTab.IsChecked = _historyTab == HistoryTab.Videos;
        UpdateHistoryTabControls();
    }

    private void HistoryTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string name } || !Enum.TryParse<HistoryTab>(name, out var tab) || tab == _historyTab)
            return;

        _historyTab = tab;
        TrySavePreferences(_preferences with { HistoryTab = tab == HistoryTab.All ? null : tab.ToString() });
        UpdateHistoryTabControls();
        FilterHistory();
        UpdateHistoryIndex();
    }

    private void UpdateHistoryTabControls()
    {
        var videos = _historyTab == HistoryTab.Videos;
        HistoryHasAmount.IsEnabled = HistoryHasIban.IsEnabled = HistoryHasEmail.IsEnabled = !videos;
        var hint = videos ? "Ui.HistorySearchNames" : "Ui.HistorySearch";
        HistorySearchHint.SetResourceReference(TextBlock.TextProperty, hint);
        HistorySearch.SetResourceReference(AutomationProperties.NameProperty, hint);
    }

    private bool InHistoryTab(HistoryItem item) => _historyTab switch
    {
        HistoryTab.Images => !item.IsVideo,
        HistoryTab.Videos => item.IsVideo,
        _ => true
    };

    /// <summary>Recordings are found by name, so the text index only matters for screenshots.</summary>
    private bool HistoryNeedsText => _historyQuery.NeedsText && _historyTab != HistoryTab.Videos;

    private HistoryText? SearchText(HistoryItem item) => item.IsVideo ? RecordingText : _historyText.GetValueOrDefault(item);
}
