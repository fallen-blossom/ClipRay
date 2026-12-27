using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using ClipRay.App.Infrastructure;
using ClipRay.App.Ocr;
using ClipRay.Core.Geometry;
using RapidOcrNet;
using SkiaSharp;

internal static class OcrLineRecognizerEvidence
{
    internal static int Run()
    {
        NativeRuntimePrivacy.Initialize();
        var v5 = Path.Combine(AppContext.BaseDirectory, "models", "v5");
        var cjk = RapidOcrModelPaths.ResolveForRuntime();
        var korean = KoreanRapidOcrModelPaths.ResolveForRuntime();
        var models = new[]
        {
            (Script: "latin", Model: Path.Combine(v5, "latin_PP-OCRv5_rec_mobile_infer.onnx"),
                Dictionary: Path.Combine(v5, "ppocrv5_latin_dict.txt")),
            (Script: "cjk", Model: cjk.Recognizer, Dictionary: cjk.Dictionary),
            (Script: "korean", Model: korean.Recognizer, Dictionary: korean.Dictionary),
        };
        using var wide = DrawLine(1240, 36, "Arial", 23,
            "Keep every checkbox visible. Open the settings menu and review the saved capture before closing this window.", Color.Navy);
        using var small = DrawLine(58, 23, "Arial", 14, "About", Color.Black);
        using var numeric = DrawLine(200, 31, "Consolas", 19, "10:30 PM, 117.50", Color.DarkGreen);
        using var chinese = DrawLine(340, 33, "Microsoft YaHei", 22, "本地识别与英文 Mixed 内容。", Color.Black);
        using var japanese = DrawLine(380, 49, "Yu Gothic", 23, "明日も利用できます。", Color.DarkSlateBlue);
        using var hangul = DrawLine(400, 39, "Malgun Gothic", 23, "한국어 본문을 읽습니다.", Color.Black);
        using var gray = numeric.Copy(SKColorType.Gray8);
        using var narrow = new SKBitmap(1, 48, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var unsupported = wide.Copy(SKColorType.Rgba8888);
        narrow.Erase(SKColors.White);
        SKBitmap[] normal = [wide, small, numeric, chinese, japanese, hangul, gray];

        for (var i = 0; i < models.Length; i++)
        {
            var entry = models[i];
            var model = LocalPathPolicy.RequireLocal(entry.Model);
            var dictionary = LocalPathPolicy.RequireLocal(entry.Dictionary);
            var referenceCold = 0d;
            var directCold = 0d;
            var referenceAllocated = 0L;
            var directAllocated = 0L;
            var referenceWarm = 0d;
            var directWarm = 0d;
            TextLine? referenceFirst = null;
            TextLine? directFirst = null;
            TextLine[] referenceResults = [];
            TextLine[] directResults = [];
            (TextLine? Line, Type? Error) referenceNarrow = default;
            (TextLine? Line, Type? Error) directNarrow = default;
            (TextLine? Line, Type? Error) referenceUnsupported = default;
            (TextLine? Line, Type? Error) directUnsupported = default;
            if (i % 2 == 0) { ReadReference(); ReadDirect(); }
            else { ReadDirect(); ReadReference(); }

            CheckEqual(referenceFirst!, directFirst!, entry.Script + " first");
            for (var j = 0; j < normal.Length; j++) CheckEqual(referenceResults[j], directResults[j], $"{entry.Script} fixture {j}");
            CheckOutcome(referenceNarrow, directNarrow, entry.Script + " narrow");
            CheckOutcome(referenceUnsupported, directUnsupported, entry.Script + " unsupported format");
            var native = entry.Script == "latin" ? referenceResults[0] : entry.Script == "cjk" ? referenceResults[3] : referenceResults[5];
            var text = string.Concat(native.Chars ?? []);
            if (entry.Script == "latin" ? !text.Contains("checkbox", StringComparison.OrdinalIgnoreCase)
                : entry.Script == "cjk" ? !text.Any(ch => ch is >= '\u3400' and <= '\u9fff') : !ScriptSupplementalOcr.ContainsHangul(text))
                throw new InvalidOperationException($"The {entry.Script} fixture does not prove native-script recognition.");
            if (entry.Script == "cjk" && !string.Concat(referenceResults[4].Chars ?? []).Any(ch => ch is >= '\u3041' and <= '\u3096'))
                throw new InvalidOperationException("The Japanese fixture does not prove Japanese recognition.");

            Console.WriteLine(FormattableString.Invariant($"OCR_LINE_NATIVE script={entry.Script} cold-reference={referenceCold:F1}ms cold-direct={directCold:F1}ms warm-reference={referenceWarm:F1}ms warm-direct={directWarm:F1}ms reference-bytes={referenceAllocated} direct-bytes={directAllocated} lines={normal.Length}"));

            void ReadReference()
            {
                var clock = Stopwatch.StartNew();
                using var options = OcrExecutionPolicy.CreateSessionOptions();
                using var recognizer = new TextRecognizer();
                recognizer.InitModel(model, dictionary, options);
                referenceFirst = recognizer.GetTextLine(wide);
                referenceCold = clock.Elapsed.TotalMilliseconds;
                (referenceResults, referenceWarm, referenceAllocated) = ReadWarm(recognizer.GetTextLine);
                referenceNarrow = Outcome(() => recognizer.GetTextLine(narrow));
                referenceUnsupported = Outcome(() => recognizer.GetTextLine(unsupported));
            }

            void ReadDirect()
            {
                var clock = Stopwatch.StartNew();
                using var options = OcrExecutionPolicy.CreateSessionOptions();
                using var recognizer = new CompatibleOcrLineRecognizer(model, dictionary, options);
                TextLine Read(SKBitmap input) => recognizer.TryReadDirect(input)
                    ?? throw new InvalidOperationException($"The {entry.Script} direct path did not run for {input.Width}×{input.Height} {input.ColorType}.");
                directFirst = Read(wide);
                directCold = clock.Elapsed.TotalMilliseconds;
                (directResults, directWarm, directAllocated) = ReadWarm(Read);
                if (recognizer.TryReadDirect(unsupported) is not null)
                    throw new InvalidOperationException("Unsupported image layout did not leave the direct path.");
                directNarrow = Outcome(() => recognizer.GetTextLine(narrow));
                directUnsupported = Outcome(() => recognizer.GetTextLine(unsupported));
                CheckEqual(directFirst, Read(wide), entry.Script + " after fallback");
                Parallel.For(1, 5, index => CheckEqual(directResults[index], Read(normal[index]),
                    $"{entry.Script} concurrent fixture {index}"));
            }

            (TextLine[], double Milliseconds, long Allocated) ReadWarm(Func<SKBitmap, TextLine> read)
            {
                var bytes = GC.GetAllocatedBytesForCurrentThread();
                var clock = Stopwatch.StartNew();
                var lines = normal.Select(read).ToArray();
                return (lines, clock.Elapsed.TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - bytes);
            }
        }
        DetectorParity(v5, normal);
        Console.WriteLine("OCR_LINE_RECOGNIZER_PARITY_PASSED");
        return 0;
    }

    private static void DetectorParity(string v5, SKBitmap[] lines)
    {
        using var options = OcrExecutionPolicy.CreateSessionOptions();
        var model = Path.Combine(v5, "ch_PP-OCRv5_mobile_det.onnx");
        using var reference = new RapidOcr();
        reference.InitModels(model, Path.Combine(v5, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"),
            Path.Combine(v5, "latin_PP-OCRv5_rec_mobile_infer.onnx"), Path.Combine(v5, "ppocrv5_latin_dict.txt"), options);
        using var direct = new CompatibleOcrDetector(model, options);
        using var fallback = new CompatibleOcrDetector(model, options, direct: false);
        using var page = new SKBitmap(1375, 531, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(page))
        {
            canvas.Clear(SKColors.White);
            for (var i = 0; i < lines.Length; i++) canvas.DrawBitmap(lines[i], 27, 17 + i * 65);
        }
        using var empty = new SKBitmap(73, 14, SKColorType.Bgra8888, SKAlphaType.Premul);
        empty.Erase(SKColors.White);
        var settings = RapidOcrOptions.Default with { DoAngle = false, UnClipRatio = 1.0f };
        foreach (var input in new[] { empty, lines[1], lines[3], page })
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var boxes = reference.DetectBoxes(input, settings);
            var referenceBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            before = GC.GetAllocatedBytesForCurrentThread();
            var fast = direct.Detect(input, default);
            var fastBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            var compatible = fallback.Detect(input, default);
            if (!direct.UsedDirect || fallback.UsedDirect || (input == page && boxes.Count < 4)
                || (input == empty && boxes.Count != 0))
                throw new InvalidOperationException("Detector comparison has no valid positive/negative or skipped its intended path.");
            foreach (var actual in new[] { fast, compatible })
            {
                if (boxes.Count != actual.Count || boxes.Where((box, i) =>
                    BitConverter.SingleToInt32Bits(box.Score) != BitConverter.SingleToInt32Bits(actual[i].Score)
                    || !box.BoxPoints.SequenceEqual(actual[i].BoxPoints)).Any())
                    throw new InvalidOperationException($"Detector count, score or coordinates changed on {input.Width}x{input.Height}.");
            }
            Console.WriteLine($"OCR_DETECTOR {input.Width}x{input.Height} boxes={boxes.Count} reference-bytes={referenceBytes} direct-bytes={fastBytes}");
        }
        try
        {
            direct.Detect(page, new CancellationToken(true));
            throw new InvalidOperationException("Detector ignored caller cancellation.");
        }
        catch (OperationCanceledException) { }
    }

    private static SKBitmap DrawLine(int width, int height, string family, float size, string text, Color color)
    {
        using var source = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(source);
        using var font = new Font(family, size, FontStyle.Regular, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(color);
        using var format = StringFormat.GenericTypographic;
        graphics.Clear(Color.White);
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        graphics.DrawString(text, font, brush, 1, 1, format);
        return OcrBitmapPixels.Copy(source, default);
    }

    private static void CheckEqual(TextLine reference, TextLine direct, string fixture)
    {
        if (!(reference.Chars ?? []).SequenceEqual(direct.Chars ?? [])
            || !(reference.CharScores ?? []).Select(BitConverter.SingleToInt32Bits)
                .SequenceEqual((direct.CharScores ?? []).Select(BitConverter.SingleToInt32Bits))
            || !(reference.CharCols ?? []).SequenceEqual(direct.CharCols ?? [])
            || reference.ColCount != direct.ColCount
            || NativeOcrWordGeometry.ColumnSpan(reference) != NativeOcrWordGeometry.ColumnSpan(direct))
            throw new InvalidOperationException($"Line, raw confidence or CTC geometry drifted for {fixture}. "
                + $"Reference={string.Concat(reference.Chars ?? [])}, direct={string.Concat(direct.Chars ?? [])}.");
        var evidence = new OcrWordEvidence("fixture", "fixture", null, null);
        var bounds = new PixelRect(9, 12, 540, 26);
        var source = string.Concat(reference.Chars ?? []);
        var referenceWords = NativeOcrWordGeometry.FromCtcLine(reference, bounds, source, evidence);
        var directWords = NativeOcrWordGeometry.FromCtcLine(direct, bounds, source, evidence);
        if (!referenceWords.Select(word => (word.Text, word.Bounds, word.Evidence))
                .SequenceEqual(directWords.Select(word => (word.Text, word.Bounds, word.Evidence))))
            throw new InvalidOperationException($"Rendered word geometry drifted for {fixture}.");
    }

    private static (TextLine? Line, Type? Error) Outcome(Func<TextLine> read)
    {
        try { return (read(), null); }
        catch (Exception error) { return (null, error.GetType()); }
    }

    private static void CheckOutcome((TextLine? Line, Type? Error) reference, (TextLine? Line, Type? Error) direct, string fixture)
    {
        if (reference.Error != direct.Error) throw new InvalidOperationException($"Fallback behavior drifted for {fixture}.");
        if (reference.Error is null) CheckEqual(reference.Line!, direct.Line!, fixture);
    }
}
