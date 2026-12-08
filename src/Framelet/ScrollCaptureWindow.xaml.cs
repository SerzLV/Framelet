using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace Framelet;

internal partial class ScrollCaptureWindow : Window
{
    private readonly Drawing.Rectangle _selection;
    private readonly ScrollStitcher _stitcher;
    private readonly ScrollWheelTarget _scrollTarget;
    private readonly FrameworkElement[] _tooltipOwners;
    private readonly string _scrollInstructions;
    private readonly TaskCompletionSource<BitmapSource?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _autoScrolling;
    private bool _stopAutoScroll;
    private const int StopAutoScrollHotkeyId = 0x5C01;
    private HwndSource? _escapeSource;
    private bool _awaitingFrameModeChoice;
    private bool _atLimit;
    private bool _canAddTail;
    private bool _tailAdded;
    private int? _documentBottom;
    private bool _capturing;
    private bool _closed;
    private bool _movingPanel;
    private bool _positionedByUser;
    private int _panelMoveCount;
    private bool CaptureWholeFrames => WholeFrames.IsChecked == true;

    internal ScrollCaptureWindow(ScreenSnapshot selection, ScrollStitcher stitcher, ScrollWheelTarget scrollTarget, string? shortcut)
    {
        _selection = selection.Bounds;
        _stitcher = stitcher;
        _scrollTarget = scrollTarget;
        InitializeComponent();
        _tooltipOwners = [CancelButton, FramePreview, WholeFrames, AutoScrollButton];
        LastFrame.Source = selection.Image;
        CaptureProgress.Text = UiText.Format("ScrollFrameCount", _stitcher.FrameCount, _stitcher.Height);
        _scrollInstructions = shortcut is null ? UiText.Get("ScrollAddInstruction") : UiText.Format("ScrollAddWithShortcut", shortcut);
        CaptureInstructions.Text = _scrollInstructions;
        Closed += (_, _) =>
        {
            _closed = true;
            _result.TrySetResult(null);
        };
    }

    internal async Task<BitmapSource?> RunAsync()
    {
        try
        {
            Show();
            MoveOutsideSelection();
            return await _result.Task;
        }
        finally
        {
            if (!_closed)
                Close();
        }
    }

    private async void AddFrame_Click(object sender, RoutedEventArgs e) => await CaptureNextFrameAsync();

    private void WholeFrames_Click(object sender, RoutedEventArgs e) => UpdateFrameModeInstructions();

    private void UpdateFrameModeInstructions()
    {
        CaptureInstructions.Text = CaptureWholeFrames ? UiText.Get("ScrollWholeFramesTip") : _scrollInstructions;
        _canAddTail = false;
        _documentBottom = null;
        UpdateActions();
    }

    internal async Task CaptureNextFrameAsync()
    {
        if (_autoScrolling)
        {
            _stopAutoScroll = true;
            return;
        }

        if (!_capturing && !_closed && !_atLimit && !_tailAdded && !_awaitingFrameModeChoice)
            await CaptureFrameAsync(automatic: false);
    }

    private async void AutoScroll_Click(object sender, RoutedEventArgs e) => await StartAutoScrollAsync();

