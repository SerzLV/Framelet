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
        if (source.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            Write(target, part => TrimGif(source, part, start.Ticks, end.Ticks, progress, cancel));
        else
            Write(target, part => TrimMp4(source, part, start.Ticks, end.Ticks, progress, cancel));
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

    private static void TrimMp4(string source, string part, long start, long end, IProgress<double>? progress, CancellationToken cancel)
    {
        using var video = Mp4Reader.OpenVideo(source);
        using var sound = Mp4Reader.OpenSound(source);
        var fps = Math.Clamp((int)Math.Round(video.FramesPerSecond), 1, 120);
        end = Math.Min(end, video.Duration);
        using var writer = new Mp4Writer(part, video.Width, video.Height, fps, sound.HasSound, RecordingQuality.High);
        var length = Math.Max(end - start, 1);

        video.Seek(start);
        VideoFrame? before = null;
        var wrote = false;
        while (video.ReadFrame() is { } frame && frame.Time < end)
        {
            cancel.ThrowIfCancellationRequested();
            if (frame.Time < start)
            {
                // Decoding starts at the key frame before the cut; the picture on screen at the cut opens the copy.
                before = frame;
                continue;
            }
            if (!wrote && before is not null && frame.Time > start)
                writer.WriteFrame(before.Pixels, before.Stride, 0);
            writer.WriteFrame(frame.Pixels, frame.Stride, frame.Time - start);
            wrote = true;
            progress?.Report(Math.Clamp((frame.Time - start) / (double)length, 0, 1));
        }
        if (!wrote && before is not null)
            writer.WriteFrame(before.Pixels, before.Stride, 0);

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
                    writer.WriteAudio(chunk.Samples.AsSpan(skip, take), from - start);
            }
        }
        writer.Finish();
    }

    private static void TrimGif(string source, string part, long start, long end, IProgress<double>? progress, CancellationToken cancel)
    {
        GifWriter? gif = null;
        try
        {
            VideoFrame? before = null;
            foreach (var frame in GifFrames.Read(source, cancel))
            {
                if (frame.Time >= end)
                    break;
                if (frame.Time <= start)
                {
                    before = frame;
                    continue;
                }
                gif ??= Open(frame, before);
                gif.AddFrame(frame.Pixels, frame.Stride, frame.Time - start);
                progress?.Report(Math.Clamp((frame.Time - start) / (double)(end - start), 0, 1));
            }
            gif ??= before is not null ? Open(before, before) : throw new InvalidDataException("The GIF has no frames.");
            gif.Finish(end - start);
        }
        finally
        {
            gif?.Dispose();
        }

        GifWriter Open(VideoFrame first, VideoFrame? shownAtStart)
        {
            var writer = new GifWriter(new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16),
                first.Width, first.Height);
            if (shownAtStart is not null)
                writer.AddFrame(shownAtStart.Pixels, shownAtStart.Stride, 0);
            return writer;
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
