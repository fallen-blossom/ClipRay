namespace ClipRay.App.Infrastructure;

internal sealed record HotkeyRegistrationRequest(string Id, string Label, GlobalHotkey Key, Action Action);
internal sealed record HotkeyRegistrationResult(IReadOnlyList<string> Failures, IReadOnlyList<string> Retained)
{
    internal static HotkeyRegistrationResult Empty { get; } = new([], []);
}

// Unchanged bindings survive an unrelated settings save, and a
// rejected replacement keeps its usable old binding when that key is still free.
internal sealed class GlobalHotkeyRegistration(IGlobalHotkeyHost host, IGlobalHotkeyHost? regionHost = null) : IDisposable
{
    private readonly Dictionary<GlobalHotkey, HotkeyRegistrationRequest> _active = [];
    private IGlobalHotkeyHost Owner(string id) =>
        regionHost is not null && (id is "region.primary" or "region.secondary") ? regionHost : host;

    internal bool IsRegistered(string id, GlobalHotkey gesture) =>
        _active.TryGetValue(gesture, out var request) && request.Id == id;

    internal IEnumerable<GlobalHotkey> ActiveFor(string id)
    {
        foreach (var (gesture, request) in _active)
            if (request.Id == id + ".primary" || request.Id == id + ".secondary") yield return gesture;
    }

    internal HotkeyRegistrationResult Apply(IReadOnlyList<HotkeyRegistrationRequest> desired)
    {
        var failures = new List<string>();
        foreach (var old in _active.Values.ToArray())
        {
            if (!desired.Any(d => d.Id == old.Id) || desired.Any(d => d.Key == old.Key && d.Id != old.Id))
                Remove(old, failures);
        }
        foreach (var request in desired)
        {
            if (_active.TryGetValue(request.Key, out var active))
            {
                if (active.Id != request.Id) failures.Add(request.Key.ToString());
                continue;
            }
            if (!Owner(request.Id).TryRegister(request.Key, request.Action))
            { failures.Add(request.Key.ToString()); continue; }
            _active.Add(request.Key, request);
            foreach (var old in _active.Values.Where(a => a.Id == request.Id && a.Key != request.Key).ToArray())
                Remove(old, failures);
        }
        var retained = _active.Values.Where(a => desired.Any(d => d.Id == a.Id && d.Key != a.Key))
            .Select(a => a.Key.ToString()).ToArray();
        return new(failures, retained);
    }
    private void Remove(HotkeyRegistrationRequest old, List<string> failures)
    {
        if (Owner(old.Id).TryUnregister(old.Key)) _active.Remove(old.Key);
        else failures.Add(old.Key.ToString());
    }
    public void Dispose()
    {
        try { regionHost?.Dispose(); }
        finally { host.Dispose(); _active.Clear(); }
    }
}
