using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Drawing = System.Drawing;

namespace Framelet.Recording;

internal enum RecordingFormat { Mp4, Gif }

/// <summary>How much detail an MP4 keeps: Compact halves the bitrate, High doubles it.</summary>
internal enum RecordingQuality { Compact, Standard, High }

internal sealed record RecordingOptions(Drawing.Rectangle Bounds, RecordingFormat Format, bool Microphone, bool SystemAudio,
    int Mp4FramesPerSecond = 30, int GifFramesPerSecond = 15, RecordingQuality Quality = RecordingQuality.Standard,
    bool HighlightPointer = false)
{
    internal static readonly int[] Mp4Rates = [30, 60];
    internal static readonly int[] GifRates = [10, 15, 20];

    internal bool HasAudio => Format == RecordingFormat.Mp4 && (Microphone || SystemAudio);

    internal int FramesPerSecond => Format == RecordingFormat.Gif
        ? Supported(GifFramesPerSecond, GifRates, 15)
        : Supported(Mp4FramesPerSecond, Mp4Rates, 30);

    private static int Supported(int value, int[] allowed, int fallback) => allowed.Contains(value) ? value : fallback;
}

/// <summary>A saved recording. <paramref name="Track"/> is where the pointer went and clicked, for zooming in later.</summary>
internal sealed record RecordingResult(string Path, TimeSpan Duration, long Size, RecordingTrack? Track = null);

/// <summary>
/// Records an area of the screen into an MP4 or GIF file. One thread takes pictures at a steady rate, another encodes
/// them together with the mixed sound. When encoding falls behind, pictures are skipped rather than delayed, so the
/// recording keeps real time.
/// </summary>
internal sealed partial class ScreenRecorder
{
    // Sound that arrives later than this after its moment is left out; WASAPI usually delivers within 20 ms.
    private const long AudioLatency = 2_500_000;
    private readonly RecordingOptions _options;
    private readonly string _path;
    private readonly string _partPath;
    private readonly RecordingClock _clock = new();
    private readonly BlockingCollection<Frame> _frames = new(8);
    private readonly TaskCompletionSource _encoderReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _encoderDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<AudioCapture> _audio = [];
    private readonly AudioMixer? _mixer;
    private Thread? _captureThread;
    private volatile bool _stopping;
    private volatile bool _discard;
    private volatile GifWriter? _gif;
    private volatile SketchLayer? _sketch;
    // Written only by the capture thread, and read after it has stopped.
    private RecordingTrack? _track;
    private Exception? _failure;

    private ScreenRecorder(RecordingOptions options, string path)
    {
        _options = options;
        _path = path;
        _partPath = path + ".part";
        if (options.HasAudio)
            _mixer = new AudioMixer(2);
    }

    /// <summary>Raised on a background thread when the recording stops because of an error.</summary>
    internal event Action<Exception>? Failed;

    /// <summary>Raised on a background thread when the microphone or speakers stop working; the recording continues without them.</summary>
    internal event Action<AudioSourceKind>? AudioLost;

    internal bool IsPaused => _clock.IsPaused;
    internal TimeSpan Elapsed => TimeSpan.FromTicks(_clock.Elapsed);
    internal RecordingOptions Options => _options;
    internal int FramesCaptured { get; private set; }
    internal int FramesDropped { get; private set; }
    /// <summary>Total time spent copying the screen, in 100 ns units.</summary>
    internal long GrabTime { get; private set; }

    /// <summary>Drawings over the area that go into the following frames; null for none.</summary>
    internal SketchLayer? Sketch
    {
        get => _sketch;
        set => _sketch = value;
    }

    /// <summary>How large the file being written is now, in bytes; 0 when Windows cannot tell.</summary>
    internal long FileSize
    {
        get
        {
            // A GIF is written through a buffer, so the writer knows the size before Windows does.
            if (_gif is { } gif)
                return gif.Length;
            try
            {
                var file = new FileInfo(_partPath);
                return file.Exists ? file.Length : 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return 0;
            }
        }
    }

    /// <summary>Opens the sound devices and the output file, then starts recording.</summary>
    internal static async Task<ScreenRecorder> StartAsync(RecordingOptions options, string path)
    {
        var recorder = new ScreenRecorder(options, path);
        try
        {
            if (options.HasAudio && options.Microphone)
                recorder._audio.Add(await AudioCapture.StartAsync(AudioSourceKind.Microphone, recorder.SoundFrom(0)));
            if (options.HasAudio && options.SystemAudio)
                recorder._audio.Add(await AudioCapture.StartAsync(AudioSourceKind.Speakers, recorder.SoundFrom(1)));
            foreach (var capture in recorder._audio)
                capture.Lost += kind => recorder.AudioLost?.Invoke(kind);

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            new Thread(recorder.Encode) { IsBackground = true, Name = "Framelet recording encoder" }.Start();
            await recorder._encoderReady.Task;

            recorder._clock.Start();
            recorder._captureThread = new Thread(recorder.CaptureFrames)
            {
                IsBackground = true, Name = "Framelet recording capture", Priority = ThreadPriority.AboveNormal
            };
            recorder._captureThread.Start();
            return recorder;
        }
        catch
        {
            await recorder.DiscardAsync();
            throw;
        }
    }

    internal void Pause() => _clock.Pause();
    internal void Resume() => _clock.Resume();

