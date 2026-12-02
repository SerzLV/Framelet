using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Framelet;

internal sealed record OcrTable(string[][] Rows)
{
    private const int MaximumCheckedCells = 600;

    internal string ToTabSeparated() => string.Join("\r\n", Rows.Select(row => string.Join('\t', row.Select(SpreadsheetText.Cell))));

    internal static OcrTable? Build(TableImage image, IReadOnlyList<OcrWord> source, Func<Int32Rect, string> readCell)
    {
        var words = source.Where(word => word.Text.Any(symbol => !TableImage.RuleArtifacts.Contains(symbol))).ToArray();
        if (words.Length == 0)
            return null;

        var textHeight = words.Select(word => word.Bounds.Height).Order().ElementAt(words.Length / 2);
        // Only the middle of each word counts, so tall letters do not merge neighbouring lines.
        var lines = Merge(words.Select(word => (word.Bounds.Top + word.Bounds.Height / 4, word.Bounds.Bottom - word.Bounds.Height / 4)), 1);
        var columns = image.Columns.Count >= 2
            ? Between(image.Columns, image.Width, words, word => Center(word).X)
            : Around(Merge(Phrases(words, lines, textHeight), textHeight * 0.35), image.Width);
        var rows = image.Rows.Count >= 3
            ? Between(image.Rows, image.Height, words, word => Center(word).Y)
            : Around(lines, image.Height);

        var cells = rows.Select(_ => columns.Select(_ => "").ToArray()).ToArray();
        foreach (var word in words.OrderBy(word => Find(lines, Center(word).Y)).ThenBy(word => word.Bounds.Left))
        {
            var row = Find(rows, Center(word).Y);
            var column = Find(columns, Center(word).X);
            var text = word.Text.Trim(TableImage.RuleArtifacts);
            if (row >= 0 && column >= 0 && text.Length > 0)
                cells[row][column] = cells[row][column].Length == 0 ? text : $"{cells[row][column]} {text}";
        }

        // Page recognition skips isolated digits and punctuation. A second look at each cell catches them.
        var readAll = rows.Count * columns.Count <= MaximumCheckedCells;
        for (var row = 0; row < rows.Count; row++)
            for (var column = 0; column < columns.Count; column++)
                if ((readAll || cells[row][column].Length == 0) && image.InkBounds(columns[column], rows[row]) is { } bounds)
                    cells[row][column] = Reconcile(cells[row][column],
                        readCell(bounds).ReplaceLineEndings(" ").Trim().Trim(TableImage.RuleArtifacts));
        UnifyDecimalSeparators(cells);

        var firstRow = Array.FindIndex(cells, HasText);
        var lastRow = Array.FindLastIndex(cells, HasText);
        var usedColumns = Enumerable.Range(0, columns.Count).Where(column => cells.Any(row => row[column].Length > 0)).ToArray();
        if (lastRow - firstRow < 1 || usedColumns.Length < 2)
            return null;
        return new OcrTable(cells[firstRow..(lastRow + 1)].Select(row => row[usedColumns[0]..(usedColumns[^1] + 1)]).ToArray());

        static bool HasText(string[] row) => row.Any(cell => cell.Length > 0);
    }

    internal static string Reconcile(string block, string alone)
    {
        if (block.Length == 0)
            return alone;
        if (alone.Length == 0)
            return block;
        // Both readings agree on the characters, so the longer one kept the separators.
        if (Symbols(alone) == Symbols(block))
            return alone.Length > block.Length ? alone : block;
        // Words need their neighbours. Numbers read better on their own.
        return IsNumber(alone) && (IsNumber(block) || block.Length == 1) ? alone : block;

        static string Symbols(string value) => string.Concat(value.Where(char.IsLetterOrDigit));
        static bool IsNumber(string value) => value.Any(char.IsAsciiDigit)
            && value.All(symbol => char.IsAsciiDigit(symbol) || ".,+-% ".Contains(symbol));
    }

