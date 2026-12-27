using System.Windows.Input;
using ClipRay.App.Overlay;
using ClipRay.Core.Geometry;

internal static partial class BackgroundTask8Tests
{
    private static void CtrlCrossesSibling() => OnDispatcher(async () =>
    {
        var scheduler = new UiQueryScheduler();
        var left = new PixelRect(10, 10, 30, 40);
        var right = new PixelRect(55, 10, 30, 40);
        var outer = new PixelRect(0, 0, 100, 80);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseFirst = new ManualResetEventSlim();
        using var releaseSecond = new ManualResetEventSlim();
        var calls = 0;
        using var fixture = new OverlayFixture(new FakeElements(() =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstStarted.SetResult();
                releaseFirst.Wait();
                return [left, outer];
            }
            secondStarted.TrySetResult();
            releaseSecond.Wait();
            return [right, outer];
        }));
        var overlay = fixture.Overlay;
        overlay.SnapQueryScheduler = scheduler;
        overlay.ReadModifiers = () => ModifierKeys.Control;
        overlay.SnapQueryDelay = _ => throw new Exception("Explicit Ctrl still uses the hover debounce.");
        Set(overlay, "_windowHandle", new IntPtr(99));
        Set(overlay, "_selection", default(PixelRect));
        PixelRect Current() => Field<PixelRect>(overlay, "_selection");
        try
        {
            Invoke(overlay, "UpdateSnapProposal", new PixelPoint(20, 20));
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(Current() == outer, "Waiting for a child blocked the instant window proposal.");
            Invoke(overlay, "UpdateSnapProposal", new PixelPoint(65, 20));
            releaseFirst.Set();
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(Current() == outer, "The stale left sibling was applied under a different pointer.");
            await Task.Delay(240);
            releaseSecond.Set();
            var deadline = Task.Delay(TimeSpan.FromSeconds(3));
            while (Current() != right && !deadline.IsCompleted) await Task.Delay(10);
            Check(Current() == right, "An explicit Ctrl read expired at the passive hover deadline.");
            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = Mouse.MouseWheelEvent };
            overlay.RaiseEvent(wheel);
            Check(wheel.Handled && Current() == outer, "Wheel did not cycle from the inner control to its window.");
            Invoke(overlay, "StopSnapTracking");
            Invoke(overlay, "UpdateSnapProposal", new PixelPoint(20, 20));
            Check(calls == 2 && Current() == outer, "Pointer movement reopened a locked proposal.");
        }
        finally { releaseFirst.Set(); releaseSecond.Set(); await scheduler.RetireAsync(); }
    });

    private static void HeldCtrlFollowsPointer() => OnDispatcher(async () =>
    {
        using var first = new ManualResetEventSlim();
        using var second = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var following = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var inner = new PixelRect(12, 12, 30, 28);
        var outer = new PixelRect(0, 0, 100, 80);
        var scheduler = new UiQueryScheduler();
        using var fixture = new OverlayFixture(new FakeElements(() =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1) { started.TrySetResult(); first.Wait(); }
            if (call == 2) { following.TrySetResult(); second.Wait(); }
            return [inner, outer];
        }));
        var overlay = fixture.Overlay;
        overlay.SnapQueryScheduler = scheduler;
        overlay.SnapQueryBudget = TimeSpan.FromSeconds(4);
        Set(overlay, "_windowHandle", new IntPtr(99));
        Set(overlay, "_selection", default(PixelRect));
        var modifiers = ModifierKeys.Control;
        overlay.ReadModifiers = () => modifiers;
        overlay.ReadLeftButton = _ => MouseButtonState.Released;
        void Hover(int x)
        {
            overlay.ReadPointerOverride = _ => new PixelPoint(x, 22);
            overlay.RaiseEvent(new System.Windows.Input.MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseMoveEvent });
        }
        PixelRect Current() => Field<PixelRect>(overlay, "_selection");
        try
        {
            // No KeyDown was delivered to the newly created overlay.
            Hover(20);
            Check(Field<SnapDetectionMode>(overlay, "_snapDetectionMode") == SnapDetectionMode.ElementFirst,
                "Ctrl held across the capture hotkey was ignored.");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            for (int x = 21; x < 36; x++) Hover(x);
            first.Set();
            await following.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(Current() == inner && calls == 2,
                "Continued movement starved the current element or queued every pointer event.");
            modifiers = ModifierKeys.None;
            Hover(35);
            Check(Current() == outer, "Release must restore the outer window before a slow provider completes.");
            second.Set();
            await scheduler.RetireAsync();
            await Task.Yield();
            Check(Current() == outer, "A late Ctrl result overrode the current window.");
        }
        finally { first.Set(); second.Set(); await scheduler.RetireAsync(); }
    });
}
