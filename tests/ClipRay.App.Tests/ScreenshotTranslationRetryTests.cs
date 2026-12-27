using System.Drawing;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

internal static class ScreenshotTranslationRetryTests
{
    public static void SameCaptureRetriesOnlyMissingRegion()
    {
        using var source = new Bitmap(400, 360);
        using (var graphics = Graphics.FromImage(source))
            graphics.Clear(Color.White);

        string[] sourceTexts = ["Open the dashboard", "Read the latest report", "Save the draft"];
        var blocks = sourceTexts.Select((text, index) =>
            new OcrTextBlock(text, new PixelRect(20, 20 + index * 125, 180, 18), [])).ToArray();
        var recognitionCalls = 0;
        var submissions = new List<string[]>();
        var first = new TranslationResult(true, "打开仪表板", "completed");
        var middleFailure = new TranslationResult(false, string.Empty, "network-failed");
        var middleRecovered = new TranslationResult(true, "阅读最新报告", "completed");
        var last = new TranslationResult(true, "保存草稿", "completed");
        var orchestrator = new TranslationApplicationOrchestrator(
            (_, _) =>
            {
                recognitionCalls++;
                return Task.FromResult(new OcrRecognitionResult(true, blocks, "completed"));
            },
            (_, requests, _) =>
            {
                submissions.Add(requests.Select(request => request.OcrText).ToArray());
                return Task.FromResult<IReadOnlyList<TranslationResult>>(
                    submissions.Count == 1 ? [first, middleFailure, last] : [middleRecovered]);
            },
            (_, regions, results) => regions.Zip(results)
                .Where(pair => pair.Second.IsSuccess)
                .Select(pair => new InPlaceLayoutItem(pair.First.Lines[0], pair.Second.Text, pair.First.Bounds,
                    InPlaceBackgroundMode.FlatSampled, Color.White, Color.Black, SourceRegion: pair.First))
                .ToArray());

        var partial = orchestrator.ExecuteAsync(source, TranslationRouteKind.DeepSeekFlash, "简体中文",
            static recognized => recognized, CancellationToken.None).GetAwaiter().GetResult();
        Check(partial.FailureStage == TranslationPipelineStage.Translation && partial.LayoutItems.Count == 2,
            "The fixture did not produce a partial translation with successful siblings.");
        Check(submissions[0].SequenceEqual(sourceTexts), "Initial OCR regions did not retain visual order.");

        var recovered = orchestrator.ExecuteAsync(source, TranslationRouteKind.DeepSeekFlash, "简体中文",
            static recognized => recognized, progress: null, telemetry: null, cancellationToken: CancellationToken.None,
            previousOutcome: partial).GetAwaiter().GetResult();

        Check(recognitionCalls == 1 && submissions.Count == 2 && submissions[1].SequenceEqual([sourceTexts[1]]),
            "Retry repeated OCR or submitted a region that already had a translation.");
        Check(recovered.IsSuccess
            && recovered.Regions.Select(region => region.Id).SequenceEqual(partial.Regions.Select(region => region.Id))
            && recovered.Results.SequenceEqual([first, middleRecovered, last])
            && recovered.LayoutItems.Select(item => item.Text).SequenceEqual([first.Text, middleRecovered.Text, last.Text]),
            "Recovered translations were not merged into their original visual order.");
        Check(partial.Results.SequenceEqual([first, middleFailure, last]),
            "Retry mutated the previous displayable outcome.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
