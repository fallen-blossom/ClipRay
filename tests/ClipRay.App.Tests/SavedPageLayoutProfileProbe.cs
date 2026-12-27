using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClipRay.App.Ocr;
using ClipRay.App.Overlay;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

// Replays saved OCR and actual local-model results. This isolates composition
// work without re-running OCR/model or interacting with the desktop.
internal static class SavedPageLayoutProfileProbe
{
    internal static int Run(string[] args)
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new JsonStringEnumConverter());
        var input = Path.GetFullPath(args[1]);
        var output = Path.GetFullPath(args[2]);
        Directory.CreateDirectory(output);
        using var document = JsonDocument.Parse(File.ReadAllText(input));
        var blocks = document.RootElement.GetProperty("SourceBlocks").Deserialize<OcrTextBlock[]>(options)!;
        var savedRegions = document.RootElement.GetProperty("Regions").Deserialize<VisualTextRegion[]>(options)!;
        var results = document.RootElement.GetProperty("Results").Deserialize<TranslationResult[]>(options)!;
        using var source = new Bitmap(Path.Combine(Path.GetDirectoryName(input)!, "source.png"));
        var observations = new List<object>();
        using var trace = TranslationPipelineTrace.Push((kind, value) => {
            if (kind is "source_metric_measurement" or "source_raster_measurement")
                observations.Add(new { Kind = kind, Value = value });
        });
        var watch = Stopwatch.StartNew();
        var bounds = new PixelRect(0, 0, source.Width, source.Height);
        var scoped = SelectionCapturePolicy.ConstrainToSelection(blocks, bounds, bounds);
        var regions = VisualTextRegionBuilder.Build(scoped, source);
        var groupingMs = watch.Elapsed.TotalMilliseconds;
        if (!regions.Select(r => r.SourceText).SequenceEqual(savedRegions.Select(r => r.SourceText)))
            throw new InvalidOperationException("Saved results no longer correspond to the replayed source regions.");
        watch.Restart();
        var plan = InPlaceLayoutService.BuildRegionPlan(source, regions, results);
        var layoutMs = watch.Elapsed.TotalMilliseconds;
        Exception? failure = null;
        var thread = new Thread(() => {
            try {
                using var rendered = TranslatedSelectionRenderer.Render(source, bounds, plan.Items);
                rendered.Save(Path.Combine(output, "translated.png"), ImageFormat.Png);
                // Isolate target glyphs from neighbor-protection changes in the
                // erasure masks. A successful new neighbor may legitimately
                // clear old source ink without moving any existing translation.
                using var transparent = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppPArgb);
                var glyphItems = plan.Items.Select(item => item with { MaskedPatchPng = null,
                    BackgroundPatchPng = null, BackgroundColor = Color.Transparent }).ToArray();
                using var glyphs = TranslatedSelectionRenderer.Render(transparent, bounds, glyphItems);
                glyphs.Save(Path.Combine(output, "glyphs-only.png"), ImageFormat.Png);
            } catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        if (failure is not null) throw failure;
        var report = new {
            Input = input, Scope = "Saved native OCR/model values replayed through production grouping/layout; offscreen only",
            AppSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(OcrService).Assembly.Location))),
            GroupingMs = groupingMs, LayoutMs = layoutMs,
            Regions = regions.Select(r => new { r.Id, r.SourceText, r.Bounds, r.Role, r.Confidence, r.SourceStyleSpans }),
            Layouts = plan.Items.Select(i => new { Source = i.SourceBlock.Text, i.Text, i.Bounds,
                i.ErasureBounds, i.PatchBounds, i.RenderBounds, Foreground = i.ForegroundColor.ToArgb(),
                i.SourceStyle, Layout = i.TextLayout, MaskSha256 = i.MaskedPatchPng is null ? null
                    : Convert.ToHexString(SHA256.HashData(i.MaskedPatchPng)) }),
            plan.Rejections, Observations = observations
        };
        File.WriteAllText(Path.Combine(output, "profile.json"), JsonSerializer.Serialize(report, options));
        Console.WriteLine($"SAVED_PAGE_PROFILE_RECORDED grouping={groupingMs:F1}ms layout={layoutMs:F1}ms output={output}");
        return 0;
    }
}
