using System.Drawing;
using System.Windows.Input;
using ClipRay.App.Capture;
using System.Diagnostics;
using ClipRay.App.Overlay;
using ClipRay.Core.Geometry;

internal static partial class BackgroundTask8Tests
{
    private sealed class OverlappingWindows : IWindowCandidateSource
    {
        public IEnumerable<WindowSnapCandidate> Enumerate() =>
        [
            new(new(122), new(50, 25, 1, 1), false, true, false, false, false, "helper"),
            new(new(123), new(50, 10, 40, 60), false, true, false, false, false, "front"),
            new(new(124), new(0, 0, 100, 80), false, true, false, false, false, "behind"),
        ];
    }

    private static void PrepareHover(SelectionOverlayWindow overlay, UiQueryScheduler scheduler)
    {
        overlay.SnapQueryScheduler = scheduler;
        overlay.ReadModifiers = () => ModifierKeys.Control;
        Set(overlay, "_windowHandle", new IntPtr(99));
        Set(overlay, "_selection", default(PixelRect));
    }

    private static void HoverAt(SelectionOverlayWindow overlay, int x, int y) =>
        Invoke(overlay, "UpdateSnapProposal", new PixelPoint(x, y));

    private static bool WheelAt(SelectionOverlayWindow overlay, int delta)
    {
        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = Mouse.MouseWheelEvent };
        overlay.RaiseEvent(wheel);
        return wheel.Handled;
    }

    private static async Task UntilSnap(SelectionOverlayWindow overlay, PixelRect expected)
    {
        var timeout = Task.Delay(TimeSpan.FromSeconds(3));
        while (Field<PixelRect>(overlay, "_selection") != expected && !timeout.IsCompleted) await Task.Delay(10);
        Check(Field<PixelRect>(overlay, "_selection") == expected, $"Expected snap {expected}, got {Field<PixelRect>(overlay, "_selection")}");
    }

    private static void SnapSwitchesForegroundWindow() => OnDispatcher(async () =>
    {
        var scheduler = new UiQueryScheduler();
        using var fixture = new OverlayFixture(windows: new OverlappingWindows());
        var overlay = fixture.Overlay;
        PrepareHover(overlay, scheduler);
        overlay.ReadModifiers = () => ModifierKeys.None;
        try
        {
            HoverAt(overlay, 20, 25);
            HoverAt(overlay, 50, 25);
            Check(Field<PixelRect>(overlay, "_selection") == new PixelRect(50, 10, 40, 60),
                "Pointer entered an overlapping front window, but the rear window was still proposed.");
            HoverAt(overlay, 90, 25);
            Check(Field<PixelRect>(overlay, "_selection") == new PixelRect(0, 0, 100, 80),
                "The first pixel past the window was still captured.");
        }
        finally { await scheduler.RetireAsync(); }
    });

    private static void SnapRejectsInvalidTargets()
    {
        var front = new PixelRect(50, 10, 40, 60);
        var window = new WindowSnapService(new(0, 0, 100, 80), new OverlappingWindows(), new FakeElements(() =>
            [new(62, 25, 3, 1), new(60, 20, 15, 12), new(60, 20, 15, 12), new(25, 15, 90, 40), new(0, 0, 100, 80)]));
        var list = window.GetCandidates(new Point(63, 25), new IntPtr(99), SnapDetectionMode.ElementFirst);
        Check(list.SequenceEqual(new PixelRect[] { new(60,20,15,12), new(50,15,40,40), front }),
            $"A control cannot spill outside its front window, repeat or be too small to confirm: {string.Join(", ",list)}");
        Check(window.TryGetCandidate(new Point(90, 25), new IntPtr(99)) == new PixelRect(0,0,100,80),
            "Shared edges must use half-open screen coordinates");
    }

    private static void SnapWheelChoice() => OnDispatcher(async () =>
    {
        var scheduler = new UiQueryScheduler();
        var inner = new PixelRect(10, 10, 25, 20);
        var pane = new PixelRect(5, 5, 70, 60);
        using var fixture = new OverlayFixture(new FakeElements(() => [inner, pane]));
        var overlay = fixture.Overlay;
        PrepareHover(overlay, scheduler);
        try
        {
            HoverAt(overlay, 20, 20);
            await UntilSnap(overlay, inner);
            Check(WheelAt(overlay, -120), "No layer choice");
            await UntilSnap(overlay, pane);
            HoverAt(overlay, 21, 21);
            await Task.Delay(120);
            Check(Field<PixelRect>(overlay, "_selection") == pane, "Wheel selection disappeared with one pixel of movement.");
            Check(WheelAt(overlay, 120), "Cannot go back to the child");
            await UntilSnap(overlay, inner);
            HoverAt(overlay, 42, 21);
            Check(Field<PixelRect>(overlay, "_selection") == pane, "Flickered back to the window instead of using the current parent.");
            HoverAt(overlay, 81, 21);
            await UntilSnap(overlay, new(0, 0, 100, 80));
        }
        finally { await scheduler.RetireAsync(); }
    });

    private static Bitmap PaintedSurface()
    {
        var bitmap = new Bitmap(680, 430, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.FromArgb(24, 28, 32));
        g.FillRectangle(Brushes.SteelBlue, 60, 42, 195, 52);
        g.DrawString("Click here", SystemFonts.MessageBoxFont!, Brushes.White, 109, 57);
        g.DrawRectangle(Pens.Silver, 290, 40, 210, 62);
        g.DrawLine(Pens.Silver, 20, 115, 620, 115);
        g.DrawString("Ordinary text should not create a control", SystemFonts.MessageBoxFont!, Brushes.White, 28, 138);
        g.FillRectangle(Brushes.DimGray, 50, 191, 530, 190);
        g.FillRectangle(Brushes.WhiteSmoke, 70, 213, 164, 130);
        g.FillRectangle(Brushes.DarkSlateBlue, 248, 213, 164, 130);
        return bitmap;
    }

    private static void SnapVisual()
    {
        using var image = PaintedSurface();
        var probe = new FrozenRectangleSnap(BitmapSourceFactory.CreateFrozenFrame(image), -800, 50);
        var box = new PixelRect(-800, 50, image.Width, image.Height);
        PixelRect? At(int x, int y) => probe.Find(new Point(x - 800, y + 50), box);
        Check(At(125, 62) == new PixelRect(-740, 92, 195, 52), $"Filled button lost: {At(125,62)}");
        Check(At(366, 82) == new PixelRect(-510, 90, 211, 63), $"Bordered button lost: {At(366,82)}");
        Check(At(190, 258) == new PixelRect(-730, 263, 164, 130), "Wrong nested card");
        Check(At(290, 258) == new PixelRect(-552, 263, 164, 130), "Wrong adjacent card");
        Check(At(150, 113) == null && At(131, 144) == null && At(632, 322) == null,
            "A line, text or blank space generated a box.");
        Check(probe.Find(new Point(-675,112), new PixelRect(-730, 50, 90, 140)) == null, "Visual fallback crossed the foreground window");
        var random = new Random(42);
        using var noisy = new Bitmap(208, 164);
        for (int y=0; y<noisy.Height; y++)
        for (int x=0; x<noisy.Width; x++) noisy.SetPixel(x,y,Color.FromArgb(random.Next(256),random.Next(256),random.Next(256)));
        var noise = new FrozenRectangleSnap(BitmapSourceFactory.CreateFrozenFrame(noisy), 0, 0);
        for (int i=0;i<16;i++)
            Check(noise.Find(new(20 + i * 10, 80), new(0,0,208,164)) is null, "Noise generated a selection");
        var seen = 0;
        var timer = Stopwatch.StartNew();
        for (int x=65; x<250; x++)
            if (At(x, 65) == new PixelRect(-740, 92, 195, 52)) seen++;
        Console.WriteLine($"painted button matches {seen}/185 in {timer.Elapsed.TotalMilliseconds:F1} ms");
        Check(seen == 185, "Moving across the same painted button was unstable.");
    }

    private static void SnapVisualFlow() => OnDispatcher(async () =>
    {
        var scheduler = new UiQueryScheduler();
        using var delayed = new ManualResetEventSlim();
        using var image = PaintedSurface();
        var app = System.Windows.Application.Current ?? new System.Windows.Application();
        app.Resources["AppFont"] = new System.Windows.Media.FontFamily("Segoe UI");
        var overlay = new SelectionOverlayWindow(new CapturedFrame(new Bitmap(image), new Rectangle(0,0,680,430)), default,
            windowCandidateSource: new FakeWindows(680,430), uiElementCandidateSource: new FakeElements(() =>
            {
                if (!delayed.IsSet) { delayed.Wait(); return [new(85,50,80,28)]; }
                return [];
            }));
        try
        {
            PrepareHover(overlay, scheduler);
            overlay.SnapQueryBudget = TimeSpan.FromSeconds(12);
            HoverAt(overlay, 125, 62);
            await UntilSnap(overlay, new(60,42,195,52));
            Check(WheelAt(overlay,-120), "Slow provider blocked visual selection");
            delayed.Set();
            await Task.Delay(80);
            Check(Field<PixelRect>(overlay, "_selection") == new PixelRect(0,0,680,430),
                "Late automation result stole the user's choice");
            Check(WheelAt(overlay,120), "Could not restore the visual box");
            HoverAt(overlay, 355, 84);
            await UntilSnap(overlay, new(290,40,211,63));
            Check(WheelAt(overlay, -60), "High-resolution wheel was lost");
            await UntilSnap(overlay, new(290,40,211,63));
            Check(WheelAt(overlay, -60), "Second partial wheel was lost");
            await UntilSnap(overlay, new(0,0,680,430));
            overlay.ReadModifiers = () => ModifierKeys.None;
            HoverAt(overlay, 125, 62);
            await Task.Delay(100);
            Check(Field<PixelRect>(overlay, "_selection") == new PixelRect(0,0,680,430), "Passive hover used visual fallback.");
        }
        finally { delayed.Set(); overlay.Close(); await scheduler.RetireAsync(); }
    });

    private static void SnapReleaseEndpoint() => OnDispatcher(async () =>
    {
        var scheduler = new UiQueryScheduler();
        using var fixture = new OverlayFixture();
        var overlay = fixture.Overlay;
        PrepareHover(overlay, scheduler);
        try
        {
            HoverAt(overlay, 20, 20);
            var pointer = new PixelPoint(20, 20);
            overlay.ReadPointerOverride = _ => pointer;
            MouseButtonEventArgs Button(System.Windows.RoutedEvent routed) => new(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = routed, Source = overlay.FindName("OverlayCanvas") };
            overlay.RaiseEvent(Button(Mouse.PreviewMouseDownEvent));
            pointer = new(70, 62);
            overlay.RaiseEvent(Button(System.Windows.UIElement.MouseLeftButtonUpEvent));
            Check(Field<PixelRect>(overlay, "_selection") == new PixelRect(20,20,50,42),
                "The last release position was lost when no intervening move arrived");
            HoverAt(overlay, 90, 70);
            Check(Field<PixelRect>(overlay, "_selection") == new PixelRect(20,20,50,42), "Moved after manual drag");
        }
        finally { await scheduler.RetireAsync(); }
    });

    private static void SnapConfirm() => OnDispatcher(async () =>
    {
        var scheduler = new UiQueryScheduler();
        using var fixture = new OverlayFixture(windows: new OverlappingWindows());
        var overlay = fixture.Overlay;
        PrepareHover(overlay, scheduler);
        var deliveries = 0;
        overlay.CaptureDelivery = bitmap => { if (bitmap.Width == 40 && bitmap.Height == 60) deliveries++; return false; };
        try
        {
            HoverAt(overlay, 62, 32);
            var delivery = (Task)Invoke(overlay, "ConfirmSelectionCoreAsync")!;
            HoverAt(overlay, 15, 32);
            await delivery;
            Check(deliveries == 1 && Field<PixelRect>(overlay, "_selection") == new PixelRect(50,10,40,60),
                "Keyboard confirm lost the selected window while asynchronous delivery was pending.");
            await (Task)Invoke(overlay, "ConfirmSelectionCoreAsync")!;
            Check(deliveries == 2, "Retry did not retain the same locked selection");
        }
        finally { await scheduler.RetireAsync(); }
    });

    private static void SnapEarlyWheel() => OnDispatcher(async () =>
    {
        var scheduler = new UiQueryScheduler();
        var inner = new PixelRect(10, 10, 25, 20);
        var pane = new PixelRect(5, 5, 70, 60);
        using var wait = new ManualResetEventSlim();
        using var fixture = new OverlayFixture(new FakeElements(() => { wait.Wait(); return [inner, pane]; }));
        var overlay = fixture.Overlay;
        PrepareHover(overlay, scheduler);
        try
        {
            HoverAt(overlay, 20, 20);
            Check(WheelAt(overlay, -120), "Wheel input during a pending query was lost.");
            wait.Set();
            await UntilSnap(overlay, pane);
            overlay.ReadModifiers = () => ModifierKeys.None;
            HoverAt(overlay, 20, 20);
            await UntilSnap(overlay, new(0, 0, 100, 80));
        }
        finally { wait.Set(); await scheduler.RetireAsync(); }
    });
}
