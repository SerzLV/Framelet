using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static Framelet.Recording.MediaFoundation;

namespace Framelet.Recording;

/// <summary>One decoded picture: top-down BGRA rows of <see cref="Width"/> × 4 bytes, shown from <see cref="Time"/> (100 ns units).</summary>
internal sealed record VideoFrame(byte[] Pixels, int Width, int Height, long Time)
{
    internal int Stride => Width * 4;

    internal BitmapSource ToBitmap(int maximumWidth = int.MaxValue)
    {
        BitmapSource bitmap = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, Pixels, Stride);
        if (Width > maximumWidth)
        {
            var scale = maximumWidth / (double)Width;
            bitmap = new WriteableBitmap(new TransformedBitmap(bitmap, new ScaleTransform(scale, scale)));
        }
        bitmap.Freeze();
        return bitmap;
    }
}

/// <summary>Sound decoded from an MP4: interleaved 16-bit stereo samples at 48 kHz, starting at <see cref="Time"/>.</summary>
internal sealed record SoundChunk(short[] Samples, long Time)
{
    internal long Duration => Samples.Length / Mp4Writer.AudioChannels * 10_000_000L / Mp4Writer.AudioRate;
}

/// <summary>Decodes the pictures or the sound of an MP4 file in order, with Media Foundation.</summary>
internal sealed class Mp4Reader : IDisposable
{
    private const int EndOfStream = 0x2;
    private readonly IDisposable _session;
    private readonly int _stream;
    private readonly int _stride;
    private IMFSourceReader? _reader;

