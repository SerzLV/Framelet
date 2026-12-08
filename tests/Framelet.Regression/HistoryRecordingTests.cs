using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Framelet;
using Framelet.Recording;

internal static partial class Program
{
    private static (string Mp4, string Gif) WriteSampleRecordings(string folder)
    {
        Directory.CreateDirectory(folder);
        var mp4 = Path.Combine(folder, "Framelet-clip.mp4");
        const int width = 160, height = 120, fps = 30;
        var frame = new byte[width * 4 * height];
        Array.Fill(frame, (byte)180);
        using (var writer = new Mp4Writer(mp4, width, height, fps, audio: false))
        {
            for (var index = 0; index < 45; index++)
                writer.WriteFrame(frame, width * 4, index * 10_000_000L / fps);
            writer.Finish();
        }

        var gif = Path.Combine(folder, "Framelet-loop.gif");
        const int gifWidth = 80, gifHeight = 60;
        var first = new byte[gifWidth * 4 * gifHeight];
        var second = new byte[first.Length];
        Array.Fill(first, (byte)255);
        Array.Fill(second, (byte)40);
        using (var writer = new GifWriter(File.Create(gif), gifWidth, gifHeight))
        {
            writer.AddFrame(first, gifWidth * 4, 0);
            writer.AddFrame(second, gifWidth * 4, 10_000_000);
            writer.Finish(20_000_000);
        }
        return (mp4, gif);
    }

    private static void RecordingStartsWithThePicture()
    {
        static bool Blank(ReadOnlySpan<byte> pixels)
        {
            foreach (var value in pixels)
                if (value != 0)
                    return false;
            return true;
        }

        using var grabber = new FrameGrabber(new System.Drawing.Rectangle(0, 0, 320, 200));
        var first = Blank(grabber.Grab(cursor: false));
        Thread.Sleep(50);
        var second = Blank(grabber.Grab(cursor: false));
        // Desktop duplication hands out a black surface until the desktop is presented once.
        Require(second || !first, "The first frame of a recording shows the screen, not a black picture");
    }

