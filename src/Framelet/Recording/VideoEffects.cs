using Drawing = System.Drawing;

namespace Framelet.Recording;

/// <summary>A point the camera looks at, in pixels of the video, from <see cref="Time"/> on.</summary>
internal readonly record struct ZoomFocus(long Time, double X, double Y);

/// <summary>What part of a frame is shown: the top-left corner of the visible rectangle and how much it is enlarged.</summary>
internal readonly record struct ZoomView(double Left, double Top, double Scale)
{
    internal static readonly ZoomView None = new(0, 0, 1);
    internal bool IsZoomed => Scale > 1.0001;
}

/// <summary>
/// A stretch of a recording where the camera moves in: it eases in to <see cref="Scale"/>, follows
/// <see cref="Focus"/> from one click to the next and eases back out. Times are those of the source video.
/// </summary>
internal sealed record ZoomSegment(long Start, long End, double Scale, IReadOnlyList<ZoomFocus> Focus)
{
    internal const double DefaultScale = 2;
    internal static readonly double[] Scales = [1.5, 2, 2.5];
    internal const long Ease = 5_000_000;
    private const long Pan = 6_000_000;
    // Clicks closer together than this share one zoom, and the camera glides between them instead of jumping out.
    private const long Together = 25_000_000;
    private const long Before = 6_000_000;
    private const long After = 15_000_000;
    private const long Apart = 10_000_000;

    internal long Length => End - Start;

    /// <summary>One zoom for every group of clicks inside the recorded area of a <paramref name="width"/> × <paramref name="height"/> video.</summary>
    internal static List<ZoomSegment> Auto(RecordingTrack track, int width, int height, long duration)
    {
        var scaleX = width / (double)track.Width;
        var scaleY = height / (double)track.Height;
        var clicks = track.Clicks
            .Where(click => click.X >= 0 && click.Y >= 0 && click.X < track.Width && click.Y < track.Height && click.Time < duration)
            .OrderBy(click => click.Time)
            .ToList();
        var segments = new List<ZoomSegment>();
        var group = new List<ZoomFocus>();
        foreach (var click in clicks)
        {
            if (group.Count > 0 && click.Time - group[^1].Time >= Together)
                Close();
            group.Add(new ZoomFocus(click.Time, (click.X + 0.5) * scaleX, (click.Y + 0.5) * scaleY));
        }
        Close();
        return segments;

        void Close()
        {
            if (group.Count == 0)
                return;
            var start = Math.Max(0, group[0].Time - Before);
            var end = Math.Min(duration, group[^1].Time + After);
            if (segments.Count > 0 && start - segments[^1].End < Apart)
                segments[^1] = segments[^1] with { End = Math.Max(end, segments[^1].End), Focus = [.. segments[^1].Focus, .. group] };
            else if (end > start)
                segments.Add(new ZoomSegment(start, end, DefaultScale, [.. group]));
            group.Clear();
        }
    }

    /// <summary>How far in the camera is at <paramref name="time"/>: 1 outside the segment, <see cref="Scale"/> in the middle.</summary>
    internal double ScaleAt(long time)
    {
        if (time <= Start || time >= End)
            return 1;
        var ease = Math.Min(Ease, Length / 2);
        var amount = Math.Min(Math.Min(time - Start, End - time) / (double)Math.Max(ease, 1), 1);
        return 1 + (Scale - 1) * Smooth(amount);
    }

    /// <summary>Where the camera looks at <paramref name="time"/>: it reaches each click as it happens.</summary>
    internal (double X, double Y) CenterAt(long time)
    {
        if (Focus.Count == 0)
            return (double.NaN, double.NaN);
        var index = 0;
        while (index + 1 < Focus.Count && Focus[index + 1].Time <= time)
            index++;
        var current = Focus[index];
        if (index + 1 >= Focus.Count || time < Focus[0].Time)
            return (current.X, current.Y);
        var next = Focus[index + 1];
        var moveFrom = Math.Max(current.Time, next.Time - Pan);
        if (time <= moveFrom)
            return (current.X, current.Y);
        var amount = Smooth((time - moveFrom) / (double)Math.Max(next.Time - moveFrom, 1));
        return (current.X + (next.X - current.X) * amount, current.Y + (next.Y - current.Y) * amount);
    }

