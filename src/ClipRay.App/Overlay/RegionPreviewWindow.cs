using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Input;
using ClipRay.App.Capture;
using ClipRay.App.Diagnostics;
using ClipRay.App.Settings;
using ClipRay.Core.Geometry;
using Forms = System.Windows.Forms;

namespace ClipRay.App.Overlay;

/// <summary>
/// Transient picker on the shortcut thread. No window is shown before the desktop
/// has been copied. It remains interactive until the editor has rendered, including
/// while the main dispatcher is busy. No hooks or system-wide input simulation.
/// </summary>
internal sealed class RegionPreviewWindow : Forms.NativeWindow, IDisposable
{
    private readonly RegionFrameBuffer _frame;
    private readonly RegionCaptureTiming? _timing;
    private readonly WindowSnapService _windows;
    private readonly AppSettings _settings;
    private readonly Action _cancel;
    private readonly Action _released;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly RegionPreviewGesture _gesture;
    private readonly Rectangle _canvas;
    private Rectangle? _painted;
    private const int Repaint = 0x8000 + 79;
    private bool _paintQueued;
    private System.Windows.Threading.DispatcherTimer? _hint;
    private bool _looking;
    private bool _disposed;
    private bool _drawFailed;
    private nint _brush, _black, _blackBitmap, _stockBitmap, _cursor;
    private Point _requested;
    private IReadOnlyList<PixelRect> _choices = [];
    internal RegionPreviewGesture Gesture => _gesture;

    internal RegionPreviewWindow(RegionFrameBuffer frame, WindowSnapService windows, AppSettings settings,
        Action cancel, Action released, RegionCaptureTiming? timing = null)
    {
        _frame = frame;
        _timing = timing;
        _windows = windows;
        _settings = settings;
        _cancel = cancel;
        _released = released;
        _canvas = new(Point.Empty, frame.Bounds.Size);
        _gesture = new(frame.Bounds.Size);
    }

    internal void Present(Point? initial = null, bool? control = null)
    {
        var bounds = _frame.Bounds;
        _brush = CreateSolidBrush(0x00FFA62E);
        _cursor = LoadCursor(0, 32515); // IDC_CROSS
        _black = CreateCompatibleDC(0);
        // A new memory DC starts with a monochrome stock bitmap. Give
        // AlphaBlend a real 32-bit black source for the 60% dim mask.
        _blackBitmap = CreateBitmap(1, 1, 1, 32, 0);
        if (_black != 0 && _blackBitmap != 0)
        {
            _stockBitmap = SelectObject(_black, _blackBitmap);
            if (_stockBitmap != 0) PatBlt(_black, 0, 0, 1, 1, 0x00000042);
        }
        if (_brush == 0) throw new Win32Exception();
        CreateHandle(new Forms.CreateParams
        {
            Caption = "ClipRay", X = bounds.X, Y = bounds.Y, Width = bounds.Width, Height = bounds.Height,
            Style = unchecked((int)0x80000000), ExStyle = 0x80 | 0x8, // WS_POPUP, TOOLWINDOW, TOPMOST
        });
        _timing?.PreviewCreated();
        var point = initial ?? (GetCursorPos(out var pt) ? Local(pt) : new Point(bounds.Width / 2, bounds.Height / 2));
        var ctrl = control ?? ControlDown();
        UpdateTarget(point, ctrl, query: false);
        // Do not couple the first paint to the old foreground app's response to deactivation.
        if (!SetWindowPos(Handle, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x40 | 0x10))
            throw new Win32Exception();
        _timing?.PreviewShown();
        Draw(force: true);
        if (_drawFailed || !IsWindowVisible(Handle)) throw new InvalidOperationException("Preview unavailable.");
        if (_cursor != 0) SetCursor(_cursor);
    }

    internal void ActivatePicker()
    {
        if (_disposed || Handle == 0) return;
        SetForegroundWindow(Handle);
        var ctrl = ControlDown();
        if (ctrl != _gesture.Control) { UpdateTarget(_gesture.Pointer, ctrl); QueueDraw(); }
        else if (ctrl) RequestHierarchy(_gesture.Pointer);
    }

