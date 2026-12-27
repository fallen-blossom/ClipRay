using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ClipRay.App.Capture;

internal enum ExplorerSelection { NotTarget, Loading, Repaired, Selected }

/// <summary>Only inspect matching folders hosted by the foreground Explorer window.</summary>
internal static class ExplorerFileSelection
{
    // SVSI_SELECT | SVSI_DESELECTOTHERS | SVSI_ENSUREVISIBLE | SVSI_FOCUSED
    internal const int SelectVisible = 0x1 | 0x4 | 0x8 | 0x10;

    internal static ExplorerSelection Observe(string path, bool repair, Func<bool> current)
    {
        var active = GetForegroundWindow();
        var windowClass = new StringBuilder(64);
        if (active == 0 || GetClassName(active, windowClass, windowClass.Capacity) <= 0
            || windowClass.ToString() is not ("CabinetWClass" or "ExploreWClass"))
            return ExplorerSelection.NotTarget;
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
            dynamic windows = shell.Windows();
            int count = windows.Count;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    dynamic browser = windows.Item(i);
                    if ((nint)Convert.ToInt64((object)browser.HWND) != active) continue;
                    var state = Inspect((object)browser.Document, path, repair,
                        () => current() && GetForegroundWindow() == active);
                    if (state != ExplorerSelection.NotTarget) return state;
                }
                catch { /* A Shell window may close during enumeration. */ }
            }
        }
        catch { /* COM registration may be incomplete while Explorer is starting. */ }
        return ExplorerSelection.NotTarget;
    }

    internal static ExplorerSelection Inspect(object document, string path, bool repair, Func<bool> current)
    {
        dynamic view = document;
        dynamic folder = view.Folder;
        var parent = Path.GetDirectoryName(path);
        if (!SamePath(folder.Self.Path, parent)) return ExplorerSelection.NotTarget;
        dynamic selected = view.SelectedItems();
        if ((int)selected.Count == 1 && SamePath(selected.Item(0).Path, path) && current())
            return ExplorerSelection.Selected;
        if (!repair) return ExplorerSelection.Loading;

        dynamic target = folder.ParseName(Path.GetFileName(path));
        if (target is null || !SamePath(target.Path, path) || !SamePath(view.Folder.Self.Path, parent) || !current())
            return ExplorerSelection.Loading;
        view.SelectItem(target, SelectVisible);
        return ExplorerSelection.Repaired;
    }

    private static bool SamePath(string? actual, string? expected) =>
        !string.IsNullOrEmpty(actual) && !string.IsNullOrEmpty(expected)
        && string.Equals(Path.TrimEndingDirectorySeparator(actual), expected, StringComparison.OrdinalIgnoreCase);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint handle, StringBuilder name, int maxCount);
}
