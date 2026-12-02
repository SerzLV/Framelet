using System.Windows;

namespace Framelet;

/// <summary>A category of recognized fields that can be covered together.</summary>
internal sealed record RedactionGroup(ContactKind Kind, string? TemplateName, Rect[] Regions)
{
    internal bool SelectedByDefault => IsContact(Kind);

    internal static bool IsContact(ContactKind kind) =>
        kind is ContactKind.Email or ContactKind.Phone or ContactKind.Address or ContactKind.Location;

    internal static RedactionGroup[] From(IEnumerable<RecognizedContact> fields) =>
        fields.Where(field => field.Regions.Count > 0)
            .GroupBy(field => (field.Kind, field.TemplateName))
            .Select(group => new RedactionGroup(group.Key.Kind, group.Key.TemplateName,
                group.SelectMany(field => field.Regions).Distinct().ToArray()))
            .ToArray();
}
