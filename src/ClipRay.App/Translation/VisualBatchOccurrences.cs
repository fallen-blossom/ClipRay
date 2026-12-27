namespace ClipRay.App.Translation;

// One visual batch can contain repeated buttons, menu items and list rows.
// Coalesce only requests with the exact same semantic and alignment inputs.
// Never reuse a translation across selections, network leases or retry calls.
internal readonly record struct VisualBatchOccurrences(IReadOnlyList<TranslationRequest> Requests, int[]? Positions)
{
    internal static VisualBatchOccurrences Create(IReadOnlyList<TranslationRequest> requests)
    {
        if (requests.Count < 2 || requests.Any(static item => item.Scene is not ("screen_capture" or "social_media")))
            return new(requests, null);

        var unique = new List<TranslationRequest>(requests.Count);
        var index = new Dictionary<TranslationRequest, int>(RequestComparer.Instance);
        var positions = new int[requests.Count];
        for (var i = 0; i < requests.Count; i++)
        {
            var request = requests[i];
            if (!index.TryGetValue(request, out var position))
            {
                index.Add(request, position = unique.Count);
                unique.Add(request);
            }
            positions[i] = position;
        }
        return unique.Count == requests.Count ? new(requests, null) : new(unique, positions);
    }

    internal IReadOnlyList<TranslationResult> Expand(IReadOnlyList<TranslationResult> results)
    {
        if (Positions is null) return results;
        if (results.Count != Requests.Count) throw new InvalidOperationException("Missing visual batch results.");
        return Positions.Select(position => results[position]).ToArray();
    }

    private sealed class RequestComparer : IEqualityComparer<TranslationRequest>
    {
        internal static readonly RequestComparer Instance = new();

        public bool Equals(TranslationRequest? x, TranslationRequest? y) => ReferenceEquals(x, y)
            || x is not null && y is not null
            && x.SourceLanguage == y.SourceLanguage && x.TargetLanguage == y.TargetLanguage
            && x.Model == y.Model && x.TextKind == y.TextKind && x.Scene == y.Scene
            && x.OcrText == y.OcrText && x.TranslationHint == y.TranslationHint && x.Correction == y.Correction
            && x.SourceSpans.SequenceEqual(y.SourceSpans);

        public int GetHashCode(TranslationRequest request) => HashCode.Combine(request.SourceLanguage,
            request.TargetLanguage, request.Model, request.TextKind, request.Scene,
            request.OcrText, request.TranslationHint, request.SourceSpans.Count);
    }
}
