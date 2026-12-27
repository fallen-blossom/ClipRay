using System.Drawing;
using System.Diagnostics;
using System.IO;
using ClipRay.Core.Geometry;
using RapidOcrNet;
using SkiaSharp;
using ClipRay.App.Infrastructure;
using ClipRay.App.Translation;

namespace ClipRay.App.Ocr;

// All recognizers see the same complete detected line. Supplemental fragments
// cannot remove a primary line merely because a tiny box overlaps it.
internal sealed class CommonScriptOcrRuntime(bool includeKorean = false, Action<PixelRect, IReadOnlyList<ScriptOcrCandidate>>? observeCandidates = null,
    Action? initializeBackend = null, Func<SKBitmap, CancellationToken, IReadOnlyList<OcrWord>>? recognizeBackend = null,
    Action? releaseBackend = null, Action<OcrRuntimeStageTrace>? observeStage = null,
    Action<SKBitmap, RapidOcrOptions>? observeDetectorInput = null, bool screenCapture = false) : IOcrRuntime, IOcrWarmup, IDisposable, IAsyncDisposable
{
    internal static IReadOnlyList<string> RecognitionScripts { get; } = ["latin", "cjk"];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AsyncResourceLifetime _lifetime = new();
    private readonly OcrLineRecognitionCache _lineCache = new();
    private readonly OcrLineScheduling _scheduling = OcrExecutionPolicy.LineScheduling(
        Environment.ProcessorCount, screenCapture);
    private CompatibleOcrDetector? _detector;
    private readonly List<LineModel> _recognizers = [];
    private sealed record Recognition(IReadOnlyList<OcrWord> Words, IReadOnlyList<PixelRect> MissingLines);

    // The outer gate serializes all model creation and retirement. Parallel
    // recognition starts only after the sessions needed by this set are ready.
    private sealed class LineModel(string script, string path, string dictionary) : IDisposable
    {
        internal bool IsLoaded => _recognizer is not null;
        internal string Script => script;
        internal string ModelId => Path.GetFileName(path);
        private CompatibleOcrLineRecognizer? _recognizer;

        internal CompatibleOcrLineRecognizer Acquire(int threads)
        {
            if (_recognizer is not null) return _recognizer;
            using var options = OcrExecutionPolicy.CreateSessionOptions(threads);
            return _recognizer = new CompatibleOcrLineRecognizer(LocalPathPolicy.RequireLocal(path),
                LocalPathPolicy.RequireLocal(dictionary), options);
        }

        public void Dispose() => _recognizer?.Dispose();
    }

    private static CompatibleOcrDetector OpenDetector()
    {
        using var options = OcrExecutionPolicy.CreateSessionOptions();
        return new CompatibleOcrDetector(Path.Combine(AppContext.BaseDirectory, "models", "v5",
            "ch_PP-OCRv5_mobile_det.onnx"), options);
    }

    private void Initialize(bool needDetector)
    {
        if (initializeBackend is not null) { initializeBackend(); return; }
        if (_recognizers.Count > 0)
        {
            if (needDetector) _detector ??= OpenDetector();
            return;
        }
        NativeRuntimePrivacy.Initialize();
        var v5 = Path.Combine(AppContext.BaseDirectory, "models", "v5");
        var cjk = RapidOcrModelPaths.ResolveForRuntime();
        var korean = includeKorean ? KoreanRapidOcrModelPaths.ResolveForRuntime() : null;
        CompatibleOcrDetector? detector = null;
        try
        {
            _recognizers.Add(new("latin", Path.Combine(v5, "latin_PP-OCRv5_rec_mobile_infer.onnx"),
                Path.Combine(v5, "ppocrv5_latin_dict.txt")));
            _recognizers.Add(new("cjk", cjk.Recognizer, cjk.Dictionary));
            if (korean is not null) _recognizers.Add(new("korean", korean.Recognizer, korean.Dictionary));
            // The detector and first reader have independent sessions. Join
            // both before publishing the runtime, including failed startup.
            if (needDetector && Environment.ProcessorCount >= 8)
                Parallel.Invoke(() => detector = OpenDetector(), () => _recognizers[0].Acquire(_scheduling.SessionThreads));
            else
            {
                if (needDetector) detector = OpenDetector();
                _recognizers[0].Acquire(_scheduling.SessionThreads);
            }
            _detector = detector;
        }
        catch
        {
            detector?.Dispose();
            foreach (var entry in _recognizers) entry.Dispose();
            _recognizers.Clear();
            throw;
        }
    }

    public async Task<IReadOnlyList<OcrWord>> RecognizeAsync(Bitmap bitmap, CancellationToken cancellationToken)
    {
        using var admission = _lifetime.Enter();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        cancellationToken = linked.Token;
        var phase = Stopwatch.StartNew();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            observeStage?.Invoke(new("runtime-wait", phase.Elapsed.TotalMilliseconds));
            cancellationToken.ThrowIfCancellationRequested();
            var result = await Task.Run(() =>
            {
                phase.Restart();
                using var work = screenCapture ? InteractiveTranslationWork.Current.EnterCompute() : default;
                using var inverted = OcrPolarityPlan.ShouldInvert(bitmap) ? OcrPolarityPlan.Invert(bitmap) : null;
                using var image = OcrBitmapPixels.Copy(inverted ?? bitmap, cancellationToken);
                observeStage?.Invoke(new("polarity-pixel-copy", phase.Elapsed.TotalMilliseconds));
                phase.Restart();
                var rows = screenCapture && recognizeBackend is null ? UniformTextRows.Find(image, cancellationToken) : null;
                if (screenCapture) observeStage?.Invoke(new("uniform-row-scan", phase.Elapsed.TotalMilliseconds, rows?.Count ?? 0));
                phase.Restart();
                Initialize(needDetector: rows is null);
                observeStage?.Invoke(new("initialize", phase.Elapsed.TotalMilliseconds));
                cancellationToken.ThrowIfCancellationRequested();
                var read = recognizeBackend is null ? Recognize(image, rows, cancellationToken)
                    : new Recognition(recognizeBackend(image, cancellationToken), []);
                if (!screenCapture || read.Words.Count < 6 || cancellationToken.IsCancellationRequested) return read;
                return read with { Words = OcrColumnIcons.Mark(bitmap, read.Words, cancellationToken) };
            }, cancellationToken).ConfigureAwait(false);
            // A completed native read remains valid while its owner retires.
            // Cancellation still prevents any further fallback work.
            if (result.Words.Count == 0 || result.MissingLines.Count == 0) return result.Words;
            cancellationToken.ThrowIfCancellationRequested();
            phase.Restart();
            var fallbackWork = new OcrRegionalReview.FallbackWork();
            var recovered = await OcrRegionalReview.RecoverMissingAsync(bitmap, result.Words, result.MissingLines,
                new WindowsOcrRuntime(), cancellationToken, fallbackWork).ConfigureAwait(false);
            observeStage?.Invoke(new("recover-unread-lines", phase.Elapsed.TotalMilliseconds, result.MissingLines.Count)
            {
                RegionalFallbackCalls = fallbackWork.Calls,
                RegionalFallbackCropPixels = fallbackWork.CropPixels,
            });
            return recovered;
        }
        finally { _gate.Release(); }
    }

    private Recognition Recognize(SKBitmap image, IReadOnlyList<UniformTextRows.Row>? rows, CancellationToken token)
    {
        if (rows is not null)
        {
            var tentative = ReadLines(image, rows.Select(row => row.Crop).ToArray(), rows, token);
            if (tentative is not null) return tentative;
            token.ThrowIfCancellationRequested();
            observeStage?.Invoke(new("uniform-row-fallback", 0, rows.Count));
            Initialize(needDetector: true);
        }
        observeDetectorInput?.Invoke(image, CompatibleOcrDetector.Settings);
        var phase = Stopwatch.StartNew();
        var boxes = _detector!.Detect(image, token);
        observeStage?.Invoke(new("detect-boxes", phase.Elapsed.TotalMilliseconds, boxes.Count));
        token.ThrowIfCancellationRequested();
        var areas = boxes.Select(box => new SKRectI(Math.Max(0, box.BoxPoints.Min(p => p.X) - 2),
            Math.Max(0, box.BoxPoints.Min(p => p.Y) - 2),
            Math.Min(image.Width, box.BoxPoints.Max(p => p.X) + 3),
            Math.Min(image.Height, box.BoxPoints.Max(p => p.Y) + 3))).ToArray();
        return ReadLines(image, areas, null, token)!;
    }

    private Recognition? ReadLines(SKBitmap image, IReadOnlyList<SKRectI> areas,
        IReadOnlyList<UniformTextRows.Row>? uniform, CancellationToken token)
    {
        var tentative = uniform is not null;
        var phase = Stopwatch.StartNew();
        var crops = new List<SKBitmap>();
        var focused = new List<SKBitmap>();
        var bounds = new List<PixelRect>();
        try
        {
            foreach (var rect in areas)
            {
                token.ThrowIfCancellationRequested();
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                var crop = new SKBitmap();
                if (!image.ExtractSubset(crop, rect)) { crop.Dispose(); continue; }
                crops.Add(crop);
                bounds.Add(new(rect.Left, rect.Top, rect.Width, rect.Height));
            }
            observeStage?.Invoke(new("crop-lines", phase.Elapsed.TotalMilliseconds, crops.Count));
            if (tentative && crops.Count != areas.Count) return null;
            if (crops.Count == 0) return new([], []);
            var candidates = Enumerable.Range(0, crops.Count).Select(_ => new List<ScriptOcrCandidate>()).ToArray();
            var recognitionLines = Enumerable.Range(0, crops.Count).Select(_ => new Dictionary<string, TextLine>()).ToArray();
            phase.Restart();
            var pixels = crops.Select(crop => OcrLineRecognitionCache.Snapshot(crop, token)).ToArray();
            var representatives = OcrLineRecognitionCache.ExactRepresentatives(pixels);
            var missing = new List<int>();
            var reused = new bool[crops.Count];
            for (var i = 0; i < crops.Count; i++)
            {
                if (representatives[i] != i) continue;
                var cached = _lineCache.Find(pixels[i]);
                if (cached is null)
                {
                    missing.Add(i);
                    continue;
                }
                reused[i] = true;
                candidates[i].AddRange(cached.Candidates);
                foreach (var line in cached.Lines) recognitionLines[i].Add(line.Key, line.Value);
            }
            var inputs = crops.ToArray();
            foreach (var index in missing)
            {
                token.ThrowIfCancellationRequested();
                if (OcrLineCrop.Focus(crops[index], pixels[index], screenCapture) is not { } tight) continue;
                inputs[index] = tight;
                focused.Add(tight);
            }
            var cacheHits = representatives.Count(index => reused[index]);
            observeStage?.Invoke(new("recognition-cache", phase.Elapsed.TotalMilliseconds, cacheHits));
            observeStage?.Invoke(new("recognition-duplicate-crops", 0, crops.Count - cacheHits - missing.Count));

            observeStage?.Invoke(new("recognition-focus", 0, focused.Count));
            void ReadModels(IReadOnlyList<int> indices, int start, int modelCount)
            {
                var timer = Stopwatch.StartNew();
                var lines = new TextLine[modelCount][];
                var models = new CompatibleOcrLineRecognizer[modelCount];
                var total = indices.Count * modelCount;
                // A job owns its timing slot, and a session has one initializing
                // worker. Publish only aggregate durations after joining.
                var loadTimes = observeStage is null ? null : new double[_recognizers.Count];
                var lineTimes = observeStage is null ? null : new double[total];
                CompatibleOcrLineRecognizer Acquire(int index)
                {
                    var reader = _recognizers[index];
                    if (loadTimes is null || index == 0 || reader.IsLoaded)
                        return reader.Acquire(_scheduling.SessionThreads);
                    var started = Stopwatch.GetTimestamp();
                    var model = reader.Acquire(_scheduling.SessionThreads);
                    loadTimes[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    return model;
                }
                void Load(int model)
                {
                    token.ThrowIfCancellationRequested();
                    using var loading = screenCapture ? InteractiveTranslationWork.Current.EnterCompute() : default;
                    models[model] = Acquire(start + model);
                    lines[model] = new TextLine[indices.Count];
                }
                if (modelCount > 1 && Environment.ProcessorCount >= 8)
                    Parallel.For(0, modelCount, new ParallelOptions { CancellationToken = token }, Load);
                else
                    for (var model = 0; model < modelCount; model++) Load(model);

                // Start a supplemental session only once an actual reading
                // needs it. Other workers can keep processing the Latin queue.
                // Each worker owns at most one initialization, and the join
                // below precedes both supplemental inference and retirement.
                var nextReader = 0;
                var prefetch = screenCapture && start == 0 && indices.Count >= 8 && Environment.ProcessorCount >= 8
                    && _recognizers.Skip(1).Any(model => !model.IsLoaded);
                void ReadLine(int job)
                {
                    token.ThrowIfCancellationRequested();
                    using var slice = screenCapture ? InteractiveTranslationWork.Current.EnterCompute() : default;
                    var model = job % modelCount;
                    var line = job / modelCount;
                    var started = lineTimes is null ? 0 : Stopwatch.GetTimestamp();
                    var reading = models[model].GetTextLine(inputs[indices[line]]);
                    if (lineTimes is not null) lineTimes[job] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    lines[model][line] = reading;
                    if (!prefetch || Volatile.Read(ref nextReader) >= _recognizers.Count - 1) return;
                    var candidate = ScriptOcrCandidate.FromRecognition(
                        string.Concat(reading.Chars ?? []), reading.CharScores, "latin");
                    if (!ScriptOcrSelection.NeedsScriptReview(candidate, reading)) return;
                    var reader = Interlocked.Increment(ref nextReader);
                    token.ThrowIfCancellationRequested();
                    if (reader < _recognizers.Count) Acquire(reader);
                }
                var parallelism = _scheduling.ConcurrentLines;
                if (total > 1 && parallelism > 1)
                {
                    // Every call uses its own tensor/output and only reads its crop.
                    // Bound concurrent calls alongside each ONNX session's CPU pool.
                    foreach (var index in indices) inputs[index].SetImmutable();
                    var options = new ParallelOptions
                    {
                        MaxDegreeOfParallelism = parallelism,
                        CancellationToken = token,
                    };
                    if (screenCapture && _scheduling.SessionThreads == 1 && total > parallelism)
                    {
                        // The recognizer resizes each crop to a fixed height. Start
                        // the widest tensors first, then let each free worker take
                        // one more job. Preserve the model and source row indices.
                        var order = Enumerable.Range(0, indices.Count).OrderByDescending(line =>
                        {
                            var crop = inputs[indices[line]];
                            return (double)crop.Width / crop.Height;
                        }).ToArray();
                        var next = -1;
                        Parallel.For(0, parallelism, options, _ =>
                        {
                            using var worker = InteractiveTranslationWork.Current.EnterCompute();
                            int slot;
                            while ((slot = Interlocked.Increment(ref next)) < total)
                                ReadLine(order[slot / modelCount] * modelCount + slot % modelCount);
                        });
                    }
                    else Parallel.For(0, total, options, ReadLine);
                }
                else
                {
                    for (var job = 0; job < total; job++) ReadLine(job);
                }
                var stage = modelCount == 1 ? $"recognize-{_recognizers[start].Script}" : "recognize-script-review";
                observeStage?.Invoke(new(stage, timer.Elapsed.TotalMilliseconds, total));
                if (lineTimes is { Length: > 0 }) observeStage?.Invoke(new("line-max", lineTimes.Max()));
                if (loadTimes is { Length: > 0 }) observeStage?.Invoke(new("supplement-load-max", loadTimes.Max()));
                for (var model = 0; model < modelCount; model++)
                {
                    var script = _recognizers[start + model].Script;
                    for (var i = 0; i < indices.Count; i++)
                    {
                        var line = lines[model][i];
                        recognitionLines[indices[i]][script] = line;
                        var text = ScriptOcrSelection.RestoreReadingOrder(string.Concat(line.Chars ?? []), script);
                        candidates[indices[i]].Add(ScriptOcrCandidate.FromRecognition(text, line.CharScores, script));
                    }
                }
            }

            if (missing.Count > 0)
            {
                ReadModels(missing, 0, 1);
                var review = missing.Where(i => ScriptOcrSelection.NeedsScriptReview(
                    candidates[i][0], recognitionLines[i]["latin"])).ToArray();
                if (review.Length > 0) ReadModels(review, 1, _recognizers.Count - 1);
            }
            token.ThrowIfCancellationRequested();
            var selections = representatives.Select((first, i) => (Selection: ScriptOcrSelection.SelectWithReview(candidates[first], recognitionLines[first]),
                Bounds: bounds[i], Index: i, First: first))
                .Where(item => tentative || !screenCapture || !OcrSwitchShape.IsSwitch(image,
                    new SKRectI((int)item.Bounds.Left, (int)item.Bounds.Top, (int)item.Bounds.Right, (int)item.Bounds.Bottom),
                    candidates[item.First])).ToArray();
            if (tentative && selections.Any(item => !UniformTextRows.IsSupported(item.Selection.Candidate,
                recognitionLines[item.First], candidates[item.First]))) return null;
            foreach (var index in missing)
                _lineCache.Store(pixels[index], new(candidates[index].ToArray(), recognitionLines[index]));
            if (observeCandidates is not null)
                for (var i = 0; i < candidates.Length; i++) observeCandidates(bounds[i], candidates[representatives[i]].ToArray());
            var words = selections
                .Where(item => item.Selection.Candidate is not null).Select(item =>
                {
                    var choice = item.Selection.Candidate!;
                    var modelId = _recognizers.Single(entry => entry.Script == choice.Script).ModelId;
                    var evidence = OcrWordEvidence.FromScriptCandidate(choice, modelId) with
                    {
                        AlternativeText = item.Selection.AlternativeText,
                        RelativeInkBand = uniform?[item.Index].RelativeInk,
                    };
                    var nativeLine = recognitionLines[item.First][choice.Script];
                    var repair = choice.Script == "latin" ? OcrNativeFieldWhitespace.TryCreate(
                        crops[item.Index], item.Bounds, choice.Text, nativeLine, evidence) : null;
                    ClipRay.App.Translation.TranslationPipelineTrace.RecordProjected("ocr_ctc_line", () => new {
                        choice.Text, choice.Script, Bounds = item.Bounds,
                        nativeLine.Chars, nativeLine.CharCols, nativeLine.CharScores,
                        LineTxtLen = NativeOcrWordGeometry.ColumnSpan(nativeLine), nativeLine.ColCount, Repair = repair
                    });
                    return new OcrWord(choice.Text, item.Bounds, evidence)
                    {
                        IsDetectedLine = true,
                        NativeWhitespaceRepair = repair,
                        RecognitionWords = NativeOcrWordGeometry.FromCtcLine(nativeLine,
                            item.Bounds, choice.Text, evidence)
                    };
                }).ToArray();
            return new(words, selections.Where(item => item.Selection.Candidate is null).Select(item => item.Bounds).ToArray());
        }
        finally
        {
            foreach (var view in focused) view.Dispose();
            foreach (var crop in crops) crop.Dispose();
        }
    }

    public async Task WarmupAsync(CancellationToken token)
    {
        using var admission = _lifetime.Enter();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try { await Task.Run(() => Initialize(needDetector: true), linked.Token).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public void Dispose() => _ = DisposeAsync();
    public ValueTask DisposeAsync() => new(_lifetime.RetireAsync(() => Task.Run(() =>
    {
        if (releaseBackend is not null) releaseBackend();
        else
        {
            try { _detector?.Dispose(); }
            finally { foreach (var entry in _recognizers) entry.Dispose(); }
        }
        _detector = null; _recognizers.Clear(); _lineCache.Clear();
    })));
}
