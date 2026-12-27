using System.Drawing;
using System.Windows.Threading;
using ClipRay.App.Diagnostics;
using ClipRay.App.Overlay;
using ClipRay.App.Settings;

namespace ClipRay.App.Capture;

/// <summary>
/// An independent lifetime from WM_HOTKEY to the editor's first usable frame.
/// The shortcut dispatcher owns the GDI handles and the preview. Only the
/// read-only pixel lease and gesture result cross to the application dispatcher.
/// </summary>
internal sealed class RegionCaptureStart
{
    private readonly Dispatcher _owner = Dispatcher.CurrentDispatcher;
    private readonly Dispatcher _editor;
    private readonly AppSettings _settings;
    private readonly Action<RegionCaptureStart> _open;
    private readonly Action<RegionCaptureStart, bool> _cancel;
    private RegionFrameBuffer? _buffer;
    private RegionPreviewWindow? _preview;
    private CapturedFrame? _frame;
    private Action<RegionHandoff?>? _transfer;
    private int _cancelled;
    private bool _sent;
    private bool _retried;
    // Assigned and cleared only by the application dispatcher.
    internal SelectionOverlayWindow? Editor { get; set; }

    internal RegionCaptureTiming? Timing { get; }
    internal WindowSnapService? Windows { get; private set; }
    internal bool IsCancelled => Volatile.Read(ref _cancelled) != 0;
    internal bool HasPreview { get; private set; }
    internal nint PreviewHandle => _preview?.Handle ?? 0;
    internal RegionHandoff? PreviewState => Volatile.Read(ref _preview)?.Gesture.Peek();

    internal RegionCaptureStart(Dispatcher editor, AppSettings settings, RegionCaptureTiming? timing,
        Action<RegionCaptureStart> open, Action<RegionCaptureStart, bool> cancel)
    {
        _editor = editor;
        _settings = settings;
        Timing = timing;
        _open = open;
        _cancel = cancel;
    }

    internal void Freeze(Func<RegionFrameBuffer> capture, Func<CapturedFrame> fallback,
        IWindowCandidateSource? windows = null, IUiElementCandidateSource? controls = null,
        Point? initial = null, bool? control = null)
    {
        _owner.VerifyAccess();
        _owner.ShutdownStarted += OnOwnerShutdown;
        try
        {
            try { _buffer = capture(); }
            catch
            {
                // No frame was acquired. Only this branch may capture the desktop again.
                _frame = fallback();
            }
            Timing?.Captured(_buffer?.WasPrepared == true);
            if (IsCancelled) { Cleanup(); return; }
            if (_buffer is { } snapshot)
            {
                var r = snapshot.Bounds;
                try
                {
                    Windows = new WindowSnapService(new(r.X, r.Y, r.Width, r.Height), windows, controls);
                    Timing?.WindowsEnumerated();
                    if (IsCancelled) { Cleanup(); return; }
                    _preview = new(snapshot, Windows, _settings, () => Stop(false), TryHandoff, Timing);
                    _preview.Present(initial, control);
                    Timing?.PreviewPainted();
                    HasPreview = true;
                }
                catch
                {
                    _preview?.Dispose();
                    _preview = null;
                }
                if (IsCancelled) { Cleanup(); return; }
                _frame = snapshot.ReadFrame();
            }
            Timing?.FrameAvailable();
            // The editor can start even if the previous window takes time to yield focus.
            PostToEditor();
            if (!IsCancelled && _preview is not null)
            {
                try { _preview.ActivatePicker(); }
                catch (Exception) { /* The editor can still use the saved frame. */ }
                Timing?.InputReady();
            }
        }
        catch { Stop(true); }
    }

    private void PostToEditor()
    {
        if (IsCancelled || _editor.HasShutdownStarted) { Stop(false); return; }
        var operation = _editor.InvokeAsync(() => _open(this), DispatcherPriority.Send);
        operation.Aborted += (_, _) => Cancel();
        if (operation.Status == DispatcherOperationStatus.Aborted) Cancel();
    }

    internal bool RetryEditor()
    {
        _editor.VerifyAccess();
        if (_retried || IsCancelled || _owner.HasShutdownStarted || Volatile.Read(ref _buffer) is null) return false;
        _retried = true;
        Timing?.Retry();
        // A failed editor is replaceable. Never recapture a now different desktop.
        _owner.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            if (IsCancelled) return;
            try
            {
                _frame = _buffer!.ReadFrame();
                PostToEditor();
            }
            catch { Stop(true); }
        }));
        return true;
    }

    internal CapturedFrame? TakeFrame() => Interlocked.Exchange(ref _frame, null);

    internal void EditorReady(Action<RegionHandoff?> complete)
    {
        if (IsCancelled || _owner.HasShutdownStarted) return;
        _owner.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (IsCancelled || _sent) return;
            _transfer = complete;
            TryHandoff();
        }));
    }

    private void TryHandoff()
    {
        if (_transfer is not { } transfer || _preview?.Gesture.Pressed == true || _sent || IsCancelled) return;
        _sent = true;
        var gesture = _preview?.Gesture;
        _editor.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            if (IsCancelled) return;
            RegionHandoff? input = null;
            if (gesture is not null)
            {
                if (!gesture.TryTransfer(out var latest))
                {
                    // A new drag started while the editor was busy. Keep the picker
                    // and its mouse capture alive until release, then try again.
                    _owner.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                    {
                        _sent = false;
                        TryHandoff();
                    }));
                    return;
                }
                input = latest;
            }
            try { transfer(input); }
            finally
            {
                // Never uncover the live desktop while waiting for the UI dispatcher.
                if (!_owner.HasShutdownStarted) _owner.BeginInvoke(DispatcherPriority.Send, new Action(Cleanup));
            }
        }));
    }

    internal void Cancel()
    {
        if (Interlocked.Exchange(ref _cancelled, 1) != 0) return;
        if (_owner.CheckAccess()) Cleanup();
        else if (!_owner.HasShutdownStarted) _owner.BeginInvoke(DispatcherPriority.Send, new Action(Cleanup));
    }

    private void Stop(bool failed)
    {
        var first = Interlocked.Exchange(ref _cancelled, 1) == 0;
        Cleanup();
        if (!first) return;
        Timing?.Finish(failed ? RegionLaunchOutcome.CaptureFailed : RegionLaunchOutcome.Cancelled);
        if (!_editor.HasShutdownStarted)
            _editor.BeginInvoke(DispatcherPriority.Send, new Action(() => _cancel(this, failed)));
    }

    private void OnOwnerShutdown(object? sender, EventArgs args) => Stop(false);

    private void Cleanup()
    {
        _owner.VerifyAccess();
        _owner.ShutdownStarted -= OnOwnerShutdown;
        _transfer = null;
        _preview?.Dispose();
        _preview = null;
        _buffer?.Dispose();
        _buffer = null;
        TakeFrame()?.Dispose();
    }
}