    private Mp4Reader(string path, bool sound)
    {
        _session = Start();
        try
        {
            var attributes = CreateAttributes(1);
            Check(attributes.SetUINT32(EnableVideoProcessing, 1));
            Check(MFCreateSourceReaderFromURL(path, attributes, out var reader));
            Marshal.ReleaseComObject(attributes);
            _reader = reader;
            Check(reader.GetPresentationAttribute(MediaSource, PresentationDuration, out var duration));
            Duration = (long)duration.Value;

            Check(reader.GetNativeMediaType(FirstVideoStream, 0, out var video));
            Check(video.GetUINT64(FrameSize, out var size));
            Width = (int)(size >> 32);
            Height = (int)(size & 0xFFFFFFFF);
            FramesPerSecond = video.GetUINT64(FrameRate, out var rate) >= 0 && (rate & 0xFFFFFFFF) > 0
                ? (double)(rate >> 32) / (rate & 0xFFFFFFFF) : 30;
            Marshal.ReleaseComObject(video);
            HasSound = reader.GetNativeMediaType(FirstAudioStream, 0, out var native) >= 0;
            if (HasSound)
                Marshal.ReleaseComObject(native);

            // Only the stream being read is decoded. A silent recording has no sound stream to turn off.
            if (sound)
                Check(reader.SetStreamSelection(FirstVideoStream, 0));
            else if (HasSound)
                Check(reader.SetStreamSelection(FirstAudioStream, 0));
            if (sound)
            {
                _stream = FirstAudioStream;
                if (!HasSound)
                    return;
                var pcm = CreateMediaType();
                Check(pcm.SetGUID(MajorType, MediaTypeAudio));
                Check(pcm.SetGUID(Subtype, AudioFormatPcm));
                Check(pcm.SetUINT32(AudioBitsPerSample, 16));
                Check(pcm.SetUINT32(AudioSamplesPerSecond, Mp4Writer.AudioRate));
                Check(pcm.SetUINT32(AudioChannelCount, Mp4Writer.AudioChannels));
                Check(reader.SetCurrentMediaType(FirstAudioStream, IntPtr.Zero, pcm));
                Marshal.ReleaseComObject(pcm);
            }
            else
            {
                _stream = FirstVideoStream;
                var rgb = CreateMediaType();
                Check(rgb.SetGUID(MajorType, MediaTypeVideo));
                Check(rgb.SetGUID(Subtype, VideoFormatRgb32));
                Check(reader.SetCurrentMediaType(FirstVideoStream, IntPtr.Zero, rgb));
                Marshal.ReleaseComObject(rgb);
                Check(reader.GetCurrentMediaType(FirstVideoStream, out var current));
                _stride = current.GetUINT32(DefaultStride, out var stride) >= 0 ? stride : Width * 4;
                Marshal.ReleaseComObject(current);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Opens the pictures of an MP4 file.</summary>
    internal static Mp4Reader OpenVideo(string path) => new(path, sound: false);

    /// <summary>Opens the sound of an MP4 file; <see cref="HasSound"/> is false for a silent recording.</summary>
    internal static Mp4Reader OpenSound(string path) => new(path, sound: true);

    internal int Width { get; }
    internal int Height { get; }
    internal double FramesPerSecond { get; }
    internal bool HasSound { get; }

    /// <summary>The length of the file, in 100 ns units.</summary>
    internal long Duration { get; }

    /// <summary>Moves to <paramref name="time"/>. Pictures start again from the key frame before it.</summary>
    internal unsafe void Seek(long time)
    {
        _readAhead = null;
        _lastShown = null;
        var reader = _reader ?? throw new ObjectDisposedException(nameof(Mp4Reader));
        var position = new PropVariant { Type = 20, Value = (ulong)Math.Max(0, time) };
        Check(reader.SetCurrentPosition(Guid.Empty, (IntPtr)(&position)));
    }

    // What FrameAt showed last and the picture it read past, so playing forward needs no seeking.
    private VideoFrame? _lastShown;
    private VideoFrame? _readAhead;
    private static readonly long ReadOnwards = TimeSpan.FromSeconds(2).Ticks;

    /// <summary>The next picture, or null at the end of the file.</summary>
    internal VideoFrame? ReadFrame()
    {
        while (ReadSample(out var time) is { } sample)
        {
            try
            {
                return new VideoFrame(CopyPixels(sample), Width, Height, time);
            }
            finally
            {
                Marshal.ReleaseComObject(sample);
            }
        }
        return null;
    }

    /// <summary>The next piece of sound, or null at the end of the file.</summary>
    internal SoundChunk? ReadSound()
    {
        if (!HasSound)
            return null;
        while (ReadSample(out var time) is { } sample)
        {
            try
            {
                return new SoundChunk(CopySamples(sample), time);
            }
            finally
            {
                Marshal.ReleaseComObject(sample);
            }
        }
        return null;
    }

    /// <summary>The picture shown at <paramref name="time"/>, or the last one when the time is past the end.</summary>
    internal VideoFrame? FrameAt(long time)
    {
        var halfFrame = (long)(5_000_000 / FramesPerSecond);
        // Playing on: a picture a little after the last one is read on from there, which is far faster than seeking.
        var onwards = _lastShown is not null && time >= _lastShown.Time && time - _lastShown.Time < ReadOnwards;
        if (!onwards)
        {
            Seek(time);
            _lastShown = null;
        }
        var shown = _lastShown;
        while ((_readAhead ?? ReadFrame()) is { } frame)
        {
            _readAhead = null;
            if (frame.Time > time + halfFrame && shown is not null)
            {
                // Kept for the next call, which most likely wants it.
                _readAhead = frame;
                break;
            }
            shown = frame;
            if (frame.Time >= time - halfFrame)
                break;
        }
        _lastShown = shown;
        return shown;
    }

    private IMFSample? ReadSample(out long time)
    {
        var reader = _reader ?? throw new ObjectDisposedException(nameof(Mp4Reader));
        while (true)
        {
            Check(reader.ReadSample(_stream, 0, out _, out var flags, out time, out var sample));
            if (sample is not null)
                return sample;
            if ((flags & EndOfStream) != 0)
                return null;
        }
    }

    private byte[] CopyPixels(IMFSample sample) => DecodedFrames.Copy(sample, Width, Height, _stride);

    private static unsafe short[] CopySamples(IMFSample sample)
    {
        Check(sample.ConvertToContiguousBuffer(out var buffer));
        try
        {
            Check(buffer.Lock(out var data, out _, out var length));
            try
            {
                var samples = new short[length / 2];
                new ReadOnlySpan<byte>((byte*)data, samples.Length * 2).CopyTo(MemoryMarshal.AsBytes(samples.AsSpan()));
                return samples;
            }
            finally
            {
                buffer.Unlock();
            }
        }
        finally
        {
            Marshal.ReleaseComObject(buffer);
        }
    }

    public void Dispose()
    {
        if (_reader is { } reader)
        {
            _reader = null;
            Marshal.ReleaseComObject(reader);
        }
        _session?.Dispose();
    }
}

/// <summary>Plays back a GIF into whole pictures, following each frame's position, transparency and disposal.</summary>
internal static class GifFrames
{
    internal static (int Width, int Height) Size(GifBitmapDecoder decoder)
    {
        var screen = decoder.Metadata as BitmapMetadata;
        return (Convert.ToInt32(screen?.GetQuery("/logscrdesc/Width") ?? decoder.Frames[0].PixelWidth),
            Convert.ToInt32(screen?.GetQuery("/logscrdesc/Height") ?? decoder.Frames[0].PixelHeight));
    }

    internal static IEnumerable<VideoFrame> Read(string path, CancellationToken cancel = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
        if (decoder.Frames.Count == 0)
            yield break;
        var (width, height) = Size(decoder);
        var canvas = new byte[width * height * 4];
        byte[]? saved = null;
        var time = 0L;
        foreach (var frame in decoder.Frames)
        {
            cancel.ThrowIfCancellationRequested();
            var metadata = frame.Metadata as BitmapMetadata;
            var left = Convert.ToInt32(metadata?.GetQuery("/imgdesc/Left") ?? 0);
            var top = Convert.ToInt32(metadata?.GetQuery("/imgdesc/Top") ?? 0);
            var disposal = Convert.ToInt32(metadata?.GetQuery("/grctlext/Disposal") ?? 0);
            var delay = Convert.ToInt32(metadata?.GetQuery("/grctlext/Delay") ?? 0);
            if (disposal == 3)
                saved = (byte[])canvas.Clone();

            var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var area = System.Drawing.Rectangle.Intersect(new System.Drawing.Rectangle(left, top, bgra.PixelWidth, bgra.PixelHeight),
                new System.Drawing.Rectangle(0, 0, width, height));
            var pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
            bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);
            for (var y = 0; y < area.Height; y++)
            {
                var source = (area.Y - top + y) * bgra.PixelWidth * 4 + (area.X - left) * 4;
                var target = ((area.Y + y) * width + area.X) * 4;
                for (var x = 0; x < area.Width; x++, source += 4, target += 4)
                {
                    if (pixels[source + 3] == 0)
                        continue;
                    canvas[target] = pixels[source];
                    canvas[target + 1] = pixels[source + 1];
                    canvas[target + 2] = pixels[source + 2];
                    canvas[target + 3] = 255;
                }
            }

            yield return new VideoFrame((byte[])canvas.Clone(), width, height, time);
            // Browsers show a frame without a delay for a tenth of a second.
            time += (delay > 0 ? delay : 10) * 100_000L;

            if (disposal == 2)
            {
                for (var y = 0; y < area.Height; y++)
                    canvas.AsSpan(((area.Y + y) * width + area.X) * 4, area.Width * 4).Clear();
            }
            else if (disposal == 3 && saved is not null)
                canvas = saved;
        }
    }
}
