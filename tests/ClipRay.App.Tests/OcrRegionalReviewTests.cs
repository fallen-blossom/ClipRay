using System.Drawing;
using ClipRay.App.Ocr;
using ClipRay.Core.Geometry;

internal static class OcrRegionalReviewTests
{
    public static void Run()
    {
        LowConfidenceGraphicReviewsOnlyItsLocalPixels();
        CompleteReplacementRestoresParentAndWordCoordinates();
        PartialRecognitionCannotReplaceACompleteLine();
        CroppedSiblingTextCannotReplaceTheUncertainLine();
        OverlappingReviewRegionsShareOneFallbackCall();
        CompactReadRequiresOneCompleteConfidentWord();
        NumberedRowsRequireIndependentEvidence();
        MissingPrimaryStillUsesFullImageFallback();
        CancellationIsNeverConvertedToPreservedText();
        Console.WriteLine("OCR_REGIONAL_REVIEW_PASSED");
    }

    private static void NumberedRowsRequireIndependentEvidence()
    {
        using var bitmap = new Bitmap(320, 260);
        var before = Word("6", new(60, 20, 24, 24), .95);
        var target = Word("ㅇ", new(60, 100, 24, 24), .41);
        var after = Word("8", new(60, 180, 24, 24), .98);
        var digit = Word("7", new(24, 24, 24, 24), .97);
        void Verify(OcrWord bottom, OcrWord? secondRead, int compact, int regular)
        {
            var small = 0; var normal = 0;
            var words = OcrRegionalReview.ReviewAsync(bitmap, [before, target, bottom],
                new Runtime((_, _) => { normal++; return []; }), default, compactReview:
                new Runtime((_, _) => { small++; return secondRead == null ? [] : [secondRead]; })).GetAwaiter().GetResult();
            Check(small == compact && normal == regular && words.Count == 3 &&
                words[1].Text == (regular == 0 ? "7" : "ㅇ"), "Index inferred from neighbours or wrong owner was accepted.");
        }
        Verify(after, digit, 1, 0);
        Verify(after, digit with { Text = "4" }, 1, 1);
        Verify(after, Word("7", digit.Bounds, .68), 1, 1);
        Verify(after, digit with { Bounds = new(24, 24, 5, 7) }, 1, 1);
        Verify(after, null, 1, 1);
        Verify(after with { Text = "10" }, digit, 0, 1);
        Verify(after with { Bounds = new(178, 180, 24, 24) }, digit, 0, 1);
        var row = target with { Text = "1", Evidence = new("controlled-local", "controlled-model", "latin", .84) };
        var series = new[] { before with { Text = "10" }, row, after with { Text = "12" } };
        var widened = Word("11", new(36, 24, 36, 24), .98);
        var callbackCount = 0;
        foreach (var next in new[] { widened, widened with { Text = "13" }, Word("11", widened.Bounds, .89) })
        {
            var normal = 0;
            var runtime = new FastFirstOcrRuntime(new Runtime((_, _) => series),
                new Runtime((_, _) => { normal++; return []; }), compactReview: new Runtime((crop, _) =>
                {
                    callbackCount++;
                    Check(crop.Width == 108 && crop.Height == 72, "Tight number was not widened.");
                    return [next with { RecognitionWords = [next] }];
                }));
            var observed = runtime.RecognizeAsync(bitmap, default).GetAwaiter().GetResult()[1];
            Check(normal == 0 && observed.Bounds == row.Bounds && (next == widened
                ? observed.Text == "11" && observed.RecognitionWords.Single().Bounds == row.Bounds
                : observed == row), "Unverified digits were inferred or the crop mapping drifted.");
        }
        Check(callbackCount == 3, "Numeric column review was not exercised.");
    }

    private static void LowConfidenceGraphicReviewsOnlyItsLocalPixels()
    {
        using var bitmap = new Bitmap(1000, 240);
        var icon = Word("uncertain glyph", new(10, 60, 24, 24), .2);
        var label = Word("A normal complete filename", new(44, 60, 350, 24), .99);
        var sibling = Word("Another complete line", new(44, 110, 350, 24), .99);
        var calls = 0;
        var fallback = new Runtime((image, _) => {
            calls++;
            Check(image.Width < bitmap.Width / 2 && image.Height < bitmap.Height,
                "One uncertain glyph triggered full-image fallback.");
            return [];
        });
        var result = Recognize(bitmap, [icon, label, sibling], fallback);
        Check(calls == 1 && result.Count == 3 && result.Contains(icon) && result.Contains(label) && result.Contains(sibling),
            "An unsuccessful local review discarded primary text or a high-confidence sibling.");
        Check(ReferenceEquals(result.Single(word => word.Text == label.Text), label),
            "Local review rebuilt or replaced a good sibling.");
    }

