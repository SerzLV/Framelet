using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tesseract;

namespace Framelet;

internal static class OcrInput
{
    internal static Pix Create(BitmapSource image)
    {
        if (TryCopyOpaquePixels(image) is { } direct)
            return direct;

        // Preserve Tesseract's PNG handling for transparency and indexed formats.
        using var png = new MemoryStream();
        HistoryStore.EncodePng(png, image);
        return Pix.LoadFromMemory(png.ToArray());
    }

    /// <summary>Turns light text on dark areas into dark text on light, so every part of the page reads the same way.</summary>
    internal static BitmapSource DarkOnLight(BitmapSource image)
    {
        const int tile = 32;
        var source = image.Format == PixelFormats.Bgr32 ? image : new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0);
        int width = source.PixelWidth, height = source.PixelHeight;
        var pixels = new byte[checked(width * height * 4)];
        source.CopyPixels(pixels, width * 4, 0);
        var gray = new byte[width * height];
        for (var i = 0; i < gray.Length; i++)
            gray[i] = (byte)((pixels[i * 4] * 29 + pixels[i * 4 + 1] * 150 + pixels[i * 4 + 2] * 77) >> 8);

        int columns = (width + tile - 1) / tile, rows = (height + tile - 1) / tile;
        var dark = new bool[columns * rows];
        var histogram = new int[256];
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
            {
                Array.Clear(histogram);
                int x0 = column * tile, y0 = row * tile, x1 = Math.Min(width, x0 + tile), y1 = Math.Min(height, y0 + tile);
                for (var y = y0; y < y1; y++)
                    for (var x = x0; x < x1; x++)
                        histogram[gray[y * width + x]]++;
                var half = (x1 - x0) * (y1 - y0) / 2;
                var median = 0;
                for (var sum = 0; median < 255 && (sum += histogram[median]) <= half; median++) { }
                dark[row * columns + column] = median < 110;
            }

        if (!dark.Contains(true))
            return image;
        // Thick strokes of large light text can fill most of a tile. The area around it decides.
        var area = new bool[dark.Length];
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
            {
                int count = 0, total = 0;
                for (var r = Math.Max(0, row - 2); r <= Math.Min(rows - 1, row + 2); r++)
                    for (var c = Math.Max(0, column - 2); c <= Math.Min(columns - 1, column + 2); c++)
                    {
                        total++;
                        count += dark[r * columns + c] ? 1 : 0;
                    }
                area[row * columns + column] = count * 2 > total;
            }
        dark = area;
        var edge = new bool[dark.Length];
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
                for (var r = Math.Max(0, row - 1); r <= Math.Min(rows - 1, row + 1); r++)
                    for (var c = Math.Max(0, column - 1); c <= Math.Min(columns - 1, column + 1); c++)
                        edge[row * columns + column] |= dark[r * columns + c] != dark[row * columns + column];

        // Where a dark area meets a light one, each pixel follows the brightness around it.
        // Strokes are thin, so a small neighbourhood shows the background.
        // The running sums may wrap around. Differences of four sums still give the small totals of one neighbourhood.
        var sums = new uint[(width + 1) * (height + 1)];
        for (var y = 0; y < height; y++)
        {
            uint line = 0;
            for (var x = 0; x < width; x++)
            {
                line += gray[y * width + x];
                sums[(y + 1) * (width + 1) + x + 1] = sums[y * (width + 1) + x + 1] + line;
            }
        }
        const int radius = 8;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var cell = y / tile * columns + x / tile;
                var inverted = dark[cell];
                if (edge[cell])
                {
                    int x0 = Math.Max(0, x - radius), y0 = Math.Max(0, y - radius);
                    int x1 = Math.Min(width, x + radius + 1), y1 = Math.Min(height, y + radius + 1);
                    var sum = sums[y1 * (width + 1) + x1] - sums[y0 * (width + 1) + x1] - sums[y1 * (width + 1) + x0] + sums[y0 * (width + 1) + x0];
                    inverted = sum < 110u * (uint)((x1 - x0) * (y1 - y0));
                }
                var i = y * width + x;
                var value = inverted ? (byte)(255 - gray[i]) : gray[i];
                pixels[i * 4] = pixels[i * 4 + 1] = pixels[i * 4 + 2] = value;
            }

        RemoveBars(pixels, width, height);
        var result = BitmapSource.Create(width, height, image.DpiX, image.DpiY, PixelFormats.Bgr32, null, pixels, width * 4);
        result.Freeze();
        return result;
    }

    // Progress bars and filled boxes are read as rows of random letters.
    private static void RemoveBars(byte[] output, int width, int height)
    {
        const int length = 120, thickness = 6;
        var bar = new bool[width * height];
        for (var y = 0; y < height; y++)
        {
            var start = 0;
            for (var x = 0; x <= width; x++)
            {
                if (x < width && output[(y * width + x) * 4] < 128)
                    continue;
                if (x - start >= length)
                    for (var k = start; k < x; k++)
                        bar[y * width + k] = true;
                start = x + 1;
            }
        }
        for (var x = 0; x < width; x++)
        {
            var start = 0;
            for (var y = 0; y <= height; y++)
            {
                if (y < height && bar[y * width + x])
                    continue;
                if (y - start >= thickness)
                    for (var k = start; k < y; k++)
                    {
                        var i = (k * width + x) * 4;
                        output[i] = output[i + 1] = output[i + 2] = 255;
                    }
                start = y + 1;
            }
        }
    }

    private static unsafe Pix? TryCopyOpaquePixels(BitmapSource image)
    {
        var format = image.Format;
        var hasAlpha = format == PixelFormats.Bgra32 || format == PixelFormats.Pbgra32;
        if (format == PixelFormats.Bgr24)
            image = new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0);
        else if (format != PixelFormats.Bgr32 && !hasAlpha)
            return null;

        var pix = Pix.Create(image.PixelWidth, image.PixelHeight, 32);
        try
        {
            var data = pix.GetData();
            var length = checked(data.WordsPerLine * image.PixelHeight);
            image.CopyPixels(Int32Rect.Empty, data.Data, checked(length * sizeof(uint)), data.WordsPerLine * sizeof(uint));
            var pixels = new Span<uint>((void*)data.Data, length);
            foreach (ref var pixel in pixels)
            {
                if (hasAlpha && (pixel >> 24) != 255)
                {
                    pix.Dispose();
                    return null;
                }
                // WPF stores BGR in little-endian bytes. Leptonica expects 0xRRGGBB00.
                pixel <<= 8;
            }
            pix.XRes = (int)Math.Round(image.DpiX);
            pix.YRes = (int)Math.Round(image.DpiY);
            return pix;
        }
        catch
        {
            pix.Dispose();
            throw;
        }
    }
}
