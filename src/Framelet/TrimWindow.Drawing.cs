using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Framelet.Recording;

namespace Framelet;

/// <summary>
/// Drawing over the video with the screenshot editor's tools. Each finished arrow, frame, stroke, number or text
/// becomes a drawing of its own on the third lane, shown from the playhead to the end of the kept part; its edges set
/// when it appears and disappears.
/// </summary>
internal partial class TrimWindow
{
    private const double DrawLaneTop = 42;
    private static readonly long ShortestDrawing = TimeSpan.FromMilliseconds(200).Ticks;
    private static readonly Brush DrawnLaneFill = Frozen(Color.FromArgb(0x59, 0xFF, 0x65, 0x6F));
    private static readonly Brush DrawnLaneEdge = Frozen(Color.FromRgb(0xFF, 0x8A, 0x92));

    /// <summary>The editor tools offered over the video.</summary>
    internal static readonly EditorTool[] DrawTools =
        [EditorTool.Pen, EditorTool.Arrow, EditorTool.Rectangle, EditorTool.Ellipse, EditorTool.Marker, EditorTool.Number, EditorTool.Text];

    private readonly List<DrawnRange> _drawn = [];
    private EditorSurface? _surface;
    private BitmapSource? _blank;
    private EditorTool? _drawTool;
    private Color _ink = RecordingSketch.DefaultInk;
    private bool _harvesting;
    private EffectRange? _moveItem;
    private Point _moveLast;

    private sealed class DrawnRange(long start, long end, MarkState mark) : EffectRange(start, end)
    {
        internal MarkState Mark = mark;
        private MarkState? _drawnMark;
        private DrawingGroup? _picture;
        private DrawingImage? _image;

        /// <summary>The drawing as shown on the picture; drawn again only when its mark changes, not on every update.</summary>
        internal DrawingGroup Picture
        {
            get
            {
                if (_picture is null || !ReferenceEquals(_drawnMark, Mark))
                {
                    _picture = EditorSurface.DrawMarks([Mark]);
                    _image = null;
                    _drawnMark = Mark;
                }
                return _picture;
            }
        }

        internal DrawingImage Image
        {
            get
            {
                var picture = Picture;
                if (_image is null)
                {
                    _image = new DrawingImage(picture);
                    _image.Freeze();
                }
                return _image;
            }
        }
    }

    internal int DrawingCount => _drawn.Count;

    /// <summary>The tool that draws on the picture, or null while clicks aim zooms and pick areas.</summary>
    internal EditorTool? DrawTool => _drawTool;

    /// <summary>Picks a drawing tool; null goes back to the pointer.</summary>
    internal void SetDrawTool(EditorTool? tool)
    {
        if (tool is { } chosen && (!DrawTools.Contains(chosen) || _videoWidth <= 0))
            return;
        if (tool is not null && _drawingHidden)
            SetDrawingHidden(false);
        _drawTool = tool;
        // The surface is only made once a tool is picked.
        var surface = tool is null ? _surface : Surface();
        surface?.CancelDraft();
        surface?.CommitTextInput();
        if (tool is { } active)
            surface!.Tool = active;
        DrawLayer.Visibility = tool is null ? Visibility.Collapsed : Visibility.Visible;
        foreach (var button in DrawPanel.Children.OfType<RadioButton>().Where(button => button.GroupName == "DrawTool"))
            button.IsChecked = (string)button.Tag == (tool?.ToString() ?? "None");
        if (tool is not null)
            surface!.Focus();
        Update();
    }

    /// <summary>Adds a finished mark as a drawing from the playhead on; for the surface and for tests.</summary>
    internal void AddDrawing(MarkState mark)
    {
        var start = _playhead < _end - ShortestDrawing ? _playhead : _start;
        var added = new DrawnRange(start, Math.Max(_end, start + ShortestDrawing), mark);
        _drawn.Add(added);
        _selected = added;
        Update();
    }