    private static double Smooth(double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return amount * amount * (3 - 2 * amount);
    }
}

/// <summary>A drawing shown over the source video from <see cref="Start"/> to <see cref="End"/>.</summary>
internal sealed record DrawnLayer(long Start, long End, SketchLayer Layer)
{
    internal bool ShowsAt(long time) => time >= Start && time < End;
}

/// <summary>A rectangle of the source video that is covered over from <see cref="Start"/> to <see cref="End"/>.</summary>
internal sealed record HiddenArea(long Start, long End, Drawing.Rectangle Area)
{
    internal bool ShowsAt(long time) => time >= Start && time < End;
}

/// <summary>
/// Zooms, covered areas and drawings applied to every frame when an edited copy is saved. Covering and drawing
/// happen first, in the source picture, so they stay over the same content while the camera moves.
/// </summary>
internal sealed class VideoEffects(IReadOnlyList<ZoomSegment> zooms, IReadOnlyList<HiddenArea> hidden, IReadOnlyList<DrawnLayer>? drawings = null)
{
    // The same dark fill as "Hide part" in the screenshot editor: unlike a blur, it cannot be undone.
    internal static readonly (byte B, byte G, byte R) Cover = (24, 19, 16);

    private int[]? _columns;
    private int[]? _columnWeights;
    private byte[]? _scaled;

    internal IReadOnlyList<ZoomSegment> Zooms { get; } = zooms;
    internal IReadOnlyList<HiddenArea> Hidden { get; } = hidden;
    internal IReadOnlyList<DrawnLayer> Drawings { get; } = drawings ?? [];
    internal bool IsEmpty => Zooms.Count == 0 && Hidden.Count == 0 && Drawings.Count == 0;

    /// <summary>
    /// Times after <paramref name="from"/> and before <paramref name="until"/> where an unchanged source picture still
    /// looks different: every <paramref name="step"/> while a zoom is on, and where a cover or drawing starts or ends.
    /// </summary>
    internal IEnumerable<long> ChangesBetween(long from, long until, long step)
    {
        if (until - from < 2)
            return [];
        var times = new SortedSet<long>();
        foreach (var zoom in Zooms)
        {
            var first = Math.Max(from, zoom.Start);
            var last = Math.Min(until, zoom.End);
            for (var time = first; time < last; time += step)
                times.Add(time);
            // The frame where the camera is back out.
            times.Add(last);
        }
        foreach (var (start, end) in Hidden.Select(area => (area.Start, area.End)).Concat(Drawings.Select(drawing => (drawing.Start, drawing.End))))
        {
            times.Add(start);
            times.Add(end);
        }
        return times.GetViewBetween(from + 1, until - 1);
    }

    /// <summary>The part of a <paramref name="width"/> × <paramref name="height"/> frame shown at <paramref name="time"/>.</summary>
    internal ZoomView View(long time, int width, int height)
    {
        foreach (var zoom in Zooms)
        {
            if (time <= zoom.Start || time >= zoom.End)
                continue;
            var scale = zoom.ScaleAt(time);
            var (x, y) = zoom.CenterAt(time);
            if (double.IsNaN(x))
                (x, y) = (width / 2d, height / 2d);
            var shownWidth = width / scale;
            var shownHeight = height / scale;
            // The visible rectangle never leaves the frame, so zooming near an edge shows no empty border.
            return new ZoomView(Math.Clamp(x - shownWidth / 2, 0, width - shownWidth), Math.Clamp(y - shownHeight / 2, 0, height - shownHeight), scale);
        }
        return ZoomView.None;
    }

