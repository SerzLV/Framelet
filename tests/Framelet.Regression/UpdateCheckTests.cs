using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Framelet;

internal static partial class Program
{
    private static void UpdatesCompareReleaseVersions(string root)
    {
        static Version? Newer(string json, string current) => UpdateCheck.Newer(Encoding.UTF8.GetBytes(json), Version.Parse(current));

        Require(Newer("""{"tag_name":"v1.3.4","draft":false,"prerelease":false}""", "1.3.3") == new Version(1, 3, 4),
            "A newer release tag is reported as an update");
        Require(Newer("""{"tag_name":"v1.4"}""", "1.3.3") == new Version(1, 4, 0),
            "A two-part tag is read as a full version");
        Require(Newer("""{"tag_name":"v1.10.0"}""", "1.9.9") == new Version(1, 10, 0),
            "Versions are compared as numbers, not text");
        Require(Newer("""{"tag_name":"v1.3.3"}""", "1.3.3.0") is null,
            "The same version is not an update, even with a fourth part");
        Require(Newer("""{"tag_name":"v1.3.2"}""", "1.3.3") is null,
            "An older release is not an update");
        Require(Newer("""{"tag_name":"v2.0.0","prerelease":true}""", "1.3.3") is null
            && Newer("""{"tag_name":"v2.0.0","draft":true}""", "1.3.3") is null,
            "Drafts and pre-releases are ignored");
        Require(Newer("""{"tag_name":"v2.0.0-beta"}""", "1.3.3") is null
            && Newer("""{"tag_name":"nightly"}""", "1.3.3") is null
            && Newer("""{"tag_name":2}""", "1.3.3") is null
            && Newer("""{"name":"v2.0.0"}""", "1.3.3") is null
            && Newer("""[]""", "1.3.3") is null,
            "Tags that are not plain versions are ignored");

        var malformed = false;
        try
        {
            Newer("<html>rate limited</html>", "1.3.3");
        }
        catch (JsonException)
        {
            malformed = true;
        }
        Require(malformed, "A reply that is not JSON is reported as a failed check");

        Require(UpdateCheck.Current.Major >= 1 && UpdateCheck.Current.Build >= 0,
            "The running version is read from the assembly");

        var data = Directory.CreateDirectory(Path.Combine(root, "UpdatePreferences")).FullName;
        File.WriteAllText(Path.Combine(data, "preferences.json"), """{"Hotkeys":true}""");
        var store = new HistoryStore(data);
        Require(store.LoadPreferences().CheckUpdates, "Update checks are on for existing settings");
        store.SavePreferences(store.LoadPreferences() with { CheckUpdates = false });
        Require(!new HistoryStore(data).LoadPreferences().CheckUpdates, "Turning update checks off is remembered");
    }

    private static void UpdateSettingsCanBeTurnedOff(string root)
    {
        var store = new HistoryStore(Path.Combine(root, "update-settings"));
        store.SavePreferences(new Preferences(Hotkeys: false, Language: "en"));
        var window = new MainWindow(store, IntPtr.Zero);
        try
        {
            var setting = (CheckBox)window.FindName("UpdateSetting");
            var action = (Button)window.FindName("UpdateAction");
            var status = (TextBlock)window.FindName("UpdateStatus");
            var badge = (FrameworkElement)window.FindName("UpdateBadge");
            Require(setting.IsChecked == true && (string)action.Content == "Check now" && action.IsEnabled
                && status.Visibility == Visibility.Collapsed && badge.Visibility == Visibility.Collapsed,
                "Settings offer an update check without showing a result before one has run");

            setting.IsChecked = false;
            setting.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Require(!store.LoadPreferences().CheckUpdates && setting.IsChecked == false,
                "Unticking the update check saves the choice");
        }
        finally
        {
            window.Close();
        }
    }
}
