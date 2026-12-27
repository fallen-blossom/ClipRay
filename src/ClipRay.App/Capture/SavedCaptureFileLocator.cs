using System.IO;
using System.Runtime.InteropServices;
using System.Diagnostics;

namespace ClipRay.App.Capture;

internal enum SavedCaptureLocationResult { Selected, FileUnavailable, ShellUnavailable, SelectionUnconfirmed, Superseded }

/// <summary>Selects a saved local file without executing it or composing a shell command.</summary>
internal static class SavedCaptureFileLocator
{
    private static long _currentRequest;

    // A slow Explorer window must neither block the dispatcher nor reselect an earlier file.
    internal static async Task<SavedCaptureLocationResult> LocateAsync(string path, SavedMediaFileStamp? expected,
        CancellationToken cancellationToken = default)
    {
        var request = Interlocked.Increment(ref _currentRequest);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = lifetime.Token;
        bool Current() => !token.IsCancellationRequested && request == Interlocked.Read(ref _currentRequest);
        try
        {
            var result = await Task.Run(() => TrySelect(path, expected: expected, current: Current), token)
                .WaitAsync(TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
            return Current() ? result : SavedCaptureLocationResult.Superseded;
        }
        catch (TimeoutException)
        {
            lifetime.Cancel();
            return SavedCaptureLocationResult.SelectionUnconfirmed;
        }
        catch (OperationCanceledException) { return SavedCaptureLocationResult.Superseded; }
    }

    internal static SavedCaptureLocationResult TrySelect(string path, Func<string, bool>? select = null,
        Func<string, bool, Func<bool>, ExplorerSelection>? observe = null,
        SavedMediaFileStamp? expected = null, Func<bool>? current = null, Action<int>? wait = null)
    {
        if (!SavedMediaFile.TryGetStamp(path, out var original) || (expected.HasValue && original != expected.Value))
            return SavedCaptureLocationResult.FileUnavailable;
        current ??= static () => true;
        wait ??= Thread.Sleep;
        var fullPath = Path.GetFullPath(path);
        bool SameFile() => SavedMediaFile.TryGetStamp(fullPath, out var stamp) && stamp == original;
        try
        {
            if (!current()) return SavedCaptureLocationResult.Superseded;
            if (!(select ?? SelectInWindowsShell)(fullPath))
                return SavedCaptureLocationResult.ShellUnavailable;

            // S_OK acknowledges dispatch. Explorer can still be loading a previously open
            // folder. Only the foreground view of THIS folder may be corrected, once.
            var repairSent = false;
            var seenTarget = false;
            var selectedLastTime = false;
            var watch = Stopwatch.StartNew();
            observe ??= ExplorerFileSelection.Observe;
            for (var attempt = 0; attempt < 14 && watch.Elapsed < TimeSpan.FromSeconds(3); attempt++)
            {
                if (attempt > 0) wait(Math.Min(220, 40 * attempt));
                if (!current()) return SavedCaptureLocationResult.Superseded;
                if (!SameFile()) return SavedCaptureLocationResult.FileUnavailable;
                var state = observe(fullPath, !repairSent && attempt >= 2, () => current() && SameFile());
                if (!current()) return SavedCaptureLocationResult.Superseded;
                // A shell refresh can drop the initial highlight. Verify it again
                // after the folder has had time to populate, including after repair.
                if (state == ExplorerSelection.Selected && selectedLastTime && attempt >= 2)
                    return SameFile() ? SavedCaptureLocationResult.Selected : SavedCaptureLocationResult.FileUnavailable;
                selectedLastTime = state == ExplorerSelection.Selected;
                if (state == ExplorerSelection.Repaired) repairSent = true;
                if (state == ExplorerSelection.NotTarget && seenTarget) break;
                seenTarget |= state != ExplorerSelection.NotTarget;
            }
            return SavedCaptureLocationResult.SelectionUnconfirmed;
        }
        catch { return SavedCaptureLocationResult.ShellUnavailable; }
    }

    private static bool SelectInWindowsShell(string fullPath)
    {
        // Task.Run workers are MTA. Balance a successful initialization, including S_FALSE;
        // an already initialized STA can also use the Shell APIs without being reinitialized.
        var initialized = CoInitializeEx(IntPtr.Zero, 0);
        if (initialized < 0 && initialized != unchecked((int)0x80010106)) return false;
        IntPtr item = IntPtr.Zero;
        try
        {
            if (SHParseDisplayName(fullPath, IntPtr.Zero, out item, 0, out _) < 0 || item == IntPtr.Zero)
                return false;
            // cidl=0 accepts an absolute file PIDL and selects it in its parent folder.
            return SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0) == 0;
        }
        finally
        {
            if (item != IntPtr.Zero) Marshal.FreeCoTaskMem(item);
            if (initialized >= 0) CoUninitialize();
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr item, uint attributesIn, out uint attributesOut);
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(IntPtr item, uint count, IntPtr children, uint flags);
}