    private static void HistoryListsRecordings(string root)
    {
        var data = Path.Combine(root, "history-recordings");
        var store = new HistoryStore(data);
        Require(store.RecordingsFolder == Path.Combine(data, "Recordings"), "Tests keep recordings inside their own data folder");
        var (mp4, gif) = WriteSampleRecordings(store.RecordingsFolder);
        File.WriteAllBytes(Path.Combine(store.RecordingsFolder, "unfinished.mp4.part"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(store.RecordingsFolder, "broken.gif"), [1, 2, 3]);

        var videos = store.Load().Where(item => item.IsVideo).ToArray();
        Require(videos.Length == 2, $"History lists finished MP4 and GIF recordings and skips broken ones ({videos.Length})");
        var clip = videos.Single(item => item.FilePath == mp4);
        var loop = videos.Single(item => item.FilePath == gif);
        Require(clip is { Kind: HistoryKind.Video, Width: 160, Height: 120 } && Math.Abs(clip.Duration.TotalSeconds - 1.5) < 0.15
            && clip.Size == new FileInfo(mp4).Length, $"An MP4 shows its size and length ({clip.Width}×{clip.Height}, {clip.Duration})");
        Require(loop is { Width: 80, Height: 60 } && Math.Abs(loop.Duration.TotalSeconds - 2) < 0.05,
            $"A GIF shows its size and length ({loop.Duration})");
        Require(clip.Dimensions == "MP4 · 0:01" && loop.Dimensions == "GIF · 0:02" && clip.DisplayName == "Framelet-clip.mp4",
            $"Video cards show the format and length ({clip.Dimensions}, {loop.Dimensions})");

        var thumbnail = HistoryStore.ReadThumbnail(clip);
        var gifThumbnail = HistoryStore.ReadThumbnail(loop);
        Require(thumbnail.PixelWidth > 0 && Math.Abs(thumbnail.PixelWidth * 3 - thumbnail.PixelHeight * 4) <= 4
            && gifThumbnail.PixelWidth > 0 && Math.Abs(gifThumbnail.PixelWidth * 3 - gifThumbnail.PixelHeight * 4) <= 4,
            $"Video thumbnails keep their proportions ({thumbnail.PixelWidth}×{thumbnail.PixelHeight}, {gifThumbnail.PixelWidth}×{gifThumbnail.PixelHeight})");

        Require(File.Exists(Path.Combine(data, "RecordingIndex.json")), "Recording details are cached");
        var reloaded = new HistoryStore(data).Load().Where(item => item.IsVideo).ToArray();
        Require(reloaded.Length == 2 && reloaded.Single(item => item.FilePath == mp4).Duration == clip.Duration,
            "Cached details match after a restart");

        var (renamed, error) = store.Rename(clip, "demo recording");
        Require(error is null && renamed is { IsVideo: true } && renamed.FilePath == Path.Combine(store.RecordingsFolder, "demo recording.mp4")
            && File.Exists(renamed.FilePath) && !File.Exists(mp4), "Renaming a recording keeps its extension");
        Require(store.ReadRecording(renamed!.FilePath) is { Width: 160 }, "A saved recording can be added to history right away");

        var cutoff = DateTime.UtcNow.AddSeconds(1);
        foreach (var path in Directory.GetFiles(store.RecordingsFolder))
            File.SetCreationTimeUtc(path, cutoff.AddMinutes(-1));
        store.ForgetHistory(cutoff);
        Require(!store.Load().Any(item => item.IsVideo) && File.Exists(renamed.FilePath) && File.Exists(gif),
            "Clearing history hides older recordings and keeps their files");
    }

    private static void HistoryTabsFilterKinds(string root)
    {
        var data = Path.Combine(root, "history-tabs");
        var store = new HistoryStore(data);
        store.SavePreferences(new Preferences(Hotkeys: false, Language: "en"));
        var image = new WriteableBitmap(40, 30, 96, 96, PixelFormats.Bgr32, null);
        image.Freeze();
        Directory.CreateDirectory(store.DefaultFolder);
        store.Put(Path.Combine(store.DefaultFolder, "invoice.png"), image);
        store.Put(Path.Combine(store.DefaultFolder, "notes.png"), image);
        WriteSampleRecordings(store.RecordingsFolder);
        var items = store.Load();
        Require(items.Count == 4, $"History holds screenshots and recordings together ({items.Count})");

        var refresh = typeof(MainWindow).GetMethod("RefreshHistory", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var window = new MainWindow(store, IntPtr.Zero);
        try
        {
            refresh.Invoke(window, [items]);
            var count = (TextBlock)window.FindName("HistoryCount");
            var all = (RadioButton)window.FindName("HistoryAllTab");
            var images = (RadioButton)window.FindName("HistoryImagesTab");
            var videos = (RadioButton)window.FindName("HistoryVideosTab");
            var search = (TextBox)window.FindName("HistorySearch");
            var hint = (TextBlock)window.FindName("HistorySearchHint");
            var amount = (CheckBox)window.FindName("HistoryHasAmount");
            var empty = (TextBlock)window.FindName("EmptyTitle");
            void Choose(RadioButton tab)
            {
                tab.IsChecked = true;
                tab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }

            Require(all.IsChecked == true && count.Text == "4", $"All is the first tab and lists everything ({count.Text})");
            Choose(images);
            Require(count.Text == "2", $"Screenshots lists only images ({count.Text})");
            Choose(videos);
            Require(count.Text == "2" && hint.Text == "Search by name" && !amount.IsEnabled,
                $"Videos lists recordings, searched by name without field filters ({count.Text}, {hint.Text})");
            Require(store.LoadPreferences().HistoryTab == "Videos", "The chosen tab is remembered");

            search.Text = "loop";
            Require(count.Text == "1 / 2", $"A recording is found by its name ({count.Text})");
            search.Text = "invoice";
            Require(count.Text == "0 / 2" && empty.Text == "Nothing found", $"The Videos tab never shows screenshots ({count.Text}, {empty.Text})");
            search.Text = "";

            Choose(all);
            amount.IsChecked = true;
            amount.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var filtered = (IReadOnlyList<HistoryItem>)typeof(MainWindow)
                .GetField("_filteredHistory", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            Require(amount.IsEnabled && !filtered.Any(item => item.IsVideo), "Recordings have no fields, so field filters hide them");
            Choose(videos);
            Require(count.Text == "2", $"Field filters do not apply to the Videos tab ({count.Text})");
            amount.IsChecked = false;
            amount.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            refresh.Invoke(window, [items.Where(item => !item.IsVideo).ToArray()]);
            Require(count.Text == "" && empty.Text == "No recordings yet", $"An empty Videos tab says how to record ({empty.Text})");
        }
        finally
        {
            window.Close();
        }

        var reopened = new MainWindow(store, IntPtr.Zero);
        try
        {
            Require(((RadioButton)reopened.FindName("HistoryVideosTab")).IsChecked == true
                && ((RadioButton)reopened.FindName("HistoryAllTab")).IsChecked == false, "The remembered tab is selected after a restart");
        }
        finally
        {
            reopened.Close();
        }
    }
}
