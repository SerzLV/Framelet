using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Windows;
using Microsoft.Win32;
using Drawing = System.Drawing;

namespace Framelet;

public partial class MainWindow
{
    private Drawing.Rectangle? _lastRegion;
    private CancellationTokenSource? _fieldExport;

    private async Task CaptureTextAsync()
    {
        var wasVisible = IsVisible;
        var wasActive = IsActive;
        RegionCapture? capture;
        CaptureNotice.Dismiss();
        Hide();
        try
        {
            await Task.Delay(65);
            Native.DwmFlush();
            capture = await SelectRegionAsync(CaptureMode.Text);
        }
        finally
        {
            RestoreWorkspace(wasVisible, wasActive);
        }
        if (capture is null)
        {
            Report(UiText.Get("CaptureCanceled"));
            return;
        }

        var image = capture.Snapshot.Image;
        var bounds = capture.Snapshot.Bounds;
        RecordCapture(image, bounds.Location);
        CaptureNotice.Show(UiText.Get("OcrWorking"), bounds, keep: true);
        string message;
        var failed = false;
        try
        {
            var result = await OcrService.RecognizeAsync(image, OcrService.AutomaticMode, CancellationToken.None);
            var text = result.TextOrCodes;
            if (text.Length > 0)
                await AccessClipboardAsync(() => Clipboard.SetText(text));
            message = UiText.Get(text.Length > 0 ? "OcrTextCopied" : "OcrNoText");
        }
        catch (Exception error)
        {
            Trace.WriteLine(error);
            failed = true;
            message = UiText.Get(error switch
            {
                UserFacingException known => known.ResourceKey,
                System.Runtime.InteropServices.ExternalException => "WindowsOperationFailure",
                _ when error.GetBaseException() is DllNotFoundException => "OcrNativeFailure",
                _ => "OcrFailure"
            });
        }
        try
        {
            await RememberClipboardCaptureAsync(image);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The text is already on the clipboard, so only the saved screenshot is missing.
            Trace.WriteLine(error);
            failed = true;
            message = $"{message}. {UiText.Get("HistoryWriteFailure")}";
        }
        CaptureNotice.Show(message, bounds);
        Report(message, failed);
    }

