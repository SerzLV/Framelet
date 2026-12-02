using System.IO;
using System.Windows;
using System.Windows.Controls;
using Framelet;

internal static partial class Program
{
    private static void HistorySearchIgnoresOrderAndSimilarLetters()
    {
        var now = new DateTime(2026, 12, 2, 18, 0, 0);
        var text = HistoryText.Create("Счёт для Анны\r\nБумага А4   Rēķina Nr. 15\nTotal: EUR 124.50 billing@example.com", "LV");
        bool Find(string query, string name = "Framelet-1.png") => new HistoryQuery(query).Matches(name, name, now, text, now);

        Require(Find("анны счет") && Find("EUR total") && !Find("анны договор"), "Every word must be found, in any order");
        Require(Find("\"для анны\"") && !Find("\"анны для\""), "Quotes keep an exact phrase");
        Require(Find("A4") && Find("А4") && Find("rekina") && Find("СЧЁТ") && Find("бумага rēķina"),
            "Similar Latin and Cyrillic letters, accents and case do not matter");
        Require(Find("invoice total", "Invoice.png") && Find("nvoic", "Invoice.png") && !Find("missing", "Invoice.png"),
            "A name and the recognized text are searched together");
        Require(!new HistoryQuery("счёт").Matches("a.png", "a.png", now, null, now) && new HistoryQuery("a.p").Matches("a.png", "a.png", now, null, now),
            "A screenshot without recognized text is found by name only");
        Require(!new HistoryQuery("  ").IsActive && !new HistoryQuery("\"\"").NeedsText, "Blank queries show the whole history");
        Require(SearchFolding.Fold("Ёж Ņ №") is { Length: 6 } folded && folded == SearchFolding.Fold("еж n №"),
            "Comparison keeps positions in the original text");
    }

    private static void HistorySearchFiltersAndExplainsResults()
    {
        var now = new DateTime(2026, 12, 2, 0, 30, 0);
        var invoice = HistoryText.Create("IBAN LV80 BANK 0000 4351 9500 1 Total: EUR 124.50", "LV");
        var letter = HistoryText.Create("Write to a@example.com", "LV");
        bool Show(HistoryPeriod period, DateTime created) => new HistoryQuery("", period).Matches("a", "a", created, null, now);

        Require(Show(HistoryPeriod.Today, now.Date) && !Show(HistoryPeriod.Today, now.Date.AddSeconds(-1))
            && Show(HistoryPeriod.Week, now.Date.AddDays(-6)) && !Show(HistoryPeriod.Week, now.Date.AddDays(-7))
            && Show(HistoryPeriod.Month, now.Date.AddDays(-29)) && !Show(HistoryPeriod.Month, now.Date.AddDays(-30)),
            "Date filters use whole calendar days");
        ContactKind[] amounts = [ContactKind.Amount, ContactKind.TotalAmount];
        bool Has(HistoryText? text, params ContactKind[][] kinds) => new HistoryQuery("", HistoryPeriod.Any, kinds).Matches("a", "a", now, text, now);
        Require(Has(invoice, amounts) && Has(invoice, amounts, [ContactKind.Iban]) && !Has(invoice, [ContactKind.Email])
            && Has(letter, [ContactKind.Email]) && !Has(letter, amounts) && !Has(null, amounts), "Content filters require every chosen field");
        Require(new HistoryQuery("", HistoryPeriod.Today) is { IsActive: true, NeedsText: false }
            && new HistoryQuery("", HistoryPeriod.Any, [amounts]).NeedsText, "A date filter does not wait for text recognition");

        var text = HistoryText.Create("The quarterly report for the Riga office was sent on Monday", "LV");
        Require(new HistoryQuery("RIGA").Snippet(text) is { Match: "Riga" } snippet && snippet.Before == "…for the "
            && snippet.After.StartsWith(" office", StringComparison.Ordinal), "A result shows the matching words with their surroundings");
        Require(new HistoryQuery("the").Snippet(text) is { Before: "", Match: "The" }
            && new HistoryQuery("absent").Snippet(text) is null && new HistoryQuery("riga").Snippet(null) is null,
            "The start of the text has no ellipsis and a match by name has no snippet");
    }

    private static void HistoryFiltersUpdateTheList(string root)
    {
        var store = new HistoryStore(Path.Combine(root, "history-filters"));
        store.SavePreferences(new Preferences(Hotkeys: false, Language: "en"));
        Require(store.LoadPreferences().BackgroundIndex, "Background recognition is on by default");
        File.WriteAllText(Path.Combine(root, "history-filters", "preferences.json"), """{"Hotkeys":false,"Language":"en"}""");
        Require(store.LoadPreferences().BackgroundIndex, "Older settings keep the default");

        var window = new MainWindow(store, IntPtr.Zero);
        try
        {
            var today = (RadioButton)window.FindName("HistoryToday");
            var email = (CheckBox)window.FindName("HistoryHasEmail");
            var label = (TextBlock)window.FindName("HistoryFilterLabel");
            var reset = (Button)window.FindName("HistoryFilterReset");
            today.IsChecked = true;
            email.IsChecked = true;
            email.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Require(label.Text == "Filters · 2" && reset.IsEnabled, "The button shows how many filters are active");
            reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(label.Text == "Filters" && email.IsChecked == false && today.IsChecked == false && !reset.IsEnabled, "Reset clears every filter");
        }
        finally
        {
            window.Close();
        }
    }
}
