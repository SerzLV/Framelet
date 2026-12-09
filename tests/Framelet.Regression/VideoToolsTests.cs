using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Imaging;
using Framelet;
using Framelet.Recording;

internal static partial class Program
{
    /// <summary>A 2-second MP4 whose brightness rises frame by frame, with a tone, so cuts can be checked by color.</summary>
    private static string WriteCountingMp4(string folder, bool audio = true)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "Framelet-counting.mp4");
        const int width = 192, height = 128, fps = 30;
        var frame = new byte[width * 4 * height];
        using var writer = new Mp4Writer(path, width, height, fps, audio);
        for (var index = 0; index < 60; index++)
        {
            Array.Fill(frame, CountingShade(index));
            writer.WriteFrame(frame, width * 4, index * 10_000_000L / fps);
        }
        if (audio)
        {
            var tone = new short[Mp4Writer.AudioRate / 10 * Mp4Writer.AudioChannels];
            for (var block = 0; block < 20; block++)
            {
                for (var sample = 0; sample < tone.Length / 2; sample++)
                    tone[sample * 2] = tone[sample * 2 + 1] = (short)(6000 * Math.Sin(2 * Math.PI * 330 * (block * tone.Length / 2 + sample) / Mp4Writer.AudioRate));
                writer.WriteAudio(tone, block * 1_000_000L);
            }
        }
        writer.Finish();
        return path;
    }

    private static byte CountingShade(int frame) => (byte)Math.Min(255, 20 + frame * 3);

    private static double Brightness(VideoFrame frame) => frame.Pixels[(frame.Height / 2 * frame.Width + frame.Width / 2) * 4 + 1];

    private static void RecordingOptionsFollowSettings()
    {
        var area = new System.Drawing.Rectangle(0, 0, 100, 100);
        Require(new RecordingOptions(area, RecordingFormat.Mp4, false, false).FramesPerSecond == 30
            && new RecordingOptions(area, RecordingFormat.Gif, false, false).FramesPerSecond == 15,
            "Recordings keep 30 frames per second for MP4 and 15 for GIF by default");
        Require(new RecordingOptions(area, RecordingFormat.Mp4, false, false, Mp4FramesPerSecond: 60).FramesPerSecond == 60
            && new RecordingOptions(area, RecordingFormat.Gif, false, false, GifFramesPerSecond: 20).FramesPerSecond == 20,
            "The frame rates chosen in Settings are used");
        Require(new RecordingOptions(area, RecordingFormat.Mp4, false, false, Mp4FramesPerSecond: 45).FramesPerSecond == 30
            && new RecordingOptions(area, RecordingFormat.Gif, false, false, GifFramesPerSecond: 0).FramesPerSecond == 15,
            "A frame rate Framelet does not offer falls back to the default");
        var compact = Mp4Writer.Bitrate(1920, 1080, 30, RecordingQuality.Compact);
        var standard = Mp4Writer.Bitrate(1920, 1080, 30, RecordingQuality.Standard);
        var high = Mp4Writer.Bitrate(1920, 1080, 30, RecordingQuality.High);
        Require(compact * 2 == standard && standard * 2 == high && Mp4Writer.Bitrate(1920, 1080, 60) > standard,
            $"MP4 quality halves or doubles the bitrate, and 60 fps gets more ({compact}, {standard}, {high})");
    }

    private static void PointerHighlightDrawsHaloAndRings()
    {
        const int size = 100;
        var frame = new byte[size * size * 4];
        Array.Fill(frame, (byte)40);
        PointerHighlight.Disc(frame, size, size, size * 4, 50, 50, 20, PointerHighlight.Halo, 0.35);
        byte Red(int x, int y) => frame[(y * size + x) * 4 + 2];
        byte Blue(int x, int y) => frame[(y * size + x) * 4];
        Require(Red(50, 50) > 100 && Blue(50, 50) < 60 && Red(5, 5) == 40 && Red(50, 75) == 40,
            "The halo tints the pointer area yellow and leaves the rest of the frame alone");

        Array.Fill(frame, (byte)40);
        PointerHighlight.Ring(frame, size, size, size * 4, 50, 50, 25, 3, PointerHighlight.RightClick, 0.9);
        Require(Red(50, 50) == 40 && Blue(75, 50) > 150 && Blue(90, 50) == 40, "A click ring is a ring: the middle stays clear");

        PointerHighlight.Disc(frame, size, size, size * 4, -5, 98, 20, PointerHighlight.Halo, 0.5);
        var start = PointerHighlight.ClickRing(0, 1);
        var later = PointerHighlight.ClickRing(PointerHighlight.ClickDuration / 2, 1);
        var gone = PointerHighlight.ClickRing(PointerHighlight.ClickDuration, 1);
        Require(later.Radius > start.Radius && later.Opacity < start.Opacity && gone.Opacity == 0,
            "Click rings grow and fade out, and drawing at the edge of the frame is safe");
    }

    private static void RecordingReportsFileSize(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "LiveSize")).FullName;
        var area = new System.Drawing.Rectangle(0, 0, 200, 140);
        foreach (var format in new[] { RecordingFormat.Mp4, RecordingFormat.Gif })
        {
            var options = new RecordingOptions(area, format, false, false, HighlightPointer: true);
            var recorder = ScreenRecorder.StartAsync(options, RecordingFiles.NewPath(folder, format)).GetAwaiter().GetResult();
            long during = 0;
            for (var wait = 0; wait < 40 && during == 0; wait++)
            {
                Thread.Sleep(100);
                during = recorder.FileSize;
            }
            var result = recorder.StopAsync().GetAwaiter().GetResult();
            Require(during > 0 && result.Size >= during && recorder.FileSize == 0,
                $"The {format} panel can show the file size while recording ({during} bytes, {result.Size} at the end)");
        }
    }

    private static void VideoEditingTrimsAndConverts(string root)
    {
        var folder = Path.Combine(root, "VideoEditing");
        var mp4 = WriteCountingMp4(folder);

        using (var reader = Mp4Reader.OpenVideo(mp4))
        {
            var middle = reader.FrameAt(TimeSpan.FromSeconds(1).Ticks)!;
            Require(Math.Abs(Brightness(middle) - CountingShade(30)) < 14 && Math.Abs(middle.Time - 10_000_000) < 400_000,
                $"The trim preview finds the picture at a given moment ({Brightness(middle)}, {middle.Time})");
        }

        var trimmed = VideoEditing.NewPath(mp4, "-trimmed", ".mp4");
        VideoEditing.Trim(mp4, trimmed, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1.5));
        var trimmedInfo = ReadMp4(trimmed);
        Require(Math.Abs(trimmedInfo.Duration.TotalSeconds - 1) < 0.15 && trimmedInfo is { Width: 192, Height: 128, HasAudio: true },
            $"A trimmed MP4 keeps the chosen second, the size and the sound ({trimmedInfo.Duration.TotalSeconds:0.00} s)");
        using (var reader = Mp4Reader.OpenVideo(trimmed))
        {
            var first = reader.ReadFrame()!;
            Require(first.Time == 0 && Math.Abs(Brightness(first) - CountingShade(15)) < 14,
                $"The trimmed copy starts with the picture at the cut ({Brightness(first)} instead of {CountingShade(0)})");
        }
        using (var sound = Mp4Reader.OpenSound(trimmed))
        {
            var heard = 0L;
            while (sound.ReadSound() is { } chunk)
                heard += chunk.Duration;
            Require(Math.Abs(heard - 10_000_000) < 1_500_000, $"The trimmed copy keeps one second of sound ({heard / 10_000} ms)");
        }
        Require(File.Exists(mp4) && Path.GetFileName(trimmed) == "Framelet-counting-trimmed.mp4"
            && VideoEditing.NewPath(mp4, "-trimmed", ".mp4").EndsWith("-trimmed-2.mp4", StringComparison.Ordinal),
            "Trimming saves a copy next to the original and never overwrites one");

        var gif = VideoEditing.NewPath(mp4, "", ".gif");
        VideoEditing.Mp4ToGif(mp4, gif, 10);
        var frames = GifFrames.Read(gif).ToList();
        var gifInfo = RecordingLibrary.ProbeGif(gif);
        Require(frames.Count is >= 18 and <= 22 && frames[0].Width == 192 && Math.Abs(gifInfo.Duration.TotalSeconds - 2) < 0.15,
            $"Save as GIF keeps the length and the chosen frame rate ({frames.Count} frames, {gifInfo.Duration.TotalSeconds:0.00} s)");
        Require(Math.Abs(Brightness(frames[10]) - CountingShade(30)) < 16,
            $"GIF frames come from the right moment of the video ({Brightness(frames[10])})");

        var gifTrimmed = VideoEditing.NewPath(gif, "-trimmed", ".gif");
        VideoEditing.Trim(gif, gifTrimmed, TimeSpan.FromSeconds(0.55), TimeSpan.FromSeconds(1.2));
        var cut = GifFrames.Read(gifTrimmed).ToList();
        Require(Math.Abs(RecordingLibrary.ProbeGif(gifTrimmed).Duration.TotalSeconds - 0.65) < 0.06
                && Math.Abs(Brightness(cut[0]) - Brightness(frames[5])) < 4,
            $"A trimmed GIF starts with the frame shown at the cut and lasts the chosen time ({cut.Count} frames)");

        var failed = Path.Combine(folder, "missing-trimmed.mp4");
        var threw = false;
        try
        {
            VideoEditing.Trim(Path.Combine(folder, "missing.mp4"), failed, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or FileNotFoundException)
        {
            threw = true;
        }
        Require(threw && !File.Exists(failed) && !File.Exists(failed + ".part"), "A failed edit leaves no broken file behind");
    }

    private static void VideoEditingCutsTheMiddle(string root)
    {
        static TimeRange Seconds(double start, double end) => new((long)(start * 10_000_000), (long)(end * 10_000_000));
        var kept = VideoEditing.KeptParts(0, 20_000_000, [Seconds(0.5, 0.8), Seconds(0.7, 1.0), Seconds(1.97, 2.5)]);
        Require(kept.SequenceEqual([Seconds(0, 0.5), Seconds(1.0, 1.97)]),
            "Overlapping cuts join, and the parts around them are kept in order");
        Require(VideoEditing.KeptParts(0, 20_000_000, [Seconds(0.02, 1.0)]).SequenceEqual([Seconds(1.0, 2.0)]),
            "A sliver left before a cut is dropped instead of flashing for a frame");

        var folder = Path.Combine(root, "VideoCuts");
        var mp4 = WriteCountingMp4(folder);
        var edited = VideoEditing.NewPath(mp4, "-edited", ".mp4");
        VideoEditing.Cut(mp4, edited, [Seconds(0.2, 0.6), Seconds(1.4, 1.8)]);
        var info = ReadMp4(edited);
        Require(Math.Abs(info.Duration.TotalSeconds - 0.8) < 0.15 && info.HasAudio,
            $"Cutting the middle out of an MP4 joins the parts around it, with sound ({info.Duration.TotalSeconds:0.00} s)");
        using (var reader = Mp4Reader.OpenVideo(edited))
        {
            var before = reader.FrameAt(3_000_000)!;
            var after = reader.FrameAt(5_000_000)!;
            Require(Math.Abs(Brightness(before) - CountingShade(15)) < 14 && Math.Abs(Brightness(after) - CountingShade(45)) < 14,
                $"The picture jumps straight from before the cut to after it ({Brightness(before)}, {Brightness(after)})");
        }
        using (var sound = Mp4Reader.OpenSound(edited))
        {
            var heard = 0L;
            while (sound.ReadSound() is { } chunk)
                heard += chunk.Duration;
            Require(Math.Abs(heard - 8_000_000) < 1_500_000, $"The sound of the cut part is left out too ({heard / 10_000} ms)");
        }

        var gif = VideoEditing.NewPath(mp4, "", ".gif");
        VideoEditing.Mp4ToGif(mp4, gif, 10);
        var gifEdited = VideoEditing.NewPath(gif, "-edited", ".gif");
        VideoEditing.Cut(gif, gifEdited, [Seconds(0, 0.5), Seconds(1.5, 2.0)]);
        var frames = GifFrames.Read(gifEdited).ToList();
        var last = frames.Last(frame => frame.Time <= 7_000_000);
        Require(Math.Abs(RecordingLibrary.ProbeGif(gifEdited).Duration.TotalSeconds - 1) < 0.08
                && Math.Abs(Brightness(last) - CountingShade(51)) < 16,
            $"Cutting the middle out of a GIF keeps both ends ({frames.Count} frames, {Brightness(last)})");
    }

    private static void UpdatesInstallOnlyCheckedFiles(string root)
    {
        static UpdatePackage? Package(string json) => UpdateCheck.NewerPackage(Encoding.UTF8.GetBytes(json), new Version(2, 0, 0));
        var full = Package("""
            {"tag_name":"v2.1.0","assets":[
              {"name":"Framelet.exe","size":1234,"browser_download_url":"https://github.com/SerzLV/Framelet/releases/download/v2.1.0/Framelet.exe"},
              {"name":"SHA256SUMS.txt","browser_download_url":"https://github.com/SerzLV/Framelet/releases/download/v2.1.0/SHA256SUMS.txt"}]}
            """);
        Require(full is { CanInstall: true, Size: 1234 } && full.Version == new Version(2, 1, 0),
            "A release with the EXE and its checksums can be installed in one click");
        var foreign = Package("""
            {"tag_name":"v2.1.0","assets":[
              {"name":"Framelet.exe","browser_download_url":"https://example.com/Framelet.exe"},
              {"name":"SHA256SUMS.txt","browser_download_url":"http://github.com/SHA256SUMS.txt"}]}
            """);
        Require(foreign is { CanInstall: false } && Package("""{"tag_name":"v2.1.0"}""") is { CanInstall: false }
                && Package("""{"tag_name":"v2.0.0","assets":[]}""") is null,
            "Downloads only come from GitHub over HTTPS; otherwise the release page is offered");

        var hash = Convert.ToHexString(SHA256.HashData("new"u8)).ToLowerInvariant();
        Require(UpdateInstaller.FindChecksum($"{new string('a', 64)}  Framelet-win-x64.zip\r\n{hash} *Framelet.exe\n", "Framelet.exe") is { } found
                && Convert.ToHexString(found).Equals(hash, StringComparison.OrdinalIgnoreCase)
                && UpdateInstaller.FindChecksum("not a checksum", "Framelet.exe") is null,
            "The checksum of the EXE is read from SHA256SUMS.txt");
        Require(UpdateInstaller.ReplaceableExecutable is null,
            "A build folder made of many files is never replaced by the single-file EXE");

        var folder = Directory.CreateDirectory(Path.Combine(root, "Update")).FullName;
        var executable = Path.Combine(folder, "Framelet.exe");
        File.WriteAllText(executable, "old");
        var listener = new HttpListener();
        var port = 0;
        for (var attempt = 0; attempt < 20 && !listener.IsListening; attempt++)
        {
            port = Random.Shared.Next(41000, 49000);
            listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
            }
            catch (HttpListenerException)
            {
            }
        }
        var served = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }
                var body = context.Request.Url!.AbsolutePath switch
                {
                    "/sums" => Encoding.ASCII.GetBytes($"{hash}  Framelet.exe\n"),
                    "/bad-sums" => Encoding.ASCII.GetBytes($"{new string('0', 64)}  Framelet.exe\n"),
                    _ => "new"u8.ToArray()
                };
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        });
        try
        {
            var site = $"http://127.0.0.1:{port}";
            var bad = new UpdatePackage(new Version(2, 1, 0), new Uri(site + "/exe"), 3, new Uri(site + "/bad-sums"));
            var rejected = false;
            try
            {
                UpdateInstaller.DownloadAsync(bad, executable, null, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }
            Require(rejected && !File.Exists(executable + ".download") && File.ReadAllText(executable) == "old",
                "A download that does not match the release checksum is thrown away");

            var good = new UpdatePackage(new Version(2, 1, 0), new Uri(site + "/exe"), 3, new Uri(site + "/sums"));
            var progress = 0d;
            var download = UpdateInstaller.DownloadAsync(good, executable, new Progress<double>(value => progress = value),
                CancellationToken.None).GetAwaiter().GetResult();
            UpdateInstaller.Replace(executable, download);
            Require(File.ReadAllText(executable) == "new" && File.ReadAllText(executable + ".old") == "old" && !File.Exists(download),
                "A checked update takes the place of the EXE and keeps the old one aside");
            UpdateInstaller.Restore(executable);
            Require(File.ReadAllText(executable) == "old" && !File.Exists(executable + ".old"),
                "If the new version cannot start, the old EXE is put back");
            UpdateInstaller.Replace(executable, UpdateInstaller.DownloadAsync(good, executable, null, CancellationToken.None).GetAwaiter().GetResult());
            UpdateInstaller.RemoveLeftovers(executable);
            Require(!File.Exists(executable + ".old") && File.ReadAllText(executable) == "new",
                "The new version removes the old EXE when it starts");
        }
        finally
        {
            listener.Stop();
            listener.Close();
            served.Wait(TimeSpan.FromSeconds(5));
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        UpdateInstaller.WaitForPrevious([UpdateInstaller.UpdatedArgument, "999999"]);
        UpdateInstaller.WaitForPrevious(["--tray"]);
        Require(stopwatch.ElapsedMilliseconds < 2000 && UpdateInstaller.WasUpdated([UpdateInstaller.UpdatedArgument, "1"]),
            "The new version starts at once when the previous one has already closed");
    }

    private static void RecordingSettingsAreSaved(string root)
    {
        var store = new HistoryStore(Path.Combine(root, "recording-settings"));
        store.SavePreferences(new Preferences(Hotkeys: false, Language: "en"));
        UseDispatcherContext();
        var window = new MainWindow(store, IntPtr.Zero);
        try
        {
            var tab = (RadioButton)window.FindName("RecordingSettingsTab");
            var page = (ScrollViewer)window.FindName("RecordingSettingsPage");
            typeof(MainWindow).GetMethod("ShowSettings", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [Enum.ToObject(typeof(MainWindow).GetNestedType("SettingsTab", BindingFlags.NonPublic)!, 0)]);
            tab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Require(tab.IsChecked == true && page.Visibility == Visibility.Visible
                    && ((TextBlock)window.FindName("RecordingFolderPath")).Text == store.RecordingsFolder,
                "The Recording tab shows where videos are saved");

            ToggleButton Option(string panel, string tag)
                => ((Panel)window.FindName(panel)).Children.OfType<ToggleButton>().Single(option => Equals(option.Tag, tag));
            Require(Option("Mp4RateOptions", "30").IsChecked == true && Option("GifRateOptions", "15").IsChecked == true
                    && Option("QualityOptions", "Standard").IsChecked == true,
                "The Recording tab starts with 30 fps, 15 fps GIF and standard quality");
            foreach (var (panel, value) in new[] { ("Mp4RateOptions", "60"), ("GifRateOptions", "10"), ("QualityOptions", "High") })
            {
                var option = Option(panel, value);
                option.IsChecked = true;
                option.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
            var highlight = (CheckBox)window.FindName("HighlightPointerSetting");
            highlight.IsChecked = true;
            highlight.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var saved = store.LoadPreferences();
            Require(saved is { RecordingFps: 60, GifFps: 10, RecordingQuality: "High", HighlightPointer: true }
                    && ((TextBlock)window.FindName("RecordingQualityHint")).Text.Contains("MB", StringComparison.Ordinal),
                "Frame rates, quality and the pointer highlight are remembered");

            var earlier = WriteSampleRecordings(store.RecordingsFolder);
            var folder = Path.Combine(root, "recording-settings-videos");
            var task = (Task)typeof(MainWindow).GetMethod("SetRecordingFolderAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [folder])!;


            PumpUntil(task);
            var reopened = new HistoryStore(Path.Combine(root, "recording-settings"));
            reopened.ConfigureStorage(reopened.LoadPreferences());
            var listed = reopened.Load().Where(item => item.IsVideo).Select(item => item.FilePath).ToList();
            Require(string.Equals(reopened.RecordingsFolder, folder, StringComparison.OrdinalIgnoreCase)
                    && listed.Contains(earlier.Mp4, StringComparer.OrdinalIgnoreCase),
                "A new recordings folder is used for new videos, and earlier ones stay in history");
        }
        finally
        {
            window.Close();
        }
    }


    private static void TrimWindowCancelStopsTheSave(string root)
    {
        var folder = Path.Combine(root, "TrimCancel");
        var mp4 = WriteCountingMp4(folder, audio: false);
        UseDispatcherContext();
        var window = new TrimWindow(mp4, TimeSpan.FromSeconds(2));
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        window.Loaded += (_, _) => window.Dispatcher.InvokeAsync(() =>
        {
            window.Select(TimeSpan.FromSeconds(0.2), TimeSpan.FromSeconds(1.8));
            typeof(TrimWindow).GetMethod("Save_Click", flags)!.Invoke(window, [window, new RoutedEventArgs()]);
            typeof(TrimWindow).GetMethod("Cancel_Click", flags)!.Invoke(window, [window, new RoutedEventArgs()]);
        });
        window.Left = -12000;
        var closed = window.ShowDialog();
        var leftovers = Directory.GetFiles(folder).Where(path => !path.Equals(mp4, StringComparison.OrdinalIgnoreCase)).ToArray();
        Require(closed == false && leftovers.Length == 0,
            $"Cancel while saving stops the copy, closes the window and leaves no file behind ({string.Join(", ", leftovers.Select(Path.GetFileName))})");

        Require(UpdateInstaller.CanWriteNextTo(mp4) && !UpdateInstaller.CanWriteNextTo(Path.Combine(folder, "missing", "Framelet.exe")),
            "Updates are installed in place only where Framelet can write next to its EXE");
    }
    private static void TrimWindowSavesACopy(string root)
    {
        var mp4 = WriteCountingMp4(Path.Combine(root, "TrimWindow"), audio: false);
        UseDispatcherContext();
        var window = new TrimWindow(mp4, TimeSpan.FromSeconds(2));
        try
        {
            window.Show();
            window.Select(TimeSpan.FromSeconds(0.4), TimeSpan.FromSeconds(1.4));
            Require(window.Start == TimeSpan.FromSeconds(0.4) && window.End == TimeSpan.FromSeconds(1.4),
                "The trim window keeps the chosen start and end");
            window.Select(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(1.55));
            Require(window.End - window.Start >= TimeSpan.FromMilliseconds(200) && window.End <= TimeSpan.FromSeconds(2),
                "The kept part cannot shrink below a fifth of a second or pass the end");
            window.Select(TimeSpan.FromSeconds(0.4), TimeSpan.FromSeconds(1.4));
            var task = window.SaveAsync();


            PumpUntil(task);
            var saved = task.Result;
            Require(saved is not null && window.Result == saved && Math.Abs(ReadMp4(saved).Duration.TotalSeconds - 1) < 0.15,
                "Saving from the trim window writes a one-second copy of a silent recording");

            window.Seek(TimeSpan.FromSeconds(0.8));
            window.ToggleCut();
            Require(window.CutCount == 1 && window.KeptParts.Count == 2 && window.PlayheadTime > TimeSpan.FromSeconds(0.8),
                "Cut out part removes a stretch from the playhead on and splits what is kept in two");
            window.Seek(TimeSpan.FromSeconds(0.9));
            window.ToggleCut();
            Require(window.CutCount == 0 && window.KeptParts.Count == 1, "Pressing it again inside the cut puts the part back");
            window.CutOut(TimeSpan.FromSeconds(0.7), TimeSpan.FromSeconds(1.1));
            var editTask = window.SaveAsync();
            PumpUntil(editTask);
            var edited = editTask.Result;
            Require(edited is not null && edited.EndsWith("-edited.mp4", StringComparison.Ordinal)
                    && Math.Abs(ReadMp4(edited).Duration.TotalSeconds - 0.6) < 0.15,
                "Saving with a cut in the middle writes a shorter edited copy");
        }
        finally
        {
            window.Close();
        }
    }
}

internal static partial class Program
{
    /// <summary>Keeps the interface thread working until <paramref name="task"/> finishes.</summary>
    private static void PumpUntil(Task task)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    /// <summary>Lets awaits inside the window come back to the interface thread, as they do in the app.</summary>
    private static void UseDispatcherContext()
        => SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());

    private static void VideoFramesKeepRowsAligned(string root)
    {
        // Decoders pad a frame to whole 16-pixel blocks; a width like 202 used to shear every row sideways.
        var folder = Path.Combine(root, "PaddedVideo");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "Framelet-padded.mp4");
        const int width = 202, height = 120, split = 101;
        var picture = new byte[width * 4 * height];
        for (var y = 0; y < height; y++)
            for (var x = split; x < width; x++)
                picture.AsSpan((y * width + x) * 4, 4).Fill(255);
        using (var writer = new Mp4Writer(path, width, height, 30, audio: false))
        {
            for (var index = 0; index < 10; index++)
                writer.WriteFrame(picture, width * 4, index * 10_000_000L / 30);
            writer.Finish();
        }

        using var reader = Mp4Reader.OpenVideo(path);
        var frame = reader.ReadFrame()!;
        var aligned = new[] { 4, height / 2, height - 5 }.All(y =>
            frame.Pixels[(y * width + split - 12) * 4 + 1] < 60 && frame.Pixels[(y * width + split + 12) * 4 + 1] > 200);
        Require(frame.Width == width && aligned, "Decoded video frames keep their rows aligned when the width is not a multiple of 16");
        var thumbnail = new System.Windows.Media.Imaging.FormatConvertedBitmap(RecordingLibrary.ReadMp4Frame(path), System.Windows.Media.PixelFormats.Bgra32, null, 0);
        var thumbnailPixels = new byte[thumbnail.PixelWidth * thumbnail.PixelHeight * 4];
        thumbnail.CopyPixels(thumbnailPixels, thumbnail.PixelWidth * 4, 0);
        var thumbnailAligned = thumbnail.PixelWidth == width && new[] { 4, height / 2, height - 5 }.All(y =>
            thumbnailPixels[(y * width + split - 12) * 4 + 1] < 60 && thumbnailPixels[(y * width + split + 12) * 4 + 1] > 200);
        Require(thumbnailAligned, "History thumbnails of such videos keep their rows aligned too");
    }
}
