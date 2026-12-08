using System.Runtime.InteropServices;
using Drawing = System.Drawing;

namespace Framelet;

/// <summary>A monitor in physical pixels.</summary>
internal sealed record Display(Drawing.Rectangle Bounds, Drawing.Rectangle WorkingArea, bool Primary);

/// <summary>Monitor and pointer information from Windows, in the physical pixels this per-monitor DPI app uses.</summary>
internal static partial class Displays
{
    private const uint Nearest = 2;
    private const uint PrimaryFlag = 1;

    internal static IReadOnlyList<Display> All
    {
        get
        {
            var displays = new List<Display>();
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
            {
                if (Read(monitor) is { } display)
                    displays.Add(display);
                return true;
            }, IntPtr.Zero);
            return displays;
        }
    }

    internal static Display Primary => All.FirstOrDefault(display => display.Primary) ?? FromPoint(Drawing.Point.Empty);

    internal static Display FromPoint(Drawing.Point point) =>
        Read(Native.MonitorFromPoint(new Native.ScreenPoint { X = point.X, Y = point.Y }, Nearest)) ?? Fallback;

    internal static Display FromRectangle(Drawing.Rectangle rectangle)
    {
        var rect = new Native.WindowRect { Left = rectangle.Left, Top = rectangle.Top, Right = rectangle.Right, Bottom = rectangle.Bottom };
        return Read(Native.MonitorFromRect(ref rect, Nearest)) ?? Fallback;
    }

    internal static Display FromWindow(IntPtr window) => Read(Native.MonitorFromWindow(window, Nearest)) ?? Fallback;

    internal static Drawing.Rectangle VirtualScreen => new(Native.GetSystemMetrics(76), Native.GetSystemMetrics(77),
        Native.GetSystemMetrics(78), Native.GetSystemMetrics(79));

    internal static Drawing.Point Cursor => Native.GetCursorPos(out var point) ? new Drawing.Point(point.X, point.Y) : Drawing.Point.Empty;

    /// <summary>
    /// Moves a floating panel next to <paramref name="selection"/>: below it, above, to the right or to the left,
    /// whichever fits on the same monitor, and into the corner when the selection fills the screen.
    /// </summary>
    internal static void PlaceOutside(IntPtr window, Drawing.Rectangle selection)
    {
        var area = FromRectangle(selection).WorkingArea;
        if (window == IntPtr.Zero || !Native.GetWindowRect(window, out var size))
            return;

        const int gap = 10;
        var width = size.Right - size.Left;
        var height = size.Bottom - size.Top;
        var x = Math.Clamp(selection.Right - width, area.Left, Math.Max(area.Left, area.Right - width));
        var y = Math.Clamp(selection.Top, area.Top, Math.Max(area.Top, area.Bottom - height));
        var top = selection.Top - height - gap;
        var bottom = selection.Bottom + gap;
        var left = selection.Left - width - gap;
        var right = selection.Right + gap;
        var position = bottom + height <= area.Bottom ? new Drawing.Point(x, bottom)
            : top >= area.Top ? new Drawing.Point(x, top)
            : right + width <= area.Right ? new Drawing.Point(right, y)
            : left >= area.Left ? new Drawing.Point(left, y)
            : new Drawing.Point(Math.Max(area.Left, area.Right - width - gap), Math.Max(area.Top, area.Bottom - height - gap));
        const uint noActivateOrResize = 0x0010 | 0x0001 | 0x0004;
        Native.SetWindowPos(window, IntPtr.Zero, position.X, position.Y, 0, 0, noActivateOrResize);
    }

    private static Display Fallback
    {
        get
        {
            var screen = new Drawing.Rectangle(0, 0, Native.GetSystemMetrics(0), Native.GetSystemMetrics(1));
            return new Display(screen, screen, true);
        }
    }

    private static Display? Read(IntPtr monitor)
    {
        var info = new Native.MonitorInfo { Size = Marshal.SizeOf<Native.MonitorInfo>() };
        if (monitor == IntPtr.Zero || !Native.GetMonitorInfo(monitor, ref info))
            return null;
        return new Display(ToRectangle(info.Monitor), ToRectangle(info.Work), (info.Flags & PrimaryFlag) != 0);
    }

    private static Drawing.Rectangle ToRectangle(Native.WindowRect rect) => Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
}

internal static partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct MonitorInfo
    {
        internal int Size;
        internal WindowRect Monitor;
        internal WindowRect Work;
        internal uint Flags;
    }

    internal delegate bool MonitorEnumerator(IntPtr monitor, IntPtr context, IntPtr rect, IntPtr state);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumDisplayMonitors(IntPtr context, IntPtr clip, MonitorEnumerator callback, IntPtr state);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [LibraryImport("user32.dll")]
    internal static partial IntPtr MonitorFromPoint(ScreenPoint point, uint flags);

    [LibraryImport("user32.dll")]
    internal static partial IntPtr MonitorFromRect(ref WindowRect rect, uint flags);

    [LibraryImport("user32.dll")]
    internal static partial IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [LibraryImport("user32.dll")]
    internal static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetCursorPos(out ScreenPoint point);
}
