using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Framelet.Recording;
using Drawing = System.Drawing;

namespace Framelet;

/// <summary>
/// Zooming in and covering parts of the picture. Both live on lanes under the timeline: zooms on the upper one,
/// covered areas on the lower one. Their edges are dragged like the edges of a cut.
/// </summary>
internal partial class TrimWindow
{
    private const double LaneHeight = 16;
    private const double HideLaneTop = 22;
    private static readonly long ShortestZoom = TimeSpan.FromMilliseconds(500).Ticks;
    private static readonly long ShortestHidden = TimeSpan.FromMilliseconds(200).Ticks;
    private static readonly long NewZoomLength = TimeSpan.FromSeconds(3).Ticks;
    private static readonly Brush ZoomFill = Frozen(Color.FromArgb(0x59, 0xD3, 0xFA, 0x85));
    private static readonly Brush ZoomEdge = Frozen(Color.FromRgb(0xD3, 0xFA, 0x85));
    private static readonly Brush HiddenFill = Frozen(Color.FromRgb(VideoEffects.Cover.R, VideoEffects.Cover.G, VideoEffects.Cover.B));
    private static readonly Brush HiddenEdge = Frozen(Color.FromRgb(0x8A, 0x94, 0xA3));
    private static readonly Brush HiddenLaneFill = Frozen(Color.FromRgb(0x3A, 0x42, 0x50));
    private static readonly Brush DraftEdge = Frozen(Color.FromRgb(0xFF, 0x5A, 0x5F));

    private readonly List<ZoomRange> _zooms = [];
    private readonly List<HiddenRange> _hidden = [];
    private readonly RecordingTrack? _track;
    private int _videoWidth;
    private int _videoHeight;
    private bool _zoomOn = true;
    private EffectRange? _selected;
    private EffectRange? _laneItem;
    private LaneGrip _laneGrip;
    private long _laneGrab;
    private bool _drawingHidden;
    private Point? _draftStart;
    private Drawing.Rectangle _draft;

    private enum LaneGrip { Start, End, Body }

    private abstract class EffectRange(long start, long end)
    {
        internal long Start = start;
        internal long End = end;
    }

    private sealed class ZoomRange(long start, long end, double scale, List<ZoomFocus> focus) : EffectRange(start, end)
    {
        internal double Scale = scale;
        internal readonly List<ZoomFocus> Focus = focus;
        internal ZoomSegment ToSegment() => new(Start, End, Scale, [.. Focus]);
    }

    private sealed class HiddenRange(long start, long end, Drawing.Rectangle area) : EffectRange(start, end)
    {
        internal Drawing.Rectangle Area = area;
        internal HiddenArea ToArea() => new(Start, End, Area);
    }

    /// <summary>The zooms and covered areas the copy is saved with.</summary>
    internal VideoEffects Effects => new(_zoomOn ? _zooms.Select(zoom => zoom.ToSegment()).ToList() : [],
        _hidden.Select(area => area.ToArea()).ToList(), RenderDrawings());

    internal int ZoomCount => _zooms.Count;
    internal int HiddenCount => _hidden.Count;
    internal bool ZoomOn => _zoomOn;

    /// <summary>Where the pointer went in the saved copy, when the copy keeps the original's picture; null otherwise.</summary>
    internal RecordingTrack? SavedTrack { get; private set; }

    private void InitializeEffects()
    {
        if (_videoWidth <= 0 || _videoHeight <= 0)
        {
            try
            {
                var info = _source.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
                    ? RecordingLibrary.ProbeGif(_source)
                    : RecordingLibrary.ProbeMp4(_source);
                (_videoWidth, _videoHeight) = (info.Width, info.Height);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
                                           or InvalidDataException or NotSupportedException or FormatException or ArgumentException)
            {
                System.Diagnostics.Trace.WriteLine(ex);
            }
        }
        // Zooming and covering need to know the picture's size; without it only cutting is offered.
        ZoomButton.IsEnabled = HideButton.IsEnabled = _videoWidth > 0 && _videoHeight > 0;
        if (_track is not null && _videoWidth > 0 && _videoHeight > 0)
        {
            foreach (var segment in ZoomSegment.Auto(_track, _videoWidth, _videoHeight, _duration))
                _zooms.Add(new ZoomRange(segment.Start, segment.End, segment.Scale, [.. segment.Focus]));
        }
        Preview.SizeChanged += (_, _) => ShowEffects();
    }

