using System.Diagnostics;
using System.Runtime.InteropServices;
using Drawing = System.Drawing;

namespace Framelet.Recording;

/// <summary>
/// Reads one monitor through DXGI desktop duplication. Unlike copying the screen with GDI, this does not wait for
/// the desktop to redraw, so recordings stay smooth. COM methods are called through their vtable slots.
/// </summary>
internal sealed unsafe partial class DesktopDuplication : IDisposable
{
    private const int WaitTimeout = unchecked((int)0x887A0027);
    private const int AccessLost = unchecked((int)0x887A0026);
    private const int NotFound = unchecked((int)0x887A0002);
    private static readonly Guid FactoryId = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid Output1Id = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid Texture2DId = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private readonly IntPtr _output;
    private readonly Drawing.Rectangle _monitor;
    private readonly Drawing.Rectangle _part;
    private IntPtr _device;
    private IntPtr _context;
    private IntPtr _duplication;
    private IntPtr _staging;
    private bool _hasPicture;
    private bool _askedForPicture;

    private DesktopDuplication(IntPtr adapter, IntPtr output, Drawing.Rectangle monitor, Drawing.Rectangle part)
    {
        _output = output;
        _monitor = monitor;
        _part = part;
        try
        {
            IntPtr device, context;
            const int unknownDriver = 0, bgraSupport = 0x20, sdkVersion = 7;
            Check(D3D11CreateDevice(adapter, unknownDriver, IntPtr.Zero, bgraSupport, IntPtr.Zero, 0, sdkVersion, &device, null, &context));
            _device = device;
            _context = context;

            var description = new TextureDescription
            {
                Width = part.Width, Height = part.Height, MipLevels = 1, ArraySize = 1, Format = 87, SampleCount = 1,
                Usage = 3, CpuAccess = 0x20000
            };
            IntPtr staging;
            Check(Call(_device, 5, &description, IntPtr.Zero, &staging));
            _staging = staging;
            Duplicate();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The part of the recorded area this monitor covers, in desktop pixels.</summary>
    internal Drawing.Rectangle Part => _part;

    /// <summary>
    /// Opens every monitor that the area touches, or returns null when one of them cannot be duplicated
    /// (for example a rotated screen or a remote session); the caller then uses GDI instead.
    /// </summary>
    internal static List<DesktopDuplication>? TryOpen(Drawing.Rectangle area)
    {
        var parts = new List<DesktopDuplication>();
        IntPtr factory = IntPtr.Zero;
        try
        {
            var factoryId = FactoryId;
            Check(CreateDXGIFactory1(&factoryId, &factory));
            var covered = 0L;
            for (var adapterIndex = 0; ; adapterIndex++)
            {
                IntPtr adapter;
                var result = Call(factory, 12, adapterIndex, &adapter);
                if (result == NotFound)
                    break;
                Check(result);
                try
                {
                    for (var outputIndex = 0; ; outputIndex++)
                    {
                        IntPtr output;
                        result = Call(adapter, 7, outputIndex, &output);
                        if (result == NotFound)
                            break;
                        Check(result);
                        var keep = false;
                        try
                        {
                            OutputDescription description;
                            Check(Call(output, 7, &description));
                            var monitor = Drawing.Rectangle.FromLTRB(description.Left, description.Top, description.Right, description.Bottom);
                            var part = Drawing.Rectangle.Intersect(monitor, area);
                            if (description.Attached == 0 || part.Width <= 0 || part.Height <= 0)
                                continue;
                            if (description.Rotation > 1)
                                throw new NotSupportedException("Rotated screens are recorded with GDI.");
                            parts.Add(new DesktopDuplication(adapter, output, monitor, part));
                            covered += (long)part.Width * part.Height;
                            keep = true;
                        }
                        finally
                        {
                            if (!keep)
                                Release(output);
                        }
                    }
                }
                finally
                {
                    Release(adapter);
                }
            }
            if (covered < (long)area.Width * area.Height)
                throw new NotSupportedException("Part of the area is not on a duplicated screen.");
            return parts;
        }
        catch (Exception ex)
        {
            Trace.WriteLine(ex);
            foreach (var part in parts)
                part.Dispose();
            return null;
        }
        finally
        {
            Release(factory);
        }
    }

    /// <summary>
    /// Copies the newest picture of this monitor into <paramref name="target"/>, which holds the whole recorded area.
    /// Returns false when no picture is available yet; the target then keeps its previous content.
    /// </summary>
    internal bool CopyTo(byte* target, int stride, Drawing.Rectangle area)
    {
        if (_duplication == IntPtr.Zero && !TryDuplicate())
            return _hasPicture;

        FrameInfo info;
        IntPtr resource;
        // The first picture can take a moment after opening, so that one is waited for once; later ones are taken only when the
        // screen has changed, and until a picture arrives the GDI copy is used.
        var result = Call(_duplication, 8, _hasPicture || _askedForPicture ? 0 : 250, &info, &resource);
        _askedForPicture = true;
        if (result == WaitTimeout)
            return _hasPicture;
        if (result == AccessLost)
        {
            // The desktop switched (a UAC prompt, a full-screen game, a display change); open it again later.
            Release(_duplication);
            _duplication = IntPtr.Zero;
            return _hasPicture;
        }
        Check(result);

        try
        {
            if (info.AccumulatedFrames == 0 && _hasPicture)
                return true;
            // Until Windows presents the desktop once, the surface is black; the GDI copy fills in that frame.
            if (info.LastPresentTime == 0 && !_hasPicture)
                return false;

            IntPtr texture;
            var textureId = Texture2DId;
            Check(Call(resource, 0, &textureId, &texture));
            try
            {
                var box = new Box
                {
                    Left = _part.Left - _monitor.Left, Top = _part.Top - _monitor.Top,
                    Right = _part.Right - _monitor.Left, Bottom = _part.Bottom - _monitor.Top, Back = 1
                };
                ((delegate* unmanaged<IntPtr, IntPtr, int, int, int, int, IntPtr, int, Box*, void>)Slot(_context, 46))(
                    _context, _staging, 0, 0, 0, 0, texture, 0, &box);
            }
            finally
            {
                Release(texture);
            }

            Mapped mapped;
            Check(Call(_context, 14, _staging, 0, 1, 0, &mapped));
            try
            {
                var rowBytes = _part.Width * 4;
                var offset = (long)(_part.Top - area.Top) * stride + (_part.Left - area.Left) * 4L;
                for (var y = 0; y < _part.Height; y++)
                    Buffer.MemoryCopy((byte*)mapped.Data + (long)y * mapped.RowPitch, target + offset + (long)y * stride, rowBytes, rowBytes);
            }
            finally
            {
                ((delegate* unmanaged<IntPtr, IntPtr, int, void>)Slot(_context, 15))(_context, _staging, 0);
            }
            _hasPicture = true;
            return true;
        }
        finally
        {
            Release(resource);
            Call(_duplication, 14);
        }
    }

    public void Dispose()
    {
        Release(_duplication);
        Release(_staging);
        Release(_context);
        Release(_device);
        Release(_output);
        _duplication = _staging = _context = _device = IntPtr.Zero;
    }

    private bool TryDuplicate()
    {
        try
        {
            Duplicate();
            return true;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void Duplicate()
    {
        IntPtr output1;
        var output1Id = Output1Id;
        Check(Call(_output, 0, &output1Id, &output1));
        try
        {
            IntPtr duplication;
            Check(Call(output1, 22, _device, &duplication));
            _duplication = duplication;
        }
        finally
        {
            Release(output1);
        }
    }

    private static void Check(int result)
    {
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    }

    private static void* Slot(IntPtr instance, int slot) => (*(void***)instance)[slot];

    private static void Release(IntPtr instance)
    {
        if (instance != IntPtr.Zero)
            ((delegate* unmanaged<IntPtr, uint>)Slot(instance, 2))(instance);
    }

    private static int Call(IntPtr instance, int slot)
        => ((delegate* unmanaged<IntPtr, int>)Slot(instance, slot))(instance);

    private static int Call(IntPtr instance, int slot, void* first)
        => ((delegate* unmanaged<IntPtr, void*, int>)Slot(instance, slot))(instance, first);

    private static int Call(IntPtr instance, int slot, int first, void* second)
        => ((delegate* unmanaged<IntPtr, int, void*, int>)Slot(instance, slot))(instance, first, second);

    private static int Call(IntPtr instance, int slot, void* first, void* second)
        => ((delegate* unmanaged<IntPtr, void*, void*, int>)Slot(instance, slot))(instance, first, second);

    private static int Call(IntPtr instance, int slot, IntPtr first, void* second)
        => ((delegate* unmanaged<IntPtr, IntPtr, void*, int>)Slot(instance, slot))(instance, first, second);

    private static int Call(IntPtr instance, int slot, void* first, IntPtr second, void* third)
        => ((delegate* unmanaged<IntPtr, void*, IntPtr, void*, int>)Slot(instance, slot))(instance, first, second, third);

    private static int Call(IntPtr instance, int slot, int first, void* second, void* third)
        => ((delegate* unmanaged<IntPtr, int, void*, void*, int>)Slot(instance, slot))(instance, first, second, third);

    private static int Call(IntPtr instance, int slot, IntPtr resource, int subresource, int type, int flags, void* mapped)
        => ((delegate* unmanaged<IntPtr, IntPtr, int, int, int, void*, int>)Slot(instance, slot))(instance, resource, subresource, type, flags, mapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputDescription
    {
        internal fixed char DeviceName[32];
        internal int Left, Top, Right, Bottom;
        internal int Attached;
        internal int Rotation;
        internal IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameInfo
    {
        internal long LastPresentTime;
        internal long LastMouseUpdateTime;
        internal int AccumulatedFrames;
        internal int RectsCoalesced;
        internal int ProtectedContentMaskedOut;
        internal int PointerX, PointerY, PointerVisible;
        internal int TotalMetadataBufferSize;
        internal int PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDescription
    {
        internal int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccess, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Box
    {
        internal int Left, Top, Front, Right, Bottom, Back;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mapped
    {
        internal IntPtr Data;
        internal int RowPitch;
        internal int DepthPitch;
    }

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(Guid* id, IntPtr* factory);

    [LibraryImport("d3d11.dll")]
    private static partial int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, int flags, IntPtr featureLevels,
        int featureLevelCount, int sdkVersion, IntPtr* device, int* featureLevel, IntPtr* context);
}
