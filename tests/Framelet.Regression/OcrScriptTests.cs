using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Framelet;

internal static partial class Program
{
    private static void AutoOcrChecksWordsAgainstTheirLine()
    {
        static OcrScripts.Word Word(string text, int line) => new(text, new Tesseract.Rect(0, 0, 10, 10), line, -1, 90);
        OcrScripts.Word[] words =
        [
            Word("Invoice", 1), Word("Мо.", 1), Word("INV-2026/014", 1),
            Word("Включите", 2), Word("VPN", 2), Word("и", 2), Word("обновите", 2), Word("ПО", 2),
            Word("Подключите", 3), Word("OH", 3), Word("кабель", 3),
            Word("Мы", 4), Word("получили", 4), Word("No.", 4), Word("5", 4), Word("и", 4), Word("Nr.", 4)
        ];
        var suspects = OcrScripts.Suspects(words).ToArray();
        Require(suspects.SequenceEqual([(1, OcrScripts.Script.Latin), (9, OcrScripts.Script.Cyrillic)]),
            "Auto OCR checks a Cyrillic word in a Latin line and a Cyrillic-looking Latin word in a Russian line");

        OcrScripts.Word[] invoice =
        [
            Word("Invoice", 1), Word("INV-2026/014", 1), Word("Order", 2), Word("date", 2), Word("Tel.", 3), Word("Мо.:", 3)
        ];
        Require(OcrScripts.Suspects(invoice).SequenceEqual([(5, OcrScripts.Script.Latin)]),
            "A short line follows the alphabet of the rest of the page");
    }

    private static void AutoOcrReadsLatinNumberSigns()
    {
        (string Text, string Font, double Size)[] lines =
        [
            ("Invoice No. INV-2026/014", "Segoe UI", 13),
            ("Order No. 4521 dated 12.03.2026", "Tahoma", 12),
            ("Līguma Nr. LV-44 un pielikums Nr. 2", "Segoe UI", 13),
            ("Pasūtījuma Nr. 7781 ir apstiprināts", "Arial", 12),
            ("Model Nr. X-200, Serial No. 55AB", "Calibri", 13),
            ("Включите VPN и обновите ПО", "Segoe UI", 15),
            ("Подключите USB кабель и нажмите Enter", "Arial", 13),
            ("Итого: 3 шт. на сумму 1 200 руб.", "Arial", 12)
        ];
        foreach (var (text, font, size) in lines)
        {
            var read = OcrService.RecognizeTextAsync(RenderLine(text, font, size), OcrService.AutomaticLanguages, default).GetAwaiter().GetResult();
            Require(read == text, $"Auto OCR reads \"{text}\" in {font} {size} (read \"{read}\")");
        }
    }

    private static BitmapSource RenderLine(string text, string font, double size)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(font), size, Brushes.Black, 1);
        var width = (int)Math.Ceiling(formatted.WidthIncludingTrailingWhitespace) + 24;
        var height = (int)Math.Ceiling(formatted.Height) + 16;
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            drawing.DrawText(formatted, new Point(12, 8));
        }
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();
        return image;
    }
}