    /// <summary>
    /// The picture to save for <paramref name="frame"/>, shown at <paramref name="time"/> of the source. Returns the
    /// frame's own pixels when nothing applies; otherwise a buffer that is reused by the next call.
    /// </summary>
    internal byte[] Apply(VideoFrame frame, long time)
    {
        var pixels = frame.Pixels;
        var covered = false;
        foreach (var area in Hidden)
        {
            if (!area.ShowsAt(time))
                continue;
            var rectangle = Drawing.Rectangle.Intersect(area.Area, new Drawing.Rectangle(0, 0, frame.Width, frame.Height));
            if (rectangle.IsEmpty)
                continue;
            if (!covered)
            {
                // Decoders may hand out the same buffer again, so the source is never painted over.
                pixels = (byte[])pixels.Clone();
                covered = true;
            }
            Fill(pixels, frame.Stride, rectangle);
        }
        // Drawings go over covered areas and under the zoom, so they move and grow with the picture.
        foreach (var drawing in Drawings)
        {
            if (!drawing.ShowsAt(time))
                continue;
            if (!covered)
            {
                pixels = (byte[])pixels.Clone();
                covered = true;
            }
            drawing.Layer.BlendInto(pixels, frame.Width, frame.Height, frame.Stride);
        }

        var view = View(time, frame.Width, frame.Height);
        return view.IsZoomed ? Scale(pixels, frame.Width, frame.Height, view) : pixels;
    }

    private static void Fill(byte[] pixels, int stride, Drawing.Rectangle area)
    {
        for (var y = area.Top; y < area.Bottom; y++)
        {
            var row = pixels.AsSpan(y * stride + area.Left * 4, area.Width * 4);
            for (var x = 0; x < row.Length; x += 4)
            {
                row[x] = Cover.B;
                row[x + 1] = Cover.G;
                row[x + 2] = Cover.R;
                row[x + 3] = 255;
            }
        }
    }

    /// <summary>Stretches the visible rectangle back to the full frame with bilinear filtering.</summary>
    private byte[] Scale(byte[] source, int width, int height, ZoomView view)
    {
        var stride = width * 4;
        if (_scaled is null || _scaled.Length != stride * height)
            _scaled = new byte[stride * height];
        if (_columns is null || _columns.Length != width)
        {
            _columns = new int[width];
            _columnWeights = new int[width];
        }
        var columns = _columns;
        var columnWeights = _columnWeights!;
        // Weights are fixed point out of 256.
        for (var x = 0; x < width; x++)
        {
            var at = Math.Clamp(view.Left + (x + 0.5) / view.Scale - 0.5, 0, width - 1);
            var left = Math.Min((int)at, width - 2);
            columns[x] = Math.Max(left, 0) * 4;
            columnWeights[x] = width < 2 ? 0 : (int)((at - left) * 256);
        }
        var target = _scaled;
        Parallel.For(0, height, y =>
        {
            var at = Math.Clamp(view.Top + (y + 0.5) / view.Scale - 0.5, 0, height - 1);
            var top = Math.Max(Math.Min((int)at, height - 2), 0);
            var bottomWeight = height < 2 ? 0 : (int)((at - top) * 256);
            var topWeight = 256 - bottomWeight;
            var upper = top * stride;
            var lower = Math.Min(top + 1, height - 1) * stride;
            var output = y * stride;
            for (var x = 0; x < width; x++)
            {
                var column = columns[x];
                var right = columnWeights[x];
                var leftWeight = 256 - right;
                var next = width < 2 ? column : column + 4;
                for (var channel = 0; channel < 3; channel++)
                {
                    var upperValue = source[upper + column + channel] * leftWeight + source[upper + next + channel] * right;
                    var lowerValue = source[lower + column + channel] * leftWeight + source[lower + next + channel] * right;
                    target[output + x * 4 + channel] = (byte)((upperValue * topWeight + lowerValue * bottomWeight + 32768) >> 16);
                }
                target[output + x * 4 + 3] = 255;
            }
        });
        return target;
    }
}