    /// <summary>Zooms in for a few seconds from the playhead, or removes the zoom the playhead is in.</summary>
    internal void ToggleZoom()
    {
        if (!ZoomButton.IsEnabled)
            return;
        if (ZoomAt(_playhead) is { } inside)
        {
            _zooms.Remove(inside);
            if (_selected == inside)
                _selected = null;
            Update();
            return;
        }
        var start = _playhead;
        var next = _zooms.Where(zoom => zoom.Start >= start).Select(zoom => zoom.Start).DefaultIfEmpty(_duration).Min();
        var end = Math.Min(start + NewZoomLength, next);
        if (end - start < ShortestZoom)
            return;
        var (x, y) = PointerAt(start);
        var added = new ZoomRange(start, end, ZoomSegment.DefaultScale, [new ZoomFocus(start, x, y)]);
        _zooms.Add(added);
        _zooms.Sort((a, b) => a.Start.CompareTo(b.Start));
        _zoomOn = true;
        _selected = added;
        Update();
    }

    /// <summary>Covers <paramref name="area"/> of the source picture from the playhead to the end of the kept part.</summary>
    internal void HideArea(Drawing.Rectangle area)
    {
        area = Drawing.Rectangle.Intersect(area, new Drawing.Rectangle(0, 0, _videoWidth, _videoHeight));
        if (area.Width < 2 || area.Height < 2)
            return;
        // From the start of the kept part when the playhead is at its very end, so the area always covers something.
        var start = _playhead < _end - ShortestHidden ? _playhead : _start;
        var added = new HiddenRange(start, Math.Max(_end, start + ShortestHidden), area);
        _hidden.Add(added);
        _selected = added;
        Update();
    }

    /// <summary>Removes the selected zoom or covered area. Returns false when nothing is selected.</summary>
    private bool RemoveSelected()
    {
        switch (_selected)
        {
            case ZoomRange zoom:
                _zooms.Remove(zoom);
                break;
            case HiddenRange hidden:
                _hidden.Remove(hidden);
                break;
            case DrawnRange drawn:
                _drawn.Remove(drawn);
                break;
            default:
                return false;
        }
        _selected = null;
        Update();
        return true;
    }

    private ZoomRange? ZoomAt(long time) => _zooms.FirstOrDefault(zoom => time >= zoom.Start && time < zoom.End);

    /// <summary>Where the pointer was at <paramref name="time"/>, in pixels of the video; the middle when it is not known.</summary>
    private (double X, double Y) PointerAt(long time)
    {
        if (_track?.PositionAt(time) is var (x, y) && x >= 0 && y >= 0 && x < _track.Width && y < _track.Height)
            return ((x + 0.5) * _videoWidth / _track.Width, (y + 0.5) * _videoHeight / _track.Height);
        return (_videoWidth / 2d, _videoHeight / 2d);
    }

    private void Zoom_Click(object sender, RoutedEventArgs e)
    {
        ToggleZoom();
        Timeline.Focus();
    }

    private void Hide_Click(object sender, RoutedEventArgs e)
    {
        SetDrawingHidden(!_drawingHidden);
        Timeline.Focus();
    }

    private void SetDrawingHidden(bool drawing)
    {
        if (drawing && _drawTool is not null)
            SetDrawTool(null);
        _drawingHidden = drawing;
        _draftStart = null;
        _draft = Drawing.Rectangle.Empty;
        PreviewArea.Cursor = drawing ? Cursors.Cross : null;
        Update();
    }

    private void ZoomClicks_Click(object sender, RoutedEventArgs e)
    {
        _zoomOn = ZoomClicks.IsChecked == true;
        Update();
    }