    private Point Local(Point screen) => new(screen.X - _frame.Bounds.Left, screen.Y - _frame.Bounds.Top);
    private Point Screen(Point local) => new(local.X + _frame.Bounds.Left, local.Y + _frame.Bounds.Top);
    private PixelRect Local(PixelRect box) => new(box.X - _frame.Bounds.Left, box.Y - _frame.Bounds.Top, box.Width, box.Height);
    private static bool ControlDown() => GetAsyncKeyState(0x11) < 0;
    private static Point Unpack(nint packed) => new(unchecked((short)(long)packed), unchecked((short)((long)packed >> 16)));

    private void UpdateTarget(Point point, bool control, bool query = true)
    {
        if (_gesture.Locked.HasValue || _gesture.Pressed) return;
        var screen = Screen(point);
        var previous = Screen(_gesture.Pointer);
        if (control != _gesture.Control || _choices.Count == 0 ||
            !_windows.CanReuseCandidate(previous, screen, Handle, _choices[0])) _choices = [];
        var box = _choices.Count > 0 ? _choices[0] : _windows.TryGetCandidate(screen, Handle);
        _gesture.Hover(point, control, box.HasValue ? Local(box.Value) : null);
        ApplyWheel();
        if (query && (control || _gesture.WheelSteps != 0)) RequestHierarchy(point);
    }

    private void ApplyWheel()
    {
        if (_choices.Count == 0) return;
        var index = (_gesture.WheelSteps % _choices.Count + _choices.Count) % _choices.Count;
        _gesture.Hover(_gesture.Pointer, _gesture.Control, Local(_choices[index]));
    }