    private async Task StartAutoScrollAsync()
    {
        if (_autoScrolling)
        {
            _stopAutoScroll = true;
            return;
        }
        if (_capturing || _closed || _atLimit || _tailAdded || _awaitingFrameModeChoice)
            return;

        _autoScrolling = true;
        _stopAutoScroll = false;
        CatchEscape(true);
        _canAddTail = false;
        _documentBottom = null;
        UpdateActions();
        CaptureStatus.Text = UiText.Get(CaptureWholeFrames ? "ScrollAutoFramesRunning" : "ScrollAutoRunning");
        try
        {
            if (!_scrollTarget.TryActivate())
            {
                CaptureStatus.Text = UiText.Get("ScrollAutoWindow");
                return;
            }

            // Allow focus to move from the capture controls to the selected window.
            await Task.Delay(120);
            const int endConfirmationAttempts = 3;
            const int maximumUnchangedAttempts = 5;
            var unchangedAttempts = 0;
            while (!_closed && !_stopAutoScroll)
            {
                await WaitForPanelInteractionAsync();
                if (_closed || _stopAutoScroll)
                    break;
                if (!await ScrollNextAsync(unchangedAttempts))
                {
                    if (!_closed)
                        CaptureStatus.Text = UiText.Get(_stopAutoScroll ? "ScrollAutoPaused" : "ScrollAutoWindow");
                    return;
                }
                var result = await CaptureFrameAsync(automatic: true);
                if (result is ScrollFrameResult.Added or ScrollFrameResult.FramePending)
                {
                    unchangedAttempts = 0;
                }
                else if (result == ScrollFrameResult.ScrollSuggested)
                {
                    return;
                }
                else if (result == ScrollFrameResult.Unchanged && !_closed && !_stopAutoScroll)
                {
                    // Try other points if a nested control or a delayed render consumed the wheel event.
                    unchangedAttempts++;
                    if (CaptureWholeFrames && unchangedAttempts >= endConfirmationAttempts)
                    {
                        CaptureStatus.Text = UiText.Get("ScrollAutoFramesStopped");
                        return;
                    }
                    if (!CaptureWholeFrames && (unchangedAttempts == endConfirmationAttempts || unchangedAttempts == maximumUnchangedAttempts)
                        && await FinishAutoScrollAsync(allowRetry: unchangedAttempts < maximumUnchangedAttempts))
                    {
                        return;
                    }
                }
                else
                {
                    if (!_closed && _stopAutoScroll && result is not ScrollFrameResult.Limit)
                        CaptureStatus.Text = UiText.Get("ScrollAutoPaused");
                    return;
                }

                if (!_stopAutoScroll && !_closed)
                    await Task.Delay(150);
            }
            if (!_closed)
                CaptureStatus.Text = UiText.Get("ScrollAutoPaused");
        }
        catch (Exception ex)
        {
            _result.TrySetException(ex);
        }
        finally
        {
            if (!_closed && !_awaitingFrameModeChoice && _stitcher.HasPendingFrames)
            {
                try
                {
                    await CommitPendingFramesAsync(wholeFrame: true);
                }
                catch (Exception ex)
                {
                    _result.TrySetException(ex);
                }
            }
            _autoScrolling = false;
            CatchEscape(false);
            if (!_closed)
            {
                UpdateActions();
                if (_canAddTail || _awaitingFrameModeChoice)
                {
                    UpdateLayout();
                    MoveOutsideSelection();
                }
            }
        }
    }

    private async void SwitchToScrolling_Click(object sender, RoutedEventArgs e) => await ChooseFrameModeAsync(wholeFrame: false);
    private async void KeepWholeFrames_Click(object sender, RoutedEventArgs e) => await ChooseFrameModeAsync(wholeFrame: true);

    private async Task ChooseFrameModeAsync(bool wholeFrame)
    {
        if (_closed || _capturing || _autoScrolling || !_awaitingFrameModeChoice)
            return;

        _capturing = true;
        UpdateActions();
        ScrollFrameResult result;
        try
        {
            WholeFrames.IsChecked = wholeFrame;
            UpdateFrameModeInstructions();
            result = await CommitPendingFramesAsync(wholeFrame);
            _awaitingFrameModeChoice = false;
            if (!_closed && result == ScrollFrameResult.NoOverlap)
                CaptureStatus.Text = UiText.Get("ScrollNoOverlap");
        }
        catch (Exception ex)
        {
            _result.TrySetException(ex);
            return;
        }
        finally
        {
            _capturing = false;
            if (!_closed)
                UpdateActions();
        }

        if (!_closed && result == ScrollFrameResult.Added)
        {
            UpdateLayout();
            MoveOutsideSelection();
            await StartAutoScrollAsync();
        }
    }

