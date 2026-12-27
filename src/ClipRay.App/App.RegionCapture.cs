using System.Windows.Threading;
using ClipRay.App.Capture;
using ClipRay.App.Diagnostics;
using ClipRay.App.Overlay;

namespace ClipRay.App;

public partial class App
{
    private RegionCaptureStart? _openingRegion;
    private RegionFrameReserve? _regionFrames;
    private RegionFrameBuffer FreezeRegionFrame() => RegionFrameBuffer.FreezeDesktop(_regionFrames?.Take());
    internal Func<RegionFrameBuffer>? RegionFrameFactory { get; set; }
    internal Func<CapturedFrame>? RegionFrameFallback { get; set; }
    internal IWindowCandidateSource? RegionWindows { get; set; }
    internal IUiElementCandidateSource? RegionElements { get; set; }

    private sealed record ReadyRegion(SelectionOverlayWindow Window, int ReadyAt);
    private ReadyRegion? _readyRegion;

    internal void OnRegionShortcut()
    {
        if (Dispatcher.CheckAccess())
        {
            // An injected host or failure to create a dedicated listener retains
            // the original UI-thread path and the same keyboard contract.
            StartInteractiveCapture(fromHotkey: true);
            return;
        }
        if (Volatile.Read(ref _imageOutputAdmissionClosed) || Dispatcher.HasShutdownStarted) return;
        if (Volatile.Read(ref _openingRegion) is { } inFlight)
        {
            // A repeat queued during startup must not dismiss the first frame.
            inFlight.Timing?.Repeat();
            return;
        }
        var existing = Volatile.Read(ref _overlay);
        if (existing is not null)
        {
            // WM_HOTKEY can already be in the listener's queue when the editor
            // finishes. Such a repeat belongs to startup, never to cancellation.
            if (Volatile.Read(ref _readyRegion) is { } ready && ReferenceEquals(ready.Window, existing) &&
                RegionCaptureTiming.QueuedBefore(ready.ReadyAt, RegionCaptureTiming.CurrentMessageTime)) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                if (ReferenceEquals(existing, _overlay) && Volatile.Read(ref _openingRegion) is null)
                    existing.Close();
            }));
            return;
        }
        if (Volatile.Read(ref _longCaptureCancellation) is not null)
        {
            Dispatcher.BeginInvoke(new Action(() => SetTrayTooltip(AppUi("ClipRay | 长截图正在保存，请稍候",
                "ClipRay | Scrolling capture is being saved"))));
            return;
        }
        if (Volatile.Read(ref _settings) is not { } settings) return;
        var timing = _paths is null ? null : new RegionCaptureTiming(_paths.DiagnosticsRoot, Volatile.Read(ref _captureUiInitialized));
        timing?.Dedicated();
        var start = new RegionCaptureStart(Dispatcher, settings, timing, ShowFrozenRegion, AbortFrozenRegion);
        if (Interlocked.CompareExchange(ref _openingRegion, start, null) is not null) return;
        if (Volatile.Read(ref _imageOutputAdmissionClosed))
        {
            Interlocked.CompareExchange(ref _openingRegion, null, start);
            return;
        }
        start.Freeze(RegionFrameFactory ?? FreezeRegionFrame,
            RegionFrameFallback ?? _captureService.CaptureVirtualDesktop, RegionWindows, RegionElements);
    }

    private void ShowFrozenRegion(RegionCaptureStart start)
    {
        using var guard = EnterImageOutput();
        var frame = start.TakeFrame();
        if (guard is null || frame is null || start.IsCancelled || !ReferenceEquals(start, _openingRegion) || _overlay is not null)
        {
            frame?.Dispose();
            AbortFrozenRegion(start, false);
            return;
        }
        start.Timing?.EditorStarting();
        try { OpenSelectionEditor(frame, OverlayLaunchMode.Capture, start.Timing, start); }
        catch
        {
            var failed = start.Editor;
            start.Editor = null;
            if (failed is not null && ReferenceEquals(failed, _overlay))
            {
                Volatile.Write(ref _overlay, null);
                failed.Close();
            }
            frame.Dispose();
            if (!start.RetryEditor()) AbortFrozenRegion(start, true);
        }
    }

    private void AbortFrozenRegion(RegionCaptureStart start, bool failure)
    {
        start.Cancel();
        if (Interlocked.CompareExchange(ref _openingRegion, null, start) != start) return;
        start.Timing?.Finish(failure ? RegionLaunchOutcome.EditorFailed : RegionLaunchOutcome.Cancelled);
        if (start.Editor is { } editor && ReferenceEquals(editor, _overlay)) editor.Close();
        if (CanDeliverImageOutput) _regionFrames?.Prepare();
        if (failure && CanDeliverImageOutput)
            ShowOutputNotification(AppUi("截图未能启动，请重试。", "Capture could not start. Please retry."));
    }

    private void OpenSelectionEditor(CapturedFrame frame, OverlayLaunchMode launchMode, RegionCaptureTiming? timing,
        RegionCaptureStart? start = null)
    {
        var overlay = new SelectionOverlayWindow(frame, interactionSettings: _settings, launchMode: launchMode,
            windowCandidateSource: start?.Windows, uiElementCandidateSource: RegionElements);
        if (start is not null) start.Editor = overlay;
        Volatile.Write(ref _overlay, overlay);
        _captureUiInitialized = true;
        timing?.Observe(overlay, overlay.SnapPreparationMs, overlay.FrozenImageMs, start is not null);
        overlay.CaptureDeliverySnapshotFactory = () => CreateConfirmedCaptureDeliverySnapshot(overlay);
        overlay.TranslationRequested += HandleOverlayTranslationRequested;
        overlay.LiveTranslationRequested += (_, request) => Dispatcher.BeginInvoke(() => StartLiveTranslationRequest(request));
        overlay.TextExtractionRequested += HandleTextExtractionRequested;
        overlay.LongCaptureRequested += HandleLongCaptureRequested;
        overlay.RecordingRequested += HandleRecordingRequested;
        overlay.Closed += (_, _) =>
        {
            if (start is not null && ReferenceEquals(start.Editor, overlay))
            {
                start.Editor = null;
                start.Cancel();
                if (CanDeliverImageOutput) _regionFrames?.Prepare();
                if (Interlocked.CompareExchange(ref _openingRegion, null, start) == start)
                    timing?.Finish(RegionLaunchOutcome.Closed);
            }
            if (ReferenceEquals(_overlay, overlay))
            {
                _longCaptureCancellation?.Cancel();
                Volatile.Write(ref _readyRegion, null);
                Volatile.Write(ref _overlay, null);
            }
        };
        if (start is not null)
        {
            if (start.HasPreview) overlay.PrepareBehindPreview(start.PreviewState);
            overlay.ContentRendered += FirstFrame;
            void FirstFrame(object? sender, EventArgs e)
            {
                overlay.ContentRendered -= FirstFrame;
                if (!ReferenceEquals(start.Editor, overlay)) return;
                start.EditorReady(input =>
                {
                    if (!ReferenceEquals(start, _openingRegion) || !ReferenceEquals(_overlay, overlay) ||
                        !overlay.IsVisible || !CanDeliverImageOutput) return;
                    try
                    {
                        if (input.HasValue) overlay.AdoptPreview(input.Value);
                        timing?.Finish(input.HasValue ? RegionLaunchOutcome.PreviewAndEditor : RegionLaunchOutcome.EditorFallback);
                        if (ReferenceEquals(_overlay, overlay)) Volatile.Write(ref _readyRegion, new(overlay, RegionCaptureTiming.CurrentTick));
                        Interlocked.CompareExchange(ref _openingRegion, null, start);
                    }
                    catch { AbortFrozenRegion(start, true); }
                });
            }
        }
        overlay.Show();
        if (start?.HasPreview != true) overlay.Activate();
    }
}
