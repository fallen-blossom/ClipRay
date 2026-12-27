using System.Drawing;
using ClipRay.App.Ocr;
using ClipRay.Core.Geometry;

internal static class OcrGeometryRegionTests
{
    public static void Run()
    {
        CompleteLineCropRestoresWordGeometryAndParents();
        MultipleUnresolvedLinesUseOneContextualCall();
        UniformWordRepairRetainsThePreviousRefinementScope();
        PartialOrDifferentCharactersPreservePrimaryEvidence();
        ResolvedGeometryDoesNotRunAnotherRecognizer();
        CancellationRemainsEffective();
        SparseTilesKeepOwnershipAndRestoreCoordinates();
        LetterTrackingIsNotAWordSeparator();
        Console.WriteLine("OCR_GEOMETRY_REGION_PASSED");
    }

    private static void CompleteLineCropRestoresWordGeometryAndParents()
    {
        using var source = Create(out var styled);
        var resolved = new OcrTextBlock("An already resolved sibling", new(500, 80, 220, 24),
            [new("An already", new(500, 80, 100, 24)), new("resolved sibling", new(610, 80, 110, 24))]);
        var calls = 0;
        var result = Refine(source, [styled, resolved], (image, _) => {
            calls++;
            Check(image.Width == 208 && image.Height == 72,
                "A resolved sibling expanded the complete-line geometry crop.");
            return [new("Two", new(24, 24, 70, 24)), new("Words", new(104, 24, 80, 24))];
        });
        Check(calls == 1 && result[0].Text == styled.Text && result[0].Words.Count == 2
            && result[0].Words[0].Bounds == new PixelRect(100, 80, 70, 24)
            && result[0].Words[1].Bounds == new PixelRect(180, 80, 80, 24),
            "Windows crop coordinates or complete source text were changed incorrectly.");
        Check(result[0].PrimaryRecognitionText == styled.Text
            && ReferenceEquals(result[0].PrimaryRecognitionWords.Single(), styled.Words.Single()),
            "Borrowed geometry discarded original parent text or recognition evidence.");
        Check(ReferenceEquals(result[1], resolved), "Resolved sibling evidence was rebuilt by geometry refinement.");
    }

    private static void MultipleUnresolvedLinesUseOneContextualCall()
    {
        using var source = Create(out var first);
        var second = new OcrTextBlock("Another word", new(100, 180, 160, 24), [new("Another word", new(100, 180, 160, 24))]);
        var calls = 0;
        var result = Refine(source, [first, second], (image, _) => {
            calls++;
            Check(image.Width == 208 && image.Height == 172, "Multiple complete lines lost their shared contextual bounds.");
            return [];
        });
        Check(calls == 1 && ReferenceEquals(result[0], first) && ReferenceEquals(result[1], second),
            "Unsuccessful geometry review lost source lines or restarted Windows per line.");
    }

    private static void UniformWordRepairRetainsThePreviousRefinementScope()
    {
        using var source = Create(out var styled);
        var uniform = new OcrTextBlock("saveproject", new(500, 80, 160, 24), [new("saveproject", new(500, 80, 160, 24))]);
        using (var graphics = Graphics.FromImage(source)) graphics.FillRectangle(Brushes.Black, 502, 82, 156, 20);
        Check(!OcrStyleGeometryRefiner.NeedsRefinement(source, [uniform]), "Uniform word fixture unexpectedly requires style geometry.");
        var result = Refine(source, [styled, uniform], (image, _) => {
            Check(image.Width == 608 && image.Height == 72, "A word eligible for the old refinement pass was excluded from the crop.");
            return [new("save", new(424, 24, 55, 24)), new("project", new(489, 24, 95, 24))];
        });
        Check(result[1].Text == "save project" && result[1].WhitespaceRepair == "windows-word-boundaries"
            && result[1].PrimaryRecognitionText == uniform.Text && result[1].Words.Count == 2,
            "Regional refinement removed the previously accepted whitespace-repair behavior.");
    }

    private static void PartialOrDifferentCharactersPreservePrimaryEvidence()
    {
        using var source = Create(out var styled);
        foreach (var candidates in new IReadOnlyList<OcrWord>[] {
            [new("Two", new(24, 24, 70, 24))],
            [new("Wrong", new(24, 24, 70, 24)), new("Words", new(104, 24, 80, 24))] })
        {
            var result = Refine(source, [styled], (_, _) => candidates);
            Check(ReferenceEquals(result[0], styled), "Partial/different geometry replaced complete original recognition.");
        }
    }

    private static void ResolvedGeometryDoesNotRunAnotherRecognizer()
    {
        using var source = new Bitmap(400, 180);
        var primary = new OcrTextBlock("Two words", new(40, 40, 160, 24),
            [new("Two", new(40, 40, 70, 24)), new("words", new(120, 40, 80, 24))]);
        var calls = 0;
        var result = Refine(source, [primary], (_, _) => { calls++; return []; });
        Check(calls == 0 && ReferenceEquals(result[0], primary), "Resolved word boxes unnecessarily invoked Windows geometry.");
    }

