using System.Text.RegularExpressions;

namespace ClipRay.App.Translation;

public sealed record MachineTranslationProcessRequest(
    string SourceLanguage,
    string TargetLanguage,
    IReadOnlyList<string> Texts,
    bool ReturnAlignments = false);

public sealed record MachineTranslationProcessResult(IReadOnlyList<string> Texts,
    TranslationExecutionEvidence? Evidence = null,
    IReadOnlyList<TranslationExecutionEvidence?>? TextEvidence = null,
    IReadOnlyList<IReadOnlyList<TranslationTextAlignment>>? TextAlignments = null);

public sealed class MachineTranslationRuntimeException(string status) : InvalidOperationException(status)
{
    public string Status { get; } = status;
}

public interface IMachineTranslationProcess
{
    Task<IReadOnlyList<string>> TranslateAsync(
        MachineTranslationProcessRequest request,
        CancellationToken cancellationToken);

    async Task<MachineTranslationProcessResult> TranslateWithEvidenceAsync(
        MachineTranslationProcessRequest request, CancellationToken cancellationToken) =>
        new(await TranslateAsync(request, cancellationToken).ConfigureAwait(false));
}

public sealed class LocalMachineTranslationProvider(IMachineTranslationProcess process,
    Action<string, string, TranslationInvariantMismatch>? onIntegrityFailure = null,
    bool supportsCommonLanguages = false,
    Action<string, string>? onProtectedFailure = null)
    : IMachineTranslationProvider, IDisposable, IAsyncDisposable
{
    private readonly IMachineTranslationProcess _process = process ?? throw new ArgumentNullException(nameof(process));
    private static readonly Dictionary<string,string> ControlTerms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Select effort"] = "选择推理强度",
        ["Less usage"] = "更低用量",
        ["High"] = "高",
    };
    private static readonly Regex CommitIdentifierPattern = new(
        @"^[0-9a-f]{7,40}$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex SocialCounterPattern = new(
        @"^(?:[OQIil|uUtThH]+\s*|\d+\s+)?\d+(?:[.,]\d+)?[KkMmBb]?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public async Task<IReadOnlyList<TranslationResult>> TranslateManyAsync(
        IReadOnlyList<TranslationRequest> requests,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0) return [];

        if (requests.Any(request => !(IsEnglish(request.SourceLanguage) || IsSimplifiedChinese(request.SourceLanguage)
            || supportsCommonLanguages && new[] { "ja", "ko", "fr", "de", "es", "ru", "pt", "it", "ar" }.Contains(WorkbenchLanguageOptions.Code(request.SourceLanguage)))
            || !IsSimplifiedChinese(request.TargetLanguage)))
        {
            return requests.Select(static _ =>
                new TranslationResult(false, string.Empty, "machine-language-pair-unavailable")).ToArray();
        }

        string ProcessLanguage(TranslationRequest request) => supportsCommonLanguages
            ? WorkbenchLanguageOptions.Code(request.SourceLanguage).ToLowerInvariant() : "en";
        var languageGroups = requests.Select((request, index) => (request, index)).GroupBy(item => ProcessLanguage(item.request)).ToArray();
        if (languageGroups.Length > 1)
        {
            var ordered = new TranslationResult[requests.Count];
            foreach (var group in languageGroups)
            {
                var members = group.ToArray();
                var translatedGroup = await TranslateManyAsync(members.Select(item => item.request).ToArray(), cancellationToken).ConfigureAwait(false);
                for (var index = 0; index < members.Length; index++) ordered[members[index].index] = translatedGroup[index];
            }
            return ordered;
        }
        var processLanguage = ProcessLanguage(requests[0]);

        string? ControlTranslation(TranslationRequest request)
        {
            if (request.TextKind != TranslationTextKind.UiControl
                || IsSimplifiedChinese(request.SourceLanguage)) return null;
            if (ControlTerms.TryGetValue(request.OcrText.Trim(), out var localTerm)) return localTerm;
            return request.Scene == "social_media"
                && LocalDeterministicTranslation.TryTranslateKnownUiTerm(request.OcrText, out var socialTerm)
                ? socialTerm : null;
        }
        var controlTranslations = requests.Select(ControlTranslation).ToArray();
        var controlIndices = Enumerable.Range(0, requests.Count)
            .Where(index => controlTranslations[index] is not null).ToHashSet();
        if (controlIndices.Count > 0)
        {
            var remaining = await TranslateManyAsync(requests.Where((_,index) => !controlIndices.Contains(index)).ToArray(),
                cancellationToken).ConfigureAwait(false);
            var next = 0;
            return requests.Select((request,index) => controlIndices.Contains(index)
                ? new TranslationResult(true,controlTranslations[index]!,"machine-completed")
                : remaining[next++]).ToArray();
        }

        var protectedTexts = requests
            .Select(static request => MachineProtectedTranslationText.Create(request.OcrText,
                request.TextKind is TranslationTextKind.Body or TranslationTextKind.Heading,
                LocalLmtLanguage.Normalize(request.SourceLanguage) == "Japanese"))
            .ToArray();
        var translatedSegments = protectedTexts
            .Select(static item => item.Segments.Select(static segment => segment.Text).ToArray())
            .ToArray();
        var workItems = protectedTexts
            .SelectMany((item, requestIndex) => item.Segments
                .Select((segment, segmentIndex) => new MachineTranslationWorkItem(
                    requestIndex,
                    segmentIndex,
                    segment.Text,
                    segment.ShouldTranslate && !ShouldPreserveWithoutModel(requests[requestIndex], item))))
            .Where(static item => item.ShouldTranslate)
            .ToArray();

        if (workItems.Length == 0)
        {
            return requests.Select((request, index) =>
                new TranslationResult(
                    true,
                    request.OcrText,
                    ShouldPreserveWithoutModel(request, protectedTexts[index]) ? "machine-preserved" : "machine-completed")).ToArray();
        }

        IReadOnlyList<string> translated;
        var executionEvidence = new TranslationExecutionEvidence?[workItems.Length];
        var textAlignments = new IReadOnlyList<TranslationTextAlignment>[workItems.Length];
        Array.Fill(textAlignments, Array.Empty<TranslationTextAlignment>());
        var returnAlignments = requests.Any(static request => request.SourceSpans.Count > 0);
        try
        {
            var response = await _process.TranslateWithEvidenceAsync(
                new MachineTranslationProcessRequest(
                    processLanguage,
                    "zh",
                    workItems.Select(static item => item.Text).ToArray(), returnAlignments),
                cancellationToken).ConfigureAwait(false);
            translated = response.Texts;
            if (response.TextEvidence is { } perText && perText.Count == workItems.Length)
                executionEvidence = perText.ToArray();
            else if (response.TextEvidence is null) Array.Fill(executionEvidence, response.Evidence);
            if (response.TextAlignments is { } alignment && alignment.Count == workItems.Length)
                textAlignments = alignment.ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is TimeoutException or System.IO.FileNotFoundException or MachineTranslationRuntimeException)
        {
            var status = exception is MachineTranslationRuntimeException runtime ? runtime.Status
                : exception is TimeoutException ? "machine-worker-timeout" : "machine-component-unavailable";
            return CreateResults(requests, protectedTexts, translatedSegments, workItems,
                Enumerable.Repeat<string?>(status, workItems.Length).ToArray());
        }
        catch
        {
            var failures = new string?[workItems.Length];
            for (var index = 0; index < workItems.Length; index++)
            {
                try
                {
                    var singleResponse = await _process.TranslateWithEvidenceAsync(
                        new MachineTranslationProcessRequest(processLanguage, "zh", [workItems[index].Text], returnAlignments),
                        cancellationToken).ConfigureAwait(false);
                    var single = singleResponse.Texts;
                    executionEvidence[index] = singleResponse.TextEvidence is { Count: 1 } perText
                        ? perText[0] : singleResponse.TextEvidence is null ? singleResponse.Evidence : null;
                    if (singleResponse.TextAlignments is { Count: 1 } singleAlignment) textAlignments[index] = singleAlignment[0];
                    if (single.Count == 1)
                        translatedSegments[workItems[index].RequestIndex][workItems[index].SegmentIndex] = single[0];
                    else
                        failures[index] = "machine-result-count-mismatch";
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is MachineTranslationRuntimeException or System.IO.FileNotFoundException or TimeoutException)
                {
                    var status = exception is MachineTranslationRuntimeException runtime ? runtime.Status
                        : exception is TimeoutException ? "machine-worker-timeout" : "machine-component-unavailable";
                    for (var remaining = index; remaining < workItems.Length; remaining++) failures[remaining] = status;
                    break;
                }
                catch
                {
                    failures[index] = "machine-provider-failed";
                }
            }
            return CreateResults(requests, protectedTexts, translatedSegments, workItems, failures, executionEvidence, textAlignments);
        }

        if (translated.Count != workItems.Length)
        {
            return CreateResults(
                requests,
                protectedTexts,
                translatedSegments,
                workItems,
                Enumerable.Repeat<string?>("machine-result-count-mismatch", workItems.Length).ToArray(), executionEvidence);
        }

        for (var index = 0; index < workItems.Length; index++)
            translatedSegments[workItems[index].RequestIndex][workItems[index].SegmentIndex] = translated[index];
        return CreateResults(requests, protectedTexts, translatedSegments, workItems, new string?[workItems.Length], executionEvidence, textAlignments);
    }

    private IReadOnlyList<TranslationResult> CreateResults(
        IReadOnlyList<TranslationRequest> requests,
        IReadOnlyList<MachineProtectedTranslationText> protectedTexts,
        IReadOnlyList<string[]> translatedSegments,
        IReadOnlyList<MachineTranslationWorkItem> workItems,
        IReadOnlyList<string?> failures,
        IReadOnlyList<TranslationExecutionEvidence?>? executionEvidence = null,
        IReadOnlyList<IReadOnlyList<TranslationTextAlignment>>? textAlignments = null)
    {
        var results = new TranslationResult[requests.Count];
        for (var requestIndex = 0; requestIndex < requests.Count; requestIndex++)
        {
            var failure = workItems
                .Select((item, index) => item.RequestIndex == requestIndex ? failures[index] : null)
                .FirstOrDefault(static status => status is not null);
            if (failure is not null)
            {
                results[requestIndex] = new TranslationResult(false, string.Empty, failure);
                continue;
            }

            if (ShouldPreserveWithoutModel(requests[requestIndex], protectedTexts[requestIndex]))
            {
                results[requestIndex] = new TranslationResult(
                    true,
                    requests[requestIndex].OcrText,
                    "machine-preserved");
                continue;
            }

            if(!protectedTexts[requestIndex].TryReassemble(translatedSegments[requestIndex],out var restored))
            {
                try { onProtectedFailure?.Invoke(requests[requestIndex].OcrText, restored); }
                catch { } // Optional local evidence must not affect translation results.
                results[requestIndex]=new TranslationResult(false,string.Empty,"machine-protected-content-failed",
                    Diagnostic:new TranslationDiagnostic(TranslationDiagnosticKind.ProtectedContentChanged,TranslationDiagnosticStage.Initial));
                continue;
            }
            var clockCorrection = IsEnglish(requests[requestIndex].SourceLanguage)
                && IsSimplifiedChinese(requests[requestIndex].TargetLanguage)
                ? ClockTranslationIntegrity.CorrectPeriod(requests[requestIndex].OcrText, restored) : null;
            if (clockCorrection is not null) restored = clockCorrection.Text;
            var mismatch = TranslationContentIntegrity.FindMismatch(requests[requestIndex].OcrText, restored);
            if (mismatch is null)
            {
                if (workItems.Any(item => item.RequestIndex == requestIndex)
                    && requests[requestIndex].OcrText.Any(static character => character is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
                    && string.Equals(restored.Trim(), requests[requestIndex].OcrText.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    results[requestIndex] = new TranslationResult(false, string.Empty, "machine-output-unchanged");
                    continue;
                }
                var mapped = new List<TranslationTextAlignment>();
                var sourceOffset = 0;
                var targetOffset = 0;
                for (var segmentIndex = 0; segmentIndex < protectedTexts[requestIndex].Segments.Count; segmentIndex++)
                {
                    var segment = protectedTexts[requestIndex].Segments[segmentIndex];
                    var translatedSegment = translatedSegments[requestIndex][segmentIndex];
                    var output = segment.ShouldTranslate
                        ? segment.Text[..(segment.Text.Length - segment.Text.TrimStart().Length)] + translatedSegment.Trim()
                            + segment.Text[segment.Text.TrimEnd().Length..]
                        : translatedSegment;
                    var workIndex = -1;
                    for (var position = 0; position < workItems.Count; position++)
                        if (workItems[position].RequestIndex == requestIndex && workItems[position].SegmentIndex == segmentIndex)
                        { workIndex = position; break; }
                    if (workIndex >= 0 && textAlignments is not null)
                    {
                        var leadingSource = segment.Text.Length - segment.Text.TrimStart().Length;
                        var leadingTarget = translatedSegment.Length - translatedSegment.TrimStart().Length;
                        foreach (var alignment in textAlignments[workIndex])
                            if (TranslationStyleResolver.ValidRange(alignment.SourceStart, alignment.SourceLength, segment.Text.Length)
                                && TranslationStyleResolver.ValidRange(alignment.TargetStart - leadingTarget, alignment.TargetLength, translatedSegment.Trim().Length))
                                mapped.Add(alignment with { SourceStart = sourceOffset + alignment.SourceStart,
                                    TargetStart = targetOffset + leadingSource + alignment.TargetStart - leadingTarget });
                    }
                    else if (!segment.ShouldTranslate && segment.Text.Length > 0)
                    {
                        // This literal was copied by the plan, so repeated target-script
                        // spans have exact provenance even when text search is ambiguous.
                        mapped.Add(new(sourceOffset, segment.Text.Length, targetOffset, segment.Text.Length,
                            Evidence: TranslationStyleAlignmentEvidence.ExactText));
                    }
                    sourceOffset += segment.Text.Length;
                    targetOffset += output.Length;
                }
                results[requestIndex] = new TranslationResult(true, restored, "machine-completed")
                { TextAlignments = clockCorrection is null ? mapped : clockCorrection.Alignments };
                continue;
            }
            try { onIntegrityFailure?.Invoke(requests[requestIndex].OcrText, restored, mismatch.Value); }
            catch { } // Optional local evidence must not affect translation results.
            if (requests[requestIndex].TextKind == TranslationTextKind.Metadata)
            {
                results[requestIndex] = new TranslationResult(
                    true,
                    requests[requestIndex].OcrText,
                    "machine-preserved");
                continue;
            }

            results[requestIndex] = new TranslationResult(
                    false,
                    string.Empty,
                    "machine-content-integrity-failed",
                    Diagnostic: new TranslationDiagnostic(
                        mismatch switch
                        {
                            TranslationInvariantMismatch.Number => TranslationDiagnosticKind.NumericInvariantChanged,
                            TranslationInvariantMismatch.ModelToken => TranslationDiagnosticKind.ModelTokenInvariantChanged,
                            TranslationInvariantMismatch.Hotkey => TranslationDiagnosticKind.HotkeyInvariantChanged,
                            _ => TranslationDiagnosticKind.ProtectedContentChanged,
                        },
                        TranslationDiagnosticStage.Initial));
        }
        for (var index = 0; index < results.Length; index++)
            if (IsEnglish(requests[index].SourceLanguage))
                results[index] = StandaloneWeekdayRepetition.Repair(requests[index].OcrText, results[index]);
        if (executionEvidence is not null)
            for (var index = 0; index < results.Length; index++)
            {
                // Only attribute a region when all model segments agree. A bypass
                // or mixed retry result must not inherit another region's engine.
                var evidence = workItems.Select((item, position) => (item, position))
                    .Where(pair => pair.item.RequestIndex == index)
                    .Select(pair => executionEvidence[pair.position]).Distinct().ToArray();
                if (evidence.Length == 1 && evidence[0] is { } matching)
                    results[index] = results[index] with { ExecutionEvidence = matching };
            }
        return results;
    }

    public void Dispose() => _ = DisposeAsync();
    public async ValueTask DisposeAsync()
    {
        if (_process is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        else if (_process is IDisposable disposable) await Task.Run(disposable.Dispose).ConfigureAwait(false);
    }

    private static bool ShouldPreserveWithoutModel(TranslationRequest request, MachineProtectedTranslationText plan) =>
        IsSimplifiedChinese(request.SourceLanguage)
        || plan.HasTargetScriptLiterals && !plan.Segments.Any(segment => segment.ShouldTranslate)
        || CommitIdentifierPattern.IsMatch(request.OcrText.Trim())
        || request.TextKind is TranslationTextKind.IdentityMetadata
            or TranslationTextKind.Hashtag
            or TranslationTextKind.BrandOrIdentifier
        || request.TextKind == TranslationTextKind.UiControl
            && SocialCounterPattern.IsMatch(request.OcrText.Trim());

    private static bool IsEnglish(string value) =>
        value.Equals("auto", StringComparison.OrdinalIgnoreCase)
        || value.Equals("en", StringComparison.OrdinalIgnoreCase)
        || value.Equals("English", StringComparison.OrdinalIgnoreCase);

    private static bool IsSimplifiedChinese(string value) =>
        value.Equals("zh", StringComparison.OrdinalIgnoreCase)
        || value.Equals("Chinese", StringComparison.OrdinalIgnoreCase)
        || value.Equals("简体中文", StringComparison.OrdinalIgnoreCase);

    private sealed record MachineTranslationWorkItem(
        int RequestIndex,
        int SegmentIndex,
        string Text,
        bool ShouldTranslate);
}
