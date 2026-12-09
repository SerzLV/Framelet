using System.Runtime.InteropServices;
using System.Threading;

namespace Framelet.Recording;

/// <summary>The parts of Media Foundation that Framelet uses to write and read MP4 files.</summary>
internal static partial class MediaFoundation
{
    internal static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    internal static readonly Guid MediaTypeAudio = new("73647561-0000-0010-8000-00AA00389B71");
    internal static readonly Guid VideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
    internal static readonly Guid VideoFormatRgb32 = new("00000016-0000-0010-8000-00AA00389B71");
    internal static readonly Guid AudioFormatAac = new("00001610-0000-0010-8000-00AA00389B71");
    internal static readonly Guid AudioFormatPcm = new("00000001-0000-0010-8000-00AA00389B71");

    internal static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    internal static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    internal static readonly Guid AverageBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    internal static readonly Guid InterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    internal static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    internal static readonly Guid FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    internal static readonly Guid PixelAspectRatio = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    internal static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    internal static readonly Guid Mpeg2Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    internal static readonly Guid AllSamplesIndependent = new("c9173739-5e56-461c-b713-46fb995cb95f");
    internal static readonly Guid AudioChannelCount = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    internal static readonly Guid AudioSamplesPerSecond = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    internal static readonly Guid AudioBitsPerSample = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    internal static readonly Guid AudioBytesPerSecond = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    internal static readonly Guid AudioBlockAlignment = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    internal static readonly Guid AacPayloadType = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
    internal static readonly Guid AacProfileLevel = new("7632f0e6-9538-4d61-acda-ea29c8c14456");

    internal static readonly Guid EnableHardwareTransforms = new("a634a91c-822b-41b9-a494-4de4643612b0");
    internal static readonly Guid DisableThrottling = new("08b845d8-2b74-4afe-9d53-be16d2d5ae4f");
    internal static readonly Guid ContainerType = new("150ff23f-4abc-478b-ac4f-e1916fba1cca");
    internal static readonly Guid ContainerMpeg4 = new("dc6cd05d-b9d0-40ef-bd35-fa622c1ab28a");
    internal static readonly Guid PresentationDuration = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    internal static readonly Guid EnableVideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");

    internal const int FirstVideoStream = unchecked((int)0xFFFFFFFC);
    internal const int FirstAudioStream = unchecked((int)0xFFFFFFFD);
    internal const int MediaSource = unchecked((int)0xFFFFFFFF);
    private const int Version = 0x0002_0070;

    private static readonly object Gate = new();
    private static int _users;

    /// <summary>Starts Media Foundation for the lifetime of the returned object.</summary>
    internal static IDisposable Start()
    {
        lock (Gate)
        {
            if (_users == 0)
                Check(MFStartup(Version, 0));
            _users++;
        }
        return new Session();
    }

