using System.IO;
using System.Reflection;
using System.Windows.Media.Imaging;
using System.Windows;
using Framelet;
using Framelet.Recording;
using Drawing = System.Drawing;

internal static partial class Program
{
    private const int EffectWidth = 320;
    private const int EffectHeight = 240;

    private static void RecordingTrackRoundTrips(string root)
    {
        var folder = Path.Combine(root, "Tracks");
        Directory.CreateDirectory(folder);
        var track = new RecordingTrack(EffectWidth, EffectHeight);
        track.AddPosition(0, 10, 10);
        track.AddPosition(1_000_000, 10, 10);
        track.AddPosition(2_000_000, 50, 60);
        track.AddClick(5_000_000, 100, 120, right: false);
        track.AddClick(15_000_000, 200, 40, right: true);
        Require(track.PositionCount == 4 && track.PositionAt(1_500_000) == (10, 10) && track.PositionAt(2_500_000) == (50, 60)
                && track.PositionAt(-1) is null,
            "A pointer track keeps only moves and answers where the pointer was at any moment");

        var library = new RecordingLibrary(folder, Path.Combine(root, "TrackIndex.json"));
        var video = Path.Combine(folder, "clip.mp4");
        File.WriteAllBytes(video, [1, 2, 3]);
        library.SaveTrack(video, track);
        var renamed = Path.Combine(folder, "renamed.mp4");
        File.Move(video, renamed);
        var loaded = library.LoadTrack(renamed);
        Require(loaded is not null && loaded.Clicks.Count == 2 && loaded.Clicks[1] == new TrackClick(15_000_000, 200, 40, true)
                && loaded.PositionAt(2_000_000) == (50, 60),
            "A recording keeps its pointer track after it is renamed");

        var remapped = track.Remap([new TimeRange(4_000_000, 6_000_000), new TimeRange(14_000_000, 16_000_000)]);
        Require(remapped.Clicks.Count == 2 && remapped.Clicks[0].Time == 1_000_000 && remapped.Clicks[1].Time == 3_000_000,
            "A trimmed copy gets the clicks of the parts it keeps, at their new times");
    }

    private static void AutoZoomFollowsClicks()
    {
        var track = new RecordingTrack(EffectWidth, EffectHeight);
        track.AddClick(10_000_000, 100, 100, right: false);
        track.AddClick(20_000_000, 150, 110, right: false);
        track.AddClick(80_000_000, 310, 230, right: false);
        track.AddClick(85_000_000, -40, 50, right: false);
        var zooms = ZoomSegment.Auto(track, EffectWidth, EffectHeight, 100_000_000);
        Require(zooms.Count == 2 && zooms[0].Focus.Count == 2 && zooms[1].Focus.Count == 1,
            "Clicks close together share one zoom and a click outside the area is ignored");

        var effects = new VideoEffects(zooms, []);
        var middle = effects.View(15_000_000, EffectWidth, EffectHeight);
        Require(Math.Abs(middle.Scale - 2) < 0.001 && effects.View(50_000_000, EffectWidth, EffectHeight) == ZoomView.None,
            "The camera is fully in between clicks and out between groups");
        var atFirst = effects.View(10_000_000, EffectWidth, EffectHeight);
        Require(Math.Abs(atFirst.Left + EffectWidth / 4d - 100.5) < 1 && Math.Abs(atFirst.Top + EffectHeight / 4d - 100.5) < 1,
            "The camera looks at the click as it happens");
        var corner = effects.View(82_000_000, EffectWidth, EffectHeight);
        Require(Math.Abs(corner.Left - EffectWidth / 2d) < 0.001 && Math.Abs(corner.Top - EffectHeight / 2d) < 0.001,
            "Near the edge the zoomed view stays inside the frame");
        var scales = Enumerable.Range(0, 11).Select(step => effects.View(zooms[0].Start + step * 500_000, EffectWidth, EffectHeight).Scale).ToArray();
        Require(scales.Zip(scales.Skip(1)).All(pair => pair.Second >= pair.First - 1e-9) && scales[0] == 1 && Math.Abs(scales[^1] - 2) < 0.001,
            "Zooming in is smooth and never steps back");
    }

