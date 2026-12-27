using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;
using RapidOcrNet;
using SkiaSharp;

internal static class OcrNativeLineEvidenceProbe
{
    internal static int Replay(string[] args)
    {
        if (File.Exists(args[3])) throw new IOException("Use a fresh evidence path.");
        using var document = JsonDocument.Parse(File.ReadAllText(args[1]));
        var inputHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(args[2])));
        if (inputHash != document.RootElement.GetProperty("InputSha256").GetString())
            throw new InvalidOperationException("Native evidence belongs to another image.");
        using var source = new Bitmap(args[2]);
        var plan = OcrPreprocessingPlan.Create(source.Width, source.Height);
        using var prepared = plan.CreatePreparedBitmap(source);
        using var polarity = OcrPolarityPlan.CreatePreparedBitmap(prepared);
        using var pixels = OcrBitmapPixels.Copy(polarity, default);
        var selected = document.RootElement.GetProperty("SelectedBlocks").Deserialize<OcrTextBlock[]>()!;
        var declines = new List<object?>();
        using var trace = TranslationPipelineTrace.Push((kind, value) => {
            if (kind == "ocr_ctc_whitespace_declined") declines.Add(value);
        });
        var outcomes = new List<object>();
        var watch = Stopwatch.StartNew();
        foreach (var native in document.RootElement.GetProperty("NativeLines").EnumerateArray())
        {
            var text = native.GetProperty("Text").GetString()!;
            var bounds = native.GetProperty("Bounds").Deserialize<PixelRect>();
            var line = new TextLine {
                Chars = native.GetProperty("Chars").Deserialize<string[]>(),
                CharCols = native.GetProperty("CharCols").Deserialize<int[]>(),
                CharScores = native.GetProperty("CharScores").Deserialize<float[]>(),
                ColCount = native.GetProperty("ColCount").GetInt32()
            };
            // RapidOcrNet populates this numeric DTO property internally. A
            // saved replay restores that exact scalar; it does not infer it
            // from the recognizer's padded column count.
            typeof(TextLine).GetProperty(nameof(TextLine.LineTxtLen))!.SetValue(line,
                native.GetProperty("LineTxtLen").GetSingle());
            if (line.LineTxtLen != native.GetProperty("LineTxtLen").GetSingle())
                throw new InvalidOperationException("Saved CTC column geometry cannot be reconstructed exactly.");
            using var crop = new SKBitmap();
            if (!pixels.ExtractSubset(crop, new SKRectI((int)bounds.Left, (int)bounds.Top,
                (int)bounds.Right, (int)bounds.Bottom))) throw new InvalidOperationException("Saved line is outside its source image.");
            var evidence = selected.Single(block => block.PrimaryRecognitionText == text).PrimaryRecognitionWords[0].Evidence!;
            var repair = OcrNativeFieldWhitespace.TryCreate(crop, bounds, text, line, evidence);
            outcomes.Add(new { Text = text, Repair = repair });
        }
        File.WriteAllText(args[3], JsonSerializer.Serialize(new {
            Scope = "Exact saved native character alignment and original pixel crop; no model/desktop rerun",
            InputSha256 = inputHash, ElapsedMilliseconds = watch.ElapsedMilliseconds,
            AppSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(OcrService).Assembly.Location))),
            Outcomes = outcomes, Declines = declines
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"OCR_NATIVE_REPAIR_REPLAY_RECORDED elapsed={watch.ElapsedMilliseconds}ms");
        return 0;
    }

    internal static int Run(string[] args)
    {
        var output = Path.GetFullPath(args[2]);
        if (File.Exists(output)) throw new IOException("Use a fresh evidence path.");
        var fragments = args[3].Split('|', StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<JsonElement>();
        var declines = new List<JsonElement>();
        using var trace = TranslationPipelineTrace.Push((kind, value) => {
            if (kind is not ("ocr_ctc_line" or "ocr_ctc_whitespace_declined")) return;
            var element = JsonSerializer.SerializeToElement(value);
            if (fragments.Any(fragment => element.GetProperty("Text").GetString()!.Contains(fragment, StringComparison.Ordinal)))
                (kind == "ocr_ctc_line" ? lines : declines).Add(element);
        });
        using var source = new Bitmap(args[1]);
        using var ocr = OcrService.CreateForCommonMachine();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var watch = Stopwatch.StartNew();
        var result = ocr.RecognizeAsync(source, stop.Token).GetAwaiter().GetResult();
        var blocks = result.Blocks.Where(block => fragments.Any(fragment => block.Text.Contains(fragment, StringComparison.Ordinal))).ToArray();
        var report = new {
            Scope = "Authorized saved image, actual local CommonMachine OCR; native character positions for selected lines only",
            AppSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(OcrService).Assembly.Location))),
            InputSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(args[1]))),
            result.IsSuccess, result.Status, ElapsedMilliseconds = watch.ElapsedMilliseconds,
            NativeLines = lines, Declines = declines, SelectedBlocks = blocks
        };
        File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"OCR_NATIVE_LINE_EVIDENCE_RECORDED lines={lines.Count} blocks={blocks.Length} elapsed={watch.ElapsedMilliseconds}ms");
        return result.IsSuccess && lines.Count > 0 ? 0 : 1;
    }
}
