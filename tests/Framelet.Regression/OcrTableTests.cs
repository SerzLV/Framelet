using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Framelet;

internal static partial class Program
{
    private static void OcrTablesKeepRowsColumnsAndNumbers()
    {
        string[][] expected =
        [
            ["Item", "Qty", "Price", "Sum"], ["Paper A4", "10", "4.50", "45.00"], ["Blue pen", "25", "0.80", "20.00"],
            ["Desk lamp", "2", "29.75", "59.50"], ["Stapler", "3", "", "18.00"]
        ];
        foreach (var (grid, name) in new[] { (true, "grid"), (false, "plain") })
        {
            var table = OcrService.RecognizeTableAsync(DrawTable(expected, grid), "eng", default).GetAwaiter().GetResult();
            Require(table is not null && table.Rows.Length == expected.Length && table.Rows.All(row => row.Length == 4),
                $"A {name} table keeps its rows, columns and an empty cell");
            var numbers = expected.Skip(1).SelectMany(row => row.Skip(1));
            Require(table!.Rows.Skip(1).SelectMany(row => row.Skip(1)).SequenceEqual(numbers),
                $"A {name} table keeps isolated digits and decimal points");
        }

        var paragraph = DrawText(600, 120, drawing =>
        {
            DrawLine(drawing, "The new version keeps your selection when you move", 20, 20);
            DrawLine(drawing, "between monitors. Send feedback if something looks", 20, 50);
            DrawLine(drawing, "wrong, and attach a screenshot when you can.", 20, 80);
        });
        Require(OcrService.RecognizeTableAsync(paragraph, "eng", default).GetAwaiter().GetResult() is null,
            "Ordinary text is not turned into a table");
    }

    private static void OcrTablesUseRulesAndReconcileReadings()
    {
        var image = DrawText(300, 160, drawing =>
        {
            foreach (var x in new[] { 10, 110, 290 })
                drawing.DrawRectangle(Brushes.Gray, null, new Rect(x, 10, 1, 141));
            foreach (var y in new[] { 10, 60, 110, 150 })
                drawing.DrawRectangle(Brushes.Gray, null, new Rect(10, y, 281, 1));
            foreach (var y in new[] { 20, 35, 70, 85, 120 })
                drawing.DrawRectangle(Brushes.Black, null, new Rect(130, y, 40, 8));
        });
        var rules = TableImage.Create(image);
        Require(rules.Columns.Count == 3 && rules.Rows.Count == 4, "Thin rules become table boundaries and text blocks do not");

        var left = (rules.Columns[0] + rules.Columns[1]) / 2d;
        var right = (rules.Columns[1] + rules.Columns[2]) / 2d;
        OcrWord Word(string text, double x, int row, double offset) =>
            new(text, new Rect(x, rules.Rows[row] + offset, 30, 10), 0, 0);
        var table = OcrTable.Build(rules,
            [Word("A-101", left, 0, 15), Word("Wall", right, 0, 12), Word("lamp", right, 0, 32), Word("|", right, 1, 12), Word("C-3", left, 2, 15), Word("Cable", right, 2, 15)],
            _ => "");
        Require(table is not null && table.Rows[0].SequenceEqual(["A-101", "Wall lamp"]) && table.Rows[^1].SequenceEqual(["C-3", "Cable"]),
            "A wrapped cell stays in one row and leftover rule marks are ignored");

        Require(OcrTable.Reconcile("450", "4.50") == "4.50" && OcrTable.Reconcile("", "7") == "7"
            && OcrTable.Reconcile("T", "7") == "7" && OcrTable.Reconcile("29.715", "29.75") == "29.75",
            "A second reading restores lost digits and separators");
        Require(OcrTable.Reconcile("Q2", "92") == "Q2" && OcrTable.Reconcile("Blue pen", "Blue ren") == "Blue pen"
            && OcrTable.Reconcile("9 500", "9500") == "9 500" && OcrTable.Reconcile("12", "") == "12",
            "A second reading does not replace words or drop spaces");

        string[][] cells = [["450,00", "2975.00"], ["80,00", "1.5"], ["v1.25", "12.10.2026"]];
        OcrTable.UnifyDecimalSeparators(cells);
        Require(cells[0].SequenceEqual(["450,00", "2975,00"]) && cells[1].SequenceEqual(["80,00", "1.5"])
            && cells[2].SequenceEqual(["v1.25", "12.10.2026"]), "One table uses one decimal separator without changing dates or versions");
        Require(SpreadsheetText.Cell("=HYPERLINK(\"x\")") == "'=HYPERLINK(\"x\")" && SpreadsheetText.Cell("-2+3") == "'-2+3"
            && SpreadsheetText.Cell("@SUM(1)") == "'@SUM(1)" && SpreadsheetText.Cell("+1 850,00") == "+1 850,00"
            && SpreadsheetText.Cell("-24.90") == "-24.90" && SpreadsheetText.Cell("a\tb\r\nc") == "a b c",
            "Text from a screenshot cannot run as a spreadsheet formula");
    }

    private static BitmapSource DrawTable(string[][] rows, bool grid)
    {
        double[] columns = [20, 190, 290, 400];
        const int rowHeight = 34;
        return DrawText(520, rows.Length * rowHeight + 20, drawing =>
        {
            if (grid)
            {
                foreach (var x in columns.Append(510))
                    drawing.DrawRectangle(Brushes.LightGray, null, new Rect(x - 8, 10, 1, rows.Length * rowHeight + 1));
                for (var row = 0; row <= rows.Length; row++)
                    drawing.DrawRectangle(Brushes.LightGray, null, new Rect(12, 10 + row * rowHeight, 491, 1));
            }
            for (var row = 0; row < rows.Length; row++)
                for (var column = 0; column < columns.Length; column++)
                    DrawLine(drawing, rows[row][column], columns[column], 15 + row * rowHeight);
        });
    }

    private static BitmapSource DrawText(int width, int height, Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        RenderOptions.SetEdgeMode(visual, EdgeMode.Aliased);
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            draw(drawing);
        }
        var rendered = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(visual);
        var image = new FormatConvertedBitmap(rendered, PixelFormats.Bgr32, null, 0);
        image.Freeze();
        return image;
    }

    private static void DrawLine(DrawingContext drawing, string text, double x, double y) =>
        drawing.DrawText(new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 20, Brushes.Black, 1), new Point(x, y));
}
