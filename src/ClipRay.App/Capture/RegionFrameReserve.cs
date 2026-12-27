using System.Drawing;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace ClipRay.App.Capture;

/// <summary>One unused, black, single-use surface. Owned entirely by the shortcut thread.</summary>
internal sealed class RegionFrameReserve
{
    private readonly Dispatcher _owner;
    private readonly Func<Rectangle> _bounds;
    private RegionFrameBuffer? _blank;
    private int _queued;

    internal RegionFrameReserve(Dispatcher owner, Func<Rectangle>? bounds = null)
    {
        _owner = owner;
        _bounds = bounds ?? (() => Forms.SystemInformation.VirtualScreen);
        _owner.ShutdownStarted += (_, _) => { _blank?.Dispose(); _blank = null; };
        Prepare();
    }

    internal bool ListenerRunning => !_owner.HasShutdownStarted && !_owner.HasShutdownFinished;
    internal bool HasBlank => Volatile.Read(ref _blank) is not null;

    internal void Prepare()
    {
        if (_owner.HasShutdownStarted || Interlocked.Exchange(ref _queued, 1) != 0) return;
        _owner.BeginInvoke(DispatcherPriority.SystemIdle, new Action(() =>
        {
            Volatile.Write(ref _queued, 0);
            if (_blank is not null || _owner.HasShutdownStarted) return;
            try
            {
                var bounds = _bounds();
                // Limit optional idle storage to 64 MiB. Larger desktops still
                // capture in full on demand, as do low-resource configurations.
                if ((long)bounds.Width * bounds.Height <= 16 * 1024 * 1024)
                    Volatile.Write(ref _blank, RegionFrameBuffer.PrepareBlank(bounds));
            }
            catch (Exception) { /* Optional. The normal capture allocates on demand. */ }
        }));
    }

    internal RegionFrameBuffer? Take()
    {
        _owner.VerifyAccess();
        return Interlocked.Exchange(ref _blank, null);
    }
}
