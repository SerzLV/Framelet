using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZXing;
using ZXing.Common;
using ZXing.Multi.QrCode;

namespace Framelet;

internal static class QrCodeReader
{
    internal static RecognizedContact[] Find(BitmapSource image)
    {
        var gray = image.Format == PixelFormats.Gray8 ? image : new FormatConvertedBitmap(image, PixelFormats.Gray8, null, 0);
        var width = gray.PixelWidth;
        var height = gray.PixelHeight;
        var pixels = new byte[checked(width * height)];
        gray.CopyPixels(pixels, width, 0);

        var source = new RGBLuminanceSource(pixels, width, height, RGBLuminanceSource.BitmapFormat.Gray8);
        // Dark themes often show a light code on a dark background.
        var results = Decode(source) ?? Decode(source.invert()) ?? [];
        return results.Where(result => !string.IsNullOrWhiteSpace(result.Text))
            .GroupBy(result => result.Text, StringComparer.Ordinal)
            .Select(group => new RecognizedContact(ContactKind.QrCode, group.Key)
            {
                Regions = group.Select(result => Bounds(result.ResultPoints, width, height)).ToArray()
            }).ToArray();
    }

    internal static BitmapSource Cover(BitmapSource image, IEnumerable<RecognizedContact> codes)
    {
        var copy = new WriteableBitmap(new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0));
        foreach (var region in codes.SelectMany(code => code.Regions))
        {
            var left = Math.Clamp((int)region.Left, 0, copy.PixelWidth - 1);
            var top = Math.Clamp((int)region.Top, 0, copy.PixelHeight - 1);
            var area = new Int32Rect(left, top, Math.Clamp((int)Math.Ceiling(region.Right) - left, 1, copy.PixelWidth - left),
                Math.Clamp((int)Math.Ceiling(region.Bottom) - top, 1, copy.PixelHeight - top));
            var background = new byte[4];
            copy.CopyPixels(new Int32Rect(left, top, 1, 1), background, 4, 0);
            var fill = new byte[checked(area.Width * area.Height * 4)];
            for (var index = 0; index < fill.Length; index++)
                fill[index] = background[index % 4];
            copy.WritePixels(area, fill, area.Width * 4, 0);
        }
        copy.Freeze();
        return copy;
    }

    private static Result[]? Decode(LuminanceSource source)
    {
        try
        {
            return new QRCodeMultiReader().decodeMultiple(new BinaryBitmap(new HybridBinarizer(source)),
                new Dictionary<DecodeHintType, object> { [DecodeHintType.TRY_HARDER] = true });
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A damaged code must not stop text recognition.
            Trace.WriteLine(error);
            return null;
        }
    }

    private static Rect Bounds(ResultPoint[] points, int width, int height)
    {
        var bounds = new Rect(new Point(points.Min(point => point.X), points.Min(point => point.Y)),
            new Point(points.Max(point => point.X), points.Max(point => point.Y)));
        // The points mark the centers of the corner squares. The smallest code extends a quarter beyond them.
        bounds.Inflate(bounds.Width * 0.26, bounds.Height * 0.26);
        bounds.Intersect(new Rect(0, 0, width, height));
        return bounds;
    }
}