    private static void CompleteReplacementRestoresParentAndWordCoordinates()
    {
        using var bitmap = new Bitmap(720, 240);
        var uncertain = Word("Unclear complete line", new(100, 80, 160, 24), .3);
        var sibling = Word("Keep this sibling", new(400, 80, 180, 24), .99);
        var fallback = new Runtime((_, _) => [Word("Recovered complete line", new(24, 24, 160, 24), .98) with
        { IsDetectedLine = true, RecognitionWords = [Word("Recovered", new(24, 24, 80, 24), .98),
            Word("complete line", new(108, 24, 76, 24), .98)] }]);
        var result = Recognize(bitmap, [uncertain, sibling], fallback);
        var replacement = result.Single(word => word.Text == "Recovered complete line");
        Check(replacement.Bounds == uncertain.Bounds && replacement.RecognitionWords[0].Bounds == new PixelRect(100, 80, 80, 24)
            && replacement.RecognitionWords[1].Bounds == new PixelRect(184, 80, 76, 24),
            "Crop-relative parent or word geometry was not restored to original image coordinates.");
        Check(result.Count == 2 && ReferenceEquals(result.Single(word => word.Text == sibling.Text), sibling),
            "Replacing one complete line damaged its sibling.");
    }

    private static void PartialRecognitionCannotReplaceACompleteLine()
    {
        using var bitmap = new Bitmap(720, 240);
        var complete = Word("A complete source line must survive", new(100, 80, 260, 24), .2);
        var result = Recognize(bitmap, [complete], new Runtime((_, _) => [Word("A", new(24, 24, 15, 24), .999)]));
        Check(result.Count == 1 && ReferenceEquals(result[0], complete),
            "A tiny high-confidence fragment replaced the complete primary line.");
    }

    private static void CroppedSiblingTextCannotReplaceTheUncertainLine()
    {
        using var bitmap = new Bitmap(720, 240);
        var icon = Word("?", new(10, 60, 24, 24), .2);
        var sibling = Word("A complete name", new(44, 60, 180, 24), .99);
        var result = Recognize(bitmap, [icon, sibling], new Runtime((_, _) =>
            [Word("A complete name", new(44, 24, 180, 24), .999)]));
        Check(result.Count == 2 && result.Contains(icon) && result.Contains(sibling),
            "Context from another cell was duplicated as a replacement for an uncertain glyph.");
    }

    private static void OverlappingReviewRegionsShareOneFallbackCall()
    {
        using var bitmap = new Bitmap(720, 240);
        var calls = 0;
        var stages = new List<OcrRuntimeStageTrace>();
        var runtime = new FastFirstOcrRuntime(new Runtime((_, _) => [Word("First unclear line", new(100, 60, 180, 20), .4),
            Word("Second unclear line", new(100, 90, 180, 20), .4)]), new Runtime((_, _) => { calls++; return []; }), observe: stages.Add);
        var result = runtime.RecognizeAsync(bitmap, default).GetAwaiter().GetResult();
        Check(calls == 1 && result.Count == 2, "Intersecting local reviews reran the same contextual crop or lost a line.");
        Check(stages.Single() is { Name: "regional-review", RegionalFallbackCalls: 1, RegionalFallbackCropPixels: 19_800 },
            "Regional review trace counted lines instead of real cropped calls or omitted clipped pixels.");
    }