    private async Task<ScrollFrameResult> CommitPendingFramesAsync(bool wholeFrame)
    {
        var (result, lastAdded) = await Task.Run(() => _stitcher.ResolvePendingFrames(wholeFrame));
        if (!_closed)
        {
            if (lastAdded is not null)
                LastFrame.Source = lastAdded;
            UpdateCaptureProgress();
            if (result == ScrollFrameResult.Limit)
            {
                _atLimit = true;
                CaptureStatus.Text = UiText.Get("ScrollLimit");
            }
        }
        return result;
    }

    private async Task<bool> ScrollNextAsync(int pointOffset)
    {
        if (CaptureWholeFrames)
            return _scrollTarget.TryPressDown();

        if (await _scrollTarget.TryScrollDownAsync(pointOffset))
            return true;
        if (_closed || _stopAutoScroll || !_scrollTarget.IsForeground || !PanelIntersects(_selection))
            return false;

        return await WithoutPanelAsync(
            () => _stopAutoScroll ? Task.FromResult(false) : _scrollTarget.TryScrollDownAsync(pointOffset),
            canceled: false);
    }

    private async Task<bool> FinishAutoScrollAsync(bool allowRetry)
    {
        await WaitForPanelInteractionAsync();
        var end = PanelIntersects(_selection)
            ? await WithoutPanelAsync(() => _scrollTarget.GetDocumentEndAsync(_selection), canceled: null)
            : await _scrollTarget.GetDocumentEndAsync(_selection);
        await WaitForPanelInteractionAsync();
        if (_closed)
            return true;
        if (_stopAutoScroll)
        {
            CaptureStatus.Text = UiText.Get("ScrollAutoPaused");
            return true;
        }
        if (!_scrollTarget.IsForeground)
        {
            CaptureStatus.Text = UiText.Get("ScrollAutoWindow");
            return true;
        }
        if (end is { AtEnd: false })
        {
            if (allowRetry)
                return false;
            CaptureStatus.Text = UiText.Get("ScrollAutoStalled");
            return true;
        }

        _documentBottom = end?.Bottom;
        var bottom = _documentBottom ?? _scrollTarget.GetVisibleBottom(_selection);
        _canAddTail = bottom - _selection.Bottom >= 3;
        if (end.HasValue && _canAddTail)
        {
            var bounds = Drawing.Rectangle.FromLTRB(_selection.Left, _selection.Top, _selection.Right, bottom);
            var frame = await CaptureUnobstructedAsync(bounds);
            if (_closed)
                return true;
            if (frame is not null && !_stopAutoScroll && _scrollTarget.IsForeground)
            {
                var result = await Task.Run(() => _stitcher.TrySetTail(frame));
                if (_closed)
                    return true;
                if (result == ScrollFrameResult.Added)
                {
                    SetTailAdded("ScrollTailAutoAdded");
                    return true;
                }
            }
        }

        CaptureStatus.Text = UiText.Get(_stopAutoScroll ? "ScrollAutoPaused" : _canAddTail ? "ScrollAutoEndWithTail" : "ScrollAutoEnd");
        return true;
    }

