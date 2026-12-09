using System.Runtime.InteropServices;
using static Framelet.Recording.MediaFoundation;

namespace Framelet.Recording;

/// <summary>Writes H.264 video and, optionally, AAC sound into an MP4 file with the Media Foundation sink writer.</summary>
internal sealed class Mp4Writer : IDisposable
{
    internal const int AudioRate = 48000;
    internal const int AudioChannels = 2;
    // The Windows H.264 encoder accepts frames up to level 5.2.
    private const int MaxWidth = 4096, MaxHeight = 2304;

    private readonly IDisposable _mediaFoundation;
    private readonly int _videoStream;
    private readonly int _audioStream = -1;
    private readonly int _scale;
    private readonly long _frameDuration;
    private IMFSinkWriter? _writer;

    internal Mp4Writer(string path, int width, int height, int framesPerSecond, bool audio,
        RecordingQuality quality = RecordingQuality.Standard)
    {
        if (width < 2 || height < 2)
            throw new ArgumentOutOfRangeException(nameof(width), "The recorded area is too small.");

        _scale = Math.Max(1, Math.Max((width + MaxWidth - 1) / MaxWidth, (height + MaxHeight - 1) / MaxHeight));
        Width = width / _scale & ~1;
        Height = height / _scale & ~1;
        _frameDuration = 10_000_000L / framesPerSecond;
        _mediaFoundation = Start();
        try
        {
            var attributes = CreateAttributes(2);
            Check(attributes.SetUINT32(EnableHardwareTransforms, 1));
            Check(attributes.SetGUID(ContainerType, ContainerMpeg4));
            Check(MFCreateSinkWriterFromURL(path, IntPtr.Zero, attributes, out var writer));
            Marshal.ReleaseComObject(attributes);
            _writer = writer;

            var output = VideoType(VideoFormatH264);
            Check(output.SetUINT32(AverageBitrate, Bitrate(Width, Height, framesPerSecond, quality)));
            Check(output.SetUINT32(Mpeg2Profile, 100));
            Check(writer.AddStream(output, out _videoStream));
            Marshal.ReleaseComObject(output);

            var input = VideoType(VideoFormatRgb32);
            // A positive stride tells the encoder the rows are stored top-down.
            Check(input.SetUINT32(DefaultStride, Width * 4));
            Check(writer.SetInputMediaType(_videoStream, input, null));
            Marshal.ReleaseComObject(input);

            if (audio)
            {
                var aac = AudioType(AudioFormatAac);
                Check(aac.SetUINT32(AudioBytesPerSecond, 24_000));
                Check(aac.SetUINT32(AacPayloadType, 0));
                Check(aac.SetUINT32(AacProfileLevel, 0x29));
                Check(writer.AddStream(aac, out _audioStream));
                Marshal.ReleaseComObject(aac);

                var pcm = AudioType(AudioFormatPcm);
                Check(pcm.SetUINT32(AudioBlockAlignment, AudioChannels * 2));
                Check(pcm.SetUINT32(AudioBytesPerSecond, AudioRate * AudioChannels * 2));
                Check(pcm.SetUINT32(AllSamplesIndependent, 1));
                Check(writer.SetInputMediaType(_audioStream, pcm, null));
                Marshal.ReleaseComObject(pcm);
            }

            Check(writer.BeginWriting());
        }
        catch
        {
            Dispose();
            throw;
        }

        IMFMediaType VideoType(Guid subtype)
        {
            var type = CreateMediaType();
            Check(type.SetGUID(MajorType, MediaTypeVideo));
            Check(type.SetGUID(Subtype, subtype));
            Check(type.SetUINT32(InterlaceMode, 2));
            Check(type.SetUINT64(FrameSize, Pack(Width, Height)));
            Check(type.SetUINT64(FrameRate, Pack(framesPerSecond, 1)));
            Check(type.SetUINT64(PixelAspectRatio, Pack(1, 1)));
            return type;
        }

        static IMFMediaType AudioType(Guid subtype)
        {
            var type = CreateMediaType();
            Check(type.SetGUID(MajorType, MediaTypeAudio));
            Check(type.SetGUID(Subtype, subtype));
            Check(type.SetUINT32(AudioBitsPerSample, 16));
            Check(type.SetUINT32(AudioSamplesPerSecond, AudioRate));
            Check(type.SetUINT32(AudioChannelCount, AudioChannels));
            return type;
        }
    }

    /// <summary>The size of the encoded frames: even, and halved when the area is larger than H.264 allows.</summary>
    internal int Width { get; }
    internal int Height { get; }
    internal bool HasAudio => _audioStream >= 0;

