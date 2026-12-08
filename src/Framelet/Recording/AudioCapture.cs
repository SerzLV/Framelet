using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Framelet.Recording;

internal enum AudioSourceKind { Microphone, Speakers }

/// <summary>
/// Reads the default microphone, or what the default speakers play, through WASAPI in shared mode. Packets are
/// passed on with the performance-counter time of their first sample.
/// </summary>
internal sealed class AudioCapture : IDisposable
{
    private const int SharedMode = 0, Loopback = 0x0002_0000, AllContexts = 0x17;
    private const int Render = 0, Capture = 1, Console = 0;
    private const int Silent = 0x2;
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int NotFound = unchecked((int)0x80070490);
    private static readonly Guid AudioClientId = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid CaptureClientId = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid FloatFormat = new("00000003-0000-0010-8000-00aa00389b71");

    private readonly AudioSourceKind _kind;
    private readonly Action<float[], int, int, long> _packet;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private volatile bool _stopping;

    /// <param name="packet">Receives samples, channel count, sample rate and the time of the first sample (100 ns units).</param>
    private AudioCapture(AudioSourceKind kind, Action<float[], int, int, long> packet)
    {
        _kind = kind;
        _packet = packet;
        _thread = new Thread(Run) { IsBackground = true, Name = $"Framelet {kind} audio", Priority = ThreadPriority.AboveNormal };
    }

    /// <summary>Raised on the capture thread if the device stops working during the recording.</summary>
    internal event Action<AudioSourceKind>? Lost;

    /// <summary>Opens the device and starts reading. Fails with a message for the user when the device is missing or blocked.</summary>
    internal static async Task<AudioCapture> StartAsync(AudioSourceKind kind, Action<float[], int, int, long> packet)
    {
        var capture = new AudioCapture(kind, packet);
        capture._thread.Start();
        try
        {
            await capture._ready.Task;
        }
        catch
        {
            capture.Dispose();
            throw;
        }
        return capture;
    }

    public void Dispose()
    {
        _stopping = true;
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
            _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Run()
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        try
        {
            int channels, rate, bits;
            bool isFloat;
            try
            {
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                var result = enumerator.GetDefaultAudioEndpoint(_kind == AudioSourceKind.Microphone ? Capture : Render, Console, out var device);
                Marshal.ReleaseComObject(enumerator);
                Fail(result);
                result = device.Activate(AudioClientId, AllContexts, IntPtr.Zero, out var activated);
                Marshal.ReleaseComObject(device);
                Fail(result);
                client = (IAudioClient)activated;

                Fail(client.GetMixFormat(out var format));
                try
                {
                    (channels, rate, bits, isFloat) = ReadFormat(format);
                    var flags = _kind == AudioSourceKind.Speakers ? Loopback : 0;
                    Fail(client.Initialize(SharedMode, flags, 10_000_000, 0, format, IntPtr.Zero));
                }
                finally
                {
                    Marshal.FreeCoTaskMem(format);
                }
                Fail(client.GetService(CaptureClientId, out var service));
                capture = (IAudioCaptureClient)service;
                Fail(client.Start());
            }
            catch (Exception ex) when (ex is not UserFacingException)
            {
                Trace.WriteLine(ex);
                throw new UserFacingException(_kind == AudioSourceKind.Microphone ? "RecordMicrophoneUnavailable" : "RecordSpeakersUnavailable");
            }

            _ready.TrySetResult();
            while (!_stopping)
            {
                Thread.Sleep(10);
                while (!_stopping)
                {
                    // A device that was unplugged or changed reports an error here; the catch below raises Lost.
                    var next = capture.GetNextPacketSize(out var waiting);
                    if (next < 0)
                        throw Marshal.GetExceptionForHR(next)!;
                    if (waiting == 0)
                        break;
                    var result = capture.GetBuffer(out var data, out var frames, out var bufferFlags, out _, out var time);
                    if (result < 0)
                        throw Marshal.GetExceptionForHR(result)!;
                    try
                    {
                        var samples = new float[frames * channels];
                        if ((bufferFlags & Silent) == 0)
                            Convert(data, samples, bits, isFloat);
                        if (time <= 0)
                            time = RecordingClock.Now() - frames * 10_000_000L / rate;
                        _packet(samples, channels, rate, time);
                    }
                    finally
                    {
                        capture.ReleaseBuffer(frames);
                    }
                }
            }
            client.Stop();
        }
        catch (UserFacingException ex)
        {
            _ready.TrySetException(ex);
        }
        catch (Exception ex)
        {
            Trace.WriteLine(ex);
            if (!_ready.TrySetException(new UserFacingException(
                    _kind == AudioSourceKind.Microphone ? "RecordMicrophoneUnavailable" : "RecordSpeakersUnavailable")))
                Lost?.Invoke(_kind);
        }
        finally
        {
            if (capture is not null)
                Marshal.ReleaseComObject(capture);
            if (client is not null)
                Marshal.ReleaseComObject(client);
        }

        void Fail(int result)
        {
            if (result == AccessDenied && _kind == AudioSourceKind.Microphone)
                throw new UserFacingException("RecordMicrophoneBlocked");
            if (result == NotFound)
                throw new UserFacingException(_kind == AudioSourceKind.Microphone ? "RecordNoMicrophone" : "RecordSpeakersUnavailable");
            if (result < 0)
                Marshal.ThrowExceptionForHR(result);
        }
    }

    private static (int Channels, int Rate, int Bits, bool IsFloat) ReadFormat(IntPtr format)
    {
        var tag = (ushort)Marshal.ReadInt16(format);
        var channels = (ushort)Marshal.ReadInt16(format, 2);
        var rate = Marshal.ReadInt32(format, 4);
        var bits = (ushort)Marshal.ReadInt16(format, 14);
        var isFloat = tag == 3;
        if (tag == 0xFFFE)
        {
            var subFormat = Marshal.PtrToStructure<Guid>(format + 24);
            isFloat = subFormat == FloatFormat;
        }
        if (channels == 0 || rate <= 0 || bits is not (16 or 24 or 32) || (isFloat && bits != 32))
            throw new NotSupportedException($"Unsupported audio format: tag {tag}, {bits} bits.");
        return (channels, rate, bits, isFloat);
    }

    private static unsafe void Convert(IntPtr data, float[] samples, int bits, bool isFloat)
    {
        var bytes = (byte*)data;
        for (var index = 0; index < samples.Length; index++)
        {
            samples[index] = isFloat ? ((float*)bytes)[index]
                : bits == 16 ? ((short*)bytes)[index] / 32768f
                : bits == 24 ? ((bytes[index * 3] << 8) | (bytes[index * 3 + 1] << 16) | (bytes[index * 3 + 2] << 24)) / 2147483648f
                : ((int*)bytes)[index] / 2147483648f;
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(in Guid id, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int flags, long bufferDuration, long periodicity, IntPtr format, IntPtr session);
        [PreserveSig] int GetBufferSize(out int frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out int frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(in Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long devicePosition, out long time);
        [PreserveSig] int ReleaseBuffer(int frames);
        [PreserveSig] int GetNextPacketSize(out int frames);
    }
}
