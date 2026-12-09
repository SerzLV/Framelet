namespace Framelet.Recording;

/// <summary>Draws the pointer halo and click rings straight into a top-down BGRA frame, with soft edges.</summary>
internal static class PointerHighlight
{
    internal readonly record struct Shade(byte Red, byte Green, byte Blue);

    internal static readonly Shade Halo = new(0xFF, 0xD5, 0x4A);
    internal static readonly Shade Pressed = new(0xFF, 0x9F, 0x43);
    internal static readonly Shade LeftClick = new(0xFF, 0xB0, 0x20);
    internal static readonly Shade RightClick = new(0x5A, 0xB0, 0xFF);

    /// <summary>How long a click ring stays visible, in 100 ns units.</summary>
    internal const long ClickDuration = 4_500_000;

    /// <summary>The square a disc or ring of this radius can touch.</summary>
    internal static System.Drawing.Rectangle Bounds(double centerX, double centerY, double radius)
    {
        var reach = (int)Math.Ceiling(radius) + 2;
        return new System.Drawing.Rectangle((int)Math.Floor(centerX) - reach, (int)Math.Floor(centerY) - reach, reach * 2 + 1, reach * 2 + 1);
    }

    internal static void Disc(Span<byte> bgra, int width, int height, int stride, double centerX, double centerY, double radius,
        Shade shade, double opacity)
        => Paint(bgra, width, height, stride, centerX, centerY, radius, shade, opacity, distance => radius - distance + 0.5);

    internal static void Ring(Span<byte> bgra, int width, int height, int stride, double centerX, double centerY, double radius,
        double thickness, Shade shade, double opacity)
        => Paint(bgra, width, height, stride, centerX, centerY, radius + thickness / 2, shade, opacity,
            distance => thickness / 2 - Math.Abs(distance - radius) + 0.5);

    /// <summary>The ring for a click <paramref name="age"/> old: it grows and fades out.</summary>
    internal static (double Radius, double Opacity) ClickRing(long age, double scale)
    {
        var progress = Math.Clamp(age / (double)ClickDuration, 0, 1);
        var eased = 1 - (1 - progress) * (1 - progress);
        return ((12 + 26 * eased) * scale, 0.9 * (1 - progress));
    }

    private static void Paint(Span<byte> bgra, int width, int height, int stride, double centerX, double centerY, double reach,
        Shade shade, double opacity, Func<double, double> coverage)
    {
        if (opacity <= 0)
            return;
        var area = Bounds(centerX, centerY, reach);
        var left = Math.Max(area.Left, 0);
        var top = Math.Max(area.Top, 0);
        var right = Math.Min(area.Right, width);
        var bottom = Math.Min(area.Bottom, height);
        for (var y = top; y < bottom; y++)
        {
            var dy = y + 0.5 - centerY;
            var row = bgra.Slice(y * stride);
            for (var x = left; x < right; x++)
            {
                var dx = x + 0.5 - centerX;
                var alpha = Math.Clamp(coverage(Math.Sqrt(dx * dx + dy * dy)), 0, 1) * opacity;
                if (alpha <= 0)
                    continue;
                var pixel = row.Slice(x * 4, 4);
                pixel[0] = Blend(pixel[0], shade.Blue, alpha);
                pixel[1] = Blend(pixel[1], shade.Green, alpha);
                pixel[2] = Blend(pixel[2], shade.Red, alpha);
            }
        }
    }

    private static byte Blend(byte under, byte over, double alpha) => (byte)Math.Round(under + (over - under) * alpha);
}
