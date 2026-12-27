using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipRay.App.Overlay;
using ClipRay.App.Translation;
using ClipRay.App.Ocr;
using ClipRay.Core.Geometry;
using Brushes = System.Drawing.Brushes;
using Color = System.Drawing.Color;

internal static class TranslationCompositorTests
{
    public static void Run()
    {
        ErasureHasItsOwnGeometry();
        AllSourceErasurePrecedesTranslation();
        ExpandedParagraphKeepsOriginalPatch();
        SyntheticWordIntervalsCannotDeclareTypeface();
        Console.WriteLine("TRANSLATION_COMPOSITOR_PASSED");
    }

    private static void ErasureHasItsOwnGeometry()
    {
        using var source = new Bitmap(240, 120);
        using (var graphics = Graphics.FromImage(source))
        {
            graphics.Clear(Color.FromArgb(24, 24, 24));
            graphics.FillRectangle(Brushes.Gold, 10, 40, 24, 20);
            graphics.FillRectangle(Brushes.Red, 45, 40, 40, 20);
        }
        var item = Item("译文", new(45, 68, 170, 34), new(45, 40, 40, 20), Color.FromArgb(24, 24, 24));
        using var rendered = TranslatedSelectionRenderer.Render(source, new(0, 0, 240, 120), [item]);
        Check(rendered.GetPixel(50, 50).ToArgb() == Color.FromArgb(24, 24, 24).ToArgb(), "Source ink was left at its old location.");
        Check(rendered.GetPixel(20, 50).ToArgb() == Color.Gold.ToArgb(), "A wider or shifted target stretched erasure into an icon.");
        var bitmap = TranslatedSelectionRenderer.RenderOverlay(240, 120, [item]);
        var layer = SelectionTranslationLayerRenderer.RenderOverlay(240, 120, [item]);
        Check(Pixels(bitmap).SequenceEqual(Pixels(layer)), "Selection and export/live render plans differ.");
        foreach (var scale in new[] { 1.25, 1.5, 2.0 })
        {
            var canvas = new System.Windows.Controls.Canvas { Width = 240 / scale, Height = 120 / scale };
            canvas.Children.Add(TranslationOverlayElementFactory.CreateLayer([item], scale, scale));
            canvas.Measure(new(240 / scale, 120 / scale)); canvas.Arrange(new(0, 0, 240 / scale, 120 / scale));
            var target = new RenderTargetBitmap(240, 120, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            target.Render(canvas);
            var pixels = Pixels(target);
            var offset = (50 * 240 + 50) * 4;
            Check(pixels[offset] == 24 && pixels[offset + 3] == 255, "DPI mapping moved the source erasure.");
        }
    }

    private static void AllSourceErasurePrecedesTranslation()
    {
        var first = Item("Visible", new(5, 5, 110, 30), new(5, 50, 110, 20), Color.Black);
        var second = Item("Second", new(120, 50, 110, 30), new(5, 5, 110, 30), Color.Black);
        var single = TranslatedSelectionRenderer.RenderOverlay(240, 100, [first]);
        var combined = TranslatedSelectionRenderer.RenderOverlay(240, 100, [first, second]);
        var before = Pixels(single); var after = Pixels(combined);
        var white = 0;
        for (var y = 5; y < 35; y++)
        for (var x = 5; x < 115; x++)
        {
            var i = (y * 240 + x) * 4;
            if (before[i] > 100 && before[i + 1] > 100 && before[i + 2] > 100)
            {
                white++;
                Check(after[i] == before[i] && after[i + 1] == before[i + 1] && after[i + 2] == before[i + 2],
                    "A sibling's erasure painted over accepted translated glyphs.");
            }
        }
        Check(white > 30, "The render control produced no target glyphs.");
    }

    private static void ExpandedParagraphKeepsOriginalPatch()
    {
        using var source = new Bitmap(350, 170);
        using (var graphics = Graphics.FromImage(source))
        {
            graphics.Clear(Color.FromArgb(24, 24, 24));
            using var font = new Font("Segoe UI", 20, FontStyle.Regular, GraphicsUnit.Pixel);
            graphics.DrawString("Source paragraph.", font, Brushes.White, 20, 20);
        }
        var block = new OcrTextBlock("Source paragraph.", new(20, 20, 190, 30), [new("Source paragraph.", new(20, 20, 190, 30))]);
        var region = new VisualTextRegion("paragraph", block.Text, [block], block.Bounds,
            VisualTextRole.Body, VisualStructureConfidence.High);
        var plan = InPlaceLayoutService.BuildRegionPlan(source, [region], [new(true, "这是一段需要多行空间的译文，它应该保留正常字号并扩展到下方的空白。", "translated")]);
        Check(plan.Items.Count == 1, "The normal paragraph was lost instead of using available blank space.");
        var item = plan.Items.Single();
        Check(item.Bounds.Height > item.PatchBounds.Height, "Text allocation still shares erasure geometry.");
        using var stream = new MemoryStream(item.MaskedPatchPng!);
        using var patch = new Bitmap(stream);
        Check(patch.Width == item.PatchBounds.Width && patch.Height == item.PatchBounds.Height,
            "Text expansion padded or rescaled an erasure patch.");
    }

    private static InPlaceLayoutItem Item(string text, PixelRect textBounds, PixelRect erased, Color backing)
    {
        using var patch = new Bitmap((int)erased.Width, (int)erased.Height);
        using (var graphics = Graphics.FromImage(patch)) graphics.Clear(backing);
        using var stream = new MemoryStream(); patch.Save(stream, ImageFormat.Png);
        var style = new SourceVisualStyle(Color.White, 15, 23, SourceFontWeight.Normal,
            SourceFontCategory.SansSerif, false, SourceTextAlignment.Left, 0, VisualStyleConfidence.High, 20);
        var layout = TranslationTextLayoutPolicy.FitAtSize(text, textBounds, style, 20, 23);
        Check(layout.ShouldRender, "Test text does not fit its normal container.");
        return new(new("original", erased, []), text, textBounds, InPlaceBackgroundMode.FlatSampled,
            backing, Color.White, SourceStyle: style, TextLayout: layout, MaskedPatchPng: stream.ToArray())
            { ErasureBounds = erased };
    }

    private static void SyntheticWordIntervalsCannotDeclareTypeface()
    {
        using var source = new Bitmap(300, 70);
        using (var graphics = Graphics.FromImage(source))
        using (var font = new Font("Segoe UI", 20, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            graphics.Clear(Color.Black);
            graphics.DrawString("WWW iii file", font, Brushes.White, 15, 20);
        }
        // Recognition geometry can have identical per-character advances even
        // though the source is a known proportional font with wide/narrow glyphs.
        var line = new OcrTextBlock("WWW iii file", new(15, 18, 190, 30),
            [new("WWW", new(15, 18, 48, 30)), new("iii", new(70, 18, 48, 30)),
                new("file", new(125, 18, 64, 30))]);
        var style = SourceVisualStyleEstimator.Estimate(source, line, [line], Color.Black);
        Check(style.FontCategory == SourceFontCategory.SansSerif,
            "Synthetic word intervals changed a normal UI typeface to monospace.");
    }

    private static byte[] Pixels(BitmapSource image)
    {
        var result = new byte[image.PixelWidth * image.PixelHeight * 4];
        image.CopyPixels(result, image.PixelWidth * 4, 0); return result;
    }
    private static void Check(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }
}
