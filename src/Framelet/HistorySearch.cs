using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Framelet;

internal enum HistoryPeriod { Any, Today, Week, Month }

/// <summary>The part of a screenshot's text that explains why it was found.</summary>
internal sealed record SearchSnippet(string Before, string Match, string After);

/// <summary>Recognized text prepared for search.</summary>
internal sealed record HistoryText(string Text, string Folded, IReadOnlySet<ContactKind> Kinds)
{
    internal static HistoryText Create(string text, string region)
    {
        var normalized = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Normalize(NormalizationForm.FormC);
        return new HistoryText(normalized, SearchFolding.Fold(normalized), FindKinds(text, region));
    }

    private static HashSet<ContactKind> FindKinds(string text, string region)
    {
        try
        {
            return OcrService.FindFields(text, region).Select(match => match.Contact.Kind).ToHashSet();
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }
    }
}

internal sealed partial class HistoryQuery
{
    private readonly string[] _terms;
    private readonly HistoryPeriod _period;
    private readonly ContactKind[][] _kinds;

    /// <param name="kinds">Each group must be present. A group lists kinds that are equally good.</param>
    internal HistoryQuery(string text, HistoryPeriod period = HistoryPeriod.Any, IEnumerable<ContactKind[]>? kinds = null)
    {
        _terms = Words().Matches(text.Normalize(NormalizationForm.FormC))
            .Select(match => match.Groups["phrase"].Success ? match.Groups["phrase"].Value : match.Value.Trim('"'))
            .Select(term => SearchFolding.Fold(string.Join(' ', term.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))))
            .Where(term => term.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        _period = period;
        _kinds = kinds?.ToArray() ?? [];
    }

    internal bool NeedsText => _terms.Length > 0 || _kinds.Length > 0;
    internal bool IsActive => NeedsText || _period != HistoryPeriod.Any;

    internal bool Matches(string displayName, string fileName, DateTime createdLocal, HistoryText? text, DateTime now)
    {
        var first = _period switch
        {
            HistoryPeriod.Today => now.Date,
            HistoryPeriod.Week => now.Date.AddDays(-6),
            HistoryPeriod.Month => now.Date.AddDays(-29),
            _ => DateTime.MinValue
        };
        if (createdLocal < first || _kinds.Any(group => text is null || !group.Any(text.Kinds.Contains)))
            return false;
        if (_terms.Length == 0)
            return true;

        var names = SearchFolding.Fold(displayName + "\n" + fileName);
        return _terms.All(term => names.Contains(term, StringComparison.Ordinal)
            || text?.Folded.Contains(term, StringComparison.Ordinal) == true);
    }

    internal SearchSnippet? Snippet(HistoryText? text)
    {
        if (text is null)
            return null;
        const int before = 14, after = 60;
        foreach (var term in _terms.OrderByDescending(term => term.Length))
        {
            var index = text.Folded.IndexOf(term, StringComparison.Ordinal);
            if (index < 0)
                continue;

            var start = Math.Max(0, index - before);
            if (start > 0)
            {
                // Start at a whole word.
                var space = text.Text.IndexOf(' ', start, index - start);
                start = space < 0 ? index : space + 1;
            }
            var end = index + term.Length;
            return new SearchSnippet((start > 0 ? "…" : "") + text.Text[start..index], text.Text[index..end],
                text.Text[end..Math.Min(text.Text.Length, end + after)]);
        }
        return null;
    }

    [GeneratedRegex("\"(?<phrase>[^\"]+)\"|\\S+")]
    private static partial Regex Words();
}

/// <summary>Compares text the way a person reads it: letters that look the same are the same.</summary>
internal static class SearchFolding
{
    private const string Cyrillic = "авекмнорстухіјѕ";
    private const string Latin = "abekmhopctyxijs";
    private static readonly Lazy<char[]> Table = new(CreateTable);

    /// <summary>Returns text of the same length, so positions match the original.</summary>
    internal static string Fold(string text) => string.Create(text.Length, text, static (result, source) =>
    {
        var table = Table.Value;
        for (var index = 0; index < source.Length; index++)
            result[index] = table[source[index]];
    });

    private static char[] CreateTable()
    {
        var table = new char[char.MaxValue + 1];
        for (var code = 0; code <= char.MaxValue; code++)
        {
            var symbol = (char)code;
            if (char.IsLetter(symbol))
            {
                // Removes accents: ё becomes е, ē becomes e.
                var decomposed = symbol.ToString().Normalize(NormalizationForm.FormD);
                if (decomposed.Skip(1).All(mark => char.GetUnicodeCategory(mark) == UnicodeCategory.NonSpacingMark))
                    symbol = decomposed[0];
            }
            symbol = char.ToLowerInvariant(symbol);
            var lookalike = Cyrillic.IndexOf(symbol);
            table[code] = lookalike < 0 ? symbol : Latin[lookalike];
        }
        return table;
    }
}
