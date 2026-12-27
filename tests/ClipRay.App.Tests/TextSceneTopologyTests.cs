using System.Drawing;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

internal static class TextSceneTopologyTests
{
    public static void Run()
    {
        RepeatedRowsKeepIndependentTranslationCells();
        MixedScriptLabelAndLetterBearingPrefixStayIntact();
        PixelConfirmedDecorationRetainsOriginalEvidence();
        OrdinaryParagraphKeepsItsExistingFlow();
        SingleHorizontalControlRowIsABoundary();
        MonochromeNavigationSeparatesIconsAndAllowsLabelGrowth();
        ColoredButtonMaskOwnsGlyphsOnly();
        ConcentricControlGraphicDoesNotBecomeTranslatedText();
        RealConcentricChineseGlyphRemainsText();
        PairedFullscreenArrowsStayGraphicsWithoutChangingOcr();
        ShortLabelsAndFilenamesRemainText();
        BareCornersAndExtraTextAreNotFullscreenArrows();
        Console.WriteLine("TEXT_SCENE_TOPOLOGY_PASSED");
    }

    private static void RepeatedRowsKeepIndependentTranslationCells()
    {
        var blocks = new List<OcrTextBlock>();
        var names = new[] { "Blender", "Project reports and saved notes", "Shared workspace backup" };
        for (var row = 0; row < names.Length; row++)
        {
            blocks.Add(Line(names[row], 40, 50 + row * 40, 310, 28));
            blocks.Add(Line("2026/11/04 12:00", 600, 50 + row * 40, 150, 28));
            blocks.Add(Line("File folder", 840, 50 + row * 40, 100, 28));
        }
        var regions = VisualTextRegionBuilder.Build(blocks);
        Check(regions.Count == 9, "Independent list cells became one semantic paragraph.");
        foreach (var name in names)
        {
            var region = regions.Single(item => item.SourceText == name);
            Check(region.Lines.Count == 1 && region.SceneContainer?.Kind == TextSceneContainerKind.RepeatedRow,
                "A filename lost its physical row contract.");
            Check(region.SceneContainer!.TextBounds.Right < 600 && region.SceneContainer.TextBounds.Bottom <= region.Bounds.Top + 40,
                "A cell can consume the next column or the next row.");
            Check(region.SourceSlots.Count == 1 && region.SourceSlots[0].SourceBlock.Text == name,
                "Translation grouping discarded original source evidence.");
        }
    }

    private static void MixedScriptLabelAndLetterBearingPrefixStayIntact()
    {
        var first = Line("Study notes 中文资料 2026", 40, 40, 360, 30) with
        { Words = [new("Study", new(40, 40, 50, 30)), new("notes", new(98, 40, 50, 30)),
            new("中文资料", new(160, 40, 120, 30)), new("2026", new(290, 40, 60, 30))] };
        var second = Line("¡An unusually long project archive name", 40, 82, 420, 30) with
        { Words = [new("¡An", new(40, 82, 35, 30)), new("unusually long project archive name", new(82, 82, 378, 30))] };
        var regions = VisualTextRegionBuilder.Build([first, Line("Folder", 600, 40, 80, 30),
            second, Line("Folder", 600, 82, 80, 30)]);
        Check(regions.Any(region => region.SourceText == first.Text), "A mixed-script filename was split or truncated.");
        Check(regions.Any(region => region.SourceText == second.Text), "Decoration filtering deleted the valid An prefix.");
        // The same punctuation-bearing word must survive the no-scene compatibility path.
        Check(VisualTextRegionBuilder.Build([second]).Single().SourceText.Contains("An unusually", StringComparison.Ordinal),
            "The legacy standalone path still drops a letter-bearing word.");
        var article = new OcrTextBlock("A report", new(10, 10, 140, 28),
            [new("A", new(10, 10, 28, 28)), new("report", new(52, 10, 98, 28))]);
        Check(VisualTextRegionBuilder.Build([article]).Single().SourceText == article.Text,
            "A legitimate single-letter prefix was classified as decoration.");
    }

