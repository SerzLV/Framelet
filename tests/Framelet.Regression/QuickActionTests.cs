using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Framelet;
using ZXing;
using ZXing.QrCode;

internal static partial class Program
{
    private static void QrCodesAreReadAndLocated()
    {
        const string link = "https://example.com/pay?id=42";
        var code = DrawQr(link, dark: false);
        var size = QrScale * QrMatrix(link).Width;
        var found = QrCodeReader.Find(code);
        Require(found.Length == 1 && found[0].Kind == ContactKind.QrCode && found[0].Value == link, "A QR code is read from a screenshot");
        Require(found[0].Regions.Single() is var region && region.Contains(new Rect(124, 64, size, size)) && region.Width < size * 1.4,
            "Covering a QR code covers the whole code");
        Require(QrCodeReader.Find(DrawQr(link, dark: true)).Single().Value == link, "A light QR code on a dark background is read too");
        Require(QrCodeReader.Find(DrawText(300, 80, drawing => DrawLine(drawing, "No codes here", 20, 20))).Length == 0,
            "Plain text does not produce a QR code");

        var codeOnly = new RecognizedImage(" ", found, new OcrLayout("", []), []);
        Require(codeOnly.TextOrCodes == link && (codeOnly with { Text = "Hello" }).TextOrCodes == "Hello",
            "Copy text returns the code only when there is no text");
    }

    private static void QrPatternsDoNotBecomeText()
    {
        const string link = "https://example.com/pay?id=42";
        var alone = OcrService.RecognizeAsync(DrawQr(link, dark: false), "eng", default).GetAwaiter().GetResult();
        Require(alone.TextOrCodes == link && alone.Contacts.Any(contact => contact.Kind == ContactKind.QrCode),
            "Copy text returns the value of a code without its pattern");
        var labelled = OcrService.RecognizeAsync(DrawQr(link, dark: false, "Pay the invoice"), "eng", default).GetAwaiter().GetResult();
        Require(labelled.TextOrCodes.Trim() == "Pay the invoice", "Text next to a code is read without extra letters");
    }

    private static void QrLinksAreCheckedBeforeOpening()
    {
        Require(new[] { "javascript:alert(1)", "file:///C:/Windows/notepad.exe", "ms-settings:display", "tel:+37120000000", "WIFI:T:WPA;S:Home;;",
                "example.com", "https://", "https://example.com/a b", "https://exam\u202Eple.com", "", new string('x', 5000) }
            .All(value => QrCodeLink.Parse(value) is null), "Only complete web addresses can be opened from a QR code");
        Require(QrCodeLink.Parse(" https://example.com/pay?id=42\n") is { } plain && QrCodeLink.Site(plain) == "example.com"
            && !QrCodeLink.Warnings(plain).Any(), "An ordinary https link has no warnings");
        Require(Warnings("http://example.com").SequenceEqual(["QrWarningInsecure"])
            && Warnings("https://bank.com@evil.example/login").Contains("QrWarningUserInfo")
            && Warnings("https://\u0430pple.com").Contains("QrWarningLookalike") && Warnings("https://xn--pple-43d.com").Contains("QrWarningLookalike")
            && Warnings("https://192.168.0.1/").Contains("QrWarningAddress"), "Misleading and unencrypted links are explained");
        Require(QrCodeLink.Site(QrCodeLink.Parse("https://bank.com@evil.example:8443/")!) == "evil.example:8443"
            && QrCodeLink.Visible("a\u202Eb\nc") == "a\\u202Eb\nc", "The window names the real site and reveals hidden marks");

        string[] Warnings(string value) => QrCodeLink.Warnings(QrCodeLink.Parse(value)!).ToArray();
    }

    private static void QrWindowAsksBeforeOpening()
    {
        var window = new QrCodeWindow(["http://example.com/a", "Wi-Fi password"], _ => Task.CompletedTask);
        try
        {
            var root = (DependencyObject)window.Content;
            var buttons = LogicalDescendants(root).OfType<Button>().ToArray();
            var open = buttons.Single(button => Equals(button.Content, UiText.Get("QrOpen")));
            var decline = buttons.Single(button => button.IsCancel);
            string Text() => string.Join("|", LogicalDescendants(root).OfType<TextBlock>().Select(block => block.Text));
            Require(decline.IsDefault && !open.IsDefault && Equals(decline.Content, UiText.Get("QrDecline")), "No is the default answer");
            Require(open.Visibility == Visibility.Visible && Text().Contains("example.com", StringComparison.Ordinal)
                && Text().Contains(UiText.Get("QrWarningInsecure"), StringComparison.Ordinal)
                && LogicalDescendants(root).OfType<TextBox>().Single().Text == "http://example.com/a",
                "The window shows the site, the full address and a warning");
            LogicalDescendants(root).OfType<RadioButton>().Last().IsChecked = true;
            Require(open.Visibility == Visibility.Collapsed && LogicalDescendants(root).OfType<TextBox>().Single().Text == "Wi-Fi password"
                && Equals(decline.Content, UiText.Get("QrClose")) && window.Link is null, "Plain text can be read and copied but not opened");
        }
        finally
        {
            window.Close();
        }
    }

