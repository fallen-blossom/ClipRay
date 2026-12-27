using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClipRay.App.Capture;
using ClipRay.App.Ocr;
using ClipRay.App.Overlay;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

// Three real, sequential passes over the identical approved image. Reuse the
// service and worker as the app does; this is not saved-layout replay or a
// machine-cold filesystem benchmark. No screen/clipboard/cloud interaction.
internal static class TranslationPerformanceProbe
{
    internal static int Run(string[] args)
    {
        var output = Path.GetFullPath(args[1]);
        var runtimeRoot = Path.GetFullPath(args[2]);
        var input = Path.GetFullPath(args[3]);
        if (Directory.Exists(output)) throw new IOException("Use a fresh performance output directory.");
        Directory.CreateDirectory(output);
        var options = new JsonSerializerOptions { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        using var source = new Bitmap(input);
        source.Save(Path.Combine(output, "source.png"), ImageFormat.Png);
        var stages = new List<OcrRuntimeStageTrace>();
        // Same production factory composition (CommonScript, includeKorean=true),
        // with existing local stage observers. No detector/model option changes.
        using var ocr = new OcrService(() => new CommonScriptOcrRuntime(includeKorean: true,
            observeStage: stage => stages.Add(stage)),
            "Local common-script OCR completed (shared line detection and script recognition).");
        var model = MachineTranslationModelPaths.Resolve(runtimeRoot);
        using var worker = new BundledMachineTranslationProcess(
            Path.Combine(runtimeRoot, "machine-translation/runtime/python.exe"),
            Path.Combine(AppContext.BaseDirectory, "machine-translation/machine_translation_worker.py"),
            model, workerTimeout: TimeSpan.FromSeconds(10), keepAlive: true,
            startupTimeout: TimeSpan.FromSeconds(60));
        var recording = new RecordingProcess(worker);
        using var provider = new LocalMachineTranslationProvider(recording,
            supportsCommonLanguages: MachineTranslationModelPaths.IsCommonLanguageModel(model));
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var rows = new List<object>();
        ApplicationTranslationOutcome? last = null;
        for (var index = 0; index < 3; index++)
        {
            stages.Clear(); recording.Responses.Clear();
            OcrRecognitionTrace? serviceTrace = null;
            TranslationPipelineTelemetry? telemetry = null;
            var recognitionMs = 0d;
            var orchestrator = new TranslationApplicationOrchestrator(async (bitmap, token) => {
                var clock = Stopwatch.StartNew();
                var result = await ocr.RecognizeAsync(bitmap, token, value => serviceTrace = value).ConfigureAwait(false);
                recognitionMs = clock.Elapsed.TotalMilliseconds;
                return result;
            }, (_, requests, token) => provider.TranslateManyAsync(requests, token));
            var watch = Stopwatch.StartNew();
            var bounds = new PixelRect(0, 0, source.Width, source.Height);
            last = orchestrator.ExecuteAsync(source, TranslationRouteKind.Machine, "简体中文",
                blocks => SelectionCapturePolicy.ConstrainToSelection(blocks, bounds, bounds),
                progress: null, telemetry: value => telemetry = value, stop.Token).GetAwaiter().GetResult();
            watch.Stop();
            rows.Add(new { Index = index, ServiceCold = index == 0, ElapsedMs = watch.Elapsed.TotalMilliseconds,
                RecognitionMs = recognitionMs, GroupingAndRequestMs = telemetry!.OcrMilliseconds - recognitionMs,
                Telemetry = telemetry, Service = serviceTrace, NativeOcrStages = stages.ToArray(),
                RawProviderResponses = recording.Responses.ToArray(), last.IsSuccess, last.Status,
                Blocks = last.OcrBlocks.Count, Regions = last.Regions.Count, Layouts = last.LayoutItems.Count,
                ProviderFailures = last.Results.Count(result => !result.IsSuccess),
                FitRejections = last.LayoutRejections,
                SourceBlocksSha256 = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(last.OcrBlocks))),
                Results = last.Results, LayoutValues = last.LayoutItems.Select(item => new {
                    Source = item.SourceBlock.Text, item.Text, item.Bounds, item.ErasureBounds,
                    item.PatchBounds, item.RenderBounds, item.TextLayout, item.SourceStyle,
                    Foreground = item.ForegroundColor.ToArgb() }).ToArray() });
            Console.WriteLine($"PERFORMANCE_PASS index={index} cold={index == 0} elapsed={watch.Elapsed.TotalMilliseconds:F1}ms ocr={recognitionMs:F1}ms group={telemetry.OcrMilliseconds - recognitionMs:F1}ms translate={telemetry.TranslationMilliseconds}ms layout={telemetry.LayoutMilliseconds}ms layouts={last.LayoutItems.Count}");
        }
        Exception? failure = null;
        var renderThread = new Thread(() => {
            try {
                using var rendered = TranslatedSelectionRenderer.Render(source,
                    new(0, 0, source.Width, source.Height), last!.LayoutItems);
                rendered.Save(Path.Combine(output, "translated.png"), ImageFormat.Png);
            } catch (Exception error) { failure = error; }
        });
        renderThread.SetApartmentState(ApartmentState.STA);
        renderThread.Start(); renderThread.Join();
        if (failure is not null) throw failure;
        File.WriteAllText(Path.Combine(output, "performance.json"), JsonSerializer.Serialize(new {
            Scope = "Identical approved local image; real OCR/provider/layout, cold service then two warm passes. Existing stage observers only; not machine-cold OS cache, live-frame cache, saved-result replay, foreground or rendering latency.",
            Input = input, InputSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(input))),
            AppSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(OcrService).Assembly.Location))),
            HostSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(TranslationPerformanceProbe).Assembly.Location))),
            Environment.ProcessorCount, worker.ProcessStartCount, Rows = rows,
            SourceBlocks = last!.OcrBlocks, Regions = last.Regions, Results = last.Results,
            Layouts = last.LayoutItems.Select(item => new { item.SourceBlock, item.Text, item.Bounds,
                item.ErasureBounds, item.PatchBounds, item.RenderBounds, item.SourceStyle, item.TextLayout }),
            Rejections = last.LayoutRejections
        }, options));
        return last.LayoutItems.Count > 0 ? 0 : 1;
    }

    private sealed class RecordingProcess(IMachineTranslationProcess inner) : IMachineTranslationProcess
    {
        internal List<object> Responses { get; } = [];
        public async Task<MachineTranslationProcessResult> TranslateWithEvidenceAsync(
            MachineTranslationProcessRequest request, CancellationToken token)
        {
            var result = await inner.TranslateWithEvidenceAsync(request, token).ConfigureAwait(false);
            Responses.Add(new { Request = request, RawResponse = result });
            return result;
        }
        public async Task<IReadOnlyList<string>> TranslateAsync(MachineTranslationProcessRequest request,
            CancellationToken token) => (await TranslateWithEvidenceAsync(request, token).ConfigureAwait(false)).Texts;
    }
}
