using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Framelet.Recording;
using Drawing = System.Drawing;

namespace Framelet;

/// <summary>
/// A see-through layer over the recorded area for arrows, frames and pen strokes while recording. The window itself
/// stays out of the recording: the drawings are rendered without selection handles and blended into each frame by the
/// recorder. When drawing is off, clicks pass through to the windows underneath and the drawings stay in place.
/// </summary>
internal sealed class RecordingSketch : Window
{
    /// <summary>The editor tools that make sense over a live screen.</summary>
    internal static readonly EditorTool[] Tools =
        [EditorTool.Pen, EditorTool.Arrow, EditorTool.Rectangle, EditorTool.Ellipse, EditorTool.Marker, EditorTool.Number, EditorTool.Select];

    internal static readonly Color DefaultInk = Color.FromRgb(0xFF, 0x65, 0x6F);

    // Almost invisible, but enough for Windows to send clicks on empty parts of the layer to this window.
    private static readonly Brush CatchClicks = Frozen(Color.FromArgb(1, 0, 0, 0));
    private readonly Drawing.Rectangle _area;
    private readonly Border _surface;
    private bool _rendering;
    private bool _dirty;

    internal RecordingSketch(Drawing.Rectangle area)
    {
        _area = area;
        Title = UiText.Get("RecordDraw");
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        UseLayoutRounding = true;
        // Placed in screen pixels once the window exists.
        Left = Top = -32000;
        Width = Height = 1;
        Editor.HorizontalAlignment = HorizontalAlignment.Left;
        Editor.VerticalAlignment = VerticalAlignment.Top;
        _surface = new Border { Child = Editor, ClipToBounds = true };
        Content = _surface;
        // A two-color palette of transparent keeps the blank picture under the drawings small even on a 4K screen.
        var stride = (area.Width + 7) / 8;
        Editor.Reset(BitmapSource.Create(area.Width, area.Height, 96, 96, PixelFormats.Indexed1,
            new BitmapPalette([Colors.Transparent, Colors.Transparent]), new byte[stride * area.Height], stride));
        Editor.SetDrawingDefaults(DefaultInk, 4);
        Editor.Tool = EditorTool.Pen;
        Editor.Changed += Refresh;
        Editor.SelectionChanged += Refresh;
        PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
                Refresh();
        };
        PreviewMouseUp += (_, _) => Refresh();
        KeyDown += OnKeyDown;
        SourceInitialized += (_, _) =>
        {
            CaptureExclusion.Apply(Handle);
            ApplyInputStyle();
            AlignToPixels();
        };
        Loaded += (_, _) => Dispatcher.InvokeAsync(AlignToPixels, DispatcherPriority.Loaded);
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(AlignToPixels, DispatcherPriority.Loaded);
    }

    internal EditorSurface Editor { get; } = new();

    /// <summary>True while clicks draw; false while they go to the windows underneath.</summary>
    internal bool IsDrawing { get; private set; }

    /// <summary>The drawings as they go into the video, or null when there are none.</summary>
    internal SketchLayer? Layer { get; private set; }

    internal event Action<SketchLayer?>? LayerChanged;
    internal event Action<bool>? DrawingChanged;
    internal event Action<EditorTool>? ToolChanged;

    private IntPtr Handle => new WindowInteropHelper(this).Handle;

    internal void SetDrawing(bool drawing)
    {
        IsDrawing = drawing;
        _surface.Background = drawing ? CatchClicks : null;
        if (!drawing)
        {
            Editor.CancelDraft();
            Editor.DeselectAnnotation();
        }
        ApplyInputStyle();
        if (drawing)
        {
            if (!IsVisible)
                Show();
            Activate();
            Editor.Focus();
        }
        else if (!Editor.HasAnnotations)
        {
            Hide();
        }
        Refresh();
        DrawingChanged?.Invoke(drawing);
    }

    internal void SetTool(EditorTool tool)
    {
        if (!Tools.Contains(tool))
            return;
        Editor.Tool = tool;
        ToolChanged?.Invoke(tool);
    }

    internal void Undo()
    {
        Editor.Undo();
        if (!IsDrawing && !Editor.HasAnnotations)
            Hide();
        Refresh();
    }

    /// <summary>Removes every drawing at once.</summary>
    internal void ClearAll()
    {
        Editor.Clear();
        if (!IsDrawing)
            Hide();
        Refresh();
    }

    /// <summary>Renders the drawings for the video. Only the latest state matters, so a burst of changes renders once.</summary>
    internal async void Refresh()
    {
        if (_rendering)
        {
            _dirty = true;
            return;
        }
        _rendering = true;
        try
        {
            do
            {
                _dirty = false;
                var marks = Editor.LiveMarks();
                var (width, height) = (_area.Width, _area.Height);
                var layer = marks.Length == 0 ? null : await Task.Run(() => EditorSurface.RenderLayer(marks, width, height));
                Layer = layer;
                LayerChanged?.Invoke(layer);
            }
            while (_dirty);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OutOfMemoryException or ArgumentException)
        {
            // The screen keeps showing the drawings; only this update misses the video.
            Trace.WriteLine(ex);
        }
        finally
        {
            _rendering = false;
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        var control = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (e.Key == Key.Escape)
            SetDrawing(false);
        else if (control && e.Key == Key.Z)
            Undo();
        else if (control && e.Key == Key.Y)
        {
            Editor.Redo();
            Refresh();
        }
        else if (e.Key is Key.Delete or Key.Back && Editor.DeleteSelection())
            Refresh();
        else if (Keyboard.Modifiers == ModifierKeys.None && EditorSurface.ToolForKey(e.Key) is { } tool && Tools.Contains(tool))
            SetTool(tool);
        else
            return;
        e.Handled = true;
    }

    /// <summary>Clicks pass through and the window cannot take focus unless the user is drawing.</summary>
    private void ApplyInputStyle()
    {
        var handle = Handle;
        if (handle == IntPtr.Zero)
            return;
        const int extendedStyle = -20, transparent = 0x20, toolWindow = 0x80, noActivate = 0x08000000;
        var style = Native.GetExtendedWindowStyle(handle) | toolWindow;
        style = IsDrawing ? style & ~(transparent | noActivate) : style | transparent | noActivate;
        CaptureExclusion.SetWindowLong(handle, extendedStyle, style);
    }

    private void AlignToPixels()
    {
        var handle = Handle;
        if (handle == IntPtr.Zero)
            return;
        const uint noZOrder = 0x0004, noActivate = 0x0010;
        Native.SetWindowPos(handle, IntPtr.Zero, _area.X, _area.Y, _area.Width, _area.Height, noZOrder | noActivate);
        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = 1 / dpi.DpiScaleX;
        var scaleY = 1 / dpi.DpiScaleY;
        if (Editor.LayoutTransform is not ScaleTransform transform || transform.ScaleX != scaleX || transform.ScaleY != scaleY)
        {
            Editor.LayoutTransform = new ScaleTransform(scaleX, scaleY);
            Editor.SetZoom(Math.Min(scaleX, scaleY));
            // Lines are measured in screen pixels, so they keep the same look at any display scale.
            if (!Editor.HasAnnotations)
                Editor.SetDrawingDefaults(Editor.Ink, Math.Round(4 * dpi.DpiScaleX));
        }
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