    internal static void UnifyDecimalSeparators(string[][] cells)
    {
        var separators = cells.SelectMany(row => row).Select(DecimalSeparator).OfType<char>().ToArray();
        var commas = separators.Count(separator => separator == ',');
        var dots = separators.Length - commas;
        if (commas == dots)
            return;

        var (wrong, right) = commas > dots ? ('.', ',') : (',', '.');
        foreach (var row in cells)
            for (var column = 0; column < row.Length; column++)
                if (DecimalSeparator(row[column]) == wrong)
                    row[column] = row[column][..^3] + right + row[column][^2..];

        static char? DecimalSeparator(string value) => value.Length > 3 && value[^3] is '.' or ','
            && char.IsAsciiDigit(value[^1]) && char.IsAsciiDigit(value[^2])
            && value.AsSpan(0, value.Length - 3).IndexOfAnyExcept("0123456789+- ") < 0 ? value[^3] : null;
    }

    private static IEnumerable<(double Start, double End)> Phrases(OcrWord[] words, IReadOnlyList<(double Start, double End)> lines, double textHeight)
    {
        foreach (var line in words.GroupBy(word => Find(lines, Center(word).Y)))
        {
            (double Start, double End)? phrase = null;
            foreach (var word in line.OrderBy(word => word.Bounds.Left))
            {
                if (phrase is { } current && word.Bounds.Left - current.End < textHeight * 0.9)
                    phrase = (current.Start, Math.Max(current.End, word.Bounds.Right));
                else
                {
                    if (phrase is { } finished)
                        yield return finished;
                    phrase = (word.Bounds.Left, word.Bounds.Right);
                }
            }
            if (phrase is { } last)
                yield return last;
        }
    }

    private static List<(double Start, double End)> Merge(IEnumerable<(double Start, double End)> spans, double gap)
    {
        var merged = new List<(double Start, double End)>();
        foreach (var span in spans.OrderBy(span => span.Start))
        {
            if (merged.Count > 0 && span.Start - merged[^1].End < gap)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, span.End));
            else
                merged.Add(span);
        }
        return merged;
    }

    private static List<(double Start, double End)> Between(IReadOnlyList<int> rules, int size, OcrWord[] words, Func<OcrWord, double> position)
    {
        var edges = rules.Select(rule => (double)rule).ToList();
        var text = words.Where(word => word.Text.Any(char.IsLetterOrDigit)).Select(position).ToArray();
        if (text.Any(value => value < edges[0]))
            edges.Insert(0, 0);
        if (text.Any(value => value > edges[^1]))
            edges.Add(size);
        return edges.Zip(edges.Skip(1)).ToList();
    }

    private static List<(double Start, double End)> Around(IReadOnlyList<(double Start, double End)> bands, int size)
    {
        var edges = bands.Zip(bands.Skip(1), (first, second) => (first.End + second.Start) / 2).Prepend(0).Append(size).ToArray();
        return edges.Zip(edges.Skip(1)).ToList();
    }

    private static int Find(IReadOnlyList<(double Start, double End)> bands, double value)
    {
        for (var index = 0; index < bands.Count; index++)
            if (value >= bands[index].Start - 1 && value <= bands[index].End + 1)
                return index;
        return -1;
    }

    private static Point Center(OcrWord word) => new(word.Bounds.Left + word.Bounds.Width / 2, word.Bounds.Top + word.Bounds.Height / 2);
}

internal static class SpreadsheetText
{
    internal static string Cell(string value)
    {
        var text = value.ReplaceLineEndings(" ").Replace('\t', ' ').Trim();
        // Text from an image must not run as a formula. Signed numbers stay numbers.
        var formula = text.Length > 0 && (text[0] is '=' or '@'
            || (text[0] is '+' or '-' && text.AsSpan(1).IndexOfAnyExcept("0123456789.,    %€$£₽") >= 0));
        return formula ? "'" + text : text;
    }
}

/// <summary>Finds table rules and prepares a copy where neighbouring cells do not touch.</summary>
internal sealed class TableImage
{
    internal static readonly char[] RuleArtifacts = ['|', '[', ']', '_', '—', '=', '~', ' '];
    private const int ColumnGap = 40;
    private const int RowGap = 10;
    private const int Contrast = 20;
    private readonly byte[] _pixels;

