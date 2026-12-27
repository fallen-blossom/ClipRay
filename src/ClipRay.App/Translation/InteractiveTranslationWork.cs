using System.Runtime.InteropServices;

namespace ClipRay.App.Translation;

// Screenshot windows can be non-activating. Windows may then treat an explicit
// user request as background work on a hybrid CPU. Ask for interactive QoS only
// while doing the local work, including ONNX's own worker threads. This touches
// only the calling process, never its priority class, affinity or power plan.
internal sealed class InteractiveTranslationWork(
    Func<InteractiveTranslationWork.PowerState?> read,
    Func<InteractiveTranslationWork.PowerState, bool> write)
{
    internal static InteractiveTranslationWork Current { get; } = new(ReadCurrent, WriteCurrent);

    internal readonly record struct PowerState(uint Control, uint State);
    private const uint ExecutionSpeed = 1;
    private readonly object _gate = new();
    private int _owners;
    private PowerState _initial;

    internal IDisposable? Enter()
    {
        lock (_gate)
        {
            if (_owners == 0)
            {
                // Respect explicit efficiency or performance settings, including
                // a user changing Efficiency Mode through Task Manager.
                if (read() is not { } before || (before.Control & ExecutionSpeed) != 0
                    || !write(new(before.Control | ExecutionSpeed, before.State & ~ExecutionSpeed))) return null;
                _initial = before;
            }
            _owners++;
            return new Lease(this);
        }
    }

    // Scope the one-step boost to synchronous work, never an await. The caller
    // and each parallel reader restore their own thread before returning it to
    // the pool. Leave custom priorities and explicit efficiency settings alone.
    internal ThreadSlice EnterCompute()
    {
        if (Volatile.Read(ref _owners) == 0 || Environment.ProcessorCount < 8) return default;
        return new ThreadSlice(Thread.CurrentThread);
    }

    internal readonly ref struct ThreadSlice
    {
        private readonly Thread? _thread;

        internal ThreadSlice(Thread thread)
        {
            try
            {
                if (thread.Priority != ThreadPriority.Normal) return;
                thread.Priority = ThreadPriority.AboveNormal;
                _thread = thread;
            }
            catch (ThreadStateException) { }
            catch (System.Security.SecurityException) { }
        }

        public void Dispose()
        {
            if (_thread?.Priority == ThreadPriority.AboveNormal)
                _thread.Priority = ThreadPriority.Normal;
        }
    }

    private void Exit()
    {
        lock (_gate)
        {
            if (--_owners != 0) return;
            if (read() is not { } current)
            {
                write(_initial);
                return;
            }
            if ((current.Control & ExecutionSpeed) == 0 || (current.State & ExecutionSpeed) != 0) return;
            // Only undo our bit. Timer resolution and unrelated changes are
            // independently owned. A failed hint must not fail translation.
            write(new(current.Control & ~ExecutionSpeed,
                (current.State & ~ExecutionSpeed) | (_initial.State & ExecutionSpeed)));
        }
    }

    private sealed class Lease(InteractiveTranslationWork owner) : IDisposable
    {
        private InteractiveTranslationWork? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Exit();
    }

    private const int ProcessPowerThrottling = 4;
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeState
    {
        internal uint Version, ControlMask, StateMask;
    }

    private static PowerState? ReadCurrent()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299)) return null;
        var value = new NativeState { Version = 1 };
        return GetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref value, Marshal.SizeOf<NativeState>())
            && value.Version == 1 ? new(value.ControlMask, value.StateMask) : null;
    }

    private static bool WriteCurrent(PowerState state)
    {
        var value = new NativeState { Version = 1, ControlMask = state.Control, StateMask = state.State };
        return SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref value, Marshal.SizeOf<NativeState>());
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessInformation(nint process, int kind, ref NativeState state, int size);

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessInformation(nint process, int kind, ref NativeState state, int size);
}
