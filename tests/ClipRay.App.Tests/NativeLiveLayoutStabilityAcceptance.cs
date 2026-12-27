using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using ClipRay.App.LiveTranslation;
using ClipRay.App.Ocr;
using ClipRay.App.Overlay;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

// Generated ordinary file list -> native OCR/local provider -> actual session.
// The phase driver changes only captured pixels; it supplies no motion or OCR facts.
internal static class NativeLiveLayoutStabilityAcceptance
{
    private const int Width = 1040, Height = 470, RowTop = 160, RowStep = 48;
    private static readonly string[] Files = ["Project planning notes.txt", "Summer holiday pictures.txt",
        "Weekly meeting summary.txt", "Personal reading journal.txt", "Garden design ideas.txt", "Evening music collection.txt"];

    public static int Run(string[] args)
    {
        if (args.Length != 3) throw new ArgumentException("Expected output-root install-root.");
        var output = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(output);
        var evidence = new ConcurrentQueue<object>();
        var clock = Stopwatch.StartNew();
        string? error = null;
        try { Execute(output, Path.GetFullPath(args[2]), evidence, clock); }
        catch (Exception failure) { error = failure.ToString(); }
        File.WriteAllText(Path.Combine(output, "native-live-layout-stability.json"), JsonSerializer.Serialize(new {
            Passed = error is null, Error = error, ElapsedMilliseconds = clock.ElapsedMilliseconds,
            AppSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(LiveTranslationSession).Assembly.Location))),
            Scope = "Controlled native CommonMachine OCR/local provider/session and offscreen WPF raster; no physical foreground acceptance.",
            Evidence = evidence.ToArray()
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(error is null ? "NATIVE_LIVE_LAYOUT_STABILITY_ACCEPTANCE_PASSED"
            : "NATIVE_LIVE_LAYOUT_STABILITY_ACCEPTANCE_FAILED: " + error);
        return error is null ? 0 : 1;
    }

