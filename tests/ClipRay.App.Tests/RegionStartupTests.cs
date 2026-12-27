using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using ClipRay.App.Capture;
using ClipRay.App.Diagnostics;
using ClipRay.App.Infrastructure;
using ClipRay.App.Overlay;
using ClipRay.App.Settings;
using ClipRay.Core.Geometry;

// Offscreen only. These tests never register OS shortcuts, capture a desktop,
// change focus, simulate system input, or touch the clipboard.
internal static partial class BackgroundTask8Tests
{
    private sealed class ShortcutOwner : IGlobalHotkeyHost
    {
        internal readonly int Id = Environment.CurrentManagedThreadId;
        internal readonly Dictionary<GlobalHotkey, Action> Keys = [];
        internal GlobalHotkey? Blocked;
        internal bool Disposed;

        private void Verify() => Check(Id == Environment.CurrentManagedThreadId && !Disposed, "Wrong shortcut owner.");
        public bool TryRegister(GlobalHotkey hotkey, Action action)
        {
            Verify();
            return hotkey != Blocked && Keys.TryAdd(hotkey, action);
        }
        public bool TryUnregister(GlobalHotkey hotkey)
        {
            Verify();
            return Keys.Remove(hotkey);
        }
        public void Dispose() { Verify(); Disposed = true; Keys.Clear(); }
    }

    private static void RegionHotkeyOwner()
    {
        Check(RegionCaptureTiming.QueuedBefore(2001, 2000) && !RegionCaptureTiming.QueuedBefore(2001, 2001)
            && !RegionCaptureTiming.QueuedBefore(2001, 2002)
            && RegionCaptureTiming.QueuedBefore(int.MinValue, int.MaxValue)
            && !RegionCaptureTiming.QueuedBefore(int.MaxValue, int.MinValue), "Startup repeat filter crossed the tick boundary.");
        var main = new ShortcutOwner();
        ShortcutOwner? listener = null;
        using var region = new RegionHotkeyHost(() => listener = new());
        var owner = listener!;
        var a = GlobalHotkey.Parse("Ctrl+Win+A");
        var b = GlobalHotkey.Parse("Alt+F7");
        var c = GlobalHotkey.Parse("Alt+F8");
        var d = GlobalHotkey.Parse("Alt+F9");
        var calls = 0;
        void Press()
        {
            Check(Environment.CurrentManagedThreadId == owner.Id && owner.Id != main.Id, "Region callback used UI thread.");
            calls++;
        }
        HotkeyRegistrationRequest[] Plan(GlobalHotkey primary) =>
        [
            new("region.primary", "region", primary, Press),
            new("region.secondary", "region", b, Press),
            new("screen.primary", "screen", c, () => { }),
        ];
        using (var registration = new GlobalHotkeyRegistration(main, region))
        {
            Check(registration.Apply(Plan(a)).Failures.Count == 0 && main.Keys.Keys.SequenceEqual([c]), "Shortcut split failed.");
            owner.Blocked = d;
            var result = registration.Apply(Plan(d));
            Check(result.Retained.Count == 1 && result.Failures.Count == 1 && registration.IsRegistered("region.primary", a)
                && !registration.IsRegistered("region.primary", d) && registration.IsRegistered("region.secondary", b),
                "Rejected edit removed original key or misreported the rejected binding.");
            // The caller deliberately waits without pumping WPF messages.
            var posted = region.OwnerDispatcher.InvokeAsync(() => { owner.Keys[a](); owner.Keys[b](); });
            Check(posted.Task.Wait(TimeSpan.FromSeconds(3)) && calls == 2, "Shortcut waited for main window.");
            owner.Blocked = null;
            Check(registration.Apply(Plan(d)).Failures.Count == 0 && owner.Keys.ContainsKey(d) && !owner.Keys.ContainsKey(a),
                "Replacement did not unregister on its original thread.");
            var swap = Plan(c);
            swap[2] = swap[2] with { Key = d };
            Check(registration.Apply(swap).Failures.Count == 0 && main.Keys.ContainsKey(d) && owner.Keys.ContainsKey(c),
                "Owner swap failed.");
        }
        Check(owner.Disposed && main.Disposed, "Registration leaked.");
    }

