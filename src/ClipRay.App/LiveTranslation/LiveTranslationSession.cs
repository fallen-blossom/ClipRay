using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.App.Acceptance;

namespace ClipRay.App.LiveTranslation;

public enum LiveTranslationSessionState
{
    Idle,
    Running,
    Stopped,
    StoppedAfterConsecutiveFailures,
}

public sealed record LiveTranslationFrame(
    string Route,
    string Status,
    IReadOnlyList<InPlaceLayoutItem> LayoutItems,
    string ErrorCategory = "none")
{
    public IReadOnlyList<VisualTextRegion> SourceRegions { get; init; } = [];
    public IReadOnlyList<LiveTranslationReadingItem> ReadingItems { get; init; } = [];
    internal IReadOnlyList<LiveTranslationReadingItem> ReadingCandidates { get; init; } = [];
    public IReadOnlyList<VisualTextRegion>? ExpectedLayoutRegions { get; init; }
    public LiveTranslationViewportResultState ResultState { get; init; } = LiveTranslationViewportResultState.Ready;
    public int ExpectedLayoutCount { get; init; }
    public int RejectedLayoutCount { get; init; }
    public int ExpectedPrimaryLayoutCount { get; init; }
    public double ExpectedPrimaryLayoutArea { get; init; }
    public LiveTranslationWorkIdentity? WorkIdentity { get; init; }
    public LiveTranslationRegionWork? RegionWork { get; init; }
    public static LiveTranslationFrame Empty(string route) => new(route, "empty", []);

    public static LiveTranslationFrame FromOutcome(TranslationRouteKind route, ApplicationTranslationOutcome outcome)
    {
        var readingCandidates = LiveTranslationReadingWitness.Candidates(outcome);
        var readingItems = readingCandidates.Where(reading=>!outcome.LayoutItems.Any(layout=>
            LiveTranslationReadingWitness.Displays(layout,reading))).ToArray();
        var expected = TranslationAcceptancePolicy.ExpectedLayoutCount(outcome);
        var error = TranslationAcceptancePolicy.ErrorCategory(outcome);
        return new(route.ToString(), outcome.Status, outcome.LayoutItems, error)
        {
            SourceRegions = outcome.Regions,
            ReadingCandidates = readingCandidates,
            ReadingItems = readingItems,
            ExpectedLayoutRegions = outcome.Regions.Zip(outcome.Results)
                .Where(static pair => !pair.Second.IsSuccess
                    || pair.Second.Status != "machine-preserved"
                        && !string.IsNullOrWhiteSpace(pair.Second.Text)
                        && !string.Equals(pair.First.SourceText.Trim(), pair.Second.Text.Trim(), StringComparison.Ordinal))
                .Select(static pair => pair.First).ToArray(),
            ExpectedLayoutCount = expected,
            RejectedLayoutCount = outcome.LayoutRejections?.Count ?? 0,
            ExpectedPrimaryLayoutCount = TranslationAcceptancePolicy.ExpectedPrimaryLayoutCount(outcome),
            ExpectedPrimaryLayoutArea = TranslationAcceptancePolicy.ExpectedPrimaryLayoutArea(outcome),
            ResultState = TranslationAcceptancePolicy.HasDisplayableResult(outcome)
                ? outcome.IsSuccess && outcome.LayoutItems.Count >= expected
                    ? LiveTranslationViewportResultState.Ready
                    : LiveTranslationViewportResultState.AcceptablePartial
                : readingItems.Length>0 ? LiveTranslationViewportResultState.AcceptablePartial
                    : LiveTranslationViewportResultState.Failed,
        };
    }
}

public sealed class LiveTranslationPipelineException(string category) : Exception("live-translation-pipeline-failed")
{
    public string Category { get; } = category;
}

public sealed class LiveTranslationFrameReadyEventArgs(
    LiveTranslationFrame frame,
    long generation,
    long? presentationViewportGeneration = null,
    long? retainedDisplayRevision = null) : EventArgs
{
    public LiveTranslationFrame Frame { get; } = frame;
    public long Generation { get; } = generation;
    public LiveTranslationWorkIdentity? WorkIdentity => Frame.WorkIdentity;
    public long? PresentationViewportGeneration { get; } = presentationViewportGeneration ?? frame.WorkIdentity?.ViewportGeneration;
    public long? RetainedDisplayRevision { get; } = retainedDisplayRevision;
}

public sealed class LiveTranslationDiagnostic(
    string kind,
    LiveTranslationWorkIdentity identity,
    LiveTranslationViewportResultState resultState,
    LiveTranslationViewportMetrics? metrics = null,
    string errorCategory = "none",
    IReadOnlyList<LiveTranslationLayoutQuarantine>? quarantinedLayouts = null) : EventArgs
{
    public string Kind { get; } = kind;
    public LiveTranslationWorkIdentity Identity { get; } = identity;
    public LiveTranslationViewportResultState ResultState { get; } = resultState;
    public LiveTranslationViewportMetrics? Metrics { get; } = metrics;
    public string ErrorCategory { get; } = errorCategory;
    public IReadOnlyList<LiveTranslationLayoutQuarantine>? QuarantinedLayouts { get; } = quarantinedLayouts;
}

public sealed record LiveTranslationCaptureDecision(
    string Kind, long ObservationId, string? SourceHash,
    int WindowCount = 0, bool ViewportReplacement = false,
    bool IncidentalChange = false, string ErrorCategory = "none");

public sealed class LiveTranslationSession : IDisposable
{
    private readonly Rectangle _region;
    private int _hasReadingItems;
    private readonly Func<Rectangle, Bitmap> _capture;
    private readonly Func<Bitmap, CancellationToken, Task<LiveTranslationFrame>> _translate;
    private readonly Func<Bitmap, CancellationToken, Task<OcrRecognitionResult>>? _verifySource;
    private readonly TranslationRouteKind _route;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeProvider _timeProvider;
    private readonly bool _validateLayoutRegions;
    private readonly bool _scheduleRegions;
    private readonly TimeSpan _staleWorkerCancelTimeout;
    private readonly CancellationTokenSource _stopSource = new();
    private int _started;
    private int _disposed;
    private long _generation;
    private long _captureId;
    private long _observationId;
    private long _pipelineId;
    private long _viewportGeneration;
    private long _displayRevision;
    private long _appliedDisplayGeneration;
    private readonly object _presentationGate = new();
    private LiveTranslationFrameReadyEventArgs? _pendingDisplay;
    private long _lastDisplayAttemptAt;
    private bool _displayRetryRequested;
    private static readonly TimeSpan DisplayAcknowledgementTimeout = TimeSpan.FromMilliseconds(500);

    public LiveTranslationSession(
        Rectangle region,
        Func<Rectangle, Bitmap> capture,
        Func<Bitmap, CancellationToken, Task<LiveTranslationFrame>> translate,
        TranslationRouteKind route,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        bool validateLayoutRegions = false,
        TimeSpan? staleWorkerCancelTimeout = null,
        TimeProvider? timeProvider = null,
        Func<Bitmap, CancellationToken, Task<OcrRecognitionResult>>? verifySource = null,
        bool scheduleRegions = false)
    {
        if (region.Width <= 0 || region.Height <= 0) throw new ArgumentOutOfRangeException(nameof(region));
        _region = region;
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _translate = translate ?? throw new ArgumentNullException(nameof(translate));
        _verifySource = verifySource;
        _route = route;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _delay = delay ?? ((duration, token) => Task.Delay(duration, _timeProvider, token));
        _validateLayoutRegions = validateLayoutRegions;
        _scheduleRegions = scheduleRegions;
        _staleWorkerCancelTimeout = staleWorkerCancelTimeout ?? TimeSpan.FromSeconds(2);
        if (_staleWorkerCancelTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(staleWorkerCancelTimeout));
    }

