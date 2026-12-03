using System.IO;
using System.Windows;
using System.Windows.Controls;
using Framelet;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static void DisplaysMatchWindows()
    {
        var displays = Displays.All;
        var primary = Displays.Primary;
        Require(displays.Count > 0 && displays.Count(display => display.Primary) == 1 && primary.Bounds.Contains(Drawing.Point.Empty),
            "Windows reports every monitor and exactly one primary monitor at the origin");
        Require(displays.All(display => display.Bounds.Contains(display.WorkingArea)) && displays.Aggregate(
                Drawing.Rectangle.Empty, (union, display) => union.IsEmpty ? display.Bounds : Drawing.Rectangle.Union(union, display.Bounds)) == Displays.VirtualScreen,
            "Working areas fit their monitors and the monitors make up the virtual screen");
        var far = new Drawing.Point(Displays.VirtualScreen.Right + 5000, 10);
        Require(Displays.FromPoint(Displays.Cursor).Bounds.Contains(Displays.Cursor) && displays.Contains(Displays.FromPoint(far))
            && Displays.FromRectangle(new Drawing.Rectangle(far, new Drawing.Size(20, 20))) == Displays.FromPoint(far),
            "A point or rectangle beyond every monitor uses the nearest one");
    }

    private static void OldUnpackedCopiesAreRemoved(string root)
    {
        var copies = Directory.CreateDirectory(Path.Combine(root, ".net", "framelet")).FullName;
        string Copy(string name, DateTime written)
        {
            var directory = Directory.CreateDirectory(Path.Combine(copies, name)).FullName;
            File.WriteAllText(Path.Combine(directory, "Framelet.dll"), name);
            Directory.SetLastWriteTimeUtc(directory, written);
            return directory;
        }
        var now = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        var current = Copy("current", now.AddDays(-1));
        var old = Copy("old", now.AddDays(-9));
        var unpacking = Copy("unpacking", now.AddMinutes(-2));
        var running = Copy("running", now.AddDays(-3));
        using (File.Open(Path.Combine(running, "Framelet.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Require(BundleCleanup.RemoveOldCopies(current, now) == 1 && !Directory.Exists(old) && Directory.Exists(current)
                && Directory.Exists(unpacking) && Directory.Exists(running), "Only old copies that no running version uses are removed");
        }
        Require(BundleCleanup.RemoveOldCopies(current, now) == 1 && !Directory.Exists(running),
            "A copy is removed once its version has closed");
        var outside = Directory.CreateDirectory(Path.Combine(root, "bin", "other")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "bin", "release"));
        Require(BundleCleanup.RemoveOldCopies(Path.Combine(root, "bin", "release"), now) == 0 && Directory.Exists(outside),
            "Nothing is removed outside the folder the single-file host unpacks into");
    }

    private static void TrayMenuUsesTheAppStyle()
    {
        var menu = new TrayMenu();
        var called = 0;
        menu.AddCommand("CaptureQuickClipboard", "Crop", () => called++);
        menu.AddCommand("TrayExit", "Power", () => { });
        menu.SetShortcut("CaptureQuickClipboard", "PrtSc");
        var item = menu.Items.OfType<MenuItem>().First(entry => entry.IsHitTestVisible);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var texts = LogicalDescendants((DependencyObject)item.Header).OfType<TextBlock>().Select(block => block.Text).ToArray();
        Require(called == 1 && texts.Contains(UiText.Get("CaptureQuickClipboard")) && texts.Contains("PrtSc")
            && menu.Items.OfType<MenuItem>().Count(entry => entry.IsHitTestVisible) == 2, "Tray commands run and show their shortcuts");
        UiText.Apply("ru");
        menu.UpdateLanguage();
        texts = LogicalDescendants((DependencyObject)item.Header).OfType<TextBlock>().Select(block => block.Text).ToArray();
        UiText.Apply("en");
        Require(texts.Contains("Скопировать область"), "The tray menu follows the interface language");
    }
}
