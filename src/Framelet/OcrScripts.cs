using System.Text;
using System.Text.RegularExpressions;
using Tesseract;

namespace Framelet;

/// <summary>
/// Checks short words that Auto mode read in a different alphabet from the rest of their line.
/// With Russian and Latin models together, Tesseract can read "No." as "Мо." or "Nr." as "Мг.".
/// </summary>
internal static partial class OcrScripts
{
    internal enum Script { None, Latin, Cyrillic, Mixed }

    internal sealed record Word(string Text, Rect Box, int Line, int Offset, float Confidence);

    // Latin text rarely has a short Cyrillic word, but Russian text often has short Latin ones like VPN or USB.
    // Only Latin words that could be Cyrillic letters misread are checked in Russian text.
    private const int MaxLatinLetters = 6, MaxCyrillicLetters = 4;
    private const string CyrillicLookalikes = "AaBbCcEeHhKkMmOoPpTtXxYynur";
    private const string LatinLookalikes = "АаВЕеКМНОоРрСсТХхУу";
    // A word read with one alphabet blocked scores a little lower than the first reading of the same word.
    private const float LatinMargin = 10, CyrillicMargin = 3;
    private static readonly string CyrillicLetters = Letters(0x0400, 0x04FF) + "№";
    private static readonly string AccentedLetters = Letters(0x00C0, 0x024F).Replace("×", "").Replace("÷", "");
    private static readonly string LatinLetters = Letters('A', 'Z') + Letters('a', 'z') + AccentedLetters;

    internal static Script Of(string word)
    {
        bool latin = false, cyrillic = false;
        foreach (var c in word)
        {
            if (c == '№' || c is >= 'Ѐ' and <= 'ӿ')
                cyrillic = true;
            else if (char.IsLetter(c) && c <= 'ɏ')
                latin = true;
        }
        return latin && cyrillic ? Script.Mixed : latin ? Script.Latin : cyrillic ? Script.Cyrillic : Script.None;
    }

    /// <summary>Words to read again, with the alphabet their line is written in.</summary>
    internal static IEnumerable<(int Index, Script Expected)> Suspects(IReadOnlyList<Word> words)
    {
        // A short line like "Tel. No.:" follows the rest of the page.
        var page = Majority(words.Select(word => Of(word.Text)).ToArray(), 4, 3);
        foreach (var line in words.Select((word, index) => (word, index)).GroupBy(entry => entry.word.Line))
        {
            var scripts = line.Select(entry => Of(entry.word.Text)).ToArray();
            var expected = Majority(scripts, 2, 2);
            if (expected == Script.None && scripts.Count(script => script == page) >= 1
                && scripts.Count(script => script is Script.Latin or Script.Cyrillic or Script.Mixed && script != page) == 1)
                expected = page;
            var entries = line.ToArray();
            for (var i = 0; i < entries.Length; i++)
            {
                var text = entries[i].word.Text;
                var letters = text.Where(char.IsLetter).ToArray();
                // Email and web addresses are written in plain Latin letters whatever the text around them.
                if (IsAddress(text) && letters.Any(letter => letter > 'z'))
                {
                    yield return (entries[i].index, Script.Latin);
                    continue;
                }
                if (expected == Script.None || scripts[i] is Script.None || scripts[i] == expected)
                    continue;
                if (expected == Script.Latin ? letters.Length <= MaxLatinLetters
                    : letters.Length <= MaxCyrillicLetters && letters.All(letter => CyrillicLookalikes.Contains(letter) || letter >= '\u0400'))
                    yield return (entries[i].index, expected);
            }
        }
    }

    private static Script Majority(Script[] scripts, int least, int ratio)
    {
        int latin = scripts.Count(script => script == Script.Latin), cyrillic = scripts.Count(script => script == Script.Cyrillic);
        var mixed = scripts.Count(script => script == Script.Mixed);
        return latin >= least && latin >= ratio * (cyrillic + mixed) ? Script.Latin
            : cyrillic >= least && cyrillic >= ratio * (latin + mixed) ? Script.Cyrillic
            : Script.None;
    }