    private TableImage(byte[] pixels, int width, int height, List<int> columns, List<int> rows)
    {
        _pixels = pixels;
        Width = width;
        Height = height;
        Columns = columns;
        Rows = rows;
        Image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
        Image.Freeze();
    }

    internal int Width { get; }
    internal int Height { get; }
    internal IReadOnlyList<int> Columns { get; }
    internal IReadOnlyList<int> Rows { get; }
    internal BitmapSource Image { get; }

    internal static TableImage Create(BitmapSource source)
    {
        var image = source.Format == PixelFormats.Bgr32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0);
        var width = image.PixelWidth;
        var height = image.PixelHeight;
        var pixels = new byte[checked(width * height * 4)];
        image.CopyPixels(pixels, width * 4, 0);
        var light = new byte[width * height];
        for (var index = 0; index < light.Length; index++)
            light[index] = (byte)((pixels[index * 4] * 29 + pixels[index * 4 + 1] * 150 + pixels[index * 4 + 2] * 77) >> 8);

        var background = MostCommon(light);
        var dark = background < 110;
        var columnPixels = FindRules(light, width, height, background, vertical: true);
        var rowPixels = FindRules(light, width, height, background, vertical: false);
        var backgrounds = RowBackgrounds(pixels, width, height, columnPixels, rowPixels);