    /// <summary>Finishes the file and returns where it is.</summary>
    internal async Task<RecordingResult> StopAsync()
    {
        await EndAsync();
        if (_failure is not null)
        {
            TryDelete(_partPath);
            throw _failure;
        }
        File.Move(_partPath, _path, overwrite: false);
        return new RecordingResult(_path, Elapsed, new FileInfo(_path).Length, _track);
    }

    /// <summary>Stops without keeping anything.</summary>
    internal async Task DiscardAsync()
    {
        _discard = true;
        await EndAsync();
        TryDelete(_partPath);
    }

    private async Task EndAsync()
    {
        _clock.Stop();
        _stopping = true;
        await Task.Run(() => _captureThread?.Join());
        _frames.CompleteAdding();
        if (_encoderReady.Task.IsCompleted)
            await _encoderDone.Task;
        foreach (var capture in _audio)
            capture.Dispose();
        _audio.Clear();
    }

    private Action<float[], int, int, long> SoundFrom(int source) => (samples, channels, rate, time) =>
    {
        if (_clock.Position(time) is { } position)
            _mixer?.Add(source, samples, channels, rate, position);
    };

    private void CaptureFrames()
    {
        TimeBeginPeriod(1);
        // Keep the monitor awake: Windows stops drawing a sleeping screen, and the recording would freeze.
        const uint continuous = 0x80000000, displayRequired = 0x2, systemRequired = 0x1;
        SetThreadExecutionState(continuous | displayRequired | systemRequired);
        try
        {
            using var grabber = new FrameGrabber(_options.Bounds) { HighlightPointer = _options.HighlightPointer };
            var interval = 10_000_000L / _options.FramesPerSecond;
            var next = 0L;
            var length = grabber.Stride * grabber.Height;
            var track = _track = new RecordingTrack(grabber.Width, grabber.Height);
            while (!_stopping)
            {
                if (_clock.IsPaused)
                {
                    Thread.Sleep(10);
                    continue;
                }
                var position = _clock.Elapsed;
                if (position < next)
                {
                    Thread.Sleep((int)Math.Max(1, (next - position) / 10_000));
                    continue;
                }

                var started = RecordingClock.Now();
                grabber.Sketch = _sketch;
                var pixels = grabber.Grab(cursor: true);
                GrabTime += RecordingClock.Now() - started;
                if (grabber.Pointer is { Visible: true } pointer)
                {
                    if (pointer.LeftClick || pointer.RightClick)
                        track.AddClick(position, pointer.X, pointer.Y, right: !pointer.LeftClick);
                    else
                        track.AddPosition(position, pointer.X, pointer.Y);
                }
                var copy = ArrayPool<byte>.Shared.Rent(length);
                pixels.CopyTo(copy);
                FramesCaptured++;
                if (!_frames.TryAdd(new Frame(copy, position)))
                {
                    ArrayPool<byte>.Shared.Return(copy);
                    FramesDropped++;
                }
                next = Math.Max(next + interval, position + interval / 2);
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
        finally
        {
            TimeEndPeriod(1);
            SetThreadExecutionState(continuous);
        }
    }

    private void Encode()
    {
        Mp4Writer? video = null;
        GifWriter? gif = null;
        try
        {
            var bounds = _options.Bounds;
            if (_options.Format == RecordingFormat.Gif)
                _gif = gif = new GifWriter(new FileStream(_partPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16), bounds.Width, bounds.Height);
            else
                video = new Mp4Writer(_partPath, bounds.Width, bounds.Height, _options.FramesPerSecond, _mixer is not null, _options.Quality);
        }
        catch (Exception ex)
        {
            video?.Dispose();
            gif?.Dispose();
            Trace.WriteLine(ex);
            _encoderReady.TrySetException(new UserFacingException("RecordFileFailed"));
            _encoderDone.TrySetResult();
            return;
        }

        _encoderReady.TrySetResult();
        var stride = _options.Bounds.Width * 4;
        try
        {
            while (!_frames.IsCompleted)
            {
                if (_frames.TryTake(out var frame, 40))
                {
                    try
                    {
                        if (!_discard && _failure is null)
                        {
                            video?.WriteFrame(frame.Pixels, stride, frame.Time);
                            gif?.AddFrame(frame.Pixels, stride, frame.Time);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(frame.Pixels);
                    }
                }
                if (video is not null && _mixer is not null && !_discard)
                    WriteSound(video, _clock.Elapsed - AudioLatency);
            }

            if (_discard || _failure is not null)
                return;
            var end = _clock.Elapsed;
            if (video is not null)
            {
                if (_mixer is not null)
                {
                    // Give the devices a moment to deliver the last packets before closing the track.
                    Thread.Sleep(300);
                    WriteSound(video, end);
                }
                video.Finish();
            }
            gif?.Finish(end);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
        finally
        {
            video?.Dispose();
            _gif = null;
            gif?.Dispose();
            _encoderDone.TrySetResult();
        }
    }

    private void WriteSound(Mp4Writer video, long upTo)
    {
        var samples = _mixer!.Read(upTo, out var start);
        if (samples.Length > 0)
            video.WriteAudio(samples, start);
    }

    private void Fail(Exception ex)
    {
        Trace.WriteLine(ex);
        if (Interlocked.CompareExchange(ref _failure, ex is UserFacingException ? ex : new UserFacingException("RecordFailed"), null) is null)
        {
            _stopping = true;
            Failed?.Invoke(_failure);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
        }
    }

    private readonly record struct Frame(byte[] Pixels, long Time);

    [LibraryImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static partial int TimeBeginPeriod(int milliseconds);

    [LibraryImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static partial int TimeEndPeriod(int milliseconds);

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);
}
