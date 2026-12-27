using System.Drawing;
using System.Drawing.Text;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;

internal static class OcrColumnIconTests
{
    internal static void Run()
    {
        foreach (var dark in new[] { false, true })
        {
            using var image = new Bitmap(435, 332);
            string[] labels = ["View details", "Share changes", "Clear filters", "Save project"];
            string[] readings = ["Q", "O", "0", "AU"];
            var words = new List<OcrWord>();
            for (int i = 0; i < labels.Length; i++)
            {
                words.Add(new(readings[i], new(20, i * 80 + 13, 40, 40),
                    new("test", "test", "latin", .32)) { IsDetectedLine = true });
                words.Add(new(labels[i], new(117, i * 80 + 13, 210, 40)) { IsDetectedLine = true });
            }
            void Draw(string[] symbols)
            {
                using var g = Graphics.FromImage(image);
                g.Clear(dark ? Color.FromArgb(25, 29, 36) : Color.FromArgb(248, 249, 252));
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                using var icon = new Font("Segoe UI Symbol", 24, GraphicsUnit.Pixel);
                using var caption = new Font("Segoe UI", 24, FontStyle.Bold, GraphicsUnit.Pixel);
                using var ink = new SolidBrush(dark ? Color.FromArgb(134, 180, 250) : Color.FromArgb(37, 84, 165));
                for (int i = 0; i < labels.Length; i++)
                {
                    g.DrawString(symbols[i], icon, ink, 27, i * 80 + 18);
                    g.DrawString(labels[i], caption, dark ? Brushes.WhiteSmoke : Brushes.Black, 117, i * 80 + 15);
                }
            }

            Draw(["⚙", "◎", "❶", "⏯"]);
            var marked = OcrColumnIcons.Mark(image, words, default);
            Check(marked[0].IsColumnIcon && marked[2].IsColumnIcon && marked[6].IsColumnIcon,
                "A repeated icon gutter was not recognized.");
            Check(!marked[4].IsColumnIcon && marked.Where((_, i) => i % 2 != 0).All(w => !w.IsColumnIcon),
                "A numbered badge or a caption was marked as a graphic.");
            Check(!OcrQualityPolicy.NeedsReview([marked[0]], image.Width, image.Height)
                && OcrQualityPolicy.NeedsReview([marked[4]], image.Width, image.Height), "Review gate ignored icon evidence.");
            Check(words.All(w => !w.IsColumnIcon) && !OcrColumnIcons.Mark(image, words.Take(4).ToArray(), default)
                .Any(w => w.IsColumnIcon), "An isolated pair or the cached source was changed.");
            var numbers = words.Select((w, i) => i % 2 == 0 ? w with { Text = (i / 2 + 1).ToString() } : w).ToArray();
            Check(OcrColumnIcons.Mark(image, numbers, default).All(w => !w.IsColumnIcon), "Number column lost its protection.");

            var blocks = OcrBlockGrouping.GroupWords(marked);
            var region = new VisualTextRegion("icon", marked[0].Text, [blocks[0]], marked[0].Bounds,
                VisualTextRole.Control, VisualStructureConfidence.High) { OriginalOcrWords = [marked[0]] };
            Check(OcrColumnIcons.OwnsRegion(region)
                && !OcrColumnIcons.OwnsRegion(region with { OriginalOcrWords = [marked[0], marked[1]] })
                && !OcrColumnIcons.OwnsRegion(region with { SourceText = "OK" })
                && !OcrColumnIcons.OwnsRegion(region with { Bounds = marked[1].Bounds }),
                "Evidence escaped its original region.");
            VerifyRequests(image, blocks, labels);

            Draw(["●", "❶", "❷", "❸"]);
            var badges = OcrColumnIcons.Mark(image, words, default);
            Check(badges[0].IsColumnIcon && badges.Skip(1).All(w => !w.IsColumnIcon),
                "A filled dot and a numbered circle were treated alike.");

            Draw(["🔍", "🔔", "⭐", "▨"]);
            var supplementary = OcrColumnIcons.Mark(image, words, default);
            Check(supplementary[0].IsColumnIcon && supplementary[2].IsColumnIcon && supplementary[4].IsColumnIcon &&
                supplementary[6].IsColumnIcon, "Search, bell, star or patterned UI glyph was split or lost.");
            Draw(["···", "…", "1", "日"]);
            var menuWords = words.Select((word, index) => index % 2 == 0 ? word with { Text = "..." } : word).ToArray();
            var menus = OcrColumnIcons.Mark(image, menuWords, default);
            Check(menus[0].IsColumnIcon && menus[2].IsColumnIcon && !menus[4].IsColumnIcon && !menus[6].IsColumnIcon,
                "Menu ellipsis recognition lost dot geometry or trusted the text alone.");
            Draw(["1", "⑥", "Δ", "口"]);
            Check(OcrColumnIcons.Mark(image, words, default).All(w => !w.IsColumnIcon),
                "A genuine number, letter, enclosed digit or ideogram became an icon.");
            Draw(["O", "Q", "A", "日"]);
            Check(OcrColumnIcons.Mark(image, words, default).All(w => !w.IsColumnIcon),
                "Genuine single letters or East Asian text became icons.");
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            try { OcrColumnIcons.Mark(image, words, stop.Token); }
            catch (OperationCanceledException) { continue; }
            throw new InvalidOperationException("Icon matching ignored cancellation.");
        }
    }

    private static void VerifyRequests(Bitmap image, IReadOnlyList<OcrTextBlock> blocks, string[] labels)
    {
        int calls = 0;
        Task<IReadOnlyList<TranslationResult>> Translate(TranslationRouteKind route,
            IReadOnlyList<TranslationRequest> requests, CancellationToken token)
        {
            calls++;
            var texts = requests.Select(r => r.OcrText).ToArray();
            Check(!texts.Any(text => text is "Q" or "O" or "AU"), "An icon reached the provider.");
            if (calls == 1) Check(labels.All(texts.Contains), "A real label was lost.");
            else Check(texts.SequenceEqual([labels[1]]), "Retry included a completed label or a preserved icon.");
            return Task.FromResult<IReadOnlyList<TranslationResult>>(texts.Select(text =>
                text == labels[1] && calls == 1 ? new TranslationResult(false, "", "unavailable")
                    : new TranslationResult(true, text, "source-preserved")).ToArray());
        }

        var app = new TranslationApplicationOrchestrator((_, _) =>
            Task.FromResult(new OcrRecognitionResult(true, blocks, "completed")), Translate);
        ApplicationTranslationOutcome Read(ApplicationTranslationOutcome? old = null) =>
            app.ExecuteAsync(image, TranslationRouteKind.DeepSeekFlash, "简体中文", x => x, null, null, default, old)
                .GetAwaiter().GetResult();
        var initial = Read();
        Check(!initial.IsSuccess && initial.Results.Count == initial.Regions.Count
            && initial.Results.Count(r => !r.IsSuccess) == 1 && initial.Regions.Any(OcrColumnIcons.OwnsRegion),
            "A failed caption was hidden by an icon.");
        var retry = Read(initial);
        Check(calls == 2 && retry.IsSuccess && retry.Results.Select(r => r.Text)
            .SequenceEqual(retry.Regions.Select(r => r.SourceText)), "Retry broke the original positional mapping.");
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }
}
