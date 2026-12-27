using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

namespace ClipRay.App.LiveTranslation;

// Construct only after source pixels certify that Previous and Current depict
// the same physical object. This authorizes identity, never old wording.
public sealed record LiveTextObjectWitness(InPlaceLayoutItem Previous, InPlaceLayoutItem Current);

internal sealed class LiveTextObjectTracker
{
    private Dictionary<InPlaceLayoutItem, long> _identities = new(ReferenceEqualityComparer.Instance);
    private long _nextIdentity;

    internal long? IdentityOf(InPlaceLayoutItem item) => _identities.TryGetValue(item, out var id) ? id : null;

    internal LiveTextObjectTracker Fork()
    {
        var copy = new LiveTextObjectTracker { _nextIdentity = _nextIdentity };
        foreach (var pair in _identities) copy._identities.Add(pair.Key, pair.Value);
        return copy;
    }

    internal void Commit(IReadOnlyList<InPlaceLayoutItem> items)
    {
        var prior = _identities.Keys.ToArray();
        var matches = Associate(items, prior);
        var retained = new Dictionary<InPlaceLayoutItem, long>(ReferenceEqualityComparer.Instance);
        foreach (var item in items)
            retained[item] = _identities.TryGetValue(item, out var id) ? id
                : matches.TryGetValue(item, out var old) ? _identities[old] : ++_nextIdentity;
        _identities = retained;
    }

    internal void Inherit(InPlaceLayoutItem result, InPlaceLayoutItem? previous)
    {
        _identities[result] = previous is not null && _identities.TryGetValue(previous, out var id)
            ? id : ++_nextIdentity;
    }

    internal static Dictionary<InPlaceLayoutItem, InPlaceLayoutItem> Associate(
        IReadOnlyList<InPlaceLayoutItem> incoming, IReadOnlyList<InPlaceLayoutItem> committed,
        IReadOnlyList<LiveTextObjectWitness>? witnesses = null)
    {
        var result = new Dictionary<InPlaceLayoutItem, InPlaceLayoutItem>(ReferenceEqualityComparer.Instance);
        var used = new HashSet<InPlaceLayoutItem>(ReferenceEqualityComparer.Instance);
        // Conflicting witnesses are rejected rather than arbitrarily picking a repeated label.
        foreach (var item in incoming)
        {
            var proven = (witnesses ?? []).Where(w => ReferenceEquals(w.Current, item)
                && committed.Any(old => ReferenceEquals(old, w.Previous))).ToArray();
            if (proven.Length == 1 && (witnesses ?? []).Count(w => ReferenceEquals(w.Previous, proven[0].Previous)) == 1)
            {
                result[item] = proven[0].Previous;
                used.Add(proven[0].Previous);
            }
        }
        bool Related(InPlaceLayoutItem old, InPlaceLayoutItem next) =>
            old.SourceRegion is { } a && next.SourceRegion is { } b
            && a.Role == b.Role && a.SceneContainer?.Kind == b.SceneContainer?.Kind
            // GapTree row/column indices describe the current detection set,
            // not a physical object. Revealing a row during scrolling can
            // renumber an unchanged cell even at exactly the same pixels.
            // Mutual unique overlap, rather than that generated index, owns
            // the association; distant/repeated objects remain independent.
            && SameFootprint(a.Bounds, b.Bounds);
        var remaining = incoming.Where(item => !result.ContainsKey(item)).ToArray();
        foreach (var item in remaining)
        {
            var related = committed.Where(old => !used.Contains(old) && Related(old, item)).ToArray();
            if (related.Length == 1 && remaining.Count(next => Related(related[0], next)) == 1)
                result[item] = related[0];
        }
        return result;
    }

    private static bool SameFootprint(PixelRect a, PixelRect b)
    {
        if (a.IsEmpty || b.IsEmpty) return false;
        var width = Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left));
        var height = Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top));
        // A majority of both physical footprints must remain; scaling or a
        // neighboring repeated control cannot acquire an identity from text alone.
        return width * height > Math.Max(a.Width * a.Height, b.Width * b.Height) / 2;
    }
}
