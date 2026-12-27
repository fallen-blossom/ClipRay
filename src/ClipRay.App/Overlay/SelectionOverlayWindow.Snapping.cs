using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipRay.Core.Geometry;
using DrawingPoint = System.Drawing.Point;

namespace ClipRay.App.Overlay;

public partial class SelectionOverlayWindow
{
    internal void PrepareBehindPreview(RegionHandoff? initial)
    {
        _behindPreview = true;
        ShowActivated = false;
        Topmost = false;
        // Paint the current selection behind the picker. Without this the first
        // editor frame is entirely dimmed, flashing between two valid selections.
        // Only AdoptPreview commits the final gesture, including a later release.
        if (initial is { } input && (input.Locked ?? input.Proposed) is { } box)
        {
            _selection = ClampSelection(box);
            _isSnapProposal = true;
            _snapDetectionMode = input.Control ? SnapDetectionMode.ElementFirst : SnapDetectionMode.WindowFirst;
        }
    }

    internal void AdoptPreview(RegionHandoff input)
    {
        _behindPreview = false;
        Topmost = true;
        Activate();
        Focus();
        if (input.Locked is { } locked)
        {
            StopSnapTracking();
            _isSnapProposal = false;
            SetSelection(locked);
        }
        else
        {
            var pointer = new PixelPoint(input.Pointer.X, input.Pointer.Y);
            var mode = input.Control ? SnapDetectionMode.ElementFirst : SnapDetectionMode.WindowFirst;
            ProposeAt(pointer, mode);
            if (input.Proposed is { } proposed && WindowSnapService.Contains(proposed, input.Pointer))
            {
                _snapCandidates = [new(proposed.X + _frame.ScreenBounds.X, proposed.Y + _frame.ScreenBounds.Y,
                    proposed.Width, proposed.Height)];
                _snapCandidateIndex = 0;
                if (input.WheelSteps != 0) _pendingWheelSteps = input.WheelSteps;
                ApplySnapCandidate();
            }
        }
        if (input.FirstEscape is { } first && DateTimeOffset.UtcNow - first < DoubleEscapePolicy.Window)
        {
            _doubleEscapePolicy.Press(first);
            ShowEscapeHint();
        }
        UpdateVisuals();
        if (input.Confirm) ConfirmSelection();
    }

    private readonly FrozenRectangleSnap _visualSnap;
    private WindowSnapService.WindowCandidateMatch? _pointerWindow;
    private PixelRect? _wheelChoice;
    private int _pendingWheelSteps;
    private int _wheelDelta;
    private bool _waitingForHierarchy;

    // The hotkey may have consumed Ctrl-down before the overlay existed.
    // Poll only while hovering. Key events still work for a stationary pointer.
    private void UpdateSnapProposal(PixelPoint point) =>
        ProposeAt(point, SnapDetectionModePolicy.Resolve(ReadModifiers()));

    private void ProposeAt(PixelPoint point, SnapDetectionMode mode)
    {
        if (!_snapInteraction.IsTracking
            || _windowHandle == IntPtr.Zero
            || (!_selection.IsEmpty && !_isSnapProposal))
        {
            return;
        }

        var changed = _snapDetectionMode != mode;
        _snapDetectionMode = mode;
        _lastSnapPoint = point;
        var screenPoint = new DrawingPoint(
            _frame.ScreenBounds.X + (int)Math.Floor(point.X),
            _frame.ScreenBounds.Y + (int)Math.Floor(point.Y));
        var hit = _windowSnapService.HitTest(screenPoint, _windowHandle);
        var switched = hit != _pointerWindow;
        _pointerWindow = hit;
        if (switched || changed)
        {
            _wheelChoice = null;
            _wheelDelta = _pendingWheelSteps = 0;
        }
        if (hit is null)
        {
            CancelSnapRefinement();
            _snapCandidates = [];
            _snapCandidateIndex = 0;
            ApplySnapCandidate();
            return;
        }
        _waitingForHierarchy = true;
        if (switched || changed || !_isSnapProposal || _snapCandidates.Count == 0)
        {
            _snapCandidates = [hit.Value.Bounds];
            _snapCandidateIndex = 0;
            ApplySnapCandidate();
        }
        else
        {
            // Keep the closest already-known parent while reading its next child.
            // Do not let the wheel revisit a sibling we just left.
            var valid = _snapCandidates.Where(c => WindowSnapService.Contains(c, screenPoint)).ToArray();
            if (valid.Length != _snapCandidates.Count)
            {
                var prior = _snapCandidates[_snapCandidateIndex];
                _snapCandidates = valid.Length == 0 ? [hit.Value.Bounds] : valid;
                var index = Array.IndexOf(valid, prior);
                if (index < 0) _wheelChoice = null;
                _snapCandidateIndex = Math.Max(0, index);
                ApplySnapCandidate();
            }
        }

        if (mode == SnapDetectionMode.ElementFirst && _latestElementPoint.HasValue)
        {
            // A moving pointer updates the one trailing query. Do not abandon
            // every UIA read just before it can provide a useful control.
            _latestElementPoint = screenPoint;
            return;
        }
        var requestVersion = _snapInteraction.BeginRefinement();
        CancelSnapRefinement();
        _waitingForHierarchy = true;
        _snapRefinementDelay = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = RefreshSnapCandidatesAsync(requestVersion, screenPoint, _snapRefinementDelay.Token);
    }