    private static void PixelConfirmedDecorationRetainsOriginalEvidence()
    {
        using var source = new Bitmap(760, 170);
        using (var graphics = Graphics.FromImage(source))
        {
            graphics.Clear(Color.FromArgb(25, 25, 25));
            graphics.FillRectangle(Brushes.Gold, 20, 44, 24, 24);
            graphics.FillRectangle(Brushes.Gold, 20, 94, 24, 24);
        }
        var first = Line("Archive", 35, 40, 140, 32);
        var decoration = Line("딸", 15, 40, 36, 32);
        var second = Line("¡An ordinary report", 35, 90, 230, 32);
        var regions = VisualTextRegionBuilder.Build([first, decoration, Line("Folder", 600, 40, 80, 32),
            second, Line("Folder", 600, 90, 80, 32)], source);
        var name = regions.Single(region => region.SourceText == "Archive");
        Check(name.SceneContainer!.ProtectedBounds.Single().Right == 44 && name.Bounds.Left > 44,
            "Confirmed icon pixels remained inside the source text geometry.");
        Check(name.SourceSlots.Any(slot => slot.IsDecoration && slot.SourceBlock.Text == "딸"),
            "Filtering a graphic destroyed its original OCR evidence.");
        Check(regions.All(region => region.SourceText != "딸"), "A repeated graphic was sent for translation.");
        var prefix = regions.Single(region => region.SourceText == second.Text);
        Check(prefix.SourceSlots[0].SourceBlock.Text == second.Text, "Normalization rewrote raw evidence.");
        Check(prefix.SceneContainer!.TextBounds.Left > 44, "Text placement can cover the confirmed graphic.");
        var namesOnly = VisualTextRegionBuilder.Build([first, decoration, second], source);
        Check(namesOnly.Count == 2 && namesOnly.All(region => region.Lines.Count == 1
            && region.SceneContainer?.Kind == TextSceneContainerKind.RepeatedRow),
            "Selecting just the icon/name column lost its physical list rows.");
    }

    private static void OrdinaryParagraphKeepsItsExistingFlow()
    {
        var regions = VisualTextRegionBuilder.Build([
            Line("Use ChatGPT and Codex", 100, 100, 340, 20),
            Line("with your projects and browser workflows", 100, 126, 420, 20),
            Line("on supported Linux systems.", 100, 152, 300, 20)]);
        Check(regions.Count == 1 && regions[0].Lines.Count == 3 && regions[0].SceneContainer is null,
            "Without a physical row scene, ordinary paragraph flow must remain compatible.");
        Check(regions[0].SourceSlots.Count == 3, "Paragraph flow lost immutable source slots.");
        Check(VisualTextRegionBuilder.Build([]).Count == 0, "Empty OCR must produce an empty scene.");
    }

    private static void SingleHorizontalControlRowIsABoundary()
    {
        var regions = VisualTextRegionBuilder.Build([
            Line("Add devices to your network", 450, 795, 330, 34),
            Line("Tailscale works best when installed on multiple devices.", 450, 842, 1182, 34),
            Line("Operating systems", 452, 895, 192, 31),
            Line("Cloud providers", 890, 895, 190, 31),
            Line("Containers", 1315, 895, 117, 31)]);
        Check(regions.Count == 4 && regions.Single(region => region.SourceText.Contains("Tailscale", StringComparison.Ordinal)).Lines.Count == 2,
            "A horizontal control row was merged into the paragraph above it.");
        Check(regions.Where(region => region.SceneContainer is not null).Count() == 3,
            "Horizontal cells lack explicit topology.");
    }

    private static void MonochromeNavigationSeparatesIconsAndAllowsLabelGrowth()
    {
        using var source = new Bitmap(360, 320);
        var blocks = new List<OcrTextBlock>();
        using (var graphics = Graphics.FromImage(source))
        {
            graphics.Clear(Color.Black);
            var labels = new[] { "Home", "Explore", "+Follow", "Calls", "Profile", "History" };
            for (var row = 0; row < labels.Length; row++)
            {
                var y = 10 + row * 50;
                graphics.DrawRectangle(Pens.White, 20, y + 6, 20, 20);
                // Sparse glyph strokes retain a backing-color sample after
                // tight ink cropping; a solid white slab is an image, not text.
                foreach (var stem in new[] { 80, 100, 120, 150 })
                    graphics.FillRectangle(Brushes.White, stem, y + 6, 3, 20);
                var wordLeft = labels[row] == "+Follow" ? 30 : 78;
                blocks.Add(new(labels[row], new(15, y, 150, 36),
                    [new(labels[row], new(wordLeft, y, 165 - wordLeft, 36))]));
            }
        }
        var regions = VisualTextRegionBuilder.Build(blocks, source);
        Check(regions.Count == 6 && regions.Any(region => region.SourceText == "Follow"),
            "A proven navigation pictogram remained in the translated label.");
        foreach (var region in regions)
        {
            Check(region.Bounds.Top == 10 + Array.IndexOf(new[] { "Home", "Explore", "Follow", "Calls", "Profile", "History" }, region.SourceText) * 50
                && region.Bounds.Height == 36, "Graphic separation discarded the source line baseline room.");
            Check(region.Bounds.Left == 80 && region.Lines.Single().Bounds.Left == 80,
                "Display or style sampling still includes the navigation icon.");
            Check(region.SceneContainer?.TextBounds.Right > region.Bounds.Right + 40,
                "Navigation translation remains confined to the short source word.");
            Check(region.SourceSlots.Single().SourceBlock.Bounds.Left == 15,
                "Text normalization destroyed immutable detector evidence.");
            using var mask = TextReplacementMask.Build(source, region);
            Check(mask.Mask.GetPixel(20, (int)region.Bounds.Top).A == 0,
                "The text mask erased a navigation pictogram.");
        }
    }

