using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Input;
using Framelet.Recording;
using Drawing = System.Drawing;

namespace Framelet;

/// <summary>
/// Undo and redo for the edit window, like in the screenshot editor. Every change to what is kept, cut, zoomed or
/// covered is one step; dragging a handle counts once, when it is let go. Moving the playhead is not a change.
/// </summary>
internal partial class TrimWindow
{
    private const int HistoryLimit = 10;
    private readonly LinkedList<EditState> _undo = new();
    private readonly Stack<EditState> _redo = new();
    private EditState? _committed;

    private sealed record ZoomState(long Start, long End, double Scale, ZoomFocus[] Focus);

    private sealed record HiddenState(long Start, long End, Drawing.Rectangle Area);

    private sealed record DrawnState(long Start, long End, MarkState Mark);

    /// <summary>Everything Undo puts back. <see cref="Key"/> tells two states apart, since the arrays compare by reference.</summary>
    private sealed record EditState(long Start, long End, TimeRange[] Cuts, ZoomState[] Zooms, HiddenState[] Hidden, DrawnState[] Drawn, bool ZoomOn, string Key);

    internal bool CanUndo => _undo.Count > 0;
    internal bool CanRedo => _redo.Count > 0;

    // Something is being dragged: undo waits until it is let go, so the drag is not left editing a removed object.
    private bool Dragging => _dragging || _laneItem is not null || _draftStart is not null || _moveItem is not null;

    private EditState Capture()
    {
        var cuts = _cuts.Select(cut => cut.Range).ToArray();
        var zooms = _zooms.Select(zoom => new ZoomState(zoom.Start, zoom.End, zoom.Scale, [.. zoom.Focus])).ToArray();
        var hidden = _hidden.Select(area => new HiddenState(area.Start, area.End, area.Area)).ToArray();
        var drawn = _drawn.Select(drawing => new DrawnState(drawing.Start, drawing.End, drawing.Mark)).ToArray();
        var key = new StringBuilder();
        key.Append(CultureInfo.InvariantCulture, $"{_start},{_end},{_zoomOn}|");
        foreach (var cut in cuts)
            key.Append(CultureInfo.InvariantCulture, $"{cut.Start}-{cut.End};");
        key.Append('|');
        foreach (var zoom in zooms)
        {
            key.Append(CultureInfo.InvariantCulture, $"{zoom.Start}-{zoom.End}x{zoom.Scale}");
            foreach (var focus in zoom.Focus)
                key.Append(CultureInfo.InvariantCulture, $"@{focus.Time}:{focus.X:R},{focus.Y:R}");
            key.Append(';');
        }
        key.Append('|');
        foreach (var area in hidden)
            key.Append(CultureInfo.InvariantCulture, $"{area.Start}-{area.End}:{area.Area.X},{area.Area.Y},{area.Area.Width},{area.Area.Height};");
        key.Append('|');
        foreach (var drawing in drawn)
        {
            var mark = drawing.Mark;
            key.Append(CultureInfo.InvariantCulture, $"{drawing.Start}-{drawing.End}:{mark.Tool},{mark.Argb},{mark.Size:R},{mark.Label},{mark.BothHeads}");
            foreach (var point in mark.Points)
                key.Append(CultureInfo.InvariantCulture, $"@{point.X:R},{point.Y:R}");
            key.Append(';');
        }
        return new EditState(_start, _end, cuts, zooms, hidden, drawn, _zoomOn, key.ToString());
    }

    /// <summary>
    /// Records a step when the edit differs from the last one recorded. Called after every update; while a handle or
    /// a lane edge is being dragged it waits, so the whole drag becomes one step.
    /// </summary>
    private void RecordChange()
    {
        // A playback tick only moves the playhead, so there is nothing to compare.
        if (Dragging || _advancing)
            return;
        var current = Capture();
        if (_committed is null)
        {
            _committed = current;
            return;
        }
        if (current.Key == _committed.Key)
            return;
        _undo.AddLast(_committed);
        // Only the last ten steps are kept, as the task asked for: older ones fall off the end.
        while (_undo.Count > HistoryLimit)
            _undo.RemoveFirst();
        _redo.Clear();
        _committed = current;
    }

    /// <summary>Puts back the edit before the last change.</summary>
    internal void Undo()
    {
        if (_saving || Dragging || _undo.Last is not { } last || _committed is null)
            return;
        _undo.RemoveLast();
        _redo.Push(_committed);
        Restore(last.Value);
    }

    /// <summary>Applies again the change that was undone last.</summary>
    internal void Redo()
    {
        if (_saving || Dragging || !_redo.TryPop(out var next) || _committed is null)
            return;
        _undo.AddLast(_committed);
        while (_undo.Count > HistoryLimit)
            _undo.RemoveFirst();
        Restore(next);
    }

    private void Restore(EditState state)
    {
        _start = state.Start;
        _end = state.End;
        _cuts.Clear();
        _cuts.AddRange(state.Cuts.Select(cut => new CutRange(cut.Start, cut.End)));
        _zooms.Clear();
        _zooms.AddRange(state.Zooms.Select(zoom => new ZoomRange(zoom.Start, zoom.End, zoom.Scale, [.. zoom.Focus])));
        _hidden.Clear();
        _hidden.AddRange(state.Hidden.Select(area => new HiddenRange(area.Start, area.End, area.Area)));
        _drawn.Clear();
        _drawn.AddRange(state.Drawn.Select(drawing => new DrawnRange(drawing.Start, drawing.End, drawing.Mark)));
        _zoomOn = state.ZoomOn;
        // The restored cuts, zooms and areas are new objects, so nothing stays selected or grabbed.
        _selected = null;
        _gripCut = null;
        if (_grip is Grip.CutStart or Grip.CutEnd)
            _grip = Grip.Playhead;
        _committed = state;
        Update();
    }

    private void UpdateHistoryButtons()
    {
        UndoButton.IsEnabled = CanUndo && !_saving;
        RedoButton.IsEnabled = CanRedo && !_saving;
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        Undo();
        Timeline.Focus();
    }

    private void Redo_Click(object sender, RoutedEventArgs e)
    {
        Redo();
        Timeline.Focus();
    }

    /// <summary>Ctrl+Z, Ctrl+Y and Ctrl+Shift+Z, wherever the focus is in the window.</summary>
    private bool HandleHistoryKey(KeyEventArgs e)
    {
        // While text is typed on the picture, Ctrl+Z belongs to the text box.
        if (_surface?.IsEditingText == true)
            return false;
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
            return false;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        switch (e.Key)
        {
            case Key.Z when shift:
            case Key.Y:
                Redo();
                return true;
            case Key.Z:
                Undo();
                return true;
            default:
                return false;
        }
    }
}
