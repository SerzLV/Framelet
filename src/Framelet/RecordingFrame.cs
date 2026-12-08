using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Drawing = System.Drawing;

namespace Framelet;

/// <summary>
/// A thin frame around the recorded area. It is four small strips rather than one transparent window over the area:
/// nothing covers what is being recorded, so Windows does not have to blend an extra layer over a playing video or a
/// game on every frame. Clicks pass through the strips and they never appear in the recording.
/// </summary>
internal sealed class RecordingFrame
{
    private const int Thickness = 3;
    private static readonly Brush Recording = Frozen(Color.FromRgb(255, 90, 95));
    private static readonly Brush Paused = Frozen(Color.FromRgb(163, 174, 188));
    private readonly Strip[] _strips;

    internal RecordingFrame(Drawing.Rectangle area)
    {
        _strips =
        [
            new(new Drawing.Rectangle(area.Left - Thickness, area.Top - Thickness, area.Width + Thickness * 2, Thickness)),
            new(new Drawing.Rectangle(area.Left - Thickness, area.Bottom, area.Width + Thickness * 2, Thickness)),
            new(new Drawing.Rectangle(area.Left - Thickness, area.Top, Thickness, area.Height)),
            new(new Drawing.Rectangle(area.Right, area.Top, Thickness, area.Height))
        ];
    }

    internal void Show()
    {
        foreach (var strip in _strips)
            strip.Show();
    }

    internal void Close()
    {
        foreach (var strip in _strips)
            strip.Close();
    }

    internal void SetPaused(bool paused)
    {
        foreach (var strip in _strips)
            strip.Background = paused ? Paused : Recording;
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private sealed class Strip : Window
    {
        private readonly Drawing.Rectangle _bounds;

        internal Strip(Drawing.Rectangle bounds)
        {
            _bounds = bounds;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Background = Recording;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            IsHitTestVisible = false;
            Focusable = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            // Placed in screen pixels once the window exists; this only keeps the first frame small.
            Width = Height = 1;
            Left = Top = -32000;
            SourceInitialized += (_, _) =>
            {
                var handle = new WindowInteropHelper(this).Handle;
                const int extendedStyle = -20, transparent = 0x20, toolWindow = 0x80, noActivate = 0x08000000;
                CaptureExclusion.SetWindowLong(handle, extendedStyle, Native.GetExtendedWindowStyle(handle) | transparent | toolWindow | noActivate);
                CaptureExclusion.Apply(handle);
                Place();
            };
            // Moving onto a screen with another scale makes WPF resize the window, so place it again afterwards.
            Loaded += (_, _) => Dispatcher.InvokeAsync(Place, DispatcherPriority.Loaded);
        }

        private void Place()
        {
            const uint noActivate = 0x0010;
            Native.SetWindowPos(new WindowInteropHelper(this).Handle, new IntPtr(-1), _bounds.Left, _bounds.Top,
                _bounds.Width, _bounds.Height, noActivate);
        }
    }
}

internal static partial class CaptureExclusion
{
    internal static void Apply(IntPtr window)
    {
        const uint excludeFromCapture = 0x11;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            SetWindowDisplayAffinity(window, excludeFromCapture);
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW")]
    internal static partial int SetWindowLong(IntPtr window, int index, int value);
}