    private static void RegionPixelLease() => OnDispatcher(async () =>
    {
        using var fixture = new OverlayFixture();
        var preview = new RegionPreviewGesture(new Size(100, 80));
        preview.Hover(new(15, 25), true, new(10, 15, 70, 35));
        fixture.Overlay.PrepareBehindPreview(preview.Peek());
        Check(!fixture.Overlay.ShowActivated && !fixture.Overlay.Topmost &&
            Field<PixelRect>(fixture.Overlay, "_selection") == preview.Visible && !preview.Transferred,
            "The editor's first render lost the pending proposal or attempted activation.");
        var bounds = new Rectangle(-400, -125, 100, 80);
        var source = CreateRegionTestDC(0);
        using var pixels = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
        pixels.SetPixel(21, 17, Color.Red);
        pixels.SetPixel(21, 62, Color.Blue);
        var bitmap = pixels.GetHbitmap();
        var prior = SelectRegionTestObject(source, bitmap);
        try
        {
            Check(source != 0 && prior != 0, "Missing synthetic source.");
            var reserve = new RegionFrameReserve(Dispatcher.CurrentDispatcher, () => bounds);
            await Dispatcher.Yield(DispatcherPriority.SystemIdle);
            using var snapshot = RegionFrameBuffer.FromSource(source, bounds, reserve.Take());
            Check(snapshot.WasPrepared && reserve.Take() is null, "Blank was missed or reused after capture.");
            using var stale = RegionFrameBuffer.PrepareBlank(new Rectangle(0, 0, 100, 80));
            using var resized = RegionFrameBuffer.FromSource(source, bounds, stale);
            Check(!resized.WasPrepared && resized.Bounds == bounds, "Hotplug retained an obsolete desktop origin.");
            Check(WriteRegionTestPixel(source, 21, 17, 0x00FF00) == 0x00FF00, "Source did not advance.");
            using var first = snapshot.ReadFrame();
            using var next = snapshot.ReadFrame();
            first.Dispose();
            snapshot.Dispose();
            Check(next.ScreenBounds == bounds && next.Bitmap.GetPixel(21, 17).ToArgb() == Color.Red.ToArgb()
                && next.Bitmap.GetPixel(21, 62).ToArgb() == Color.Blue.ToArgb(), "Frame changed, inverted or lost alpha.");
            var frozen = BitmapSourceFactory.CreateFrozenFrame(next.Bitmap);
            var pixel = new byte[4];
            frozen.CopyPixels(new System.Windows.Int32Rect(21, 17, 1, 1), pixel, 4, 0);
            Check(frozen.IsFrozen && pixel[0] == 0 && pixel[1] == 0 && pixel[2] == 255, "Editor lost original BGR channels.");
            var editor = new SelectionOverlayWindow(next, new(10, 12, 42, 32), clipboardTextSink: new NoClipboard(),
                windowCandidateSource: new FakeWindows(100, 80), uiElementCandidateSource: new FakeElements());
            try
            {
                var attempts = 0;
                var matched = true;
                editor.CaptureDelivery = crop =>
                {
                    using var stream = new MemoryStream();
                    crop.Save(stream, ImageFormat.Png);
                    stream.Position = 0;
                    using var decoded = new Bitmap(stream);
                    matched &= decoded.Size == new Size(42, 32) && decoded.GetPixel(11, 5).ToArgb() == Color.Red.ToArgb();
                    attempts++;
                    return false;
                };
                await (Task)Invoke(editor, "ConfirmSelectionCoreAsync")!;
                await (Task)Invoke(editor, "ConfirmSelectionCoreAsync")!;
                Check(attempts == 2 && matched, "Failed output could not retry the identical opaque crop.");
            }
            finally { editor.Close(); }
        }
        finally
        {
            if (prior != 0) SelectRegionTestObject(source, prior);
            DeleteRegionTestObject(bitmap);
            DeleteRegionTestDC(source);
        }
    });

