using System.Windows.Threading;

namespace ClipRay.App.Infrastructure;

/// <summary>Only the two region shortcuts live here. Ordinary hotkeys still run on the UI dispatcher.</summary>
internal sealed class RegionHotkeyHost : IGlobalHotkeyHost
{
    private readonly Dispatcher _dispatcher;
    private readonly IGlobalHotkeyHost _host;
    private int _disposed;
    internal Dispatcher OwnerDispatcher => _dispatcher;

    internal RegionHotkeyHost(Func<IGlobalHotkeyHost>? create = null)
    {
        var ready = new TaskCompletionSource<(Dispatcher, IGlobalHotkeyHost)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var owner = (create ?? (() => new HotkeyHost()))();
                ready.SetResult((dispatcher, owner));
                Dispatcher.Run();
            }
            catch (Exception error) { ready.TrySetException(error); }
        })
        {
            Name = "ClipRay region capture", IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        (_dispatcher, _host) = ready.Task.GetAwaiter().GetResult();
    }

    public bool TryRegister(GlobalHotkey hotkey, Action action) =>
        _dispatcher.Invoke(() => _host.TryRegister(hotkey, action));

    public bool TryUnregister(GlobalHotkey hotkey) =>
        _dispatcher.Invoke(() => _host.TryUnregister(hotkey));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0 || _dispatcher.HasShutdownStarted) return;
        // Unregister on the owning thread before another settings edit can bind
        // those keys again. No work on this thread waits on the UI dispatcher.
        _dispatcher.Invoke(() =>
        {
            _host.Dispose();
            _dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        });
    }
}