    /// <summary>The surface the tools draw on: the size of the video, scaled onto the picture, with nothing under it.</summary>
    private EditorSurface Surface()
    {
        if (_surface is not null)
            return _surface;
        _surface = new EditorSurface { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        // A two-color palette of transparent keeps the empty picture small even for a 4K video.
        var stride = (Math.Max(_videoWidth, 1) + 7) / 8;
        _blank = BitmapSource.Create(Math.Max(_videoWidth, 1), Math.Max(_videoHeight, 1), 96, 96, PixelFormats.Indexed1,
            new BitmapPalette([Colors.Transparent, Colors.Transparent]), new byte[stride * Math.Max(_videoHeight, 1)], stride);
        _blank.Freeze();
        _surface.Reset(_blank);
        // Lines are as thick on a full HD video as the editor's are on a screenshot.
        _surface.SetDrawingDefaults(_ink, Math.Clamp(Math.Round(_videoWidth / 320d), 3, 12));
        _surface.Changed += Harvest;
        // Changes made while the button is down are picked up once it is let go.
        _surface.PreviewMouseLeftButtonUp += (_, _) => Dispatcher.InvokeAsync(Harvest);
        DrawLayer.Children.Add(_surface);
        return _surface;
    }

    /// <summary>Moves what was just drawn onto the drawing lane and leaves the surface empty for the next one.</summary>
    private void Harvest()
    {
        if (_harvesting || _surface is null || _surface.IsEditingText || Mouse.LeftButton == MouseButtonState.Pressed)
            return;
        var marks = _surface.LiveMarks();
        if (marks.Length == 0)
            return;
        _harvesting = true;
        try
        {
            _surface.Reset(_blank!);
            _surface.Tool = _drawTool ?? EditorTool.Pen;
        }
        finally
        {
            _harvesting = false;
        }
        var start = _playhead < _end - ShortestDrawing ? _playhead : _start;
        DrawnRange? last = null;
        foreach (var mark in marks)
        {
            last = new DrawnRange(start, Math.Max(_end, start + ShortestDrawing), mark);
            _drawn.Add(last);
        }
        _selected = last;
        Update();
    }

    /// <summary>Numbers count up in the order they appear in the video, like steps.</summary>
    private void RenumberDrawings()
    {
        var number = 0;
        foreach (var drawing in _drawn.Where(drawing => drawing.Mark.Tool == EditorTool.Number).OrderBy(drawing => drawing.Start).ToList())
        {
            var label = (++number).ToString(CultureInfo.InvariantCulture);
            if (drawing.Mark.Label != label)
                drawing.Mark = drawing.Mark with { Label = label };
        }
    }

    /// <summary>Puts the drawing surface exactly over the picture, unzoomed, so marks land in video pixels.</summary>
    private void PlaceSurface(Point origin, double scale)
    {
        if (_surface is null)
            return;
        Canvas.SetLeft(_surface, origin.X);
        Canvas.SetTop(_surface, origin.Y);
        _surface.RenderTransform = new ScaleTransform(scale, scale);
        // Handles and hit areas keep their size on screen.
        _surface.SetZoom(scale);
    }

    /// <summary>The drawings shown at the playhead, over the picture and under the zoom like in the saved copy.</summary>
    private void ShowDrawings(Point origin, double scale)
    {
        var shown = _drawn.Where(drawing => drawing == _selected || (_playhead >= drawing.Start && _playhead < drawing.End)).ToList();
        foreach (var drawing in shown)
        {
            var bounds = drawing.Picture.Bounds;
            if (bounds.IsEmpty)
                continue;
            var image = new Image
            {
                Source = drawing.Image, Stretch = Stretch.Fill, Width = bounds.Width * scale, Height = bounds.Height * scale,
                // A selected drawing that is not on screen at the playhead is shown faintly, so it can be found.
                Opacity = _playhead >= drawing.Start && _playhead < drawing.End ? 1 : 0.4, IsHitTestVisible = false
            };
            Canvas.SetLeft(image, origin.X + bounds.X * scale);
            Canvas.SetTop(image, origin.Y + bounds.Y * scale);
            HiddenOverlay.Children.Add(image);
            if (drawing != _selected)
                continue;
            var outline = new System.Windows.Shapes.Rectangle
            {
                Width = bounds.Width * scale + 8, Height = bounds.Height * scale + 8, Stroke = (Brush)FindResource("Accent"),
                StrokeThickness = 1.2, StrokeDashArray = [4, 3], RadiusX = 3, RadiusY = 3, IsHitTestVisible = false
            };
            Canvas.SetLeft(outline, origin.X + bounds.X * scale - 4);
            Canvas.SetTop(outline, origin.Y + bounds.Y * scale - 4);
            HiddenOverlay.Children.Add(outline);
        }
    }

    /// <summary>
    /// Rows inside the drawing lane: drawings that overlap in time go on separate rows, so each can still be
    /// grabbed. Returns the row of every drawing and how many rows there are.
    /// </summary>
    private (Dictionary<DrawnRange, int> Rows, int Count) DrawnRows()
    {
        var rows = new Dictionary<DrawnRange, int>();
        var ends = new List<long>();
        foreach (var drawing in _drawn.OrderBy(drawing => drawing.Start))
        {
            var row = ends.FindIndex(end => end <= drawing.Start);
            if (row < 0)
            {
                row = ends.Count;
                ends.Add(0);
            }
            ends[row] = drawing.End;
            rows[drawing] = row;
        }
        return (rows, Math.Max(ends.Count, 1));
    }

    /// <summary>The drawings on the row of the drawing lane at <paramref name="y"/>.</summary>
    private IEnumerable<EffectRange> DrawnRowAt(double y)
    {
        var (rows, count) = DrawnRows();
        var row = Math.Clamp((int)((y - DrawLaneTop) / (LaneHeight / count)), 0, count - 1);
        return _drawn.Where(drawing => rows[drawing] == row);
    }

    private List<DrawnLayer> RenderDrawings() => _drawn
        .Select(drawing => EditorSurface.RenderLayer([drawing.Mark], _videoWidth, _videoHeight) is { } layer
            ? new DrawnLayer(drawing.Start, drawing.End, layer)
            : null)
        .OfType<DrawnLayer>()
        .ToList();

    /// <summary>
    /// The drawing or covered area under <paramref name="point"/> (in video pixels) among those on screen at the playhead
    /// or selected. Drawings are on top, and the newest of them first.
    /// </summary>
    private EffectRange? ItemAtPicture(Point point)
    {
        // A little slack, so thin lines can be grabbed; it stays the same size on screen whatever the video's size.
        var slack = Preview.ActualWidth > 0 ? 6 * _videoWidth / Preview.ActualWidth : 6;
        bool Shown(EffectRange item) => item == _selected || (_playhead >= item.Start && _playhead < item.End);
        for (var index = _drawn.Count - 1; index >= 0; index--)
        {
            var drawing = _drawn[index];
            if (!Shown(drawing))
                continue;
            if (Hits(drawing.Picture, point, slack))
                return drawing;
        }
        for (var index = _hidden.Count - 1; index >= 0; index--)
        {
            var hidden = _hidden[index];
            var area = new Rect(hidden.Area.X, hidden.Area.Y, hidden.Area.Width, hidden.Area.Height);
            if (Shown(hidden) && area.Contains(point))
                return hidden;
        }
        return null;
    }

    /// <summary>
    /// True when <paramref name="point"/> is on a painted part of <paramref name="drawing"/> or within
    /// <paramref name="slack"/> of it. Only what is drawn counts, so the empty middle of a long arrow or of a frame does
    /// not hide what is under it.
    /// </summary>
    private static bool Hits(Drawing drawing, Point point, double slack)
    {
        if (!drawing.Bounds.IsEmpty && !Rect.Inflate(drawing.Bounds, slack, slack).Contains(point))
            return false;
        switch (drawing)
        {
            case DrawingGroup group:
                if (group.Transform is { } transform && !transform.Value.IsIdentity)
                {
                    var inverse = transform.Value;
                    if (!inverse.HasInverse)
                        return false;
                    inverse.Invert();
                    point = inverse.Transform(point);
                }
                foreach (var child in group.Children)
                {
                    if (Hits(child, point, slack))
                        return true;
                }
                return false;
            case GeometryDrawing { Geometry: { } geometry } shape:
                // A point test against a line widened by the slack is much cheaper than intersecting a circle.
                if (shape.Pen is { } pen
                    && geometry.StrokeContains(new Pen(null, pen.Thickness + 2 * slack) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, point))
                    return true;
                if (shape.Brush is null)
                    return false;
                return geometry.FillContains(point) || geometry.StrokeContains(new Pen(null, 2 * slack), point);
            default:
                // Text and anything else: its box is close enough.
                return true;
        }
    }

    /// <summary>Moves the grabbed drawing or covered area by as much as the pointer moved, keeping it on the picture.</summary>
    private void MoveSelected(Point to)
    {
        var (dx, dy) = (to.X - _moveLast.X, to.Y - _moveLast.Y);
        switch (_moveItem)
        {
            case DrawnRange drawing:
                var bounds = drawing.Picture.Bounds;
                // At least a quarter of the drawing stays on the picture, so it cannot be lost off the edge.
                if (!bounds.IsEmpty)
                {
                    dx = Math.Clamp(dx, -bounds.Right + bounds.Width / 4, _videoWidth - bounds.Left - bounds.Width / 4);
                    dy = Math.Clamp(dy, -bounds.Bottom + bounds.Height / 4, _videoHeight - bounds.Top - bounds.Height / 4);
                }
                drawing.Mark = drawing.Mark with { Points = [.. drawing.Mark.Points.Select(p => new MarkPoint(p.X + dx, p.Y + dy))] };
                break;
            case HiddenRange hidden:
                var area = hidden.Area;
                var x = Math.Clamp(area.X + (int)Math.Round(dx), 0, Math.Max(_videoWidth - area.Width, 0));
                var y = Math.Clamp(area.Y + (int)Math.Round(dy), 0, Math.Max(_videoHeight - area.Height, 0));
                // Whole pixels only: the remainder is kept for the next move, so slow drags still move.
                dx = x - area.X;
                dy = y - area.Y;
                hidden.Area = area with { X = x, Y = y };
                break;
            default:
                return;
        }
        _moveLast = new Point(_moveLast.X + dx, _moveLast.Y + dy);
        Update();
    }

    /// <summary>Selects the drawing or covered area at a point of the video, as a click on the picture does.</summary>
    internal bool SelectAt(double x, double y)
    {
        _selected = ItemAtPicture(new Point(x, y));
        Update();
        return _selected is not null;
    }

    /// <summary>Moves the selected drawing or covered area by some video pixels, as one drag does.</summary>
    internal void MoveSelection(double dx, double dy)
    {
        if (_selected is not (DrawnRange or HiddenRange))
            return;
        _moveItem = _selected;
        _moveLast = new Point(0, 0);
        MoveSelected(new Point(dx, dy));
        _moveItem = null;
        RecordChange();
        UpdateHistoryButtons();
    }

    private void DrawTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag })
            SetDrawTool(Enum.TryParse<EditorTool>(tag, out var tool) ? tool : null);
    }

    private void DrawColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || ColorConverter.ConvertFromString(tag) is not Color color)
            return;
        _ink = color;
        Surface().SetInk(color);
        // The color also applies to the selected drawing, as in the editor.
        if (_selected is DrawnRange drawing && drawing.Mark.Tool != EditorTool.Redact)
        {
            drawing.Mark = drawing.Mark with { Argb = (uint)(color.A << 24 | color.R << 16 | color.G << 8 | color.B) };
            Update();
        }
        if (_drawTool is not null)
            Surface().Focus();
    }
}