    private async Task RefreshSnapCandidatesAsync(
        long requestVersion,
        System.Drawing.Point screenPoint,
        CancellationToken cancellationToken)
    {
        var scheduler = SnapQueryScheduler;
        var mode = _snapDetectionMode;
        var handle = _windowHandle;
        var budget = SnapQueryBudget ?? TimeSpan.FromMilliseconds(mode == SnapDetectionMode.ElementFirst ? 1000 : 180);
        try
        {
            if (mode == SnapDetectionMode.WindowFirst)
                await SnapQueryDelay(cancellationToken);
            else
                _latestElementPoint = screenPoint;

            bool StillCurrent() => !cancellationToken.IsCancellationRequested && !scheduler.IsRetired &&
                !_lifetime.IsCancellationRequested && _snapInteraction.CanAcceptRefinement(requestVersion);

            while (true)
            {
                var query = _windowSnapService.GetCandidatesAsync(
                    screenPoint, handle, mode, scheduler, budget, cancellationToken);
                PixelRect? early = null;
                PixelRect? scanned = null;
                // A slow or stalled accessibility provider does not own the frozen pixels.
                // Give native controls first chance, then offer a precise visual box while
                // that same physical query is pending. A click or wheel action always wins.
                if (mode == SnapDetectionMode.ElementFirst && _snapCandidates.Count == 1 &&
                    !query.IsCompleted && _pointerWindow is { Handle: not 0 } window &&
                    await Task.WhenAny(query, Task.Delay(85, cancellationToken)) != query && StillCurrent())
                {
                    var visualPoint = _latestElementPoint ?? screenPoint;
                    if (_pointerWindow is { Handle: not 0 } active)
                    {
                        var match = await FindVisualTargetAsync(visualPoint, active.Bounds, cancellationToken);
                        if (!StillCurrent()) return;
                        if (visualPoint == screenPoint && active == window)
                        {
                            scanned = active.Bounds;
                            early = match;
                        }
                        if (match is { } hit && !query.IsCompleted && _pointerWindow == active &&
                            WindowSnapService.Contains(hit, _latestElementPoint ?? visualPoint))
                            AdoptHierarchy([hit, active.Bounds]);
                    }
                }
                var candidates = await query;
                if (!StillCurrent()) return;
                if (mode == SnapDetectionMode.ElementFirst && _pointerWindow is { Handle: not 0 } owner
                    && ScreenRegionIsCoarse(candidates, owner.Bounds) && _latestElementPoint == screenPoint)
                {
                    var container = candidates.Count > 0 ? candidates[0] : owner.Bounds;
                    var found = container == scanned ? early : await FindVisualTargetAsync(screenPoint, container, cancellationToken);
                    if (!StillCurrent()) return;
                    if (found is { } box)
                        candidates = candidates.Count == 0 ? [box, owner.Bounds] : [box, .. candidates];
                }

                var latest = _latestElementPoint ?? screenPoint;
                // Never show a stale sibling or a box from a different window.
                // A timeout leaves the synchronous outer proposal available.
                if (candidates.Count > 0 && (latest == screenPoint ||
                    candidates.Count > 1 && _windowSnapService.CanReuseCandidate(screenPoint, latest, handle, candidates[0])))
                {
                    AdoptHierarchy(candidates);
                }
                if (latest == screenPoint) return;
                screenPoint = latest;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (_snapInteraction.RequestVersion == requestVersion && !cancellationToken.IsCancellationRequested)
            {
                _latestElementPoint = null;
                _pendingWheelSteps = 0;
                _waitingForHierarchy = false;
                if (!scheduler.IsRetired && _isSnapProposal && _snapCandidates.Count == 1 &&
                    mode == SnapDetectionMode.ElementFirst && ActualWidth > 0 && ActualHeight > 0)
                    ShowSnapHint(ToDip(_selection));
            }
        }
    }

    private void AdoptHierarchy(IReadOnlyList<PixelRect> candidates)
    {
        var index = 0;
        if (_wheelChoice is { } choice)
        {
            for (var i = 0; i < candidates.Count; i++)
                if (candidates[i] == choice) { index = i; break; }
            if (candidates[index] != choice) _wheelChoice = null;
        }
        if (candidates.Count > 1 && _pendingWheelSteps != 0)
        {
            index = WrapIndex(index, _pendingWheelSteps, candidates.Count);
            _wheelChoice = candidates[index];
            _pendingWheelSteps = 0;
        }
        var unchanged = _isSnapProposal && _snapCandidates.Count == candidates.Count &&
            _snapCandidateIndex == index && _snapCandidates[index] == candidates[index];
        _snapCandidates = candidates;
        _snapCandidateIndex = index;
        if (!unchanged) ApplySnapCandidate();
    }

    private static bool ScreenRegionIsCoarse(IReadOnlyList<PixelRect> candidates, PixelRect owner)
    {
        if (candidates.Count <= 1) return owner.Width >= 32 && owner.Height >= 22;
        var child = candidates[0];
        return child.Width >= 240 && child.Height >= 120 && child.Width * child.Height >= owner.Width * owner.Height / 4;
    }

    private async Task<PixelRect?> FindVisualTargetAsync(DrawingPoint point, PixelRect bounds, CancellationToken token)
    {
        try { return await Task.Run(() => _visualSnap.Find(point, bounds), token); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException
            or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private void ApplySnapCandidate()
    {
        if (!_snapInteraction.IsTracking || SnapQueryScheduler.IsRetired) return;

        if (_snapCandidates.Count > 0)
        {
            var bounds = _snapCandidates[_snapCandidateIndex];
            SetSelection(new PixelRect(
                bounds.X - _frame.ScreenBounds.X,
                bounds.Y - _frame.ScreenBounds.Y,
                bounds.Width,
                bounds.Height));
            _isSnapProposal = true;
            UpdateVisuals();
        }
        else if (_isSnapProposal)
        {
            SetSelection(default);
            _isSnapProposal = false;
            UpdateVisuals();
        }
    }

    private static int WrapIndex(int index, int steps, int count) =>
        (index + steps % count + count) % count;

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_snapInteraction.IsTracking || !_isSnapProposal || e.Delta == 0 ||
            (_snapCandidates.Count < 2 && !_waitingForHierarchy)) return;
        e.Handled = true;
        _wheelDelta -= e.Delta;
        var steps = _wheelDelta / Mouse.MouseWheelDeltaForOneLine;
        _wheelDelta %= Mouse.MouseWheelDeltaForOneLine;
        if (steps == 0) return;
        if (_snapCandidates.Count < 2)
        {
            _pendingWheelSteps += steps;
            return;
        }
        CancelSnapRefinement();
        _snapCandidateIndex = WrapIndex(_snapCandidateIndex, steps, _snapCandidates.Count);
        _wheelChoice = _snapCandidates[_snapCandidateIndex];
        ApplySnapCandidate();
    }

    private void LockCurrentProposal()
    {
        if (!_isSnapProposal) return;
        _isSnapProposal = false;
        StopSnapTracking();
        UpdateVisuals();
    }

    private void StopSnapTracking()
    {
        _snapInteraction.StopTracking();
        SnapHint.Visibility = Visibility.Collapsed;
        CancelSnapRefinement();
        _snapCandidates = [];
        _snapCandidateIndex = 0;
    }

    private void CancelSnapRefinement()
    {
        _latestElementPoint = null;
        _waitingForHierarchy = false;
        var cancellation = Interlocked.Exchange(ref _snapRefinementDelay, null);
        if (cancellation is null) return;
        cancellation.Cancel();
        cancellation.Dispose();
    }

    private void ShowSnapHint(Rect rect)
    {
        var size = $"{Math.Round(_selection.Width)} × {Math.Round(_selection.Height)}";
        string help;
        if (_snapCandidates.Count > 1)
        {
            var level = $"{_snapCandidateIndex + 1}/{_snapCandidates.Count}";
            help = TranslationUi($"滚轮切换 {level}  ·  单击锁定", $"Wheel {level}  ·  Click to lock");
        }
        else if (_waitingForHierarchy)
            help = TranslationUi("正在查找控件…", "Finding controls…");
        else
            help = TranslationUi("单击锁定  ·  拖动框选", "Click to lock  ·  Drag to select");

        SnapHintText.Text = $"{size}  ·  {help}";
        SnapHint.MaxWidth = Math.Max(0, ActualWidth - 16);
        SnapHint.Visibility = Visibility.Visible;
        SnapHint.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        var desired = SnapHint.DesiredSize;
        var pointer = ToDip(_lastSnapPoint);
        var x = Math.Clamp(rect.Left, 8, Math.Max(8, ActualWidth - desired.Width - 8));
        var y = rect.Top - desired.Height - 6;
        if (y < 8) y = rect.Bottom + 6;
        if (y + desired.Height > ActualHeight - 8)
            y = pointer.Y > ActualHeight / 2 ? 8 : Math.Max(8, ActualHeight - desired.Height - 8);
        Canvas.SetLeft(SnapHint, x);
        Canvas.SetTop(SnapHint, y);
    }
}
