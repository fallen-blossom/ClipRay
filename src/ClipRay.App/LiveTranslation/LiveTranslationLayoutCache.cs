using System.Drawing;
using System.Text.RegularExpressions;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

namespace ClipRay.App.LiveTranslation;

// This is the committed render snapshot, not another translation authority.
// A candidate may borrow a measured font or an exactly witnessed anchor, but
// its wording, alignments and target style runs always advance together.
public sealed class LiveTranslationLayoutCache
{
    private readonly List<InPlaceLayoutItem> _items = [];
    private LiveTextObjectTracker _objects = new();

    internal long? ObjectId(InPlaceLayoutItem item) => _objects.IdentityOf(item);

    internal LiveTranslationLayoutCache Fork()
    {
        var copy = new LiveTranslationLayoutCache();
        copy.Commit(_items);
        copy._objects = _objects.Fork();
        return copy;
    }

    // Commit AFTER witness refresh/quarantine: those are the actual items that
    // will be displayed. Never leave the pre-validation candidate in the cache.
    internal void Commit(IReadOnlyList<InPlaceLayoutItem> items)
    {
        var committed = items.ToArray();
        _items.Clear();
        _items.AddRange(committed);
        _objects.Commit(committed);
    }

    internal void CommitMapped(IReadOnlyList<LiveTextObjectWitness> verifiedObjects)
    {
        var valid = verifiedObjects.GroupBy(witness => witness.Previous, ReferenceEqualityComparer.Instance)
            .Where(group => group.Count() == 1).Select(group => group.Single())
            .Where(witness => verifiedObjects.Count(other => ReferenceEquals(other.Current, witness.Current)) == 1)
            .ToArray();
        foreach (var witness in valid) _objects.Inherit(witness.Current, witness.Previous);
        Commit(valid.Select(witness => witness.Current).ToArray());
    }

    public LiveTranslationFrame Update(LiveTranslationFrame candidate, IReadOnlyList<Rectangle> windows,
        IReadOnlyList<InPlaceLayoutItem>? verifiedUnchangedItems = null,
        IReadOnlyList<LiveTextObjectWitness>? verifiedObjects = null)
    {
        // Ask the one composer to apply committed typography to a changed or
        // newly exposed member. The cache itself never fits or measures text.
        candidate = candidate with { LayoutItems = ParagraphComposer.InheritTypography(candidate.LayoutItems, _items) };
        var matches = LiveTextObjectTracker.Associate(candidate.LayoutItems, _items, verifiedObjects);
        var verifiedMatches = LiveTextObjectTracker.Associate(candidate.LayoutItems, verifiedUnchangedItems ?? []);
        var layouts = candidate.LayoutItems.Select(item =>
        {
            if (item.SourceRegion is null) return item;
            if (verifiedMatches.TryGetValue(item, out var anchored)
                && SameRenderContent(anchored, item)
                && (anchored.Bounds != item.Bounds || anchored.PatchBounds != item.PatchBounds
                    || anchored.SourceRegion!.Bounds != item.SourceRegion.Bounds || SameRepair(anchored, item))
                && (anchored.TextLayout?.RenderPlan is not null && item.TextLayout?.RenderPlan is not null
                    || SameTypographyMeasurement(anchored, item)))
                // Exact source/display union pixels certify THIS anchor. Small
                // detector-box noise must not move its backing and typography
                // independently. New wording and real typography changes still
                // advance; detector padding and baseline noise do not reflow a
                // complete footprint whose source pixels are exactly unchanged.
                return anchored;

            if (!matches.TryGetValue(item, out var prior)
                || SourceText(prior) != SourceText(item)
                || !SameTypographyMeasurement(prior, item)
                || prior.TextLayout is not { ShouldRender: true } previous
                || item.TextLayout is not { ShouldRender: true } current
                || item.SourceStyle is not { } style)
                return item;

            // Cache never measures text. Only identical committed content and
            // an equal-sized placement may reuse a frozen drawing; translation,
            // emphasis, source zoom and available-space changes use the composer.
            if (SameRenderContent(prior, item) && prior.Bounds.Width == item.Bounds.Width
                && prior.Bounds.Height == item.Bounds.Height)
            {
                if (previous.RenderPlan is { } plan && current.RenderPlan is not null)
                    return item with { TextLayout = previous with { RenderPlan = plan with
                    { SourceAnchor = item.SourceRegion.Bounds, AvailableRegion = item.Bounds } } };
                // The legacy renderer consumes the layout directly. Its fitted
                // font is just as reusable for the same text and available area.
                if (previous.RenderPlan is null && current.RenderPlan is null)
                    return item with { TextLayout = previous };
            }
            return item;
        }).ToArray();

        _items.RemoveAll(item => windows.Any(window => Intersects(window, item.RenderBounds)));
        var visible = layouts.Where(item => item.TextLayout is null
            || item.TextLayout.ShouldRender
                && item.TextLayout.FontSizePixels >= TranslationTextLayoutPolicy.MinimumReadableFontSizePixels).ToArray();
        foreach (var item in visible)
        {
            var index = Array.FindIndex(layouts, layout => ReferenceEquals(layout, item));
            var incoming = candidate.LayoutItems[index];
            _objects.Inherit(item, matches.GetValueOrDefault(incoming));
            _items.RemoveAll(old => old.SourceRegion?.Bounds == item.SourceRegion?.Bounds
                && old.Bounds == item.Bounds && SourceText(old) == SourceText(item));
            _items.Add(item);
        }
        _objects.Commit(_items);
        return candidate with
        {
            LayoutItems = visible,
            Status = visible.Length < layouts.Length ? "translation-partial" : candidate.Status,
            ErrorCategory = visible.Length < layouts.Length ? "stable-font-does-not-fit" : candidate.ErrorCategory,
        };
    }