    private async void AddTail_Click(object sender, RoutedEventArgs e)
    {
        if (!_canAddTail || _autoScrolling || _capturing || _closed)
            return;

        _capturing = true;
        UpdateActions();
        try
        {
            if (!_scrollTarget.TryActivate())
            {
                CaptureStatus.Text = UiText.Get("ScrollAutoWindow");
                return;
            }

            Hide();
            await Task.Delay(90);
            if (_closed)
                return;
            if (!_scrollTarget.IsForeground)
            {
                CaptureStatus.Text = UiText.Get("ScrollAutoWindow");
                return;
            }

            var bottom = Math.Min(_documentBottom ?? int.MaxValue, _scrollTarget.GetVisibleBottom(_selection));
            var height = bottom - _selection.Bottom;
            if (height < 3)
            {
                _canAddTail = false;
                CaptureStatus.Text = UiText.Get("ScrollTailUnavailable");
                return;
            }

            var screen = Displays.FromRectangle(_selection).Bounds;
            Native.DwmFlush();
            var image = await Task.Run(() => CaptureService.Capture(screen));
            if (_closed)
                return;

            var extension = new Int32Rect(_selection.X - screen.X, _selection.Bottom - screen.Y, _selection.Width, height);
            var selection = await SelectTailAsync(new ScreenSnapshot(screen, image), extension);
            if (_closed || selection is not { } strip)
                return;

            var region = new Int32Rect(strip.X, _selection.Y - screen.Y, strip.Width, _selection.Height + strip.Height);
            var result = await Task.Run(() => _stitcher.TrySetTail(CaptureService.Crop(image, region)));
            if (_closed)
                return;
            if (result == ScrollFrameResult.Added)
            {
                SetTailAdded("ScrollTailAdded");
                return;
            }
            CaptureStatus.Text = UiText.Get(result == ScrollFrameResult.Limit ? "ScrollTailLimit" : "ScrollTailChanged");
        }
        catch (Exception ex)
        {
            _result.TrySetException(ex);
        }
        finally
        {
            _capturing = false;
            if (!_closed)
            {
                UpdateActions();
                if (!IsVisible)
                    Show();
                UpdateLayout();
                MoveOutsideSelection();
            }
        }
    }

    private void SetTailAdded(string status)
    {
        _tailAdded = true;
        CaptureProgress.Text = UiText.Format("ScrollFrameCount", _stitcher.FrameCount, _stitcher.Height);
        CaptureStatus.Text = UiText.Get(status);
    }

    private static async Task<Int32Rect?> SelectTailAsync(ScreenSnapshot snapshot, Int32Rect extension)
    {
        var pending = new TaskCompletionSource<Int32Rect?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlay = new SelectionWindow(snapshot, "ScrollTailPrompt",
            region => pending.TrySetResult(region), () => pending.TrySetResult(null), extension);
        var closed = false;
        overlay.Closed += (_, _) =>
        {
            closed = true;
            pending.TrySetResult(null);
        };
        try
        {
            overlay.Show();
            return await pending.Task;
        }
        finally
        {
            if (!closed)
                overlay.Close();
        }
    }

    private async Task<ScrollFrameResult?> CaptureFrameAsync(bool automatic)
    {
        _capturing = true;
        UpdateActions();
        try
        {
            if (!automatic)
                CaptureStatus.Text = UiText.Get("ScrollAligning");
            var attempt = await TryCaptureFrameAsync(automatic ? (CaptureWholeFrames ? 450 : 300) : 200, automatic);
            var retries = automatic ? 2 : 1;
            for (var retry = 0; retry < retries && !_closed && (!automatic || !_stopAutoScroll)
                && attempt?.Result is (ScrollFrameResult.NoOverlap or ScrollFrameResult.Unchanged); retry++)
            {
                attempt = await TryCaptureFrameAsync(retry == 0 ? 220 : 420, automatic);
            }
            if (_closed || attempt is not { } capture)
                return null;

            var (frame, result) = capture;
            if (result == ScrollFrameResult.Added)
                LastFrame.Source = frame;
            UpdateCaptureProgress();
            if (result == ScrollFrameResult.ScrollSuggested)
                _awaitingFrameModeChoice = true;
            var runningStatus = CaptureWholeFrames ? "ScrollAutoFramesRunning" : "ScrollAutoRunning";
            var status = result switch
            {
                ScrollFrameResult.Added => automatic ? runningStatus : "ScrollFrameAdded",
                ScrollFrameResult.FramePending => runningStatus,
                ScrollFrameResult.ScrollSuggested => "ScrollSuggestContinuous",
                ScrollFrameResult.Unchanged => automatic ? runningStatus : CaptureWholeFrames ? "ScrollAutoFramesStopped" : "ScrollNoChange",
                ScrollFrameResult.Limit => "ScrollLimit",
                _ => "ScrollNoOverlap"
            };
            CaptureStatus.Text = UiText.Get(status);
            if (result == ScrollFrameResult.Limit)
                _atLimit = true;
            if (!automatic)
                MoveOutsideSelection();
            return result;
        }
        catch (Exception ex)
        {
            _result.TrySetException(ex);
            return null;
        }
        finally
        {
            _capturing = false;
            if (!_closed)
                UpdateActions();
        }
    }

