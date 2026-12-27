using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Input;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Overlay;

public interface IWindowCandidateSource
{
    IEnumerable<WindowSnapCandidate> Enumerate();
}

public interface IUiElementCandidateSource
{
    IReadOnlyList<PixelRect> GetHierarchy(Point point, IntPtr rootWindow);
}

public enum SnapDetectionMode
{
    ElementFirst,
    WindowFirst,
}

public static class SnapDetectionModePolicy
{
    public static SnapDetectionMode Resolve(ModifierKeys modifiers) =>
        (modifiers & ModifierKeys.Control) != 0
            ? SnapDetectionMode.ElementFirst
            : SnapDetectionMode.WindowFirst;
}

public readonly record struct WindowSnapCandidate(
    IntPtr Handle,
    PixelRect Bounds,
    bool IsClipRayOwned,
    bool IsVisible,
    bool IsMinimized,
    bool IsCloaked,
    bool IsToolWindow,
    string WindowClass);

public sealed class WindowSnapService : IWindowCandidateSource
{
    // The editor must see the z-order at the instant the desktop was frozen,
    // not the topmost preview that was placed over it afterwards.
    IEnumerable<WindowSnapCandidate> IWindowCandidateSource.Enumerate() => _windowCandidates;

    private readonly PixelRect _frozenMonitorBounds;
    private readonly IReadOnlyList<WindowSnapCandidate> _windowCandidates;
    private readonly IUiElementCandidateSource _uiElementSource;

    public WindowSnapService(
        PixelRect frozenMonitorBounds,
        IWindowCandidateSource? candidateSource = null,
        IUiElementCandidateSource? uiElementSource = null)
    {
        _frozenMonitorBounds = frozenMonitorBounds;
        _windowCandidates = (candidateSource ?? new NativeWindowCandidateSource()).Enumerate().ToArray();
        _uiElementSource = uiElementSource ?? new UiAutomationSnapCandidateSource();
    }

    public PixelRect? TryGetCandidate(Point point, IntPtr overlayHwnd)
        => HitTest(point, overlayHwnd)?.Bounds;

    internal WindowCandidateMatch? HitTest(Point point, IntPtr overlayHwnd) =>
        TryGetWindowCandidate(point, overlayHwnd)
            ?? (Contains(_frozenMonitorBounds, point) ? new WindowCandidateMatch(0, _frozenMonitorBounds) : null);

    public IReadOnlyList<PixelRect> GetCandidates(Point point, IntPtr overlayHwnd, SnapDetectionMode mode)
    {
        if (HitTest(point, overlayHwnd) is not { } window) return [];
        if (window.Handle == 0) return [window.Bounds];
        var elements = _uiElementSource.GetHierarchy(point, window.Handle);
        return Normalize(elements, window.Bounds, point, mode);
    }

    internal static IReadOnlyList<PixelRect> Normalize(IReadOnlyList<PixelRect> elements, PixelRect window, Point point,
        SnapDetectionMode mode)
    {
        // The hierarchy is deepest first. Keep a strictly nested path, clipping UIA
        // rectangles (including scrollable controls and invisible DWM margins) to the window.
        var result = new List<PixelRect>();
        foreach (var element in elements)
        {
            if (!IsFinite(element) || element.IsEmpty || !Contains(element, point)) continue;
            var bounds = Intersect(element, window);
            if (bounds.Width < MinimumExtent || bounds.Height < MinimumExtent || !Contains(bounds, point)
                || NearlySame(bounds, window)) continue;
            if (result.Count > 0)
            {
                var inner = result[^1];
                if (NearlySame(inner, bounds) || bounds.Left > inner.Left || bounds.Top > inner.Top ||
                    bounds.Right < inner.Right || bounds.Bottom < inner.Bottom) continue;
            }
            result.Add(bounds);
        }
        if (mode == SnapDetectionMode.ElementFirst) result.Add(window);
        else result.Insert(0, window);
        return result;
    }

    internal const double MinimumExtent = 8;

    private static bool NearlySame(PixelRect a, PixelRect b) =>
        Math.Abs(a.Left - b.Left) <= 1 && Math.Abs(a.Top - b.Top) <= 1 &&
        Math.Abs(a.Right - b.Right) <= 1 && Math.Abs(a.Bottom - b.Bottom) <= 1;

    internal Task<IReadOnlyList<PixelRect>> GetCandidatesAsync(Point point,IntPtr overlayHwnd,SnapDetectionMode mode,
        UiQueryScheduler scheduler,TimeSpan budget,CancellationToken token) => scheduler.QueryAsync(() => GetCandidates(point,overlayHwnd,mode),budget,token);

