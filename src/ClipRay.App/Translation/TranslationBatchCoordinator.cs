namespace ClipRay.App.Translation;

internal enum TranslationFailureKind
{
    None,
    MalformedJson,
    MissingIds,
    DuplicateOrUnknownIds,
    Truncated,
    InvalidItem,
    PlaceholderMismatch,
    UnchangedNaturalLanguage,
    TransientNetwork,
    Transport,
}
internal sealed record TranslationBatchAttempt(
    IReadOnlyList<TranslationResult> Results,
    TranslationFailureKind FailureKind,
    bool IsRecoverableStructural)
{
    public static TranslationBatchAttempt Succeeded(IReadOnlyList<TranslationResult> results) =>
        new(results, TranslationFailureKind.None, false);

    public static TranslationBatchAttempt Failed(
        int count,
        string status,
        TranslationFailureKind kind,
        bool recoverableStructural = false) =>
        new(
            Enumerable.Range(0, count)
                .Select(_ => new TranslationResult(false, string.Empty, status))
                .ToArray(),
            kind,
            recoverableStructural);
}

internal static class TranslationBatchCoordinator
{
    internal const int MaximumSplitDepth = 3;
    internal const int MaximumAttempts = 7;

    public static Task<IReadOnlyList<TranslationResult>> TranslateAsync(
        IReadOnlyList<TranslationBlock> blocks,
        Func<IReadOnlyList<TranslationBlock>, CancellationToken, Task<TranslationBatchAttempt>> attempt,
        CancellationToken cancellationToken,
        Action<TranslationBlock, TranslationResult>? completed = null)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(attempt);
        var budget = new AttemptBudget();
        return TranslateRangeAsync(blocks, attempt, depth: 0, budget, cancellationToken, completed);
    }

    // Count the remaining unique blocks, not repeated labels or items already
    // preserved locally. Two ranges only help if each owns meaningful work.
    internal static bool ShouldSplitScreen(TranslationBlock[] blocks)
    {
        if (blocks.Length < 20 || blocks.Any(block => block.Request.Scene != "screen_capture"
            || block.Request.Model != DeepSeekModels.Flash)) return false;
        if (blocks.Length >= 40) return true;
        long left = 0, right = 0;
        for (var i = 0; i < blocks.Length; i++)
        {
            if (i < blocks.Length / 2) left += blocks[i].Request.OcrText.Length;
            else right += blocks[i].Request.OcrText.Length;
        }
        return left >= 300 && right >= 300 && left + right >= 900;
    }

    // Very dense screens otherwise depend on a single long JSON response.
    // Use two contiguous ranges (no duplicated context) under the same deadline.
    // Spend the root split up front: each side owns three structural attempts.
    internal static async Task<IReadOnlyList<TranslationResult>> TranslateDenseScreenAsync(
        TranslationBlock[] blocks,
        Func<IReadOnlyList<TranslationBlock>, CancellationToken, Task<TranslationBatchAttempt>> attempt,
        CancellationToken token,
        Action<TranslationBlock, TranslationResult> completed)
    {
        var middle = blocks.Length / 2;
        var left = TranslateRangeAsync(blocks[..middle], attempt, 1, new AttemptBudget(MaximumAttempts / 2), token, completed);
        var right = TranslateRangeAsync(blocks[middle..], attempt, 1, new AttemptBudget(MaximumAttempts / 2), token, completed);
        var parts = await Task.WhenAll(left, right).ConfigureAwait(false);
        return parts[0].Concat(parts[1]).ToArray();
    }

    private static async Task<IReadOnlyList<TranslationResult>> TranslateRangeAsync(
        IReadOnlyList<TranslationBlock> blocks,
        Func<IReadOnlyList<TranslationBlock>, CancellationToken, Task<TranslationBatchAttempt>> attempt,
        int depth,
        AttemptBudget budget,
        CancellationToken cancellationToken,
        Action<TranslationBlock, TranslationResult>? completed)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!budget.TryTake())
        {
            return Failed(blocks.Count, budget.ExhaustedStatus());
        }

        var outcome = await attempt(blocks, cancellationToken).ConfigureAwait(false);
        // Publish validated items before visiting another recursive sibling. A
        // later cancellation must not discard work already returned by transport.
        for (var index = 0; index < blocks.Count; index++)
        {
            if (outcome.Results[index].IsSuccess) completed?.Invoke(blocks[index], outcome.Results[index]);
        }
        budget.Observe(outcome.FailureKind);
        if (!outcome.IsRecoverableStructural
            || blocks.Count <= 1
            || depth >= MaximumSplitDepth)
        {
            return outcome.Results;
        }

        var midpoint = blocks.Count / 2;
        var leftBlocks = blocks.Take(midpoint).ToArray();
        var rightBlocks = blocks.Skip(midpoint).ToArray();
        var left = await TranslateRangeAsync(leftBlocks, attempt, depth + 1, budget, cancellationToken, completed)
            .ConfigureAwait(false);
        var right = await TranslateRangeAsync(rightBlocks, attempt, depth + 1, budget, cancellationToken, completed)
            .ConfigureAwait(false);
        return left.Concat(right).ToArray();
    }

    private static IReadOnlyList<TranslationResult> Failed(int count, string status) =>
        Enumerable.Range(0, count)
            .Select(_ => new TranslationResult(false, string.Empty, status))
            .ToArray();

    private sealed class AttemptBudget(int limit = MaximumAttempts)
    {
        private int _attempts;
        private TranslationFailureKind _lastFailureKind;

        public bool TryTake()
        {
            if (_attempts >= limit) return false;
            _attempts++;
            return true;
        }

        public void Observe(TranslationFailureKind failureKind)
        {
            if (failureKind != TranslationFailureKind.None) _lastFailureKind = failureKind;
        }

        public string ExhaustedStatus() => _lastFailureKind switch
        {
            TranslationFailureKind.Truncated => "DeepSeek response was truncated at the output limit.",
            TranslationFailureKind.MalformedJson or TranslationFailureKind.MissingIds
                or TranslationFailureKind.DuplicateOrUnknownIds or TranslationFailureKind.InvalidItem
                or TranslationFailureKind.PlaceholderMismatch => "DeepSeek returned an invalid translation block response.",
            TranslationFailureKind.UnchangedNaturalLanguage => "DeepSeek returned text without target-language content.",
            _ => "DeepSeek batch recovery reached its bounded attempt limit.",
        };
    }
}
