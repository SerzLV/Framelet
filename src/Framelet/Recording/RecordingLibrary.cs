using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static Framelet.Recording.MediaFoundation;

namespace Framelet.Recording;

internal sealed record RecordingInfo(int Width, int Height, TimeSpan Duration);

/// <summary>
/// The screen recordings shown in history: MP4 and GIF files in the recordings folder. Their size and length are read
/// once and kept in a small index, so opening history does not decode every video again.
/// </summary>
internal sealed class RecordingLibrary(string folder, string indexPath)
{
    private const int ThumbnailWidth = 420;
    private const int ThumbnailHeight = 240;
    private readonly object _gate = new();
    private Dictionary<string, Entry>? _index;
    // Replaced as a whole, never changed in place, so Contains can read it without waiting for a long Load.
    private volatile string[] _folders = [folder];

    /// <summary>Where new recordings are saved.</summary>
    internal string Folder { get; private set; } = folder;

    /// <summary>Saves new recordings to <paramref name="current"/> and keeps listing the folders used before.</summary>
    internal void Configure(string current, IReadOnlyCollection<string> listed)
    {
        // No lock: the interface thread calls this and must not wait for a Load that is probing videos.
        Folder = current;
        _folders = listed.Append(current).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static bool IsRecording(string path)
        => Path.GetExtension(path) is { } extension
           && (extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || extension.Equals(".gif", StringComparison.OrdinalIgnoreCase));

    /// <summary>True for a recording that sits directly in one of the recordings folders.</summary>
    internal bool Contains(string path)
    {
        if (!IsRecording(path))
            return false;
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        var folders = _folders;
        return folders.Any(folder => string.Equals(directory, Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
            StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Lists the recordings made after <paramref name="clearedUtc"/>; files that cannot be read are left out.</summary>
    internal IReadOnlyList<HistoryItem> Load(DateTime? clearedUtc)
    {
        lock (_gate)
        {
            var index = ReadIndex();
            var items = new List<HistoryItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var changed = false;
            var files = new List<FileInfo>();
            var folders = _folders;
            foreach (var folder in folders)
            {
                try
                {
                    files.AddRange(new DirectoryInfo(folder).GetFiles());
                }
                catch (DirectoryNotFoundException)
                {
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.WriteLine(ex);
                }
            }

            foreach (var file in files)
            {
                if (!IsRecording(file.Name) || seen.Contains(file.FullName))
                    continue;
                seen.Add(file.FullName);
                if (clearedUtc is { } cutoff && file.CreationTimeUtc <= cutoff)
                    continue;
                if (Describe(file, index, ref changed) is { } item)
                    items.Add(item);
            }
            foreach (var gone in index.Keys.Where(path => !seen.Contains(path)).ToArray())
            {
                index.Remove(gone);
                changed = true;
            }
            if (changed)
                WriteIndex(index);
            RemoveOldTracks(seen);
            return items;
        }
    }

    private string TracksFolder => Path.Combine(Path.GetDirectoryName(indexPath)!, "RecordingTracks");

    /// <summary>
    /// Where the pointer track of <paramref name="video"/> is kept. It is named after the file's NTFS identity rather
    /// than its name, so renaming or moving the video on the same drive, even in Explorer, keeps its track.
    /// </summary>
    internal string? TrackPath(string video) => FileIdentity(video) is { } id ? Path.Combine(TracksFolder, id + ".json") : null;

    internal void SaveTrack(string video, RecordingTrack track)
    {
        try
        {
            if (TrackPath(video) is { } path)
                track.Save(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without a track the recording still works; only zooming in on clicks is not offered.
            Trace.WriteLine(ex);
        }
    }

    internal RecordingTrack? LoadTrack(string video) => TrackPath(video) is { } path ? RecordingTrack.Load(path) : null;

    /// <summary>
    /// Removes tracks of recordings that are gone. Only tracks a month old are looked at, so a video that sits in the
    /// Recycle Bin for a while still has its track when it is restored.
    /// </summary>
    private void RemoveOldTracks(IEnumerable<string> recordings)
    {
        try
        {
            var folder = new DirectoryInfo(TracksFolder);
            if (!folder.Exists)
                return;
            var old = folder.GetFiles("*.json").Where(file => file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30)).ToArray();
            if (old.Length == 0)
                return;
            var kept = recordings.Select(FileIdentity).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in old.Where(file => !kept.Contains(Path.GetFileNameWithoutExtension(file.Name))))
                file.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
        }
    }

    /// <summary>The volume serial number and file index of <paramref name="path"/>, or null when Windows does not give one.</summary>
    internal static string? FileIdentity(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(handle, out var info)
                ? $"{info.VolumeSerialNumber:x8}-{info.FileIndexHigh:x8}{info.FileIndexLow:x8}"
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal long CreationTime;
        internal long LastAccessTime;
        internal long LastWriteTime;
        internal uint VolumeSerialNumber;
        internal uint FileSizeHigh;
        internal uint FileSizeLow;
        internal uint NumberOfLinks;
        internal uint FileIndexHigh;
        internal uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out FileInformation information);

    /// <summary>The history entry for one recording, such as the one just saved; null when it cannot be read.</summary>
    internal HistoryItem? Read(string path)
    {
        lock (_gate)
        {
            var index = ReadIndex();
            var changed = false;
            var item = Describe(new FileInfo(path), index, ref changed);
            if (changed)
                WriteIndex(index);
            return item;
        }
    }

    internal static BitmapSource ReadThumbnail(HistoryItem item)
    {
        if (item.FilePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            return ReadMp4Frame(item.FilePath, ThumbnailWidth);

        // Framelet stores the first two frames of a GIF whole. Recordings made before version 1.4 start with a black one.
        using var stream = new FileStream(item.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnDemand);
        BitmapSource picture = decoder.Frames[0];
        if (decoder.Frames.Count > 1 && decoder.Frames[1] is { } second
            && second.PixelWidth == picture.PixelWidth && second.PixelHeight == picture.PixelHeight)
        {
            var bgra = new FormatConvertedBitmap(picture, PixelFormats.Bgra32, null, 0);
            var pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
            bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);
            if (IsBlack(pixels))
                picture = second;
        }
        var scale = Math.Min(1, Math.Min(ThumbnailWidth / (double)picture.PixelWidth, ThumbnailHeight / (double)picture.PixelHeight));
        var thumbnail = new WriteableBitmap(scale < 1 ? new TransformedBitmap(picture, new ScaleTransform(scale, scale)) : picture);
        thumbnail.Freeze();
        return thumbnail;
    }

    /// <summary>Reads the length and frame size of an MP4 file.</summary>
    internal static RecordingInfo ProbeMp4(string path)
    {
        using var session = Start();
        Check(MFCreateSourceReaderFromURL(path, null, out var reader));
        try
        {
            Check(reader.GetPresentationAttribute(MediaSource, PresentationDuration, out var duration));
            Check(reader.GetNativeMediaType(FirstVideoStream, 0, out var native));
            try
            {
                Check(native.GetUINT64(FrameSize, out var size));
                return new RecordingInfo((int)(size >> 32), (int)(size & 0xFFFFFFFF), TimeSpan.FromTicks((long)duration.Value));
            }
            finally
            {
                Marshal.ReleaseComObject(native);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(reader);
        }
    }

    /// <summary>Decodes the first frame of an MP4 file, scaled down to at most <paramref name="maximumWidth"/> pixels.</summary>
    private static byte[] CopyFrame(IMFSample sample, int width, int height, int stride) => DecodedFrames.Copy(sample, width, height, stride);

    /// <summary>
    /// True for a black frame. H.264 leaves faint noise in it, and the mouse pointer is drawn on top, so a few bright pixels are allowed.
    /// </summary>
    private static bool IsBlack(ReadOnlySpan<byte> bgra)
    {
        var allowed = Math.Max(bgra.Length / 400, 1500);
        for (var index = 0; index < bgra.Length; index += 4)
            if ((bgra[index] > 24 || bgra[index + 1] > 24 || bgra[index + 2] > 24) && --allowed < 0)
                return false;
        return true;
    }

    internal static unsafe BitmapSource ReadMp4Frame(string path, int maximumWidth = int.MaxValue)
    {
        using var session = Start();
        var attributes = CreateAttributes(1);
        Check(attributes.SetUINT32(EnableVideoProcessing, 1));
        Check(MFCreateSourceReaderFromURL(path, attributes, out var reader));
        IMFSample? sample = null;
        try
        {
            Check(reader.GetNativeMediaType(FirstVideoStream, 0, out var native));
            Check(native.GetUINT64(FrameSize, out var size));
            Marshal.ReleaseComObject(native);
            var width = (int)(size >> 32);
            var height = (int)(size & 0xFFFFFFFF);

            var rgb = CreateMediaType();
            Check(rgb.SetGUID(MajorType, MediaTypeVideo));
            Check(rgb.SetGUID(Subtype, VideoFormatRgb32));
            Check(reader.SetCurrentMediaType(FirstVideoStream, IntPtr.Zero, rgb));
            Check(reader.GetCurrentMediaType(FirstVideoStream, out var current));
            var stride = current.GetUINT32(DefaultStride, out var value) >= 0 ? value : width * 4;
            Marshal.ReleaseComObject(current);

            // Recordings made before version 1.4 start with a black frame, so the first frame with a picture is shown.
            const int endOfStream = 0x2;
            byte[]? pixels = null;
            for (var attempt = 0; attempt < 30; attempt++)
            {
                Check(reader.ReadSample(FirstVideoStream, 0, out _, out var flags, out _, out sample));
                if (sample is null)
                {
                    if ((flags & endOfStream) != 0)
                        break;
                    continue;
                }
                pixels = CopyFrame(sample, width, height, stride);
                Marshal.ReleaseComObject(sample);
                sample = null;
                if (!IsBlack(pixels))
                    break;
            }
            if (pixels is null)
                throw new InvalidDataException("The MP4 has no video frames.");

            BitmapSource frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
            if (width > maximumWidth)
            {
                var scale = maximumWidth / (double)width;
                frame = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
                frame = new WriteableBitmap(frame);
            }
            frame.Freeze();
            return frame;
        }
        finally
        {
            if (sample is not null)
                Marshal.ReleaseComObject(sample);
            Marshal.ReleaseComObject(reader);
        }
    }

    /// <summary>Reads the screen size of a GIF and adds up its frame delays.</summary>
    internal static RecordingInfo ProbeGif(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if (decoder.Frames.Count == 0)
            throw new InvalidDataException("The GIF has no frames.");
        var screen = decoder.Metadata as BitmapMetadata;
        var width = Convert.ToInt32(screen?.GetQuery("/logscrdesc/Width") ?? decoder.Frames[0].PixelWidth);
        var height = Convert.ToInt32(screen?.GetQuery("/logscrdesc/Height") ?? decoder.Frames[0].PixelHeight);
        var centiseconds = 0L;
        foreach (var frame in decoder.Frames)
        {
            var delay = Convert.ToInt32((frame.Metadata as BitmapMetadata)?.GetQuery("/grctlext/Delay") ?? 0);
            // Browsers show a frame without a delay for a tenth of a second.
            centiseconds += delay > 0 ? delay : 10;
        }
        return new RecordingInfo(width, height, TimeSpan.FromMilliseconds(centiseconds * 10));
    }

    private static HistoryItem? Describe(FileInfo file, Dictionary<string, Entry> index, ref bool changed)
    {
        try
        {
            if (!file.Exists)
                return null;
            var path = file.FullName;
            if (!index.TryGetValue(path, out var entry) || entry.Size != file.Length || entry.WrittenUtc != file.LastWriteTimeUtc)
            {
                entry = Probe(file);
                index[path] = entry;
                changed = true;
            }
            // A file that could not be decoded is remembered with no size, so it is not decoded again until it changes.
            if (entry.Width <= 0 || entry.Height <= 0)
                return null;
            return new HistoryItem(path, file.CreationTimeUtc, entry.Width, entry.Height, HistoryKind.Video,
                TimeSpan.FromTicks(entry.DurationTicks), entry.Size);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file that is still being written or is locked; it appears once it can be read.
            Trace.WriteLine(ex);
            return null;
        }
    }

    private static Entry Probe(FileInfo file)
    {
        try
        {
            var info = file.FullName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? ProbeMp4(file.FullName) : ProbeGif(file.FullName);
            return new Entry(file.Length, file.LastWriteTimeUtc, info.Width, info.Height, info.Duration.Ticks);
        }
        catch (Exception ex) when (ex is COMException or NotSupportedException or FormatException or InvalidDataException
                                       or ArgumentException or InvalidCastException or OverflowException)
        {
            Trace.WriteLine(ex);
            return new Entry(file.Length, file.LastWriteTimeUtc, 0, 0, 0);
        }
    }

    private Dictionary<string, Entry> ReadIndex()
    {
        if (_index is not null)
            return _index;
        try
        {
            if (File.Exists(indexPath))
                _index = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(indexPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.WriteLine(ex);
        }
        return _index = new Dictionary<string, Entry>(_index ?? [], StringComparer.OrdinalIgnoreCase);
    }

    private void WriteIndex(Dictionary<string, Entry> index)
    {
        try
        {
            HistoryStore.AtomicWrite(indexPath, stream => JsonSerializer.Serialize(stream, index));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The index only saves time; history still works without it.
            Trace.WriteLine(ex);
        }
    }

    private sealed record Entry(long Size, DateTime WrittenUtc, int Width, int Height, long DurationTicks);
}