    private static void RegionGestureHandoff()
    {
        var input = new RegionPreviewGesture(new Size(200, 120));
        input.Hover(new(45, 20), false, new(10, 10, 140, 80));
        input.Press(new(45, 20));
        Check(!input.TryTransfer(out _), "Took input from a held pointer.");
        input.Move(new(60, 35));
        var drawing = input.Peek();
        Check(drawing.Locked == new PixelRect(45, 20, 15, 15) && !input.Transferred && input.Pressed,
            "Preparing the editor consumed a live drag.");
        input.Release(new(230, 101));
        input.Accept();
        input.Press(new(0, 0));
        Check(input.TryTransfer(out var result) && result.Locked == new PixelRect(45, 20, 155, 81)
              && result.Confirm, "Missed last release position or lost early confirmation.");
        input.Release(new(4, 4));
        Check(!input.TryTransfer(out _) && input.Locked == result.Locked, "Double transfer or late mutation.");
        var rapid = new RegionPreviewGesture(new Size(200, 120));
        rapid.Press(new(100, 83));
        rapid.Accept();
        rapid.Release(new(12, 15));
        Check(rapid.TryTransfer(out var fast) && fast.Confirm && fast.Locked == new PixelRect(12, 15, 88, 68), "Missed rapid drag without move.");
    }

    private static void RegionEarlyAction()
    {
        var input = new RegionPreviewGesture(new Size(200, 120));
        var target = new PixelRect(25, 20, 90, 65);
        input.Hover(new(36, 32), true, target);
        input.Cycle(-60);
        input.Cycle(-60);
        input.Press(new(36, 32));
        input.Hover(new(36, 32), false, new(0, 0, 200, 120));
        input.Release(new(36, 32));
        var now = DateTimeOffset.UtcNow;
        Check(!input.Escape(now) && input.TryTransfer(out var result) && result.Locked == target && result.Control &&
            result.WheelSteps == 1 && result.FirstEscape == now, "Late snap or lost wheel/Escape.");
        var cancel = new RegionPreviewGesture(new Size(200, 120));
        Check(!cancel.Escape(now) && !cancel.Escape(now.AddSeconds(2)) && cancel.Escape(now.AddSeconds(2.2)),
            "Unexpected double-Escape window.");
    }

    private static void RegionStartRecovery() => OnDispatcher(async () =>
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var settings = AppSettings.CreateDefault(Path.GetTempPath(), "en-US");
        var opened = 0;
        var failed = 0;
        var fallbacks = 0;
        using var frame = new CapturedFrame(new Bitmap(4, 4), new Rectangle(0, 0, 4, 4));
        var start = new RegionCaptureStart(dispatcher, settings, null, s =>
        {
            if (ReferenceEquals(frame, s.TakeFrame())) opened++;
        }, (_, _) => failed++);
        start.Freeze(() => throw new InvalidOperationException(), () => { fallbacks++; return frame; });
        await Dispatcher.Yield(DispatcherPriority.Background);
        Check(opened == 1 && fallbacks == 1 && failed == 0 && !start.HasPreview, "Missing capture fallback.");
        start.Cancel();
        var again = new RegionCaptureStart(dispatcher, settings, null, _ => opened++, (_, failure) => { if (failure) failed++; });
        again.Freeze(() => throw new InvalidOperationException(), () => throw new InvalidOperationException());
        await Dispatcher.Yield(DispatcherPriority.Background);
        Check(again.IsCancelled && failed == 1 && opened == 1, "Failed captures did not release startup admission.");
        again.Cancel();
    });

    [DllImport("gdi32.dll", EntryPoint = "CreateCompatibleDC")] private static extern nint CreateRegionTestDC(nint dc);
    [DllImport("gdi32.dll", EntryPoint = "SelectObject")] private static extern nint SelectRegionTestObject(nint dc, nint obj);
    [DllImport("gdi32.dll", EntryPoint = "DeleteObject")] private static extern bool DeleteRegionTestObject(nint obj);
    [DllImport("gdi32.dll", EntryPoint = "DeleteDC")] private static extern bool DeleteRegionTestDC(nint dc);
    [DllImport("gdi32.dll", EntryPoint = "SetPixel")] private static extern uint WriteRegionTestPixel(nint dc, int x, int y, uint rgb);
}
