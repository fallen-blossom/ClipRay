using System.Drawing;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

internal static class CompositionRecoveryTests
{
    internal static void Run()
    {
        DistantGroupsPreserveShortWordsAndPunctuation();
        SharedLineInkPreservesWordOwnership();
        BackgroundOnlyUsesTheSameMortAnalysis();
        SingleLineFlowsPreserveOriginalRecognition();
        ReusingLineAppearancePreservesMixedStyleSpans();
    }

    private static void DistantGroupsPreserveShortWordsAndPunctuation()
    {
        OcrWord Word(string text, int x, int width) => new(text, new(x, 8, width, 16));
        OcrWord[] words = [Word("Create", 10, 41), Word("a", 55, 8), Word("file", 67, 22),
            Word("例", 145, 16), Word("Save", 235, 29), Word("as", 268, 14), Word("2", 286, 9)];
        var selection = new PixelRect(2, 2, 315, 37);
        var block = new OcrTextBlock("Create a file, 例 Save as 2.", new(10, 8, 285, 16), words)
            { SelectionBounds = selection };
        var regions = VisualTextRegionBuilder.Build([block]);
        var expected = new[] { "Create a file,", "例", "Save as 2." };
        if (!regions.Select(region => region.SourceText).SequenceEqual(expected)
            || !regions.SelectMany(region => region.Lines.SelectMany(line => line.Words)).SequenceEqual(words)
            || regions.Any(region => region.Lines.Single().SelectionBounds != selection
                || !region.OriginalOcrWords.SequenceEqual(words)))
            throw new Exception("A distant OCR row lost short words, punctuation, or original OCR evidence.");
    }

    private static void SharedLineInkPreservesWordOwnership()
    {
        using var source = new Bitmap(52, 22);
        using (var graphics = Graphics.FromImage(source))
        {
            graphics.Clear(Color.White);
            graphics.FillRectangle(Brushes.Red, 7, 6, 7, 6);
            graphics.FillRectangle(Brushes.Blue, 32, 6, 5, 6);
        }
        var sampler = new SourceVisualStyleEstimator.WordInkSampler(source);
        var line = new PixelRect(4.5, 4, 40, 10);
        var seed = new PixelRect(10.5, 7, 1.6, 3);
        var red = sampler.Select(line, seed, Color.White);
        var blue = sampler.Select(line, new(33, 8, 1, 1), Color.White);
        var noInk = sampler.Select(line, seed, Color.Red);
        var clipped = sampler.Select(new(11, 4, 33, 10), seed, Color.White);
        if (red.Count != 42 || red.Min(pixel => pixel.X) != 7 || blue.Count != 30
            || blue.Min(pixel => pixel.X) != 32 || noInk.Count != 0 || clipped.Count != 18
            || clipped.Min(pixel => pixel.X) != 11)
            throw new Exception("Shared OCR line ink leaked between words, clipped an edge, or reused a different backing.");
    }

    private static void BackgroundOnlyUsesTheSameMortAnalysis()
    {
        using var source = new Bitmap(100, 36);
        using (var graphics = Graphics.FromImage(source))
        {
            graphics.Clear(Color.White);
            graphics.FillRectangle(Brushes.SteelBlue, 2, 3, 95, 28);
            graphics.FillRectangle(Brushes.Gold, 11, 11, 20, 12);
            graphics.FillRectangle(Brushes.Beige, 42, 12, 16, 10);
        }
        PixelRect bounds = new(5, 6, 78, 23);
        var block = new OcrTextBlock("One Two", bounds,
            [new("One", new(9, 8, 26, 18)), new("Two", new(40, 9, 20, 16))]);
        var complete = MortSourceColorAdapter.Analyze(source, block);
        if (!complete.Success || MortSourceColorAdapter.FindBackground(source, block)?.ToArgb() != complete.Background.ToArgb())
            throw new Exception("Background-only analysis changed MORT's backdrop decision.");
    }

    private static void SingleLineFlowsPreserveOriginalRecognition()
    {
        var first = new OcrTextBlock("One row", new(8, 8, 60, 18),
            [new("One", new(8, 8, 25, 18)), new("row", new(40, 8, 28, 18))]);
        var second = new OcrTextBlock("Another row", new(200, 10, 80, 18),
            [new("Another", new(200, 10, 44, 18)), new("row", new(246, 10, 34, 18))]);
        var groups = ScreenParagraphSegmenter.Group([first, second],
            new Dictionary<OcrTextBlock, int> { [first] = 0, [second] = 1 }, new HashSet<OcrTextBlock>(), null, new());
        if (groups.Count != 2 || !ReferenceEquals(first, groups[0].Single()) || !ReferenceEquals(second, groups[1].Single()))
            throw new Exception("A single-line flow changed its original OCR text or geometry.");
    }

    private static void ReusingLineAppearancePreservesMixedStyleSpans()
    {
        using var source = new Bitmap(130, 44);
        using (var graphics = Graphics.FromImage(source))
        {
            graphics.Clear(Color.White);
            graphics.FillRectangle(Brushes.Red, 12, 13, 21, 12);
            graphics.FillRectangle(Brushes.Blue, 52, 13, 21, 12);
        }
        var line = new OcrTextBlock("One Two", new(8, 9, 70, 21),
            [new("One", new(8, 9, 30, 21)), new("Two", new(48, 9, 30, 21))]);
        OcrTextBlock[] lines = [line];
        var expected = VisualTextRegionBuilder.EstimateStyleSpans(source, lines, lines);
        if (expected.Count != 2) throw new Exception("The mixed-ink fixture must retain both source spans.");
        var style = SourceVisualStyleEstimator.EstimatePhysicalLine(source, line, lines, Color.White);
        var appearances = new Dictionary<OcrTextBlock, (SourceVisualStyle, Color)> { [line] = (style, Color.White) };
        var reused = VisualTextRegionBuilder.EstimateStyleSpans(source, lines, lines, appearances);
        appearances[line] = (style with { EstimatedFontSizePixels = 999 }, Color.Black);
        var differentBacking = VisualTextRegionBuilder.EstimateStyleSpans(source, lines, lines, appearances);
        if (!reused.SequenceEqual(expected) || !differentBacking.SequenceEqual(expected))
            throw new Exception("Cached physical appearance changed the style spans or bypassed the backdrop check.");
    }
}
