using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Framelet;

internal static class ImageFile
{
    internal const string Extensions = "*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp";
    private const long MaximumPixels = 120_000_000;

    internal static bool IsSupported(string path) => Path.GetExtension(path) is { Length: > 1 } extension
        && Extensions.Split(';').Contains("*" + extension, StringComparer.OrdinalIgnoreCase);

    internal static BitmapSource Open(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            var header = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if ((long)header.PixelWidth * header.PixelHeight > MaximumPixels)
                throw new UserFacingException("OpenImageTooLarge");

            stream.Position = 0;
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            BitmapSource image = Orientation(frame) is { } transform ? new TransformedBitmap(frame, transform) : frame;
            // Copying the pixels leaves the original metadata, such as a camera location, behind.
            var copy = new WriteableBitmap(new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0));
            copy.Freeze();
            return copy;
        }
        catch (Exception error) when (error is NotSupportedException or FormatException or OverflowException
                                      or ArgumentException or COMException)
        {
            throw new UserFacingException("OpenImageUnsupported");
        }
    }

    private static Transform? Orientation(BitmapFrame frame)
    {
        try
        {
            return (frame.Metadata as BitmapMetadata)?.GetQuery("System.Photo.Orientation") is ushort orientation
                ? orientation switch
                {
                    2 => new ScaleTransform(-1, 1),
                    3 => new RotateTransform(180),
                    4 => new ScaleTransform(1, -1),
                    5 => new MatrixTransform(0, 1, 1, 0, 0, 0),
                    6 => new RotateTransform(90),
                    7 => new MatrixTransform(0, -1, -1, 0, 0, 0),
                    8 => new RotateTransform(270),
                    _ => null
                } : null;
        }
        catch (Exception error) when (error is NotSupportedException or ArgumentException or InvalidOperationException or COMException)
        {
            return null;
        }
    }
}
