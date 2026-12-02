using System.Globalization;
using System.Text;

namespace Framelet;

/// <summary>Builds a CSV table from fields found in the recognized text of saved screenshots.</summary>
internal static class HistoryFieldExport
{
    private static readonly ContactKind[] Kinds =
    [
        ContactKind.TotalAmount, ContactKind.Amount, ContactKind.Iban, ContactKind.PersonName, ContactKind.Email,
        ContactKind.Phone, ContactKind.Address, ContactKind.Location, ContactKind.Link
    ];

    internal static bool IsCsv(string path) => Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase);

    internal sealed record Row(string Name, DateTime Created, IReadOnlyList<RecognizedContact> Fields);

    internal static IReadOnlyList<RecognizedContact> Find(string text, string region, IEnumerable<OcrTemplate> templates) =>
        OcrTemplateMatcher.Find(text, templates).Concat(OcrService.FindFields(text, region))
            .GroupBy(match => (match.Contact.Kind, match.Contact.TemplateName, match.Identity))
            .Select(group => group.First().Contact).ToArray();

    internal static string ToCsv(IReadOnlyList<Row> rows, IReadOnlyList<OcrTemplate> templates, string separator)
    {
        var names = templates.Select(template => template.Name).ToArray();
        var kinds = Kinds.Where(kind => rows.Any(row => row.Fields.Any(field => field.Kind == kind))).ToArray();
        var csv = new StringBuilder();
        AppendLine([UiText.Get("ExportFileColumn"), UiText.Get("ExportDateColumn"), .. names,
            .. kinds.Select(kind => UiText.Get(kind.ToString()))]);
        foreach (var row in rows)
        {
            AppendLine([row.Name, row.Created.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                .. names.Select(name => Values(row, field => field.Kind == ContactKind.Template && field.TemplateName == name)),
                .. kinds.Select(kind => Values(row, field => field.Kind == kind))]);
        }
        return csv.ToString();

        void AppendLine(IEnumerable<string> cells) =>
            csv.Append(string.Join(separator, cells.Select(cell => Quote(SpreadsheetText.Cell(cell), separator)))).Append("\r\n");
    }

    private static string Values(Row row, Func<RecognizedContact, bool> filter) =>
        string.Join("; ", row.Fields.Where(filter).Select(field => field.Value));

    private static string Quote(string value, string separator) =>
        value.Contains('"') || value.Contains(separator, StringComparison.Ordinal) || value.Contains(';') || value.Contains(',')
            ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
}
