using System.Drawing;
using ClipRay.App.LiveTranslation;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

internal static class LiveTextObjectTrackerTests
{
    public static void Run()
    {
        InPlaceLayoutItem Item(string source, double x, double y, double width = 100, double height = 20)
        {
            var bounds = new PixelRect(x, y, width, height);
            var block = new OcrTextBlock(source, bounds, []);
            return new(block, "新译文:" + source, bounds, InPlaceBackgroundMode.FlatSampled,
                Color.White, Color.Black, SourceRegion: new("detector", source, [block], bounds,
                    VisualTextRole.Control, VisualStructureConfidence.High));
        }
        var viewport = new Rectangle(0, 0, 800, 600);
        var cache = new LiveTranslationLayoutCache();
        var first = Item("Save", 10, 10);
        var sibling = Item("Save", 10, 80);
        cache.Update(new("Machine", "completed", [first, sibling]), [viewport]);
        var id = cache.ObjectId(first);
        var siblingId = cache.ObjectId(sibling);
        var noise = Item("5ave", 11, 10);
        var next = cache.Update(new("Machine", "completed", [noise, sibling]), [viewport]);
        if (cache.ObjectId(next.LayoutItems[0]) != id || next.LayoutItems[0].Text != noise.Text
            || cache.ObjectId(next.LayoutItems[1]) != siblingId || id == siblingId)
            throw new Exception("OCR noise lost physical identity or restored unverified old wording.");
        var changed = Item("Delete", 11, 10);
        cache.Update(new("Machine", "completed", [changed, sibling]), [viewport]);
        if (cache.ObjectId(changed) != id || changed.Text != "新译文:Delete")
            throw new Exception("A local content change failed to advance while retaining its physical object.");
        var moved = Item("Delete", 11, 210);
        var movedSibling = Item("Save", 10, 280);
        cache.Update(new("Machine", "completed", [moved, movedSibling]), [viewport],
            verifiedObjects: [new(changed, moved), new(sibling, movedSibling)]);
        if (cache.ObjectId(moved) != id || cache.ObjectId(movedSibling) != siblingId)
            throw new Exception("Pixel-certified translation failed to retain independent repeated objects.");
        var fork = cache.Fork();
        if (fork.ObjectId(moved) != id) throw new Exception("Fork dropped committed identity.");
        var zoomed = Item("Delete", 11, 210, 200, 40);
        fork.Update(new("Machine", "completed", [zoomed]), [viewport]);
        if (fork.ObjectId(zoomed) == id) throw new Exception("Unverified scaling inherited an old footprint identity.");
        fork.Commit([]);
        if (fork.ObjectId(zoomed) is not null || cache.ObjectId(moved) != id)
            throw new Exception("Clear or fork modified another committed lifecycle.");
        var fresh = Item("Delete", 11, 410);
        cache.Update(new("Machine", "completed", [fresh]), [viewport]);
        if (cache.ObjectId(fresh) == id)
            throw new Exception("Repeated text without position or pixel evidence acquired a distant identity.");

        ExactWitnessPreservesTheCompleteLayoutAcrossDetectorNoise();
        BorrowingTypographyRevalidatesTheBaseline();
        Console.WriteLine("LIVE_TEXT_OBJECT_TRACKER_TESTS_PASSED");
    }