    /// <summary>Reads suspicious words again with the other alphabet blocked and keeps confident readings.</summary>
    internal static string Check(TesseractEngine engine, Pix image, string text, List<Word> words)
    {
        var suspects = Suspects(words).ToArray();
        if (suspects.Length == 0)
            return text;

        var replacements = new List<(int Index, string Text)>();
        foreach (var (index, expected) in suspects)
        {
            var word = words[index];
            // Codes like 55AB or X-200 sometimes get Cyrillic letters that look the same.
            if (expected == Script.Latin && word.Text.Any(char.IsDigit) && word.Text.Where(char.IsLetter).All(letter => letter < '\u0400' || LatinLookalikes.Contains(letter)))
            {
                replacements.Add((index, ToLatin(word.Text)));
                continue;
            }
            var address = IsAddress(word.Text);
            var reading = ReadWord(engine, image, word.Box, address ? CyrillicLetters + AccentedLetters
                : expected == Script.Latin ? CyrillicLetters : LatinLetters);
            if (address)
            {
                if (IsAddress(reading.Text) && reading.Text.Contains('@') == word.Text.Contains('@')
                    && reading.Text.All(char.IsAscii) && reading.Confidence >= word.Confidence - LatinMargin)
                    replacements.Add((index, reading.Text));
                continue;
            }
            // "OK" and "ОК" look the same. In Russian text such a word is usually a Latin abbreviation.
            if (expected == Script.Cyrillic && ToLatin(reading.Text) == word.Text)
                continue;
            if (reading.Text.Length > 0 && !reading.Text.Contains(' ') && Of(reading.Text) is var script
                && (script == expected || script == Script.None && Of(word.Text) == Script.Mixed)
                && reading.Confidence >= word.Confidence - (expected == Script.Latin ? LatinMargin : CyrillicMargin))
                replacements.Add((index, reading.Text));
        }

        if (replacements.Count == 0)
            return text;
        var result = new StringBuilder(text);
        var shift = 0;
        var replaced = replacements.ToDictionary(entry => entry.Index, entry => entry.Text);
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (word.Offset < 0)
                continue;
            var offset = word.Offset + shift;
            if (replaced.TryGetValue(i, out var reading) && offset + word.Text.Length <= result.Length
                && result.ToString(offset, word.Text.Length) == word.Text)
            {
                result.Remove(offset, word.Text.Length).Insert(offset, reading);
                words[i] = word with { Text = reading, Offset = offset };
                shift += reading.Length - word.Text.Length;
            }
            else
                words[i] = word with { Offset = offset };
        }
        return result.ToString();
    }

    internal static bool IsAddress(string word) => AddressPattern().IsMatch(word);

    // An email, or a site with www., a path or a common ending. "г.Москва" is not an address.
    [GeneratedRegex(@"^\W*(?:[\p{L}\p{N}._%+-]+@(?:[\p{L}\p{N}-]+\.)+\p{L}{2,}|(?:www\.)(?:[\p{L}\p{N}-]+\.)+\p{L}{2,}(?:/\S*)?|(?:[\p{L}\p{N}-]+\.)+\p{L}{2,}/\S+|(?:[\p{L}\p{N}-]+\.)+(?:com|org|net|io|co|me|info|dev|app|ai|edu|gov|eu|lv|lt|ee|ru|ua|by|kz|de|uk|us)(?:/\S*)?)\W*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex AddressPattern();

    private static string ToLatin(string text) =>
        string.Concat(text.Select(c => LatinLookalikes.IndexOf(c) is var at and >= 0 ? "AaBEeKMHOoPpCcTXxYy"[at] : c));

    private static (string Text, float Confidence) ReadWord(TesseractEngine engine, Pix image, Rect box, string blocked)
    {
        var margin = Math.Max(4, box.Height / 3);
        var x = Math.Max(0, box.X1 - margin);
        var y = Math.Max(0, box.Y1 - margin);
        var region = new Rect(x, y, Math.Min(image.Width, box.X2 + margin) - x, Math.Min(image.Height, box.Y2 + margin) - y);
        engine.SetVariable("tessedit_char_blacklist", blocked);
        try
        {
            using var page = engine.Process(image, region, PageSegMode.SingleWord);
            return (page.GetText().Trim(), page.GetMeanConfidence() * 100);
        }
        finally
        {
            engine.SetVariable("tessedit_char_blacklist", "");
        }
    }

    private static string Letters(int first, int last)
    {
        var letters = new StringBuilder();
        for (var c = first; c <= last; c++)
            if (char.IsLetter((char)c))
                letters.Append((char)c);
        return letters.ToString();
    }
}
