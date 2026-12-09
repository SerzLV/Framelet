using System.Threading;

namespace Framelet.Recording;

/// <summary>Makes new files from recordings: a GIF from an MP4, and a shorter copy of an MP4 or GIF.</summary>
internal static class VideoEditing
{
    /// <summary>Writes the pictures of an MP4 as a GIF with <paramref name="framesPerSecond"/> frames each second.</summary>
    internal static void Mp4ToGif(string source, string target, int framesPerSecond, IProgress<double>? progress = null,
        CancellationToken cancel = default)
    {
        Write(target, part =>
        {
            using var reader = Mp4Reader.OpenVideo(source);
            using var gif = new GifWriter(new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16),
                reader.Width, reader.Height);
            var interval = 10_000_000L / framesPerSecond;
            var next = 0L;
            var end = 0L;
            while (reader.ReadFrame() is { } frame)
            {
                cancel.ThrowIfCancellationRequested();
                end = Math.Max(end, frame.Time + (long)(10_000_000 / reader.FramesPerSecond));
                if (frame.Time + interval / 2 < next)
                    continue;
                gif.AddFrame(frame.Pixels, frame.Stride, frame.Time);
                next = Math.Max(next + interval, frame.Time + interval / 2);
                progress?.Report(Math.Clamp(frame.Time / (double)Math.Max(reader.Duration, 1), 0, 1));
            }
            gif.Finish(Math.Max(end, reader.Duration));
        });
    }

    /// <summary>Copies the part of an MP4 or GIF between <paramref name="start"/> and <paramref name="end"/> into a new file.</summary>
    internal static void Trim(string source, string target, TimeSpan start, TimeSpan end, IProgress<double>? progress = null,
        CancellationToken cancel = default)
    {
        if (end <= start)
            throw new ArgumentOutOfRangeException(nameof(end), "The end must come after the start.");
        Cut(source, target, [new TimeRange(start.Ticks, end.Ticks)], progress, cancel);
    }

    /// <summary>
    /// Joins the <paramref name="keep"/> parts of an MP4 or GIF, in order, into a new file. Everything between them is left out.
    /// </summary>
    internal static void Cut(string source, string target, IReadOnlyList<TimeRange> keep, IProgress<double>? progress = null,
        CancellationToken cancel = default, VideoEffects? effects = null)
    {
        if (keep.Count == 0 || keep.Any(part => part.End <= part.Start))
            throw new ArgumentException("Each part must end after it starts.", nameof(keep));
        for (var index = 1; index < keep.Count; index++)
        {
            if (keep[index].Start < keep[index - 1].End)
                throw new ArgumentException("The parts must be in order and must not overlap.", nameof(keep));
        }
        if (source.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            Write(target, part => CutGif(source, part, keep, effects, progress, cancel));
        else
            Write(target, part => CutMp4(source, part, keep, effects, progress, cancel));
    }

    /// <summary>
    /// The parts of <paramref name="start"/>..<paramref name="end"/> that remain once <paramref name="cuts"/> are removed.
    /// Slivers shorter than <paramref name="shortest"/> are dropped, since they would only flash for a frame.
    /// </summary>
    internal static List<TimeRange> KeptParts(long start, long end, IEnumerable<TimeRange> cuts, long shortest = 400_000)
    {
        var parts = new List<TimeRange>();
        var position = start;
        foreach (var cut in cuts.Where(cut => cut.End > cut.Start).OrderBy(cut => cut.Start))
        {
            if (cut.End <= position)
                continue;
            if (cut.Start >= end)
                break;
            if (cut.Start - position >= shortest)
                parts.Add(new TimeRange(position, cut.Start));
            position = Math.Max(position, cut.End);
        }
        if (end - position >= shortest)
            parts.Add(new TimeRange(position, end));
        return parts;
    }

    /// <summary>A free name next to <paramref name="source"/>: "clip-trimmed.mp4", "clip-trimmed-2.mp4" and so on.</summary>
    internal static string NewPath(string source, string suffix, string extension)
    {
        var folder = Path.GetDirectoryName(source)!;
        var stem = Path.GetFileNameWithoutExtension(source) + suffix;
        var path = Path.Combine(folder, stem + extension);
        for (var number = 2; File.Exists(path) || File.Exists(path + ".part"); number++)
            path = Path.Combine(folder, $"{stem}-{number}{extension}");
        return path;
    }

    private static void CutMp4(string source, string part, IReadOnlyList<TimeRange> keep, VideoEffects? effects, IProgress<double>? progress,
        CancellationToken cancel)
    {
        using var video = Mp4Reader.OpenVideo(source);
        using var sound = Mp4Reader.OpenSound(source);
        var fps = Math.Clamp((int)Math.Round(video.FramesPerSecond), 1, 120);
        // A file that does not say how long it is keeps the parts as chosen; reading simply stops at its last frame.
        var parts = video.Duration <= 0 ? keep.ToList()
            : keep.Select(range => range with { End = Math.Min(range.End, Math.Max(video.Duration, range.Start + 1)) }).ToList();
        var total = Math.Max(parts.Sum(range => range.Length), 1);
        using var writer = new Mp4Writer(part, video.Width, video.Height, fps, sound.HasSound, RecordingQuality.High);

        var offset = 0L;
        foreach (var (start, end) in parts)
        {
            video.Seek(start);
            VideoFrame? before = null;
            var wrote = false;
            while (video.ReadFrame() is { } frame && frame.Time < end)
            {
                cancel.ThrowIfCancellationRequested();
                if (frame.Time < start)
                {
                    // Decoding starts at the key frame before the cut; the picture on screen at the cut opens the part.
                    before = frame;
                    continue;
                }
                if (!wrote && before is not null && frame.Time > start)
                    writer.WriteFrame(Picture(before, start), before.Stride, offset);
                writer.WriteFrame(Picture(frame, frame.Time), frame.Stride, offset + frame.Time - start);
                wrote = true;
                progress?.Report(Math.Clamp((offset + frame.Time - start) / (double)total, 0, 1));
            }
            if (!wrote && before is not null)
                writer.WriteFrame(Picture(before, start), before.Stride, offset);

            if (sound.HasSound)
            {
                sound.Seek(start);
                while (sound.ReadSound() is { } chunk && chunk.Time < end)
                {
                    cancel.ThrowIfCancellationRequested();
                    var from = Math.Max(chunk.Time, start);
                    var to = Math.Min(chunk.Time + chunk.Duration, end);
                    if (to <= from)
                        continue;
                    var skip = (int)((from - chunk.Time) * Mp4Writer.AudioRate / 10_000_000) * Mp4Writer.AudioChannels;
                    var take = (int)((to - from) * Mp4Writer.AudioRate / 10_000_000) * Mp4Writer.AudioChannels;
                    take = Math.Min(take, chunk.Samples.Length - skip);
                    if (take > 0)
                        writer.WriteAudio(chunk.Samples.AsSpan(skip, take), offset + from - start);
                }
            }
            offset += end - start;
        }
        writer.Finish();

        byte[] Picture(VideoFrame frame, long time) => effects?.Apply(frame, time) ?? frame.Pixels;
    }

    private static void CutGif(string source, string part, IReadOnlyList<TimeRange> keep, VideoEffects? effects, IProgress<double>? progress,
        CancellationToken cancel)
    {
        // A GIF keeps one frame on screen for as long as nothing changes. Moving the camera needs pictures in between,
        // so while the camera moves a held frame is shown again at this rate, and once more where a cover or drawing
        // appears or goes.
        const long effectStep = 10_000_000 / 15;
        GifWriter? gif = null;
        try
        {
            var total = Math.Max(keep.Sum(range => range.Length), 1);
            var offset = 0L;
            foreach (var (start, end) in keep)
            {
                VideoFrame? shown = null;
                var shownFrom = start;
                foreach (var frame in GifFrames.Read(source, cancel))
                {
                    if (frame.Time >= end)
                        break;
                    if (frame.Time <= start)
                    {
                        // The picture on screen at the cut opens the part.
                        shown = frame;
                        continue;
                    }
                    if (shown is not null)
                        Show(shown, shownFrom, frame.Time, offset - start);
                    shown = frame;
                    shownFrom = frame.Time;
                    progress?.Report(Math.Clamp((offset + frame.Time - start) / (double)total, 0, 1));
                }
                if (shown is not null)
                    Show(shown, shownFrom, end, offset - start);
                offset += end - start;
            }
            if (gif is null)
                throw new InvalidDataException("The GIF has no frames.");
            gif.Finish(offset);
        }
        finally
        {
            gif?.Dispose();
        }

        // Shows the frame from source time "from" until "until"; "shift" turns source times into times of the copy.
        void Show(VideoFrame frame, long from, long until, long shift)
        {
            Add(frame, from, from + shift);
            if (effects is null || effects.IsEmpty)
                return;
            foreach (var time in effects.ChangesBetween(from, until, effectStep))
            {
                cancel.ThrowIfCancellationRequested();
                Add(frame, time, time + shift);
            }
        }

        void Add(VideoFrame frame, long sourceTime, long time)
        {
            gif ??= new GifWriter(new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16),
                frame.Width, frame.Height);
            gif.AddFrame(effects?.Apply(frame, sourceTime) ?? frame.Pixels, frame.Stride, time);
        }
    }

    /// <summary>Writes into a ".part" file and renames it when complete, so a failed edit never leaves a broken video.</summary>
    private static void Write(string target, Action<string> write)
    {
        var part = target + ".part";
        try
        {
            write(part);
            File.Move(part, target, overwrite: false);
        }
        catch
        {
            try
            {
                File.Delete(part);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.WriteLine(ex);
            }
            throw;
        }
    }
}

/// <summary>A stretch of a recording, in 100-nanosecond ticks from its start.</summary>
internal readonly record struct TimeRange(long Start, long End)
{
    internal long Length => End - Start;
}