    private static void CompactReadRequiresOneCompleteConfidentWord()
    {
        using var bitmap = new Bitmap(520, 220);
        var target = Word("Unread", new(100, 80, 80, 24), .3);
        var compact = Word("Settings", new(24, 24, 80, 24), .99);
        void Verify(IReadOnlyList<OcrWord> source, OcrWord[] preview, int smallCalls, int normalCalls)
        {
            var small = 0;
            var normal = 0;
            var work = new OcrRegionalReview.FallbackWork();
            var words = OcrRegionalReview.ReviewAsync(bitmap, source,
                new Runtime((_, _) => { normal++; return [compact with { Text = "Regular" }]; }), default, work,
                new Runtime((_, _) => { small++; return preview; })).GetAwaiter().GetResult();
            Check(small == smallCalls && normal == normalCalls && work.Calls == small + normal,
                "Compact OCR escaped the short-line gate or bypassed regular fallback.");
            if (source[0] == target && source.Count == 1)
                Check(words.Single().Bounds == target.Bounds && words[0].Text == (normal == 0 ? "Settings" : "Regular"),
                    "Partial or ambiguous compact evidence displaced a complete line.");
        }
        Verify([target], [compact], 1, 0);
        Verify([target], [], 1, 1);
        Verify([target], [compact with { Bounds = new(24, 24, 30, 24) }], 1, 1);
        Verify([target], [compact with { Text = "I" }], 1, 1);
        Verify([target], [compact with { Evidence = compact.Evidence! with { RawScore = .84 } }], 1, 1);
        Verify([target], [compact, compact], 1, 1);
        Verify([target with { Text = "①" }], [compact], 0, 1);
        Verify([target with { Bounds = new(100, 80, 23, 24) }], [compact], 0, 1);
        Verify([target with { Bounds = new(100, 80, 230, 24) }], [compact], 0, 1);
        Verify([target, target with { Bounds = new(100, 110, 80, 24) }], [compact], 0, 1);

        using var cancellation = new CancellationTokenSource();
        var regularCalls = 0;
        try
        {
            OcrRegionalReview.ReviewAsync(bitmap, [target],
                new Runtime((_, _) => { regularCalls++; return []; }), cancellation.Token,
                compactReview: new Runtime((_, _) => { cancellation.Cancel(); return []; })).GetAwaiter().GetResult();
            throw new InvalidOperationException("Cancelled compact read returned a result.");
        }
        catch (OperationCanceledException) { Check(regularCalls == 0, "Cancelled compact read triggered a regular read."); }
    }

    private static void MissingPrimaryStillUsesFullImageFallback()
    {
        using var bitmap = new Bitmap(720, 240);
        var recovered = Word("Recovered page", new(60, 80, 200, 24), .99);
        foreach (var fail in new[] { false, true })
        {
            var fallback = new Runtime((image, _) => {
                Check(image.Width == bitmap.Width && image.Height == bitmap.Height,
                    "Missing primary evidence was incorrectly restricted to a crop.");
                return [recovered];
            });
            var stages = new List<OcrRuntimeStageTrace>();
            var runtime = new FastFirstOcrRuntime(new Runtime((_, _) => fail
                ? throw new InvalidOperationException("controlled primary failure") : []), fallback, observe: stages.Add);
            var result = runtime.RecognizeAsync(bitmap, CancellationToken.None).GetAwaiter().GetResult();
            Check(result.Count == 1 && ReferenceEquals(result[0], recovered), "Full-image recovery no longer works.");
            Check(stages.Single() is { Name: "full-image-fallback", RegionalFallbackCalls: 0, RegionalFallbackCropPixels: 0 },
                "Full-image fallback was confused with actual cropped regional work.");
        }
    }

    private static void CancellationIsNeverConvertedToPreservedText()
    {
        using var bitmap = new Bitmap(720, 240);
        using var cancellation = new CancellationTokenSource();
        var runtime = new FastFirstOcrRuntime(new Runtime((_, _) => [Word("Unclear line", new(100, 80, 160, 24), .3)]),
            new Runtime((_, _) => { cancellation.Cancel(); throw new OperationCanceledException(cancellation.Token); }));
        try { runtime.RecognizeAsync(bitmap, cancellation.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Cancellation was reported as successful source preservation.");
    }

    private static IReadOnlyList<OcrWord> Recognize(Bitmap bitmap, IReadOnlyList<OcrWord> primary, IOcrRuntime fallback)
        => new FastFirstOcrRuntime(new Runtime((_, _) => primary), fallback)
            .RecognizeAsync(bitmap, CancellationToken.None).GetAwaiter().GetResult();
    private static OcrWord Word(string text, PixelRect bounds, double score)
        => new(text, bounds, new("controlled-local", "controlled-model", "latin", score)) { IsDetectedLine = true };
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
    private sealed class Runtime(Func<Bitmap, CancellationToken, IReadOnlyList<OcrWord>> recognize) : IOcrRuntime
    {
        public Task<IReadOnlyList<OcrWord>> RecognizeAsync(Bitmap bitmap, CancellationToken token)
            => Task.FromResult(recognize(bitmap, token));
    }
}