    private static void VideoEditingAppliesEffects(string root)
    {
        var folder = Path.Combine(root, "Effects");
        Directory.CreateDirectory(folder);
        var mp4 = Path.Combine(folder, "marked.mp4");
        var gif = Path.Combine(folder, "marked.gif");
        var picture = MarkedPicture();
        using (var writer = new Mp4Writer(mp4, EffectWidth, EffectHeight, 30, audio: false))
        {
            for (var frame = 0; frame < 60; frame++)
                writer.WriteFrame(picture, EffectWidth * 4, frame * 10_000_000L / 30);
            writer.Finish();
        }
        using (var writer = new GifWriter(new FileStream(gif, FileMode.Create), EffectWidth, EffectHeight))
        {
            // The picture never changes, so the GIF holds one frame for two seconds.
            writer.AddFrame(picture, EffectWidth * 4, 0);
            writer.Finish(20_000_000);
        }

        var effects = new VideoEffects([new ZoomSegment(5_000_000, 15_000_000, 2, [new ZoomFocus(5_000_000, 270, 190)])],
            [new HiddenArea(0, 10_000_000, new Drawing.Rectangle(0, 0, 60, 60))]);
        foreach (var source in new[] { mp4, gif })
        {
            var target = Path.Combine(folder, "effects" + Path.GetExtension(source));
            VideoEditing.Cut(source, target, [new TimeRange(0, 20_000_000)], effects: effects);
            var early = PixelsAt(target, 2_000_000);
            var zoomed = PixelsAt(target, 10_000_000);
            var late = PixelsAt(target, 18_000_000);
            var kind = Path.GetExtension(source).TrimStart('.').ToUpperInvariant();
            Require(IsRed(Pixel(early, 270, 190)) && !IsRed(Pixel(early, 220, 140)) && IsRed(Pixel(zoomed, 220, 140)) && IsRed(Pixel(zoomed, 205, 125))
                    && IsRed(Pixel(late, 270, 190)) && !IsRed(Pixel(late, 220, 140)),
                $"Saving a {kind} with a zoom enlarges the marked corner only while the zoom lasts");
            Require(IsCovered(Pixel(early, 30, 30)) && !IsCovered(Pixel(late, 30, 30)),
                $"A hidden area of a {kind} is filled only during its own stretch");
        }
    }