    private static void FieldsExportToCsv(string root)
    {
        OcrTemplate[] templates = [InvoiceTemplate, new("Missing; field", ["Nowhere"], OcrTemplatePlacement.SameLine, OcrTemplateFormat.Code)];
        var store = new HistoryStore(Path.Combine(root, "field-export"));
        var invoice = DrawText(620, 170, drawing =>
        {
            DrawLine(drawing, InvoiceTemplate.Labels[0] + " INV-2026/014", 20, 15);
            DrawLine(drawing, "Email: billing@example.com", 20, 60);
            DrawLine(drawing, "Total: EUR 124.50", 20, 105);
        });
        var item = store.Put(store.CreateEntryPath(), invoice);
        string text;
        OcrService.ConfigureAutomaticLanguages(["eng"]);
        try { text = store.ReadHistoryTextAsync(item.FilePath, default).GetAwaiter().GetResult(); }
        finally { OcrService.ConfigureAutomaticLanguages(null); }
        var fields = HistoryFieldExport.Find(text, "LV", templates);
        Require(fields.Any(field => field.TemplateName == InvoiceTemplate.Name && field.Value == "INV-2026/014")
            && fields.Any(field => field.Kind == ContactKind.TotalAmount) && fields.Any(field => field.Kind == ContactKind.Email),
            "Saved history text provides template and built-in fields");

        var csv = HistoryFieldExport.ToCsv(
        [
            new("one.png", new DateTime(2026, 11, 24, 9, 5, 0), fields),
            new("=two\".png", new DateTime(2026, 11, 25), [new(ContactKind.Email, "a@example.com"), new(ContactKind.Email, "b@example.com")])
        ], templates, ";");
        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Require(lines.Length == 3 && lines[0].StartsWith($"File;Date;{InvoiceTemplate.Name};\"Missing; field\";Total;", StringComparison.Ordinal)
            && !lines[0].Contains("IBAN", StringComparison.Ordinal),
            "CSV keeps every template column and skips built-in columns without values");
        Require(lines[1].StartsWith("one.png;2026-11-24 09:05;INV-2026/014;;", StringComparison.Ordinal)
            && lines[2].StartsWith("\"'=two\"\".png\";2026-11-25 00:00;;;", StringComparison.Ordinal)
            && lines[2].Contains("\"a@example.com; b@example.com\"", StringComparison.Ordinal),
            "CSV escapes separators, quotes and formulas and joins repeated values");
        Require(HistoryFieldExport.IsCsv("C:\\a\\fields.CSV") && !HistoryFieldExport.IsCsv("fields.csv.bat") && !HistoryFieldExport.IsCsv("fields"),
            "Only a CSV file opens after export");
    }

