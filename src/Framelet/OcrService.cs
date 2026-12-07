using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tesseract;
using Rect = System.Windows.Rect;

namespace Framelet;

internal sealed record RecognizedImage(string Text, IReadOnlyList<RecognizedContact> Contacts, OcrLayout Layout,
    IReadOnlyList<Rect> ContactRegions)
{
    // A screenshot of a QR code alone has no text to copy.
    internal string TextOrCodes => !string.IsNullOrWhiteSpace(Text) ? Text
        : string.Join("\r\n", Contacts.Where(contact => contact.Kind == ContactKind.QrCode).Select(contact => contact.Value));
}

internal static partial class OcrService
{
    internal const string AutomaticMode = "auto";
    internal const string DefaultAutomaticLanguages = "rus+lav+eng";
    private static volatile string _automaticLanguages = DefaultAutomaticLanguages;
    private static readonly SemaphoreSlim Worker = new(1);
    private static TesseractEngine? _engine;
    private static string? _engineLanguages;
    private static volatile bool _shuttingDown;
    // The engine holds about 50 MB. Framelet keeps it between scans and releases it when OCR is not used.
    private static readonly TimeSpan EngineIdleTime = TimeSpan.FromMinutes(2);
    private static readonly Timer EngineRelease = new(_ => ReleaseResources());

    internal static string AutomaticLanguages => _automaticLanguages;
    internal static void ConfigureAutomaticLanguages(IEnumerable<string>? codes) =>
        _automaticLanguages = OcrLanguages.Automatic(codes);

    internal static async Task<RecognizedImage> RecognizeAsync(BitmapSource image, string language, CancellationToken token)
    {
        var (codes, page) = await Task.Run(() =>
        {
            var found = QrCodeReader.Find(image);
            // Tesseract reads the pattern of a code as random letters.
            return (found, found.Length == 0 ? image : QrCodeReader.Cover(image, found));
        }, token).ConfigureAwait(false);
        var layout = await RecognizeLayoutAsync(page, language, AutomaticLanguages, includeWords: true, token).ConfigureAwait(false);
        var (fields, redactions) = ReadFields(layout, RegionInfo.CurrentRegion.TwoLetterISORegionName);
        return new RecognizedImage(NormalizeShortcuts(layout.RawText), [.. fields, .. codes], layout, redactions);
    }

    internal static Task<OcrTable?> RecognizeTableAsync(BitmapSource image, string language, CancellationToken token)
    {
        var languages = language == AutomaticMode ? AutomaticLanguages : language;
        var automatic = language == AutomaticMode && languages.Contains('+');
        return UseEngineAsync(languages, engine => RecognizeTable(engine, image, automatic, token), token);
    }

    internal static async Task<string> RecognizeTextAsync(BitmapSource image, string automaticLanguages, CancellationToken token)
    {
        var layout = await RecognizeLayoutAsync(image, AutomaticMode, automaticLanguages, includeWords: false, token).ConfigureAwait(false);
        return NormalizeShortcuts(layout.RawText);
    }

    private static Task<OcrLayout> RecognizeLayoutAsync(BitmapSource image, string language, string automaticLanguages,
        bool includeWords, CancellationToken token)
    {
        var automatic = language == AutomaticMode && automaticLanguages.Contains('+');
        return UseEngineAsync(language == AutomaticMode ? automaticLanguages : language,
            engine => image.PixelHeight > 4700 && image.PixelHeight > image.PixelWidth * 2L
                ? RecognizeTallImage(engine, image, includeWords, automatic, token)
                : RecognizePage(engine, image, includeWords, automatic, token), token);
    }

