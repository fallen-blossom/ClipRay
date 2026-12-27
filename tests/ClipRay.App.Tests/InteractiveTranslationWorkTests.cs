using System.Drawing;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using State = ClipRay.App.Translation.InteractiveTranslationWork.PowerState;

internal static class InteractiveTranslationWorkTests
{
    internal static void Run()
    {
        var state = new State(4, 4);
        var writes = 0;
        var work = new InteractiveTranslationWork(() => state, next => { state = next; writes++; return true; });
        var first = work.Enter()!;
        var thread = Thread.CurrentThread;
        var priority = thread.Priority;
        try
        {
            using var compute = work.EnterCompute();
            var temporary = thread.Priority;
            using (work.EnterCompute())
                Check(thread.Priority == temporary, "A nested CPU scope changed the outer priority.");
            Check(thread.Priority == temporary, "A nested CPU scope released the outer priority.");
            throw new OperationCanceledException();
        }
        catch (OperationCanceledException) { }
        Check(thread.Priority == priority, "Cancellation leaked a worker priority.");
        var second = work.Enter()!;
        first.Dispose();
        first.Dispose();
        Check(writes == 1 && state == new State(5, 4), "Overlapping foreground work released early or changed timer resolution.");
        state = new(1, 0);
        second.Dispose();
        Check(writes == 2 && state == default, "The last owner failed to restore automatic scheduling or undid a timer setting.");
        using (work.Enter()) state = new(1, 1);
        Check(writes == 3 && state == new State(1, 1) && work.Enter() is null,
            "A user change to efficiency mode was overridden.");
        Check(new InteractiveTranslationWork(() => null, _ => throw new Exception()).Enter() is null
            && new InteractiveTranslationWork(() => default(State), _ => false).Enter() is null,
            "Unavailable performance hints should fall back to Windows defaults.");

        state = default;
        CheckInteractiveSpans(work);
        using var image = new Bitmap(240, 64);
        var provider = new TaskCompletionSource<IReadOnlyList<TranslationResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var meter = new OcrStageMeter();
        meter.Record(new("uniform-row-scan", 2, 2));
        meter.Record(new("uniform-row-fallback", 0, 2));
        meter.Record(new("detect-boxes", 11, 1));
        meter.Record(new("recognize-latin", 5, 1));
        meter.Record(new("recognize-script-review", 7, 2));
        meter.Record(new("regional-review", 13) { RegionalFallbackCalls = 2, RegionalFallbackCropPixels = 30_000 });
        meter.Record(new("recover-unread-lines", 9, 4) { RegionalFallbackCalls = 1, RegionalFallbackCropPixels = 50_000 });
        meter.Record(new("full-image-fallback", 3));
        meter.RecordRegionHit();
        meter.Record(new("line-max", 4));
        meter.Record(new("line-max", 2));
        meter.Record(new("supplement-load-max", 3));
        var reading = meter.Snapshot(17, 38, 6);
        meter.Reset();
        Check(reading is { DetectionMilliseconds: 13, ReviewedLines: 1, RegionalReviewMilliseconds: 25,
                MissingLineRecoveryMilliseconds: 9, PartialRegionalReviewMilliseconds: 13, FullImageFallbackMilliseconds: 3,
                RegionalFallbackCalls: 3, RegionalFallbackCropPixels: 80_000, CachedRegionReads: 1,
                QueueMilliseconds: 17, UniformFallbacks: 1, DetectedLines: 1,
                SlowestLineMilliseconds: 4, SlowestSupplementLoadMilliseconds: 3 }
            && meter.Snapshot(0, 0, 0) is { DetectedLines: 0, LatinMilliseconds: 0, UniformFallbacks: 0,
                RegionalReviewMilliseconds: 0, MissingLineRecoveryMilliseconds: 0, PartialRegionalReviewMilliseconds: 0,
                FullImageFallbackMilliseconds: 0, RegionalFallbackCalls: 0, RegionalFallbackCropPixels: 0, CachedRegionReads: 0,
                SlowestLineMilliseconds: 0, SlowestSupplementLoadMilliseconds: 0 },
            "OCR counters lost the fallback or leaked the preceding capture.");
        TranslationPipelineTelemetry? observed = null;
        var runner = new TranslationApplicationOrchestrator(
            (_, _) =>
            {
                Check(state == new State(1, 0), "OCR started outside the interactive scope.");
                return Task.FromResult(new OcrRecognitionResult(true, [new("Home", new(8, 8, 80, 30), [])], "success") { Timing = reading });
            }, (_, _, _) => provider.Task, (_, _, _) =>
            {
                Check(state == new State(1, 0), "Composition ran outside the interactive scope.");
                return [];
            }) { InteractiveWork = work };
        var pending = runner.ExecuteAsync(image, TranslationRouteKind.DeepSeekFlash, "简体中文", blocks => blocks,
            null, telemetry => observed = telemetry, default);
        Check(!pending.IsCompleted && state == default, "Waiting for the network held a performance hint.");
        provider.SetResult([new(true, "主页", "translated")]);
        pending.GetAwaiter().GetResult();
        Check(observed?.OcrStages == reading, "Screenshot telemetry dropped numeric OCR timing.");
        var json = System.Text.Json.JsonSerializer.SerializeToElement(new ClipRay.App.Diagnostics.TranslationStageTiming(0, 0, 0, 0, 0)
            { OcrStages = observed?.OcrStages }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var stages = json.GetProperty("ocrStages");
        Check(stages.GetProperty("regionalReviewMilliseconds").GetInt64() == 25
            && stages.GetProperty("missingLineRecoveryMilliseconds").GetInt64() == 9
            && stages.GetProperty("partialRegionalReviewMilliseconds").GetInt64() == 13
            && stages.GetProperty("fullImageFallbackMilliseconds").GetInt64() == 3
            && stages.GetProperty("regionalFallbackCalls").GetInt32() == 3
            && stages.GetProperty("cachedRegionReads").GetInt32() == 1
            && stages.GetProperty("regionalFallbackCropPixels").GetInt64() == 80_000,
            "The ordinary timing JSON lost aggregate fallback metrics.");
        Check(state == default && writes == 7, "Rendering did not finish the second bounded CPU burst.");

        foreach (var cancel in new[] { true, false })
        {
            var failed = new TranslationApplicationOrchestrator(
                (_, _) => cancel ? Task.FromCanceled<OcrRecognitionResult>(new CancellationToken(true))
                    : Task.FromException<OcrRecognitionResult>(new InvalidOperationException("OCR failed")),
                (_, _, _) => provider.Task) { InteractiveWork = work };
            try
            {
                failed.ExecuteAsync(image, TranslationRouteKind.DeepSeekFlash, "简体中文", blocks => blocks, default)
                    .GetAwaiter().GetResult();
                throw new Exception("A failed native operation unexpectedly succeeded.");
            }
            catch (OperationCanceledException) when (cancel) { }
            catch (InvalidOperationException) when (!cancel) { }
            Check(state == default, "Cancellation or OCR failure leaked the performance hint.");
        }
    }

    private static void Check(bool valid, string failure)
    {
        if (!valid) throw new InvalidOperationException(failure);
    }

    private static void CheckInteractiveSpans(InteractiveTranslationWork work)
    {
        using var source = new Bitmap(800, 1100);
        var lines = new List<OcrTextBlock>();
        using (var paint = Graphics.FromImage(source))
        using (var font = new Font("Segoe UI", 18, GraphicsUnit.Pixel))
        {
            paint.Clear(Color.White);
            for (var row = 0; row < 16; row++)
            {
                var y = 12 + row * 66;
                var words = new List<OcrWord>();
                foreach (var text in new[] { "Read", "the", "report", $"today{row}" })
                {
                    var x = 30 + words.Count * 75;
                    paint.DrawString(text, font, words.Count == 1 ? Brushes.Red : Brushes.Black, x, y);
                    words.Add(new(text, new(x, y, 74, 26)));
                }
                lines.Add(new(string.Join(' ', words.Select(w => w.Text)), new(30, y, 300, 26), words));
            }
        }
        var serial = VisualTextRegionBuilder.Build(lines, source);
        var burst = VisualTextRegionBuilder.BuildCore(lines, source, work);
        Check(serial.Count == 16 && serial.Any(region => region.SourceStyleSpans.Count > 1)
            && System.Text.Json.JsonSerializer.Serialize(serial) == System.Text.Json.JsonSerializer.Serialize(burst),
            "Parallel style measurement changed grouping, ordering, colors, or geometry.");
        Check(source.GetPixel(0, 0).ToArgb() == Color.White.ToArgb(), "Style workers released the caller's image.");
    }
}
