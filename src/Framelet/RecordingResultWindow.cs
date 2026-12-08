using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Framelet.Recording;
using Drawing = System.Drawing;

namespace Framelet;

/// <summary>The card shown after a recording is saved: copy the file for a chat, open it, or show it in its folder.</summary>
internal sealed class RecordingResultWindow : Window
{
    private static RecordingResultWindow? _current;
    private readonly RecordingResult _result;
    private readonly Drawing.Rectangle _area;
    private readonly TextBlock _status;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(12) };

    private RecordingResultWindow(RecordingResult result, Drawing.Rectangle area)
    {
        _result = result;
        _area = area;
        Title = "Framelet";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.WidthAndHeight;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = (Brush)FindResource("Text");
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;

        var heading = new TextBlock { Text = UiText.Get("RecordSaved"), FontSize = 14, FontWeight = FontWeights.SemiBold };
        var details = new TextBlock
        {
            Text = string.Join("   ·   ", Path.GetFileName(result.Path), Duration(result.Duration), Size(result.Size)),
            FontSize = 12, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 3, 0, 10),
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 420
        };
        _status = new TextBlock { FontSize = 12, Foreground = (Brush)FindResource("Accent"), Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);

        var copy = new Button { Content = UiText.Get("RecordCopyFile"), Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(12, 6, 12, 6) };
        copy.Click += async (_, _) => await CopyAsync();
        var open = new Button { Content = UiText.Get("RecordOpen"), Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(6, 0, 0, 0) };
        open.Click += (_, _) => Launch(result.Path, false);
        var folder = new Button
        {
            Content = UiText.Get("RecordShowInFolder"), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(4, 0, 0, 0)
        };
        folder.Click += (_, _) => Launch(result.Path, true);
        var close = new Button
        {
            Style = (Style)FindResource("IconButton"), Width = 27, Height = 26, Padding = new Thickness(5), VerticalAlignment = VerticalAlignment.Top,
            Content = new System.Windows.Shapes.Path { Style = (Style)FindResource("Icon"), Data = (Geometry)FindResource("CloseIcon") }
        };
        close.SetResourceReference(ToolTipProperty, UiText.Key("RecordClose"));
        close.Click += (_, _) => Close();

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(copy);
        actions.Children.Add(open);
        actions.Children.Add(folder);
        var text = new StackPanel();
        text.Children.Add(heading);
        text.Children.Add(details);
        text.Children.Add(actions);
        text.Children.Add(_status);
        var layout = new DockPanel();
        DockPanel.SetDock(close, Dock.Right);
        layout.Children.Add(close);
        layout.Children.Add(text);
        Content = new Border
        {
            Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Stroke"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(15, 12, 10, 13), Child = layout
        };

        // The card stays while the pointer is over it and closes a while after it leaves.
        _timer.Tick += (_, _) => Close();
        MouseEnter += (_, _) => _timer.Stop();
        MouseLeave += (_, _) => _timer.Start();
        SizeChanged += (_, _) => Place();
        SourceInitialized += (_, _) => CaptureExclusion.Apply(new WindowInteropHelper(this).Handle);
        Closed += (_, _) =>
        {
            _timer.Stop();
            if (_current == this)
                _current = null;
        };
    }

    internal static void Show(RecordingResult result, Drawing.Rectangle area)
    {
        _current?.Close();
        _current = new RecordingResultWindow(result, area);
        _current.Show();
        _current.Place();
        _current._timer.Start();
    }

    internal static string Duration(TimeSpan duration) => duration.TotalHours >= 1
        ? duration.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
        : duration.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    internal static string Size(long bytes) => bytes >= 1024 * 1024
        ? UiText.Format("RecordSizeMegabytes", Math.Round(bytes / 1024d / 1024d, 1))
        : UiText.Format("RecordSizeKilobytes", Math.Max(1, (long)Math.Round(bytes / 1024d)));

    private async Task CopyAsync()
        => ShowStatus(UiText.Get(await RecordingFileActions.CopyAsync(_result.Path) ? "RecordFileCopied" : "RecordClipboardFailed"));

    private void Launch(string path, bool folder)
    {
        if (folder ? RecordingFileActions.ShowInFolder(path) : RecordingFileActions.Open(path))
            Close();
        else
            ShowStatus(UiText.Get("RecordOpenFailed"));
    }

    private void ShowStatus(string message)
    {
        _status.Text = message;
        _status.Visibility = Visibility.Visible;
    }

    private void Place()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !Native.GetWindowRect(handle, out var bounds))
            return;
        var area = Displays.FromRectangle(_area).WorkingArea;
        var gap = (int)Math.Round(28 * Native.GetDpiForWindow(handle) / 96d);
        var left = area.Left + (area.Width - (bounds.Right - bounds.Left)) / 2;
        var top = area.Bottom - (bounds.Bottom - bounds.Top) - gap;
        const uint keepSizeAndActivation = 0x0001 | 0x0010;
        Native.SetWindowPos(handle, new IntPtr(-1), left, top, 0, 0, keepSizeAndActivation);
    }
}

/// <summary>What can be done with a saved recording, from the result card and from history.</summary>
internal static class RecordingFileActions
{
    /// <summary>Puts the file on the clipboard, so it can be pasted into a chat or a folder. False when the clipboard is busy.</summary>
    internal static async Task<bool> CopyAsync(string path)
    {
        var files = new StringCollection { path };
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Clipboard.SetFileDropList(files);
                return true;
            }
            catch (ExternalException ex) when (attempt < 3)
            {
                Trace.WriteLine(ex);
                await Task.Delay(80);
            }
            catch (ExternalException ex)
            {
                Trace.WriteLine(ex);
                return false;
            }
        }
    }

    /// <summary>Opens the recording in the default player.</summary>
    internal static bool Open(string path)
        => Launch(new ProcessStartInfo(path) { UseShellExecute = true });

    /// <summary>Opens the folder with the recording selected.</summary>
    internal static bool ShowInFolder(string path)
        => Launch(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", path }, UseShellExecute = false });

    private static bool Launch(ProcessStartInfo start)
    {
        try
        {
            Process.Start(start)?.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            Trace.WriteLine(ex);
            return false;
        }
    }
}
