using System.Globalization;
using System.Text;

namespace Framelet;

/// <summary>Decides what a QR code may open and how to show it without hiding anything.</summary>
internal static class QrCodeLink
{
    private const int MaximumLength = 4096;

    internal static Uri? Parse(string value)
    {
        var text = value.Trim();
        // Anything except a plain web address stays text: other schemes can start programs or calls.
        return text.Length <= MaximumLength && !text.Any(symbol => char.IsWhiteSpace(symbol) || IsHidden(symbol))
            && Uri.TryCreate(text, UriKind.Absolute, out var link)
            && (link.Scheme == Uri.UriSchemeHttp || link.Scheme == Uri.UriSchemeHttps) && link.IdnHost.Length > 0
                ? link : null;
    }

    /// <summary>The site that would open, in the form the network uses.</summary>
    internal static string Site(Uri link) => link.IsDefaultPort ? link.IdnHost : $"{link.IdnHost}:{link.Port}";

    internal static IEnumerable<string> Warnings(Uri link)
    {
        if (link.Scheme != Uri.UriSchemeHttps)
            yield return "QrWarningInsecure";
        if (link.UserInfo.Length > 0)
            yield return "QrWarningUserInfo";
        if (!link.IdnHost.Equals(link.Host, StringComparison.OrdinalIgnoreCase)
            || link.IdnHost.Split('.').Any(part => part.StartsWith("xn--", StringComparison.OrdinalIgnoreCase)))
            yield return "QrWarningLookalike";
        if (link.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
            yield return "QrWarningAddress";
    }

    /// <summary>Makes control and direction marks visible, so text cannot look like something else.</summary>
    internal static string Visible(string value)
    {
        var text = new StringBuilder(value.Length);
        foreach (var symbol in value)
        {
            if (IsHidden(symbol) && symbol is not ('\r' or '\n' or '\t'))
                text.Append(CultureInfo.InvariantCulture, $"\\u{(int)symbol:X4}");
            else
                text.Append(symbol);
        }
        return text.ToString();
    }

    private static bool IsHidden(char symbol) => char.GetUnicodeCategory(symbol)
        is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}