    private static void ColoredButtonMaskOwnsGlyphsOnly()
    {
        using var source = new Bitmap(200, 90);
        using (var graphics = Graphics.FromImage(source))
        {
            graphics.Clear(Color.Black);
            graphics.FillRectangle(Brushes.DeepSkyBlue, 20, 10, 140, 40);
            graphics.FillRectangle(Brushes.White, 60, 20, 10, 20);
            graphics.FillRectangle(Brushes.White, 85, 20, 10, 20);
        }
        var line = Line("Subscribe", 21, 10, 138, 40);
        var region = new VisualTextRegion("button", line.Text, [line], line.Bounds,
            VisualTextRole.Control, VisualStructureConfidence.High);
        using var mask = TextReplacementMask.Build(source, region);
        Check(mask.Mask.GetPixel(40, 30).A == 0 && mask.Mask.GetPixel(64, 30).A == 255,
            "The button's colored fill was mistaken for text ink.");
    }

    private static void ConcentricControlGraphicDoesNotBecomeTranslatedText()
    {
        using var source = new Bitmap(260, 160);
        using (var graphics = Graphics.FromImage(source))
        using (var pen = new Pen(Color.White, 2))
        {
            graphics.Clear(Color.FromArgb(170, 170, 170));
            graphics.DrawEllipse(pen, 21, 21, 26, 26);
            graphics.DrawEllipse(pen, 29, 29, 10, 10);
            // An ordinary O has one contour component; Korean-like separate
            // letter parts are not nested. Neither may be hidden by icon repair.
            graphics.DrawEllipse(pen, 85, 23, 20, 24);
            graphics.DrawEllipse(pen, 145, 21, 20, 12);
            graphics.DrawLine(pen, 145, 40, 165, 40);
            graphics.DrawLine(pen, 155, 40, 155, 49);
            graphics.DrawEllipse(pen, 201, 21, 26, 26);
            graphics.DrawEllipse(pen, 209, 29, 10, 10);
        }
        var regions = VisualTextRegionBuilder.Build([
            Line("후", 15, 15, 40, 40), Line("O", 79, 15, 32, 40),
            Line("후", 139, 15, 32, 40), Line("report.txt", 195, 15, 40, 40)], source);
        Check(regions.All(region => region.Bounds.Left != 15),
            "A concentric control graphic was still sent to translation.");
        Check(regions.Any(region => region.SourceText.Contains("O", StringComparison.Ordinal))
            && regions.Any(region => region.SourceText.Contains("후", StringComparison.Ordinal))
            && regions.Any(region => region.SourceText.Contains("report.txt", StringComparison.Ordinal)),
            "Graphic ownership excluded ordinary short text or a filename.");
    }

