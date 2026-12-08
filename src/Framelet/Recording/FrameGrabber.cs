using System.Runtime.InteropServices;
using Drawing = System.Drawing;

namespace Framelet.Recording;

/// <summary>Copies one area of the desktop into a reusable top-down BGRA buffer, with the mouse pointer drawn on top.</summary>
internal sealed unsafe partial class FrameGrabber : IDisposable
{
    private readonly Drawing.Rectangle _bounds;
    private readonly IntPtr _screen;
    private readonly IntPtr _memory;
    private readonly IntPtr _bitmap;
    private readonly IntPtr _previous;
    private readonly byte* _bits;
    private List<DesktopDuplication>? _monitors;
    // The pixels under the drawn cursor. A screen that did not change is not copied again, so the cursor is wiped
    // off before the next frame instead of leaving a trail.
    private const int CursorPatch = 256;
    private readonly byte[] _underCursor = new byte[CursorPatch * CursorPatch * 4];
    private Drawing.Rectangle _cursorArea;
    private bool _disposed;

    internal FrameGrabber(Drawing.Rectangle bounds)
    {
        _bounds = bounds;
        _screen = GetDC(IntPtr.Zero);
        _memory = CreateCompatibleDC(_screen);
        var header = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(), Width = bounds.Width, Height = -bounds.Height, Planes = 1, BitCount = 32
        };
        _bitmap = CreateDIBSection(_memory, ref header, 0, out var bits, IntPtr.Zero, 0);
        if (_screen == IntPtr.Zero || _memory == IntPtr.Zero || _bitmap == IntPtr.Zero)
        {
            Dispose();
            throw new InvalidOperationException("Windows could not prepare the screen for recording.");
        }
        _bits = (byte*)bits;
        _previous = SelectObject(_memory, _bitmap);
        _monitors = DesktopDuplication.TryOpen(bounds);
    }

    /// <summary>True when the pictures come from desktop duplication rather than the slower GDI copy.</summary>
    internal bool UsesDuplication => _monitors is not null;

    internal int Width => _bounds.Width;
    internal int Height => _bounds.Height;
    internal int Stride => _bounds.Width * 4;

    /// <summary>Takes the current picture. The span stays valid until the next call.</summary>
    internal ReadOnlySpan<byte> Grab(bool cursor)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        GdiFlush();
        RestoreUnderCursor();
        var copied = _monitors is not null;
        foreach (var monitor in _monitors ?? [])
        {
            try
            {
                copied &= monitor.CopyTo(_bits, Stride, _bounds);
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
            {
                // The graphics driver failed; GDI is slower but keeps the recording going.
                System.Diagnostics.Trace.WriteLine(ex);
                DisposeMonitors();
                copied = false;
                break;
            }
        }
        if (!copied)
        {
            const int sourceCopy = 0x00CC0020;
            BitBlt(_memory, 0, 0, _bounds.Width, _bounds.Height, _screen, _bounds.X, _bounds.Y, sourceCopy);
        }
        if (cursor)
            DrawCursor();
        GdiFlush();
        return new ReadOnlySpan<byte>(_bits, Stride * Height);
    }

    private void DrawCursor()
    {
        const int showing = 1, normal = 3;
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info) || (info.Flags & showing) == 0 || info.Cursor == IntPtr.Zero)
            return;

        var hotspotX = 0;
        var hotspotY = 0;
        if (GetIconInfo(info.Cursor, out var icon))
        {
            hotspotX = icon.HotspotX;
            hotspotY = icon.HotspotY;
            if (icon.Mask != IntPtr.Zero)
                Native.DeleteObject(icon.Mask);
            if (icon.Color != IntPtr.Zero)
                Native.DeleteObject(icon.Color);
        }
        var x = info.X - hotspotX - _bounds.X;
        var y = info.Y - hotspotY - _bounds.Y;
        if (x < _bounds.Width && y < _bounds.Height && x > -256 && y > -256)
        {
            SaveUnderCursor(Drawing.Rectangle.Intersect(new Drawing.Rectangle(x, y, CursorPatch, CursorPatch),
                new Drawing.Rectangle(0, 0, _bounds.Width, _bounds.Height)));
            DrawIconEx(_memory, x, y, info.Cursor, 0, 0, 0, IntPtr.Zero, normal);
        }
    }

    private void SaveUnderCursor(Drawing.Rectangle area)
    {
        _cursorArea = area;
        var rowBytes = area.Width * 4;
        for (var row = 0; row < area.Height; row++)
            new ReadOnlySpan<byte>(_bits + (long)(area.Y + row) * Stride + area.X * 4L, rowBytes).CopyTo(_underCursor.AsSpan(row * rowBytes));
    }

    private void RestoreUnderCursor()
    {
        var area = _cursorArea;
        _cursorArea = Drawing.Rectangle.Empty;
        var rowBytes = area.Width * 4;
        for (var row = 0; row < area.Height; row++)
            _underCursor.AsSpan(row * rowBytes, rowBytes).CopyTo(new Span<byte>(_bits + (long)(area.Y + row) * Stride + area.X * 4L, rowBytes));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        DisposeMonitors();
        if (_memory != IntPtr.Zero && _previous != IntPtr.Zero)
            SelectObject(_memory, _previous);
        if (_bitmap != IntPtr.Zero)
            Native.DeleteObject(_bitmap);
        if (_memory != IntPtr.Zero)
            DeleteDC(_memory);
        if (_screen != IntPtr.Zero)
            ReleaseDC(IntPtr.Zero, _screen);
    }

    private void DisposeMonitors()
    {
        foreach (var monitor in _monitors ?? [])
            monitor.Dispose();
        _monitors = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        internal int Size;
        internal int Width;
        internal int Height;
        internal short Planes;
        internal short BitCount;
        internal int Compression;
        internal int SizeImage;
        internal int XPelsPerMeter;
        internal int YPelsPerMeter;
        internal int ClrUsed;
        internal int ClrImportant;
        // BITMAPINFO ends with one color entry that 32-bit bitmaps do not use.
        internal int Colors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        internal int Size;
        internal int Flags;
        internal IntPtr Cursor;
        internal int X;
        internal int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        internal int IsIcon;
        internal int HotspotX;
        internal int HotspotY;
        internal IntPtr Mask;
        internal IntPtr Color;
    }

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetDC(IntPtr window);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(IntPtr window, IntPtr context);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateCompatibleDC(IntPtr context);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(IntPtr context);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateDIBSection(IntPtr context, ref BitmapInfoHeader header, int usage, out IntPtr bits,
        IntPtr section, int offset);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr SelectObject(IntPtr context, IntPtr item);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BitBlt(IntPtr target, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, int operation);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GdiFlush();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorInfo(ref CursorInfo info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetIconInfo(IntPtr icon, out IconInfo info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DrawIconEx(IntPtr context, int x, int y, IntPtr icon, int width, int height, int step, IntPtr brush, int flags);
}
