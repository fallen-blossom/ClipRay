using System.Drawing;
using System.Drawing.Imaging;
using ClipRay.App.Ocr;
using ClipRay.Core.Geometry;

internal static class OcrCoverageRecoveryTests
{
    internal static void Run()
    {
        MissedLineUsesItsOwnPixels();
        FailedRecoveryPreservesItsSiblings();
        EmptyOnlyFallbackStillHandlesEmptyOrFailedPrimary();
        OpaqueWindowsPixelsKeepTheirOrderAndChannels();
        Console.WriteLine("OCR_COVERAGE_RECOVERY_PASSED");
    }

    private static void MissedLineUsesItsOwnPixels()
    {
        using var bitmap = new Bitmap(600, 400);
        var goodLine = new OcrWord("Retain existing text", new(100, 92, 150, 19)) { IsDetectedLine = true };
        var missed = new PixelRect(100, 120, 150, 24);
        var fragment = new PixelRect(100, 155, 150, 24);
        var recovery = new Runtime(image =>
        {
            Check(image.Width == 198 && image.Height == 107, "Clipped nearby unknown lines did not share their local crop.");
            return [WindowsWord("Retain existing text", new(24, 3, 150, 13)),
                WindowsWord("Recovered", new(28, 27, 71, 17)),
                WindowsWord("label", new(113, 27, 57, 17)),
                WindowsWord("fragment", new(28, 63, 26, 16))];
        });
        var work = new OcrRegionalReview.FallbackWork();
        var result = OcrRegionalReview.RecoverMissingAsync(bitmap, [goodLine], [missed, fragment], recovery, default, work)
            .GetAwaiter().GetResult();
        Check(work.Calls == 1 && work.CropPixels == 198L * 107,
            "Missing-line recovery counted detected lines instead of actual cropped fallback work.");
        Check(result.Count == 2 && ReferenceEquals(result[0], goodLine), "Context or a fragment was added as another line.");
        var recovered = result[1];
        Check(recovered.Text == "Recovered label" && recovered.Bounds == missed && recovered.IsDetectedLine
            && recovered.Evidence?.EngineId == "windows-ocr", "The missed line did not retain detector ownership and actual engine evidence.");
        Check(recovered.RecognitionWords.Select(word => word.Bounds).SequenceEqual([
                new PixelRect(104, 123, 71, 17), new PixelRect(189, 123, 57, 17)]),
            "Fallback word boxes stayed crop-relative.");
    }

    private static void FailedRecoveryPreservesItsSiblings()
    {
        using var bitmap = new Bitmap(340, 150);
        var primary = new OcrWord[] { new("Keep this", new(20, 30, 120, 20)) };
        PixelRect[] missing = [new(30, 60, 140, 20)];
        var work = new OcrRegionalReview.FallbackWork();
        var result = OcrRegionalReview.RecoverMissingAsync(bitmap, primary, missing,
            new Runtime(_ => throw new OcrUnavailableException("controlled unavailable engine")), default, work).GetAwaiter().GetResult();
        Check(ReferenceEquals(result, primary), "An unavailable optional OCR engine discarded existing text.");
        Check(work.Calls == 1 && work.CropPixels == 180L * 60, "An unsuccessful read vanished from actual fallback metrics.");

        using var stop = new CancellationTokenSource();
        try
        {
            OcrRegionalReview.RecoverMissingAsync(bitmap, primary, missing, new Runtime(_ =>
            {
                stop.Cancel();
                return [];
            }), stop.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("A cancellation reported success after preserving primary OCR.");
    }

    private static void EmptyOnlyFallbackStillHandlesEmptyOrFailedPrimary()
    {
        using var bitmap = new Bitmap(180, 80);
        var weak = new OcrWord("Existing candidate", new(10, 20, 151, 16), new("native", "test", "latin", .12));
        var recovered = WindowsWord("Recovered whole image", new(10, 20, 151, 16));
        var fallbackCalls = 0;
        var fallback = new Runtime(image =>
        {
            Check(image.Size == bitmap.Size, "Empty primary did not retry the complete image.");
            fallbackCalls++;
            return [recovered];
        });
        foreach (var primary in new[] { new Runtime(_ => [weak]), new Runtime(_ => []),
                     new Runtime(_ => throw new OcrUnavailableException("controlled primary unavailable")) })
        {
            var runtime = new FastFirstOcrRuntime(primary, fallback, reviewPartial: false);
            var found = runtime.RecognizeAsync(bitmap, default).GetAwaiter().GetResult();
            Check(found.Count == 1 && ReferenceEquals(found[0], fallbackCalls == 0 ? weak : recovered),
                "Full-image fallback changed an existing line or dropped a full recovery.");
        }
        Check(fallbackCalls == 2, "The empty-only route reviewed healthy partial evidence or missed the empty result.");

        var unavailable = new Runtime(_ => throw new OcrUnavailableException("controlled fallback unavailable"));
        var blank = new FastFirstOcrRuntime(new Runtime(_ => []), unavailable, reviewPartial: false);
        Check(blank.RecognizeAsync(bitmap, default).GetAwaiter().GetResult().Count == 0,
            "An unavailable optional fallback turned a successful empty recognition into a failure.");
    }

    private static void OpaqueWindowsPixelsKeepTheirOrderAndChannels()
    {
        using var bitmap = new Bitmap(3, 2, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.White);
        bitmap.SetPixel(0, 0, Color.Red);
        bitmap.SetPixel(2, 1, Color.Blue);
        var pixels = OcrBitmapPixels.TryCopyOpaqueBgra(bitmap, default);
        Check(pixels is { Length: 24 } && pixels.AsSpan(0, 4).SequenceEqual(new byte[] { 0, 0, 255, 255 })
            && pixels.AsSpan(20, 4).SequenceEqual(new byte[] { 255, 0, 0, 255 }),
            "The Windows OCR direct copy changed channel layout or row order.");
        using var software = WindowsOcrRuntime.CreateSoftwareBitmapAsync(bitmap, default).GetAwaiter().GetResult();
        var buffer = new Windows.Storage.Streams.Buffer(24) { Length = 24 };
        software.CopyToBuffer(buffer);
        Windows.Security.Cryptography.CryptographicBuffer.CopyToByteArray(buffer, out var direct);
        Check(direct.AsSpan().SequenceEqual(pixels), "The Windows OCR bridge changed pixels in the native bitmap.");
        bitmap.SetPixel(2, 1, Color.FromArgb(100, Color.Black));
        Check(OcrBitmapPixels.TryCopyOpaqueBgra(bitmap, default) is null,
            "Transparent source pixels bypassed the original Windows decoder.");
    }

    private static OcrWord WindowsWord(string text, PixelRect bounds) => new(text, bounds, new("windows-ocr", "en-US", null, null));
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Runtime(Func<Bitmap, IReadOnlyList<OcrWord>> read) : IOcrRuntime
    {
        public Task<IReadOnlyList<OcrWord>> RecognizeAsync(Bitmap bitmap, CancellationToken cancellationToken) => Task.FromResult(read(bitmap));
    }
}