        var xs = Spread(width, columnPixels, ColumnGap);
        var ys = Spread(height, rowPixels, RowGap);
        var result = new byte[checked(xs.Count * ys.Count * 4)];
        for (var y = 0; y < ys.Count; y++)
        {
            var fill = backgrounds[ys[y] >= 0 ? ys[y] : ~ys[y]];
            for (var x = 0; x < xs.Count; x++)
            {
                var target = (y * xs.Count + x) * 4;
                for (var channel = 0; channel < 3; channel++)
                {
                    // Negative positions are the gap that replaces a rule.
                    var value = ys[y] < 0 || xs[x] < 0 ? fill >> (channel * 8) & 255 : pixels[(ys[y] * width + xs[x]) * 4 + channel];
                    result[target + channel] = (byte)(dark ? 255 - value : value);
                }
            }
        }
        return new TableImage(result, xs.Count, ys.Count, Centers(xs), Centers(ys));
    }

    internal Int32Rect? InkBounds((double Start, double End) column, (double Start, double End) row)
    {
        var left = Math.Clamp((int)column.Start, 0, Width);
        var right = Math.Clamp((int)column.End, 0, Width);
        var top = Math.Clamp((int)row.Start, 0, Height);
        var bottom = Math.Clamp((int)row.End, 0, Height);
        int minX = right, maxX = -1, minY = bottom, maxY = -1, ink = 0;
        for (var y = top; y < bottom; y++)
            for (var x = left + 1; x < right; x++)
            {
                var index = (y * Width + x) * 4 + 1;
                if (Math.Abs(_pixels[index] - _pixels[index - 4]) <= 60)
                    continue;
                ink++;
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }
        if (ink < 6 || maxY - minY < 3)
            return null;

        const int margin = 6;
        left = Math.Max(left, minX - margin);
        top = Math.Max(top, minY - margin);
        return new Int32Rect(left, top, Math.Min(right, maxX + margin) - left, Math.Min(bottom, maxY + margin) - top);
    }

    private static int MostCommon(byte[] light)
    {
        var counts = new int[256];
        foreach (var value in light)
            counts[value]++;
        return Array.IndexOf(counts, counts.Max());
    }

    private static List<int> FindRules(byte[] light, int width, int height, int background, bool vertical)
    {
        var across = vertical ? width : height;
        var along = vertical ? height : width;
        var minimum = Math.Max(40, along * 0.35);
        var rules = new List<int>();
        for (var position = 0; position < across; position++)
        {
            int longest = 0, start = 0, run = 0, gap = 0, color = 0, clear = 0, solid = 0;
            for (var step = 0; step < along; step++)
            {
                // Text that touches a rule hides its contrast but not its color.
                var contrasts = IsRulePixel(position, step);
                var sameColor = run > 0 && Math.Abs(At(position, step) - color) <= 16;
                if (contrasts || sameColor)
                {
                    if (run == 0)
                        (start, color, clear, solid) = (step, At(position, step), 0, 0);
                    run = step - start + 1;
                    gap = 0;
                    if (contrasts)
                        clear++;
                    if (sameColor || run == 1)
                        solid++;
                    // Strokes of stacked digits leave gaps. A rule keeps one color for its whole length.
                    if (clear * 2 > run && solid >= run * 0.9)
                        longest = Math.Max(longest, run);
                }
                else if (run > 0 && ++gap > 3)
                {
                    run = 0;
                    gap = 0;
                }
            }
            if (longest >= minimum)
                rules.Add(position);
        }
        return rules;

        bool IsRulePixel(int position, int step)
        {
            const int reach = 3;
            int value = At(position, step);
            var before = position >= reach ? At(position - reach, step) : -1;
            var after = position + reach < across ? At(position + reach, step) : -1;
            // The gap between letters also contrasts with both sides, but it has the color of the page.
            return Math.Abs(value - background) > Contrast
                && (before < 0 || Math.Abs(value - before) > Contrast) && (after < 0 || Math.Abs(value - after) > Contrast)
                && (before < 0 || after < 0 || value < before == value < after);
        }

        int At(int position, int step) => vertical ? light[step * width + position] : light[position * width + step];
    }

    private static int[] RowBackgrounds(byte[] pixels, int width, int height, List<int> columnPixels, List<int> rowPixels)
    {
        var skipped = columnPixels.ToHashSet();
        var ruleRows = rowPixels.ToHashSet();
        var backgrounds = new int[height];
        var counts = new Dictionary<int, int>();
        for (var y = 0; y < height; y++)
        {
            counts.Clear();
            int best = 0, bestCount = 0;
            for (var x = 0; x < width; x++)
            {
                if (skipped.Contains(x))
                    continue;
                var index = (y * width + x) * 4;
                var color = pixels[index] | pixels[index + 1] << 8 | pixels[index + 2] << 16;
                var count = counts[color] = counts.GetValueOrDefault(color) + 1;
                if (count > bestCount)
                    (best, bestCount) = (color, count);
            }
            backgrounds[y] = best;
        }
        // A rule row takes the color of the closest ordinary row.
        for (var y = 0; y < height; y++)
        {
            if (!ruleRows.Contains(y))
                continue;
            for (var distance = 1; distance < height; distance++)
            {
                var source = y + distance < height && !ruleRows.Contains(y + distance) ? y + distance
                    : y >= distance && !ruleRows.Contains(y - distance) ? y - distance : -1;
                if (source < 0)
                    continue;
                backgrounds[y] = backgrounds[source];
                break;
            }
        }
        return backgrounds;
    }

    private static List<int> Spread(int size, List<int> rules, int gap)
    {
        var ruleSet = rules.ToHashSet();
        var positions = new List<int>(size + rules.Count * gap);
        for (var position = 0; position < size; position++)
        {
            if (!ruleSet.Contains(position))
            {
                positions.Add(position);
                continue;
            }
            // A thick or antialiased rule becomes one gap.
            if (position > 0 && Enumerable.Range(1, 3).Any(step => ruleSet.Contains(position - step)))
                continue;
            for (var step = 0; step < gap; step++)
                positions.Add(~position);
        }
        return positions;
    }

    private static List<int> Centers(List<int> positions)
    {
        var centers = new List<int>();
        for (var index = 0; index < positions.Count; index++)
        {
            if (positions[index] >= 0 || (index > 0 && positions[index - 1] == positions[index]))
                continue;
            var length = 1;
            while (index + length < positions.Count && positions[index + length] == positions[index])
                length++;
            centers.Add(index + length / 2);
        }
        return centers;
    }
}
