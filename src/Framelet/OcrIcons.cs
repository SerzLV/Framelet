using System.Text;
using System.Text.RegularExpressions;

namespace Framelet;

/// <summary>
/// Removes icons that Tesseract reads as random symbols, like "(9)" or "<?" in front of every menu item.
/// Icons in a list stand in one column, are about as tall as they are wide and are not smaller than the text next to them.
/// </summary>
internal static partial class OcrIcons
{
    private const int MinimumColumn = 3;

    internal static string Remove(string text, List<OcrScripts.Word> words)
    {
        var icons = Find(words);
        if (icons.Count == 0)
            return text;

        var removed = new bool[text.Length];
        foreach (var index in icons)
        {
            var word = words[index];
            if (word.Offset < 0 || word.Offset + word.Text.Length > text.Length
                || !text.AsSpan(word.Offset, word.Text.Length).SequenceEqual(word.Text))
                continue;
            var end = word.Offset + word.Text.Length;
            while (end < text.Length && text[end] is ' ' or '\t')
                end++;
            Array.Fill(removed, true, word.Offset, end - word.Offset);
        }

        // A line that held only an icon goes away with its line break.
        var lineStart = 0;
        for (var position = 0; position <= text.Length; position++)
        {
            if (position < text.Length && text[position] != '\n')
                continue;
            var hadIcon = false;
            var empty = true;
            for (var k = lineStart; k < position; k++)
            {
                hadIcon |= removed[k] && !char.IsWhiteSpace(text[k]);
                empty &= removed[k] || char.IsWhiteSpace(text[k]);
            }
            if (hadIcon && empty)
                Array.Fill(removed, true, lineStart, Math.Min(text.Length, position + 1) - lineStart);
            lineStart = position + 1;
        }

        var shift = new int[text.Length + 1];
        var result = new StringBuilder(text.Length);
        for (var position = 0; position < text.Length; position++)
        {
            shift[position + 1] = shift[position] + (removed[position] ? 1 : 0);
            if (!removed[position])
                result.Append(text[position]);
        }

        var kept = new List<OcrScripts.Word>(words.Count);
        for (var index = 0; index < words.Count; index++)
        {
            if (icons.Contains(index))
                continue;
            var word = words[index];
            kept.Add(word.Offset < 0 || word.Offset >= text.Length ? word : word with { Offset = word.Offset - shift[word.Offset] });
        }
        words.Clear();
        words.AddRange(kept);
        return result.ToString().TrimEnd();
    }

    internal static HashSet<int> Find(IReadOnlyList<OcrScripts.Word> words)
    {
        var candidates = new List<int>();
        foreach (var line in words.Select((word, index) => (word, index)).Where(entry => entry.word.Offset >= 0).GroupBy(entry => entry.word.Line))
        {
            var ordered = line.OrderBy(entry => entry.word.Offset).ToArray();
            var (first, index) = ordered[0];
            var box = first.Box;
            if (first.Text.Length > 3 || first.Text.Count(char.IsLetter) > 2 || box.Width < box.Height * 0.7 || box.Width > box.Height * 1.45)
                continue;
            if (ordered.Length > 1)
            {
                var next = ordered[1].word.Box;
                if (next.X1 - box.X2 < box.Height * 0.25 || box.Height < next.Height * 0.9)
                    continue;
            }
            candidates.Add(index);
        }

        var icons = new HashSet<int>();
        foreach (var column in Columns(words, candidates))
        {
            if (column.Count < MinimumColumn || IsNumbering(column.Select(index => words[index].Text).ToArray()))
                continue;
            icons.UnionWith(column);
        }
        return icons;
    }

    private static IEnumerable<List<int>> Columns(IReadOnlyList<OcrScripts.Word> words, List<int> candidates)
    {
        var left = candidates.OrderBy(index => words[index].Box.X1).ToList();
        while (left.Count > 0)
        {
            var seed = words[left[0]].Box;
            var column = left.Where(index => Math.Abs(words[index].Box.X1 - seed.X1) <= seed.Height * 0.35
                && Math.Abs(words[index].Box.Height - seed.Height) <= Math.Max(words[index].Box.Height, seed.Height) * 0.35).ToList();
            left.RemoveAll(column.Contains);
            yield return column.OrderBy(index => words[index].Box.Y1).ToList();
        }
    }

    // "1." "2." "3." or "(1)" "(2)" "(3)" start the items of a numbered list.
    private static bool IsNumbering(string[] texts)
    {
        var numbers = texts.Select(text => NumberMarker().Match(text)).Where(match => match.Success)
            .Select(match => int.Parse(match.Groups["number"].Value)).ToArray();
        return numbers.Length * 10 >= texts.Length * 6 && numbers.Zip(numbers.Skip(1)).All(pair => pair.Second > pair.First);
    }

    [GeneratedRegex(@"^\(?(?<number>\d{1,2})[.)]?$", RegexOptions.CultureInvariant, 250)]
    private static partial Regex NumberMarker();
}
