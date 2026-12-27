using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using ClipRay.App.Capture;
using ClipRay.App.LiveTranslation;
using ClipRay.App.Ocr;
using ClipRay.App.Overlay;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;
using Image = System.Windows.Controls.Image;

// One normal, visible, generated page through the actual local translation and
// WPF overlay. The fixture owns its window; no clipboard or user page is read.
internal static class LiveWindowReadabilityAcceptance
{
    internal static int Run(string[] args)
    {
        var output = Path.GetFullPath(args[1]);
        var root = Path.GetFullPath(args[2]);
        var calendar = args[0] == "--live-calendar-window-readability-acceptance";
        var heading = args[0] == "--live-heading-window-readability-acceptance";
        var fieldsImage = args[0] == "--live-field-image-readability-acceptance";
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "execution-identity.json"), System.Text.Json.JsonSerializer.Serialize(new {
            AppSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(typeof(OcrService).Assembly.Location))),
            TestHostSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(typeof(LiveWindowReadabilityAcceptance).Assembly.Location))),
            Command = args[0], InstallRoot = root, System.Environment.ProcessId,
            Scope = "Independent candidate; owned generated fixture and local model only"
        }));
        var application = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Startup += async (_, _) =>
        {
            Window? sourceWindow = null;
            LiveTranslationOverlayWindow? overlay = null;
            LiveTranslationStopControlWindow? control = null;
            var code = 1;
            try
            {
                using var fixture = fieldsImage ? new Bitmap(args[3])
                    : DailyTranslationPageFixture.Create(out _, includeCalendar: calendar, includeHeading: heading);
                var image = new Image { Source = BitmapSourceFactory.Create(fixture), Stretch = Stretch.Fill };
                sourceWindow = new Window { Title = "ClipRay translation acceptance fixture", Content = image,
                    Width = 960, Height = 465, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen, ShowInTaskbar = false,
                    Topmost = true, ShowActivated = true };
                sourceWindow.Show();
                if (fieldsImage)
                {
                    var dpi = VisualTreeHelper.GetDpi(sourceWindow);
                    var work = SystemParameters.WorkArea;
                    var width = fixture.Width / dpi.DpiScaleX;
                    var height = fixture.Height / dpi.DpiScaleY;
                    if (width > work.Width || height > work.Height)
                        throw new InvalidOperationException("The approved source image does not fit at native pixel size.");
                    sourceWindow.Width = width; sourceWindow.Height = height;
                    sourceWindow.Left = Math.Floor((work.Left + (work.Width - width) / 2) * dpi.DpiScaleX) / dpi.DpiScaleX;
                    sourceWindow.Top = Math.Floor((work.Top + (work.Height - height) / 2) * dpi.DpiScaleY) / dpi.DpiScaleY;
                    sourceWindow.UpdateLayout();
                }
                sourceWindow.Activate();
                await Task.Delay(500);
                var sourceHandle = new WindowInteropHelper(sourceWindow).Handle;
                // A CLI-launched process may not steal the foreground. Leave a
                // bounded opportunity for the operator's normal window activation;
                // require the same real foreground evidence before screen readback.
                Console.WriteLine("CLIPRAY_VISIBLE_FIXTURE_WAITING_FOR_FOREGROUND");
                for (var attempt = 0; attempt < 300 && GetForegroundWindow() != sourceHandle; attempt++)
                    await Task.Delay(100);
                if (GetForegroundWindow() != sourceHandle) throw new InvalidOperationException("fixture is not foreground");
                var topLeft = image.PointToScreen(new System.Windows.Point(0, 0));
                var bottomRight = image.PointToScreen(new System.Windows.Point(image.ActualWidth, image.ActualHeight));
                var region = Rectangle.FromLTRB((int)Math.Round(topLeft.X), (int)Math.Round(topLeft.Y),
                    (int)Math.Round(bottomRight.X), (int)Math.Round(bottomRight.Y));
                using var captured = new Bitmap(region.Width, region.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var graphics = Graphics.FromImage(captured))
                    graphics.CopyFromScreen(region.Location, System.Drawing.Point.Empty, region.Size);
                captured.Save(Path.Combine(output, "visible-fixture-source.png"), ImageFormat.Png);
                using var ocr = OcrService.CreateForCommonMachine();
                var model = MachineTranslationModelPaths.Resolve(root);
                using var process = new BundledMachineTranslationProcess(
                    Path.Combine(root, "machine-translation", "runtime", "python.exe"),
                    Path.Combine(AppContext.BaseDirectory, "machine-translation", "machine_translation_worker.py"),
                    model, workerTimeout: TimeSpan.FromSeconds(10), keepAlive: true,
                    startupTimeout: TimeSpan.FromSeconds(30));
                using var provider = new LocalMachineTranslationProvider(process,
                    supportsCommonLanguages: MachineTranslationModelPaths.IsCommonLanguageModel(model));
                var orchestrator = new TranslationApplicationOrchestrator(
                    (bitmap, token) => ocr.RecognizeAsync(bitmap, token),
                    (_, requests, token) => provider.TranslateManyAsync(requests, token));
                var bounds = new PixelRect(0, 0, captured.Width, captured.Height);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(fieldsImage ? 90 : 45));
                var outcome = await orchestrator.ExecuteAsync(captured, TranslationRouteKind.Machine,
                    "简体中文", blocks => SelectionCapturePolicy.ConstrainToSelection(blocks, bounds, bounds), deadline.Token);
                if (outcome.LayoutItems.Count < 5) throw new InvalidOperationException("too few visible translated regions");
                if (outcome.LayoutItems.Any(item => item.TextLayout is not { ShouldRender: true, FontSizePixels: >= 9 }))
                    throw new InvalidOperationException("unreadable translated region");
                if (calendar)
                {
                    foreach (var (source, target) in new[] { ("Sunday", "星期日"), ("2:00 AM", "凌晨两点") })
                    {
                        var layout = outcome.LayoutItems.SingleOrDefault(item => item.SourceBlock.Text == source);
                        if (layout is null || layout.Text != target)
                            throw new InvalidOperationException($"Visible calendar target missing or changed: {source}");
                    }
                }
                if (heading)
                {
                    var layout = outcome.LayoutItems.SingleOrDefault(item => item.SourceBlock.Text == "NFL");
                    if (layout is null || layout.Text != "NFL 国家橄榄球联盟"
                        || layout.Bounds.Width <= layout.SourceBlock.Bounds.Width
                        || layout.TextLayout!.FontSizePixels != layout.TextLayout.SourceFontSizePixels
                        || layout.ErasureBounds != layout.SourceBlock.Bounds)
                        throw new InvalidOperationException("The visible heading did not use row space at source size with original erasure.");
                }
                if (fieldsImage)
                {
                    foreach (var source in new[] { "Jaguars 5-2", "Falcons 3-5", "Cowboys 3-5", "Colts 2-6" })
                    {
                        var block = outcome.OcrBlocks.SingleOrDefault(item => item.Text == source);
                        var layout = outcome.LayoutItems.SingleOrDefault(item => item.SourceBlock.Text == source);
                        var record = source[(source.LastIndexOf(' ') + 1)..];
                        if (block is null || block.PrimaryRecognitionText != source.Replace(" ", "", StringComparison.Ordinal)
                            || block.WhitespaceRepair != OcrNativeWhitespaceRepair.FieldBoundaryEvidence || block.Words.Count != 2
                            || layout is null || !string.Concat(layout.Text.Where(c => !char.IsWhiteSpace(c))).Contains(record, StringComparison.Ordinal)
                            || layout.Bounds.Height > layout.SourceBlock.Bounds.Height + 1
                            || layout.TextLayout!.FontSizePixels != layout.TextLayout.SourceFontSizePixels)
                            throw new InvalidOperationException($"Visible repaired record row is missing, wrapped or changed: {source}");
                    }
                    var fullscreen = outcome.OcrBlocks.SingleOrDefault(block => block.Text == "K7");
                    if (fullscreen is null || !PairedCornerArrowGraphic.IsGraphic(captured, fullscreen.Bounds)
                        || outcome.Regions.Any(item => item.SourceText == fullscreen.Text)
                        || outcome.LayoutItems.Any(item => item.SourceBlock.Text == fullscreen.Text))
                        throw new InvalidOperationException("The fullscreen control lost raw OCR or entered translation/layout.");
                    var clock = outcome.LayoutItems.SingleOrDefault(item => item.SourceBlock.Text == "10:30 PM");
                    if (clock is null || clock.Text != "下午10:30"
                        || ClockTranslationIntegrity.Equivalent(clock.SourceBlock.Text, clock.Text) is not true
                        || clock.TextLayout!.FontSizePixels != clock.TextLayout.SourceFontSizePixels)
                        throw new InvalidOperationException("The corrected standalone PM clock was missing or changed size/value.");
                }
                File.WriteAllText(Path.Combine(output, "typography.json"), System.Text.Json.JsonSerializer.Serialize(
                    outcome.LayoutItems.Select(item => new { Source = item.SourceRegion?.SourceText, item.Text,
                        SourceColor = item.SourceStyle?.ForegroundColor.ToArgb(), item.SourceStyle?.EstimatedFontSizePixels,
                        Layout = item.TextLayout is null ? null : new { item.TextLayout.FontSizePixels,
                            Runs = item.TextLayout.StyleRuns.Select(run => new { run.Start, run.Length,
                                Color = run.Style.ForegroundColor.ToArgb(), run.Style.EstimatedFontSizePixels }) } }),
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                using (var rendered = TranslatedSelectionRenderer.Render(captured, bounds, outcome.LayoutItems))
                    rendered.Save(Path.Combine(output, "visible-fixture-render.png"), ImageFormat.Png);

                overlay = new LiveTranslationOverlayWindow(region, showBorder: false, showInRecordings: false);
                overlay.Show();
                if (!overlay.DisplayAffinityApplied) throw new InvalidOperationException("overlay capture exclusion unavailable");
                var frame = LiveTranslationFrame.FromOutcome(TranslationRouteKind.Machine, outcome);
                if (!overlay.Apply(frame, 1) || !await overlay.AcknowledgePresentationAsync(1))
                    throw new InvalidOperationException("overlay did not present a render cycle");
                if (!GetWindowRect(new WindowInteropHelper(overlay).Handle, out var rectangle)
                    || Math.Abs(rectangle.Left - region.Left) > 1 || Math.Abs(rectangle.Top - region.Top) > 1
                    || Math.Abs(rectangle.Right - region.Right) > 1 || Math.Abs(rectangle.Bottom - region.Bottom) > 1)
                    throw new InvalidOperationException("visible overlay bounds differ from the source region");

                // Only this generated fixture's overlay is made capture-visible,
                // briefly, so a render-cycle callback cannot impersonate actual
                // desktop output. Production exclusion/settings stay untouched.
                var overlayHandle = new WindowInteropHelper(overlay).Handle;
                if (!SetWindowDisplayAffinity(overlayHandle, 0))
                    throw new InvalidOperationException("fixture overlay cannot be observed on the desktop");
                try
                {
                    await Task.Delay(120, deadline.Token);
                    DwmFlush();
                    if (GetForegroundWindow() != sourceHandle)
                        throw new InvalidOperationException("fixture lost foreground before desktop readback");
                    using var desktop = new Bitmap(region.Width, region.Height,
                        System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    using (var graphics = Graphics.FromImage(desktop))
                        graphics.CopyFromScreen(region.Location, System.Drawing.Point.Empty, region.Size);
                    desktop.Save(Path.Combine(output, "visible-desktop-translation.png"), ImageFormat.Png);
                    var changed = 0;
                    for (var y = 0; y < desktop.Height; y++)
                    for (var x = 0; x < desktop.Width; x++)
                        if ((desktop.GetPixel(x, y).ToArgb() & 0xFFFFFF)
                            != (captured.GetPixel(x, y).ToArgb() & 0xFFFFFF)) changed++;
                    if (changed == 0) throw new InvalidOperationException("desktop still shows only the original fixture");
                    File.WriteAllText(Path.Combine(output, "desktop-readback.json"),
                        System.Text.Json.JsonSerializer.Serialize(new { ForegroundMatched = true,
                            region.Width, region.Height, ChangedPixels = changed,
                            Scope = "Owned generated source window and owned overlay only; visual review still required." }));
                }
                finally
                {
                    if (!SetWindowDisplayAffinity(overlayHandle, 0x11))
                        throw new InvalidOperationException("fixture capture exclusion could not be restored");
                }

                if (!fieldsImage)
                {
                control = new LiveTranslationStopControlWindow(region);
                if (!control.CanPlaceOutside) throw new InvalidOperationException("fixture leaves no room for controls");
                control.Show();
                control.SetReadingFallback("这是一条未能原位显示的译文。");
                var button = (System.Windows.Controls.Button)control.FindName("ReadingButton");
                if (button.Visibility != Visibility.Visible) throw new InvalidOperationException("reading entry is hidden");
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var reader = application.Windows.OfType<TranslationReadingWindow>().SingleOrDefault();
                if (reader?.Content is not System.Windows.Controls.TextBox { IsReadOnly: true } text
                    || !text.Text.Contains("未能原位显示"))
                    throw new InvalidOperationException("reading window did not show selectable translation");
                control.ClearReadingFallback();
                if (button.Visibility != Visibility.Collapsed || reader.IsVisible)
                    throw new InvalidOperationException("stale reading window did not close");
                control.Close();
                control = null;
                sourceWindow.Activate();
                await CheckVisibleRefreshAsync(sourceWindow, sourceHandle, image, overlay, fixture, region,
                    orchestrator, ocr, deadline.Token, calendar, heading);
                }
                Console.WriteLine($"VISIBLE_LIVE_WINDOW_PASSED region={region.Width}x{region.Height} "
                    + $"ocr={outcome.OcrBlocks.Count} layouts={outcome.LayoutItems.Count} "
                    + $"fallback={frame.ReadingItems.Count}");
                code = 0;
            }
            catch (Exception error) { Console.Error.WriteLine("VISIBLE_LIVE_WINDOW_FAILED " + error); }
            finally
            {
                control?.Close();
                overlay?.Close();
                sourceWindow?.Close();
                application.Shutdown(code);
            }
        };
        return application.Run();
    }

    private static async Task CheckVisibleRefreshAsync(Window sourceWindow, IntPtr sourceHandle, Image image,
        LiveTranslationOverlayWindow overlay, Bitmap fixture, Rectangle region,
        TranslationApplicationOrchestrator orchestrator, OcrService ocr, CancellationToken cancellationToken,
        bool calendar = false, bool heading = false)
    {
        var initial = new TaskCompletionSource<InPlaceLayoutItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshed = new TaskCompletionSource<InPlaceLayoutItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = false;
        var clears = 0;
        InPlaceLayoutItem? initialClock = null;
        using var session = new LiveTranslationSession(region,
            bounds =>
            {
                if (GetForegroundWindow() != sourceHandle) throw new InvalidOperationException("fixture lost foreground");
                var bitmap = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var graphics = Graphics.FromImage(bitmap))
                    graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
                return bitmap;
            },
            async (bitmap, token) =>
            {
                var bounds = new PixelRect(0, 0, bitmap.Width, bitmap.Height);
                var result = await orchestrator.ExecuteAsync(bitmap, TranslationRouteKind.Machine, "简体中文",
                    blocks => SelectionCapturePolicy.ConstrainToSelection(blocks, bounds, bounds), token);
                return LiveTranslationFrame.FromOutcome(TranslationRouteKind.Machine, result);
            }, TranslationRouteKind.Machine, validateLayoutRegions: true,
            verifySource: (bitmap, token) => ocr.RecognizeAsync(bitmap, token), scheduleRegions: true);
        session.FrameReady += (_, candidate) => _ = PresentAsync(candidate);
        session.FrameInvalidated += (_, _) =>
        {
            if (Volatile.Read(ref changed)) Interlocked.Increment(ref clears);
            var generation = session.Generation;
            _ = sourceWindow.Dispatcher.InvokeAsync(() =>
            {
                if (!session.CanInvalidateDisplay(generation)) return;
                overlay.Clear();
                session.MarkDisplayApplied(generation);
            });
        };
        async Task PresentAsync(LiveTranslationFrameReadyEventArgs candidate)
        {
            try
            {
                await sourceWindow.Dispatcher.InvokeAsync(async () =>
                {
                    if (!session.CanPresent(candidate) || !overlay.Apply(candidate.Frame, candidate.Generation)) return;
                    session.MarkDisplayApplied(candidate.Generation);
                    if (!await overlay.AcknowledgePresentationAsync(candidate.Generation))
                        throw new InvalidOperationException("refresh overlay render was not observed");
                    session.MarkDisplayPresented(candidate.Generation);
                    var unchanged = candidate.Frame.LayoutItems.FirstOrDefault(item =>
                        calendar ? item.SourceBlock.Text == "Sunday" && item.Text == "星期日"
                        : heading ? item.SourceBlock.Text == "NFL" && item.Text == "NFL 国家橄榄球联盟"
                        : item.SourceRegion?.SourceText.Contains("Choose", StringComparison.OrdinalIgnoreCase) == true
                          && item.SourceRegion.SourceText.Contains("language", StringComparison.OrdinalIgnoreCase));
                    if (unchanged is null) return;
                    if (calendar)
                    {
                        var clockItem = candidate.Frame.LayoutItems.SingleOrDefault(item =>
                            item.SourceBlock.Text == "2:00 AM" && item.Text == "凌晨两点")
                            ?? throw new InvalidOperationException("Live calendar clock is missing or changed.");
                        initialClock ??= clockItem;
                        AssertCalendarStable(initialClock, clockItem);
                    }
                    initial.TrySetResult(unchanged);
                    if (Volatile.Read(ref changed) && candidate.Frame.SourceRegions.Any(source =>
                            source.SourceText.Contains("complete now", StringComparison.OrdinalIgnoreCase)))
                        refreshed.TrySetResult(unchanged);
                }).Task.Unwrap();
            }
            catch (Exception error) { failed.TrySetResult(error); }
        }
        var running = session.StartAsync(cancellationToken);
        try
        {
            var first = await AwaitResult(initial.Task, failed.Task, cancellationToken);
            using var replacement = new Bitmap(fixture);
            using (var graphics = Graphics.FromImage(replacement))
            using (var font = new Font("Segoe UI", 22, System.Drawing.FontStyle.Regular, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(System.Drawing.Color.FromArgb(35, 35, 35)))
            {
                graphics.FillRectangle(System.Drawing.Brushes.White, 665, 87, 540, 34);
                graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                graphics.DrawString("The update is complete now.", font, brush, 670, 90, StringFormat.GenericTypographic);
            }
            Volatile.Write(ref changed, true);
            image.Source = BitmapSourceFactory.Create(replacement);
            var second = await AwaitResult(refreshed.Task, failed.Task, cancellationToken);
            if (calendar || heading) AssertCalendarStable(first, second);
            if (Volatile.Read(ref clears) != 0) throw new InvalidOperationException("unrelated source update cleared the whole overlay");
            if (Math.Abs(first.Bounds.X - second.Bounds.X) > 1 || Math.Abs(first.Bounds.Y - second.Bounds.Y) > 1
                || Math.Abs(first.TextLayout!.FontSizePixels - second.TextLayout!.FontSizePixels) > 1)
                throw new InvalidOperationException("unchanged text moved or changed font during source refresh");
            Console.WriteLine("VISIBLE_LIVE_REFRESH_PASSED unchanged-region-stable");
        }
        finally { session.Stop(); await running; }
    }

    private static async Task<T> AwaitResult<T>(Task<T> result, Task<Exception> failed, CancellationToken token)
    {
        var completed = await Task.WhenAny(result, failed, Task.Delay(TimeSpan.FromSeconds(20), token));
        if (completed == failed) throw await failed;
        if (completed != result) throw new InvalidOperationException("visible live refresh did not complete");
        return await result;
    }

    private static void AssertCalendarStable(InPlaceLayoutItem first, InPlaceLayoutItem second)
    {
        var a = first.TextLayout!;
        var b = second.TextLayout!;
        if (first.Text != second.Text || first.Bounds != second.Bounds
            || first.RenderBounds != second.RenderBounds || first.ErasureBounds != second.ErasureBounds
            || first.PatchBounds != second.PatchBounds
            || first.ForegroundColor.ToArgb() != second.ForegroundColor.ToArgb()
            || a.FontSizePixels != b.FontSizePixels || a.LineHeightPixels != b.LineHeightPixels
            || a.FontWeight != b.FontWeight || a.FontFamilyName != b.FontFamilyName
            || a.Alignment != b.Alignment || a.BaselineOffsetPixels != b.BaselineOffsetPixels
            || a.RenderPlan?.OriginX != b.RenderPlan?.OriginX || a.RenderPlan?.OriginY != b.RenderPlan?.OriginY
            || a.RenderPlan?.Baseline != b.RenderPlan?.Baseline)
            throw new InvalidOperationException("Unchanged calendar text moved or changed typography/color.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
}
