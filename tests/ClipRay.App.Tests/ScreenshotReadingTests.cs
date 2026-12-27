using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;
using SkiaSharp;

internal static class ScreenshotReadingTests
{
    private static void SwitchEvidence()
    {
        using var image = new SKBitmap(116, 54, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(image);
        using var ink = new SKPaint { Color = SKColors.SlateBlue };
        using var white = new SKPaint { Color = SKColors.White };
        foreach (var x in new[] { 38, 63 })
        {
            ink.IsAntialias = white.IsAntialias = true;
            var offset = x == 38 ? 0f : .5f;
            canvas.Clear(SKColors.White);
            canvas.DrawRect(35 + offset, 16 + offset, 44, 22, ink);
            canvas.DrawRect(x + offset, 20 + offset, 13, 14, white);
            var box = new SKRectI(x - 7, 10, x + 20, 44);
            ScriptOcrCandidate[] weak = [new("", 0, "latin"), new("□", .57, "cjk"), new("마", .2, "korean")];
            Check(OcrSwitchShape.IsSwitch(image, box, weak), "A weak switch reading triggered another OCR pass.");
            Check(!OcrSwitchShape.IsSwitch(image, box, [.. weak, new("O", .99, "latin")]),
                "A strong reading was discarded.");
            canvas.DrawRect(x + 4, 24, 4, 4, ink);
            Check(!OcrSwitchShape.IsSwitch(image, box, weak), "Text or an outlined glyph became a solid thumb.");
        }
    }

    internal static void Controls()
    {
        SwitchEvidence();
        OcrColumnIconTests.Run();
        foreach (var dark in new[] { false, true })
        {
            using var source = new Bitmap(233, 228);
            var backing = dark ? Color.FromArgb(41, 43, 52) : Color.FromArgb(244, 246, 249);
            var ink = dark ? Color.FromArgb(244, 246, 252) : Color.FromArgb(31, 39, 59);
            var words = new List<OcrWord>();
            using (var g = Graphics.FromImage(source))
            using (var pen = new Pen(dark ? Color.LightGray : Color.SlateGray, 1.6f))
            using (var brush = new SolidBrush(ink))
            using (var font = new Font("Segoe UI", 16, GraphicsUnit.Pixel))
            {
                g.Clear(backing);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                string[] labels = ["General", "Appearance", "Storage", "About"];
                string[] marks = ["o", "0", "ㅇ", "O"];
                for (var i = 0; i < labels.Length; i++)
                {
                    var y = 23 + 51 * i;
                    g.DrawEllipse(pen, 30, y + 4, 13, 13);
                    g.DrawString(labels[i], font, brush, 57, y);
                    words.Add(new(marks[i], new(23, y - 2, 30, 25), new("fixture", "fixture", "latin", .39))
                        { IsDetectedLine = true });
                    words.Add(new(labels[i], new(51, y - 3, i == 0 ? 71 : 110, 28)) { IsDetectedLine = true });
                }
            }

            var fallback = new CountFallback();
            var observations = OcrRegionalReview.ReviewAsync(source, words, fallback, default).GetAwaiter().GetResult();
            Check(fallback.Calls == 0 && observations.Count == 8, "Repeated ring controls triggered regional OCR.");
            var mixed = new List<OcrWord> { words[0], words[1] };
            for (var i = 2; i < words.Count; i += 2)
            {
                var label = words[i + 1];
                mixed.Add(label with { Bounds = new PixelRect(23, label.Bounds.Top, label.Bounds.Right - 23, label.Bounds.Height) });
            }
            var confirmed = RepeatedRowMarkers.Find(source, mixed.Select(w => (w.Text, w.Bounds)).ToArray());
            Check(confirmed.SetEquals([words[0].Bounds]), "Merged controls did not corroborate the separate marker.");
            var unchanged = OcrRegionalReview.ReviewAsync(source, mixed, fallback, default).GetAwaiter().GetResult();
            Check(fallback.Calls == 0 && unchanged.Count == mixed.Count && mixed.All(unchanged.Contains), "A mixed gutter reran OCR or removed a label.");
            var singlePeer = mixed.Take(3).Append(words[7]).Select(w => (w.Text, w.Bounds)).ToArray();
            Check(RepeatedRowMarkers.Find(source, singlePeer).Count == 0, "Two rows cannot prove a graphic.");
            // Only the word that actually sits over the ring is removable. An O
            // in the label itself must survive even with the other rings present.
            var joined = mixed.Skip(2).Select((line, i) => new OcrTextBlock(line.Text, line.Bounds, [words[3 + 2 * i]])).ToArray();
            var firstLabel = words[1] with { Bounds = new PixelRect(65, words[1].Bounds.Top, 52, 28) };
            var prefix = new OcrWord("O", new(32, 20, 8, 28));
            var fused = new OcrTextBlock("O General", new(23, 20, 99, 28), [prefix, firstLabel]);
            var normalized = RepeatedRowMarkers.ForTranslation(source, [fused, .. joined]);
            Check(normalized.Count == 4 && normalized[0].Text == "General" && normalized[0].Bounds.Left > 44
                && normalized[0].Words.Single() == firstLabel && normalized[0].PrimaryRecognitionWords[0] == prefix,
                "A ring in a detected label leaked into translation or lost the original word evidence.");
            var real = fused with { Words = [prefix with { Bounds = new(57, 20, 8, 28) }, firstLabel with { Bounds = new(75, 20, 42, 28) }] };
            Check(RepeatedRowMarkers.ForTranslation(source, [real, .. joined])[0] == real
                && RepeatedRowMarkers.ForTranslation(source, [fused, joined[0]])[0] == fused,
                "A literal O after a control or an uncorroborated O was removed.");
            var blocks = OcrBlockGrouping.GroupWords(observations);
            var regions = VisualTextRegionBuilder.Build(blocks, source);
            Check(regions.Select(r => r.SourceText).SequenceEqual(["General", "Appearance", "Storage", "About"]),
                "Round list controls became foreign words or removed a label.");
            var general = regions[0];
            using var mask = TextReplacementMask.Build(source, general);
            var found = false;
            for (var y = 20; y < 48; y++)
            for (var x = 107; x < 118; x++)
            {
                var pixel = source.GetPixel(x, y);
                if (Math.Abs(pixel.R - backing.R) + Math.Abs(pixel.G - backing.G) + Math.Abs(pixel.B - backing.B) < 100) continue;
                found = true;
                Check(mask.Mask.GetPixel(x, y).A > 0, "A terminal ClearType stroke was excluded as a badge.");
            }
            Check(found && general.Bounds.Right >= 114, "The terminal stroke sample was not exercised.");
            Check(VisualTextRegionBuilder.Build([blocks.First(block => block.Text == "o")], source).Count == 1,
                "A single letter in isolation is not a repeated graphic.");
            var noLabels = words.Where((_, i) => i % 2 == 0).Select(w => (w.Text, w.Bounds))
                .Concat(Enumerable.Range(0, 3).Select(i => ("far", new PixelRect(180, i * 50, 20, 20)))).ToArray();
            Check(RepeatedRowMarkers.Find(source, noLabels).Count == 0, "No adjacent text was available to prove a marker.");
        }
    }

    internal static void ClearTypeEmphasis()
    {
        foreach (var dark in new[] { false, true })
        foreach (var accent in new[] { false, true })
        {
            using var image = new Bitmap(520, 64);
            using var font = new Font("Segoe UI", 17, GraphicsUnit.Pixel);
            using var format = StringFormat.GenericTypographic;
            var words = new List<OcrWord>();
            var foreground = dark ? Color.FromArgb(174, 184, 198) : Color.FromArgb(90, 101, 112);
            var accentColor = dark ? Color.FromArgb(110, 184, 255) : Color.FromArgb(0, 80, 189);
            var x = 15f;
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(dark ? Color.FromArgb(27, 29, 36) : Color.White);
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                foreach (var label in new[] { "Choose", "which", "updates", "you", "want" })
                {
                    using var brush = new SolidBrush(accent && label == "updates" ? accentColor : foreground);
                    var width = g.MeasureString(label, font, int.MaxValue, format).Width;
                    g.DrawString(label, font, brush, x, 16, format);
                    words.Add(new(label, new(x - 1, 13, width + 2, 30)));
                    x += width + 6;
                }
            }
            var block = new OcrTextBlock("Choose which updates you want", new(12, 13, x - 14, 30), words);
            var spans = VisualTextRegionBuilder.EstimateStyleSpans(image, [block], [block]);
            if (accent)
                Check(spans.Any(span => span.Text == "updates" && span.Style.Confidence != VisualStyleConfidence.Low
                    && Math.Abs(span.Style.ForegroundColor.B - accentColor.B) < 12),
                    "A real color change inside a ClearType sentence lost its alignment.");
            else
                Check(spans.Count == 0, "A uniform ClearType line created a paid style-alignment request.");
        }
    }

