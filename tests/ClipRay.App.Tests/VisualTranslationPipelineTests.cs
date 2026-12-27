using System.Drawing;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

internal static class VisualTranslationPipelineTests
{
    public static void IncompleteMachineInstallationIsVisible()
    {
        var absent = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clipray-absent-" + Guid.NewGuid().ToString("N"));
        var inventory = TranslationFileCheck.Inspect(TranslationRouteKind.Machine, absent)!;
        if (!inventory.MissingFiles.Any(path => path.EndsWith("python.exe", StringComparison.Ordinal))
            || !inventory.MissingFiles.Any(path => path.EndsWith("machine_translation_worker.py", StringComparison.Ordinal))
            || !inventory.MissingFiles.Any(path => path.EndsWith("model.bin", StringComparison.Ordinal)))
            throw new InvalidOperationException("An empty machine translation package was silently accepted.");
    }

    public static void VerticalMetricsMatchShapedOutlines()
    {
        foreach (var text in new[] { "Select all", "Ctrl+S", "Step 24: Save your changes.", "office fi fl",
            "保存设置", "システム設定", "메뉴", "مرحبا", "Café", "Готово", "中文 + English", "Next\\nLine" })
        foreach (var weight in new[] { SourceFontWeight.Normal, SourceFontWeight.SemiBold, SourceFontWeight.Bold })
        {
            var full = TranslationTextLayoutPolicy.MeasureSourceMetrics(text, SourceFontCategory.SansSerif, weight);
            using var cache = new SourceMeasurementScope();
            var measured = TranslationTextLayoutPolicy.MeasureSourceMetrics(text, SourceFontCategory.SansSerif, weight);
            if (cache.Outlines.Count == 0 || Math.Abs(measured.InkHeightPerEm - full.InkHeightPerEm) > .00001
                || Math.Abs(measured.InkTopPerEm - full.InkTopPerEm) > .00001 || measured.BaselinePerEm != full.BaselinePerEm)
                throw new InvalidOperationException($"Vertical metrics changed for {text}, {weight}: {full} vs {measured}");
        }
    }

    public static void IsolatedPreparationKeepsFailedNeighborInk()
    {
        using var source = new Bitmap(490, 120);
        using (var graphics = Graphics.FromImage(source))
        using (var font = new Font("Segoe UI", 18, GraphicsUnit.Pixel))
        {
            graphics.Clear(Color.White);
            graphics.DrawString("Open", font, Brushes.Navy, 12, 11);
            graphics.DrawString("API", font, Brushes.Black, 64, 11);
            graphics.DrawString("Save changes", font, Brushes.Black, 12, 71);
        }
        VisualTextRegion Make(string id, string text, PixelRect box) => new(id, text,
            [new OcrTextBlock(text, box, [new OcrWord(text, box)])], box,
            VisualTextRole.Control, VisualStructureConfidence.High);
        VisualTextRegion[] regions = [Make("open", "Open", new(10, 9, 53, 29)),
            Make("literal", "API", new(64, 9, 39, 29)), Make("save", "Save changes", new(10, 69, 128, 29))];
        var requests = VisualTranslationRequestFactory.Create(regions, "简体中文", DeepSeekModels.Flash);
        TranslationResult[] results = [new(true, "打开", "ok"), new(false, "", "network-failed"), new(true, "保存更改", "ok")];
        var prepared = InPlaceLayoutService.PrepareIsolated(source, regions, requests, CancellationToken.None);
        if (prepared[0] is not null || prepared[1] is not null || prepared[2] is null)
            throw new InvalidOperationException("A protected neighbor can still change the repair mask.");
        var serial = InPlaceLayoutService.BuildRegionPlan(source, regions, results);
        var concurrent = InPlaceLayoutService.BuildRegionPlan(source, regions, results, requests, prepared);
        if (serial.Items.Count != 2 || concurrent.Items.Count != 2 || serial.Items.Zip(concurrent.Items).Any(pair =>
            pair.First.Bounds != pair.Second.Bounds || pair.First.PatchBounds != pair.Second.PatchBounds
            || pair.First.Text != pair.Second.Text || !pair.First.MaskedPatchPng!.SequenceEqual(pair.Second.MaskedPatchPng!)))
            throw new InvalidOperationException("Overlapping provider and background work changed the render plan.");
    }
}