    private void UpdateCaptureProgress() =>
        CaptureProgress.Text = UiText.Format("ScrollFrameCount", _stitcher.FrameCount, _stitcher.Height);

    private async Task<(BitmapSource Frame, ScrollFrameResult Result)?> TryCaptureFrameAsync(int settleMilliseconds, bool automatic)
    {
        await Task.Delay(settleMilliseconds);
        if (automatic)
            await WaitForPanelInteractionAsync();
        if (_closed)
            return null;

        UpdateLayout();
        var handle = new WindowInteropHelper(this).Handle;
        if (automatic && !_scrollTarget.IsForeground && !(_stopAutoScroll && Native.GetForegroundWindow() == handle))
        {
            CaptureStatus.Text = UiText.Get("ScrollAutoWindow");
            return null;
        }

        var frame = await CaptureUnobstructedAsync(_selection);
        var wholeFrame = CaptureWholeFrames;
        return frame is null ? null : (frame, await Task.Run(() => automatic && wholeFrame
            ? _stitcher.TryAppendAutoFrame(frame) : _stitcher.TryAppend(frame, wholeFrame)));
    }

    private async Task<BitmapSource?> CaptureUnobstructedAsync(Drawing.Rectangle bounds)
    {
        while (!_closed)
        {
            await WaitForPanelInteractionAsync();
            if (_closed)
                break;

            var moveCount = _panelMoveCount;
            var frame = PanelIntersects(bounds)
                ? await WithoutPanelAsync(CaptureAsync, canceled: null)
                : await CaptureAsync();
            if (moveCount == _panelMoveCount)
                return frame;
        }
        return null;

        async Task<BitmapSource?> CaptureAsync()
        {
            Native.DwmFlush();
            return await Task.Run(() => CaptureService.Capture(bounds));
        }
    }

    private bool PanelIntersects(Drawing.Rectangle bounds)
    {
        var handle = new WindowInteropHelper(this).Handle;
        return !Native.GetWindowRect(handle, out var panel) ||
            bounds.IntersectsWith(Drawing.Rectangle.FromLTRB(panel.Left, panel.Top, panel.Right, panel.Bottom));
    }

    private async Task<T> WithoutPanelAsync<T>(Func<Task<T>> action, T canceled)
    {
        if (_closed)
            return canceled;
        Hide();
        try
        {
            await Task.Delay(50);
            return _closed ? canceled : await action();
        }
        finally
        {
            if (!_closed)
                Show();
        }
    }

    private async Task WaitForPanelInteractionAsync()
    {
        while (!_closed && (_movingPanel || (!_stopAutoScroll && IsActive && Mouse.LeftButton == MouseButtonState.Pressed)))
            await Task.Delay(40);
    }

    private void DragHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;