    private static void TrimWindowZoomsAndHides(string root)
    {
        var folder = Path.Combine(root, "TrimEffects");
        var mp4 = WriteCountingMp4(folder, audio: false);
        var info = RecordingLibrary.ProbeMp4(mp4);
        var track = new RecordingTrack(info.Width, info.Height);
        track.AddClick(5_000_000, info.Width / 2, info.Height / 2, right: false);
        UseDispatcherContext();
        var window = new TrimWindow(mp4, TimeSpan.FromSeconds(2), track, info.Width, info.Height);
        try
        {
            window.Show();
            Require(window.ZoomCount == 1 && window.ZoomOn, "A recording with clicks opens with a zoom on them");
            window.Seek(TimeSpan.FromSeconds(0.6));
            window.ToggleZoom();
            Require(window.ZoomCount == 0, "Zoom in pressed inside a zoom removes it");
            window.Seek(TimeSpan.FromSeconds(0.2));
            window.ToggleZoom();
            Require(window.ZoomCount == 1 && window.Effects.Zooms.Count == 1, "Zoom in adds a zoom at the playhead");
            window.HideArea(new Drawing.Rectangle(4, 4, 30, 20));
            Require(window.HiddenCount == 1 && window.Effects.Hidden[0].Start == TimeSpan.FromSeconds(0.2).Ticks,
                "Hide area covers the picture from the playhead on");

            var task = window.SaveAsync();
            PumpUntil(task);
            Require(task.Result is { } saved && saved.EndsWith("-edited.mp4", StringComparison.Ordinal) && window.SavedTrack is null,
                "A copy with zoom is saved as an edited copy without the original pointer track");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>A grey picture with a red square in the lower-right corner.</summary>
    private static byte[] MarkedPicture()
    {
        var pixels = new byte[EffectWidth * EffectHeight * 4];
        for (var y = 0; y < EffectHeight; y++)
        {
            for (var x = 0; x < EffectWidth; x++)
            {
                var red = x >= 255 && x < 285 && y >= 175 && y < 205;
                var at = (y * EffectWidth + x) * 4;
                pixels[at] = (byte)(red ? 30 : 150);
                pixels[at + 1] = (byte)(red ? 30 : 150);
                pixels[at + 2] = (byte)(red ? 230 : 150);
                pixels[at + 3] = 255;
            }
        }
        return pixels;
    }

    private static VideoFrame PixelsAt(string path, long time)
    {
        if (path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            return GifFrames.Read(path).TakeWhile(frame => frame.Time <= time).Last();
        using var reader = Mp4Reader.OpenVideo(path);
        return reader.FrameAt(time) ?? throw new InvalidOperationException($"No frame at {time} in {path}");
    }

    private static (byte B, byte G, byte R) Pixel(VideoFrame frame, int x, int y)
    {
        var at = y * frame.Stride + x * 4;
        return (frame.Pixels[at], frame.Pixels[at + 1], frame.Pixels[at + 2]);
    }

    private static bool IsRed((byte B, byte G, byte R) pixel) => pixel.R > 180 && pixel.G < 90 && pixel.B < 90;

    private static bool IsCovered((byte B, byte G, byte R) pixel) => pixel.R < 50 && pixel.G < 50 && pixel.B < 50;
}

internal static partial class Program
{
    private static void TrimWindowUndoesEdits(string root)
    {
        var mp4 = WriteCountingMp4(Path.Combine(root, "TrimUndo"), audio: false);
        var info = RecordingLibrary.ProbeMp4(mp4);
        UseDispatcherContext();
        var window = new TrimWindow(mp4, TimeSpan.FromSeconds(2), null, info.Width, info.Height);
        try
        {
            window.Show();
            Require(!window.CanUndo && !window.CanRedo, "A freshly opened edit window has nothing to undo");
            window.Seek(TimeSpan.FromSeconds(0.5));
            Require(!window.CanUndo, "Moving the playhead is not a change to undo");
            window.ToggleCut();
            window.HideArea(new Drawing.Rectangle(2, 2, 20, 20));
            window.Seek(TimeSpan.FromSeconds(0.1));
            window.ToggleZoom();
            Require(window.CutCount == 1 && window.HiddenCount == 1 && window.ZoomCount == 1 && window.CanUndo, "Three edits are made");
            window.Undo();
            Require(window.ZoomCount == 0 && window.HiddenCount == 1 && window.CanRedo, "Undo takes back the last edit only");
            window.Undo();
            window.Undo();
            Require(window.CutCount == 0 && window.HiddenCount == 0 && !window.CanUndo, "Undo goes back step by step to the start");
            window.Redo();
            window.Redo();
            Require(window.CutCount == 1 && window.HiddenCount == 1 && window.ZoomCount == 0, "Redo applies the undone edits again in order");
            window.Select(TimeSpan.FromSeconds(0.3), TimeSpan.FromSeconds(1.7));
            Require(!window.CanRedo, "A new edit after undo drops what could be redone");

            for (var step = 0; step < 12; step++)
                window.Select(TimeSpan.FromMilliseconds(10 * (step + 1)), TimeSpan.FromSeconds(1.9));
            var undone = 0;
            while (window.CanUndo)
            {
                window.Undo();
                undone++;
            }
            Require(undone == 10, $"Only the last ten edits are kept for undo ({undone})");
        }
        finally
        {
            window.Close();
        }
    }
}

internal static partial class Program
{
    private static void TrimWindowDraws(string root)
    {
        var folder = Path.Combine(root, "TrimDraw");
        var mp4 = WriteCountingMp4(folder, audio: false);
        var info = RecordingLibrary.ProbeMp4(mp4);
        var red = System.Windows.Media.Color.FromRgb(255, 0, 0);
        UseDispatcherContext();
        var window = new TrimWindow(mp4, TimeSpan.FromSeconds(2), null, info.Width, info.Height);
        try
        {
            window.Show();
            window.Seek(TimeSpan.FromSeconds(1));
            window.SetDrawTool(EditorTool.Arrow);
            Require(window.DrawTool == EditorTool.Arrow, "Picking a tool in the edit window starts drawing on the picture");

            // A finished mark on the drawing surface moves onto the drawing lane, as when the mouse is let go.
            var surface = (EditorSurface)typeof(TrimWindow).GetField("_surface", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            var blank = (BitmapSource)typeof(TrimWindow).GetField("_blank", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            surface.Reset(blank, new EditJournal(EditJournal.CurrentVersion,
                [new MarkState(EditorTool.Rectangle, MarkState.Pack(red), 6, [new MarkPoint(10, 10), new MarkPoint(60, 50)], null, false)], [], []));
            Require(window.DrawingCount == 1 && !surface.HasAnnotations && window.Effects.Drawings.Count == 1
                    && window.Effects.Drawings[0].Start == TimeSpan.FromSeconds(1).Ticks,
                "A drawing made on the picture shows from the playhead on and leaves the surface empty for the next one");

            window.Seek(TimeSpan.FromSeconds(0.5));
            window.AddDrawing(new MarkState(EditorTool.Number, MarkState.Pack(red), 6, [new MarkPoint(100, 30)], "1", false));
            window.Seek(TimeSpan.FromSeconds(0.2));
            window.AddDrawing(new MarkState(EditorTool.Number, MarkState.Pack(red), 6, [new MarkPoint(140, 30)], "1", false));
            var labels = window.Effects.Drawings.Count;
            Require(labels == 3, "Numbers are drawings too");
            window.Undo();
            Require(window.DrawingCount == 2, "Undo takes back the last drawing");
            window.SetDrawTool(null);
            Require(window.DrawTool is null, "The pointer stops drawing");

            var task = window.SaveAsync();
            PumpUntil(task);
            Require(task.Result is { } saved && saved.EndsWith("-edited.mp4", StringComparison.Ordinal), "A copy with drawings is an edited copy");
            using var reader = Mp4Reader.OpenVideo(task.Result!);
            var before = reader.FrameAt(TimeSpan.FromSeconds(0.7).Ticks)!;
            using var later = Mp4Reader.OpenVideo(task.Result!);
            var after = later.FrameAt(TimeSpan.FromSeconds(1.5).Ticks)!;
            Require(!IsRed(Pixel(before, 35, 10)) && IsRed(Pixel(after, 35, 10)),
                "The saved copy shows the drawing from its start time and not before");
        }
        finally
        {
            window.Close();
        }
    }
}

internal static partial class Program
{
    private static void TrimWindowMovesAndPlays(string root)
    {
        var folder = Path.Combine(root, "TrimPlay");
        var mp4 = WriteCountingMp4(folder, audio: false);
        var gif = Path.Combine(folder, "counting.gif");
        VideoEditing.Mp4ToGif(mp4, gif, 15);
        var info = RecordingLibrary.ProbeGif(gif);
        var red = System.Windows.Media.Color.FromRgb(255, 0, 0);
        UseDispatcherContext();
        var window = new TrimWindow(gif, info.Duration, null, info.Width, info.Height);
        try
        {
            window.Show();
            window.Seek(TimeSpan.FromSeconds(0.2));
            window.AddDrawing(new MarkState(EditorTool.Rectangle, MarkState.Pack(red), 4, [new MarkPoint(20, 20), new MarkPoint(60, 50)], null, false));
            window.HideArea(new Drawing.Rectangle(100, 60, 30, 20));
            Require(window.SelectAt(40, 21) && !window.SelectAt(5, 100) && window.SelectAt(110, 70),
                "A click on the picture picks the drawing or hidden area under it, and nothing elsewhere");
            window.MoveSelection(15, 10);
            Require(window.Effects.Hidden[0].Area == new Drawing.Rectangle(115, 70, 30, 20), "A hidden area is dragged to a new place");
            window.SelectAt(40, 21);
            var before = window.Effects.Drawings[0].Layer.Bounds;
            window.MoveSelection(30, 25);
            var after = window.Effects.Drawings[0].Layer.Bounds;
            Require(after.X == before.X + 30 && after.Y == before.Y + 25, $"A drawing is dragged to a new place ({before} -> {after})");
            window.Undo();
            Require(window.Effects.Drawings[0].Layer.Bounds == before, "Undo puts a moved drawing back");

            window.CutOut(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1.1));
            window.Seek(TimeSpan.FromSeconds(0.2));
            window.Play();
            var visitedCut = false;
            PumpWhile(() =>
            {
                visitedCut |= window.PlayheadTime > TimeSpan.FromSeconds(0.55) && window.PlayheadTime < TimeSpan.FromSeconds(1.05);
                return window.PlayheadTime < TimeSpan.FromSeconds(1.3);
            });
            Require(window.IsPlaying && window.PlayheadTime >= TimeSpan.FromSeconds(1.3) && !visitedCut,
                "Playing moves the playhead on and jumps over the cut part");
            PumpWhile(() => window.IsPlaying);
            Require(!window.IsPlaying && window.PlayheadTime > TimeSpan.FromSeconds(1.8), "Playing stops at the end of the kept part");
        }
        finally
        {
            window.Close();
        }
    }
}

internal static partial class Program
{
    private static void TrimWindowPicksWhatIsDrawn(string root)
    {
        var folder = Path.Combine(root, "TrimPick");
        var mp4 = WriteCountingMp4(folder, audio: false);
        var info = RecordingLibrary.ProbeMp4(mp4);
        var red = System.Windows.Media.Color.FromRgb(255, 0, 0);
        UseDispatcherContext();
        var window = new TrimWindow(mp4, TimeSpan.FromSeconds(2), null, info.Width, info.Height);
        try
        {
            window.Show();
            window.Seek(TimeSpan.FromSeconds(0.5));
            window.HideArea(new Drawing.Rectangle(70, 40, 20, 20));
            // A big frame around the hidden area: its empty middle must not take the click.
            window.AddDrawing(new MarkState(EditorTool.Rectangle, MarkState.Pack(red), 4, [new MarkPoint(20, 10), new MarkPoint(140, 100)], null, false));
            Require(window.SelectAt(80, 50) && window.Effects.Hidden.Count == 1 && window.SelectAt(20, 50),
                "A click inside an empty frame picks what is under it, and a click on its line picks the frame");
            Require(!window.SelectAt(50, 30), "A click on nothing picks nothing, even inside a drawing's box");
        }
        finally
        {
            window.Close();
        }

        // Saving a GIF repeats a held picture only while the camera moves and where a cover starts or ends.
        var zoom = new ZoomSegment(10_000_000, 20_000_000, 2, [new ZoomFocus(10_000_000, 10, 10)]);
        var effects = new VideoEffects([zoom], [new HiddenArea(30_000_000, 35_000_000, new Drawing.Rectangle(0, 0, 4, 4))]);
        var step = 10_000_000 / 15;
        var still = effects.ChangesBetween(22_000_000, 29_000_000, step).ToList();
        var cover = effects.ChangesBetween(29_000_000, 40_000_000, step).ToList();
        var moving = effects.ChangesBetween(0, 30_000_000, step).ToList();
        Require(still.Count == 0 && cover.SequenceEqual([30_000_000L, 35_000_000L]) && moving.Count >= 15 && moving.All(time => time > 0 && time < 30_000_000),
            $"A held GIF picture is shown again only where the copy changes ({still.Count}, {cover.Count}, {moving.Count})");

        // Reading on from the last picture gives the same frames as seeking to each one.
        using var onwards = Mp4Reader.OpenVideo(mp4);
        var same = true;
        for (var time = 0L; time < 18_000_000; time += 333_333)
        {
            using var seeking = Mp4Reader.OpenVideo(mp4);
            var expected = seeking.FrameAt(time)!;
            var actual = onwards.FrameAt(time)!;
            same &= expected.Time == actual.Time && expected.Pixels.AsSpan().SequenceEqual(actual.Pixels);
        }
        var back = onwards.FrameAt(2_000_000)!;
        using var check = Mp4Reader.OpenVideo(mp4);
        Require(same && back.Time == check.FrameAt(2_000_000)!.Time, "Playing an MP4 on reads the same pictures as seeking, also after going back");
    }
}
