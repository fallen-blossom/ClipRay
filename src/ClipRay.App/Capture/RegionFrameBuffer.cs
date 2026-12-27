using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Forms = System.Windows.Forms;

namespace ClipRay.App.Capture;

/// <summary>A single on-demand desktop copy. Presentation and editor read the same HBITMAP.</summary>
internal sealed class RegionFrameBuffer : IDisposable
{
    private const int SrcCopy = 0x00CC0020;
    private readonly DibHandle _bitmap;
    private readonly nint _pixels;
    private nint _memory;
    private nint _original;
    private bool _captured;
    internal bool WasPrepared { get; private set; }
    internal Rectangle Bounds { get; }

    internal static RegionFrameBuffer FreezeDesktop(RegionFrameBuffer? prepared = null)
    {
        // Recheck the virtual desktop at key time. Hotplug or a DPI change
        // must never reuse a blank with an obsolete size or origin.
        var bounds = Forms.SystemInformation.VirtualScreen;
        var dc = GetDC(0);
        if (dc == 0) { prepared?.Dispose(); throw new Win32Exception(); }
        try { return Capture(dc, bounds, bounds.Location, prepared); }
        finally { ReleaseDC(0, dc); }
    }

    internal static RegionFrameBuffer FromSource(nint source, Rectangle bounds, RegionFrameBuffer? prepared = null)
        => Capture(source, bounds, Point.Empty, prepared);

    internal static RegionFrameBuffer PrepareBlank(Rectangle bounds) => new(bounds, prime: true);

    private static RegionFrameBuffer Capture(nint source, Rectangle bounds, Point origin, RegionFrameBuffer? prepared)
    {
        if (prepared is not null && (prepared.Bounds != bounds || prepared._memory == 0))
        {
            prepared.Dispose();
            prepared = null;
        }
        var buffer = prepared ?? new RegionFrameBuffer(bounds, prime: false);
        if (buffer._captured) throw new InvalidOperationException("A frozen frame cannot be overwritten.");
        try
        {
            if (source == 0 || !BitBlt(buffer._memory, 0, 0, bounds.Width, bounds.Height, source, origin.X, origin.Y, SrcCopy)
                || !GdiFlush()) throw new Win32Exception();
            // Immutable from here. GDI has finished writing before GDI+ can read it.
            buffer._captured = true;
            buffer.WasPrepared = prepared is not null;
            return buffer;
        }
        catch { buffer.Dispose(); throw; }
    }

    private RegionFrameBuffer(Rectangle bounds, bool prime)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) throw new ArgumentException("Invalid capture surface.");
        Bounds = bounds;
        try
        {
            _memory = CreateCompatibleDC(0);
            if (_memory == 0) throw new Win32Exception();
            var info = new BitmapHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = bounds.Width, Height = -bounds.Height,
                Planes = 1, Bits = 32,
            };
            _bitmap = CreateDIBSection(_memory, ref info, 0, out _pixels, 0, 0);
            if (_bitmap.IsInvalid || _pixels == 0) throw new Win32Exception();
            _original = SelectObject(_memory, _bitmap.DangerousGetHandle());
            if (_original == 0) throw new Win32Exception();
            // Commit blank pages while idle. No desktop DC, capture or prior
            // screenshot is involved. An occupied frame never goes back in reserve.
            if (prime && (!PatBlt(_memory, 0, 0, bounds.Width, bounds.Height, 0x00000042) || !GdiFlush()))
                throw new Win32Exception();
        }
        catch { Dispose(); throw; }
    }

    internal bool Draw(nint dc, Rectangle clip)
    {
        ObjectDisposedException.ThrowIf(_memory == 0, this);
        if (!_captured) throw new InvalidOperationException("The frame is still blank.");
        return BitBlt(dc, clip.X, clip.Y, clip.Width, clip.Height, _memory, clip.X, clip.Y, SrcCopy);
    }

    internal CapturedFrame ReadFrame()
    {
        ObjectDisposedException.ThrowIf(_memory == 0, this);
        if (!_captured) throw new InvalidOperationException("The frame is still blank.");
        var lease = new PixelLease(_bitmap);
        try
        {
            // The unused fourth byte from a screen DC is not an alpha channel.
            var view = new Bitmap(Bounds.Width, Bounds.Height, checked(Bounds.Width * 4), PixelFormat.Format32bppRgb, _pixels);
            return new(view, Bounds) { PixelOwner = lease };
        }
        catch { lease.Dispose(); throw; }
    }

    private sealed class DibHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public DibHandle() : base(true) { }
        protected override bool ReleaseHandle() => DeleteObject(handle);
    }

    private sealed class PixelLease : IDisposable
    {
        private DibHandle? _owner;
        internal PixelLease(DibHandle owner)
        {
            bool taken = false;
            owner.DangerousAddRef(ref taken);
            if (taken) _owner = owner;
        }
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.DangerousRelease();
    }

    public void Dispose()
    {
        if (_memory != 0)
        {
            if (_original != 0) SelectObject(_memory, _original);
            DeleteDC(_memory);
            _memory = 0;
        }
        _bitmap?.Dispose();
        _original = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        internal uint Size;
        internal int Width, Height;
        internal ushort Planes, Bits;
        internal uint Compression, ImageSize;
        internal int XPels, YPels;
        internal uint Used, Important;
    }

    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern DibHandle CreateDIBSection(nint dc, ref BitmapHeader info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool BitBlt(nint dest, int x, int y, int width, int height, nint src, int sx, int sy, int op);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool PatBlt(nint dc, int x, int y, int width, int height, uint op);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