    private static bool SameRenderContent(InPlaceLayoutItem first, InPlaceLayoutItem second)
    {
        static bool Style(SourceVisualStyle? a, SourceVisualStyle? b) => a is null || b is null ? a == b
            : a.ForegroundColor == b.ForegroundColor && a.FontCategory == b.FontCategory
                && a.FontWeight == b.FontWeight && a.Alignment == b.Alignment
                && a.IsItalic == b.IsItalic && a.RotationDegrees == b.RotationDegrees;
        var a = first.SourceRegion?.SourceStyleSpans ?? [];
        var b = second.SourceRegion?.SourceStyleSpans ?? [];
        return SourceText(first) == SourceText(second) && first.Text == second.Text && first.ForegroundColor == second.ForegroundColor
            && first.UnresolvedSourceStyleSpanCount == second.UnresolvedSourceStyleSpanCount
            && Style(first.SourceStyle, second.SourceStyle) && a.Count == b.Count
            && a.Zip(b).All(pair => pair.First.Start == pair.Second.Start
                && pair.First.Length == pair.Second.Length && pair.First.Text == pair.Second.Text
                && Style(pair.First.Style, pair.Second.Style))
            && first.TextAlignments.SequenceEqual(second.TextAlignments)
            && (first.TextLayout?.StyleRuns ?? []).SequenceEqual(second.TextLayout?.StyleRuns ?? []);
    }

    private static bool SameRepair(InPlaceLayoutItem first, InPlaceLayoutItem second) =>
        first.BackgroundMode == second.BackgroundMode && first.BackgroundColor == second.BackgroundColor
        && (first.MaskedPatchPng ?? []).AsSpan().SequenceEqual(second.MaskedPatchPng ?? [])
        && (first.BackgroundPatchPng ?? []).AsSpan().SequenceEqual(second.BackgroundPatchPng ?? []);

    private static bool SameTypographyMeasurement(InPlaceLayoutItem first, InPlaceLayoutItem second)
    {
        if (first.TextLayout is not { ShouldRender: true } oldLayout
            || second.TextLayout is not { ShouldRender: true } nextLayout
            || oldLayout.FontFamilyName != nextLayout.FontFamilyName
            || oldLayout.FontWeight != nextLayout.FontWeight || oldLayout.FontCategory != nextLayout.FontCategory
            || oldLayout.IsItalic != nextLayout.IsItalic || oldLayout.Alignment != nextLayout.Alignment
            || oldLayout.RotationDegrees != nextLayout.RotationDegrees)
            return false;
        if (first.SourceStyle is not { } a || second.SourceStyle is not { } b)
            return first.SourceStyle == second.SourceStyle && oldLayout == nextLayout;
        if (a.FontCategory != b.FontCategory || a.FontWeight != b.FontWeight
            || a.Alignment != b.Alignment || a.IsItalic != b.IsItalic || a.RotationDegrees != b.RotationDegrees
            || a.Confidence == VisualStyleConfidence.Low || b.Confidence == VisualStyleConfidence.Low
            || a.EstimatedFontSizePixels is not > 0 || b.EstimatedFontSizePixels is not > 0
            || a.GlyphHeightPixels <= 0 || b.GlyphHeightPixels <= 0)
            return false;
        var firstSize = a.EstimatedFontSizePixels.Value;
        var secondSize = b.EstimatedFontSizePixels.Value;
        if (!double.IsFinite(firstSize + secondSize + a.GlyphHeightPixels + b.GlyphHeightPixels)) return false;
        var resolution = Math.Max(firstSize / a.GlyphHeightPixels, secondSize / b.GlyphHeightPixels);
        static bool Near(double? first, double? second, double tolerance) =>
            first is { } x && second is { } y ? double.IsFinite(x + y) && Math.Abs(x - y) <= tolerance
                : first == second;
        return Near(a.BaselineOffsetPixels, b.BaselineOffsetPixels, resolution)
            && Near(oldLayout.BaselineOffsetPixels, nextLayout.BaselineOffsetPixels, resolution)
            && Math.Abs(firstSize - secondSize) <= resolution
            && Math.Abs(oldLayout.FontSizePixels - nextLayout.FontSizePixels) <= resolution
            && Math.Abs(oldLayout.LineHeightPixels - nextLayout.LineHeightPixels) <= resolution;
    }

    private static bool Intersects(Rectangle window, PixelRect bounds) =>
        window.Left < bounds.Right && window.Right > bounds.Left
        && window.Top < bounds.Bottom && window.Bottom > bounds.Top;
    private static string SourceText(InPlaceLayoutItem item) =>
        Regex.Replace(item.SourceRegion?.SourceText ?? item.SourceBlock.Text, @"\s+", " ").Trim();
}