    internal static int Bitrate(int width, int height, int framesPerSecond, RecordingQuality quality = RecordingQuality.Standard)
    {
        var standard = width * (long)height * framesPerSecond / 10;
        return quality switch
        {
            RecordingQuality.Compact => (int)Math.Clamp(standard / 2, 500_000, 12_000_000),
            RecordingQuality.High => (int)Math.Clamp(standard * 2, 2_000_000, 48_000_000),
            _ => (int)Math.Clamp(standard, 1_000_000, 24_000_000)
        };
    }

    /// <summary>Adds a top-down BGRA frame of the original size, shown from <paramref name="time"/> (in 100 ns units).</summary>
    internal unsafe void WriteFrame(ReadOnlySpan<byte> pixels, int stride, long time)
    {
        var writer = _writer ?? throw new ObjectDisposedException(nameof(Mp4Writer));
        if (pixels.Length < (long)stride * Height * _scale)
            throw new ArgumentException("The frame is smaller than the recorded area.", nameof(pixels));

        var length = Width * Height * 4;
        var buffer = LockBuffer(length, out var target);
        try
        {
            fixed (byte* source = pixels)
                Downscale(source, stride, target, Width, Height, _scale);
            Commit(writer, buffer, _videoStream, length, time, _frameDuration);
        }
        finally
        {
            Marshal.ReleaseComObject(buffer);
        }
    }

    /// <summary>Adds interleaved 16-bit stereo samples at 48 kHz, starting at <paramref name="time"/> (in 100 ns units).</summary>
    internal unsafe void WriteAudio(ReadOnlySpan<short> samples, long time)
    {
        var writer = _writer ?? throw new ObjectDisposedException(nameof(Mp4Writer));
        if (!HasAudio || samples.IsEmpty)
            return;

        var bytes = MemoryMarshal.AsBytes(samples);
        var duration = samples.Length / AudioChannels * 10_000_000L / AudioRate;
        var buffer = LockBuffer(bytes.Length, out var target);
        try
        {
            fixed (byte* source = bytes)
                Buffer.MemoryCopy(source, (void*)target, bytes.Length, bytes.Length);
            Commit(writer, buffer, _audioStream, bytes.Length, time, duration);
        }
        finally
        {
            Marshal.ReleaseComObject(buffer);
        }
    }

    /// <summary>Writes the file index. The file is not playable until this has run.</summary>
    internal void Finish()
    {
        var writer = _writer ?? throw new ObjectDisposedException(nameof(Mp4Writer));
        _writer = null;
        try
        {
            Check(writer.Finalize());
        }
        finally
        {
            Marshal.ReleaseComObject(writer);
        }
    }

    public void Dispose()
    {
        if (_writer is { } writer)
        {
            _writer = null;
            Marshal.ReleaseComObject(writer);
        }
        _mediaFoundation?.Dispose();
    }

    /// <summary>Creates a buffer and keeps it locked until <see cref="Commit"/> runs.</summary>
    private static IMFMediaBuffer LockBuffer(int length, out IntPtr target)
    {
        Check(MFCreateMemoryBuffer(length, out var buffer));
        var result = buffer.Lock(out target, out _, out _);
        if (result < 0)
        {
            Marshal.ReleaseComObject(buffer);
            Check(result);
        }
        return buffer;
    }

    private static void Commit(IMFSinkWriter writer, IMFMediaBuffer buffer, int stream, int length, long time, long duration)
    {
        Check(buffer.Unlock());
        Check(buffer.SetCurrentLength(length));
        Check(MFCreateSample(out var sample));
        try
        {
            Check(sample.AddBuffer(buffer));
            Check(sample.SetSampleTime(time));
            Check(sample.SetSampleDuration(duration));
            Check(writer.WriteSample(stream, sample));
        }
        finally
        {
            Marshal.ReleaseComObject(sample);
        }
    }

    private static unsafe void Downscale(byte* source, int stride, IntPtr target, int width, int height, int scale)
    {
        var output = (byte*)target;
        if (scale == 1)
        {
            for (var y = 0; y < height; y++)
                Buffer.MemoryCopy(source + (long)y * stride, output + (long)y * width * 4, width * 4L, width * 4L);
            return;
        }

        var area = scale * scale;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                int blue = 0, green = 0, red = 0;
                for (var dy = 0; dy < scale; dy++)
                {
                    var row = source + (long)(y * scale + dy) * stride + x * scale * 4;
                    for (var dx = 0; dx < scale; dx++, row += 4)
                    {
                        blue += row[0];
                        green += row[1];
                        red += row[2];
                    }
                }
                var pixel = output + ((long)y * width + x) * 4;
                pixel[0] = (byte)(blue / area);
                pixel[1] = (byte)(green / area);
                pixel[2] = (byte)(red / area);
                pixel[3] = 255;
            }
        }
    }
}
