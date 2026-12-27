using System.Drawing;
using ClipRay.App.Translation;

namespace ClipRay.App.LiveTranslation;

internal enum LiveTranslationViewportCommitState
{
    Ready,
    Stale,
}

internal sealed record LiveTranslationViewportCommit(
    LiveTranslationViewportCommitState State,
    LiveTranslationRegionWitness Witness,
    LiveTranslationViewportResultState ResultState,
    LiveTranslationViewportMetrics Metrics,
    IReadOnlyList<LiveTranslationLayoutQuarantine> Quarantined)
{
    internal LiveTranslationReadingWitness ReadingWitness { get; init; }=LiveTranslationReadingWitness.Empty;
}

public sealed record LiveTranslationLayoutQuarantine(
    string? RegionId, string Reason, double X, double Y,
    double Width, double Height, double? FontSizePixels);

internal static class LiveTranslationViewportCommitPolicy
{
    internal static bool IsFullViewport(IReadOnlyList<Rectangle> windows, int width, int height) =>
        windows.Count == 1 && windows[0] == new Rectangle(0, 0, width, height);

    internal static LiveTranslationViewportCommit Commit(
        LiveTranslationPixelSnapshot source,
        LiveTranslationPixelSnapshot current,
        IReadOnlyList<VisualTextRegion> sourceRegions,
        LiveTranslationRegionWitness candidate,
        LiveTranslationFrame frame,
        Func<InPlaceLayoutItem, bool>? sameSourceText = null,
        LiveTranslationSemanticEvidence? latestEvidence = null)
    {
        var expected = frame.ExpectedLayoutCount > 0 ? frame.ExpectedLayoutCount : candidate.Count;
        // Pixel-change shape can also come from segmented video. Inspect the
        // region witnesses before treating it as a whole-viewport replacement.
        // These entries certify their own source/render pixels independently.
        var witness = candidate.RetainForViewportCommit(current, sameSourceText, sourceRegions, latestEvidence);
        var readingWitness=LiveTranslationReadingWitness.Create(source,
            frame.ReadingCandidates.Count>0 ? frame.ReadingCandidates : frame.ReadingItems)
            .RetainUnchanged(current, latestEvidence);
        if (witness.Count == 0 && readingWitness.Count == 0
            && (latestEvidence is not null && sourceRegions.Any(latestEvidence.Contradicts)
                || LiveTranslationChangePlanner.Analyze(source, current, sourceRegions).IsViewportReplacement
                    && latestEvidence?.SameSourceStableGeometry(sourceRegions, source, current) != true))
            return new(LiveTranslationViewportCommitState.Stale, LiveTranslationRegionWitness.Empty,
                LiveTranslationViewportResultState.Stale,
                new(expected, candidate.Count, 0, frame.RejectedLayoutCount), []);
        var items = witness.Items;
        var rejected = new Dictionary<InPlaceLayoutItem, string>(ReferenceEqualityComparer.Instance);
        foreach (var item in items)
        {
            if (item.TextLayout is { ShouldRender: false }
                || item.TextLayout is { FontSizePixels: < TranslationTextLayoutPolicy.MinimumReadableFontSizePixels })
                rejected[item] = "unreadable-text";
            else if (item.Bounds.IsEmpty || item.PatchBounds.IsEmpty
                || !double.IsFinite(item.RenderBounds.Left + item.RenderBounds.Top
                    + item.RenderBounds.Right + item.RenderBounds.Bottom)
                || item.RenderBounds.Left < 0 || item.RenderBounds.Top < 0
                || item.RenderBounds.Right > current.Width || item.RenderBounds.Bottom > current.Height)
                rejected[item] = "out-of-bounds";
        }
        for (var first = 0; first < items.Count; first++)
        for (var second = first + 1; second < items.Count; second++)
            if (HasMaterialOverlap(items[first].RenderBounds, items[second].RenderBounds)
                && !IsOnlyAdjacentParagraphMarginOverlap(items[first], items[second]))
            {
                rejected.TryAdd(items[first], "material-overlap");
                rejected.TryAdd(items[second], "material-overlap");
            }
        var quarantined = items.Where(rejected.ContainsKey).Select(item =>
            new LiveTranslationLayoutQuarantine(item.SourceRegion?.Id,
                rejected[item], item.RenderBounds.X, item.RenderBounds.Y,
                item.RenderBounds.Width, item.RenderBounds.Height, item.TextLayout?.FontSizePixels)).ToArray();
        witness = witness.RetainItems(item => !rejected.ContainsKey(item));
        var measuredFrame = frame with { RejectedLayoutCount = frame.RejectedLayoutCount + quarantined.Length };
        var metrics = Measure(source, measuredFrame, candidate.Count, witness.Items);
        readingWitness=readingWitness.WithoutDisplayed(witness.Items);
        var resultState = LiveTranslationViewportResultPolicy.Classify(frame, metrics,readingWitness.Count);
        return new(LiveTranslationViewportCommitState.Ready, witness, resultState,
            metrics, quarantined) {ReadingWitness=readingWitness};
    }

