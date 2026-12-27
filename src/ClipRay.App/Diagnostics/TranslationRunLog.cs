namespace ClipRay.App.Diagnostics;

public sealed record TranslationStageTiming(
    long CaptureMilliseconds,
    long OcrMilliseconds,
    long TranslationMilliseconds,
    long LayoutMilliseconds,
    long TotalMilliseconds)
{
    public long RecognitionMilliseconds { get; init; }
    public long GroupingMilliseconds { get; init; }
    public long BackgroundPreparationMilliseconds { get; init; }
    public long ProviderMilliseconds { get; init; }
    public ClipRay.App.Ocr.OcrStageTiming? OcrStages { get; init; }
}

public sealed record TranslationRunLog(
    string SchemaVersion,
    string RunId,
    DateTimeOffset StartedUtc,
    string ProfileId,
    string AppVersion,
    string ExecutableSha256,
    string Route,
    string Status,
    string FailureStage,
    int SelectionWidth,
    int SelectionHeight,
    bool TouchesDisplayEdge,
    int OcrBlockCount,
    int RegionCount,
    int TranslatedCount,
    int PreservedCount,
    int ProviderFailedCount,
    int LayoutRejectedCount,
    int FallbackTranslatedCount,
    TranslationStageTiming Timing,
    string ErrorCategory,
    string OverlayDecision = "not-attempted",
    int FallbackAttemptedCount = 0,
    int FallbackFailedCount = 0,
    IReadOnlyDictionary<string, int>? ProviderFailures = null,
    IReadOnlyDictionary<string, int>? LayoutReasons = null)
{
    public const string CurrentSchemaVersion = "clipray.translation-run.v2";
}