    public LiveTranslationSessionState State { get; private set; } = LiveTranslationSessionState.Idle;
    public event EventHandler? StateChanged;
    public event EventHandler<LiveTranslationFrameReadyEventArgs>? FrameReady;
    public event EventHandler? FrameInvalidated;
    public event EventHandler<LiveTranslationDiagnostic>? Diagnostic;
    public event EventHandler<LiveTranslationCaptureDecision>? CaptureDecision;
    public long Generation => Volatile.Read(ref _generation);
    public long ViewportGeneration => Volatile.Read(ref _viewportGeneration);
    internal long AppliedDisplayGeneration => Volatile.Read(ref _appliedDisplayGeneration);
    public bool CanPresent(LiveTranslationFrameReadyEventArgs frame) =>
        CanInvalidateDisplay(frame.Generation)
        && IsCurrentDisplayCandidate(frame);
    private bool IsCurrentDisplayCandidate(LiveTranslationFrameReadyEventArgs frame) =>
        Volatile.Read(ref _disposed) == 0 && !_stopSource.IsCancellationRequested
        && (frame.RetainedDisplayRevision is { } revision
            ? revision == Volatile.Read(ref _displayRevision) : frame.Generation == Generation)
        && frame.PresentationViewportGeneration == ViewportGeneration;
    internal bool CanInvalidateDisplay(long generation) =>
        Volatile.Read(ref _disposed) == 0 && !_stopSource.IsCancellationRequested
        && generation > Volatile.Read(ref _appliedDisplayGeneration);
    internal void MarkDisplayApplied(long generation)
    {
        // Called only after the actual UI replacement/clear succeeds. Publishing
        // a candidate, including one whose Apply fails, cannot retire a fallback.
        lock (_presentationGate)
        {
            long previous;
            do { previous = Volatile.Read(ref _appliedDisplayGeneration); if (generation <= previous) return; }
            while (Interlocked.CompareExchange(ref _appliedDisplayGeneration, generation, previous) != previous);
            if (_pendingDisplay is { } pending && generation > pending.Generation)
            {
                _pendingDisplay = null;
                _displayRetryRequested = false;
            }
        }
    }
    internal void MarkDisplayPresented(long generation)
    {
        LiveTranslationFrame applied;
        lock (_presentationGate)
        {
            if (_pendingDisplay is not { } pending || pending.Generation != generation
                || generation > AppliedDisplayGeneration || !IsCurrentDisplayCandidate(pending)) return;
            applied = pending.Frame;
            _pendingDisplay = null;
            _displayRetryRequested = false;
        }
        ReportStatus(applied.ResultState == LiveTranslationViewportResultState.Ready
                ? "已更新 · 等待画面变化" : "已更新可用区域 · 未完成区域稍后重试");
    }
    internal void ReportDisplayNotApplied(LiveTranslationFrameReadyEventArgs frame)
    {
        lock (_presentationGate)
        {
            // A late failed callback must not revive a superseded source/frame.
            if (_pendingDisplay?.Generation != frame.Generation || !IsCurrentDisplayCandidate(frame)) return;
            _displayRetryRequested = true;
        }
    }

    private void PublishDisplayCandidate(LiveTranslationFrameReadyEventArgs frame)
    {
        lock (_presentationGate)
        {
            if (!CanPresent(frame)) return;
            _pendingDisplay = frame;
            _lastDisplayAttemptAt = _timeProvider.GetTimestamp();
            _displayRetryRequested = false;
        }
        Volatile.Write(ref _hasReadingItems,frame.Frame.ReadingItems.Count>0 ? 1 : 0);
        NotifyDisplayCandidate(frame);
    }

    private void RetryDisplayIfDue()
    {
        LiveTranslationFrameReadyEventArgs frame;
        lock (_presentationGate)
        {
            if (_pendingDisplay is not { } pending || !IsCurrentDisplayCandidate(pending)) return;
            if (!_displayRetryRequested && _timeProvider.GetElapsedTime(_lastDisplayAttemptAt)
                < DisplayAcknowledgementTimeout) return;
            // Apply can succeed before the asynchronous render acknowledgement.
            // Preserve that Apply watermark (old clears stay retired), and give
            // its failed/missing render a fresh attempt generation instead.
            frame = pending.Generation <= AppliedDisplayGeneration
                ? new(pending.Frame, Interlocked.Increment(ref _generation),
                    pending.PresentationViewportGeneration, pending.RetainedDisplayRevision)
                : pending;
            _pendingDisplay = frame;
            _lastDisplayAttemptAt = _timeProvider.GetTimestamp();
            _displayRetryRequested = false;
        }
        // Before Apply, duplicate queued attempts share the same generation and
        // become ineligible as soon as one successful Apply advances the display.
        NotifyDisplayCandidate(frame);
    }

    private void DiscardDisplayCandidate()
    {
        lock (_presentationGate)
        {
            _pendingDisplay = null;
            _displayRetryRequested = false;
        }
    }

