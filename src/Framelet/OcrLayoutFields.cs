using System.Text.RegularExpressions;

namespace Framelet;

/// <summary>Fields that only the position and size of the text reveal.</summary>
internal static partial class OcrLayoutFields
{
    private static readonly HashSet<string> HeadingWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "invoice", "receipt", "resume", "résumé", "cv", "curriculum", "vitae", "summary", "profile", "experience", "education",
        "skills", "contact", "contacts", "personal", "info", "information", "report", "annual", "order", "total", "welcome",
        "hello", "dashboard", "settings", "home", "about", "project", "projects", "portfolio", "cover", "letter", "privacy",
        "policy", "terms", "service", "services", "sign", "log", "new", "my", "your", "our", "the", "of", "and", "for", "help",
        "support", "product", "products", "company", "team", "user", "account", "page", "menu", "news", "blog", "shop",
        "store", "cart", "quote", "estimate", "statement", "bill", "payment", "details", "overview",
        "счёт", "счет", "резюме", "профиль", "опыт", "образование", "навыки", "контакты", "отчёт", "отчет", "заказ",
        "итого", "квитанция", "договор", "главная", "настройки", "rēķins", "pavadzīme", "līgums", "kopsavilkums"
    };

    /// <summary>
    /// A name printed as the largest text near the top, as on a CV or a business card.
    /// It needs no label, but it must be the only text of that size and look like two or three name words.
    /// </summary>
    internal static IEnumerable<ContactMatch> HeadingName(OcrLayout layout)
    {
        var words = layout.Words.Where(word => word.Offset >= 0 && word.Text.Any(char.IsLetter)).ToArray();
        if (words.Length < 6)
            yield break;

        var typical = Median(words.Select(word => word.Bounds.Height));
        var pageBottom = words.Max(word => word.Bounds.Bottom);
        var lines = words.GroupBy(word => word.Line)
            .Select(line => (Number: line.Key, Words: line.OrderBy(word => word.Offset).ToArray(), Height: Median(line.Select(word => word.Bounds.Height))))
            .OrderBy(line => line.Number).ToArray();
        var tallest = lines.Max(line => line.Height);
        if (tallest < typical * 1.6)
            yield break;

        var large = lines.Where(line => line.Height >= tallest * 0.85).ToArray();
        // Consecutive lines like "William" and "Sutton" form one heading. Another heading this size means a section title.
        if (large.Zip(large.Skip(1)).Any(pair => pair.Second.Number != pair.First.Number + 1))
            yield break;
        var name = large.SelectMany(line => line.Words).ToArray();
        if (name.Length is < 2 or > 3 || name.Min(word => word.Bounds.Top) > pageBottom * 0.4
            || !name.All(word => NameWord().IsMatch(word.Text) && !HeadingWords.Contains(word.Text)))
            yield break;

        var value = string.Join(" ", name.Select(word => word.Text));
        var start = name[0].Offset;
        var end = name[^1].Offset + name[^1].Text.Length;
        yield return new ContactMatch(new RecognizedContact(ContactKind.PersonName, value), value.ToUpperInvariant(), start, end - start);
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    [GeneratedRegex(@"^(?:\p{Lu}[\p{Ll}\p{M}]{1,14}(?:[’'\-]\p{Lu}[\p{Ll}\p{M}]{1,14})?|\p{Lu}{2,15})$", RegexOptions.CultureInvariant, 250)]
    private static partial Regex NameWord();
}
