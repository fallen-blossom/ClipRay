using ClipRay.App.Infrastructure;

namespace ClipRay.App.Settings;

public static class HotkeyBindingPolicy
{
    public static IReadOnlyList<GlobalHotkey> Active(GlobalHotkey primary, GlobalHotkey? secondary)
    {
        ArgumentNullException.ThrowIfNull(primary);
        return secondary is null ? [primary] : [primary, secondary];
    }

    public static string FormatForDisplay(GlobalHotkey primary, GlobalHotkey? secondary) =>
        FormatForDisplay(Active(primary, secondary), "zh-CN");

    internal static string FormatForDisplay(IEnumerable<GlobalHotkey> active, string language) =>
        string.Join(AppInterfaceLanguage.Text(language, " 或 ", " or "), active.Select(HotkeyDisplayFormatter.Format));
}