    private void NotifyDisplayCandidate(LiveTranslationFrameReadyEventArgs frame)
    {
        try { FrameReady?.Invoke(this, frame); }
        catch
        {
            // UI publication is a display failure, not an OCR/translation failure.
            // Keep the valid layout and retry against the next current capture.
            ReportDisplayNotApplied(frame);
        }
    }
    public string Status { get; private set; } = "等待开始";
    public string LastErrorCategory { get; private set; } = "none";
    public event EventHandler? StatusChanged;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopSource.Token);
        var token = linked.Token;
        if (!await LiveTranslationWorkerRegistry.WaitForRetirementAsync(token).ConfigureAwait(false))
            throw new LiveTranslationPipelineException("stale-worker-still-running");
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("Live translation session can only be started once.");

        if (_validateLayoutRegions)
        {
            await StartRegionValidatedAsync(token).ConfigureAwait(false);
            return;
        }
        byte[]? previousHash = null;
        byte[]? translatedHash = null;
        SetState(LiveTranslationSessionState.Running);
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var bitmap = _capture(_region);
                    var hash = HashPixels(bitmap);
                    if (previousHash is null || !hash.AsSpan().SequenceEqual(previousHash))
                    {
                        DiscardDisplayCandidate();
                        var generation = Interlocked.Increment(ref _generation);
                        if (translatedHash is null || !hash.AsSpan().SequenceEqual(translatedHash))
                            FrameInvalidated?.Invoke(this, EventArgs.Empty);
                        ReportStatus(_route == TranslationRouteKind.Machine ? "正在识别并机翻…" : "正在识别并翻译…");
                        var frameCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                        var workerBitmap = new Bitmap(bitmap);
                        var translating = Task.Run(() => _translate(workerBitmap, frameCancellation.Token), frameCancellation.Token);
                        var changed = false;
                        // Capture continues while OCR/translation is pending. Only one pipeline runs.
                        try
                        {
                            while (!translating.IsCompleted && !token.IsCancellationRequested)
                            {
                                using var pollCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                                var poll = Task.Delay(TimeSpan.FromMilliseconds(150), _timeProvider, pollCancellation.Token);
                                if (await Task.WhenAny(translating, poll).ConfigureAwait(false) == translating)
                                {
                                    pollCancellation.Cancel();
                                    break;
                                }
                                token.ThrowIfCancellationRequested();
                                using var probe = _capture(_region);
                                if (!HashPixels(probe).AsSpan().SequenceEqual(hash))
                                {
                                    changed = true;
                                    Interlocked.Increment(ref _generation);
                                    FrameInvalidated?.Invoke(this, EventArgs.Empty);
                                    frameCancellation.Cancel();
                                    break;
                                }
                            }
                            if (!changed && !token.IsCancellationRequested)
                            {
                                using var current = _capture(_region);
                                changed = !HashPixels(current).AsSpan().SequenceEqual(hash);
                                if (changed)
                                {
                                    Interlocked.Increment(ref _generation);
                                    FrameInvalidated?.Invoke(this, EventArgs.Empty);
                                    frameCancellation.Cancel();
                                }
                            }
                            if (token.IsCancellationRequested) frameCancellation.Cancel();
                            var completed = await (changed || token.IsCancellationRequested
                                ? translating.WaitAsync(_staleWorkerCancelTimeout, _timeProvider)
                                : translating).ConfigureAwait(false);
                            if (changed || token.IsCancellationRequested) { previousHash = null; continue; }
                            Publish(completed);
                        }
                        catch (OperationCanceledException) when (changed && !token.IsCancellationRequested)
                        {
                            previousHash = null;
                            continue;
                        }
                        catch (Exception) when (changed && !token.IsCancellationRequested)
                        {
                            previousHash = null;
                            continue;
                        }
                        finally
                        {
                            // Capture/observer failures must not abandon a worker using this bitmap.
                            if (!translating.IsCompleted)
                            {
                                frameCancellation.Cancel();
                                try { await translating.WaitAsync(_staleWorkerCancelTimeout, _timeProvider).ConfigureAwait(false); }
                                catch { /* The original failure determines session retry status. */ }
                            }
                            if (translating.IsCompleted) { workerBitmap.Dispose(); frameCancellation.Dispose(); }
                            else
                            {
                                var cleanup = translating.ContinueWith(task => {
                                    _ = task.Exception; workerBitmap.Dispose(); frameCancellation.Dispose();
                                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                                LiveTranslationWorkerRegistry.Register(cleanup);
                                if (!token.IsCancellationRequested)
                                    throw new LiveTranslationPipelineException("stale-worker-cancel-timeout");
                            }
                        }

                        void Publish(LiveTranslationFrame frame)
                        {
                            if (!LiveTranslationViewportResultPolicy.CanPresent(frame.ResultState))
                                throw new LiveTranslationPipelineException(
                                    frame.ErrorCategory == "none" ? "viewport-result-failed" : frame.ErrorCategory);
                            translatedHash = hash;
                            previousHash = hash;
                            LastErrorCategory = frame.ErrorCategory;
                            ReportStatus("翻译完成 · 等待显示");
                            if (!token.IsCancellationRequested && generation == Volatile.Read(ref _generation))
                                PublishDisplayCandidate(new LiveTranslationFrameReadyEventArgs(frame, generation, ViewportGeneration));
                        }
                    }
                    else if (translatedHash is not null && hash.AsSpan().SequenceEqual(translatedHash))
                        RetryDisplayIfDue();

                    await _delay(
                        LiveTranslationRefreshPolicy.NextDelay(_route, LastErrorCategory == "none" ? 0 : 1),
                        token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    LastErrorCategory = exception is LiveTranslationPipelineException pipeline
                        ? pipeline.Category : "runtime-failed";
                    previousHash = null;
                    if (LiveTranslationWorkerRegistry.HasUnresolvedWorker)
                    {
                        SetState(LiveTranslationSessionState.StoppedAfterConsecutiveFailures);
                        return;
                    }
                    ReportStatus("暂未更新 · 后台恢复中");
                    await _delay(
                        LiveTranslationRefreshPolicy.NextDelay(_route, 1),
                        token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (State != LiveTranslationSessionState.StoppedAfterConsecutiveFailures)
                SetState(LiveTranslationSessionState.Stopped);
        }
    }

    private async Task StartRegionValidatedAsync(CancellationToken token)
    {
        byte[]? previousHash = null;
        LiveTranslationPixelSnapshot? processedSource = null;
        var processedRegions = new List<VisualTextRegion>();
        var layoutCache = new LiveTranslationLayoutCache();
        var regionScheduler = new LiveTranslationRegionScheduler();
        var stabilityGate = new LiveTranslationStabilityGate();
        var startedAt = _timeProvider.GetTimestamp();
        long ElapsedMilliseconds() => (long)_timeProvider.GetElapsedTime(startedAt).TotalMilliseconds;
        var partialRetry = new LiveTranslationPartialRetryPolicy(_timeProvider);
        // These are current valid translated candidates, including when Apply or
        // render failed. Only the UI ACK APIs advance actual display state.
        var displayed = LiveTranslationRegionWitness.Empty;
        var displayedReading = LiveTranslationReadingWitness.Empty;
        LiveTranslationFrame? displayedFrame = null;
        var retryPartialViewport = false;
        var retryChangedText = false;
        var retryClippedRegion = false;
        var layoutRecoveryPending = false;
        byte[]? lastLayoutRecoveryAttemptHash = null;
        long? ambiguousCaretStartedAt = null;
        const long ambiguousCaretMaximumWaitMilliseconds = 750;
        long lastSemanticAttemptAt = -10_000;
        long? semanticUnknownStartedAt = null;
        const long semanticMinimumIntervalMilliseconds = 400;
        const long semanticUnknownMaximumWaitMilliseconds = 2_000;
        const long semanticBackingPublishIntervalMilliseconds = 1_000;
        long lastSemanticBackingPublishedAt = -10_000;
        var pendingSemanticBackingRefresh = false;
        long motionRevision = 0;
        var displayGate = new object();
        Task<LiveTranslationSemanticEvidence?>? semanticOwner = null;
        Task? semanticCleanupOwner = null;
        byte[]? semanticSourceHash = null;
        CancellationTokenSource? semanticCancellation = null;
        using var watchdog = new LiveTranslationDisplayWatchdog(_timeProvider, current =>
        {
            lock (displayGate)
            {
                if (token.IsCancellationRequested || displayed.Count == 0 && displayedReading.Count == 0) return;
                if (current is null)
                {
                    InvalidateViewport();
                    // Capture expiry clears the presentation, but the OCR
                    // baseline still describes the last successfully captured
                    // text. Rebuild the display even if those same pixels return.
                    layoutRecoveryPending = true;
                }
                else InvalidateChanged(current);
            }
        });
        Bitmap Capture(out LiveTranslationPixelSnapshot snapshot)
        {
            var captured = _capture(_region);
            try
            {
                snapshot = new LiveTranslationPixelSnapshot(captured);
                watchdog.Captured(snapshot);
                FollowVerifiedScroll(snapshot);
                // Reading text has no overlay patch to trigger display invalidation.
                // Check it on EVERY capture, including semantic-cache hits and while
                // another region's OCR is still pending.
                lock (displayGate)
                {
                    var retained = displayedReading.RetainUnchanged(snapshot);
                    if (!ReferenceEquals(retained, displayedReading))
                    {
                        displayedReading = retained;
                        PublishDisplayed(snapshot);
                    }
                }
                return captured;
            }
            catch
            {
                captured.Dispose();
                throw;
            }
        }
        SetState(LiveTranslationSessionState.Running);
        try
        {
            while (!token.IsCancellationRequested)
            {
                var observationId = Interlocked.Increment(ref _observationId);
                try
                {
                    var previousMotionRevision = motionRevision;
                    using var bitmap = Capture(out var source);
                    var followedScroll = motionRevision != previousMotionRevision;
                    var hash = source.FullHash();
                    var sourceHash = Convert.ToHexString(hash);
                    if (previousHash is not null && hash.AsSpan().SequenceEqual(previousHash))
                    {
                        lock (displayGate)
                        {
                            if (ReferenceEquals(displayed.RetainUnchanged(source), displayed)
                                && ReferenceEquals(displayedReading.RetainUnchanged(source),displayedReading))
                                RetryDisplayIfDue();
                        }
                    }
                    if (!followedScroll && _verifySource is not null && processedSource is not null
                        && previousHash is not null && !hash.AsSpan().SequenceEqual(previousHash))
                    {
                        semanticUnknownStartedAt ??= ElapsedMilliseconds();
                        watchdog.Unknown();
                        var (checkedLatest, evidence) = await ReadSemanticEvidenceAsync(bitmap, source)
                            .ConfigureAwait(false);
                        if (!checkedLatest)
                        {
                            await _delay(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
                            continue;
                        }
                        if (evidence is null)
                        {
                            // An OCR failure cannot certify a changed source. Keep
                            // only exact pixel witnesses while retrying briefly.
                            InvalidateChanged(source);
                            semanticUnknownStartedAt ??= ElapsedMilliseconds();
                            if (ElapsedMilliseconds() - semanticUnknownStartedAt.Value
                                < semanticUnknownMaximumWaitMilliseconds)
                            {
                                ReportCaptureDecision(new("semantic_unknown", observationId, sourceHash));
                                await _delay(TimeSpan.FromMilliseconds(150), token).ConfigureAwait(false);
                                continue;
                            }
                            InvalidateChanged(source);
                            ReportCaptureDecision(new("semantic_unknown_expired", observationId, sourceHash));
                        }
                        else
                        {
                            semanticUnknownStartedAt = null;
                            watchdog.Confirmed();
                            InvalidateChanged(source, sameSourceText: item =>
                                evidence.MatchesStableGeometry(item, processedSource, source),
                                latestEvidence: evidence);
                            FlushPendingSemanticBacking(source);
                            if (evidence.SameSourceStableGeometry(processedRegions, processedSource, source))
                            {
                                // Rebase on the animated frame. A changed word is
                                // checked on the next bounded OCR observation.
                                processedSource = source;
                                previousHash = hash;
                                if (NeedsLayoutRecovery(hash))
                                {
                                    ReportCaptureDecision(new("layout_revalidation_retry", observationId, sourceHash));
                                    await ProcessFrameAsync(bitmap, source, hash,
                                        new([new Rectangle(0, 0, bitmap.Width, bitmap.Height)], false),
                                        layoutRecovery: true).ConfigureAwait(false);
                                }
                                else if (retryPartialViewport && partialRetry.IsDue)
                                {
                                    ReportCaptureDecision(new("semantic_partial_retry", observationId, sourceHash));
                                    await ProcessFrameAsync(bitmap, source, hash,
                                        new([new Rectangle(0, 0, bitmap.Width, bitmap.Height)], false))
                                        .ConfigureAwait(false);
                                }
                                else
                                {
                                    ReportCaptureDecision(new("semantic_unchanged", observationId, sourceHash));
                                    await _delay(retryPartialViewport ? partialRetry.NextPollDelay()
                                        : TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
                                }
                                continue;
                            }
                            ClearLayoutRecovery();
                            retryChangedText = true;
                            ReportCaptureDecision(new("semantic_text_changed", observationId, sourceHash));
                        }
                        // OCR confirmed a new source, or remained unknown beyond
                        // the bounded retry. Process its newest frame immediately;
                        // local animation cannot own an infinite stability veto.
                        if (retryPartialViewport)
                        {
                            partialRetry.Reset();
                            retryPartialViewport = false;
                        }
                        var semanticPlan = LiveTranslationChangePlanner.Analyze(
                            processedSource, source, evidence is null ? processedRegions
                                : processedRegions.Concat(evidence.CurrentRegions).ToArray());
                        await ProcessFrameAsync(bitmap, source, hash, semanticPlan).ConfigureAwait(false);
                        continue;
                    }
                    // Withdrawal during motion is not evidence of a stable
                    // replacement. Bypass the stability gate only for the
                    // original pixels (or the verified same-text path above).
                    if (NeedsLayoutRecovery(hash) && processedSource?.HasSamePixels(source) == true)
                    {
                        ReportCaptureDecision(new("layout_revalidation_retry", observationId, sourceHash));
                        await ProcessFrameAsync(bitmap, source, hash,
                            new([new Rectangle(0, 0, bitmap.Width, bitmap.Height)], false),
                            layoutRecovery: true).ConfigureAwait(false);
                        continue;
                    }
                    if (retryPartialViewport && !partialRetry.IsDue)
                    {
                        var samePixels = previousHash is not null
                            && hash.AsSpan().SequenceEqual(previousHash);
                        if (!samePixels) InvalidateChanged(source);
                        if (samePixels || !await HasStableContentChangeAsync(source).ConfigureAwait(false))
                        {
                            FlushPendingSemanticBacking(source);
                            ReportCaptureDecision(new("partial_retry_deferred", observationId, sourceHash));
                            await _delay(partialRetry.NextPollDelay(), token).ConfigureAwait(false);
                            continue;
                        }
                        // A new text/viewport state takes precedence over the
                        // failed request's timer and starts a fresh retry series.
                        partialRetry.Reset();
                        retryPartialViewport = false;
                    }
                    if (!retryPartialViewport && !retryChangedText
                        && previousHash is not null && hash.AsSpan().SequenceEqual(previousHash))
                    {
                        // A thin transient stroke returned to the old pixels.
                        ambiguousCaretStartedAt = null;
                        FlushPendingSemanticBacking(source);
                        ReportCaptureDecision(new("unchanged_skipped", observationId, sourceHash));
                        await _delay(LiveTranslationRefreshPolicy.NextCaptureDelay(
                            LastErrorCategory == "none" ? 0 : 1), token).ConfigureAwait(false);
                        continue;
                    }

                    var changePlan = processedSource is null
                        ? new LiveTranslationChangePlan([new Rectangle(0, 0, bitmap.Width, bitmap.Height)], false)
                        : LiveTranslationChangePlanner.Analyze(processedSource, source, processedRegions);
                    if ((retryPartialViewport || retryChangedText) && changePlan.Windows.Count == 0)
                        changePlan = new([new Rectangle(0, 0, bitmap.Width, bitmap.Height)], false);
                    if (changePlan.Windows.Count == 0)
                    {
                        ReportCaptureDecision(new(
                            changePlan.IsIncidentalChange ? "incidental_change" : "no_text_window",
                            observationId, sourceHash, 0,
                            changePlan.IsViewportReplacement, changePlan.IsIncidentalChange));
                        stabilityGate.Select([], _ => false, ElapsedMilliseconds());
                        // A uniform hover/theme backing shift needs no OCR, but the
                        // retained translated patch must follow the new backing.
                        if (changePlan.IsIncidentalChange)
                        {
                            var baseline = processedSource;
                            var changedKnownText = baseline is not null
                                && processedRegions.SelectMany(region =>
                                    LiveTranslationTextEvidence.BoundsFor(region, source.Width, source.Height))
                                    .Any(bounds => baseline.CountChangedPixels(source, bounds) != 0);
                            if (changedKnownText)
                            {
                                // A caret-shaped glyph edit must get a fresh OCR pass.
                                // Keep the prior baseline so the next capture sees it.
                                ambiguousCaretStartedAt = null;
                                InvalidateChanged(source);
                                retryChangedText = true;
                                previousHash = null;
                                continue;
                            }
                            // A new narrow glyph outside old OCR word boxes looks
                            // exactly like a caret in one image. Keep the old baseline
                            // until the stroke disappears or outlives a short blink.
                            ambiguousCaretStartedAt ??= ElapsedMilliseconds();
                            if (ElapsedMilliseconds() - ambiguousCaretStartedAt.Value
                                < ambiguousCaretMaximumWaitMilliseconds)
                            {
                                ReportCaptureDecision(new("ambiguous_caret_observing", observationId, sourceHash));
                                await Task.Delay(TimeSpan.FromMilliseconds(100), _timeProvider, token).ConfigureAwait(false);
                                continue;
                            }
                            ambiguousCaretStartedAt = null;
                            InvalidateChanged(source);
                            retryChangedText = true;
                            previousHash = null;
                            ReportCaptureDecision(new("ambiguous_caret_persisted", observationId, sourceHash));
                            continue;
                        }
                        else
                        {
                            ambiguousCaretStartedAt = null;
                            InvalidateChanged(source);
                        }
                        processedSource = source;
                        previousHash = hash;
                        continue;
                    }

                    if (processedSource is not null)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(150), _timeProvider, token).ConfigureAwait(false);
                        using var stabilityProbe = Capture(out var probeSource);
                        bool IsSettled(Rectangle window) =>
                            window.Right <= probeSource.Width && window.Bottom <= probeSource.Height
                            && (source.Hash(window).AsSpan().SequenceEqual(probeSource.Hash(window))
                                || HasSettledChangedTextOutsideMotion(window));
                        bool HasSettledChangedTextOutsideMotion(Rectangle window)
                        {
                            var baseline = processedSource;
                            if (changePlan.IsViewportReplacement || baseline is null
                                || source.Width != probeSource.Width || source.Height != probeSource.Height)
                                return false;
                            var textBounds = processedRegions.SelectMany(region =>
                                    LiveTranslationTextEvidence.BoundsFor(region, source.Width, source.Height))
                                .Where(bounds => bounds.IntersectsWith(window)).ToArray();
                            // A stable changed text area may proceed even if another
                            // known word in the same crop is animated. The later
                            // per-region pixel witness rejects the moving word.
                            return textBounds.Length > 0
                                && textBounds.Any(bounds =>
                                    baseline.CountChangedPixels(source, bounds) != 0
                                    && source.CountChangedPixels(probeSource, bounds) == 0);
                        }
                        var ready = stabilityGate.Select(changePlan.Windows, IsSettled,
                            ElapsedMilliseconds(),
                            // An incomplete viewport must retain a finite retry
                            // even when an unrelated animation never settles.
                            allowUnsettledAfterDeadline: changePlan.IsViewportReplacement
                                || retryPartialViewport && partialRetry.IsDue
                                || _verifySource is not null);
                        if (ready.Count == 0)
                        {
                            ReportCaptureDecision(new("waiting_for_stability", observationId,
                                sourceHash, changePlan.Windows.Count,
                                changePlan.IsViewportReplacement, changePlan.IsIncidentalChange));
                            InvalidateChanged(probeSource);
                            continue;
                        }
                        // Select returns every window both when all are stable and when
                        // the motion deadline expires. In either case process the newest
                        // captured pixels, not the frame from before the settling wait.
                        source = probeSource;
                        hash = source.FullHash();
                        changePlan = LiveTranslationChangePlanner.Analyze(
                            processedSource, source, processedRegions);
                        ReportCaptureDecision(new("pipeline_scheduled", observationId,
                            Convert.ToHexString(hash), changePlan.Windows.Count,
                            changePlan.IsViewportReplacement, changePlan.IsIncidentalChange));
                        await ProcessFrameAsync(stabilityProbe, source, hash, changePlan).ConfigureAwait(false);
                        continue;
                    }

                    ReportCaptureDecision(new("pipeline_scheduled", observationId, sourceHash,
                        changePlan.Windows.Count, changePlan.IsViewportReplacement,
                        changePlan.IsIncidentalChange));
                    await ProcessFrameAsync(bitmap, source, hash, changePlan).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception exception)
                {
                    LastErrorCategory = exception is LiveTranslationPipelineException pipeline
                        ? pipeline.Category : "runtime-failed";
                    ReportCaptureDecision(new("session_recovering", observationId, null,
                        ErrorCategory: LastErrorCategory));
                    if (LastErrorCategory == "stale-worker-cancel-timeout")
                    {
                        ReportStatus("已停止：旧画面处理未能及时取消 · 请重启 ClipRay");
                        SetState(LiveTranslationSessionState.StoppedAfterConsecutiveFailures);
                        return;
                    }
                    previousHash = null;
                    ReportStatus("暂未更新 · 后台恢复中");
                    await _delay(LiveTranslationRefreshPolicy.NextDelay(_route, 1), token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            try { semanticCancellation?.Cancel(); }
            catch (ObjectDisposedException) { /* Completed owner disposed its own cancellation source. */ }
            if (semanticCleanupOwner is { IsCompleted: false })
            {
                // Let a semaphore waiter/cooperative verifier release ownership
                // before the next session starts, without waiting for native OCR.
                await Task.WhenAny(semanticCleanupOwner, Task.Delay(50)).ConfigureAwait(false);
                if (!semanticCleanupOwner.IsCompleted) LiveTranslationWorkerRegistry.Register(semanticCleanupOwner);
            }
            if (State != LiveTranslationSessionState.StoppedAfterConsecutiveFailures)
                SetState(LiveTranslationSessionState.Stopped);
        }

        async Task<(bool Checked, LiveTranslationSemanticEvidence? Evidence)> ReadSemanticEvidenceAsync(
            Bitmap bitmap, LiveTranslationPixelSnapshot source, bool force = false)
        {
            if (_verifySource is null) return (false, null);
            var requestedHash = source.FullHash();
            // A delayed probe can finish between polling and commit. Retire it
            // before admitting the newest capture instead of consuming a forced
            // verification opportunity with a result for unrelated pixels.
            if (semanticOwner is { IsCompleted: true } prior
                && !requestedHash.AsSpan().SequenceEqual(semanticSourceHash))
            {
                _ = prior.Exception;
                semanticOwner = null;
            }
            if (semanticOwner is null)
            {
                var now = ElapsedMilliseconds();
                if (!force && now - lastSemanticAttemptAt < semanticMinimumIntervalMilliseconds)
                    return (false, null);
                lastSemanticAttemptAt = now;
                var owned = new Bitmap(bitmap);
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                var resourcesReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                semanticCancellation = cancellation;
                semanticSourceHash = requestedHash;
                // A 300ms observation budget is not a 300ms execution budget.
                // Keep one recognition alive through gate queueing/native OCR;
                // cancel only when the session stops. Conversion owns its bitmap.
                semanticOwner = Task.Run(async () =>
                {
                    try
                    {
                        var result = await _verifySource(owned, cancellation.Token).ConfigureAwait(false);
                        cancellation.Token.ThrowIfCancellationRequested();
                        return LiveTranslationSemanticEvidence.FromRecognition(result, owned);
                    }
                    finally
                    {
                        Exception? cleanupFailure = null;
                        try { owned.Dispose(); } catch (Exception error) { cleanupFailure = error; }
                        try { cancellation.Dispose(); }
                        catch (Exception error) { cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error); }
                        if (cleanupFailure is null) resourcesReleased.TrySetResult();
                        else
                        {
                            resourcesReleased.TrySetException(cleanupFailure);
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
                        }
                    }
                });
                semanticCleanupOwner = LiveTranslationWorkerRegistry.ObserveCleanupAsync(semanticOwner, resourcesReleased.Task);
                LiveTranslationWorkerRegistry.Register(semanticCleanupOwner);
            }
            var recognizing = semanticOwner;
            var samePixels = requestedHash.AsSpan().SequenceEqual(semanticSourceHash);
            if (!samePixels) return (true, null);
            try
            {
                var result = await recognizing.WaitAsync(TimeSpan.FromMilliseconds(300), _timeProvider, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                semanticOwner = null;
                return (true, result);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (TimeoutException) when (!recognizing.IsFaulted)
            {
                return (true, null);
            }
            catch
            {
                semanticOwner = null;
                return (true, null);
            }
        }

        async Task<bool> HasStableContentChangeAsync(LiveTranslationPixelSnapshot source)
        {
            var baseline = processedSource;
            if (baseline is null) return true;
            var change = LiveTranslationChangePlanner.Analyze(baseline, source, processedRegions);
            if (change.IsViewportReplacement) return true;
            if (change.Windows.Count == 0 && !change.IsIncidentalChange) return false;

            await Task.Delay(TimeSpan.FromMilliseconds(150), _timeProvider, token).ConfigureAwait(false);
            using var probe = Capture(out var current);
            if (source.Width != current.Width || source.Height != current.Height) return true;
            var textBounds = processedRegions.SelectMany(region =>
                LiveTranslationTextEvidence.BoundsFor(region, source.Width, source.Height)).ToArray();
            if (textBounds.Any(bounds => baseline.CountChangedPixels(source, bounds) != 0))
                return textBounds.All(bounds => source.CountChangedPixels(current, bounds) == 0);
            return change.Windows.Count > 0 && change.Windows.All(window =>
                window.Right <= current.Width && window.Bottom <= current.Height
                && source.Hash(window).AsSpan().SequenceEqual(current.Hash(window)));
        }

        async Task ProcessFrameAsync(Bitmap bitmap, LiveTranslationPixelSnapshot source,
            byte[] sourceHash, LiveTranslationChangePlan changePlan, bool layoutRecovery = false)
        {
            if (semanticOwner is { IsCompleted: false })
            {
                InvalidateChanged(source);
                ReportStatus("等待上一项识别退出 · 保留已确认区域");
                await _delay(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
                return;
            }
            var firstViewport = processedSource is null;
            if (firstViewport)
                Interlocked.Increment(ref _viewportGeneration);
            else if (changePlan.IsViewportReplacement && !_scheduleRegions)
                InvalidateViewport(source);

            // One crop owns one worker and one source version. Unprocessed windows
            // stay dirty in processedSource and are selected on the next capture.
            // No region can grow an unbounded queue behind the OCR semaphore.
            var fullWindow = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var selectedWindow = _scheduleRegions && !firstViewport
                && !layoutRecovery && !retryPartialViewport && !retryClippedRegion && changePlan.Windows.Count > 0
                ? regionScheduler.Select(changePlan.Windows, processedRegions)
                : fullWindow;
            IReadOnlyList<Rectangle> windows = [selectedWindow];
            var regional = selectedWindow != fullWindow;
            var regionWork = new LiveTranslationRegionWork(selectedWindow,
                Convert.ToHexString(regional ? source.Hash(selectedWindow) : sourceHash));
            var identity = new LiveTranslationWorkIdentity(
                Interlocked.Increment(ref _captureId),
                Interlocked.Increment(ref _pipelineId),
                ViewportGeneration);
            // Starting work cannot supersede a queued clear or retained display.
            // Display generation changes only when the display changes or stops.
            ReportStatus("正在识别并机翻…");
            var workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var workerBitmap = regional
                ? bitmap.Clone(selectedWindow, PixelFormat.Format32bppArgb) : new Bitmap(bitmap);
            var workerBitmapDisposed = 0;
            void DisposeWorkerBitmap()
            {
                if (Interlocked.Exchange(ref workerBitmapDisposed, 1) == 0) workerBitmap.Dispose();
            }
            var translating = Task.Run(async () =>
            {
                using var scope = LiveTranslationWorkContext.Push(identity);
                var frame = await _translate(workerBitmap, workerCancellation.Token).ConfigureAwait(false);
                return regional ? LiveTranslationFrameCoordinates.Offset(frame,
                    selectedWindow.X, selectedWindow.Y) : frame;
            }, workerCancellation.Token);
            var detachedWorker = false;
            var staleViewport = false;
            LiveTranslationSemanticEvidence? workerSourceEvidence = null;
            try
            {
                Diagnostic?.Invoke(this, new("pipeline_started", identity,
                    LiveTranslationViewportResultState.Pending));
                while (!translating.IsCompleted)
                {
                    using var pollCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                    if (await Task.WhenAny(translating, Task.Delay(TimeSpan.FromMilliseconds(150), _timeProvider, pollCancellation.Token)).ConfigureAwait(false)
                        == translating)
                    {
                        pollCancellation.Cancel();
                        break;
                    }
                    token.ThrowIfCancellationRequested();
                    using var probe = Capture(out var probeSource);
                    if (identity.ViewportGeneration != ViewportGeneration)
                    {
                        // Exact source pixels already moved the visible objects.
                        // An older worker cannot replace their new coordinates.
                        staleViewport = true;
                        workerCancellation.Cancel();
                        break;
                    }
                    // Exact equality already certifies the worker's source.
                    // Avoid queueing a competing OCR observation on the same
                    // recognition gate or delaying a completed translation.
                    if (source.HasSamePixels(probeSource))
                    {
                        // A previously displayed translation still needs to
                        // match these pixels while its replacement is pending.
                        InvalidateChanged(probeSource);
                        continue;
                    }
                    var probePlan = LiveTranslationChangePlanner.Analyze(source, probeSource, processedRegions);
                    var replacesViewport = probePlan.IsViewportReplacement;
                    LiveTranslationSemanticEvidence? probeEvidence = null;
                    if (replacesViewport && _verifySource is not null)
                    {
                        // Separate moving video bands can look like scrolling pixels.
                        // Compare this worker's actual source text and geometry before
                        // canceling; the previously displayed viewport may be unrelated.
                        workerSourceEvidence ??= (await ReadSemanticEvidenceAsync(bitmap, source, force: true)
                            .ConfigureAwait(false)).Evidence;
                        probeEvidence = (await ReadSemanticEvidenceAsync(probe, probeSource, force: true)
                            .ConfigureAwait(false)).Evidence;
                        // Queue timeout/failure is unknown, never evidence that
                        // the worker source was replaced. Extra OCR candidates in
                        // a video also cannot retire unrelated stable paragraphs.
                        replacesViewport = workerSourceEvidence is not null && probeEvidence is not null
                            && probeEvidence.ConfirmsViewportReplacement(workerSourceEvidence);
                        ReportCaptureDecision(new(replacesViewport ? "semantic_viewport_changed"
                            : workerSourceEvidence is null || probeEvidence is null
                                ? "semantic_unknown_during_worker" : "semantic_motion_during_worker", Interlocked.Read(ref _observationId),
                            Convert.ToHexString(probeSource.FullHash())));
                    }
                    if (!probePlan.IsIncidentalChange)
                    {
                        if (_verifySource is null || replacesViewport)
                            InvalidateChanged(probeSource);
                        else
                        {
                            var (checkedLatest, evidence) = probeEvidence is not null
                                ? (true, probeEvidence)
                                : await ReadSemanticEvidenceAsync(probe, probeSource).ConfigureAwait(false);
                            if (checkedLatest)
                                InvalidateChanged(probeSource,
                                    sameSourceText: evidence is null
                                        ? static _ => false : item =>
                                            evidence.MatchesStableGeometry(item, source, probeSource),
                                    latestEvidence: evidence);
                        }
                    }
                    if (replacesViewport)
                    {
                        staleViewport = true;
                        InvalidateViewport(probeSource);
                        workerCancellation.Cancel();
                        break;
                    }
                }

                if (staleViewport && !translating.IsCompleted
                    && await Task.WhenAny(translating, Task.Delay(_staleWorkerCancelTimeout, _timeProvider)).ConfigureAwait(false)
                        != translating)
                {
                    DetachWorker("stale-worker-cancel-timeout");
                    throw new LiveTranslationPipelineException("stale-worker-cancel-timeout");
                }

                LiveTranslationFrame completed;
                try
                {
                    completed = await translating.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (staleViewport && !token.IsCancellationRequested)
                {
                    Diagnostic?.Invoke(this, new("pipeline_completed", identity,
                        LiveTranslationViewportResultState.Stale));
                    previousHash = null;
                    return;
                }
                token.ThrowIfCancellationRequested();
                if (staleViewport)
                {
                    Diagnostic?.Invoke(this, new("pipeline_completed", identity,
                        LiveTranslationViewportResultState.Stale));
                    previousHash = null;
                    return;
                }

                if (regional && processedSource is not null
                    && LiveTranslationRegionScheduler.TouchesInteriorCropEdge(completed,
                        selectedWindow, source.Width, source.Height)
                    && processedSource.ChangedTiles(source, ignoreBackgroundShifts: true)
                        .Any(tile => !selectedWindow.Contains(tile)))
                {
                    // A line ending at an internal crop edge cannot certify the
                    // unseen suffix. Keep the baseline and retry a full selected
                    // viewport once, serially, rather than publishing half a line.
                    retryClippedRegion = true;
                    previousHash = null;
                    Diagnostic?.Invoke(this, new("pipeline_completed", identity,
                        LiveTranslationViewportResultState.Pending, errorCategory: "crop-edge-incomplete"));
                    ReportStatus("正在补全区域边缘的文字…");
                    return;
                }

                // The retained entries carry their own source pixels, so this does
                // not relabel an old translation with this crop's source version.
                var emptySource = completed.SourceRegions.Count == 0 && completed.LayoutItems.Count == 0
                    && completed.ExpectedLayoutCount == 0 && completed.ErrorCategory == "Scope:partial-or-failed";
                if (regional && emptySource)
                {
                    // Empty OCR in a crop confirms only the selected window.
                    // The normal regional merge/commit keeps sibling work dirty.
                    completed = completed with
                    {
                        ErrorCategory = "none",
                        ResultState = LiveTranslationViewportResultState.Ready,
                    };
                }
                LiveTranslationLayoutCache candidateCache;
                IReadOnlyList<InPlaceLayoutItem> exactAnchors;
                lock (displayGate)
                {
                    if (regional && displayedFrame is not null)
                        completed = LiveTranslationRegionScheduler.Merge(completed, displayedFrame,
                            displayed.RetainUnchanged(source).Items, selectedWindow,
                            displayedReading.RetainUnchanged(source).Items);
                    candidateCache = layoutCache.Fork();
                    exactAnchors = displayed.ExactUnchangedItems(source);
                }
                completed = candidateCache.Update(completed, windows, exactAnchors) with
                { WorkIdentity = identity, RegionWork = regionWork };
                using var currentBitmap = Capture(out var current);
                if (identity.ViewportGeneration != ViewportGeneration) return;
                if (!regional && emptySource)
                {
                    var stillEmpty = source.HasSamePixels(current);
                    if (!stillEmpty && _verifySource is not null)
                    {
                        var (_, evidence) = await ReadSemanticEvidenceAsync(currentBitmap, current, force: true)
                            .ConfigureAwait(false);
                        stillEmpty = evidence?.SameSourceStableGeometry([]) == true;
                    }
                    if (!stillEmpty)
                    {
                        previousHash = null;
                        Diagnostic?.Invoke(this, new("pipeline_completed", identity,
                            LiveTranslationViewportResultState.Stale));
                        return;
                    }
                    if (displayed.Count > 0 || displayedReading.Count > 0) InvalidateViewport();
                    displayedFrame = null;
                    processedRegions.Clear();
                    processedSource = current;
                    previousHash = current.FullHash();
                    pendingSemanticBackingRefresh = false;
                    retryPartialViewport = false;
                    retryChangedText = false;
                    retryClippedRegion = false;
                    ClearLayoutRecovery();
                    partialRetry.Reset();
                    LastErrorCategory = "none";
                    ReportCaptureDecision(new("empty_source_waiting", Interlocked.Read(ref _observationId),
                        Convert.ToHexString(previousHash)));
                    Diagnostic?.Invoke(this, new("pipeline_completed", identity,
                        LiveTranslationViewportResultState.Ready, errorCategory: "source-empty"));
                    ReportStatus("等待文字…");
                    return;
                }
                var candidate = LiveTranslationRegionWitness.Create(source, completed.LayoutItems);
                Func<InPlaceLayoutItem, bool>? sameSourceText = null;
                LiveTranslationSemanticEvidence? latestEvidence = null;
                if (_verifySource is not null
                    && !source.HasSamePixels(current))
                {
                    var (_, evidence) = await ReadSemanticEvidenceAsync(currentBitmap, current, force: true)
                        .ConfigureAwait(false);
                    // A slow verifier is still working, not a failed translation.
                    // If nothing can be shown by pixels alone, keep this result
                    // while sampling the newest viewport. Never make an exact
                    // sibling or a verified reading wait for unrelated OCR.
                    if (evidence is null && semanticOwner is not null && candidate.Count > 0
                        && candidate.ExactUnchangedItems(current).Count == 0
                        && LiveTranslationReadingWitness.Create(source, completed.ReadingCandidates.Count > 0
                            ? completed.ReadingCandidates : completed.ReadingItems).RetainUnchanged(current).Count == 0)
                    {
                        var waitingSince = ElapsedMilliseconds();
                        while (semanticOwner is { } pending && ElapsedMilliseconds() - waitingSince
                            < semanticUnknownMaximumWaitMilliseconds)
                        {
                            if (!pending.IsCompleted)
                                await Task.WhenAny(pending, Task.Delay(TimeSpan.FromMilliseconds(100), _timeProvider, token))
                                    .ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            using var refreshed = Capture(out current);
                            if (identity.ViewportGeneration != ViewportGeneration) return;
                            if (source.HasSamePixels(current) || candidate.ExactUnchangedItems(current).Count > 0) break;
                            InvalidateChanged(current);
                            if (!pending.IsCompleted) continue;
                            (_, evidence) = await ReadSemanticEvidenceAsync(refreshed, current, force: true)
                                .ConfigureAwait(false);
                        }
                    }
                    sameSourceText = evidence is null
                        ? static _ => false : item =>
                            evidence.MatchesStableGeometry(item, source, current);
                    latestEvidence = evidence;
                }
                var currentPlan = LiveTranslationChangePlanner.Analyze(source, current, completed.SourceRegions);
                if (!currentPlan.IsIncidentalChange || latestEvidence is not null)
                    InvalidateChanged(current, sameSourceText: sameSourceText, latestEvidence: latestEvidence);
                var commit = LiveTranslationViewportCommitPolicy.Commit(
                    source, current, completed.SourceRegions, candidate, completed,
                    sameSourceText, latestEvidence);
                if (commit.State == LiveTranslationViewportCommitState.Stale)
                {
                    InvalidateViewport(current);
                    Diagnostic?.Invoke(this, new("pipeline_completed", identity,
                        LiveTranslationViewportResultState.Stale, commit.Metrics));
                    // A rejected viewport cannot advance its OCR baseline.
                    previousHash = null;
                    return;
                }

                var resultState = commit.ResultState;
                var nextProcessedSource = regional && processedSource is not null
                    ? processedSource.UpdateRegions(source, windows) : source;
                var remainingPlan = LiveTranslationChangePlanner.Analyze(nextProcessedSource, source, completed.SourceRegions);
                var hasPendingRegionalWork = regional && remainingPlan.Windows.Count > 0 && !remainingPlan.IsIncidentalChange;
                var viewportResultState = hasPendingRegionalWork && resultState == LiveTranslationViewportResultState.Ready
                    ? LiveTranslationViewportResultState.AcceptablePartial : resultState;
                var resultError = commit.Quarantined.Count > 0 && completed.ErrorCategory == "none"
                    ? "layout-quarantined" : completed.ErrorCategory;
                var layoutOnlyFailure = completed.ErrorCategory.StartsWith("Layout:", StringComparison.Ordinal)
                    || completed.ErrorCategory == "none" && commit.Quarantined.Count > 0;
                Diagnostic?.Invoke(this, new("pipeline_completed", identity,
                    viewportResultState, commit.Metrics, resultError, commit.Quarantined));
                if (!LiveTranslationViewportResultPolicy.CanPresent(resultState)
                    && layoutRecovery && layoutOnlyFailure)
                {
                    // This scene has already received its one planner recovery.
                    // Keep the source visible and wait for a different capture;
                    // re-entering the generic exception path would clear the hash
                    // and retry the same impossible placement indefinitely.
                    lock (displayGate)
                    {
                        if (identity.ViewportGeneration != ViewportGeneration) return;
                        processedRegions.Clear();
                        processedRegions.AddRange(completed.SourceRegions);
                        processedSource = source;
                        previousHash = sourceHash;
                        lastLayoutRecoveryAttemptHash = sourceHash;
                        retryPartialViewport = false;
                        retryChangedText = false;
                        retryClippedRegion = false;
                        partialRetry.Reset();
                        LastErrorCategory = resultError;
                    }
                    ReportStatus("当前空间不足 · 保留原文，画面变化后重试");
                    return;
                }
                if (!LiveTranslationViewportResultPolicy.CanPresent(resultState))
                    throw new LiveTranslationPipelineException(
                        completed.ErrorCategory == "none" ? "viewport-result-failed" : completed.ErrorCategory);

                if (identity.ViewportGeneration != ViewportGeneration) return;
                lock (displayGate)
                {
                    if (identity.ViewportGeneration != ViewportGeneration) return;
                    // Witness refresh/quarantine may replace or remove items.
                    // The next candidate must stabilize against exactly this
                    // committed render snapshot, never the pre-commit layout.
                    candidateCache.Commit(commit.Witness.Items);
                    layoutCache = candidateCache;
                    displayed = commit.Witness;
                    displayedReading = commit.ReadingWitness;
                    pendingSemanticBackingRefresh = false;
                    displayedFrame = completed with
                    {
                        LayoutItems = displayed.Items,
                        ReadingItems = displayedReading.Items,
                        RejectedLayoutCount = commit.Metrics.RejectedLayouts,
                        ErrorCategory = resultError,
                        ResultState = viewportResultState,
                        Status = hasPendingRegionalWork ? "region-pending" : completed.Status,
                        WorkIdentity = identity,
                    };
                    processedRegions.Clear();
                    processedRegions.AddRange(completed.SourceRegions);
                    processedSource = nextProcessedSource;
                    previousHash = processedSource.FullHash();
                    retryClippedRegion = false;
                    var unresolvedLayoutRecovery = layoutRecovery && layoutOnlyFailure
                        && resultState == LiveTranslationViewportResultState.AcceptablePartial;
                    // Only a completed layout-only recovery consumes this
                    // capture's revalidation. OCR/transport failures can retry.
                    if (unresolvedLayoutRecovery) lastLayoutRecoveryAttemptHash = sourceHash;
                    else ClearLayoutRecovery();
                    retryPartialViewport = resultState == LiveTranslationViewportResultState.AcceptablePartial
                        && !unresolvedLayoutRecovery;
                    retryChangedText = false;
                    if (retryPartialViewport)
                    {
                        var delay = partialRetry.RecordPartial(_route);
                        ReportCaptureDecision(new("partial_retry_scheduled",
                            Interlocked.Read(ref _observationId), Convert.ToHexString(sourceHash),
                            ErrorCategory: $"retry-after-{delay.TotalSeconds:0}-seconds"));
                    }
                    else
                        partialRetry.Reset();
                    LastErrorCategory = resultError;
                    ReportStatus(hasPendingRegionalWork ? "部分区域已翻译 · 正在补全剩余区域" : "翻译完成 · 等待显示");
                    var presentationGeneration = Interlocked.Increment(ref _generation);
                    if (!token.IsCancellationRequested && identity.ViewportGeneration == ViewportGeneration)
                        PublishDisplayCandidate(new(displayedFrame, presentationGeneration));
                }
            }
            finally
            {
                if (!translating.IsCompleted && !detachedWorker)
                {
                    workerCancellation.Cancel();
                    if (await Task.WhenAny(translating, Task.Delay(_staleWorkerCancelTimeout, _timeProvider)).ConfigureAwait(false) == translating)
                    {
                        try { await translating.ConfigureAwait(false); } catch { }
                    }
                    else
                    {
                        var category = token.IsCancellationRequested ? "worker-cancel-timeout" : "stale-worker-cancel-timeout";
                        DetachWorker(category);
                        LastErrorCategory = category;
                        ReportStatus("会话已停止 · 后台任务尚未退出，暂不能重新开始");
                        if (!token.IsCancellationRequested) throw new LiveTranslationPipelineException(category);
                    }
                }
                if (!detachedWorker)
                {
                    DisposeWorkerBitmap();
                    workerCancellation.Dispose();
                }
            }

            void DetachWorker(string category)
            {
                detachedWorker = true;
                var cleanup = translating.ContinueWith(task =>
                {
                    _ = task.Exception;
                    DisposeWorkerBitmap();
                    workerCancellation.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                LiveTranslationWorkerRegistry.Register(cleanup);
                Diagnostic?.Invoke(this, new("pipeline_completed", identity,
                    LiveTranslationViewportResultState.Failed, errorCategory: category));
            }
        }

        void FollowVerifiedScroll(LiveTranslationPixelSnapshot current)
        {
            lock (displayGate)
            {
                if (token.IsCancellationRequested || displayedFrame is null || displayed.Count == 0) return;
                var projection = displayed.FollowVerticalMotion(current, token);
                if (!projection.HasMovement) return;

                var prior = displayedFrame;
                var movedRegions = projection.Objects.Where(pair => pair.Previous.SourceRegion is not null
                        && pair.Current.SourceRegion is not null)
                    .ToDictionary(pair => pair.Previous.SourceRegion!.Id, pair => pair.Current.SourceRegion!, StringComparer.Ordinal);
                var deltas = projection.Objects.Select(pair => (int)Math.Round(pair.Current.Bounds.Y - pair.Previous.Bounds.Y))
                    .Where(delta => delta != 0).Distinct().ToArray();
                var baseline = processedSource;
                VisualTextRegion? Project(VisualTextRegion region)
                {
                    if (movedRegions.TryGetValue(region.Id, out var mapped)) return mapped;
                    var bounds = Rectangle.FromLTRB((int)Math.Floor(region.Bounds.Left),
                        (int)Math.Floor(region.Bounds.Top), (int)Math.Ceiling(region.Bounds.Right),
                        (int)Math.Ceiling(region.Bounds.Bottom));
                    if (baseline is null) return null;
                    if (baseline.MatchesAt(current, bounds, 0, 0)) return region;
                    var candidates = deltas.Where(delta => baseline.MatchesAt(current, bounds, 0, delta)).ToArray();
                    if (candidates.Length != 1) return null;
                    return LiveTranslationFrameCoordinates.Translate(new("motion", "witnessed", [])
                        { SourceRegions = [region] }, 0, candidates[0]).SourceRegions[0];
                }
                var regions = prior.SourceRegions.Select(Project).OfType<VisualTextRegion>().ToArray();
                var byId = regions.ToDictionary(region => region.Id, StringComparer.Ordinal);
                var expected = (prior.ExpectedLayoutRegions ?? []).Select(region =>
                    byId.GetValueOrDefault(region.Id)).OfType<VisualTextRegion>().ToArray();
                var reading = displayedReading.Items.Where(item => byId.ContainsKey(item.Region.Id))
                    .Select(item => item with { Region = byId[item.Region.Id] }).ToArray();

                Interlocked.Increment(ref _viewportGeneration);
                DiscardDisplayCandidate();
                displayed = projection.Witness;
                layoutCache.CommitMapped(projection.Objects);
                displayedReading = LiveTranslationReadingWitness.Create(current, reading);
                displayedFrame = prior with
                {
                    LayoutItems = displayed.Items, SourceRegions = regions,
                    ReadingItems = displayedReading.Items, ReadingCandidates = displayedReading.Items,
                    ExpectedLayoutRegions = expected,
                    ExpectedLayoutCount = Math.Max(expected.Length, displayed.Count),
                    ExpectedPrimaryLayoutCount = expected.Count(region => region.Role is VisualTextRole.Body or VisualTextRole.Heading),
                    ExpectedPrimaryLayoutArea = expected.Where(region => region.Role is VisualTextRole.Body or VisualTextRole.Heading)
                        .Sum(region => region.Bounds.Width * region.Bounds.Height),
                    Status = "scroll-followed", ResultState = LiveTranslationViewportResultState.AcceptablePartial,
                    ErrorCategory = "region-pending",
                };
                processedRegions.Clear();
                processedRegions.AddRange(regions);
                // Keep the unprocessed source baseline. New exposed rows and
                // changed labels must still reach OCR; following old objects
                // cannot declare the rest of this capture processed.
                retryChangedText = true;
                ClearLayoutRecovery();
                pendingSemanticBackingRefresh = false;
                motionRevision++;
                var revision = Interlocked.Increment(ref _displayRevision);
                var generation = Interlocked.Increment(ref _generation);
                ReportCaptureDecision(new("scroll_followed", Interlocked.Read(ref _observationId),
                    Convert.ToHexString(current.FullHash()), projection.Objects.Count));
                if (!token.IsCancellationRequested)
                    PublishDisplayCandidate(new(displayedFrame, generation, ViewportGeneration, revision));
            }
        }

        void InvalidateViewport(LiveTranslationPixelSnapshot? current = null)
        {
            lock (displayGate)
            {
                ClearLayoutRecovery();
                Interlocked.Increment(ref _viewportGeneration);
                if (current is not null && (displayed.Count > 0 || displayedReading.Count > 0))
                {
                    displayed = displayed.RetainUnchanged(current);
                    displayedReading = displayedReading.RetainUnchanged(current);
                    PublishDisplayed(current);
                    return;
                }
                displayed = LiveTranslationRegionWitness.Empty;
                layoutCache.Commit([]);
                displayedReading = LiveTranslationReadingWitness.Empty;
                displayedFrame = null;
                DiscardDisplayCandidate();
                Interlocked.Increment(ref _displayRevision);
                Interlocked.Increment(ref _generation);
                FrameInvalidated?.Invoke(this, EventArgs.Empty);
            }
        }

        void InvalidateChanged(LiveTranslationPixelSnapshot current,
            bool allowIncidentalOutsideText = false,
            Func<InPlaceLayoutItem, bool>? sameSourceText = null,
            LiveTranslationSemanticEvidence? latestEvidence = null)
        {
            lock (displayGate)
            {
                var retained = sameSourceText is not null
                    ? displayed.RetainForViewportCommit(current, sameSourceText, processedRegions, latestEvidence)
                    : allowIncidentalOutsideText
                    ? displayed.AdvanceIncidentalChange(current)
                    : displayed.RetainUnchanged(current);
                var retainedReading=displayedReading.RetainUnchanged(current, latestEvidence);
                var readingChanged=!ReferenceEquals(retainedReading,displayedReading);
                displayedReading=retainedReading;
                if (ReferenceEquals(retained, displayed) && !readingChanged) return;
                if (retained.Count < displayed.Count)
                    layoutRecoveryPending = true;
                var onlyAdvancedOutsideText = allowIncidentalOutsideText
                    && retained.Count == displayed.Count;
                var samePresentation = retained.Count == displayed.Count
                    && retained.Items.Zip(displayed.Items)
                        .All(pair => ReferenceEquals(pair.First, pair.Second));
                var sameTextBackingOnly = sameSourceText is not null
                    && retained.Count == displayed.Count;
                displayed = retained;
                layoutCache.Commit(displayed.Items);
                if (!readingChanged && (onlyAdvancedOutsideText || samePresentation)) return;
                if (sameTextBackingOnly && !readingChanged)
                {
                    if (ElapsedMilliseconds() - lastSemanticBackingPublishedAt
                        < semanticBackingPublishIntervalMilliseconds)
                    {
                        pendingSemanticBackingRefresh = true;
                        return;
                    }
                    lastSemanticBackingPublishedAt = ElapsedMilliseconds();
                }
                pendingSemanticBackingRefresh = false;
                PublishDisplayed(current);
            }
        }

        bool NeedsLayoutRecovery(byte[] sourceHash)
        {
            lock (displayGate)
                return layoutRecoveryPending && (lastLayoutRecoveryAttemptHash is null
                    || !sourceHash.AsSpan().SequenceEqual(lastLayoutRecoveryAttemptHash));
        }

        void ClearLayoutRecovery()
        {
            lock (displayGate)
            {
                layoutRecoveryPending = false;
                lastLayoutRecoveryAttemptHash = null;
            }
        }

        void FlushPendingSemanticBacking(LiveTranslationPixelSnapshot current)
        {
            lock (displayGate)
            {
                if (!pendingSemanticBackingRefresh
                    || ElapsedMilliseconds() - lastSemanticBackingPublishedAt
                        < semanticBackingPublishIntervalMilliseconds)
                    return;
                pendingSemanticBackingRefresh = false;
                lastSemanticBackingPublishedAt = ElapsedMilliseconds();
                PublishDisplayed(current);
            }
        }

        void PublishDisplayed(LiveTranslationPixelSnapshot current)
        {
            lock (displayGate)
            {
                layoutCache.Commit(displayed.Items);
                var revision = Interlocked.Increment(ref _displayRevision);
                var generation = Interlocked.Increment(ref _generation);
                if (displayedFrame is null)
                {
                    if (displayed.Count == 0 && displayedReading.Count == 0)
                    {
                        DiscardDisplayCandidate();
                        FrameInvalidated?.Invoke(this, EventArgs.Empty);
                    }
                    return;
                }
                var metrics = LiveTranslationViewportCommitPolicy.Measure(
                    current, displayedFrame, displayedFrame.LayoutItems.Count, displayed.Items);
                var state = LiveTranslationViewportResultPolicy.Classify(displayedFrame, metrics,displayedReading.Count);
                Diagnostic?.Invoke(this, new("viewport_invalidated", displayedFrame.WorkIdentity!,
                    state, metrics, displayedFrame.ErrorCategory));
                if (!LiveTranslationViewportResultPolicy.CanPresent(state))
                {
                    displayed = LiveTranslationRegionWitness.Empty;
                    layoutCache.Commit([]);
                    displayedReading = LiveTranslationReadingWitness.Empty;
                    displayedFrame = null;
                    DiscardDisplayCandidate();
                    FrameInvalidated?.Invoke(this, EventArgs.Empty);
                    return;
                }
                if (!token.IsCancellationRequested)
                {
                    displayedFrame = displayedFrame with { LayoutItems = displayed.Items,
                        ReadingItems=displayedReading.Items, ResultState = state };
                    PublishDisplayCandidate(new(displayedFrame, generation, ViewportGeneration, revision));
                }
            }
        }
    }
    public void Stop()
    {
        Interlocked.Increment(ref _generation);
        DiscardDisplayCandidate();
        if (!_stopSource.IsCancellationRequested)
        {
            _stopSource.Cancel();
            if(Interlocked.Exchange(ref _hasReadingItems,0)!=0)
                FrameInvalidated?.Invoke(this,EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
        _stopSource.Dispose();
    }

    private void SetState(LiveTranslationSessionState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ReportStatus(string status)
    {
        Status = status;
        try { StatusChanged?.Invoke(this, EventArgs.Empty); }
        catch { /* A status observer must not change translation or retries. */ }
    }

    private void ReportCaptureDecision(LiveTranslationCaptureDecision decision)
    {
        try { CaptureDecision?.Invoke(this, decision); }
        catch { /* A diagnostic observer must not change capture or retries. */ }
    }

    private static byte[] HashPixels(Bitmap source)
    {
        using var normalized = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(normalized)) graphics.DrawImageUnscaled(source, 0, 0);
        var bounds = new Rectangle(0, 0, normalized.Width, normalized.Height);
        var data = normalized.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(BitConverter.GetBytes(normalized.Width));
            hash.AppendData(BitConverter.GetBytes(normalized.Height));
            var row = new byte[normalized.Width * 4];
            for (var y = 0; y < normalized.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                hash.AppendData(row);
            }
            return hash.GetHashAndReset();
        }
        finally
        {
            normalized.UnlockBits(data);
        }
    }
}

internal static class LiveTranslationWorkerRegistry
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte> Workers = new();
    private static readonly System.Collections.Concurrent.ConcurrentQueue<Exception> CleanupFailures = new();
    private static readonly TimeSpan RestartGrace = TimeSpan.FromMilliseconds(500);
    internal static bool HasUnresolvedWorker =>
        !Workers.IsEmpty && Workers.Keys.Any(static worker => !worker.IsCompletedSuccessfully)
        || !CleanupFailures.IsEmpty;

    internal static async Task<bool> WaitForRetirementAsync(CancellationToken token, TimeSpan? observation = null)
    {
        if (!HasUnresolvedWorker) return true;
        if (!CleanupFailures.IsEmpty) return false;
        // A stopped session may still be unwinding cooperative OCR or startup
        // work. Give physical ownership a short chance to retire before refusing
        // restart. Waiting never cancels or admits a second worker over it.
        try { await Task.WhenAll(Workers.Keys).WaitAsync(observation ?? RestartGrace, token).ConfigureAwait(false); }
        catch (TimeoutException) { return !HasUnresolvedWorker; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return false; }
        return !HasUnresolvedWorker;
    }

    // Business cancellation/failure is observed after the native call returns.
    // Only physical resource cleanup determines retirement success.
    internal static async Task ObserveCleanupAsync(Task work, Task resourcesReleased)
    {
        try { await work.ConfigureAwait(false); }
        catch { /* The pipeline owns business status; its resources still must finish cleanup. */ }
        await resourcesReleased.ConfigureAwait(false);
    }
    internal static async Task DrainAsync()
    {
        while (!Workers.IsEmpty)
        {
            try { await Task.WhenAll(Workers.Keys).ConfigureAwait(false); }
            catch { /* Registration records actual cleanup failures before removing ownership. */ }
            await Task.Yield();
        }
        if (!CleanupFailures.IsEmpty) throw new AggregateException("live-worker-cleanup-failed", CleanupFailures);
    }

    internal static void Register(Task worker)
    {
        if (!Workers.TryAdd(worker, 0)) return;
        _ = worker.ContinueWith(static task => {
            if (task.Exception is { } error)
                foreach (var failure in error.Flatten().InnerExceptions) CleanupFailures.Enqueue(failure);
            else if (task.IsCanceled) CleanupFailures.Enqueue(new TaskCanceledException(task));
            Workers.TryRemove(task, out _);
        },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
