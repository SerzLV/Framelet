using Drawing = System.Drawing;

namespace Framelet.Recording;

/// <summary>
/// Drawings made over the recorded area, as premultiplied BGRA covering <see cref="Bounds"/> of the area. The recorder
/// blends them into every frame, so they are in the video while the window they were drawn in is not.
/// </summary>
internal sealed class SketchLayer(byte[] pixels, Drawing.Rectangle bounds)
{
    internal byte[] Pixels { get; } = pixels;

    /// <summary>Where the pixels go, relative to the top-left corner of the recorded area.</summary>
    internal Drawing.Rectangle Bounds { get; } = bounds;

    internal void BlendInto(Span<byte> frame, int width, int height, int stride)
    {
        var area = Drawing.Rectangle.Intersect(Bounds, new Drawing.Rectangle(0, 0, width, height));
        if (area.IsEmpty)
            return;
        var sourceStride = Bounds.Width * 4;
        for (var y = area.Top; y < area.Bottom; y++)
        {
            var source = Pixels.AsSpan((y - Bounds.Y) * sourceStride + (area.X - Bounds.X) * 4, area.Width * 4);
            var target = frame.Slice(y * stride + area.X * 4, area.Width * 4);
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