    private void OpenQrLink(Uri link)
    {
        try
        {
            Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true });
            Report(UiText.Format("QrOpened", QrCodeLink.Site(link)));
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Trace.WriteLine(error);
            var message = UiText.Get("QrOpenFailure");
            CaptureNotice.Show(message);
            Report(message, true);
        }
    }

    private void OpenQrCode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RecognizedContact { Kind: ContactKind.QrCode } code })
            AskToOpenQr([code.Value]);
    }

    private async void ReadQrCode_Click(object sender, RoutedEventArgs e)
    {
        string[] values = [];
        await RunOperation(async () =>
        {
            EditorImage.CommitTextInput();
            // Covered areas stay unreadable, as they do for text recognition.
            var image = await EditorImage.ExportForOcrAsync();
            values = (await Task.Run(() => QrCodeReader.Find(image))).Select(code => code.Value).ToArray();
            if (values.Length == 0)
                Report(UiText.Get("QrMissing"), true);
        });
        if (values.Length > 0 && IsVisible)
            AskToOpenQr(values);
    }

    private void AskToOpenQr(IReadOnlyList<string> values)
    {
        if (QrCodeWindow.Ask(this, values, text => AccessClipboardAsync(() => Clipboard.SetText(text))) is { } link)
            OpenQrLink(link);
    }

    private async Task RepeatCaptureAsync()
    {
        var wasVisible = IsVisible;
        var wasActive = IsActive;
        CaptureNotice.Dismiss();
        if (_lastRegion is not { } region)
        {
            ReportRepeatUnavailable();
            return;
        }

        ScreenSnapshot[] screens;
        Hide();
        try
        {
            await Task.Delay(65);
            Native.DwmFlush();
            screens = await Task.Run(CaptureService.CaptureDisplays);
        }
        finally
        {
            RestoreWorkspace(wasVisible, wasActive);
        }
        // A disconnected monitor leaves the saved region without a picture.
        if (!screens.Any(screen => screen.Bounds.IntersectsWith(region)))
        {
            ReportRepeatUnavailable();
            return;
        }

        var image = await Task.Run(() => CaptureService.CropDisplays(screens, region));
        RecordCapture(image, region.Location);
        await CopyImageToClipboardAsync(image);
        CaptureNotice.Show(UiText.Format("RepeatRegionCopied", region.Width, region.Height), region);
        Report(UiText.Get("ImageCopied"));
        await RememberClipboardCaptureAsync(image);
    }

    private void ReportRepeatUnavailable()
    {
        var message = UiText.Get("RepeatRegionMissing");
        CaptureNotice.Show(message);
        Report(message, true);
    }

    private void RestoreWorkspace(bool wasVisible, bool wasActive)
    {
        if (!wasVisible)
            return;
        if (wasActive)
        {
            ShowWorkspace();
            return;
        }
        var showActivated = ShowActivated;
        ShowActivated = false;
        try { Show(); }
        finally { ShowActivated = showActivated; }
    }

    private async void OpenImage_Click(object sender, RoutedEventArgs e) => await ChooseImageAsync();

    private async Task ChooseImageAsync()
    {
        if (_busy)
            return;
        var dialog = new OpenFileDialog { Filter = $"{UiText.Get("OpenImageFilter")}|{ImageFile.Extensions}", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true)
            await OpenImageFileAsync(dialog.FileName);
    }

    private Task OpenImageFileAsync(string path) => RunOperation(async () =>
    {
        var saved = _recent.FirstOrDefault(item => !item.IsVideo && string.Equals(item.FilePath, path, StringComparison.OrdinalIgnoreCase));
        var document = saved is null ? new EditorDocument(await Task.Run(() => ImageFile.Open(path)))
            : await Task.Run(() => _history.OpenEditorDocument(saved.FilePath));
        if (!await SaveBeforeLeavingAsync())
            return;
        if (saved is null)
        {
            await OpenCapturedImageAsync(document.Image, "ImageOpened");
            return;
        }
        OpenEditor(document.Image, saved.FilePath, document.Journal);
        Report(UiText.Get("OpenedHistory"));
    });

    private bool CanDropImages => !_busy && _historyConfirmation is null && RenameLayer.Visibility != Visibility.Visible
        && SettingsLayer.Visibility != Visibility.Visible && !IsCropping;

    private static string? DroppedImage(IDataObject data) => data.GetDataPresent(DataFormats.FileDrop)
        && data.GetData(DataFormats.FileDrop) is string[] files ? files.FirstOrDefault(ImageFile.IsSupported) : null;

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = CanDropImages && DroppedImage(e.Data) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (CanDropImages && DroppedImage(e.Data) is { } path)
            await OpenImageFileAsync(path);
    }

    private static bool TryOpenExport(string path)
    {
        // A name typed with another extension could start a program.
        if (!HistoryFieldExport.IsCsv(path))
            return false;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return true;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Trace.WriteLine(error);
            return false;
        }
    }

    private async void ExportSelectedFields_Click(object sender, RoutedEventArgs e) => await ExportSelectedFieldsAsync();

    private async Task ExportSelectedFieldsAsync()
    {
        // Recordings have no recognized fields.
        var items = _filteredHistory.Where(item => !item.IsVideo && _selectedHistoryPaths.Contains(item.FilePath)).ToArray();
        if (_busy || items.Length == 0)
            return;
        var dialog = new SaveFileDialog
        {
            Filter = UiText.Get("CsvFilter"), DefaultExt = ".csv", AddExtension = true,
            FileName = $"Framelet-{DateTime.Now:yyyy-MM-dd_HH-mm}.csv"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        await RunOperation(async () =>
        {
            using var request = new CancellationTokenSource();
            _fieldExport = request;
            HistorySelectionActions.IsEnabled = false;
            try
            {
                var templates = _preferences.OcrTemplates ?? [];
                var region = RegionInfo.CurrentRegion.TwoLetterISORegionName;
                var rows = new List<HistoryFieldExport.Row>();
                var unread = 0;
                for (var index = 0; index < items.Length; index++)
                {
                    Report(UiText.Format("ExportProgress", index + 1, items.Length));
                    var item = items[index];
                    try
                    {
                        var text = await _history.ReadHistoryTextAsync(item.FilePath, request.Token);
                        var fields = await Task.Run(() => HistoryFieldExport.Find(text, region, templates), request.Token);
                        rows.Add(new HistoryFieldExport.Row(item.DisplayName, item.CreatedUtc.ToLocalTime(), fields));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or NotSupportedException)
                    {
                        Trace.WriteLine(error);
                        unread++;
                    }
                }

                request.Token.ThrowIfCancellationRequested();
                var csv = HistoryFieldExport.ToCsv(rows, templates, CultureInfo.CurrentCulture.TextInfo.ListSeparator);
                // Excel needs the byte order mark to read UTF-8.
                try
                {
                    await Task.Run(() => HistoryStore.AtomicWrite(dialog.FileName, stream =>
                    {
                        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                        writer.Write(csv);
                    }));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Trace.WriteLine(error);
                    Report(UiText.Get("ExportWriteFailure"), true);
                    return;
                }
                var name = Path.GetFileName(dialog.FileName);
                if (!TryOpenExport(dialog.FileName))
                    Report(UiText.Format("ExportNotOpened", name), true);
                else
                    Report(unread == 0 ? UiText.Format("ExportDone", rows.Count, name)
                        : UiText.Format("ExportIncomplete", rows.Count, items.Length, name), unread > 0);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                Report(UiText.Get("ExportCanceled"));
            }
            finally
            {
                _fieldExport = null;
                HistorySelectionActions.IsEnabled = true;
            }
        });
    }
}