    private static void SparseTilesKeepOwnershipAndRestoreCoordinates()
    {
        using var source = new Bitmap(1900, 1200);
        using var paint = Graphics.FromImage(source);
        paint.Clear(Color.White);
        var primary = new List<OcrTextBlock>();
        for (var i = 0; i < 8; i++)
        {
            var x = 48 + (i % 2) * 1450;
            var y = 40 + i / 2 * 330;
            paint.FillRectangle(i == 0 ? Brushes.Red : Brushes.Black, x + 2, y + 2, 65, 20);
            paint.FillRectangle(i == 0 ? Brushes.Blue : Brushes.Black, x + 81, y + 2, 77, 20);
            var area = new PixelRect(x, y, 160, 24);
            primary.Add(new("saveproject", area, [new("saveproject", area)]));
        }
        paint.Flush();
        var calls = 0;
        var result = Refine(source, primary, (image, _) =>
        {
            calls++;
            Check(image.Width * image.Height < 800_000, "A sparse image still scanned the full background.");
            var words = new List<OcrWord>();
            // Locate each original line from the pixels, independently of shelf order.
            var found = 0;
            for (var y = 2; y < image.Height - 22; y++)
            for (var x = 2; x < image.Width - 155; x++)
            {
                if (image.GetPixel(x, y).R > 240 && image.GetPixel(x, y).G > 240
                    || image.GetPixel(x - 1, y).G < 240 || image.GetPixel(x, y - 1).G < 240
                    || image.GetPixel(x + 64, y + 19).G > 0 || image.GetPixel(x + 79, y + 19).G > 0
                    || image.GetPixel(x + 70, y).G < 240) continue;
                var left = x - 2;
                var top = y - 2;
                var first = new OcrWord("save", new(left, top, 68, 24));
                var second = new OcrWord("project", new(left + 80, top, 80, 24));
                // The final tile deliberately lacks its second half. A cross-tile
                // word or an identically named neighbor cannot complete it.
                words.Add(first with { RecognitionWords = [first], NativeWhitespaceRepair = new("save", [first], "test") });
                if (++found < 8) words.Add(second);
                else words.Add(second with { Bounds = new(left + 80, top, 180, 24) });
            }
            Check(found == 8, "Packing lost a line or changed its pixels.");
            return words;
        });
        Check(calls == 1 && ReferenceEquals(result[7], primary[7]), "Partial evidence crossed tile ownership.");
        for (var i = 0; i < 7; i++)
        {
            var word = result[i].Words[0];
            Check(result[i].Text == "save project" && result[i].PrimaryRecognitionText == "saveproject"
                && ReferenceEquals(result[i].PrimaryRecognitionWords[0], primary[i].Words[0])
                && word.Bounds.Left == primary[i].Bounds.Left && word.Bounds.Top == primary[i].Bounds.Top
                && word.RecognitionWords[0].Bounds == word.Bounds && word.NativeWhitespaceRepair!.Words[0].Bounds == word.Bounds,
                "Packing changed whitespace repair, coordinates, or detector provenance.");
        }
    }

    private static void LetterTrackingIsNotAWordSeparator()
    {
        PixelRect box = new(0, 0, 200, 24);
        OcrTextBlock Block(string text) => new(text, box, [new(text, box)]);
        var glyphs = new OcrWord[] { new("N", new(0, 2, 14, 17)), new("ew", new(17, 4, 29, 12)),
            new("folder", new(58, 2, 64, 18)) };
        var row = OcrStyleGeometryRefiner.Refine([Block("Newfolder")], glyphs)[0];
        Check(row.Text == "New folder" && row.PrimaryRecognitionText == "Newfolder" && row.Words.Count == 3,
            "An intra-word letter gap from Windows was promoted to a space.");
        var selection = new PixelRect(0, 0, 200, 40);
        var scoped = ClipRay.App.Overlay.SelectionCapturePolicy.ConstrainToSelection([row], selection, selection).Single();
        var firstWord = ClipRay.App.Overlay.SelectionCapturePolicy.ConstrainToSelection([row],
            new PixelRect(0, 0, 50, 40), selection).Single();
        Check(scoped.Text == "New folder" && firstWord.Text == "New"
            && ClipRay.App.Translation.VisualTextRegionBuilder.Build([scoped]).Single().SourceText == "New folder",
            "Regrouping Windows boxes added a letter gap or restored a word outside the selection.");
        Check(OcrStyleGeometryRefiner.Refine([Block("N ew folder")], glyphs)[0].Text == "N ew folder",
            "A space in the original OCR text was removed.");
        var sentence = OcrStyleGeometryRefiner.Refine([Block("Icanread")],
            [new("I", new(0, 0, 5, 18)), new("can", new(8, 0, 32, 18)), new("read", new(54, 0, 36, 18))]);
        Check(sentence[0].Text == "I can read", "A legitimate lone word was joined to its neighbor.");
    }

    private static void CancellationRemainsEffective()
    {
        using var source = Create(out var styled);
        using var cancellation = new CancellationTokenSource();
        try
        {
            OcrStyleGeometryRefiner.RefineSelectedAsync(source, [styled], (_, _) => {
                cancellation.Cancel();
                return Task.FromResult<IReadOnlyList<OcrWord>>([]);
            }, cancellation.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Canceled geometry was reported as completed recognition.");
    }

    private static Bitmap Create(out OcrTextBlock styled)
    {
        var source = new Bitmap(1000, 400);
        using (var graphics = Graphics.FromImage(source))
        {
            graphics.Clear(Color.White);
            graphics.FillRectangle(Brushes.Red, 102, 82, 68, 20);
            graphics.FillRectangle(Brushes.Blue, 182, 82, 76, 20);
        }
        var bounds = new PixelRect(100, 80, 160, 24);
        styled = new("Two Words", bounds, [new("Two Words", bounds)]);
        Check(OcrStyleGeometryRefiner.NeedsRefinement(source, [styled]), "Controlled styled line did not select geometry review.");
        return source;
    }

    private static IReadOnlyList<OcrTextBlock> Refine(Bitmap source, IReadOnlyList<OcrTextBlock> primary,
        Func<Bitmap, CancellationToken, IReadOnlyList<OcrWord>> recognize)
        => OcrStyleGeometryRefiner.RefineSelectedAsync(source, primary,
            (image, token) => Task.FromResult(recognize(image, token)), CancellationToken.None, packSparse: true).GetAwaiter().GetResult();
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
}