    internal bool CanReuseCandidate(Point previous, Point latest, IntPtr overlayHwnd, PixelRect candidate) =>
        Contains(candidate, latest) && TryGetWindowCandidate(previous, overlayHwnd)?.Handle
            == TryGetWindowCandidate(latest, overlayHwnd)?.Handle;

    private WindowCandidateMatch? TryGetWindowCandidate(Point point, IntPtr overlayHwnd)
    {
        foreach (var candidate in _windowCandidates)
        {
            if (!IsEligible(candidate, overlayHwnd))
            {
                continue;
            }

            var bounded = Intersect(candidate.Bounds, _frozenMonitorBounds);
            if (bounded.Width >= MinimumExtent && bounded.Height >= MinimumExtent && Contains(bounded, point))
            {
                return new WindowCandidateMatch(candidate.Handle, bounded);
            }
        }
        return null;
    }

    internal readonly record struct WindowCandidateMatch(IntPtr Handle, PixelRect Bounds);

    public static bool HasMaterialDrag(PixelPoint start, PixelPoint current, double threshold) =>
        Math.Max(Math.Abs(current.X - start.X), Math.Abs(current.Y - start.Y)) >= threshold;

    private static bool IsEligible(WindowSnapCandidate candidate, IntPtr overlayHwnd) =>
        candidate.Handle != overlayHwnd
        && candidate.IsVisible
        && !candidate.IsMinimized
        && !candidate.IsCloaked
        && (!candidate.IsToolWindow || IsTaskbar(candidate.WindowClass))
        && candidate.WindowClass is not "Progman" and not "WorkerW";

    private static bool IsTaskbar(string windowClass) =>
        windowClass is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";

    internal static bool Contains(PixelRect rect, Point point) =>
        point.X >= rect.Left && point.X < rect.Right && point.Y >= rect.Top && point.Y < rect.Bottom;

    private static bool IsFinite(PixelRect rect) =>
        double.IsFinite(rect.X)
        && double.IsFinite(rect.Y)
        && double.IsFinite(rect.Width)
        && double.IsFinite(rect.Height);

    private static PixelRect Intersect(PixelRect first, PixelRect second)
    {
        var left = Math.Max(first.Left, second.Left);
        var top = Math.Max(first.Top, second.Top);
        var right = Math.Min(first.Right, second.Right);
        var bottom = Math.Min(first.Bottom, second.Bottom);
        return new PixelRect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private sealed class NativeWindowCandidateSource : IWindowCandidateSource
    {
        private const int DwmaExtendedFrameBounds = 9;
        private const int DwmaCloaked = 14;
        private const int GwlExStyle = -20;
        private const long WsExToolWindow = 0x00000080L;

        public IEnumerable<WindowSnapCandidate> Enumerate()
        {
            var candidates = new List<WindowSnapCandidate>();
            EnumWindows((handle, _) =>
            {
                // Hidden and minimized windows can never be snap targets.
                // Reject them before the cross-process DWM queries.
                if (!IsWindowVisible(handle) || IsIconic(handle) || !TryGetExtendedFrameBounds(handle, out var bounds))
                {
                    return true;
                }

                GetWindowThreadProcessId(handle, out var processId);
                DwmGetWindowAttribute(handle, DwmaCloaked, out int cloaked, sizeof(int));
                var windowClass = GetClassName(handle);
                var exStyle = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
                candidates.Add(new WindowSnapCandidate(
                    handle,
                    bounds,
                    processId == Environment.ProcessId,
                    true,
                    false,
                    cloaked != 0,
                    (exStyle & WsExToolWindow) != 0,
                    windowClass));
                return true;
            }, IntPtr.Zero);
            return candidates;
        }

        private static bool TryGetExtendedFrameBounds(IntPtr handle, out PixelRect bounds)
        {
            bounds = default;
            if (DwmGetWindowAttribute(handle, DwmaExtendedFrameBounds, out NativeRect rect, Marshal.SizeOf<NativeRect>()) != 0)
            {
                return false;
            }

            bounds = new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
            return !bounds.IsEmpty;
        }

        private static string GetClassName(IntPtr handle)
        {
            var value = new StringBuilder(256);
            GetClassName(handle, value, value.Capacity);
            return value.ToString();
        }

        private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr handle);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr handle);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr handle, out int processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr handle, StringBuilder className, int maximumCount);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr handle, int index);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr handle, int attribute, out NativeRect value, int valueSize);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr handle, int attribute, out int value, int valueSize);
    }
}
