using System.Drawing;
using ClipRay.App.LiveTranslation;
using ClipRay.App.Ocr;
using ClipRay.App.Settings;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

internal static class LiveSessionRecoveryTests
{
    public static void StableWorkerSkipsSemanticRecognition()
    {
        VerifyStableWorkerAsync().GetAwaiter().GetResult();
        VerifyPendingWorkerExpiresPreviousTextAsync().GetAwaiter().GetResult();
    }

    public static void CaptureExpiryRebuildsTheSameViewport()
    {
        VerifyCaptureExpiryAsync(failFirstRecovery: false).GetAwaiter().GetResult();
        VerifyCaptureExpiryAsync(failFirstRecovery: true).GetAwaiter().GetResult();
    }

    public static void EmptyCropKeepsUnvisitedSiblingDirty() =>
        VerifyEmptyCropAsync().GetAwaiter().GetResult();

    public static void RapidRestartWaitsForPreviousOwner()
    {
        VerifyRapidRestartAsync(cancelRestart: false).GetAwaiter().GetResult();
        VerifyRapidRestartAsync(cancelRestart: true).GetAwaiter().GetResult();
    }

    private static async Task VerifyRapidRestartAsync(bool cancelRestart)
    {
        var coordinator = new LiveTranslationStartupCoordinator();
        var retirement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LiveTranslationWorkerRegistry.Register(retirement.Task);
        var warmups = 0;
        var starts = 0;
        var restarting = coordinator.RunAsync(new PixelRect(0, 0, 80, 48), TranslationRouteKind.Machine,
            new AppSettings(), "zh-CN", _ => throw new Exception("Preset region reopened selection."),
            _ => { warmups++; return Task.CompletedTask; },
            (_, _) => { starts++; return Task.CompletedTask; });
        try
        {
            if (restarting.IsCompleted || warmups != 0 || starts != 0 || coordinator.Current is null)
                throw new Exception("Restart did not wait for prior physical ownership before warming or starting.");
            if (cancelRestart) coordinator.Stop();
            else
            {
                await Task.Delay(650);
                retirement.TrySetResult();
            }

            await restarting.WaitAsync(TimeSpan.FromSeconds(3));
            var expectedStarts = cancelRestart ? 0 : 1;
            if (warmups != expectedStarts || starts != expectedStarts || coordinator.Current is not null)
                throw new Exception($"Unexpected restart outcome: canceled={cancelRestart}, warmups={warmups}, starts={starts}.");
        }
        finally
        {
            retirement.TrySetResult();
            await LiveTranslationWorkerRegistry.DrainAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    private static async Task VerifyStableWorkerAsync()
    {
        var captures = 0;
        var verifierCalls = 0;
        var workerProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var displayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var session = new LiveTranslationSession(new(0, 0, 80, 48), _ =>
        {
            if (Interlocked.Increment(ref captures) == 2) workerProbe.TrySetResult();
            return Picture(80, 48);
        }, async (_, token) =>
        {
            await workerProbe.Task.WaitAsync(token);
            // Let the polling code run while the main translation is pending.
            await Task.Delay(250, token);
            return Frame("Current text", "译文", new(8, 8, 36, 20));
        }, TranslationRouteKind.Machine, validateLayoutRegions: true, verifySource: (_, _) =>
        {
            Interlocked.Increment(ref verifierCalls);
            return Task.FromResult(new OcrRecognitionResult(true, [], "fixture"));
        });
        session.FrameReady += (_, _) => { displayed.TrySetResult(); session.Stop(); };
        await session.StartAsync(deadline.Token);
        if (!displayed.Task.IsCompleted || captures < 3 || verifierCalls != 0)
            throw new Exception($"Stable translation contended with semantic OCR: captures={captures}, verifier={verifierCalls}.");
    }

    private static async Task VerifyCaptureExpiryAsync(bool failFirstRecovery)
    {
        var phase = 0;
        var calls = 0;
        var recovered = false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        using var session = new LiveTranslationSession(new(0, 0, 80, 48), _ =>
        {
            if (Volatile.Read(ref phase) == 1)
                throw new InvalidOperationException("fixture-capture-unavailable");
            return Picture(80, 48);
        }, (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 2 && failFirstRecovery)
                return Task.FromResult(new LiveTranslationFrame("Machine", "fixture-ocr-unavailable", [], "Ocr:fixture")
                {
                    ResultState = LiveTranslationViewportResultState.Failed,
                });
            return Task.FromResult(Frame("Current text", "译文", new(8, 8, 36, 20)));
        }, TranslationRouteKind.Machine, validateLayoutRegions: true);
        session.FrameInvalidated += (_, _) => Interlocked.CompareExchange(ref phase, 2, 1);
        session.FrameReady += (_, candidate) =>
        {
            session.MarkDisplayApplied(candidate.Generation);
            session.MarkDisplayPresented(candidate.Generation);
            if (Interlocked.CompareExchange(ref phase, 1, 0) == 2)
            {
                recovered = candidate.Frame.LayoutItems.Single().Text == "译文";
                session.Stop();
            }
        };
        await session.StartAsync(deadline.Token);
        if (!recovered || calls != (failFirstRecovery ? 3 : 2))
            throw new Exception($"The same viewport was left untranslated after capture returned: phase={phase}, translations={calls}, transient failure={failFirstRecovery}.");
    }

    private static async Task VerifyPendingWorkerExpiresPreviousTextAsync()
    {
        var phase = 0;
        var updated = false;
        var previousExpired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var session = new LiveTranslationSession(new(0, 0, 80, 48), _ =>
        {
            var bitmap = Picture(80, 48);
            if (Volatile.Read(ref phase) != 0) bitmap.SetPixel(16, 16, Color.Red);
            return bitmap;
        }, async (bitmap, token) =>
        {
            const int x = 16, y = 16;
            if (bitmap.GetPixel(x, y).ToArgb() != Color.Red.ToArgb())
                return Frame("Old text", "原译文", new(8, 8, 36, 20));
            await previousExpired.Task.WaitAsync(token);
            return Frame("New text", "新译文", new(8, 8, 36, 20));
        }, TranslationRouteKind.Machine, validateLayoutRegions: true);
        session.FrameInvalidated += (_, _) => previousExpired.TrySetResult();
        session.FrameReady += (_, candidate) =>
        {
            session.MarkDisplayApplied(candidate.Generation);
            session.MarkDisplayPresented(candidate.Generation);
            if (candidate.Frame.LayoutItems.Single().Text == "新译文")
            {
                updated = true;
                session.Stop();
            }
            else Volatile.Write(ref phase, 1);
        };
        await session.StartAsync(deadline.Token);
        if (!updated)
            throw new Exception("The previous translation stayed visible while a worker was processing stable replacement pixels.");
    }

    private static async Task VerifyEmptyCropAsync()
    {
        const int width = 320, height = 128;
        var showChanges = false;
        var calls = 0;
        var sizes = new List<Size>();
        string? translated = null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        using var session = new LiveTranslationSession(new(0, 0, width, height), _ =>
        {
            var bitmap = Picture(width, height);
            if (showChanges)
            {
                bitmap.SetPixel(32, 48, Color.Red);  // Non-text activity.
                bitmap.SetPixel(224, 48, Color.Blue); // The new line OCR sees.
            }
            return bitmap;
        }, (bitmap, _) =>
        {
            sizes.Add(bitmap.Size);
            if (++calls <= 2)
                return Task.FromResult(new LiveTranslationFrame("Machine", "ocr-empty", [], "Scope:partial-or-failed")
                {
                    ResultState = LiveTranslationViewportResultState.Failed,
                });
            // The rightmost crop starts 24 px before tile x=224.
            if (bitmap.Width < width && bitmap.GetPixel(24, 40).ToArgb() == Color.Blue.ToArgb())
                return Task.FromResult(Frame("New text", "新译文", new(20, 34, 32, 14)));
            return Task.FromResult(new LiveTranslationFrame("Machine", "fixture-unexpected-window", [], "Ocr:fixture"));
        }, TranslationRouteKind.Machine, validateLayoutRegions: true, scheduleRegions: true);
        session.CaptureDecision += (_, decision) =>
        {
            if (decision.Kind == "empty_source_waiting") showChanges = true;
        };
        session.FrameReady += (_, candidate) =>
        {
            session.MarkDisplayApplied(candidate.Generation);
            session.MarkDisplayPresented(candidate.Generation);
            if (candidate.Frame.LayoutItems.Count == 0) return;
            translated = candidate.Frame.LayoutItems.Single().Text;
            session.Stop();
        };
        await session.StartAsync(deadline.Token);
        if (translated != "新译文" || calls != 3
            || !sizes.SequenceEqual([new Size(width, height), new Size(80, 80), new Size(80, 80)]))
            throw new Exception($"An empty crop stopped sibling OCR: translation={translated}, windows={string.Join(", ", sizes)}.");
    }

    private static Bitmap Picture(int width, int height)
    {
        var bitmap = new Bitmap(width, height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.Black);
        return bitmap;
    }

    private static LiveTranslationFrame Frame(string source, string translated, PixelRect bounds)
    {
        var block = new OcrTextBlock(source, bounds, [new OcrWord(source, bounds)]);
        var region = new VisualTextRegion(source, source, [block], bounds,
            VisualTextRole.Body, VisualStructureConfidence.High);
        var layout = new InPlaceLayoutItem(block, translated, bounds,
            InPlaceBackgroundMode.FlatSampled, Color.Black, Color.White, SourceRegion: region);
        return new("Machine", "completed", [layout])
        {
            SourceRegions = [region], ExpectedLayoutRegions = [region],
            ExpectedLayoutCount = 1, ExpectedPrimaryLayoutCount = 1,
            ExpectedPrimaryLayoutArea = bounds.Width * bounds.Height,
        };
    }
}
