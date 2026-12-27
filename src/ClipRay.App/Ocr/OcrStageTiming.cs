namespace ClipRay.App.Ocr;

// Aggregate numbers only. Do not include source strings, bounds, model paths
// or individual line observations in the daily translation log.
public sealed record OcrStageTiming(
    long QueueMilliseconds, long RuntimeMilliseconds, long GroupAndRefineMilliseconds,
    long InitializationMilliseconds, long DetectionMilliseconds, long LatinMilliseconds,
    long ScriptReviewMilliseconds, long RegionalReviewMilliseconds,
    int DetectedLines, int CachedLines, int ReviewedLines, int UniformFallbacks)
{
    // Both are maxima inside the parallel phases, not additional wall time.
    public long SlowestLineMilliseconds { get; init; }
    public long SlowestSupplementLoadMilliseconds { get; init; }

    // RegionalReviewMilliseconds remains the inclusive legacy total of these three phases.
    public long MissingLineRecoveryMilliseconds { get; init; }
    public long PartialRegionalReviewMilliseconds { get; init; }
    public long FullImageFallbackMilliseconds { get; init; }
    // Count actual cropped fallback calls, including unsuccessful optional reads.
    public int RegionalFallbackCalls { get; init; }
    public long RegionalFallbackCropPixels { get; init; }
    public int CachedRegionReads { get; init; }
}

// One meter per default service. _runtimeUse serializes acquisitions, and the
// runtime emits stage events only after its parallel workers have joined.
internal sealed class OcrStageMeter
{
    private double _init, _detect, _latin, _scripts, _regional, _lineMax, _loadMax;
    private double _missingRecovery, _partialReview, _fullImageFallback;
    private int _lines, _cached, _reviewed, _fallbacks;
    private int _regionalFallbackCalls;
    private long _regionalFallbackCropPixels;

    private int _cachedRegionReads;
    internal void RecordRegionHit() => _cachedRegionReads++;

    internal void Reset()
    {
        _init = _detect = _latin = _scripts = _regional = _lineMax = _loadMax = 0;
        _lines = _cached = _reviewed = _fallbacks = 0;
        _missingRecovery = _partialReview = _fullImageFallback = 0;
        _regionalFallbackCalls = 0;
        _regionalFallbackCropPixels = 0;
        _cachedRegionReads = 0;
    }

    internal void Record(OcrRuntimeStageTrace stage)
    {
        switch (stage.Name)
        {
            case "initialize": _init += stage.Milliseconds; break;
            case "detect-boxes": _detect += stage.Milliseconds; _lines = stage.Count; break;
            case "uniform-row-scan": _detect += stage.Milliseconds; _lines = stage.Count; break;
            case "uniform-row-fallback": _fallbacks++; break;
            case "recognition-cache": _cached += stage.Count; break;
            case "recognize-latin": _latin += stage.Milliseconds; break;
            case "recognize-script-review": _scripts += stage.Milliseconds; _reviewed += stage.Count / 2; break;
            case "line-max": _lineMax = Math.Max(_lineMax, stage.Milliseconds); break;
            case "supplement-load-max": _loadMax = Math.Max(_loadMax, stage.Milliseconds); break;
            case "recover-unread-lines": _missingRecovery += stage.Milliseconds; _regional += stage.Milliseconds; break;
            case "regional-review": _partialReview += stage.Milliseconds; _regional += stage.Milliseconds; break;
            case "full-image-fallback": _fullImageFallback += stage.Milliseconds; _regional += stage.Milliseconds; break;
        }
        _regionalFallbackCalls += stage.RegionalFallbackCalls;
        _regionalFallbackCropPixels += stage.RegionalFallbackCropPixels;
    }

    internal OcrStageTiming Snapshot(double queue, double runtime, double refinement) =>
        new((long)queue, (long)runtime, (long)refinement, (long)_init, (long)_detect, (long)_latin,
            (long)_scripts, (long)_regional, _lines, _cached, _reviewed, _fallbacks)
        {
            SlowestLineMilliseconds = (long)_lineMax,
            SlowestSupplementLoadMilliseconds = (long)_loadMax,
            MissingLineRecoveryMilliseconds = (long)_missingRecovery,
            PartialRegionalReviewMilliseconds = (long)_partialReview,
            FullImageFallbackMilliseconds = (long)_fullImageFallback,
            RegionalFallbackCalls = _regionalFallbackCalls,
            RegionalFallbackCropPixels = _regionalFallbackCropPixels,
            CachedRegionReads = _cachedRegionReads,
        };
}