    private static void ExactWitnessPreservesTheCompleteLayoutAcrossDetectorNoise()
    {
        var bounds = new PixelRect(20, 20, 180, 32);
        var style = new SourceVisualStyle(Color.Black, 14, 26, SourceFontWeight.Normal,
            SourceFontCategory.SansSerif, false, SourceTextAlignment.Left, 0, VisualStyleConfidence.High)
            { EstimatedFontSizePixels = 20, BaselineOffsetPixels = 21 };
        var block = new OcrTextBlock("Save settings", bounds, []);
        var first = new InPlaceLayoutItem(block, "保存设置", bounds, InPlaceBackgroundMode.FlatSampled,
            Color.White, Color.Black, SourceStyle: style,
            TextLayout: new(true, 20, 26, SourceFontWeight.Normal, SourceFontCategory.SansSerif,
                false, SourceTextAlignment.Left, 0, "Segoe UI") { BaselineOffsetPixels = 21 },
            SourceRegion: new("source", block.Text, [block], bounds, VisualTextRole.Control, VisualStructureConfidence.High));
        var noiseBounds = new PixelRect(21, 20, 179, 33);
        first = first with { SourceRegion = first.SourceRegion! with
            { SceneContainer = new("cell-3-0", TextSceneContainerKind.RepeatedRow, bounds, bounds, 3, 0, []) } };
        var noisyBlock = block with { Bounds = noiseBounds };
        var noisy = first with { Bounds = new(21, 20, 181, 33), ErasureBounds = noiseBounds,
            SourceBlock = noisyBlock, SourceRegion = first.SourceRegion! with { Bounds = noiseBounds, Lines = [noisyBlock] },
            SourceStyle = style with { BaselineOffsetPixels = 21.2 },
            TextLayout = first.TextLayout! with { BaselineOffsetPixels = 21.2 } };
        var cache = new LiveTranslationLayoutCache();
        cache.Commit([first]);
        var next = cache.Update(new("Machine", "completed", [noisy]), [new(0, 0, 400, 200)], [first]);
        var reindexed = noisy with { SourceRegion = noisy.SourceRegion! with
            { SceneContainer = new("cell-2-1", TextSceneContainerKind.RepeatedRow,
                noiseBounds, noiseBounds, 2, 1, []) } };
        var reindexedCache = new LiveTranslationLayoutCache();
        reindexedCache.Commit([first]);
        if (!ReferenceEquals(reindexedCache.Update(new("Machine", "completed", [reindexed]),
                [new(0, 0, 400, 200)], [first]).LayoutItems.Single(), first))
            throw new Exception("Regenerated scene row/column indices discarded an exactly witnessed physical text object.");
        if (!ReferenceEquals(next.LayoutItems.Single(), first))
            throw new Exception("Exact unchanged source pixels lost the committed position, size or baseline to detector padding noise.");
    }

    private static void BorrowingTypographyRevalidatesTheBaseline()
    {
        var bounds = new PixelRect(10, 10, 250, 36);
        var block = new OcrTextBlock("Project settings", bounds, []);
        InPlaceLayoutItem Item(double size)
        {
            var style = new SourceVisualStyle(Color.Black, size * .72, size + 6, SourceFontWeight.Normal,
                SourceFontCategory.SansSerif, false, SourceTextAlignment.Left, 0, VisualStyleConfidence.High)
                { EstimatedFontSizePixels = size };
            var layout = new TranslationTextLayout(true, size, size + 6, SourceFontWeight.Normal,
                SourceFontCategory.SansSerif, false, SourceTextAlignment.Left, 0, "Segoe UI");
            var formatted = TranslationTextLayoutPolicy.Format("项目设置", bounds.Width, layout,
                System.Windows.Media.Brushes.Black);
            var ink = formatted.BuildGeometry(new System.Windows.Point()).Bounds;
            var baseline = formatted.Baseline - ink.Top;
            return new(block, "项目设置", bounds, InPlaceBackgroundMode.FlatSampled, Color.White, Color.Black,
                SourceStyle: style with { BaselineOffsetPixels = baseline },
                TextLayout: layout with { BaselineOffsetPixels = baseline },
                SourceRegion: new("source", block.Text, [block], bounds, VisualTextRole.Control, VisualStructureConfidence.High));
        }
        var first = Item(21);
        var cache = new LiveTranslationLayoutCache();
        cache.Commit([first]);
        var result = cache.Update(new("Machine", "completed", [Item(20)]), [new(0, 0, 400, 200)]).LayoutItems.Single();
        var layout = result.TextLayout!;
        var text = TranslationTextLayoutPolicy.Format(result.Text, result.Bounds.Width, layout,
            System.Windows.Media.Brushes.Black);
        var glyphs = text.BuildGeometry(new System.Windows.Point()).Bounds;
        var origin = layout.BaselineOffsetPixels is { } baseline ? baseline - text.Baseline : 0;
        if (origin + glyphs.Top < 0 || origin + glyphs.Bottom > bounds.Height)
            throw new Exception("Borrowed font retained a baseline checked only for the previous smaller glyphs.");
    }
}
