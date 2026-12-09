using Drawing = System.Drawing;

namespace Framelet.Recording;

/// <summary>
/// Drawings made over the recorded area. The recorder blends them into every frame, so they are in the video while
/// the window they were drawn in is not. Each drawing is its own small piece, so an arrow in one corner and a number in
/// the other do not make every frame blend the whole screen.
/// </summary>
internal sealed class SketchLayer(IReadOnlyList<SketchPiece> pieces)
{
    internal SketchLayer(byte[] pixels, Drawing.Rectangle bounds) : this([new SketchPiece(pixels, bounds)])
    {
    }

    internal IReadOnlyList<SketchPiece> Pieces { get; } = pieces;

    /// <summary>The smallest rectangle around every piece, relative to the top-left corner of the recorded area.</summary>
    internal Drawing.Rectangle Bounds => Pieces.Count == 0 ? Drawing.Rectangle.Empty
        : Pieces.Skip(1).Aggregate(Pieces[0].Bounds, (all, piece) => Drawing.Rectangle.Union(all, piece.Bounds));

    internal void BlendInto(Span<byte> frame, int width, int height, int stride)
    {
        foreach (var piece in Pieces)
            piece.BlendInto(frame, width, height, stride);
    }
}

/// <summary>One drawing as premultiplied BGRA covering <see cref="Bounds"/> of the recorded area.</summary>
internal sealed class SketchPiece
{
    // Where each row has paint, so the empty parts around a thin line are skipped without looking at them.
    private readonly int[] _rowStart;
    private readonly int[] _rowEnd;

    internal SketchPiece(byte[] pixels, Drawing.Rectangle bounds)
    {
        Pixels = pixels;
        Bounds = bounds;
        _rowStart = new int[bounds.Height];
        _rowEnd = new int[bounds.Height];
        for (var y = 0; y < bounds.Height; y++)
        {
            var row = pixels.AsSpan(y * bounds.Width * 4, bounds.Width * 4);
            var first = -1;
            var last = -1;
            for (var x = 0; x < bounds.Width; x++)
            {
                if (row[x * 4 + 3] == 0)
                    continue;
                if (first < 0)
                    first = x;
                last = x;
            }
            _rowStart[y] = Math.Max(first, 0);
            _rowEnd[y] = last + 1;
        }
    }

    internal byte[] Pixels { get; }

    /// <summary>Where the pixels go, relative to the top-left corner of the recorded area.</summary>
    internal Drawing.Rectangle Bounds { get; }

    internal void BlendInto(Span<byte> frame, int width, int height, int stride)
    {
        var area = Drawing.Rectangle.Intersect(Bounds, new Drawing.Rectangle(0, 0, width, height));
        if (area.IsEmpty)
            return;
        var sourceStride = Bounds.Width * 4;
        for (var y = area.Top; y < area.Bottom; y++)
        {
            var row = y - Bounds.Y;
            var from = Math.Max(_rowStart[row] + Bounds.X, area.Left);
            var to = Math.Min(_rowEnd[row] + Bounds.X, area.Right);
            if (to <= from)
                continue;
            var source = Pixels.AsSpan(row * sourceStride + (from - Bounds.X) * 4, (to - from) * 4);
            var target = frame.Slice(y * stride + from * 4, (to - from) * 4);
            for (var x = 0; x < source.Length; x += 4)
            {
                var alpha = source[x + 3];
                if (alpha == 0)
                    continue;
                if (alpha == 255)
                {
                    target[x] = source[x];
                    target[x + 1] = source[x + 1];
                    target[x + 2] = source[x + 2];
                    continue;
                }
                var keep = 255 - alpha;
                target[x] = (byte)(source[x] + (target[x] * keep + 127) / 255);
                target[x + 1] = (byte)(source[x + 1] + (target[x + 1] * keep + 127) / 255);
                target[x + 2] = (byte)(source[x + 2] + (target[x + 2] * keep + 127) / 255);
            }
        }
    }
}
