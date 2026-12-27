using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using ClipRay.App.Capture;
using ClipRay.App.Recording;
using ClipRay.App.Scrolling;
using ClipRay.App.Settings;
using Forms = System.Windows.Forms;

internal static class RemoteCaptureTests
{
    internal static void OpenMenu(Forms.ContextMenuStrip menu) =>
        typeof(Forms.ContextMenuStrip).GetMethod("OnOpening", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(menu, [new System.ComponentModel.CancelEventArgs()]);

    internal static void Run()
    {
        var work = new Rectangle(-1600, 40, 1600, 1000);
        var region = new Rectangle(-1600, 40, 1200, 900);
        Check(CaptureControlVisibility.CanExpose(region, new(-400, 40, 400, 80), work)
            && !CaptureControlVisibility.CanExpose(region, new(-401, 40, 400, 80), work)
            && !CaptureControlVisibility.CanExpose(region, new(-400, 40, 401, 80), work)
            && CaptureControlVisibility.CanExpose([region, new(100, 40, 800, 900)], new(-400, 40, 400, 80), work)
            && !CaptureControlVisibility.CanExpose([region, new(-200, 40, 100, 80)], new(-400, 40, 400, 80), work)
            && !CaptureControlVisibility.CanExpose([work], new(-400, 40, 400, 80), work)
            && ScrollCapturePlacementPolicy.Place(work, new(1601, 100), [work]) is null
            && ScrollCapturePlacementPolicy.PlaceToolbar(work, new(510, 1100), [work]) is null,
            "Unsafe placement on a small or negative-origin display.");
        var app = BackgroundTask3LifetimeTests.FakeApp();
        var context = SynchronizationContext.Current;
        using var menu = app.CreateTrayMenu();
        SynchronizationContext.SetSynchronizationContext(context);
        Forms.ToolStripMenuItem Item(string prefix) => menu.Items.OfType<Forms.ToolStripMenuItem>()
            .Single(item => item.Text?.StartsWith(prefix, StringComparison.Ordinal) == true);
        AppInterfaceLanguage.UpdateTray(menu.Items, "zh-CN");
        var recordingToggle = Item("远程显示选区外录屏控件");
        var scrollToggle = Item("远程显示选区外长截图控件");
        AppInterfaceLanguage.UpdateTray(menu.Items, "en");
        Check(ReferenceEquals(recordingToggle, Item("Show recording controls outside"))
            && ReferenceEquals(scrollToggle, Item("Show scrolling controls outside")), "Remote options did not follow the interface language.");
        var finish = Item("Finish scrolling");
        Check(recordingToggle.Checked && !scrollToggle.Checked && !finish.Available,
            "Only recording controls should allow remote exposure by default.");
        var area = Forms.Screen.PrimaryScreen!.WorkingArea;
        var selection = new Rectangle(area.Left, area.Top, 80, 80);
        var scrollingSelection = new Rectangle(area.Left + 400, area.Top + 100, 80, 80);
        var recording = new RecordingControlWindow(selection);
        var scroll = new ScrollCaptureControlWindow();
        var silentRegion = new Rectangle(area.Left + 100, area.Top + 100, 80, 80);
        var silentBorder = new RecordingBorderWindow(silentRegion);
        try
        {
            // Real HWNDs, never shown. No desktop pixels are read.
            var hwnd = new WindowInteropHelper(recording).EnsureHandle();
            void Move(int x, int y) => Check(SetWindowPos(hwnd, IntPtr.Zero, x, y, 220, 70, 0x14), "Hidden placement failed.");
            uint Affinity()
            {
                Check(GetWindowDisplayAffinity(hwnd, out var mode), "Could not read back affinity.");
                return mode;
            }
            Move(area.Left + 100, area.Top + 100);
            Check(recording.AffinityApplied && Affinity() == 0x11, "Recording controls were not protected before placement registration.");
            app.WatchCaptureControls(recording, selection, recording.AffinityApplied);
            Check(Affinity() == 0, "Safe remote stop control stayed excluded by default.");
            recordingToggle.PerformClick();
            Check(Affinity() == 0x11 && !scrollToggle.Checked, "Disabling recording exposure did not restore its exclusion independently.");
            recordingToggle.PerformClick();
            Check(Affinity() == 0, "Enabling recording exposure did not restore visibility.");
            Move(area.Left, area.Top);
            Check(Affinity() == 0x11, "Control entered recording unprotected.");
            Move(area.Left + 100, area.Top + 100);
            Check(Affinity() == 0, "Remote visibility was not restored.");
            var scrollHandle = new WindowInteropHelper(scroll).EnsureHandle();
            Check(SetWindowPos(scrollHandle, IntPtr.Zero, area.Left + 110, area.Top + 210, 240, 100, 0x14),
                "Could not position scrolling controls.");
            app.WatchCaptureControls(scroll, scrollingSelection, scroll.AffinityApplied);
            Check(Affinity() == 0 && GetWindowDisplayAffinity(scrollHandle, out var both) && both == 0x11,
                "A safe recording strip was hidden by a disjoint concurrent scrolling capture, or scrolling controls lost their default exclusion.");
            Move(scrollingSelection.Left, scrollingSelection.Top);
            Check(Affinity() == 0x11, "Recording strip entered the concurrent scrolling capture unprotected.");
            Move(area.Left + 100, area.Top + 100);
            Check(Affinity() == 0, "Recording strip did not become visible after leaving both capture regions.");
            scrollToggle.PerformClick();
            Check(GetWindowDisplayAffinity(scrollHandle, out var concurrentScroll) && concurrentScroll == 0x11 && Affinity() == 0,
                "The scrolling option lost concurrent protection or changed the recording option.");
            // A silent recording registers its region without a control strip.
            new WindowInteropHelper(silentBorder).EnsureHandle();
            app.WatchCaptureControls(silentBorder, silentRegion, protectedInitially: false);
            Check(Affinity() == 0x11, "A new capture region overlapping an existing exposed strip was ignored.");
            silentBorder.Close();
            Check(Affinity() == 0, "Closing the overlapping capture did not restore safe recording exposure.");
            recording.Close();
            Check(GetWindowDisplayAffinity(scrollHandle, out var single) && single == 0,
                "Scrolling control did not become visible after recording closed.");
            var completed = 0;
            var cancelled = 0;
            scroll.StopRequested += (_, _) => completed++;
            scroll.CancelRequested += (_, _) => cancelled++;
            BackgroundTask3LifetimeTests.Set(app, "_longCaptureControls", scroll);
            Check(SetWindowPos(scrollHandle, IntPtr.Zero, scrollingSelection.Left, scrollingSelection.Top, 240, 100, 0x14),
                "Could not force the no-room fallback.");
            OpenMenu(menu);
            Check(GetWindowDisplayAffinity(scrollHandle, out var hidden) && hidden == 0x11,
                "The scrolling strip entered the capture.");
            Check(finish.Available, "Finish was not available.");
            finish.PerformClick();
            OpenMenu(menu);
            Check(completed == 1 && cancelled == 0 && !finish.Available, "Finish discarded or repeated capture.");
        }
        finally
        {
            scroll.IsNormalTeardown = true;
            scroll.Close();
            if (new WindowInteropHelper(recording).Handle != IntPtr.Zero) recording.Close();
            if (new WindowInteropHelper(silentBorder).Handle != IntPtr.Zero) silentBorder.Close();
        }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
}
