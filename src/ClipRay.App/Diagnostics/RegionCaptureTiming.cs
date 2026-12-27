using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace ClipRay.App.Diagnostics;

// The privacy filter redacts strings. Keep these non-sensitive event codes stable.
internal enum RegionLaunchOutcome
{
    PreviewAndEditor = 1, EditorFallback = 2, Editor = 3, Cancelled = 4, Closed = 5, CaptureFailed = 6, EditorFailed = 7,
}

// Recorded only for the region shortcut. WM_HOTKEY time reflects message
// delivery, not the physical key switch or a remote client's input path.
internal sealed class RegionCaptureTiming
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly uint _queuedMs = ReadQueueDelay();
    private readonly DateTime _utc = DateTime.UtcNow;
    private readonly string _root;
    private readonly bool _initialized;
    private long _captured, _targets, _native, _shown, _preview, _available, _input, _editor, _painted;
    private int _ended, _repeat;
    private bool _dedicated, _retried, _preparedBlank;
    internal void Retry() => _retried = true;
    private double _snapMs, _imageMs;
    private long _prepared;
    private double? Since(long timestamp) => timestamp == 0 ? null : Stopwatch.GetElapsedTime(_start, timestamp).TotalMilliseconds;
    internal void Dedicated() => _dedicated = true;
    internal void WindowsEnumerated() => _targets = Stopwatch.GetTimestamp();
    internal void PreviewCreated() => _native = Stopwatch.GetTimestamp();
    internal void PreviewShown() => _shown = Stopwatch.GetTimestamp();
    internal void InputReady() => _input = Stopwatch.GetTimestamp();
    internal void PreviewPainted() => _preview = Stopwatch.GetTimestamp();
    internal void FrameAvailable() => _available = Stopwatch.GetTimestamp();
    internal void EditorStarting() => _editor = Stopwatch.GetTimestamp();
    internal void Repeat() => Interlocked.Increment(ref _repeat);
    internal void EditorRendered() => _painted = Stopwatch.GetTimestamp();
    internal void Finish(RegionLaunchOutcome outcome)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0) return;
        var end = Stopwatch.GetTimestamp();
        var entry = new
        {
            startedUtc = _utc, initialized = _initialized,
            rendered = outcome is RegionLaunchOutcome.PreviewAndEditor or RegionLaunchOutcome.EditorFallback or RegionLaunchOutcome.Editor,
            queueMs = _queuedMs, captureMs = Since(_captured),
            setupMs = _prepared == 0 ? (double?)null : Stopwatch.GetElapsedTime(_editor != 0 ? _editor : _captured, _prepared).TotalMilliseconds,
            snapMs = _snapMs, imageMs = _imageMs,
            presentationMs = _prepared == 0 ? (double?)null : Stopwatch.GetElapsedTime(_prepared, _painted != 0 ? _painted : end).TotalMilliseconds,
            totalMs = Since(end), dedicated = _dedicated, preparedBlank = _preparedBlank, editorRetried = _retried,
            targetsMs = Since(_targets), previewCreatedMs = Since(_native), previewShownMs = Since(_shown),
            previewMs = Since(_preview), readbackMs = Since(_available), inputReadyMs = Since(_input),
            editorStartMs = Since(_editor), editorRenderedMs = Since(_painted),
            repeatedDuringOpen = Volatile.Read(ref _repeat),
            outcome = (int)outcome,
        };
        WriteAsync(_root, _utc, entry);
    }

    internal RegionCaptureTiming(string root, bool initialized) => (_root, _initialized) = (root, initialized);

    // GetMessageTime and the low 32 bits of the boot tick count wrap together.
    // No cooldown: a deliberate press once the picker is ready still closes it.
    internal static bool QueuedBefore(int readyAt, int messageTime) => unchecked(messageTime - readyAt) < 0;
    internal static int CurrentMessageTime => unchecked((int)GetMessageTime());
    internal static int CurrentTick => unchecked((int)GetTickCount());

    private static uint ReadQueueDelay()
    {
        uint message = GetMessageTime();
        return unchecked(GetTickCount() - message);
    }

    internal void Captured(bool prepared = false)
    {
        _captured = Stopwatch.GetTimestamp();
        _preparedBlank = prepared;
    }

    internal void Observe(Window window, double snapMs, double imageMs, bool handoff = false)
    {
        _prepared = Stopwatch.GetTimestamp();
        _snapMs = snapMs;
        _imageMs = imageMs;
        window.ContentRendered += Rendered;
        window.Closed += Closed;
        void Rendered(object? sender, EventArgs args)
        {
            window.ContentRendered -= Rendered;
            EditorRendered();
            if (handoff) return;
            window.Closed -= Closed;
            Finish(RegionLaunchOutcome.Editor);
        }
        void Closed(object? sender, EventArgs args)
        {
            window.ContentRendered -= Rendered;
            window.Closed -= Closed;
            if (!handoff) Finish(RegionLaunchOutcome.Closed);
        }
    }

    private static void WriteAsync(string root, DateTime utc, object entry) => _ = Task.Run(() =>
    {
        try
        {
            new LocalDiagnosticSession(root).Json(Path.Combine(root, $"region-launch-{utc:yyyy-MM-dd}.jsonl"), entry);
        }
        catch { /* Diagnostics must never block or cancel a capture. */ }
    });

    [DllImport("user32.dll")] private static extern uint GetMessageTime();
    [DllImport("kernel32.dll")] private static extern uint GetTickCount();
}