    private static void Execute(string output, string root, ConcurrentQueue<object> evidence, Stopwatch clock)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var gate = new SemaphoreSlim(1, 1);
        using var ocr = OcrService.CreateForCommonMachine();
        var model = MachineTranslationModelPaths.Resolve(root);
        using var process = new BundledMachineTranslationProcess(
            Path.Combine(root, "machine-translation", "runtime", "python.exe"),
            Path.Combine(AppContext.BaseDirectory, "machine-translation", "machine_translation_worker.py"),
            model, workerTimeout: TimeSpan.FromSeconds(20), keepAlive: true, startupTimeout: TimeSpan.FromSeconds(30));
        using var provider = new LocalMachineTranslationProvider(process,
            supportsCommonLanguages: MachineTranslationModelPaths.IsCommonLanguageModel(model));
        using var raster = new RasterThread();
        using var source0 = Source(0);
        using var source1 = Source(1);
        using var source2 = Source(2);
        Bitmap[] sources = [source0, source1, source2];
        for (var i = 0; i < sources.Length; i++) sources[i].Save(Path.Combine(output, $"source-{i}.png"), ImageFormat.Png);
        var phase = 0; var pipelines = 0; var recognitions = 0; var providerCalls = 0; var frames = 0;
        var skipCount = 0; var ready = false; var scrollSeen = false; var movedSeen = false;
        var phaseStartPipelines = 0; var phaseStartRecognitions = 0;
        var settledPipelines = 0; var settledFrames = 0;
        Exception? observerError = null;
        LiveTranslationFrame? initial = null, scrolled = null, edited = null;
        var initialRasterCompared = false;
        var displayedCandidates = new List<LiveTranslationFrameReadyEventArgs>();
        var providerMisses = new ConcurrentQueue<(int Phase, string Text)>();
        async Task<T> Native<T>(Func<Task<T>> work, CancellationToken token)
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try { return await work().ConfigureAwait(false); }
            finally { gate.Release(); }
        }
        var recognition = new LiveTranslationRecognitionCache(LiveTranslationRecognitionCache.CommonMachineProfile,
            new Size(Width, Height), (bitmap, token) => Native(async () => {
                Interlocked.Increment(ref recognitions);
                return await ocr.RecognizeAsync(bitmap, token).ConfigureAwait(false);
            }, token));
        var requestCache = new LiveTranslationRequestCache(async (route, requests, token) => {
            Interlocked.Increment(ref providerCalls);
            foreach (var request in requests) providerMisses.Enqueue((Volatile.Read(ref phase), request.OcrText));
            var results = await Native(() => provider.TranslateManyAsync(requests, token), token).ConfigureAwait(false);
            return new TranslationBatchOutcome(results, new(route, 0, 0, 0));
        }, diagnostic => evidence.Enqueue(new { Kind = "request_cache", Phase = Volatile.Read(ref phase), diagnostic }));
        var orchestrator = new TranslationApplicationOrchestrator(recognition.RecognizeAsync, requestCache.TranslateAsync);
        LiveTranslationSession? session = null;
        session = new(new Rectangle(0, 0, Width, Height), _ => new Bitmap(sources[Volatile.Read(ref phase)]),
            async (bitmap, token) => {
                var call = Interlocked.Increment(ref pipelines);
                var bounds = new PixelRect(0, 0, bitmap.Width, bitmap.Height);
                var result = await orchestrator.ExecuteAsync(bitmap, TranslationRouteKind.Machine, "简体中文",
                    blocks => SelectionCapturePolicy.ConstrainToSelection(blocks, bounds, bounds), token).ConfigureAwait(false);
                evidence.Enqueue(new { Kind = "pipeline", Phase = Volatile.Read(ref phase), Call = call,
                    result.IsSuccess, result.Status, result.OcrBlocks, result.Regions, result.Results,
                    result.LayoutItems, result.LayoutRejections, AtMilliseconds = clock.ElapsedMilliseconds });
                if (!result.IsSuccess)
                {
                    // The fixture cannot complete its selected rows without a
                    // usable provider result. Stop at this first precondition
                    // failure instead of throwing inside the session and
                    // accidentally exercising its business retry loop for 90s.
                    observerError ??= new InvalidOperationException("Native fixture source did not complete: "
                        + result.Status + "; " + string.Join(", ", result.Results.Where(item => !item.IsSuccess)
                            .Select(item => item.Status).Distinct()));
                    session!.Stop();
                    return LiveTranslationFrame.FromOutcome(TranslationRouteKind.Machine, result);
                }
                if (call == 1)
                {
                    raster.Invoke(() => {
                        using var single = TranslatedSelectionRenderer.Render(source0,
                            new(0, 0, Width, Height), result.LayoutItems);
                        single.Save(Path.Combine(output, "single-frame-initial.png"), ImageFormat.Png);
                    });
                    evidence.Enqueue(new { Kind = "initial_single_frame_typography", Items = result.LayoutItems.Select(item => new {
                        Source = item.SourceRegion?.SourceText ?? item.SourceBlock.Text, item.Text, item.Bounds,
                        item.PatchBounds, SourceSize = item.SourceStyle?.EstimatedFontSizePixels,
                        SourceGlyphHeight = item.SourceStyle?.GlyphHeightPixels,
                        FinalSize = item.TextLayout?.FontSizePixels, Baseline = item.TextLayout?.BaselineOffsetPixels,
                        SourceBaseline = item.SourceStyle?.BaselineOffsetPixels,
                        ColorArgb = item.ForegroundColor.ToArgb(), SourceColorArgb = item.SourceStyle?.ForegroundColor.ToArgb()
                    }) });
                }
                return LiveTranslationFrame.FromOutcome(TranslationRouteKind.Machine, result);
            }, TranslationRouteKind.Machine, validateLayoutRegions: true,
            verifySource: recognition.RecognizeAsync, scheduleRegions: true);
        using (session)
        {
            void Fail(Exception failure) { observerError ??= failure; session.Stop(); }
            session.CaptureDecision += (_, decision) => {
                try
                {
                    var current = Volatile.Read(ref phase);
                    evidence.Enqueue(new { Kind = "capture", Phase = current, decision, pipelines, recognitions,
                        providerCalls, frames, AtMilliseconds = clock.ElapsedMilliseconds });
                    if (decision.Kind == "scroll_followed")
                    {
                        Require(current == 1, "Unexpected scroll phase.");
                        scrollSeen = true;
                        Require(pipelines == phaseStartPipelines && recognitions == phaseStartRecognitions,
                            "Scroll projection waited for fresh OCR/pipeline work.");
                    }
                    if (!ready || decision.Kind != "unchanged_skipped") return;
                    Require(pipelines == settledPipelines && frames == settledFrames,
                        "Static identical captures triggered new layout/presentation.");
                    if (++skipCount < 3) return;
                    if (current == 2) { session.Stop(); return; }
                    ready = false; skipCount = 0;
                    phaseStartPipelines = pipelines; phaseStartRecognitions = recognitions;
                    Volatile.Write(ref phase, current + 1);
                }
                catch (Exception failure) { Fail(failure); }
            };
            session.FrameReady += (_, candidate) => {
                try
                {
                    Require(session.CanPresent(candidate), "Session offered an ineligible frame.");
                    var current = Volatile.Read(ref phase);
                    var frame = candidate.Frame;
                    frames++;
                    evidence.Enqueue(new { Kind = "frame", Phase = current, candidate.Generation, frame.Status,
                        frame.ResultState, frame.LayoutItems, frame.ReadingItems, frame.SourceRegions,
                        pipelines, recognitions, providerCalls, AtMilliseconds = clock.ElapsedMilliseconds });
                    File.WriteAllText(Path.Combine(output, $"frame-{current}-{candidate.Generation}.json"),
                        JsonSerializer.Serialize(frame, new JsonSerializerOptions { WriteIndented = true }));
                    raster.Invoke(() => {
                        using var rendered = TranslatedSelectionRenderer.Render(sources[current],
                            new(0, 0, Width, Height), frame.LayoutItems);
                        rendered.Save(Path.Combine(output, $"render-{current}-{candidate.Generation}.png"), ImageFormat.Png);
                    });
                    if (current == 0 && !initialRasterCompared)
                    {
                        using var single = new Bitmap(Path.Combine(output, "single-frame-initial.png"));
                        using var live = new Bitmap(Path.Combine(output, $"render-{current}-{candidate.Generation}.png"));
                        var differingPixels = 0;
                        for (var y = 0; y < Height; y++)
                        for (var x = 0; x < Width; x++)
                            if (single.GetPixel(x, y).ToArgb() != live.GetPixel(x, y).ToArgb()) differingPixels++;
                        evidence.Enqueue(new { Kind = "initial_static_live_raster_comparison", differingPixels });
                        Require(differingPixels == 0, "Initial single-frame/live WPF renders differ; inspect saved rasters and geometry.");
                        initialRasterCompared = true;
                    }
                    Require(frame.LayoutItems.All(item => item.TextLayout is { ShouldRender: true }), "An unrenderable layout was published.");
                    if (current == 1 && initial is not null && !movedSeen)
                    {
                        movedSeen = CheckMovement(initial, frame);
                        if (movedSeen) Require(pipelines == phaseStartPipelines && recognitions == phaseStartRecognitions,
                            "Moved old translations were first visible only after native work.");
                    }
                    if (current == 2 && scrolled is not null) CheckLocalUnchangedRows(scrolled, frame, requireChanged: false);
                    session.MarkDisplayApplied(candidate.Generation);
                    session.MarkDisplayPresented(candidate.Generation);
                    displayedCandidates.Add(candidate);
                    if (!CoversRows(frame)) return;
                    Require(frame.ReadingItems.Count == 0,
                        "Ordinary file rows/title/sidebar fell back to reading; retained in JSON, not silently excluded.");
                    if (current == 0) initial = frame;
                    if (current == 1)
                    {
                        Require(movedSeen, "No pre-OCR scroll-follow frame retained translated rows.");
                        Require(CheckMovement(initial!, frame), "Final OCR layout moved or resized an already followed row.");
                        scrolled = frame;
                    }
                    if (current == 2) { CheckLocalUnchangedRows(scrolled!, frame, requireChanged: true); edited = frame; }
                    ready = true; skipCount = 0; settledPipelines = pipelines; settledFrames = frames;
                }
                catch (Exception failure) { Fail(failure); }
            };
            session.StartAsync(budget.Token).GetAwaiter().GetResult();
            if (observerError is not null) throw observerError;
            Require(!budget.IsCancellationRequested, "90-second observation budget ended before all phases settled.");
            Require(initial is not null && scrolled is not null && edited is not null && scrollSeen && movedSeen,
                "Missing initial, scroll-follow, or local-edit evidence.");
            var misses = providerMisses.ToArray();
            evidence.Enqueue(new { Kind = "provider_misses", Requests = misses.Select(item => new { item.Phase, item.Text }) });
            Require(misses.Any(item => item.Phase == 2), "Edited row never reached the local provider.");
            var editMisses = misses.Where(item => item.Phase == 2).ToArray();
            var observedEditedSource = Normalize(string.Join(" ", Row(edited!, 2).Select(item => item.SourceRegion?.SourceText ?? item.SourceBlock.Text)));
            Require(editMisses.All(item => observedEditedSource.Contains(Normalize(item.Text), StringComparison.Ordinal)),
                "Local edit unnecessarily retransmitted unchanged source text to the local provider.");
            var stopped = (frames, pipelines, recognitions, providerCalls);
            Task.Delay(300).GetAwaiter().GetResult();
            Require(stopped == (frames, pipelines, recognitions, providerCalls)
                && displayedCandidates.All(candidate => !session.CanPresent(candidate)), "Late work/frame survived Stop.");
            evidence.Enqueue(new { Kind = "summary", frames, pipelines, recognitions, providerCalls,
                StaticUnchangedCapturesPerPhase = 3, scrollSeen, movedSeen, StopRejectsCandidates = true });
        }
    }

    private static InPlaceLayoutItem[] Row(LiveTranslationFrame frame, int index) => frame.LayoutItems
        .Where(item => item.SourceRegion is { } region && region.Bounds.Left >= 250 && region.Bounds.Left < 820
            && region.Bounds.Top >= RowTop + index * RowStep - 5 && region.Bounds.Bottom <= RowTop + index * RowStep + 40).ToArray();
    private static bool CoversRows(LiveTranslationFrame frame) => Enumerable.Range(0, 5).All(index => Row(frame, index).Length > 0)
        && frame.LayoutItems.Any(item => item.SourceRegion?.Bounds.Top < 90)
        && frame.LayoutItems.Any(item => item.SourceRegion is { Bounds.Left: < 200, Bounds.Top: > 100 });
    private static bool CheckMovement(LiveTranslationFrame before, LiveTranslationFrame after)
    {
        var checkedRows = 0;
        for (var row = 1; row < 5; row++)
        foreach (var old in Row(before, row))
        {
            var next = Row(after, row - 1).SingleOrDefault(item => item.Text == old.Text
                && item.SourceRegion?.SourceText == old.SourceRegion?.SourceText);
            if (next is null) continue;
            Require(Shift(old.Bounds, next.Bounds, -RowStep) && Shift(old.PatchBounds, next.PatchBounds, -RowStep)
                && SameMovedTypography(old.TextLayout, next.TextLayout, -RowStep) && old.ForegroundColor == next.ForegroundColor,
                "Scroll changed retained row geometry, font, baseline, or color: "
                    + JsonSerializer.Serialize(new { Source = old.SourceRegion?.SourceText,
                        Before = new { old.Bounds, old.PatchBounds, old.TextLayout, old.SourceStyle },
                        After = new { next.Bounds, next.PatchBounds, next.TextLayout, next.SourceStyle } }));
            checkedRows++;
        }
        foreach (var old in before.LayoutItems.Where(item => item.SourceRegion is { } region
            && (region.Bounds.Top < 90 || region.Bounds.Left < 200)))
        {
            var next = after.LayoutItems.SingleOrDefault(item => item.Text == old.Text
                && item.SourceRegion?.SourceText == old.SourceRegion?.SourceText);
            Require(next is not null && next.Bounds == old.Bounds && next.PatchBounds == old.PatchBounds
                && next.TextLayout == old.TextLayout, "Fixed title/sidebar moved during body scrolling.");
        }
        return checkedRows >= 3;
    }
    private static void CheckLocalUnchangedRows(LiveTranslationFrame before, LiveTranslationFrame after, bool requireChanged)
    {
        foreach (var old in before.LayoutItems.Where(item => !Row(before, 2).Contains(item)))
        {
            var next = after.LayoutItems.SingleOrDefault(item => item.SourceRegion?.SourceText == old.SourceRegion?.SourceText
                && item.SourceRegion?.Bounds == old.SourceRegion?.Bounds);
            Require(next is not null && next.Text == old.Text && next.Bounds == old.Bounds && next.PatchBounds == old.PatchBounds
                && next.TextLayout == old.TextLayout && next.ForegroundColor == old.ForegroundColor,
                "A local row edit disturbed an unrelated translated object.");
        }
        foreach (var old in Row(before, 2))
            Require(!Row(after, 2).Any(item => item.Text == old.Text), "Old translation remained over an edited source row.");
        if (requireChanged) Require(Row(after, 2).Length > 0 && Row(after, 2).Any(item =>
            !Row(before, 2).Any(old => old.SourceRegion?.SourceText == item.SourceRegion?.SourceText)),
            "Edited physical row never acquired new source/translation.");
    }

    private static bool SameMovedTypography(TranslationTextLayout? before, TranslationTextLayout? after, int dy)
    {
        if (before?.RenderPlan is not { } plan || after?.RenderPlan is not { } moved) return before == after;
        // The plan now carries absolute source/available geometry. Scroll MUST
        // move those facts while retaining the exact frozen glyph drawing.
        var expected = plan with { SourceAnchor = plan.SourceAnchor with { Y = plan.SourceAnchor.Y + dy },
            AvailableRegion = plan.AvailableRegion with { Y = plan.AvailableRegion.Y + dy } };
        return moved == expected && before with { RenderPlan = moved } == after;
    }
    private static string Normalize(string value) => string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();
    private static bool Shift(PixelRect old, PixelRect next, int dy) => old.Left == next.Left
        && old.Top + dy == next.Top && old.Width == next.Width && old.Height == next.Height;
    private static Bitmap Source(int phase)
    {
        var bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.White); g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var font = new Font("Segoe UI", 24, FontStyle.Regular, GraphicsUnit.Pixel);
        using var title = new Font("Segoe UI", 30, FontStyle.Bold, GraphicsUnit.Pixel);
        using var ink = new SolidBrush(Color.FromArgb(32, 45, 62));
        g.DrawString("Project documents", title, ink, 25, 25, StringFormat.GenericTypographic);
        // A supported UI label keeps this layout/motion oracle independent of
        // a short-word MT ambiguity. The original Documents provider failure is
        // retained in the task evidence and is not claimed fixed by this fixture.
        g.DrawString("Settings", font, ink, 25, 150, StringFormat.GenericTypographic);
        g.DrawString("Archives", font, ink, 25, 240, StringFormat.GenericTypographic);
        g.DrawLine(Pens.LightGray, 220, 110, 220, 440);
        for (var row = 0; row < 5; row++)
        {
            var index = row + (phase == 0 ? 0 : 1);
            var y = RowTop + row * RowStep;
            g.FillRectangle(Brushes.Teal, 248, y + 5, 16, 20);
            var text = phase == 2 && row == 2 ? "Updated household budget.txt" : Files[index];
            g.DrawString(text, font, ink, 280, y, StringFormat.GenericTypographic);
            g.DrawString("2026-11-05", font, ink, 865, y, StringFormat.GenericTypographic);
        }
        return bitmap;
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class RasterThread : IDisposable
    {
        private readonly BlockingCollection<Action> _queue = new();
        private readonly Thread _thread;
        public RasterThread() { _thread = new(() => { foreach (var action in _queue.GetConsumingEnumerable()) action(); })
            { IsBackground = true }; _thread.SetApartmentState(ApartmentState.STA); _thread.Start(); }
        public void Invoke(Action work)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(() => { try { work(); done.SetResult(); } catch (Exception error) { done.SetException(error); } });
            done.Task.GetAwaiter().GetResult();
        }
        public void Dispose() { _queue.CompleteAdding(); _thread.Join(); _queue.Dispose(); }
    }
}
