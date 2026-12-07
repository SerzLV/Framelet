using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Framelet;

internal static partial class Program
{
    private static void OcrRepairsContactsReadBadly()
    {
        RecognizedContact[] Fields(string text) =>
            OcrService.FindFields(text, "LV").Select(match => match.Contact).ToArray();
        string[] Values(string text, ContactKind kind) =>
            Fields(text).Where(field => field.Kind == kind).Select(field => field.Value).ToArray();

        Require(Values("E-mail\nw.d,sutton@gmail.com", ContactKind.Email).SequenceEqual(["w.d.sutton@gmail.com"])
            && Values("w.d.sutton(2gmail.com", ContactKind.Email).SequenceEqual(["w.d.sutton@gmail.com"])
            && Values("Write to anna©example.com today", ContactKind.Email).SequenceEqual(["anna@example.com"]),
            "An email keeps its @ and dots when OCR reads them as (2, © or a comma");
        Require(Values("Hello,john@example.com", ContactKind.Email).SequenceEqual(["john@example.com"]),
            "A comma before an address without dots still ends the sentence");
        Require(Values("Email\nisbellaand@m\nail.com\nAddress", ContactKind.Email).SequenceEqual(["isbellaand@mail.com"])
            && Values("Email\nisbellaand@m\nail.com\nAddress", ContactKind.Link).Length == 0,
            "An email wrapped after the @ sign is joined and not taken for a site");
        Require(Values("LinkedIn\nlinkedin.com/in/wdsutton\nTwitter\ntwitter.com/wdsutton\nyourwebsite.com\nlinkedin .com/in/anna\ntwitter. com/anna", ContactKind.Link)
                .SequenceEqual(["linkedin.com/in/wdsutton", "twitter.com/wdsutton", "yourwebsite.com", "linkedin.com/in/anna", "twitter.com/anna"]),
            "Sites written without www are links, also when OCR puts a space next to the dot");
        Require(Values("Build with the .NET 10 SDK.\nSee README.ru.md and run Framelet.exe.\nyou@email.com", ContactKind.Link).Length == 0,
            "Framework names, file names and emails are not taken for sites");
        Require(Values("[YOUR NAME]\nWinston-Salem, NC 27101\n222 555 7777\nNextiven, San Bernardino, CA 92401", ContactKind.Address)
                .SequenceEqual(["Winston-Salem, NC 27101", "Nextiven, San Bernardino, CA 92401"]),
            "A city line with a postal code is an address on its own");
    }

    private static void OcrSeparatesColumnsAndFindsHeadingNames()
    {
        // Three columns that Tesseract joined into one line, as in an invoice header.
        const string row = "Client name Building name +1-541-754-3010";
        var words = new List<OcrWord>();
        double x = 0;
        foreach (Match word in Regex.Matches(row, @"\S+"))
        {
            var gap = word.Value is "Building" or "+1-541-754-3010" ? 90 : 6;
            x += words.Count == 0 ? 0 : gap;
            words.Add(new OcrWord(word.Value, new Rect(x, 0, word.Length * 7, 14), 1, word.Index));
            x += word.Length * 7;
        }
        var separated = OcrService.SeparateColumns(new OcrLayout(row, words));
        Require(separated.Length == row.Length && separated.Split('\n').SequenceEqual(["Client name", "Building name", "+1-541-754-3010"]),
            "Words far apart on one line are split into columns without moving any offset");

        OcrLayout Page(params (string Text, double Height)[] lines)
        {
            var text = string.Join("\n", lines.Select(line => line.Text));
            var all = new List<OcrWord>();
            var offset = 0;
            double top = 0;
            for (var index = 0; index < lines.Length; index++)
            {
                foreach (Match word in Regex.Matches(lines[index].Text, @"\S+"))
                    all.Add(new OcrWord(word.Value, new Rect(word.Index * lines[index].Height * 0.5, top, word.Length * lines[index].Height * 0.5,
                        lines[index].Height), index + 1, offset + word.Index));
                offset += lines[index].Text.Length + 1;
                top += lines[index].Height * 1.5;
            }
            return new OcrLayout(text, all);
        }
        string[] Names(OcrLayout layout) => OcrLayoutFields.HeadingName(layout).Select(match => match.Contact.Value).ToArray();

        var resume = Page(("William", 40), ("Sutton", 40), ("Junior SEO Specialist", 18), ("Phone", 13), ("+1-799-456-7878", 13),
            ("A detail-oriented self-starter working towards an MA", 13), ("in Linguistics at UCLA.", 13), ("Experience", 18));
        Require(Names(resume).SequenceEqual(["William Sutton"]), "The largest text at the top of a CV is the person's name");
        var (fields, _) = OcrService.ReadFields(resume, "LV");
        Require(fields.Any(field => field.Kind == ContactKind.PersonName && field.Value == "William Sutton" && field.Regions.Count == 2),
            "A heading name is offered with the other fields and highlights both lines");
        Require(Names(Page(("Invoice", 40), ("Invoice number 00001", 13), ("Billed to", 13), ("Client name", 13), ("Total due", 13))).Length == 0
            && Names(Page(("Professional Summary", 22), ("Detail-oriented marketing professional", 13), ("Work Experience", 22),
                ("Digital Marketing Specialist", 13), ("Education", 22), ("Bachelor of Arts", 13))).Length == 0
            && Names(Page(("Annual Report", 40), ("Revenue grew in every quarter", 13), ("of the year and costs fell.", 13), ("Details follow", 13))).Length == 0,
            "A one-word title, repeated section headings and common title words are not names");
    }

