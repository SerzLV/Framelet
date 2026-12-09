using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Framelet.Recording;
using Drawing = System.Drawing;

namespace Framelet;

public sealed partial class EditorSurface
{
    /// <summary>
    /// The marks as they look right now, including the one being drawn, without selection handles. Text that is still
    /// being typed is left out until it is confirmed.
    /// </summary>
    internal MarkState[] LiveMarks()
    {
        var marks = new List<MarkState>(_marks.Count + 1);
        for (var index = 0; index < _marks.Count; index++)
        {
            if (index != _textInput?.Index)
                marks.Add((EditingMark && index == _selectedIndex ? _draft! : _marks[index]).ToState());
        }
        if (_draft is not null && !EditingMark)
            marks.Add(_draft.ToState());
        return [.. marks];
    }

    /// <summary>The marks as one drawing in picture pixels, without handles, to show over a video frame.</summary>
    internal static DrawingGroup DrawMarks(IEnumerable<MarkState> marks)
    {
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            foreach (var mark in marks)
                DrawMark(context, Annotation.FromState(mark));
        }
        drawing.Freeze();
        return drawing;
    }

    /// <summary>
    /// Draws <paramref name="marks"/> for the video, each on its own transparent piece trimmed to where it is within a
    /// <paramref name="width"/> × <paramref name="height"/> area. Returns null when nothing shows. Safe on any thread.
    /// </summary>
    internal static SketchLayer? RenderLayer(IReadOnlyList<MarkState> marks, int width, int height)
    {
        // Blending the pieces one after another gives the same picture as drawing the marks together.
        var pieces = marks.Select(mark => RenderPiece(mark, width, height)).OfType<SketchPiece>().ToList();
        return pieces.Count == 0 ? null : new SketchLayer(pieces);
    }

    private static SketchPiece? RenderPiece(MarkState mark, int width, int height)
    {
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
            DrawMark(context, Annotation.FromState(mark));
        var content = drawing.Bounds;
        if (content.IsEmpty)
            return null;
        var left = Math.Max(0, (int)Math.Floor(content.Left) - 2);
        var top = Math.Max(0, (int)Math.Floor(content.Top) - 2);
        var right = Math.Min(width, (int)Math.Ceiling(content.Right) + 2);
        var bottom = Math.Min(height, (int)Math.Ceiling(content.Bottom) + 2);
        if (right <= left || bottom <= top)
            return null;

        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new TranslateTransform(-left, -top));
            context.DrawDrawing(drawing);
        }
        var target = new RenderTargetBitmap(right - left, bottom - top, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var pixels = new byte[(right - left) * (bottom - top) * 4];
        target.CopyPixels(pixels, (right - left) * 4, 0);
        return new SketchPiece(pixels, new Drawing.Rectangle(left, top, right - left, bottom - top));
    }
}