    private static void RealConcentricChineseGlyphRemainsText()
    {
        foreach (var family in new[] { "Microsoft YaHei UI", "SimSun", "KaiTi", "Segoe UI" })
        {
            using var source = new Bitmap(100, 100);
            using (var graphics = Graphics.FromImage(source))
            using (var font = new Font(family, 42, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                graphics.Clear(Color.Black);
                graphics.DrawString("回", font, Brushes.White, 20, 10);
            }
            var block = Line("回", 10, 5, 75, 80);
            Check(VisualTextRegionBuilder.Build([block], source).Single().SourceText == "回",
                $"The real Chinese glyph 回 in {family} was silently classified as a control graphic.");
        }
    }

    private static void PairedFullscreenArrowsStayGraphicsWithoutChangingOcr()
    {
        foreach (var scale in new[] { 1, 2 })
        {
            using var source = FullscreenArrows(scale, includeShaft: true);
            // The same pixels can receive different wrong OCR strings. No
            // spelling, confidence, provider result or fit status proves an icon.
            foreach (var mistakenText in new[] { "K7", "Q", "2e" })
            {
                var line = Line(mistakenText, 10 * scale, 10 * scale, 60 * scale, 60 * scale) with
                { PrimaryRecognitionText = mistakenText };
                var originalWords = line.Words;
                Check(VisualTextRegionBuilder.Build([line]).Single().SourceText == mistakenText,
                    "Without pixels a short OCR label must remain available for translation.");
                Check(VisualTextRegionBuilder.Build([line], source).Count == 0,
                    $"The paired corner-arrow graphic was sent for translation at scale {scale}.");
                Check(line.Text == mistakenText && line.PrimaryRecognitionText == mistakenText
                    && ReferenceEquals(line.Words, originalWords), "Graphical ownership rewrote raw OCR evidence.");
            }
        }
    }

    private static void ShortLabelsAndFilenamesRemainText()
    {
        foreach (var family in new[] { "Segoe UI", "Consolas" })
        foreach (var style in new[] { FontStyle.Regular, FontStyle.Bold })
        foreach (var size in new[] { 16, 32 })
        foreach (var text in new[] { "Q", "2e", "K7", "L7", "77", "Q2eK7.txt", @"C:\Q\2e\K7", "↗ ↙" })
        {
            using var source = new Bitmap(400, 100);
            using (var graphics = Graphics.FromImage(source))
            using (var font = new Font(family, size, style, GraphicsUnit.Pixel))
            {
                graphics.Clear(Color.FromArgb(40, 40, 40));
                graphics.DrawString(text, font, Brushes.White, 15, 15);
            }
            // Tight single-label blocks exercise the classifier too; a wide
            // whole-page rectangle alone would skip its positive shape checks.
            var bounds = TextBounds(source);
            var line = Line(text, bounds.X, bounds.Y, bounds.Width, bounds.Height);
            Check(VisualTextRegionBuilder.Build([line], source).Single().SourceText == text,
                $"Real text {text} in {family}/{style}/{size}px was classified as a fullscreen graphic.");
        }
    }

    private static void BareCornersAndExtraTextAreNotFullscreenArrows()
    {
        using var corners = FullscreenArrows(1, includeShaft: false);
        var line = Line("L7", 10, 10, 60, 60);
        Check(!PairedCornerArrowGraphic.IsGraphic(corners, line.Bounds)
            && VisualTextRegionBuilder.Build([line], corners).Single().SourceText == line.Text,
            "Two rotated corners without diagonal shafts were treated as a fullscreen control.");
        using var annotated = FullscreenArrows(1, includeShaft: true);
        using (var graphics = Graphics.FromImage(annotated)) graphics.FillRectangle(Brushes.White, 38, 38, 4, 4);
        Check(!PairedCornerArrowGraphic.IsGraphic(annotated, line.Bounds),
            "A region with an additional text island was removed as a pure fullscreen control.");
    }

    private static Bitmap FullscreenArrows(int scale, bool includeShaft)
    {
        var source = new Bitmap(90 * scale, 90 * scale);
        using var graphics = Graphics.FromImage(source);
        for (var y = 0; y < source.Height; y++)
        {
            using var backing = new Pen(Color.FromArgb(70 + y / scale, 70 + y / scale, 70 + y / scale));
            graphics.DrawLine(backing, 0, y, source.Width - 1, y);
        }
        graphics.ScaleTransform(scale, scale);
        using var pen = new Pen(Color.White, 2);
        graphics.DrawLines(pen, [new Point(42, 22), new Point(58, 22), new Point(58, 38)]);
        graphics.DrawLines(pen, [new Point(22, 42), new Point(22, 58), new Point(38, 58)]);
        if (includeShaft)
        {
            graphics.DrawLine(pen, 42, 38, 58, 22);
            graphics.DrawLine(pen, 22, 58, 38, 42);
        }
        return source;
    }

    private static PixelRect TextBounds(Bitmap source)
    {
        var xs = new List<int>(); var ys = new List<int>();
        for (var y = 0; y < source.Height; y++)
        for (var x = 0; x < source.Width; x++)
            if (source.GetPixel(x, y).R > 70) { xs.Add(x); ys.Add(y); }
        return new(xs.Min() - 4, ys.Min() - 4, xs.Max() - xs.Min() + 9, ys.Max() - ys.Min() + 9);
    }

    private static OcrTextBlock Line(string text, double x, double y, double width, double height)
        => new(text, new(x, y, width, height), [new(text, new(x, y, width, height))]);
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
}