    internal static void QuantityLiterals()
    {
        foreach (var value in new[] { "3.4 MB", "5.6 GiB", "120 Hz", "48 kHz", "12.5 MB/s", "8 Mbps", "96 dpi", "22 °C", "144px" })
        {
            var r = new TranslationRequest("auto", "简体中文", value, textKind: TranslationTextKind.Body, scene: "screen_capture");
            var block = TranslationBlockContract.Create([r]).Single();
            Check(TranslationBlockContract.CanBypassModel(block)
                && TranslationBlockContract.BypassModel(block).SemanticOutcome == TranslationSemanticOutcome.IntentionallyPreserved,
                "A unit symbol requested a paid retry or counted as a translation.");
        }
        foreach (var phrase in new[] { "3.4 MB used", "Only 3.4 GB left", "Check in 5 days", "10 GB remaining", "Allow", "Shift to 120 Hz", "3.4 MB\nDetails" })
        {
            var r = new TranslationRequest("auto", "简体中文", phrase, textKind: TranslationTextKind.Body, scene: "screen_capture");
            Check(!TranslationBlockContract.CanBypassModel(TranslationBlockContract.Create([r]).Single()),
                "A measurement suppressed adjacent natural language: " + phrase);
        }
    }

    internal static void CropGeometry()
    {
        using var line = new SKBitmap(160, 36, SKColorType.Bgra8888, SKAlphaType.Premul);
        line.Erase(SKColors.White);
        using (var g = new SKCanvas(line))
        using (var fill = new SKPaint { Color = SKColors.Black })
            g.DrawRect(10, 10, 120, 16, fill);
        var pixels = OcrLineRecognitionCache.Snapshot(line, default);
        using var focused = OcrLineCrop.Focus(line, pixels);
        Check(focused is { Width: 160, Height: 22 } && focused.GetPixel(10, 3) == SKColors.Black
            && focused.GetPixel(129, 18) == SKColors.Black && line.Height == 36, "Blank-row focus changed ink or horizontal geometry.");
        line.SetPixel(61, 1, SKColors.DarkGray);
        using var accent = OcrLineCrop.Focus(line, OcrLineRecognitionCache.Snapshot(line, default));
        Check(accent is null, "An isolated accent or dot disappeared from a line crop.");
        using var shortText = new SKBitmap();
        Check(line.ExtractSubset(shortText, new(0, 0, 48, 36)), "Short-label crop could not be built.");
        using var narrowed = OcrLineCrop.Focus(shortText, OcrLineRecognitionCache.Snapshot(shortText, default));
        Check(narrowed is null, "Short controls such as API lost their original margins.");
        using var retained = OcrLineCrop.Focus(shortText, OcrLineRecognitionCache.Snapshot(shortText, default), true);
        Check(retained is null, "Small screenshot controls lost their margins.");

        using var prose = new SKBitmap(410, 33, SKColorType.Bgra8888, SKAlphaType.Premul);
        prose.Erase(SKColors.White);
        using var brush = new SKPaint { Color = SKColors.Black };
        using (var canvas = new SKCanvas(prose)) canvas.DrawRect(8, 10, 380, 18, brush);
        var raw = OcrLineRecognitionCache.Snapshot(prose, default);
        using var live = OcrLineCrop.Focus(prose, raw);
        using var readable = OcrLineCrop.Focus(prose, raw, true);
        Check(live is null && readable is { Height: 26, Width: 410 } && readable.GetPixel(8, 4) == SKColors.Black
            && readable.GetPixel(387, 21) == SKColors.Black, "Long prose lost strokes or changed the live crop.");
        prose.SetPixel(8, 0, SKColors.Black);
        using var edge = OcrLineCrop.Focus(prose, OcrLineRecognitionCache.Snapshot(prose, default), true);
        Check(edge is null, "An edge mark was trimmed without a clear opposite margin.");

        using var name = new SKBitmap(87, 38, SKColorType.Bgra8888, SKAlphaType.Premul);
        name.Erase(SKColors.White);
        using (var canvas = new SKCanvas(name))
            for (var x = 8; x < 72; x += 8) canvas.DrawRect(x, 13, 6, 11, brush);
        using var compact = OcrLineCrop.Focus(name, OcrLineRecognitionCache.Snapshot(name, default), true);
        Check(compact is { Height: 24, Width: 87 } && compact.GetPixel(8, 6) == SKColors.Black,
            "A dense filename lost its strokes or stayed too small to read.");
        using (var canvas = new SKCanvas(name))
        using (var blank = new SKPaint { Color = SKColors.White }) canvas.DrawRect(24, 0, 16, 38, blank);
        using var separated = OcrLineCrop.Focus(name, OcrLineRecognitionCache.Snapshot(name, default), true);
        Check(separated is null, "A detached icon was magnified together with a label.");
    }

    private sealed class CountFallback : IOcrRuntime
    {
        internal int Calls { get; private set; }
        public Task<IReadOnlyList<OcrWord>> RecognizeAsync(Bitmap bitmap, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<OcrWord>>([]);
        }
    }

    private static void Check(bool valid, string failure)
    {
        if (!valid) throw new InvalidOperationException(failure);
    }
}