    private void ZoomScale_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is ZoomRange zoom && sender is FrameworkElement { Tag: string tag }
            && double.TryParse(tag, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var scale))
        {
            zoom.Scale = scale;
            _zoomOn = true;
            Update();
        }
        Timeline.Focus();
    }

    private void Preview_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Pause();
        if (_saving || _drawTool is not null || VideoPoint(e) is not { } point)
            return;
        if (_drawingHidden)
        {
            _draftStart = point;
            _draft = Drawing.Rectangle.Empty;
            PreviewArea.CaptureMouse();
            e.Handled = true;
            return;
        }
        // A drawing or covered area under the pointer is selected and can be dragged to another place.
        if (ItemAtPicture(point) is { } hit)
        {
            _selected = hit;
            _moveItem = hit;
            _moveLast = point;
            PreviewArea.CaptureMouse();
            Update();
            e.Handled = true;
            return;
        }
        // A click on the picture aims the selected zoom: the part shown around the playhead moves there.
        if (_selected is ZoomRange zoom)
        {
            var index = zoom.Focus.FindLastIndex(focus => focus.Time <= _playhead);
            if (index < 0 && zoom.Focus.Count > 0)
                index = 0;
            var aimed = new ZoomFocus(index < 0 ? zoom.Start : zoom.Focus[index].Time, point.X, point.Y);
            if (index < 0)
                zoom.Focus.Add(aimed);
            else
                zoom.Focus[index] = aimed;
            _zoomOn = true;
            Update();
            e.Handled = true;
        }
        else if (_selected is not null)
        {
            _selected = null;
            Update();
        }
    }

    private void Preview_MouseMove(object sender, MouseEventArgs e)
    {
        if (_moveItem is not null)
        {
            if (VideoPoint(e) is { } to)
                MoveSelected(to);
            return;
        }
        if (_draftStart is null && !_drawingHidden && _drawTool is null)
            PreviewArea.Cursor = VideoPoint(e) is { } over && ItemAtPicture(over) is not null ? Cursors.SizeAll : null;
        if (_draftStart is not { } start || VideoPoint(e) is not { } point)
            return;
        _draft = Drawing.Rectangle.FromLTRB((int)Math.Floor(Math.Min(start.X, point.X)), (int)Math.Floor(Math.Min(start.Y, point.Y)),
            (int)Math.Ceiling(Math.Max(start.X, point.X)), (int)Math.Ceiling(Math.Max(start.Y, point.Y)));
        ShowEffects();
    }

    private void Preview_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_moveItem is not null)
        {
            _moveItem = null;
            PreviewArea.ReleaseMouseCapture();
            RecordChange();
            UpdateHistoryButtons();
            return;
        }
        if (_draftStart is null)
            return;
        var area = _draft;
        _drawingHidden = false;
        _draftStart = null;
        _draft = Drawing.Rectangle.Empty;
        // Released only now: losing the capture with a draft still open throws the draft away.
        PreviewArea.ReleaseMouseCapture();
        PreviewArea.Cursor = null;
        if (area.Width >= 4 && area.Height >= 4)
            HideArea(area);
        else
            Update();
    }

    /// <summary>
    /// The window lost the mouse in the middle of a drag (Alt+Tab, a system dialog): a moved item stays where it got
    /// to and an unfinished area is dropped, so nothing keeps following the pointer afterwards.
    /// </summary>
    private void Preview_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_moveItem is not null)
        {
            _moveItem = null;
            RecordChange();
            UpdateHistoryButtons();
        }
        if (_draftStart is not null)
        {
            _draftStart = null;
            _draft = Drawing.Rectangle.Empty;
            Update();
        }
    }

    private void Preview_SizeChanged(object sender, SizeChangedEventArgs e) => ShowEffects();

    /// <summary>The pointer in pixels of the source video, clamped to the picture; null before the first picture shows.</summary>
    private Point? VideoPoint(MouseEventArgs e)
    {
        if (Preview.ActualWidth <= 0 || Preview.ActualHeight <= 0 || _videoWidth <= 0)
            return null;
        // The position is taken on the image itself, so it already accounts for the zoom on the stage.
        var position = e.GetPosition(Preview);
        return new Point(Math.Clamp(position.X / Preview.ActualWidth * _videoWidth, 0, _videoWidth),
            Math.Clamp(position.Y / Preview.ActualHeight * _videoHeight, 0, _videoHeight));
    }

    private void Lanes_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Pause();
        Timeline.Focus();
        var position = e.GetPosition(Lanes);
        var (item, grip) = LaneItemAt(position);
        _selected = item;
        if (item is null)
        {
            Update();
            return;
        }
        _laneItem = item;
        _laneGrip = grip;
        var time = TimeAt(position.X);
        _laneGrab = time - (grip == LaneGrip.End ? item.End : item.Start);
        if (grip == LaneGrip.Body)
            _playhead = Math.Clamp(time, 0, _duration);
        Lanes.CaptureMouse();
        Update();
        e.Handled = true;
    }

    private void Lanes_MouseMove(object sender, MouseEventArgs e)
    {
        var position = e.GetPosition(Lanes);
        if (_laneItem is not { } item)
        {
            Lanes.Cursor = LaneItemAt(position) is { Item: not null, Grip: not LaneGrip.Body } ? Cursors.SizeWE : Cursors.Hand;
            return;
        }
        var time = TimeAt(position.X) - _laneGrab;
        var shortest = item switch { ZoomRange => ShortestZoom, DrawnRange => ShortestDrawing, _ => ShortestHidden };
        // Zooms do not overlap one another; covered areas may.
        var lower = item is ZoomRange ? _zooms.Where(other => other != item && other.End <= item.Start).Select(other => other.End).DefaultIfEmpty(0).Max() : 0;
        var upper = item is ZoomRange ? _zooms.Where(other => other != item && other.Start >= item.End).Select(other => other.Start).DefaultIfEmpty(_duration).Min() : _duration;
        switch (_laneGrip)
        {
            case LaneGrip.Start:
                item.Start = Math.Clamp(time, lower, item.End - shortest);
                _playhead = item.Start;
                break;
            case LaneGrip.End:
                item.End = Math.Clamp(time, item.Start + shortest, upper);
                _playhead = Math.Max(item.End - LastPicture, 0);
                break;
            default:
                var length = item.End - item.Start;
                var start = Math.Clamp(time, lower, upper - length);
                var shift = start - item.Start;
                item.Start = start;
                item.End = start + length;
                if (item is ZoomRange moved)
                {
                    // The camera keeps aiming at the same places relative to the zoom.
                    for (var index = 0; index < moved.Focus.Count; index++)
                        moved.Focus[index] = moved.Focus[index] with { Time = moved.Focus[index].Time + shift };
                }
                break;
        }
        Update();
    }

    private void Lanes_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _laneItem = null;
        Lanes.ReleaseMouseCapture();
        RecordChange();
        UpdateHistoryButtons();
    }

    private void Lanes_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _laneItem = null;
        RecordChange();
        UpdateHistoryButtons();
    }

    /// <summary>The zoom or covered area under <paramref name="position"/> and which part of it: an edge or the middle.</summary>
    private (EffectRange? Item, LaneGrip Grip) LaneItemAt(Point position)
    {
        IEnumerable<EffectRange> lane = position.Y < HideLaneTop - 2 ? _zooms : position.Y < DrawLaneTop - 2 ? _hidden : DrawnRowAt(position.Y);
        (EffectRange? Item, LaneGrip Grip) best = (null, LaneGrip.Body);
        var nearest = GripDistance;
        // The selected one is looked at first, so overlapping covered areas can still be told apart.
        foreach (var item in lane.OrderByDescending(item => item == _selected))
        {
            var left = PositionOf(item.Start) + HandleWidth / 2;
            var right = PositionOf(item.End) + HandleWidth / 2;
            foreach (var (edge, grip) in new[] { (left, LaneGrip.Start), (right, LaneGrip.End) })
            {
                var distance = Math.Abs(edge - position.X);
                if (distance < nearest)
                {
                    nearest = distance;
                    best = (item, grip);
                }
            }
            if (best.Item is null && position.X >= left && position.X <= right)
                best = (item, LaneGrip.Body);
        }
        return best;
    }

    /// <summary>Redraws the lanes, the zoom of the picture, the covered areas and the buttons for the playhead.</summary>
    private void UpdateEffects()
    {
        RenumberDrawings();
        Lanes.Visibility = _zooms.Count > 0 || _hidden.Count > 0 || _drawn.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ZoomClicks.Visibility = _zooms.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ZoomClicks.IsChecked = _zoomOn;
        ZoomScales.Visibility = _selected is ZoomRange ? Visibility.Visible : Visibility.Collapsed;
        if (_selected is ZoomRange selectedZoom)
        {
            ZoomScale15.IsChecked = Math.Abs(selectedZoom.Scale - 1.5) < 0.01;
            ZoomScale2.IsChecked = Math.Abs(selectedZoom.Scale - 2) < 0.01;
            ZoomScale25.IsChecked = Math.Abs(selectedZoom.Scale - 2.5) < 0.01;
        }

        var insideZoom = ZoomAt(_playhead) is not null;
        ZoomButtonText.SetResourceReference(TextBlock.TextProperty, UiText.Key(insideZoom ? "TrimZoomRemove" : "TrimZoom"));
        ZoomButtonIcon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, insideZoom ? "UndoIcon" : "SearchIcon");
        HideButtonText.SetResourceReference(TextBlock.TextProperty, UiText.Key(_drawingHidden ? "TrimHideStop" : "TrimHide"));

        var hint = _drawingHidden ? "TrimHideHint" : _drawTool is not null ? "TrimDrawHint" : _selected is ZoomRange ? "TrimZoomHint" : null;
        PreviewHint.Visibility = hint is null ? Visibility.Collapsed : Visibility.Visible;
        if (hint is not null)
            PreviewHint.SetResourceReference(TextBlock.TextProperty, UiText.Key(hint));

        DrawLanes();
        ShowEffects();
    }

    private void DrawLanes()
    {
        LanesCanvas.Children.Clear();
        foreach (var zoom in _zooms)
        {
            var block = LaneBlock(zoom, 2, ZoomFill, ZoomEdge);
            block.Opacity = _zoomOn ? 1 : 0.35;
            block.Child = new TextBlock
            {
                Text = zoom.Scale.ToString("0.#", UiText.Culture) + "×", FontSize = 10, FontWeight = FontWeights.SemiBold,
                Foreground = ZoomEdge, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
            };
            LanesCanvas.Children.Add(block);
        }
        foreach (var hidden in _hidden)
            LanesCanvas.Children.Add(LaneBlock(hidden, HideLaneTop, HiddenLaneFill, HiddenEdge));
        var (rows, count) = DrawnRows();
        var rowHeight = LaneHeight / count;
        foreach (var drawn in _drawn)
        {
            var block = LaneBlock(drawn, DrawLaneTop + rows[drawn] * rowHeight, DrawnLaneFill, DrawnLaneEdge);
            block.Height = Math.Max(rowHeight - (count > 1 ? 1 : 0), 3);
            block.CornerRadius = new CornerRadius(Math.Min(4, block.Height / 2));
            LanesCanvas.Children.Add(block);
        }
        var playhead = new Border { Width = 2, Height = 60, Background = (Brush)FindResource("Text"), Opacity = 0.5 };
        Canvas.SetLeft(playhead, PositionOf(_playhead) + HandleWidth / 2 - 1);
        LanesCanvas.Children.Add(playhead);
    }

    private Border LaneBlock(EffectRange item, double top, Brush fill, Brush edge)
    {
        var left = PositionOf(item.Start) + HandleWidth / 2;
        var selected = item == _selected;
        var block = new Border
        {
            Width = Math.Max(PositionOf(item.End) + HandleWidth / 2 - left, 4), Height = LaneHeight, CornerRadius = new CornerRadius(4),
            Background = fill, BorderBrush = edge, BorderThickness = new Thickness(selected ? 2 : 1), ClipToBounds = true
        };
        Canvas.SetLeft(block, left);
        Canvas.SetTop(block, top);
        return block;
    }

    /// <summary>Zooms the picture as the copy will show it at the playhead and draws the covered areas over it.</summary>
    private void ShowEffects()
    {
        HiddenOverlay.Children.Clear();
        if (Preview.ActualWidth <= 0 || _videoWidth <= 0)
        {
            Stage.RenderTransform = Transform.Identity;
            StageFrame.Clip = null;
            return;
        }
        var scale = Preview.ActualWidth / _videoWidth;
        var origin = Preview.TranslatePoint(new Point(0, 0), Stage);
        // While picking an area or drawing, the whole frame is shown, so marks land where they are meant to.
        var view = _zoomOn && !_drawingHidden && _drawTool is null
            ? new VideoEffects(_zooms.Select(zoom => zoom.ToSegment()).ToList(), []).View(_playhead, _videoWidth, _videoHeight)
            : ZoomView.None;
        // The visible rectangle of the video fills the picture: x' = origin + scale × zoom × (x − left).
        Stage.RenderTransform = view.IsZoomed
            ? new MatrixTransform(view.Scale, 0, 0, view.Scale, origin.X * (1 - view.Scale) - scale * view.Scale * view.Left,
                origin.Y * (1 - view.Scale) - scale * view.Scale * view.Top)
            : Transform.Identity;
        // Only the picture zooms: what moves past its edges is cut off instead of spilling into the margins.
        StageFrame.Clip = view.IsZoomed ? new RectangleGeometry(new Rect(origin, new Size(Preview.ActualWidth, Preview.ActualHeight))) : null;

        foreach (var hidden in _hidden.Where(hidden => hidden == _selected || (_playhead >= hidden.Start && _playhead < hidden.End)))
        {
            var showing = _playhead >= hidden.Start && _playhead < hidden.End;
            AddOverlay(hidden.Area, showing ? HiddenFill : null, hidden == _selected ? (Brush)FindResource("Accent") : HiddenEdge,
                hidden == _selected && !showing);
        }
        ShowDrawings(origin, scale);
        PlaceSurface(origin, scale);
        if (!_draft.IsEmpty)
            AddOverlay(_draft, null, DraftEdge, dashed: true);

        void AddOverlay(Drawing.Rectangle area, Brush? fill, Brush edge, bool dashed)
        {
            var shape = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(area.Width * scale, 1), Height = Math.Max(area.Height * scale, 1), Fill = fill, Stroke = edge,
                StrokeThickness = 1.5 / Math.Max(view.Scale, 1), StrokeDashArray = dashed ? [4, 3] : null
            };
            Canvas.SetLeft(shape, origin.X + area.X * scale);
            Canvas.SetTop(shape, origin.Y + area.Y * scale);
            HiddenOverlay.Children.Add(shape);
        }
    }
}