    private static void ImageFilesOpenWithOrientation(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "open-files")).FullName;
        var picture = DrawText(40, 20, drawing => drawing.DrawRectangle(Brushes.Red, null, new Rect(0, 0, 10, 20)));
        var png = Path.Combine(folder, "picture.PNG");
        HistoryStore.WritePng(png, picture);
        var opened = ImageFile.Open(png);
        Require(opened is { IsFrozen: true, PixelWidth: 40, PixelHeight: 20 } && ImageFile.IsSupported(png), "A PNG opens from disk");

        var jpeg = Path.Combine(folder, "phone.jpg");
        var metadata = new BitmapMetadata("jpg");
        metadata.SetQuery("System.Photo.Orientation", (ushort)6);
        var encoder = new JpegBitmapEncoder { QualityLevel = 100 };
        encoder.Frames.Add(BitmapFrame.Create(picture, null, metadata, null));
        using (var stream = File.Create(jpeg))
            encoder.Save(stream);
        var rotated = ImageFile.Open(jpeg);
        var pixel = new byte[4];
        rotated.CopyPixels(new Int32Rect(10, 2, 1, 1), pixel, 4, 0);
        Require(rotated is { PixelWidth: 20, PixelHeight: 40 } && pixel[2] > 200 && pixel[1] < 60,
            "A photo taken in portrait opens the right way up");

        var broken = Path.Combine(folder, "broken.png");
        File.WriteAllText(broken, "not an image");
        RequireThrows<UserFacingException>(() => ImageFile.Open(broken), "A damaged image is reported without opening the editor");
        Require(!ImageFile.IsSupported("notes.txt") && !ImageFile.IsSupported("noextension") && ImageFile.IsSupported("a.webp"),
            "Only image files are accepted");
    }

    private static void ToolbarCoversChosenFields()
    {
        var email = new RecognizedContact(ContactKind.Email, "a@example.com") { Regions = [new Rect(1, 1, 5, 5)] };
        var iban = new RecognizedContact(ContactKind.Iban, "LV80") { Regions = [new Rect(1, 10, 5, 5)] };
        var number = new RecognizedContact(ContactKind.Template, "INV-1") { Regions = [new Rect(1, 20, 5, 5)], TemplateName = "Invoice number" };
        var groups = RedactionGroup.From([email, email with { Value = "b@example.com", Regions = [new Rect(9, 1, 5, 5)] }, iban, number,
            new RecognizedContact(ContactKind.Link, "https://example.com")]);
        Require(groups.Length == 3 && groups[0].Regions.Length == 2 && groups.Select(group => group.SelectedByDefault).SequenceEqual([true, false, false]),
            "Only contact details are chosen for covering by default");

        var toolbar = new SelectionToolbar();
        try
        {
            IReadOnlyList<RedactionGroup>? covered = null;
            toolbar.RedactRequested += chosen => covered = chosen;
            toolbar.ShowFields(groups);
            var root = (DependencyObject)toolbar.Content;
            var choices = LogicalDescendants(root).OfType<CheckBox>().ToArray();
            var apply = LogicalDescendants(root).OfType<Button>().Single(button => Equals(button.Content, UiText.Get("OcrRedactSelected")));
            Require(choices.Length == 3 && choices[0].IsChecked == true && choices[2].IsChecked == false && apply.IsEnabled,
                "The capture toolbar lists fields, including templates");
            choices[0].IsChecked = false;
            choices[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(!apply.IsEnabled, "Nothing is covered until a field is chosen");
            choices[2].IsChecked = true;
            choices[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(covered?.Single().TemplateName == "Invoice number", "The toolbar covers only the chosen fields");
            toolbar.ClearFields();
            Require(!LogicalDescendants(root).OfType<CheckBox>().Any(), "Moving the frame discards fields found at its old position");
        }
        finally
        {
            toolbar.Close();
        }
    }

    private static void NewShortcutsDoNotReplaceAssignedOnes(string root)
    {
        var store = new HistoryStore(Path.Combine(root, "shortcuts"));
        var taken = new TrayShortcut(Key.D6, ModifierKeys.Control | ModifierKeys.Shift);
        store.SavePreferences(new Preferences(Hotkeys: false, Language: "en", WorkspaceShortcut: taken));
        var window = new MainWindow(store, IntPtr.Zero);
        try
        {
            var gesture = typeof(MainWindow).GetMethod("CaptureGesture", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var workspace = typeof(MainWindow).GetProperty("WorkspaceGesture", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var text = (TrayShortcut)gesture.Invoke(window, [8106])!;
            var repeat = (TrayShortcut)gesture.Invoke(window, [8107])!;
            Require(Equals(workspace.GetValue(window), taken) && text != taken && text.IsUsable,
                "A new capture shortcut leaves an assigned shortcut alone");
            Require(repeat == new TrayShortcut(Key.D7, ModifierKeys.Control | ModifierKeys.Shift), "A free default shortcut is used as is");
        }
        finally
        {
            window.Close();
        }
    }

    private const int QrScale = 4;

    private static ZXing.Common.BitMatrix QrMatrix(string value) => new QRCodeWriter().encode(value, BarcodeFormat.QR_CODE, 0, 0,
        new Dictionary<EncodeHintType, object> { [EncodeHintType.MARGIN] = 0 });

    private static BitmapSource DrawQr(string value, bool dark, string label = "")
    {
        var matrix = QrMatrix(value);
        return DrawText(360, 240, drawing =>
        {
            drawing.DrawRectangle(dark ? Brushes.Black : Brushes.White, null, new Rect(0, 0, 360, 240));
            DrawLine(drawing, label, 60, 12);
            for (var y = 0; y < matrix.Height; y++)
                for (var x = 0; x < matrix.Width; x++)
                    if (matrix[x, y])
                        drawing.DrawRectangle(dark ? Brushes.White : Brushes.Black, null, new Rect(124 + x * QrScale, 64 + y * QrScale, QrScale, QrScale));
        });
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in LogicalDescendants(child))
                yield return descendant;
        }
    }
}