        e.Handled = true;
        var handle = new WindowInteropHelper(this).Handle;
        var haveStart = Native.GetWindowRect(handle, out var start);
        _movingPanel = true;
        _panelMoveCount++;
        UpdateToolTips();
        try
        {
            DragMove();
        }
        finally
        {
            _movingPanel = false;
            if (!_closed)
            {
                if (haveStart && Native.GetWindowRect(handle, out var end)
                    && (start.Left != end.Left || start.Top != end.Top))
                    _positionedByUser = true;
                if (_autoScrolling && !_stopAutoScroll && IsActive)
                    _scrollTarget.TryActivate();
                UpdateToolTips();
            }
        }
    }

    private void UpdateToolTips()
    {
        var enabled = !_capturing && !_autoScrolling && !_movingPanel;
        foreach (var owner in _tooltipOwners)
        {
            ToolTipService.SetIsEnabled(owner, enabled);
            if (!enabled && owner.ToolTip is ToolTip { IsOpen: true } tooltip)
                tooltip.IsOpen = false;
        }
    }

    private void UpdateActions()
    {
        var ready = !_capturing && !_autoScrolling && !_awaitingFrameModeChoice;
        AddFrame.IsEnabled = ready && !_atLimit && !_tailAdded;
        FinishButton.IsEnabled = ready;
        AutoScrollButton.IsEnabled = !_awaitingFrameModeChoice && (_autoScrolling || (ready && !_atLimit && !_tailAdded));
        WholeFrames.IsEnabled = ready && _stitcher.FrameCount == 1;
        FrameModeDecision.Visibility = _awaitingFrameModeChoice ? Visibility.Visible : Visibility.Collapsed;
        FrameModeDecision.IsEnabled = !_capturing && !_autoScrolling;
        CaptureCommands.Visibility = _awaitingFrameModeChoice ? Visibility.Collapsed : Visibility.Visible;
        CaptureInstructions.Visibility = _canAddTail || _awaitingFrameModeChoice ? Visibility.Collapsed : Visibility.Visible;
        TailButton.Visibility = _canAddTail ? Visibility.Visible : Visibility.Collapsed;
        TailButton.IsEnabled = !_capturing && !_autoScrolling && !_atLimit;
        TailButton.SetResourceReference(ContentControl.ContentProperty, UiText.Key(_tailAdded ? "ScrollTailAdjust" : "ScrollTailAdd"));
        AutoScrollButton.SetResourceReference(ContentControl.ContentProperty,
            UiText.Key(_autoScrolling ? "ScrollAutoStop" : CaptureWholeFrames ? "ScrollAutoFrames" : "ScrollAuto"));
        UpdateToolTips();
    }

    private async void Finish_Click(object sender, RoutedEventArgs e)
    {
        if (_capturing || _autoScrolling || _awaitingFrameModeChoice)
            return;

        _capturing = true;
        IsEnabled = false;
        try
        {
            _result.TrySetResult(await Task.Run(_stitcher.Finish));
        }
        catch (Exception ex)
        {
            _result.TrySetException(ex);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_autoScrolling)
                _stopAutoScroll = true;
            else
                Close();
        }
    }

    /// <summary>
    /// While auto-scroll runs, the scrolled window has the keyboard. Esc is then taken from every app so that it stops
    /// auto-scroll wherever the focus is.
    /// </summary>
    private void CatchEscape(bool catchKey)
    {
        const uint noRepeat = 0x4000, escape = 0x1B;
        var handle = new WindowInteropHelper(this).Handle;
        if (catchKey && _escapeSource is null && handle != IntPtr.Zero
            && Native.RegisterHotKey(handle, StopAutoScrollHotkeyId, noRepeat, escape))
        {
            _escapeSource = HwndSource.FromHwnd(handle);
            _escapeSource?.AddHook(EscapeMessage);
        }
        else if (!catchKey && _escapeSource is { } source)
        {
            Native.UnregisterHotKey(source.Handle, StopAutoScrollHotkeyId);
            source.RemoveHook(EscapeMessage);
            _escapeSource = null;
        }
    }

    private IntPtr EscapeMessage(IntPtr window, int message, IntPtr id, IntPtr data, ref bool handled)
    {
        if (message == Native.HotkeyMessage && id == StopAutoScrollHotkeyId)
        {
            handled = true;
            _stopAutoScroll = true;
        }
        return IntPtr.Zero;
    }

    private void MoveOutsideSelection()
    {
        if (!_positionedByUser)
            Displays.PlaceOutside(new WindowInteropHelper(this).Handle, _selection);
    }
}
