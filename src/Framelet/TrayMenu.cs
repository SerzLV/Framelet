using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ShapePath = System.Windows.Shapes.Path;

namespace Framelet;

/// <summary>The tray menu, drawn by WPF in the app's own style.</summary>
internal sealed class TrayMenu : ContextMenu
{
    private static readonly SolidColorBrush ExitColor = Frozen(Color.FromRgb(255, 170, 178));
    private static readonly SolidColorBrush IconColor = Frozen(Color.FromRgb(207, 246, 137));
    private static readonly SolidColorBrush ShortcutColor = Frozen(Color.FromRgb(174, 191, 207));
    private static readonly SolidColorBrush DividerColor = Frozen(Color.FromRgb(57, 71, 87));
    private static readonly ControlTemplate Divider = CreateDivider();
    private readonly Dictionary<string, (TextBlock Label, TextBlock Shortcut)> _commands = [];

    internal TrayMenu()
    {
        Style = (Style)FindResource("HistoryMenu");
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        MinWidth = 250;
        HasDropShadow = true;
        Placement = PlacementMode.MousePoint;
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 6, 8, 4) };
        brand.Children.Add(new Image
        {
            Source = BitmapFrame.Create(new Uri("pack://application:,,,/Framelet;component/Assets/Framelet.ico")), Width = 20, Height = 20,
            Margin = new Thickness(0, 0, 8, 0)
        });
        brand.Children.Add(new TextBlock { Text = "Framelet", FontSize = 15, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
        // A plain element would be wrapped in a menu item that can be clicked.
        Items.Add(new MenuItem
        {
            Style = (Style)FindResource("HistoryMenuItem"), Header = brand, Padding = new Thickness(0),
            IsHitTestVisible = false, Focusable = false
        });
        AddSeparator();
        // The tray icon has no window of its own. Activating the menu lets a click elsewhere close it.
        Opened += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource source)
                Native.SetForegroundWindow(source.Handle);
        };
    }

    internal void AddCommand(string label, string icon, Action action)
    {
        var exit = label == "TrayExit";
        var text = new TextBlock { Text = UiText.Get(label), VerticalAlignment = VerticalAlignment.Center };
        var shortcut = new TextBlock { Foreground = ShortcutColor, FontSize = 12, Margin = new Thickness(24, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var header = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(shortcut, Dock.Right);
        header.Children.Add(shortcut);
        header.Children.Add(text);
        var item = new MenuItem
        {
            Style = (Style)FindResource("HistoryMenuItem"), Header = header, Foreground = exit ? ExitColor : (Brush)FindResource("Text"),
            Icon = new ShapePath { Style = (Style)FindResource("Icon"), Data = (Geometry)FindResource(icon + "Icon"), Stroke = exit ? ExitColor : IconColor, Width = 16, Height = 16 }
        };
        item.Click += (_, _) => action();
        _commands.Add(label, (text, shortcut));
        Items.Add(item);
    }

    internal void AddSeparator() => Items.Add(new Separator { Template = Divider, Focusable = false });

    private static ControlTemplate CreateDivider()
    {
        var line = new FrameworkElementFactory(typeof(Border));
        line.SetValue(HeightProperty, 1d);
        line.SetValue(MarginProperty, new Thickness(8, 5, 8, 5));
        line.SetValue(Border.BackgroundProperty, DividerColor);
        var template = new ControlTemplate(typeof(Separator)) { VisualTree = line };
        template.Seal();
        return template;
    }

    internal void SetShortcut(string label, string shortcut) => _commands[label].Shortcut.Text = shortcut;

    internal void UpdateLanguage()
    {
        foreach (var (key, command) in _commands)
            command.Label.Text = UiText.Get(key);
    }

    internal void ShowAtPointer()
    {
        IsOpen = false;
        IsOpen = true;
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
