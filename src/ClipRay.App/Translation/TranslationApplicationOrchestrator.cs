using System.Drawing;
using System.Diagnostics;
using ClipRay.App.Ocr;

namespace ClipRay.App.Translation;

public enum TranslationPipelineStage
{
    None,
    Ocr,
    Scope,
    Credential,
    Translation,
    Layout,
}

public sealed record ApplicationTranslationOutcome(
    bool IsSuccess,
    TranslationPipelineStage FailureStage,
    string Status,
    IReadOnlyList<OcrTextBlock> OcrBlocks,
    IReadOnlyList<VisualTextRegion> Regions,
    IReadOnlyList<TranslationResult> Results,
    IReadOnlyList<InPlaceLayoutItem> LayoutItems,
    IReadOnlyList<InPlaceLayoutRejection>? LayoutRejections = null,
    TranslationExecutionTrace? ExecutionTrace = null);

public sealed record TranslationExecutionTrace(
    TranslationRouteKind RequestedRoute,
    int FallbackAttemptedCount,
    int RecoveredCount,
    int FailedCount);

public sealed record TranslationBatchOutcome(
    IReadOnlyList<TranslationResult> Results,
    TranslationExecutionTrace Trace);

public sealed record OverlayTranslationCheckpoint(string TargetLanguage, ApplicationTranslationOutcome Outcome);

public sealed record TranslationPipelineTelemetry(
    long OcrMilliseconds,
    long TranslationMilliseconds,
    long LayoutMilliseconds,
    long TotalMilliseconds)
{
    // OcrMilliseconds retains its historical recognition + grouping meaning.
    public long RecognitionMilliseconds { get; init; }
    public long GroupingMilliseconds => Math.Max(0, OcrMilliseconds - RecognitionMilliseconds);
    public long BackgroundPreparationMilliseconds { get; init; }
    public long ProviderMilliseconds { get; init; }
    public OcrStageTiming? OcrStages { get; init; }
}

public sealed record WorkbenchRecognitionOutcome(bool IsSuccess, string Status,
    IReadOnlyList<OcrTextBlock> Blocks, IReadOnlyList<VisualTextRegion> Regions);

public sealed class TranslationApplicationOrchestrator
{
    // Continuous live capture keeps the platform's normal background scheduling.
    internal InteractiveTranslationWork? InteractiveWork { get; init; } = InteractiveTranslationWork.Current;

    private readonly Func<Bitmap, CancellationToken, Task<OcrRecognitionResult>> _recognize;
    private readonly Func<TranslationRouteKind, IReadOnlyList<TranslationRequest>, CancellationToken,
        Task<TranslationBatchOutcome>> _translate;
    private readonly Func<Bitmap, IReadOnlyList<VisualTextRegion>, IReadOnlyList<TranslationResult>,
        IReadOnlyList<InPlaceLayoutItem>>? _buildLayout;

    public TranslationApplicationOrchestrator(
        Func<Bitmap, CancellationToken, Task<OcrRecognitionResult>> recognize,
        Func<TranslationRouteKind, IReadOnlyList<TranslationRequest>, CancellationToken,
            Task<TranslationBatchOutcome>> translate,
        Func<Bitmap, IReadOnlyList<VisualTextRegion>, IReadOnlyList<TranslationResult>,
            IReadOnlyList<InPlaceLayoutItem>>? buildLayout = null)
    {
        _recognize = recognize ?? throw new ArgumentNullException(nameof(recognize));
        _translate = translate ?? throw new ArgumentNullException(nameof(translate));
        _buildLayout = buildLayout;
    }

