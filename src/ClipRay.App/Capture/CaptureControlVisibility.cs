using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace ClipRay.App.Capture;

// The user can expose control strips only. Borders and previews keep their
// existing exclusion, including when no room is available outside the region.
internal sealed class CaptureControlVisibility : IDisposable
{
    private readonly HwndSource? _source;
    private IReadOnlyList<Rectangle> _regions = [];
    private bool _remote;
    private bool _changing;
    internal Rectangle Region { get; }
    internal bool Exposed { get; private set; }
    internal bool Suppressed { get; private set; }

    internal CaptureControlVisibility(Rectangle region, HwndSource? source, bool protectedInitially)
    {
        Region = region;
        _source = source;
        Exposed = source is not null && !protectedInitially;
        source?.AddHook(OnMessage);
    }

    internal static bool CanExpose(Rectangle region, Rectangle actual, Rectangle workArea) =>
        CanExpose([region], actual, workArea);

    internal static bool CanExpose(IReadOnlyList<Rectangle> regions, Rectangle actual, Rectangle workArea) =>
        regions.Count > 0 && actual.Width > 0 && actual.Height > 0 && workArea.Contains(actual)
        && regions.All(region => region.Width > 0 && region.Height > 0 && !region.IntersectsWith(actual));

    internal void SetRemote(bool enabled, IReadOnlyList<Rectangle> regions)
    {
        _remote = enabled;
        _regions = regions;
        Refresh();
    }

    private void Refresh()
    {
        if (_changing || _source is null || _source.IsDisposed) return;
        var expose = false;
        if (_remote && GetWindowRect(_source.Handle, out var rect))
        {
            var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            expose = CanExpose(_regions, bounds, Forms.Screen.FromRectangle(bounds).WorkingArea);
        }
        Apply(expose);
    }

    private void Apply(bool expose)
    {
        if (_changing || Suppressed || expose == Exposed || _source is null || _source.IsDisposed) return;
        _changing = true;
        try
        {
            if (SetWindowDisplayAffinity(_source.Handle, expose ? 0u : 0x11u)) Exposed = expose;
            else if (!expose)
            {
                // If Windows refuses to restore exclusion, withdraw the strip
                // before it can move into the video. Tray commands stay live.
                Suppressed = true;
                ShowWindow(_source.Handle, 0);
                Exposed = false;
            }
        }
        finally { _changing = false; }
    }

    private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Protect before movement or DPI changes. Recheck physical pixels
        // after Windows has applied the new position and measured size.
        if (message is 0x0046 or 0x02E0) Apply(false); // WM_WINDOWPOSCHANGING, WM_DPICHANGED
        if (message == 0x0046 && Suppressed && lParam != IntPtr.Zero)
        {
            // A pending window-position change may itself request that the
            // strip be shown. Keep it withdrawn if exclusion could not be restored.
            var position = Marshal.PtrToStructure<NativeWindowPosition>(lParam);
            position.Flags = (position.Flags & ~0x0040u) | 0x0080u; // SWP_SHOWWINDOW, SWP_HIDEWINDOW
            Marshal.StructureToPtr(position, lParam, false);
        }
        if (message is 0x0047 or 0x007E) Refresh(); // WM_WINDOWPOSCHANGED, WM_DISPLAYCHANGE
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_source is { IsDisposed: false }) _source.RemoveHook(OnMessage);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeWindowPosition
    {
        public IntPtr Window, InsertAfter;
        public int X, Y, Width, Height;
        public uint Flags;
    }
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect bounds);
    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}