    private sealed class Session : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            lock (Gate)
            {
                if (--_users == 0)
                    MFShutdown();
            }
        }
    }

    internal static void Check(int result)
    {
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    }

    internal static ulong Pack(int high, int low) => ((ulong)(uint)high << 32) | (uint)low;

    internal static IMFMediaType CreateMediaType()
    {
        Check(MFCreateMediaType(out var type));
        return type;
    }

    internal static IMFAttributes CreateAttributes(int size)
    {
        Check(MFCreateAttributes(out var attributes, size));
        return attributes;
    }

    [LibraryImport("mfplat.dll")]
    private static partial int MFStartup(int version, int flags);

    [LibraryImport("mfplat.dll")]
    private static partial int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType type);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out IMFAttributes attributes, int initialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    internal static extern int MFCreateSample(out IMFSample sample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    internal static extern int MFCreateMemoryBuffer(int maxLength, out IMFMediaBuffer buffer);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    internal static extern int MFCreateSinkWriterFromURL(string url, IntPtr byteStream, IMFAttributes? attributes, out IMFSinkWriter writer);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    internal static extern int MFCreateSourceReaderFromURL(string url, IMFAttributes? attributes, out IMFSourceReader reader);
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant
{
    [FieldOffset(0)] internal ushort Type;
    [FieldOffset(8)] internal ulong Value;
}

[ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFAttributes
{
    [PreserveSig] int GetItem(in Guid key, IntPtr value);
    [PreserveSig] int GetItemType(in Guid key, out int type);
    [PreserveSig] int CompareItem(in Guid key, IntPtr value, out int result);
    [PreserveSig] int Compare(IMFAttributes other, int matchType, out int result);
    [PreserveSig] int GetUINT32(in Guid key, out int value);
    [PreserveSig] int GetUINT64(in Guid key, out ulong value);
    [PreserveSig] int GetDouble(in Guid key, out double value);
    [PreserveSig] int GetGUID(in Guid key, out Guid value);
    [PreserveSig] int GetStringLength(in Guid key, out int length);
    [PreserveSig] int GetString(in Guid key, IntPtr value, int size, out int length);
    [PreserveSig] int GetAllocatedString(in Guid key, out IntPtr value, out int length);
    [PreserveSig] int GetBlobSize(in Guid key, out int size);
    [PreserveSig] int GetBlob(in Guid key, IntPtr buffer, int size, out int length);
    [PreserveSig] int GetAllocatedBlob(in Guid key, out IntPtr buffer, out int size);
    [PreserveSig] int GetUnknown(in Guid key, in Guid riid, out IntPtr value);
    [PreserveSig] int SetItem(in Guid key, IntPtr value);
    [PreserveSig] int DeleteItem(in Guid key);
    [PreserveSig] int DeleteAllItems();
    [PreserveSig] int SetUINT32(in Guid key, int value);
    [PreserveSig] int SetUINT64(in Guid key, ulong value);
    [PreserveSig] int SetDouble(in Guid key, double value);
    [PreserveSig] int SetGUID(in Guid key, in Guid value);
    [PreserveSig] int SetString(in Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    [PreserveSig] int SetBlob(in Guid key, IntPtr buffer, int size);
    [PreserveSig] int SetUnknown(in Guid key, [MarshalAs(UnmanagedType.IUnknown)] object? value);
    [PreserveSig] int LockStore();
    [PreserveSig] int UnlockStore();
    [PreserveSig] int GetCount(out int count);
    [PreserveSig] int GetItemByIndex(int index, out Guid key, IntPtr value);
    [PreserveSig] int CopyAllItems(IMFAttributes destination);
}

[ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFMediaType : IMFAttributes
{
    [PreserveSig] new int GetItem(in Guid key, IntPtr value);
    [PreserveSig] new int GetItemType(in Guid key, out int type);
    [PreserveSig] new int CompareItem(in Guid key, IntPtr value, out int result);
    [PreserveSig] new int Compare(IMFAttributes other, int matchType, out int result);
    [PreserveSig] new int GetUINT32(in Guid key, out int value);
    [PreserveSig] new int GetUINT64(in Guid key, out ulong value);
    [PreserveSig] new int GetDouble(in Guid key, out double value);
    [PreserveSig] new int GetGUID(in Guid key, out Guid value);
    [PreserveSig] new int GetStringLength(in Guid key, out int length);
    [PreserveSig] new int GetString(in Guid key, IntPtr value, int size, out int length);
    [PreserveSig] new int GetAllocatedString(in Guid key, out IntPtr value, out int length);
    [PreserveSig] new int GetBlobSize(in Guid key, out int size);
    [PreserveSig] new int GetBlob(in Guid key, IntPtr buffer, int size, out int length);
    [PreserveSig] new int GetAllocatedBlob(in Guid key, out IntPtr buffer, out int size);
    [PreserveSig] new int GetUnknown(in Guid key, in Guid riid, out IntPtr value);
    [PreserveSig] new int SetItem(in Guid key, IntPtr value);
    [PreserveSig] new int DeleteItem(in Guid key);
    [PreserveSig] new int DeleteAllItems();
    [PreserveSig] new int SetUINT32(in Guid key, int value);
    [PreserveSig] new int SetUINT64(in Guid key, ulong value);
    [PreserveSig] new int SetDouble(in Guid key, double value);
    [PreserveSig] new int SetGUID(in Guid key, in Guid value);
    [PreserveSig] new int SetString(in Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    [PreserveSig] new int SetBlob(in Guid key, IntPtr buffer, int size);
    [PreserveSig] new int SetUnknown(in Guid key, [MarshalAs(UnmanagedType.IUnknown)] object? value);
    [PreserveSig] new int LockStore();
    [PreserveSig] new int UnlockStore();
    [PreserveSig] new int GetCount(out int count);
    [PreserveSig] new int GetItemByIndex(int index, out Guid key, IntPtr value);
    [PreserveSig] new int CopyAllItems(IMFAttributes destination);
    [PreserveSig] int GetMajorType(out Guid type);
    [PreserveSig] int IsCompressedFormat(out int compressed);
    [PreserveSig] int IsEqual(IMFMediaType other, out int flags);
    [PreserveSig] int GetRepresentation(Guid representation, out IntPtr value);
    [PreserveSig] int FreeRepresentation(Guid representation, IntPtr value);
}

[ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSample : IMFAttributes
{
    [PreserveSig] new int GetItem(in Guid key, IntPtr value);
    [PreserveSig] new int GetItemType(in Guid key, out int type);
    [PreserveSig] new int CompareItem(in Guid key, IntPtr value, out int result);
    [PreserveSig] new int Compare(IMFAttributes other, int matchType, out int result);
    [PreserveSig] new int GetUINT32(in Guid key, out int value);
    [PreserveSig] new int GetUINT64(in Guid key, out ulong value);
    [PreserveSig] new int GetDouble(in Guid key, out double value);
    [PreserveSig] new int GetGUID(in Guid key, out Guid value);
    [PreserveSig] new int GetStringLength(in Guid key, out int length);
    [PreserveSig] new int GetString(in Guid key, IntPtr value, int size, out int length);
    [PreserveSig] new int GetAllocatedString(in Guid key, out IntPtr value, out int length);
    [PreserveSig] new int GetBlobSize(in Guid key, out int size);
    [PreserveSig] new int GetBlob(in Guid key, IntPtr buffer, int size, out int length);
    [PreserveSig] new int GetAllocatedBlob(in Guid key, out IntPtr buffer, out int size);
    [PreserveSig] new int GetUnknown(in Guid key, in Guid riid, out IntPtr value);
    [PreserveSig] new int SetItem(in Guid key, IntPtr value);
    [PreserveSig] new int DeleteItem(in Guid key);
    [PreserveSig] new int DeleteAllItems();
    [PreserveSig] new int SetUINT32(in Guid key, int value);
    [PreserveSig] new int SetUINT64(in Guid key, ulong value);
    [PreserveSig] new int SetDouble(in Guid key, double value);
    [PreserveSig] new int SetGUID(in Guid key, in Guid value);
    [PreserveSig] new int SetString(in Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    [PreserveSig] new int SetBlob(in Guid key, IntPtr buffer, int size);
    [PreserveSig] new int SetUnknown(in Guid key, [MarshalAs(UnmanagedType.IUnknown)] object? value);
    [PreserveSig] new int LockStore();
    [PreserveSig] new int UnlockStore();
    [PreserveSig] new int GetCount(out int count);
    [PreserveSig] new int GetItemByIndex(int index, out Guid key, IntPtr value);
    [PreserveSig] new int CopyAllItems(IMFAttributes destination);
    [PreserveSig] int GetSampleFlags(out int flags);
    [PreserveSig] int SetSampleFlags(int flags);
    [PreserveSig] int GetSampleTime(out long time);
    [PreserveSig] int SetSampleTime(long time);
    [PreserveSig] int GetSampleDuration(out long duration);
    [PreserveSig] int SetSampleDuration(long duration);
    [PreserveSig] int GetBufferCount(out int count);
    [PreserveSig] int GetBufferByIndex(int index, out IMFMediaBuffer buffer);
    [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
    [PreserveSig] int AddBuffer(IMFMediaBuffer buffer);
    [PreserveSig] int RemoveBufferByIndex(int index);
    [PreserveSig] int RemoveAllBuffers();
    [PreserveSig] int GetTotalLength(out int length);
    [PreserveSig] int CopyToBuffer(IMFMediaBuffer buffer);
}

[ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFMediaBuffer
{
    [PreserveSig] int Lock(out IntPtr buffer, out int maxLength, out int currentLength);
    [PreserveSig] int Unlock();
    [PreserveSig] int GetCurrentLength(out int length);
    [PreserveSig] int SetCurrentLength(int length);
    [PreserveSig] int GetMaxLength(out int length);
}

[ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSinkWriter
{
    [PreserveSig] int AddStream(IMFMediaType type, out int streamIndex);
    [PreserveSig] int SetInputMediaType(int streamIndex, IMFMediaType type, IMFAttributes? encodingParameters);
    [PreserveSig] int BeginWriting();
    [PreserveSig] int WriteSample(int streamIndex, IMFSample sample);
    [PreserveSig] int SendStreamTick(int streamIndex, long timestamp);
    [PreserveSig] int PlaceMarker(int streamIndex, IntPtr context);
    [PreserveSig] int NotifyEndOfSegment(int streamIndex);
    [PreserveSig] int Flush(int streamIndex);
    [PreserveSig] int Finalize();
    [PreserveSig] int GetServiceForStream(int streamIndex, in Guid service, in Guid riid, out IntPtr value);
    [PreserveSig] int GetStatistics(int streamIndex, IntPtr statistics);
}

[ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSourceReader
{
    [PreserveSig] int GetStreamSelection(int streamIndex, out int selected);
    [PreserveSig] int SetStreamSelection(int streamIndex, int selected);
    [PreserveSig] int GetNativeMediaType(int streamIndex, int typeIndex, out IMFMediaType type);
    [PreserveSig] int GetCurrentMediaType(int streamIndex, out IMFMediaType type);
    [PreserveSig] int SetCurrentMediaType(int streamIndex, IntPtr reserved, IMFMediaType type);
    [PreserveSig] int SetCurrentPosition(in Guid timeFormat, IntPtr position);
    [PreserveSig] int ReadSample(int streamIndex, int controlFlags, out int actualStreamIndex, out int streamFlags,
        out long timestamp, out IMFSample? sample);
    [PreserveSig] int Flush(int streamIndex);
    [PreserveSig] int GetServiceForStream(int streamIndex, in Guid service, in Guid riid, out IntPtr value);
    [PreserveSig] int GetPresentationAttribute(int streamIndex, in Guid key, out PropVariant value);
}

[ComImport, Guid("7DC9D5F9-9ED9-44ec-9BBF-0600BB589FBB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMF2DBuffer
{
    [PreserveSig] int Lock2D(out IntPtr scanline0, out int pitch);
    [PreserveSig] int Unlock2D();
    [PreserveSig] int GetScanline0AndPitch(out IntPtr scanline0, out int pitch);
    [PreserveSig] int IsContiguousFormat(out int contiguous);
    [PreserveSig] int GetContiguousLength(out int length);
    [PreserveSig] int ContiguousCopyTo(IntPtr destination, int length);
    [PreserveSig] int ContiguousCopyFrom(IntPtr source, int length);
}

/// <summary>Copies decoded RGB32 pictures out of Media Foundation samples.</summary>
internal static class DecodedFrames
{
    /// <summary>
    /// Copies a <paramref name="width"/> × <paramref name="height"/> picture as opaque top-down BGRA. Decoders pad frames
    /// to whole 16-pixel blocks, and the stride in the media type does not always say so, so the buffer's own pitch is used.
    /// </summary>
    internal static unsafe byte[] Copy(IMFSample sample, int width, int height, int typeStride)
    {
        var pixels = new byte[width * height * 4];
        MediaFoundation.Check(sample.GetBufferByIndex(0, out var buffer));
        try
        {
            if (buffer is IMF2DBuffer twoD && twoD.Lock2D(out var scanline, out var pitch) >= 0)
            {
                try
                {
                    // Scanline 0 is the top row; a negative pitch walks up through a bottom-up buffer.
                    for (var y = 0; y < height; y++)
                        CopyRow((byte*)scanline + (long)y * pitch, pixels.AsSpan(y * width * 4, width * 4));
                }
                finally
                {
                    twoD.Unlock2D();
                }
                return pixels;
            }
        }
        finally
        {
            Marshal.ReleaseComObject(buffer);
        }

        MediaFoundation.Check(sample.ConvertToContiguousBuffer(out var contiguous));
        try
        {
            MediaFoundation.Check(contiguous.Lock(out var data, out _, out var length));
            try
            {
                var step = Math.Abs(typeStride);
                // Without a 2D buffer the padding can only be worked out from the length.
                foreach (var candidate in new[] { step, (width + 15) / 16 * 64, (width + 31) / 32 * 128 })
                {
                    if (candidate >= width * 4 && (length % candidate == 0) && length / candidate >= height)
                    {
                        step = candidate;
                        break;
                    }
                }
                var rows = Math.Max(length / Math.Max(step, 1), height);
                for (var y = 0; y < height && (long)(typeStride > 0 ? y : rows - 1 - y) * step + width * 4 <= length; y++)
                {
                    var row = typeStride > 0 ? y : rows - 1 - y;
                    CopyRow((byte*)data + (long)row * step, pixels.AsSpan(y * width * 4, width * 4));
                }
            }
            finally
            {
                contiguous.Unlock();
            }
        }
        finally
        {
            Marshal.ReleaseComObject(contiguous);
        }
        return pixels;
    }

    private static unsafe void CopyRow(byte* source, Span<byte> target)
    {
        new ReadOnlySpan<byte>(source, target.Length).CopyTo(target);
        // RGB32 leaves the fourth byte undefined; pictures are opaque.
        for (var x = 3; x < target.Length; x += 4)
            target[x] = 255;
    }
}