    public TranslationApplicationOrchestrator(
        Func<Bitmap, CancellationToken, Task<OcrRecognitionResult>> recognize,
        Func<TranslationRouteKind, IReadOnlyList<TranslationRequest>, CancellationToken,
            Task<IReadOnlyList<TranslationResult>>> translate,
        Func<Bitmap, IReadOnlyList<VisualTextRegion>, IReadOnlyList<TranslationResult>,
            IReadOnlyList<InPlaceLayoutItem>>? buildLayout = null)
        : this(
            recognize,
            async (route, requests, cancellationToken) => new TranslationBatchOutcome(
                await translate(route, requests, cancellationToken).ConfigureAwait(false),
                new TranslationExecutionTrace(route, 0, 0, 0)),
            buildLayout)
    {
    }

    public async Task<WorkbenchRecognitionOutcome> RecognizeWorkbenchAsync(Bitmap source,
        Func<IReadOnlyList<OcrTextBlock>, IReadOnlyList<OcrTextBlock>> scope,
        CancellationToken cancellationToken, string? windowsLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();
        using var work = InteractiveWork?.Enter();
        using var explicitOcr = windowsLanguage is null ? null : OcrService.CreateForWindowsLanguage(windowsLanguage);
        var ocr = explicitOcr is null
            ? await _recognize(source, cancellationToken).ConfigureAwait(false)
            : await explicitOcr.RecognizeAsync(source, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ocr.IsSuccess) return new(false, ocr.Status, ocr.Blocks, []);
        var blocks = scope(ocr.Blocks);
        if (blocks.Count == 0) return new(false, "ocr-empty", blocks, []);
        return new(true, "completed", blocks, VisualTextRegionBuilder.BuildCore(blocks, source, InteractiveWork, cancellationToken));
    }