    private async void RequestHierarchy(Point point)
    {
        _requested = point;
        if (_looking || _disposed) return;
        _looking = true;
        try
        {
            while (!_disposed && !_gesture.Pressed && !_gesture.Locked.HasValue)
            {
                var target = _requested;
                var ctrl = _gesture.Control;
                var items = await _windows.GetCandidatesAsync(Screen(target), Handle,
                    ctrl ? SnapDetectionMode.ElementFirst : SnapDetectionMode.WindowFirst,
                    UiQueryScheduler.Shared, TimeSpan.FromMilliseconds(600), _lifetime.Token);
                if (_disposed || _gesture.Transferred || _gesture.Pressed || _gesture.Locked.HasValue) return;
                if (_gesture.Control != ctrl)
                {
                    if (_gesture.Control || _gesture.WheelSteps != 0) continue;
                    return;
                }
                if (target != _gesture.Pointer)
                {
                    if (_requested == target) return;
                    continue;
                }
                if (items.Count > 0)
                {
                    _choices = items;
                    ApplyWheel();
                    QueueDraw();
                }
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* A native window proposal remains available. */ }
        finally { _looking = false; }
    }

    protected override void WndProc(ref Forms.Message m)
    {
        if (!_disposed && !_gesture.Transferred)
        {
            try
            {
                var point = Unpack(m.LParam);
                switch (m.Msg)
                {
                    case 0x0014: m.Result = 1; return; // WM_ERASEBKGND
                    case 0x000F: Draw(force: true); return;
                    case Repaint: _paintQueued = false; Draw(); return;
                    case 0x0020:
                        if (_cursor != 0) SetCursor(_cursor);
                        m.Result = 1; return;
                    case 0x0200: // WM_MOUSEMOVE
                        // A remote session can omit WM_LBUTTONUP. The next move
                        // without MK_LBUTTON supplies a reliable released endpoint.
                        if (_gesture.Pressed && (m.WParam & 1) == 0) { ReleasePointer(point); return; }
                        if (_gesture.Pressed) _gesture.Move(point);
                        else UpdateTarget(point, ControlDown());
                        QueueDraw(); return;
                    case 0x0201:
                        if (!_gesture.Locked.HasValue && point != _gesture.Pointer) UpdateTarget(point, ControlDown());
                        _gesture.Press(point);
                        if (_gesture.Pressed)
                        {
                            SetCapture(Handle);
                            if (_hint?.IsEnabled == true) HideHint();
                        }
                        return;
                    case 0x0202:
                        ReleasePointer(point);
                        return;
                    case 0x0215: // WM_CAPTURECHANGED
                        ReleasePointer(_gesture.Pointer);
                        return;
                    case 0x020A:
                        _gesture.Cycle(unchecked((short)((long)m.WParam >> 16)));
                        if (_choices.Count > 1) ApplyWheel();
                        else RequestHierarchy(_gesture.Pointer);
                        QueueDraw(); return;
                    case 0x0101: case 0x0105:
                        if (m.WParam is 0x11 or 0xA2 or 0xA3) { UpdateTarget(_gesture.Pointer, ControlDown()); QueueDraw(); }
                        return;
                    case 0x0100: case 0x0104:
                        if (m.WParam is 0x11 or 0xA2 or 0xA3) { UpdateTarget(_gesture.Pointer, true); QueueDraw(); return; }
                        var key = KeyInterop.KeyFromVirtualKey((int)m.WParam);
                        var mods = HotkeyCapturePolicy.ReadCurrentModifiers();
                        if (HotkeyCapturePolicy.MatchesAny(_settings.CancelCaptureHotkey,
                            _settings.CancelCaptureSecondaryHotkey, key, mods))
                        {
                            if (_gesture.Escape(DateTimeOffset.UtcNow)) _cancel();
                            else ShowHint();
                            return;
                        }
                        if (OverlayLaunchInputPolicy.IsConfirm(OverlayLaunchMode.Capture,
                            _settings.ConfirmCaptureHotkey, _settings.ConfirmCaptureSecondaryHotkey, key, mods))
                        { _gesture.Accept(); return; }
                        break;
                    case 0x0010: _cancel(); return;
                }
            }
            catch { _drawFailed = true; }
        }
        base.WndProc(ref m);
    }

    private void ReleasePointer(Point point)
    {
        if (!_gesture.Pressed) return;
        _gesture.Release(point);
        if (GetCapture() == Handle) ReleaseCapture();
        QueueDraw();
        _released();
    }

    private void ShowHint()
    {
        if (_hint is null)
        {
            _hint = new() { Interval = DoubleEscapePolicy.Window };
            _hint.Tick += (_, _) => HideHint();
        }
        _hint.Stop();
        _hint.Start();
        Draw(force: true);
    }

    private void HideHint()
    {
        _hint?.Stop();
        Draw(force: true);
    }

    private void QueueDraw()
    {
        // Preserve every press and release. Collapse only redundant paints so
        // multiple pointer messages do not each blend a full 4K frame.
        if (_paintQueued || _disposed || Handle == 0) return;
        _paintQueued = PostMessage(Handle, Repaint, 0, 0);
        if (!_paintQueued) Draw();
    }

    private void Draw(bool force = false)
    {
        if (_disposed || Handle == 0) return;
        var rect = _gesture.Visible is { } b
            ? Rectangle.Intersect(_canvas, Rectangle.FromLTRB((int)b.Left, (int)b.Top, (int)Math.Ceiling(b.Right), (int)Math.Ceiling(b.Bottom)))
            : Rectangle.Empty;
        if (!force && _painted == rect) return;
        var dc = GetDC(Handle);
        if (dc == 0) { ValidateRect(Handle, 0); _drawFailed = true; return; }
        var clip = _canvas;
        try
        {
            // On a drag, only the changed rim needs to be transferred again.
            var dirty = _canvas;
            if (!force && _painted is { IsEmpty: false } old && !rect.IsEmpty)
            {
                dirty = Rectangle.Union(old, rect);
                var common = Rectangle.Intersect(old, rect);
                if (common.Width > 4 && common.Height > 4)
                    ExcludeClipRect(dc, common.Left + 2, common.Top + 2, common.Right - 2, common.Bottom - 2);
                IntersectClipRect(dc, dirty.Left, dirty.Top, dirty.Right, dirty.Bottom);
            }
            // On a clipped window, asking AlphaBlend to process invisible pixels
            // can force a large readback. Restrict presentation only. The captured
            // image and the gesture still cover the full virtual desktop.
            if (GetClipBox(dc, out var bounds) > 0)
                clip = Rectangle.Intersect(_canvas, Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
            dirty = Rectangle.Intersect(dirty, clip);
            if (dirty.Width <= 0 || dirty.Height <= 0) return;
            if (!_frame.Draw(dc, dirty)) { _drawFailed = true; return; }
            if (_stockBitmap != 0)
            {
                Shade(0, 0, _canvas.Width, rect.Top);
                Shade(0, rect.Bottom, _canvas.Width, _canvas.Height - rect.Bottom);
                Shade(0, rect.Top, rect.Left, rect.Height);
                Shade(rect.Right, rect.Top, _canvas.Width - rect.Right, rect.Height);
            }
            var edge = new NativeRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
            if (!rect.IsEmpty) FrameRect(dc, ref edge, _brush);
            if (rect.Width > 2 && rect.Height > 2)
            {
                edge = new(rect.Left + 1, rect.Top + 1, rect.Right - 1, rect.Bottom - 1);
                FrameRect(dc, ref edge, _brush);
            }
            if (_hint?.IsEnabled == true)
            {
                using var context = Graphics.FromHdc(dc);
                var label = CaptureLocalization.Text(_settings.InterfaceLanguage, "再按一次 Esc 退出");
                var font = SystemFonts.MessageBoxFont!;
                var size = Forms.TextRenderer.MeasureText(context, label, font);
                var hint = new Rectangle((_canvas.Width - size.Width) / 2 - 12, 28, size.Width + 24, size.Height + 12);
                Forms.TextRenderer.DrawText(context, label, font, hint, Color.White, Color.FromArgb(32, 39, 48),
                    Forms.TextFormatFlags.HorizontalCenter | Forms.TextFormatFlags.VerticalCenter | Forms.TextFormatFlags.SingleLine);
            }
            if (force) GdiFlush();
            _painted = rect;
        }
        finally
        {
            ReleaseDC(Handle, dc);
            ValidateRect(Handle, 0);
        }
        void Shade(int x, int y, int width, int height)
        {
            var part = Rectangle.Intersect(clip, new Rectangle(x, y, width, height));
            if (part.Width > 0 && part.Height > 0)
                AlphaBlend(dc, part.X, part.Y, part.Width, part.Height, _black, 0, 0, 1, 1, 153u << 16);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hint?.Stop();
        _lifetime.Cancel();
        _lifetime.Dispose();
        if (Handle != 0)
        {
            if (GetCapture() == Handle) ReleaseCapture();
            DestroyHandle();
        }
        if (_brush != 0) DeleteObject(_brush);
        if (_stockBitmap != 0) SelectObject(_black, _stockBitmap);
        if (_blackBitmap != 0) DeleteObject(_blackBitmap);
        if (_black != 0) DeleteDC(_black);
        _brush = _black = _stockBitmap = _blackBitmap = 0;
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect(int left, int top, int right, int bottom)
    {
        public int Left = left, Top = top, Right = right, Bottom = bottom;
    }
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, int msg, nint w, nint l);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32.dll")] private static extern bool ValidateRect(nint hwnd, nint rect);
    [DllImport("user32.dll")] private static extern int FrameRect(nint dc, ref NativeRect r, nint brush);
    [DllImport("user32.dll")] private static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll")] private static extern nint LoadCursor(nint instance, nint id);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point pt);
    [DllImport("user32.dll")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool SetWindowPos(nint hwnd,nint after,int x,int y,int w,int h,uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, nint pixels);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint source);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern int GetClipBox(nint dc, out NativeRect bounds);
    [DllImport("gdi32.dll")] private static extern int ExcludeClipRect(nint dc,int l,int t,int r,int b);
    [DllImport("gdi32.dll")] private static extern int IntersectClipRect(nint dc,int l,int t,int r,int b);
    [DllImport("gdi32.dll")] private static extern bool PatBlt(nint dc,int x,int y,int w,int h,uint op);
    [DllImport("msimg32.dll")] private static extern bool AlphaBlend(nint dc,int x,int y,int w,int h,nint src,int sx,int sy,int sw,int sh,uint blend);
}
