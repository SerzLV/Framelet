using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Framelet;

/// <summary>A short message for captures that finish without opening the workspace.</summary>
internal sealed class CaptureNotice : Window
{
    private static CaptureNotice? _current;
    private readonly TextBlock _message;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2.6) };
    private readonly Drawing.Rectangle _area;

    private CaptureNotice(Drawing.Rectangle area)
    {
        _area = area;
        Title = "Framelet";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.WidthAndHeight;
        MaxWidth = 420;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = (Brush)FindResource("Text");
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        IsHitTestVisible = false;
        _message = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Polite);
        Content = new Border
        {
            Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Stroke"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Child = _message
        };
        SizeChanged += (_, _) => Place();
        _timer.Tick += (_, _) => Close();
        Closed += (_, _) =>
        {
            _timer.Stop();
            if (_current == this)
                _current = null;
        };
    }

    internal static void Show(string message, Drawing.Rectangle? region = null, bool keep = false)
    {
        Dismiss();
        var point = region is { } bounds ? new Drawing.Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2)
            : CaptureService.CursorPosition;
        _current = new CaptureNotice(Forms.Screen.FromPoint(point).WorkingArea);
        _current._message.Text = message;
        _current.Show();
        _current.Place();
        if (!keep)
            _current._timer.Start();
    }

    /// <summary>Removes the message so it cannot appear in the next capture.</summary>
    internal static void Dismiss() => _current?.Close();

    private void Place()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !Native.GetWindowRect(handle, out var bounds))
            return;

        const uint keepSizeAndActivation = 0x0001 | 0x0010;
        var gap = (int)Math.Round(28 * Native.GetDpiForWindow(handle) / 96d);
        var left = _area.Left + (_area.Width - (bounds.Right - bounds.Left)) / 2;
        var top = _area.Bottom - (bounds.Bottom - bounds.Top) - gap;
        Native.SetWindowPos(handle, new IntPtr(-1), left, top, 0, 0, keepSizeAndActivation);
    }
}