    internal static LiveTranslationViewportMetrics Measure(
        LiveTranslationPixelSnapshot viewport,
        LiveTranslationFrame frame,
        int candidateLayouts,
        IReadOnlyList<InPlaceLayoutItem> retained)
    {
        var expected = frame.ExpectedLayoutCount > 0 ? frame.ExpectedLayoutCount : candidateLayouts;
        var unreadable = retained.Count(item => item.TextLayout is { ShouldRender: false }
            || item.TextLayout is { FontSizePixels: < TranslationTextLayoutPolicy.MinimumReadableFontSizePixels });
        var outOfBounds = retained.Count(item => item.Bounds.IsEmpty || item.PatchBounds.IsEmpty
            || !double.IsFinite(item.RenderBounds.Left + item.RenderBounds.Top
                + item.RenderBounds.Right + item.RenderBounds.Bottom)
            || item.RenderBounds.Left < 0 || item.RenderBounds.Top < 0
            || item.RenderBounds.Right > viewport.Width || item.RenderBounds.Bottom > viewport.Height);
        var overlaps = 0;
        for (var first = 0; first < retained.Count; first++)
        for (var second = first + 1; second < retained.Count; second++)
            if (HasMaterialOverlap(retained[first].RenderBounds, retained[second].RenderBounds)
                && !IsOnlyAdjacentParagraphMarginOverlap(retained[first], retained[second])) overlaps++;
        var retainedPrimary = retained.Where(item => item.SourceRegion?.Role
            is VisualTextRole.Body or VisualTextRole.Heading).ToArray();
        return new(expected, candidateLayouts, retained.Count, frame.RejectedLayoutCount,
            unreadable, overlaps, outOfBounds,
            frame.ExpectedPrimaryLayoutCount, retainedPrimary.Length,
            frame.ExpectedPrimaryLayoutArea,
            retainedPrimary.Sum(item => item.Bounds.Width * item.Bounds.Height));
    }

    private static bool HasMaterialOverlap(ClipRay.Core.Geometry.PixelRect first,
        ClipRay.Core.Geometry.PixelRect second)
    {
        var width = Math.Max(0, Math.Min(first.Right, second.Right) - Math.Max(first.Left, second.Left));
        var height = Math.Max(0, Math.Min(first.Bottom, second.Bottom) - Math.Max(first.Top, second.Top));
        var intersection = width * height;
        var smaller = Math.Min(first.Width * first.Height, second.Width * second.Height);
        return smaller > 0 && intersection / smaller >= .15;
    }

    internal static bool IsOnlyAdjacentParagraphMarginOverlap(
        InPlaceLayoutItem first,
        InPlaceLayoutItem second)
    {
        var firstRegion = first.SourceRegion;
        var secondRegion = second.SourceRegion;
        if (firstRegion is null || secondRegion is null)
            return false;

        return !firstRegion.Lines.Any(firstLine => secondRegion.Lines.Any(secondLine =>
            Math.Abs((firstLine.Bounds.Top + firstLine.Bounds.Bottom
                - secondLine.Bounds.Top - secondLine.Bounds.Bottom) / 2)
            < Math.Min(firstLine.Bounds.Height, secondLine.Bounds.Height) * .5));
    }
}
