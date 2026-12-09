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
    // The pixels under the drawn cursor, halo and click rings. A screen that did not change is not copied again, so
    // they are wiped off before the next frame instead of leaving a trail.
    private const int CursorPatch = 256;
    private readonly List<byte[]> _patchBuffers = [];
    private readonly List<Drawing.Rectangle> _patches = [];
    private readonly List<Click> _clicks = [];
    private bool _leftDown, _rightDown;
    private bool _disposed;

    private volatile SketchLayer? _sketch;

    /// <summary>Drawings to blend into every frame, under the pointer.</summary>
    internal SketchLayer? Sketch
    {
        get => _sketch;
        set => _sketch = value;
    }

    /// <summary>Draws a halo around the pointer and a ring for every click.</summary>
    internal bool HighlightPointer { get; init; }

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
        // Reading the buttons once clears the "pressed since last check" bit, so a click from before the recording
        // does not show a ring in the first frame.
        GetAsyncKeyState(0x01);
        GetAsyncKeyState(0x02);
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
        RestorePatches();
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
        GdiFlush();
        if (_sketch is { } sketch)
        {
            var frame = new Span<byte>(_bits, Stride * Height);
            foreach (var piece in sketch.Pieces)
            {
                SavePatch(piece.Bounds);
                piece.BlendInto(frame, Width, Height, Stride);
            }
        }
        if (cursor)
            DrawCursor();
        GdiFlush();
        return new ReadOnlySpan<byte>(_bits, Stride * Height);
    }

    /// <summary>
    /// The pointer in the last frame grabbed with the cursor, relative to the area, and which buttons went down since
    /// the frame before. Recordings keep it so the edit window can zoom in on clicks.
    /// </summary>
    internal PointerState Pointer { get; private set; }

    internal readonly record struct PointerState(int X, int Y, bool Visible, bool LeftDown, bool RightDown, bool LeftClick, bool RightClick);

    private PointerState PollPointer(in CursorInfo info)
    {
        const int showing = 1, leftButton = 0x01, rightButton = 0x02;
        var leftState = GetAsyncKeyState(leftButton);
        var rightState = GetAsyncKeyState(rightButton);
        var left = (leftState & 0x8000) != 0;
        var right = (rightState & 0x8000) != 0;
        // The low bit says the button went down since the last check: a click shorter than one frame still counts.
        var leftClick = (left || (leftState & 1) != 0) && !_leftDown;
        var rightClick = (right || (rightState & 1) != 0) && !_rightDown;
        _leftDown = left;
        _rightDown = right;
        return new PointerState(info.X - _bounds.X, info.Y - _bounds.Y, (info.Flags & showing) != 0, left, right, leftClick, rightClick);
    }

    private void DrawCursor()
    {
        const int showing = 1, normal = 3;
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info))
        {
            Pointer = default;
            return;
        }
        Pointer = PollPointer(info);
        if (HighlightPointer)
            DrawHighlight(Pointer);
        if ((info.Flags & showing) == 0 || info.Cursor == IntPtr.Zero)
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
        if (x < _bounds.Width && y < _bounds.Height && x > -CursorPatch && y > -CursorPatch)
        {
            SavePatch(new Drawing.Rectangle(x, y, CursorPatch, CursorPatch));
            DrawIconEx(_memory, x, y, info.Cursor, 0, 0, 0, IntPtr.Zero, normal);
        }
    }

    private void DrawHighlight(PointerState pointer)
    {
        var (x, y, visible) = (pointer.X, pointer.Y, pointer.Visible);
        var (left, right) = (pointer.LeftDown, pointer.RightDown);
        var now = System.Diagnostics.Stopwatch.GetTimestamp() * 10_000_000 / System.Diagnostics.Stopwatch.Frequency;
        if (pointer.LeftClick)
            _clicks.Add(new Click(x, y, now, PointerHighlight.LeftClick));
        if (pointer.RightClick)
            _clicks.Add(new Click(x, y, now, PointerHighlight.RightClick));
        _clicks.RemoveAll(click => now - click.Time > PointerHighlight.ClickDuration);

        // Sizes follow the Windows pointer size, so the highlight grows with display scaling.
        var scale = Math.Max(1, GetSystemMetrics(13) / 32d);
        var frame = new Span<byte>(_bits, Stride * Height);
        if (visible)
        {
            var radius = 20 * scale;
            SavePatch(PointerHighlight.Bounds(x, y, radius));
            var pressed = left || right;
            PointerHighlight.Disc(frame, Width, Height, Stride, x, y, radius,
                pressed ? PointerHighlight.Pressed : PointerHighlight.Halo, pressed ? 0.5 : 0.35);
        }
        foreach (var click in _clicks)
        {
            var (radius, opacity) = PointerHighlight.ClickRing(now - click.Time, scale);
            SavePatch(PointerHighlight.Bounds(click.X, click.Y, radius + 3 * scale));
            PointerHighlight.Ring(frame, Width, Height, Stride, click.X, click.Y, radius, 3 * scale, click.Shade, opacity);
        }
    }

    /// <summary>Keeps the pixels of an area that is about to be drawn over, so the next frame can put them back.</summary>
    private void SavePatch(Drawing.Rectangle area)
    {
        area = Drawing.Rectangle.Intersect(area, new Drawing.Rectangle(0, 0, _bounds.Width, _bounds.Height));
        if (area.IsEmpty)
            return;
        var length = area.Width * area.Height * 4;
        var index = _patches.Count;
        if (index == _patchBuffers.Count)
            _patchBuffers.Add(new byte[length]);
        else if (_patchBuffers[index].Length < length)
            _patchBuffers[index] = new byte[length];
        _patches.Add(area);
        var rowBytes = area.Width * 4;
        for (var row = 0; row < area.Height; row++)
            new ReadOnlySpan<byte>(_bits + (long)(area.Y + row) * Stride + area.X * 4L, rowBytes).CopyTo(_patchBuffers[index].AsSpan(row * rowBytes));
    }

    private void RestorePatches()
    {
        // Later patches may cover earlier drawing, so they are put back first.
        for (var index = _patches.Count - 1; index >= 0; index--)
        {
            var area = _patches[index];
            var rowBytes = area.Width * 4;
            for (var row = 0; row < area.Height; row++)
                _patchBuffers[index].AsSpan(row * rowBytes, rowBytes)
                    .CopyTo(new Span<byte>(_bits + (long)(area.Y + row) * Stride + area.X * 4L, rowBytes));
        }
        _patches.Clear();
    }

    private readonly record struct Click(int X, int Y, long Time, PointerHighlight.Shade Shade);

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
    private static partial short GetAsyncKeyState(int key);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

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
