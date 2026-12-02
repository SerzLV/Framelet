using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Forms = System.Windows.Forms;
using ShapePath = System.Windows.Shapes.Path;

namespace Framelet;

/// <summary>Shows the content of QR codes and asks before opening a link.</summary>
internal sealed class QrCodeWindow : Window
{
    private readonly Func<string, Task> _copy;
    private readonly TextBlock _site = new() { FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _value;
    private readonly StackPanel _warnings = new() { Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock _question = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0) };
    private readonly TextBlock _status = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _open;
    private readonly Button _dismiss;
    private string _selected = "";

    internal QrCodeWindow(IReadOnlyList<string> values, Func<string, Task> copy)
    {
        _copy = copy;
        Title = UiText.Get("QrCode");
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14;
        Foreground = Brush("Text");
        Background = Brushes.Transparent;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Height;
        Width = 440;
        UseLayoutRounding = true;

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent };
        var icon = new ShapePath
        {
            Style = (Style)FindResource("Icon"), Data = (Geometry)FindResource("QrIcon"), Stroke = Brush("Accent"),
            Width = 18, Height = 18, Margin = new Thickness(0, 0, 9, 0)
        };
        header.Children.Add(icon);
        header.Children.Add(new TextBlock { Text = Title, FontSize = 16, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
        header.MouseLeftButtonDown += (_, _) => DragMove();

        _value = new TextBox
        {
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120, FontSize = 13,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 8, 0, 0)
        };
        AutomationProperties.SetName(_value, Title);
        _status.Foreground = Brush("Muted");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);

        var copyButton = new Button { Content = UiText.Get("Copy"), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(10, 6, 10, 6) };
        copyButton.Click += async (_, _) => await CopyAsync();
        _dismiss = new Button { IsCancel = true, IsDefault = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 7, 0) };
        _open = new Button { Content = UiText.Get("QrOpen"), Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(14, 6, 14, 6) };
        _open.Click += (_, _) =>
        {
            Link = QrCodeLink.Parse(_selected);
            DialogResult = true;
        };
        var actions = new DockPanel { Margin = new Thickness(0, 16, 0, 0), LastChildFill = true };
        foreach (var button in new[] { _open, _dismiss })
        {
            DockPanel.SetDock(button, Dock.Right);
            actions.Children.Add(button);
        }
        DockPanel.SetDock(copyButton, Dock.Left);
        actions.Children.Add(copyButton);
        actions.Children.Add(_status);

        var content = new StackPanel();
        content.Children.Add(header);
        if (values.Count > 1)
            content.Children.Add(CreateChoices(values));
        content.Children.Add(_site);
        content.Children.Add(_value);
        content.Children.Add(_warnings);
        content.Children.Add(_question);
        content.Children.Add(actions);
        Content = new Border
        {
            Background = Brush("Panel"), BorderBrush = Brush("Stroke"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(18, 15, 18, 15), Child = content
        };
        Select(values[0]);
        SizeChanged += (_, _) => Place();
        // Enter answers No until the person chooses to open the link.
        Loaded += (_, _) => _dismiss.Focus();
    }

    internal Uri? Link { get; private set; }

    internal static Uri? Ask(Window owner, IReadOnlyList<string> values, Func<string, Task> copy)
    {
        var window = new QrCodeWindow(values, copy) { Owner = owner, Topmost = owner.Topmost };
        return window.ShowDialog() == true ? window.Link : null;
    }

    private UIElement CreateChoices(IReadOnlyList<string> values)
    {
        var choices = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];
            var choice = new RadioButton
            {
                IsChecked = index == 0, GroupName = "QrCodes", FontSize = 12, Foreground = Brush("Text"), Margin = new Thickness(0, 0, 0, 5),
                Content = new TextBlock { Text = QrCodeLink.Visible(value).ReplaceLineEndings(" "), TextTrimming = TextTrimming.CharacterEllipsis }
            };
            choice.Checked += (_, _) => Select(value);
            choices.Children.Add(choice);
        }
        return new ScrollViewer { Content = choices, MaxHeight = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    private void Select(string value)
    {
        _selected = value;
        _status.Text = "";
        var link = QrCodeLink.Parse(value);
        // The encoded address shows exactly what the browser would receive.
        _value.Text = link?.AbsoluteUri ?? QrCodeLink.Visible(value);
        _site.Text = link is null ? UiText.Get("QrTextTitle") : QrCodeLink.Site(link);
        _warnings.Children.Clear();
        if (link is not null)
            foreach (var key in QrCodeLink.Warnings(link))
                _warnings.Children.Add(new TextBlock
                {
                    Text = $"⚠ {UiText.Get(key)}", FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4),
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 196, 107))
                });
        _question.Text = UiText.Get(link is null ? "QrTextNote" : "QrOpenQuestion");
        _open.Visibility = link is null ? Visibility.Collapsed : Visibility.Visible;
        _dismiss.Content = UiText.Get(link is null ? "QrClose" : "QrDecline");
    }

    private async Task CopyAsync()
    {
        try
        {
            await _copy(_selected);
            _status.Text = UiText.Get("Copied");
        }
        catch (System.Runtime.InteropServices.ExternalException error)
        {
            Trace.WriteLine(error);
            _status.Text = UiText.Get("WindowsOperationFailure");
        }
    }

    private void Place()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !Native.GetWindowRect(handle, out var bounds))
            return;

        const uint keepSizeOrderAndActivation = 0x0001 | 0x0004 | 0x0010;
        var area = Forms.Screen.FromHandle(Owner is null ? handle : new WindowInteropHelper(Owner).Handle).WorkingArea;
        Native.SetWindowPos(handle, IntPtr.Zero, area.Left + (area.Width - (bounds.Right - bounds.Left)) / 2,
            area.Top + (area.Height - (bounds.Bottom - bounds.Top)) / 2, 0, 0, keepSizeOrderAndActivation);
    }

    private Brush Brush(string key) => (Brush)FindResource(key);
}
