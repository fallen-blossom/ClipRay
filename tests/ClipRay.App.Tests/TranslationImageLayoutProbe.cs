using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;
using ClipRay.App.Capture;
using ClipRay.App.Ocr;
using ClipRay.App.Overlay;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

// Authorized local-image evidence, not a translation-quality oracle or a
// desktop visibility claim. The input never leaves the bundled local route.
internal static class TranslationImageLayoutProbe
{
    public static int Run(string[] args)
    {
        if (args.Length != 4) throw new ArgumentException("Expected output-root install-root input-image.");
        var output = Path.GetFullPath(args[1]);
        var root = Path.GetFullPath(args[2]);
        var input = Path.GetFullPath(args[3]);
        Directory.CreateDirectory(output);
        var clock = Stopwatch.StartNew();
        var stages = new List<object>();
        ApplicationTranslationOutcome? outcome = null;
        TranslationPipelineTelemetry? telemetry = null;
        IReadOnlyList<TranslationRequest> requests = [];
        object? renderEvidence = null;
        string? error = null;
        var passed = false;
        try
        {
            using var source = new Bitmap(input);
            source.Save(Path.Combine(output, "source.png"), ImageFormat.Png);
            var bounds = new PixelRect(0, 0, source.Width, source.Height);
            using var ocr = OcrService.CreateForCommonMachine();
            var model = MachineTranslationModelPaths.Resolve(root);
            using var worker = new BundledMachineTranslationProcess(
                Path.Combine(root, "machine-translation", "runtime", "python.exe"),
                Path.Combine(AppContext.BaseDirectory, "machine-translation", "machine_translation_worker.py"),
                model, workerTimeout: TimeSpan.FromSeconds(10), keepAlive: true,
                startupTimeout: TimeSpan.FromSeconds(60));
            using var machine = new LocalMachineTranslationProvider(worker,
                supportsCommonLanguages: MachineTranslationModelPaths.IsCommonLanguageModel(model));
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var orchestrator = new TranslationApplicationOrchestrator(
                async (bitmap, token) => {
                    var started = clock.ElapsedMilliseconds;
                    var result = await ocr.RecognizeAsync(bitmap, token).ConfigureAwait(false);
                    stages.Add(new { Stage = "CommonOnlyOcr", StartedMilliseconds = started,
                        EndedMilliseconds = clock.ElapsedMilliseconds, result.IsSuccess, result.Status, result.Blocks });
                    return result;
                },
                async (_, batch, token) => {
                    requests = batch.ToArray();
                    var started = clock.ElapsedMilliseconds;
                    var results = await machine.TranslateManyAsync(batch, token).ConfigureAwait(false);
                    stages.Add(new { Stage = "BundledLocalMachine", StartedMilliseconds = started,
                        EndedMilliseconds = clock.ElapsedMilliseconds, Requests = batch, Results = results });
                    return results;
                });
            outcome = orchestrator.ExecuteAsync(source, TranslationRouteKind.Machine, "简体中文",
                blocks => SelectionCapturePolicy.ConstrainToSelection(blocks, bounds, bounds),
                progress: null, telemetry: value => telemetry = value, stop.Token).GetAwaiter().GetResult();

            InvokeSta(() => {
                using var translated = TranslatedSelectionRenderer.Render(source, bounds, outcome.LayoutItems);
                translated.Save(Path.Combine(output, "translated.png"), ImageFormat.Png);
                var erasures = outcome.LayoutItems.Select(item => item with {
                    TextLayout = (item.TextLayout ?? TranslationTextLayoutPolicy.CreatePreview(item.Bounds.Height))
                        with { ShouldRender = false }
                }).ToArray();
                using var erased = TranslatedSelectionRenderer.Render(source, bounds, erasures);
                erased.Save(Path.Combine(output, "erase-only.png"), ImageFormat.Png);
                var export = TranslatedSelectionRenderer.RenderOverlay(source.Width, source.Height, outcome.LayoutItems);
                var selection = SelectionTranslationLayerRenderer.RenderOverlay(source.Width, source.Height, outcome.LayoutItems);
                var composedVisual = new System.Windows.Media.DrawingVisual();
                using (var drawing = composedVisual.RenderOpen())
                {
                    drawing.DrawImage(BitmapSourceFactory.Create(source), new(0, 0, source.Width, source.Height));
                    drawing.DrawImage(selection, new(0, 0, source.Width, source.Height));
                }
                var composed = new RenderTargetBitmap(source.Width, source.Height, 96, 96,
                    System.Windows.Media.PixelFormats.Pbgra32);
                composed.Render(composedVisual);
                SavePng(composed, Path.Combine(output, "selection-translated.png"));
                SavePng(export, Path.Combine(output, "export-layer.png"));
                SavePng(selection, Path.Combine(output, "selection-layer.png"));
                var exportBytes = Pixels(export);
                var selectionBytes = Pixels(selection);
                var differences = 0;
                var maximumChannelDifference = 0;
                for (var offset = 0; offset < exportBytes.Length; offset += 4)
                {
                    var different = false;
                    for (var channel = 0; channel < 4; channel++)
                    {
                        var delta = Math.Abs(exportBytes[offset + channel] - selectionBytes[offset + channel]);
                        maximumChannelDifference = Math.Max(maximumChannelDifference, delta);
                        different |= delta != 0;
                    }
                    if (different) differences++;
                }
                using var renderedStream = new MemoryStream();
                translated.Save(renderedStream, ImageFormat.Png);
                renderedStream.Position = 0;
                var exportComposite = new PngBitmapDecoder(renderedStream, BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad).Frames[0];
                var normalizedExport = new FormatConvertedBitmap(exportComposite,
                    System.Windows.Media.PixelFormats.Pbgra32, null, 0);
                var compositeExportBytes = Pixels(normalizedExport);
                var compositeSelectionBytes = Pixels(composed);
                var compositeDifferingPixels = Enumerable.Range(0, source.Width * source.Height).Count(pixel =>
                    Enumerable.Range(0, 4).Any(channel => compositeExportBytes[pixel * 4 + channel]
                        != compositeSelectionBytes[pixel * 4 + channel]));
                renderEvidence = new { Scope = "Offscreen real selection UI layer versus export overlay; no desktop observation",
                    source.Width, source.Height, DifferingPixels = differences, MaximumChannelDifference = maximumChannelDifference,
                    ExactMatch = differences == 0, ExportPixelSha256 = Convert.ToHexString(SHA256.HashData(exportBytes)),
                    SelectionPixelSha256 = Convert.ToHexString(SHA256.HashData(selectionBytes)),
                    CompositeDifferingPixels = compositeDifferingPixels,
                    CompositeExactMatch = compositeDifferingPixels == 0 };
            });
            // Partial coverage and semantic results remain visible evidence.
            // A real image can legitimately need reading fallback for some rows.
            passed = outcome.LayoutItems.Count > 0;
            if (!passed) error = "The native image pipeline produced zero in-place layout items.";
        }
        catch (Exception failure)
        {
            error = failure.ToString();
        }
        var options = new JsonSerializerOptions { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        File.WriteAllText(Path.Combine(output, "image-layout-report.json"), JsonSerializer.Serialize(new {
            Passed = passed, Error = error, ElapsedMilliseconds = clock.ElapsedMilliseconds,
            InputPath = input, InstallRoot = root,
            Scope = "User-authorized local image; CommonOnly OCR, bundled local machine provider, production orchestrator and selection scope. No cloud provider, foreground interaction, or expected Chinese wording.",
            AppSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(OcrService).Assembly.Location))),
            Stages = stages, Telemetry = telemetry, Requests = requests,
            PipelineSuccess = outcome?.IsSuccess, Status = outcome?.Status, FailureStage = outcome?.FailureStage,
            SourceBlocks = outcome?.OcrBlocks, Regions = outcome?.Regions, Results = outcome?.Results,
            Layouts = outcome?.LayoutItems.Select(item => new {
                item.SourceBlock, item.Text, item.Bounds, item.ErasureBounds, item.PatchBounds, item.RenderBounds,
                item.BackgroundMode, item.BackgroundColor, item.ForegroundColor, item.SourceStyle, item.TextLayout,
                item.SourceRegion, item.UnresolvedSourceStyleSpanCount, item.TextAlignments,
                MaskedPatchBytes = item.MaskedPatchPng?.Length, BackgroundPatchBytes = item.BackgroundPatchPng?.Length }),
            Rejections = outcome?.LayoutRejections, ExecutionTrace = outcome?.ExecutionTrace, Rendering = renderEvidence
        }, options));
        Console.WriteLine($"TRANSLATION_IMAGE_LAYOUT_PROBE_{(passed ? "RECORDED" : "FAILED")} elapsed={clock.ElapsedMilliseconds}ms output={output}");
        return passed ? 0 : 1;
    }

    private static byte[] Pixels(BitmapSource bitmap)
    {
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    private static void SavePng(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void InvokeSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { action(); } catch (Exception error) { failure = error; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("Offscreen WPF image rendering failed.", failure);
    }
}