    // One request binds the provider's positional result to one stable region identity.
    // Siblings remain in the layout input to preserve surrounding geometry and scene hints.
    public async Task<WorkbenchTranslationOutput> TranslateWorkbenchRegionAsync(Bitmap source,
        WorkbenchTranslationInput input, IReadOnlyList<VisualTextRegion> siblings,
        CancellationToken cancellationToken)
    {
        var regions = siblings.Where(region => region.Id != input.Region.Id).Prepend(input.Region).ToArray();
        if (regions.Select(region => region.Id).Distinct(StringComparer.Ordinal).Count() != regions.Length)
            throw new ArgumentException("Region identities must be unique.", nameof(siblings));
        var template = VisualTranslationRequestFactory.Create(regions, input.TargetLanguage, DeepSeekModels.Flash)[0];
        var request = new TranslationRequest(input.SourceLanguage, input.TargetLanguage, template.OcrText,
            template.Model, template.TextKind, template.Scene, template.TranslationHint)
            { SourceSpans = template.SourceSpans };
        cancellationToken.ThrowIfCancellationRequested();
        var batch = await _translate(input.Route, [request], cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (batch.Results.Count != 1)
            return new(input.RegionId, new(false, "", "translation-count-mismatch"));
        var result = batch.Results[0];
        if (!result.IsSuccess || result.Status == "machine-preserved"
            || string.IsNullOrWhiteSpace(result.Text)
            || string.Equals(result.Text.Trim(), input.Region.SourceText.Trim(), StringComparison.Ordinal))
            return new(input.RegionId, result);
        // Account/identity rows can contain badges that OCR geometry does not describe.
        // Keep their pixels intact while still exposing the requested translation as text.
        if (request.TextKind == TranslationTextKind.IdentityMetadata)
            return new(input.RegionId, result, LayoutFailure: "identity-pixels-preserved");
        var results = regions.Select((region, index) => index == 0 ? result
            : new TranslationResult(true, region.SourceText, "machine-preserved")).ToArray();
        try
        {
            using var work = InteractiveWork?.Enter();
            var plan = _buildLayout is null ? InPlaceLayoutService.BuildRegionPlan(source, regions, results)
                : new InPlaceLayoutPlan(_buildLayout(source, regions, results), []);
            cancellationToken.ThrowIfCancellationRequested();
            var matching = plan.Items.Where(item => item.SourceRegion?.Id == input.Region.Id).ToArray();
            return matching.Length == 1
                ? new(input.RegionId, result, matching[0])
                : new(input.RegionId, result, LayoutFailure: plan.Rejections.FirstOrDefault(item => item.Region == 1)?.Reason ?? "layout-unavailable");
        }
        catch (OperationCanceledException) { throw; }
        catch { return new(input.RegionId, result, LayoutFailure: "layout-failed"); }
    }

    public Task<ApplicationTranslationOutcome> ExecuteAsync(
        Bitmap source,
        TranslationRouteKind route,
        string targetLanguage,
        Func<IReadOnlyList<OcrTextBlock>, IReadOnlyList<OcrTextBlock>> scope,
        CancellationToken cancellationToken) =>
        ExecuteAsync(source, route, targetLanguage, scope, progress: null, telemetry: null, cancellationToken);

    public Task<ApplicationTranslationOutcome> ExecuteAsync(
        Bitmap source,
        TranslationRouteKind route,
        string targetLanguage,
        Func<IReadOnlyList<OcrTextBlock>, IReadOnlyList<OcrTextBlock>> scope,
        Action<TranslationPipelineStage>? progress,
        CancellationToken cancellationToken)
        => ExecuteAsync(source, route, targetLanguage, scope, progress, telemetry: null, cancellationToken);

    public async Task<ApplicationTranslationOutcome> ExecuteAsync(
        Bitmap source,
        TranslationRouteKind route,
        string targetLanguage,
        Func<IReadOnlyList<OcrTextBlock>, IReadOnlyList<OcrTextBlock>> scope,
        Action<TranslationPipelineStage>? progress,
        Action<TranslationPipelineTelemetry>? telemetry,
        CancellationToken cancellationToken,
        ApplicationTranslationOutcome? previousOutcome = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(scope);
        var total = Stopwatch.StartNew();
        long ocrMilliseconds = 0;
        long recognitionMilliseconds = 0;
        OcrStageTiming? ocrStages = null;
        long preparationMilliseconds = 0;
        long providerMilliseconds = 0;
        SourceMeasurementScope? measurements = null;
        long translationMilliseconds = 0;
        long layoutMilliseconds = 0;

        ApplicationTranslationOutcome Complete(ApplicationTranslationOutcome outcome)
        {
            total.Stop();
            try
            {
                telemetry?.Invoke(new TranslationPipelineTelemetry(
                    ocrMilliseconds,
                    translationMilliseconds,
                    layoutMilliseconds,
                    total.ElapsedMilliseconds)
                {
                    RecognitionMilliseconds = recognitionMilliseconds,
                    BackgroundPreparationMilliseconds = preparationMilliseconds,
                    ProviderMilliseconds = providerMilliseconds,
                    OcrStages = ocrStages
                });
            }
            catch
            {
                // Telemetry must never affect the translation result.
            }
            return outcome;
        }

        var stage = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        using var preparation = InteractiveWork?.Enter();
        var recovering = previousOutcome is { Regions.Count: > 0 }
            && previousOutcome.Regions.Count == previousOutcome.Results.Count
            && previousOutcome.Results.Any(static result => !result.IsSuccess);
        IReadOnlyList<OcrTextBlock> blocks;
        IReadOnlyList<VisualTextRegion> regions;
        if (recovering)
        {
            blocks = previousOutcome!.OcrBlocks;
            regions = previousOutcome.Regions;
        }
        else
        {
            progress?.Invoke(TranslationPipelineStage.Ocr);
            var ocr = await _recognize(source, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            recognitionMilliseconds = ocrMilliseconds = stage.ElapsedMilliseconds;
            ocrStages = ocr.Timing;
            TranslationPipelineTrace.RecordProjected("ocr_completed", () => new
            {
                ocr.IsSuccess, ocr.Status,
                blocks = ocr.Blocks.Select((block, index) => new
                {
                    index, block.Text, block.Bounds, block.Words
                }).ToArray()
            });
            if (!ocr.IsSuccess)
                return Complete(Failure(TranslationPipelineStage.Ocr, ocr.Status, ocr.Blocks));

            progress?.Invoke(TranslationPipelineStage.Scope);
            cancellationToken.ThrowIfCancellationRequested();
            blocks = scope(ocr.Blocks);
            TranslationPipelineTrace.RecordProjected("scope_completed", () => new
            {
                blocks = blocks.Select((block, index) => new
                {
                    index, block.Text, block.Bounds, block.Words
                }).ToArray()
            });
            if (blocks.Count == 0)
                return Complete(Failure(TranslationPipelineStage.Scope, "ocr-empty", blocks));

            using (InteractiveWork is { } work ? work.EnterCompute() : default)
            using (measurements = new SourceMeasurementScope())
                regions = VisualTextRegionBuilder.BuildCore(blocks, source, InteractiveWork, cancellationToken);
        }
        TranslationPipelineTrace.RecordProjected("regions_grouped", () => regions.Select((region, index) => new
        {
            index, region.Id, region.SourceText, region.Bounds,
            role = region.Role.ToString(), confidence = region.Confidence.ToString(),
            lines = region.Lines.Select(line => new { line.Text, line.Bounds, line.Words }).ToArray(),
            region.OriginalOcrWords, region.SharesParentOcrEvidence
        }).ToArray());
        if (regions.Count == 0)
            return Complete(Failure(TranslationPipelineStage.Scope, "ocr-empty", blocks));
        var requests = VisualTranslationRequestFactory.Create(regions, targetLanguage, DeepSeekModels.Flash);
        if (!recovering) ocrMilliseconds = stage.ElapsedMilliseconds;
        // Leave the original slots in the layout. Removing a leading icon can
        // change the classification and font weight of neighbouring labels.
        var results = recovering
            ? previousOutcome!.Results.Select(static result => result with { CostEstimate = null }).ToArray()
            : new TranslationResult[requests.Length];
        if (!recovering)
            for (var i = 0; i < regions.Count; i++)
                if (OcrColumnIcons.OwnsRegion(regions[i]))
                    results[i] = new(true, regions[i].SourceText, "source-preserved");
        var pending = Enumerable.Range(0, requests.Length)
            .Where(index => results[index]?.IsSuccess != true).ToArray();
        var pendingRequests = pending.Length == requests.Length ? requests : pending.Select(index => requests[index]).ToArray();
        TranslationPipelineTrace.RecordProjected("translation_requests", () => new
        {
            route = route.ToString(), target_language = targetLanguage,
            region_ids = pending.Select(index => regions[index].Id).ToArray(),
            requests = TranslationPipelineTrace.ProjectRequests(pendingRequests)
        });
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Invoke(TranslationPipelineStage.Translation);
        stage.Restart();
        async Task<TranslationBatchOutcome> TranslatePendingAsync()
        {
            if (pending.Length == 0) return new([], new(route, 0, 0, 0));
            var translated = await _translate(route, pendingRequests, cancellationToken).ConfigureAwait(false);
            providerMilliseconds = stage.ElapsedMilliseconds;
            return translated;
        }

        var pendingTranslation = TranslatePendingAsync();
        InPlaceLayoutService.PreparedPixels?[]? prepared = null;
        if (_buildLayout is null && !recovering && !pendingTranslation.IsCompleted)
        {
            // Join before any caller can dispose the image. A speculative failure
            // falls back to ordinary composition after collecting provider usage.
            prepared = await Task.Run(() =>
            {
                var clock = Stopwatch.StartNew();
                try
                {
                    using var compute = InteractiveWork is { } work ? work.EnterCompute() : default;
                    using var scope = new SourceMeasurementScope(measurements);
                    return InPlaceLayoutService.PrepareIsolated(source, regions, requests, cancellationToken, pendingTranslation);
                }
                catch (Exception) { return null; }
                finally { preparationMilliseconds = clock.ElapsedMilliseconds; }
            }).ConfigureAwait(false);
        }
        // End the CPU burst before waiting for the network or a model worker.
        // The using declaration also covers all early returns and cancellations.
        preparation?.Dispose();
        var translation = await pendingTranslation.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var countMismatch = translation.Results.Count != pending.Length;
        for (var index = 0; index < pending.Length; index++)
        {
            var originalIndex = pending[index];
            var result = countMismatch
                ? new TranslationResult(false, string.Empty, "translation-count-mismatch")
                : translation.Results[index];
            // Requests join OCR line breaks. A genuine preservation must map
            // back to the original physical lines, never redraw reflowed text.
            results[originalIndex] = result.SemanticOutcome == TranslationSemanticOutcome.IntentionallyPreserved
                && string.Equals(result.Text, requests[originalIndex].OcrText, StringComparison.Ordinal)
                    ? result with { Text = regions[originalIndex].SourceText }
                    : result;
        }
        TranslationPipelineTrace.RecordProjected("translation_outputs", () => new
        {
            results = TranslationPipelineTrace.ProjectResults(results), translation.Trace
        });
        translationMilliseconds = stage.ElapsedMilliseconds;
        var failureStatus = countMismatch ? "translation-count-mismatch" : "translation-failed";
        if (recovering && pending.All(index => !results[index].IsSuccess))
            return Complete(previousOutcome! with
            {
                IsSuccess = false,
                FailureStage = TranslationPipelineStage.Translation,
                Status = failureStatus,
                Results = results,
                ExecutionTrace = translation.Trace,
            });
        if (!recovering && pending.Length > 0 && pending.All(index => !results[index].IsSuccess))
            return Complete(new(false, TranslationPipelineStage.Translation, failureStatus,
                blocks, regions, results, [], ExecutionTrace: translation.Trace));

        IReadOnlyList<InPlaceLayoutItem> layout;
        IReadOnlyList<InPlaceLayoutRejection> layoutRejections = [];
        try
        {
            using var layoutWork = InteractiveWork?.Enter();
            using var compute = InteractiveWork is { } layoutOwner ? layoutOwner.EnterCompute() : default;
            progress?.Invoke(TranslationPipelineStage.Layout);
            stage.Restart();
            if (_buildLayout is null)
            {
                using var measurementScope = new SourceMeasurementScope(measurements);
                var plan = InPlaceLayoutService.BuildRegionPlan(source, regions, results, requests, prepared);
                layout = plan.Items;
                layoutRejections = plan.Rejections;
            }
            else
            {
                layout = _buildLayout(source, regions, results);
            }
            cancellationToken.ThrowIfCancellationRequested();
            layoutMilliseconds = stage.ElapsedMilliseconds;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            layoutMilliseconds = stage.ElapsedMilliseconds;
            return Complete(new(false, TranslationPipelineStage.Layout, "layout-failed", blocks, regions, results,
                recovering ? previousOutcome!.LayoutItems : [], ExecutionTrace: translation.Trace));
        }
        var success = results.All(static result => result.IsSuccess);
        var layoutComplete = _buildLayout is null
            ? InPlaceLayoutService.HasCompleteCoverage(regions, results, layout, layoutRejections)
            : layout.Count == InPlaceLayoutService.CountRequiredOverlays(regions, results);
        if (success && !layoutComplete)
        {
            return Complete(new(false, TranslationPipelineStage.Layout, "layout-incomplete", blocks, regions, results, layout, layoutRejections, translation.Trace));
        }
        return Complete(new(
            success,
            success ? TranslationPipelineStage.None : TranslationPipelineStage.Translation,
            success ? "completed" : failureStatus,
            blocks,
            regions,
            results,
            layout,
            layoutRejections,
            translation.Trace));
    }

    private static ApplicationTranslationOutcome Failure(
        TranslationPipelineStage stage,
        string status,
        IReadOnlyList<OcrTextBlock> blocks) =>
        new(false, stage, status, blocks, [], [], []);
}