    private static async Task<T> UseEngineAsync<T>(string languages, Func<TesseractEngine, T> recognize, CancellationToken token)
    {
        await Worker.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (_shuttingDown)
                    throw new OperationCanceledException();
                return recognize(GetEngine(languages));
            }, token).ConfigureAwait(false);
        }
        finally
        {
            Worker.Release();
            if (_shuttingDown)
                ReleaseResources();
            else
                EngineRelease.Change(EngineIdleTime, Timeout.InfiniteTimeSpan);
        }
    }

    private static TesseractEngine GetEngine(string languages)
    {
        if (_engine is not null && _engineLanguages == languages)
            return _engine;

        _engine?.Dispose();
        _engine = null;
        _engineLanguages = null;
        var engine = new TesseractEngine(OcrLanguages.ModelDirectory(languages), languages, EngineMode.LstmOnly);
        try
        {
            engine.SetVariable("user_defined_dpi", "144");
            // A local threshold keeps light grey text next to bold text and on tinted backgrounds.
            engine.SetVariable("thresholding_method", 2);
            engine.SetVariable("thresholding_kfactor", "0.2");
        }
        catch
        {
            engine.Dispose();
            throw;
        }
        _engine = engine;
        _engineLanguages = languages;
        return engine;
    }

    internal static void Shutdown()
    {
        _shuttingDown = true;
        ReleaseResources();
    }

    internal static void ReleaseIdleEngine() => ReleaseResources();

    private static void ReleaseResources()
    {
        if (!Worker.Wait(0))
            return;
        try
        {
            _engine?.Dispose();
            _engine = null;
            _engineLanguages = null;
        }
        finally
        {
            Worker.Release();
        }
    }

    private static OcrLayout RecognizePage(TesseractEngine engine, BitmapSource image, bool includeWords, bool automatic, CancellationToken token)
    {
        var longestSide = Math.Max(image.PixelWidth, image.PixelHeight);
        var scale = longestSide > 4700 ? 4700d / longestSide : Math.Clamp(2400d / longestSide, 1, 2.5);
        // Small differences in resampling can change which model wins on a short word.
        if (automatic && scale > 1)
            scale = Math.Round(scale * 2, MidpointRounding.AwayFromZero) / 2;
        var input = scale == 1 ? image : new TransformedBitmap(image, new ScaleTransform(scale, scale));
        token.ThrowIfCancellationRequested();

        // Sidebars, dark themes and coloured headers: Tesseract reads dark text on a light background best.
        input = OcrInput.DarkOnLight(input);
        using var pix = OcrInput.Create(input);
        var scaleX = (double)image.PixelWidth / pix.Width;
        var scaleY = (double)image.PixelHeight / pix.Height;
        var layout = ReadLayout(engine, pix, PageSegMode.Auto, scaleX, scaleY, includeWords, automatic, removeIcons: true);
        if (layout.RawText.Length == 0)
            layout = ReadLayout(engine, pix, PageSegMode.SparseText, scaleX, scaleY, includeWords, automatic, removeIcons: true);

        token.ThrowIfCancellationRequested();
        return layout;
    }

    private static OcrTable? RecognizeTable(TesseractEngine engine, BitmapSource image, bool automatic, CancellationToken token)
    {
        var table = TableImage.Create(image);
        token.ThrowIfCancellationRequested();
        // The default page analysis reads a table by columns and drops isolated digits.
        var layout = Read(table.Image, PageSegMode.SingleBlock);
        return OcrTable.Build(table, layout.Words, bounds =>
        {
            token.ThrowIfCancellationRequested();
            var cell = new CroppedBitmap(table.Image, bounds);
            var text = Read(cell, PageSegMode.SingleLine).RawText;
            return text.Length > 0 ? text : Read(cell, PageSegMode.SingleChar).RawText;
        });

        OcrLayout Read(BitmapSource source, PageSegMode mode)
        {
            const int margin = 12;
            var padded = AddMargin(source, margin);
            var scale = Math.Clamp(4700d / Math.Max(padded.PixelWidth, padded.PixelHeight), 0.1, 2.5);
            using var pix = OcrInput.Create(new TransformedBitmap(padded, new ScaleTransform(scale, scale)));
            // Each row of the block reading is a line, so a header like "No." is checked against its row.
            var layout = ReadLayout(engine, pix, mode, (double)padded.PixelWidth / pix.Width, (double)padded.PixelHeight / pix.Height,
                includeWords: true, checkScripts: automatic && mode == PageSegMode.SingleBlock);
            return layout with { Words = layout.Words.Select(word => word with { Bounds = Rect.Offset(word.Bounds, -margin, -margin) }).ToArray() };
        }
    }

    private static BitmapSource AddMargin(BitmapSource source, int margin)
    {
        var width = source.PixelWidth + margin * 2;
        var height = source.PixelHeight + margin * 2;
        var pixels = new byte[checked(width * height * 4)];
        source.CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), pixels, width * 4, 0);
        for (var index = 4; index < pixels.Length; index++)
            pixels[index] = pixels[index % 4];
        source.CopyPixels(System.Windows.Int32Rect.Empty, pixels, width * 4, (margin * width + margin) * 4);
        var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
        result.Freeze();
        return result;
    }

    private static OcrLayout RecognizeTallImage(TesseractEngine engine, BitmapSource image, bool includeWords, bool automatic, CancellationToken token)
    {
        const int pageHeight = 2600;
        const int overlap = 160;
        var text = new StringBuilder();
        var words = new List<OcrWord>();
        var lineNumber = 0;
        for (var start = 0; start < image.PixelHeight; start += pageHeight)
        {
            var end = Math.Min(start + pageHeight, image.PixelHeight);
            var cropStart = Math.Max(0, start - overlap);
            var cropEnd = Math.Min(end + overlap, image.PixelHeight);
            var crop = new CroppedBitmap(image, new System.Windows.Int32Rect(0, cropStart, image.PixelWidth, cropEnd - cropStart));
            var layout = RecognizePage(engine, crop, includeWords: true, automatic, token);
            foreach (var line in layout.Words.GroupBy(word => word.Line))
            {
                var center = cropStart + line.Average(word => word.Bounds.Top + word.Bounds.Height / 2);
                if (center < start || center >= end)
                    continue;

                lineNumber++;
                if (text.Length > 0)
                    text.Append('\n');
                var first = line.First();
                var last = line.Last();
                if (first.Offset >= 0 && last.Offset >= first.Offset && line.All(word => word.Offset >= first.Offset))
                {
                    var offset = text.Length - first.Offset;
                    text.Append(layout.RawText.AsSpan(first.Offset, last.Offset + last.Text.Length - first.Offset));
                    if (includeWords)
                        foreach (var word in line)
                            AppendWord(word, offset + word.Offset);
                }
                else
                {
                    var join = "";
                    foreach (var word in line)
                    {
                        text.Append(join);
                        if (includeWords)
                            AppendWord(word, text.Length);
                        text.Append(word.Text);
                        join = " ";
                    }
                }
            }

            void AppendWord(OcrWord word, int offset)
            {
                var bounds = word.Bounds;
                bounds.Offset(0, cropStart);
                words.Add(word with { Bounds = bounds, Offset = offset, Line = lineNumber });
            }
        }
        return new OcrLayout(text.ToString(), words);
    }

    internal static IEnumerable<ContactMatch> FindFields(string text, string region)
    {
        var financial = FinancialFieldExtractor.Find(text);
        return ContactExtractor.Find(text, region)
            .Where(contact => contact.Contact.Kind != ContactKind.Phone || !financial.Any(field =>
                contact.Start < field.Start + field.Length && field.Start < contact.Start + contact.Length))
            .Concat(financial);
    }

    internal static (RecognizedContact[] Fields, Rect[] Redactions) ReadFields(OcrLayout layout, string region)
    {
        var matches = FindFields(SeparateColumns(layout), region).Concat(OcrLayoutFields.HeadingName(layout));
        var fields = new List<RecognizedContact>();
        var redactions = new HashSet<Rect>();
        foreach (var group in matches.GroupBy(match => (match.Contact.Kind, match.Identity)))
        {
            var regions = group.SelectMany(match => MatchRegions(layout, match)).Distinct().ToArray();
            fields.Add(group.First().Contact with { Regions = regions });
            if (RedactionGroup.IsContact(group.Key.Kind))
                redactions.UnionWith(regions);
        }
        return (fields.ToArray(), redactions.ToArray());
    }

    /// <summary>
    /// The text with a line break between words far apart on one line, so fields in neighbouring columns stay apart.
    /// Offsets do not change.
    /// </summary>
    internal static string SeparateColumns(OcrLayout layout)
    {
        var text = layout.RawText.ToCharArray();
        foreach (var line in layout.Words.Where(word => word.Offset >= 0).GroupBy(word => word.Line))
        {
            var words = line.OrderBy(word => word.Offset).ToArray();
            var height = words.Select(word => word.Bounds.Height).Order().ElementAt(words.Length / 2);
            for (var index = 1; index < words.Length; index++)
            {
                var (left, right) = (words[index - 1], words[index]);
                var end = left.Offset + left.Text.Length;
                if (right.Bounds.Left - left.Bounds.Right > height * 2.2 && end < right.Offset
                    && text.AsSpan(end, right.Offset - end).IndexOfAnyExcept(' ', '\t') < 0)
                    text[end] = '\n';
            }
        }
        return new string(text);
    }

    internal static RecognizedContact[] ReadTemplateFields(OcrLayout layout, IEnumerable<OcrTemplate> templates) =>
        OcrTemplateMatcher.Find(layout.RawText, templates)
            .GroupBy(match => (match.Contact.TemplateName, match.Identity))
            .Select(group => group.First().Contact with
            {
                Regions = group.SelectMany(match => MatchRegions(layout, match)).Distinct().ToArray()
            }).ToArray();

    private static IEnumerable<Rect> MatchRegions(OcrLayout layout, ContactMatch match)
    {
        var end = match.Start + match.Length;
        var words = layout.Words.Where(word => word.Offset >= 0 && word.Offset < end
            && word.Offset + word.Text.Length > match.Start);
        foreach (var line in words.GroupBy(word => word.Line))
        {
            var bounds = line.Select(word => word.Bounds).Aggregate(Rect.Union);
            var padding = Math.Clamp(bounds.Height * 0.16, 2, 8);
            bounds.Inflate(padding, padding);
            yield return bounds;
        }
    }

    internal static string NormalizeShortcuts(string text)
    {
        return ShortcutPattern().Replace(text, match =>
        {
            var keys = match.Groups["keys"].Value.Split('+', StringSplitOptions.TrimEntries);
            for (var index = 0; index < keys.Length - 1; index++)
                if (keys[index].Equals("СШ", StringComparison.OrdinalIgnoreCase) || keys[index].Equals("CШ", StringComparison.OrdinalIgnoreCase))
                    keys[index] = "Ctrl";
            if (keys[^1].Length == 1)
            {
                const string cyrillic = "АВСЕНКМОРТХУ";
                const string latin =    "ABCEHKMOPTXY";
                var index = cyrillic.IndexOf(char.ToUpperInvariant(keys[^1][0]));
                if (index >= 0)
                    keys[^1] = latin[index].ToString();
            }

            var dash = match.Groups["dash"];
            var bullet = match.Groups["bullet"].Value;
            if (dash.Success && bullet.Length > 0)
                bullet = "• ";

            var conjunction = match.Groups["joined"];
            return bullet + string.Join(" + ", keys) + (conjunction.Success ? $" {conjunction.Value}" : "")
                + (dash.Success ? $" {dash.Value} " : "");
        }).TrimEnd();
    }

    private static OcrLayout ReadLayout(TesseractEngine engine, Pix image, PageSegMode segmentation,
        double scaleX, double scaleY, bool includeWords, bool checkScripts = false, bool removeIcons = false)
    {
        string text;
        var words = new List<OcrScripts.Word>();
        using (var page = engine.Process(image, segmentation))
        {
            text = page.GetText().Trim();
            if (text.Length == 0 || !includeWords && !checkScripts && !removeIcons)
                return new OcrLayout(text, []);

            using var iterator = page.GetIterator();
            iterator.Begin();
            var line = 0;
            var textOffset = 0;
            do
            {
                if (iterator.IsAtBeginningOf(PageIteratorLevel.TextLine))
                    line++;
                var word = iterator.GetText(PageIteratorLevel.Word)?.Trim();
                if (string.IsNullOrEmpty(word))
                    continue;

                var offset = text.IndexOf(word, textOffset, StringComparison.Ordinal);
                if (offset >= 0)
                    textOffset = offset + word.Length;
                if (iterator.TryGetBoundingBox(PageIteratorLevel.Word, out var box) && box.Width > 0 && box.Height > 0)
                    words.Add(new OcrScripts.Word(word, box, line, offset, iterator.GetConfidence(PageIteratorLevel.Word)));
            } while (iterator.Next(PageIteratorLevel.Word));
        }

        // A page can be read again only after the first result is released.
        if (checkScripts)
            text = OcrScripts.Check(engine, image, text, words);
        if (removeIcons)
            text = OcrIcons.Remove(text, words);
        return new OcrLayout(text, includeWords
            ? [.. words.Select(word => new OcrWord(word.Text, new System.Windows.Rect(word.Box.X1 * scaleX, word.Box.Y1 * scaleY,
                word.Box.Width * scaleX, word.Box.Height * scaleY), word.Line, word.Offset))]
            : []);
    }

    [GeneratedRegex(@"(?<![\p{L}\p{N}_])(?<bullet>^[©®*][ \t]*)?(?<keys>(?:(?:Ctrl|Control|[CС]Ш|Alt|Shift|Win|Windows|Cmd|Command|Option|Meta)[ \t]*\+[ \t]*)+(?:F(?:2[0-4]|1[0-9]|[1-9])|Enter|Escape|Esc|Space|Tab|Backspace|Delete|Home|End|Print[ \t]*Screen|PrtSc|[A-ZАВСЕНКМОРТХУ0-9]))(?<joined>и(?=[ \t]+\p{IsCyrillic}))?(?![\p{L}\p{N}_])(?:[ \t]*(?<dash>[—–])[ \t]*)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline, 250)]
    private static partial Regex ShortcutPattern();
}
