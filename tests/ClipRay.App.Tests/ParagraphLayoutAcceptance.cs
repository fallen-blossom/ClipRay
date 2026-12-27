using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClipRay.App.Ocr;
using ClipRay.App.Overlay;
using ClipRay.App.Translation;

// A normal-page layout oracle. Replays actual OCR observations and independently
// specified COMPLETE target paragraphs, so model wording cannot mask bad layout.
internal static class ParagraphLayoutAcceptance
{
    public static int Run(string[] args)
    {
        var output = Path.GetFullPath(args[1]);
        var input = Path.GetFullPath(args[2]);
        Directory.CreateDirectory(output);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        using var report = JsonDocument.Parse(File.ReadAllText(input));
        var blocks = report.RootElement.GetProperty("SourceBlocks").Deserialize<OcrTextBlock[]>(options)!;
        using var source = new Bitmap(Path.Combine(Path.GetDirectoryName(input)!, "source.png"));
        var regions = VisualTextRegionBuilder.Build(blocks, source);
        var failures = new List<string>();
        var title = regions.Where(r => r.SourceText.Contains("Hardware Design")).ToArray();
        if (title.Length != 1 || !title[0].SourceText.Contains("and Model Innovation")
            || title[0].SourceText.Contains("Patches")) failures.Add("News headline does not own its two complete lines.");
        foreach (var label in new[] { "Home", "Explore", "Notifications" })
            if (!regions.Any(r => r.SourceText.Trim() == label)) failures.Add($"Navigation row merged: {label}");
        var body = regions.FirstOrDefault(r => r.SourceText.Contains("Now with GIFs"));
        if (body is null || body.SourceStyleSpans.Count != 0)
            failures.Add("Uniform body acquired local typography runs.");
        var results = regions.Select(r => new TranslationResult(true,
            r.SourceText.Contains("Hardware Design") ? "OpenAI 推进人工智能硬件设计与模型创新"
            : r.SourceText.Contains("Now with GIFs") ? "现在支持 GIF 和参考图像。"
            : r.SourceText, "fixed-paragraph-layout-oracle")).ToArray();
        var plan = InPlaceLayoutService.BuildRegionPlan(source, regions, results);
        var item = plan.Items.FirstOrDefault(i => i.SourceRegion?.SourceText.Contains("Hardware Design") == true);
        if (!plan.Items.Any(i => i.SourceRegion?.SourceText.Contains("Now with GIFs") == true))
            failures.Add("Ordinary complete body sentence was not rendered.");
        if (item?.TextLayout is not { ShouldRender: true, Alignment: SourceTextAlignment.Left, RenderPlan: not null })
            failures.Add("Headline has no committed left-aligned paragraph plan.");
        if (item is not null && (item.TextLayout!.StyleRuns.Count != 0
            || item.TextLayout.FontSizePixels != item.TextLayout.RenderPlan!.Typography.FontSize))
            failures.Add("Headline escaped its final typography token.");
        using var rendered = TranslatedSelectionRenderer.Render(source, new(0, 0, source.Width, source.Height), plan.Items);
        rendered.Save(Path.Combine(output, "fixed-paragraphs.png"), ImageFormat.Png);
        File.WriteAllText(Path.Combine(output, "paragraph-layout.json"), JsonSerializer.Serialize(new
        {
            Passed = failures.Count == 0, Failures = failures,
            Scope = "Same real OCR observations; independently fixed complete paragraphs; local WPF output. Not live or translation-quality evidence.",
            Regions = regions, Items = plan.Items.Select(i => new { i.Text, i.Bounds, i.TextLayout }), plan.Rejections,
        }, options));
        Console.WriteLine($"PARAGRAPH_LAYOUT_{(failures.Count == 0 ? "PASSED" : "FAILED")} {string.Join("; ", failures)}");
        return failures.Count == 0 ? 0 : 1;
    }
}