    private static void OcrRemovesIconsBeforeMenuItems()
    {
        OcrScripts.Word Word(string text, int x, int y, int width, int height, int line, int offset) =>
            new(text, new Tesseract.Rect(x, y, width, height), line, offset, 80);
        List<OcrScripts.Word> Menu(string[] icons, string[] labels, int iconHeight)
        {
            var words = new List<OcrScripts.Word>();
            var offset = 0;
            for (var index = 0; index < labels.Length; index++)
            {
                var y = index * 80;
                words.Add(Word(icons[index], 28, y, iconHeight, iconHeight, index + 1, offset));
                offset += icons[index].Length + 1;
                words.Add(Word(labels[index], 92, y + 6, labels[index].Length * 16, 28, index + 1, offset));
                offset += labels[index].Length + 1;
            }
            return words;
        }
        string Text(List<OcrScripts.Word> words) =>
            string.Join("\n", words.GroupBy(word => word.Line).Select(line => string.Join(" ", line.Select(word => word.Text))));

        string[] labels = ["Трансляция", "Достижения", "Магазин", "Сообщения", "Форум"];
        var menu = Menu(["(9)", "<?", "QQ", "©", "2}"], labels, 38);
        var text = OcrIcons.Remove(Text(menu), menu);
        Require(text == string.Join("\n", labels) && menu.Count == labels.Length
            && menu.All(word => text.Substring(word.Offset, word.Text.Length) == word.Text),
            "Icons read as symbols in front of menu items are removed and the words keep their offsets");

        var numbered = Menu(["(1)", "(2)", "(3)", "(4)", "(5)"], labels, 38);
        var bullets = Menu(["•", "•", "•", "•", "•"], labels, 10);
        Require(OcrIcons.Find(numbered).Count == 0 && OcrIcons.Find(bullets).Count == 0
            && OcrIcons.Find(Menu(["(9)", "<?", "QQ", "©", "2}"], labels, 38).Take(4).ToArray()).Count == 0,
            "Numbered items, bullets and fewer than three icons in a column stay");
    }

    private static void OcrReadsLightTextOnDarkPanels()
    {
        const int width = 860, height = 520;
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(13, 59, 110)), null, new Rect(0, 0, 260, height));
            var y = 24d;
            foreach (var (text, size, bold) in new[] { ("Phone", 13d, true), ("+1-799-456-7878", 13d, false), ("E-mail", 13d, true),
                ("w.d.sutton@gmail.com", 13d, false), ("Twitter", 13d, true), ("twitter.com/wdsutton", 13d, false), ("Skills", 18d, true) })
            {
                drawing.DrawText(new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Arial"), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
                    size, Brushes.White, 1), new Point(22, y));
                y += size * 2.6;
            }
            // Progress bars of a skills list.
            for (var bar = 0; bar < 3; bar++)
            {
                drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(4, 33, 66)), null, new Rect(22, y + bar * 40, 212, 9));
                drawing.DrawRectangle(Brushes.White, null, new Rect(22, y + bar * 40, 60 + bar * 50, 9));
            }
            y = 24d;
            foreach (var line in new[] { "A detail-oriented self-starter working towards an MA", "in Linguistics at UCLA. Eager to join TakeOff Media",
                "as Junior SEO Specialist to help execute campaigns.", "", "Website Intern", "Fragrance Unlimited" })
            {
                drawing.DrawText(new FormattedText(line, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Arial"), 13,
                    new SolidColorBrush(Color.FromRgb(51, 51, 51)), 1), new Point(290, y));
                y += 24;
            }
        }
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();

        var result = OcrService.RecognizeAsync(image, OcrService.AutomaticMode, default).GetAwaiter().GetResult();
        var sidebar = result.Contacts.Any(field => field.Kind == ContactKind.Email && field.Value == "w.d.sutton@gmail.com")
            && result.Contacts.Any(field => field.Kind == ContactKind.Phone)
            && result.Contacts.Any(field => field.Kind == ContactKind.Link && field.Value == "twitter.com/wdsutton");
        Require(sidebar, "Light text on a dark sidebar is read next to dark text on white" + (sidebar ? "" : $" (read \"{result.Text}\")"));
        Require(result.Text.Contains("Fragrance Unlimited", StringComparison.Ordinal)
            && !result.Contacts.Any(field => field.Kind is ContactKind.Amount or ContactKind.TotalAmount),
            "The main column is read and progress bars do not turn into amounts");
    }
}
