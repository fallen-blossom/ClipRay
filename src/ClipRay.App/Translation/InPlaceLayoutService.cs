using System.Drawing;
using System.IO;
using ClipRay.App.Ocr;
using ClipRay.Core.Geometry;
using ClipRay.App.Translation.Upstream.Mort;

namespace ClipRay.App.Translation;

public enum InPlaceBackgroundMode
{
    FlatSampled,
    ComplexBacking,
}

public sealed record InPlaceLayoutItem(
    OcrTextBlock SourceBlock,
    string Text,
    PixelRect Bounds,
    InPlaceBackgroundMode BackgroundMode,
    Color BackgroundColor,
    Color ForegroundColor,
    byte[]? BackgroundPatchPng = null,
    SourceVisualStyle? SourceStyle = null,
    TranslationTextLayout? TextLayout = null,
    byte[]? MaskedPatchPng = null,
    VisualTextRegion? SourceRegion = null)
{
    // Source detection, erasure and translated text are different coordinate
    // spaces. Growing the text container must never stretch an erasure patch.
    public PixelRect? ErasureBounds { get; init; }
    public PixelRect PatchBounds => ErasureBounds ?? Bounds;
    public PixelRect RenderBounds
    {
        get
        {
            var patch = PatchBounds;
            var left = Math.Min(Bounds.Left, patch.Left);
            var top = Math.Min(Bounds.Top, patch.Top);
            return new(left, top, Math.Max(Bounds.Right, patch.Right) - left,
                Math.Max(Bounds.Bottom, patch.Bottom) - top);
        }
    }
    public int UnresolvedSourceStyleSpanCount { get; init; }
    public IReadOnlyList<TranslationTextAlignment> TextAlignments { get; init; } = [];
}

public sealed record InPlaceLayoutRejection(int Region, string Reason);

public sealed record InPlaceLayoutPlan(
    IReadOnlyList<InPlaceLayoutItem> Items,
    IReadOnlyList<InPlaceLayoutRejection> Rejections);

public static class InPlaceLayoutService
{
    public static int CountRequiredOverlays(
        IReadOnlyList<VisualTextRegion> regions,
        IReadOnlyList<TranslationResult> results)
    {
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(results);
        if (regions.Count != results.Count)
            throw new ArgumentException("Each visual region must retain one translation result.", nameof(results));
        var kinds = VisualTranslationRequestFactory.ClassifyRegions(regions);
        return regions.Select((region, index) => (region, index)).Count(item =>
            kinds[item.index] != TranslationTextKind.IdentityMetadata
            && results[item.index].IsSuccess
            && results[item.index].Status != "machine-preserved"
            && !string.IsNullOrWhiteSpace(results[item.index].Text)
            && !string.Equals(item.region.SourceText.Trim(), results[item.index].Text.Trim(),
                StringComparison.Ordinal));
    }

    public static bool HasCompleteCoverage(
        IReadOnlyList<VisualTextRegion> regions,
        IReadOnlyList<TranslationResult> results,
        IReadOnlyList<InPlaceLayoutItem> items,
        IReadOnlyList<InPlaceLayoutRejection>? rejections)
    {
        if (regions.Count != results.Count) return false;
        var kinds = VisualTranslationRequestFactory.ClassifyRegions(regions);
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        var intentional = new HashSet<int>();
        for (var index = 0; index < regions.Count; index++)
        {
            var source = regions[index].SourceText.Trim();
            var result = results[index];
            var changed = !string.IsNullOrWhiteSpace(result.Text)
                && !string.Equals(source, result.Text.Trim(), StringComparison.Ordinal);
            if (changed && result.Status is ("machine-preserved" or "source-preserved"))
                return false;
            if (!result.IsSuccess || !changed) continue;
            if (kinds[index] == TranslationTextKind.IdentityMetadata)
                intentional.Add(index + 1);
            else
            {
                if (!expected.TryAdd(regions[index].Id, result.Text)) return false;
            }
        }

        var observedIntentional = new HashSet<int>();
        foreach (var rejection in rejections ?? [])
        {
            if (rejection.Reason != "identity-pixels-preserved"
                || !intentional.Contains(rejection.Region)
                || !observedIntentional.Add(rejection.Region))
                return false;
        }
        if (!observedIntentional.SetEquals(intentional)) return false;

        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var id = item.SourceRegion?.Id;
            if (id is null || !expected.TryGetValue(id, out var text)
                || !observed.Add(id)
                || !string.Equals(item.Text.Trim(), text.Trim(), StringComparison.Ordinal))
                return false;
        }
        return observed.Count == expected.Count;
    }

    public static IReadOnlyList<InPlaceLayoutItem> BuildRegions(
        Bitmap source,
        IReadOnlyList<VisualTextRegion> regions,
        IReadOnlyList<TranslationResult> results) =>
        BuildRegionPlan(source, regions, results).Items;

    internal sealed record PreparedPixels(Color Backing, SourceVisualStyle Style,
        BackgroundRepairResult Repair, PixelRect ErasureBounds);

    // Translation needs text only. While it is in flight the bitmap has a single
    // reader. Only a region separated from every possible retained halo can
    // have its erasure computed before the success of its neighbours is known.
    internal static PreparedPixels?[] PrepareIsolated(Bitmap source,
        IReadOnlyList<VisualTextRegion> regions, TranslationRequest[] requests, CancellationToken token,
        Task? provider = null)
    {
        var prepared = new PreparedPixels?[regions.Count];
        var lines = regions.SelectMany(static r => r.Lines).ToArray();
        for (var i = 0; i < regions.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (provider?.IsCompleted == true) break;
            var region = regions[i];
            if (requests[i].TextKind is TranslationTextKind.IdentityMetadata or TranslationTextKind.BrandOrIdentifier
                || !region.SourceText.Any(char.IsLetter)) continue;
            var box = region.Bounds;
            if (regions.Any(other => !ReferenceEquals(region, other)
                && box.Left < other.Bounds.Right + MaxNeighborMargin && box.Right > other.Bounds.Left - MaxNeighborMargin
                && box.Top < other.Bounds.Bottom + MaxNeighborMargin && box.Bottom > other.Bounds.Top - MaxNeighborMargin))
                continue;
            var backing = SampleAverage(source, box);
            var style = SourceVisualStyleEstimator.EstimateRegion(source, region, lines, backing);
            prepared[i] = PreparePixels(source, region, backing, style, []);
        }
        return prepared;
    }

    private static PreparedPixels PreparePixels(Bitmap source, VisualTextRegion region,
        Color backing, SourceVisualStyle style, PixelRect[] protectedNeighbors)
    {
        using var mask = TextReplacementMask.Build(source, region,
            protectedNeighbors.Concat(region.SceneContainer?.ProtectedBounds ?? []).ToArray());
        var repaired = MaskedBackgroundRepair.Repair(source, mask);
        return new(backing, style with { ForegroundColor = ResolveSourceForeground(style, backing) },
            repaired, mask.Bounds);
    }

    private const int MaxNeighborMargin = 6;

    public static InPlaceLayoutPlan BuildRegionPlan(
        Bitmap source,
        IReadOnlyList<VisualTextRegion> regions,
        IReadOnlyList<TranslationResult> results) => BuildRegionPlan(source, regions, results, null, null);

    internal static InPlaceLayoutPlan BuildRegionPlan(
        Bitmap source, IReadOnlyList<VisualTextRegion> regions, IReadOnlyList<TranslationResult> results,
        TranslationRequest[]? requests, PreparedPixels?[]? prepared)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(results);
        using var measurements = new SourceMeasurementScope();
        if (regions.Count != results.Count)
        {
            throw new ArgumentException("Each visual region must retain one translation result.", nameof(results));
        }

        var siblingLines = regions.SelectMany(static region => region.Lines).ToArray();
        var styleRequests = requests ?? VisualTranslationRequestFactory.Create(regions, "auto", DeepSeekModels.Flash);
        var kinds = styleRequests.Select(static request => request.TextKind).ToArray();
        var candidates = new List<RegionLayoutCandidate>();
        var rejections = new List<InPlaceLayoutRejection>();
        for (var index = 0; index < regions.Count; index++)
        {
            var region = regions[index];
            var result = results[index];
            if (!result.IsSuccess || result.Status == "machine-preserved" || string.IsNullOrWhiteSpace(result.Text)
                || string.Equals(region.SourceText.Trim(), result.Text.Trim(), StringComparison.Ordinal))
            {
                continue;
            }

            if (kinds[index] == TranslationTextKind.IdentityMetadata)
            {
                rejections.Add(new InPlaceLayoutRejection(index + 1, "identity-pixels-preserved"));
                continue;
            }
            var pixels = prepared?[index];
            if (pixels is null)
            {
                var backing = SampleAverage(source, region.Bounds);
                var style = SourceVisualStyleEstimator.EstimateRegion(source, region, siblingLines, backing);
                // OCR boxes at the edge of adjacent fragments can overlap by a few pixels.
                // A fragment that remains in the source must retain its original ink and color.
                var protectedNeighbors = regions
                    .Where((other, otherIndex) => otherIndex != index
                        && (kinds[otherIndex] == TranslationTextKind.IdentityMetadata
                            || !results[otherIndex].IsSuccess
                            || results[otherIndex].Status is "machine-preserved" or "source-preserved"
                            || string.IsNullOrWhiteSpace(results[otherIndex].Text)
                            || string.Equals(other.SourceText.Trim(), results[otherIndex].Text.Trim(),
                                StringComparison.Ordinal)))
                    .Select(other => ProtectedNeighborBounds(source, region, other, style, backing))
                    .Where(other => other.Left < region.Bounds.Right && other.Right > region.Bounds.Left
                        && other.Top < region.Bounds.Bottom && other.Bottom > region.Bounds.Top)
                    .ToArray();
                pixels = PreparePixels(source, region, backing, style, protectedNeighbors);
            }
            if (pixels.Repair.Confidence != VisualSafetyConfidence.High || pixels.Repair.PatchPng is null)
            {
                rejections.Add(new InPlaceLayoutRejection(index + 1, "unsafe-background"));
                continue;
            }

            candidates.Add(new RegionLayoutCandidate(index + 1, region, result.Text,
                pixels.Repair, pixels.Backing, pixels.Style) { ErasureBounds = pixels.ErasureBounds });
        }

        var typography = ParagraphComposer.CreateTypography(candidates.Select(c => c.Region).ToArray(),
            candidates.Select(c => c.Style).ToArray());
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            var styleResolution = TranslationStyleResolver.Resolve(candidate.Region,
                styleRequests[candidate.RegionIndex - 1], results[candidate.RegionIndex - 1]);
            candidate = candidate with { StyleResolution = styleResolution };
            candidates[index] = candidate;
            candidates[index] = candidate with { LayoutBounds = ReadableParagraphLayout.Allocate(source,
                candidate.Region, regions, candidate.Text, candidate.Style, styleResolution.Runs) };
        }
        // MORT's MIT geometry partitioner only owns target space. Its output
        // never changes source evidence, erasure coverage or patch dimensions.
        var targetSpaces = OverlayViewPartitioner.Resolve(candidates.Select(candidate =>
            Rectangle.FromLTRB((int)Math.Ceiling(candidate.LayoutBounds.Left),
                (int)Math.Ceiling(candidate.LayoutBounds.Top), (int)Math.Floor(candidate.LayoutBounds.Right),
                (int)Math.Floor(candidate.LayoutBounds.Bottom))).ToArray(),
            candidates.Select(candidate => candidate.Region.Role == VisualTextRole.Heading).ToArray());
        for (var index = 0; index < candidates.Count; index++)
        {
            var rect = targetSpaces[index];
            candidates[index] = candidates[index] with { LayoutBounds = new(rect.X, rect.Y, rect.Width, rect.Height) };
        }
        var items = new List<InPlaceLayoutItem>();
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            var region = candidate.Region;
            var style = candidate.Style;
            var styleResolution = candidate.StyleResolution;
            var layout = ParagraphComposer.Compose(candidate.Text, region.Bounds, candidate.LayoutBounds, style,
                typography[index], styleResolution.Runs,
                allowStandaloneAdaptation: typography.Count(token => token == typography[index]) == 1);
            var unresolvedStyles = styleResolution.Runs.Count > 0 && layout.StyleRuns.Count == 0
                ? Math.Max(styleResolution.UnresolvedSourceSpanCount, region.SourceStyleSpans.Count)
                : styleResolution.UnresolvedSourceSpanCount;
            if (!layout.ShouldRender || layout.FontSizePixels < TranslationTextLayoutPolicy.MinimumReadableFontSizePixels)
            {
                rejections.Add(new InPlaceLayoutRejection(candidate.RegionIndex,
                    layout.ShouldRender ? "text-too-small" : "text-does-not-fit"));
                continue;
            }

            items.Add(new InPlaceLayoutItem(
                region.Lines[0], candidate.Text, candidate.LayoutBounds, candidate.Repair.Mode,
                candidate.Backing, style.ForegroundColor,
                null, style, layout, candidate.Repair.PatchPng, region)
                { ErasureBounds = candidate.ErasureBounds,
                    UnresolvedSourceStyleSpanCount = unresolvedStyles,
                    TextAlignments = results[candidate.RegionIndex - 1].TextAlignments });
        }
        return new InPlaceLayoutPlan(items, rejections);
    }

    // A live background refresh does not get to group text or allocate space.
    // It either repairs this exact committed placement or asks for a new plan.
    public static InPlaceLayoutItem? RefreshAppearance(Bitmap source, InPlaceLayoutItem item,
        IReadOnlyList<VisualTextRegion> sourceRegions)
    {
        if (item.SourceRegion is not { } region || item.TextLayout is not { ShouldRender: true } layout
            || item.SourceStyle is not { } previous) return null;
        if (!ReadableParagraphLayout.CanOccupy(source, region.Bounds, item.Bounds)) return null;
        var siblingLines = sourceRegions.SelectMany(other => other.Lines).ToArray();
        var backing = SampleAverage(source, region.Bounds);
        var observed = SourceVisualStyleEstimator.EstimateRegion(source, region, siblingLines, backing);
        if (observed.Confidence != VisualStyleConfidence.Low && observed.FontCategory != previous.FontCategory)
            return null;
        if (Math.Abs((int)observed.FontWeight - (int)previous.FontWeight) > 1) return null;
        // Integer ink height is the measurement resolution. A real font-size
        // change needs the planner; it must not be frozen by the retained frame.
        if (Math.Abs(observed.GlyphHeightPixels - previous.GlyphHeightPixels) > 1) return null;
        var style = observed with
        {
            Confidence = observed.Confidence == VisualStyleConfidence.Low ? previous.Confidence : observed.Confidence,
            FontCategory = previous.FontCategory,
            // Adjacent density classes are measurement noise; a material
            // hierarchy change above goes back to the planner, never repaint.
            FontWeight = previous.FontWeight,
            IsItalic = previous.IsItalic,
            GlyphHeightPixels = previous.GlyphHeightPixels,
            EstimatedFontSizePixels = previous.EstimatedFontSizePixels,
            LineHeightPixels = previous.LineHeightPixels,
            BaselineOffsetPixels = previous.BaselineOffsetPixels,
            Alignment = previous.Alignment,
        };
        var refreshedRegion = region with
        {
            SourceStyleSpans = VisualTextRegionBuilder.EstimateStyleSpans(source, region.Lines, siblingLines),
        };
        var regions = sourceRegions.Select(other => other.Id == region.Id ? refreshedRegion : other).ToArray();
        var position = Array.FindIndex(regions, other => other.Id == region.Id);
        if (position < 0) return null;
        var request = VisualTranslationRequestFactory.Create(regions, "auto", DeepSeekModels.Flash)[position];
        var result = new TranslationResult(true, item.Text, "appearance-refreshed") { TextAlignments = item.TextAlignments };
        var runs = TranslationStyleResolver.Resolve(refreshedRegion, request, result);
        style = style with { ForegroundColor = ResolveSourceForeground(style, backing) };
        var currentLayout = layout with
        {
            FontWeight = style.FontWeight, IsItalic = style.IsItalic,
            StyleRuns = runs.Runs,
        };
        // A repaint may change colors and span segmentation, never glyph
        // geometry. Compare effective non-color styles at UTF-16 positions;
        // genuine emphasis/size changes return to the versioned planner.
        var resolution = ParagraphComposer.SourceEm(previous) / Math.Max(1, previous.GlyphHeightPixels);
        for (var positionInText = 0; positionInText < item.Text.Length; positionInText++)
        {
            var oldType = EffectiveTypography(layout, positionInText);
            var newType = EffectiveTypography(currentLayout, positionInText);
            if (Math.Abs(oldType.Size - newType.Size) > resolution + 1e-6
                || Math.Abs((int)oldType.Weight - (int)newType.Weight) > 1 || oldType.Italic != newType.Italic)
                return null;
        }
        // Keep the old geometric attributes exactly, including subpixel font
        // sizes; only project the newly resolved paint onto those attributes.
        var repaintRuns = new List<TranslatedVisualStyleRun>();
        var boundaries = layout.StyleRuns.Concat(runs.Runs).SelectMany(run => new[] { run.Start, run.Start + run.Length })
            .Append(0).Append(item.Text.Length).Where(p => p >= 0 && p <= item.Text.Length).Distinct().Order().ToArray();
        for (var i = 0; i + 1 < boundaries.Length; i++)
        {
            var start = boundaries[i]; var type = EffectiveTypography(layout, start);
            var color = runs.Runs.LastOrDefault(run => start >= run.Start && start < run.Start + run.Length)?.Style.ForegroundColor
                ?? style.ForegroundColor;
            var paint = style with { ForegroundColor = color, FontWeight = type.Weight, IsItalic = type.Italic,
                EstimatedFontSizePixels = type.Size * (layout.SourceFontSizePixels > 0 ? layout.SourceFontSizePixels : ParagraphComposer.SourceEm(style))
                    / layout.FontSizePixels };
            repaintRuns.Add(new(start, boundaries[i + 1] - start, paint, TranslationStyleAlignmentEvidence.ExactText));
        }
        currentLayout = currentLayout with { StyleRuns = repaintRuns };
        if (layout.RenderPlan is { } committed)
        {
            currentLayout = ParagraphComposer.Compose(item.Text, region.Bounds, item.Bounds, style,
                committed.Typography, repaintRuns);
            if (!currentLayout.ShouldRender) return null;
        }
        var formatted = TranslationTextLayoutPolicy.Format(item.Text, item.Bounds.Width, currentLayout,
            System.Windows.Media.Brushes.Black);
        if (formatted.WidthIncludingTrailingWhitespace > item.Bounds.Width + .5
            || formatted.Height > item.Bounds.Height + .5) return null;
        var protectedBounds = sourceRegions.Where(other => other.Id != region.Id).Select(other => other.Bounds)
            .Concat(region.SceneContainer?.ProtectedBounds ?? []).ToArray();
        using var mask = TextReplacementMask.Build(source, region, protectedBounds);
        if (mask.Bounds != item.PatchBounds) return null;
        var repair = MaskedBackgroundRepair.Repair(source, mask);
        if (repair.Confidence != VisualSafetyConfidence.High || repair.PatchPng is null) return null;
        return item with
        {
            BackgroundColor = backing,
            BackgroundMode = repair.Mode,
            MaskedPatchPng = repair.PatchPng,
            BackgroundPatchPng = null,
            ErasureBounds = mask.Bounds,
            ForegroundColor = ResolveSourceForeground(style, backing),
            SourceRegion = refreshedRegion,
            SourceStyle = style,
            TextLayout = currentLayout,
            UnresolvedSourceStyleSpanCount = runs.UnresolvedSourceSpanCount,
        };
    }

    private static (double Size, SourceFontWeight Weight, bool Italic) EffectiveTypography(
        TranslationTextLayout layout, int position)
    {
        var size = layout.FontSizePixels; var weight = layout.FontWeight; var italic = layout.IsItalic;
        foreach (var run in layout.StyleRuns)
        {
            if (position < run.Start || position >= run.Start + run.Length) continue;
            weight = run.Style.FontWeight; italic = run.Style.IsItalic;
            if (layout.SourceFontSizePixels > 0 && run.Style.EstimatedFontSizePixels is > 0)
                size = Math.Max(TranslationTextLayoutPolicy.MinimumReadableFontSizePixels,
                    run.Style.EstimatedFontSizePixels.Value * layout.FontSizePixels / layout.SourceFontSizePixels);
        }
        return (size, weight, italic);
    }

    private static PixelRect ProtectedNeighborBounds(Bitmap source, VisualTextRegion translated,
        VisualTextRegion preserved, SourceVisualStyle translatedStyle, Color backing)
    {
        // Keep the preserved OCR box intact. Its halo protects antialiasing that
        // OCR missed, except where those pixels still match the translated text's
        // own ink. A wide emoji box must not spare the last glyph of its neighbor.
        var margin = Math.Clamp(Math.Ceiling(preserved.Bounds.Height * 0.12), 3, MaxNeighborMargin);
        var left = preserved.Bounds.Left - margin;
        var right = preserved.Bounds.Right + margin;
        var top = preserved.Bounds.Top - margin;
        var bottom = preserved.Bounds.Bottom + margin;
        var verticalOverlap = Math.Min(translated.Bounds.Bottom, bottom)
            - Math.Max(translated.Bounds.Top, top);
        if (translatedStyle.Confidence == VisualStyleConfidence.Low || verticalOverlap <= 0
            || translated.Bounds.Right <= left || translated.Bounds.Left >= right)
            return new PixelRect(left, top, right - left, bottom - top);
        var preservedStyle = SourceVisualStyleEstimator.EstimateRegion(source, preserved,
            preserved.Lines, SampleAverage(source, preserved.Bounds));
        // Same-colored ink just outside the neighbor's OCR box has no reliable
        // ownership. Keep its halo; erasing a translated glyph is preferable to
        // deleting a retained name or label without evidence.
        if (preservedStyle.Confidence == VisualStyleConfidence.Low
            || ColorDistance(preservedStyle.ForegroundColor, translatedStyle.ForegroundColor) < 72)
            return new PixelRect(left, top, right - left, bottom - top);

        var yStart = Math.Max(0, (int)Math.Floor(Math.Max(translated.Bounds.Top, top)));
        var yEnd = Math.Min(source.Height, (int)Math.Ceiling(Math.Min(translated.Bounds.Bottom, bottom)));
        // The same ownership rule applies above/below an overlapping OCR halo.
        // Distinct retained metadata color cannot claim a title's last ink row.
        var xLeft = Math.Max(0, (int)Math.Floor(Math.Max(translated.Bounds.Left, left)));
        var xRight = Math.Min(source.Width, (int)Math.Ceiling(Math.Min(translated.Bounds.Right, right)));
        var preservedCenterY = preserved.Bounds.Top + preserved.Bounds.Height / 2;
        var translatedCenterY = translated.Bounds.Top + translated.Bounds.Height / 2;
        if (preservedCenterY > translatedCenterY)
        {
            for (var y = yStart; y < Math.Min(yEnd, preserved.Bounds.Top); y++)
            for (var x = xLeft; x < xRight; x++)
                if (IsOwnInk(source.GetPixel(x, y), translatedStyle.ForegroundColor, backing)) top = Math.Max(top, y + 1);
            top = Math.Min(top, preserved.Bounds.Top);
        }
        else if (preservedCenterY < translatedCenterY)
        {
            for (var y = Math.Max(yStart, (int)Math.Ceiling(preserved.Bounds.Bottom)); y < yEnd; y++)
            for (var x = xLeft; x < xRight; x++)
                if (IsOwnInk(source.GetPixel(x, y), translatedStyle.ForegroundColor, backing)) bottom = Math.Min(bottom, y);
            bottom = Math.Max(bottom, preserved.Bounds.Bottom);
        }
        var preservedCenter = (preserved.Bounds.Left + preserved.Bounds.Right) / 2;
        var translatedCenter = (translated.Bounds.Left + translated.Bounds.Right) / 2;
        if (preservedCenter >= translatedCenter)
        {
            var xStart = Math.Max(0, (int)Math.Floor(Math.Max(translated.Bounds.Left, left)));
            var xEnd = Math.Min(source.Width, (int)Math.Floor(Math.Min(translated.Bounds.Right, preserved.Bounds.Left)));
            for (var x = xStart; x < xEnd; x++)
            for (var y = yStart; y < yEnd; y++)
                if (IsOwnInk(source.GetPixel(x, y), translatedStyle.ForegroundColor, backing))
                    left = Math.Max(left, x + 1);
            left = Math.Min(left, preserved.Bounds.Left);
        }
        else
        {
            var xStart = Math.Max(0, (int)Math.Ceiling(Math.Max(translated.Bounds.Left, preserved.Bounds.Right)));
            var xEnd = Math.Min(source.Width, (int)Math.Ceiling(Math.Min(translated.Bounds.Right, right)));
            for (var x = xStart; x < xEnd; x++)
            for (var y = yStart; y < yEnd; y++)
                if (IsOwnInk(source.GetPixel(x, y), translatedStyle.ForegroundColor, backing))
                    right = Math.Min(right, x);
            right = Math.Max(right, preserved.Bounds.Right);
        }
        return new PixelRect(left, top, right - left, bottom - top);

        static bool IsOwnInk(Color pixel, Color foreground, Color backing)
        {
            static int DistanceSquared(Color a, Color b)
            {
                var red = a.R - b.R;
                var green = a.G - b.G;
                var blue = a.B - b.B;
                return red * red + green * green + blue * blue;
            }
            return DistanceSquared(pixel, foreground) <= 48 * 48
                && DistanceSquared(pixel, backing) >= 30 * 30;
        }
    }

    private static Color ResolveSourceForeground(SourceVisualStyle style, Color backing)
    {
        // Muted UI text is intentional source evidence. Preserve it whenever the
        // sampled foreground is stable and still visibly distinct from its backing.
        if (style.Confidence != VisualStyleConfidence.Low
            && ContrastRatio(style.ForegroundColor, backing) >= 1.35)
        {
            return style.ForegroundColor;
        }
        return ChooseContrastForeground(backing);
    }

    private static double Median(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        var middle = ordered.Length / 2;
        return ordered.Length % 2 == 0
            ? (ordered[middle - 1] + ordered[middle]) / 2
            : ordered[middle];
    }

    private sealed record RegionLayoutCandidate(
        int RegionIndex,
        VisualTextRegion Region,
        string Text,
        BackgroundRepairResult Repair,
        Color Backing,
        SourceVisualStyle Style)
    {
        public PixelRect LayoutBounds { get; init; } = Region.Bounds;
        public PixelRect ErasureBounds { get; init; } = Region.Bounds;
        public TranslationStyleResolution StyleResolution { get; init; } = new([], 0);
    }

    public static IReadOnlyList<InPlaceLayoutItem> Build(
        Bitmap source,
        IReadOnlyList<TranslationOverlayBlock> blocks)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(blocks);
        var sourceBlocks = blocks.Select(static block => block.SourceBlock).ToArray();
        var accepted = new List<PixelRect>();
        var items = new List<InPlaceLayoutItem>();
        foreach (var block in blocks.Where(static block => block.State == TranslationBlockState.Changed))
        {
            var sampled = SampleAverage(source, block.SourceBlock.Bounds);
            var mode = ChooseBackgroundMode(source, block.SourceBlock.Bounds);
            var style = SourceVisualStyleEstimator.Estimate(source, block.SourceBlock, sourceBlocks, sampled);
            var foreground = ContrastRatio(style.ForegroundColor, sampled) >= 4.5
                ? style.ForegroundColor
                : ChooseContrastForeground(sampled);
            style = style with { ForegroundColor = foreground };
            var layout = TranslationTextLayoutPolicy.Fit(block.Text, block.SourceBlock.Bounds, style);
            if (!layout.ShouldRender || accepted.Any(bounds => HasMaterialOverlap(bounds, block.SourceBlock.Bounds)))
            {
                continue;
            }
            var patch = mode == InPlaceBackgroundMode.ComplexBacking
                ? BuildReconstructedPatch(source, block.SourceBlock.Bounds)
                : null;
            items.Add(new InPlaceLayoutItem(
                block.SourceBlock,
                block.Text,
                block.SourceBlock.Bounds,
                mode,
                sampled,
                foreground,
                patch,
                style,
                layout));
            accepted.Add(block.SourceBlock.Bounds);
        }
        return items;
    }

    public static IReadOnlyList<InPlaceLayoutItem> Build(
        Bitmap source,
        IReadOnlyList<OcrTextBlock> blocks,
        IReadOnlyList<string> translatedTexts)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(translatedTexts);
        if (blocks.Count != translatedTexts.Count)
        {
            throw new ArgumentException("Each OCR block must retain one translated mapping.", nameof(translatedTexts));
        }

        return blocks.Select((block, index) =>
        {
            var sampled = SampleAverage(source, block.Bounds);
            var mode = ChooseBackgroundMode(source, block.Bounds);
            var background = mode == InPlaceBackgroundMode.FlatSampled
                ? sampled
                : sampled;
            var actualBacking = Composite(background, sampled);
            var foreground = TryEstimateForegroundColor(source, block.Bounds, sampled, out var estimated)
                && ContrastRatio(estimated, actualBacking) >= 4.5
                    ? estimated
                    : ChooseContrastForeground(actualBacking);
            var patch = mode == InPlaceBackgroundMode.ComplexBacking
                ? BuildReconstructedPatch(source, block.Bounds)
                : null;
            return new InPlaceLayoutItem(block, translatedTexts[index], block.Bounds, mode, background, foreground, patch);
        }).ToArray();
    }

    private static byte[]? BuildReconstructedPatch(Bitmap source, PixelRect bounds)
    {
        var left = Math.Clamp((int)Math.Floor(bounds.Left), 0, source.Width);
        var top = Math.Clamp((int)Math.Floor(bounds.Top), 0, source.Height);
        var right = Math.Clamp((int)Math.Ceiling(bounds.Right), left, source.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom), top, source.Height);
        var width = right - left;
        var height = bottom - top;
        if (width <= 0 || height <= 0) return null;

        using var patch = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var globalX = left + x;
            var globalY = top + y;
            var vertical = Interpolate(
                SampleVerticalEdge(source, globalX, top - 1, -1),
                SampleVerticalEdge(source, globalX, bottom, 1),
                (y + 0.5) / height);
            var horizontal = Interpolate(
                SampleHorizontalEdge(source, left - 1, globalY, -1),
                SampleHorizontalEdge(source, right, globalY, 1),
                (x + 0.5) / width);
            patch.SetPixel(x, y, Blend(vertical, horizontal, 0.75));
        }

        using var stream = new MemoryStream();
        patch.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        return stream.ToArray();
    }

    private static Color SampleVerticalEdge(Bitmap source, int x, int startY, int direction)
    {
        var samples = new List<Color>(3);
        for (var index = 0; index < 3; index++)
        {
            var y = startY + index * direction;
            if (x >= 0 && x < source.Width && y >= 0 && y < source.Height) samples.Add(source.GetPixel(x, y));
        }
        return samples.Count == 0 ? Color.Empty : Average(samples);
    }

    private static Color SampleHorizontalEdge(Bitmap source, int startX, int y, int direction)
    {
        var samples = new List<Color>(3);
        for (var index = 0; index < 3; index++)
        {
            var x = startX + index * direction;
            if (x >= 0 && x < source.Width && y >= 0 && y < source.Height) samples.Add(source.GetPixel(x, y));
        }
        return samples.Count == 0 ? Color.Empty : Average(samples);
    }

    private static Color Interpolate(Color first, Color second, double amount)
    {
        if (first.IsEmpty) return second.IsEmpty ? Color.Black : second;
        if (second.IsEmpty) return first;
        return Color.FromArgb(
            255,
            (int)Math.Round(first.R + (second.R - first.R) * amount),
            (int)Math.Round(first.G + (second.G - first.G) * amount),
            (int)Math.Round(first.B + (second.B - first.B) * amount));
    }

    private static Color Blend(Color primary, Color secondary, double primaryWeight) => Color.FromArgb(
        255,
        (int)Math.Round(primary.R * primaryWeight + secondary.R * (1 - primaryWeight)),
        (int)Math.Round(primary.G * primaryWeight + secondary.G * (1 - primaryWeight)),
        (int)Math.Round(primary.B * primaryWeight + secondary.B * (1 - primaryWeight)));

    private static Color Average(IReadOnlyList<Color> colors) => Color.FromArgb(
        255,
        (int)Math.Round(colors.Average(static color => color.R)),
        (int)Math.Round(colors.Average(static color => color.G)),
        (int)Math.Round(colors.Average(static color => color.B)));

    public static InPlaceBackgroundMode ChooseBackgroundMode(Bitmap source, PixelRect bounds)
    {
        var samples = Sample(source, bounds).ToArray();
        if (samples.Length == 0) return InPlaceBackgroundMode.ComplexBacking;
        var dominant = DominantColor(samples);
        var backingSamples = samples.Where(color => ColorDistance(color, dominant) <= 28).ToArray();
        if (backingSamples.Length < samples.Length * 0.6) return InPlaceBackgroundMode.ComplexBacking;
        var mean = backingSamples.Average(Luminance);
        var variance = backingSamples.Average(color => Math.Pow(Luminance(color) - mean, 2));
        return variance <= 144 ? InPlaceBackgroundMode.FlatSampled : InPlaceBackgroundMode.ComplexBacking;
    }

    private static Color SampleAverage(Bitmap source, PixelRect bounds)
    {
        var samples = Sample(source, bounds).ToArray();
        if (samples.Length == 0) return Color.Black;
        return DominantColor(samples);
    }

    private static Color DominantColor(IReadOnlyList<Color> samples)
    {
        var cluster = samples
            .GroupBy(static color => (color.R / 16, color.G / 16, color.B / 16))
            .OrderByDescending(static group => group.Count())
            .ThenBy(static group => group.Key.Item1)
            .ThenBy(static group => group.Key.Item2)
            .ThenBy(static group => group.Key.Item3)
            .First()
            .ToArray();
        return Color.FromArgb(
            255,
            (int)Math.Round(cluster.Average(static color => color.R)),
            (int)Math.Round(cluster.Average(static color => color.G)),
            (int)Math.Round(cluster.Average(static color => color.B)));
    }

    private static bool TryEstimateForegroundColor(
        Bitmap source,
        PixelRect bounds,
        Color sampledBacking,
        out Color foreground)
    {
        foreground = Color.Empty;
        var pixels = SampleInterior(source, bounds).ToArray();
        if (pixels.Length == 0) return false;

        // OCR bounds contain both ink and anti-aliased backing pixels. The ink
        // is the cluster furthest from the nearby backing color, so use only
        // the strongest outliers instead of averaging the whole rectangle.
        var candidates = pixels
            .Select(color => (Color: color, Distance: ColorDistance(color, sampledBacking)))
            .Where(sample => sample.Distance >= 24)
            .OrderByDescending(sample => sample.Distance)
            .ToArray();
        if (candidates.Length == 0) return false;

        var take = Math.Clamp(candidates.Length / 5, 6, 32);
        var selected = candidates.Take(Math.Min(take, candidates.Length)).ToArray();
        var estimated = Color.FromArgb(
            255,
            (int)Math.Round(selected.Average(static sample => sample.Color.R)),
            (int)Math.Round(selected.Average(static sample => sample.Color.G)),
            (int)Math.Round(selected.Average(static sample => sample.Color.B)));
        // A complex photo can also contain high-contrast pixels. Only carry a
        // color into the replacement when the strongest ink pixels form one
        // stable cluster; otherwise the black/white contrast fallback is safer.
        var spread = selected.Average(sample => ColorDistance(sample.Color, estimated));
        if (spread > 48) return false;
        foreground = estimated;
        return true;
    }

    private static Color ChooseContrastForeground(Color actualBacking) =>
        ContrastRatio(Color.White, actualBacking) >= ContrastRatio(Color.Black, actualBacking)
            ? Color.White
            : Color.Black;

    private static IEnumerable<Color> SampleInterior(Bitmap source, PixelRect bounds)
    {
        var left = Math.Clamp((int)Math.Floor(bounds.Left), 0, source.Width);
        var top = Math.Clamp((int)Math.Floor(bounds.Top), 0, source.Height);
        var right = Math.Clamp((int)Math.Ceiling(bounds.Right), left, source.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom), top, source.Height);
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
            yield return source.GetPixel(x, y);
    }

    private static double ColorDistance(Color first, Color second)
    {
        var red = first.R - second.R;
        var green = first.G - second.G;
        var blue = first.B - second.B;
        return Math.Sqrt(red * red + green * green + blue * blue);
    }

    private static IEnumerable<Color> Sample(Bitmap source, PixelRect bounds)
    {
        var innerLeft = Math.Clamp((int)Math.Floor(bounds.Left), 0, source.Width);
        var innerTop = Math.Clamp((int)Math.Floor(bounds.Top), 0, source.Height);
        var innerRight = Math.Clamp((int)Math.Ceiling(bounds.Right), innerLeft, source.Width);
        var innerBottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom), innerTop, source.Height);
        var left = Math.Clamp(innerLeft - 3, 0, source.Width - 1);
        var top = Math.Clamp(innerTop - 3, 0, source.Height - 1);
        var right = Math.Clamp(innerRight + 3, left + 1, source.Width);
        var bottom = Math.Clamp(innerBottom + 3, top + 1, source.Height);
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            if (x < innerLeft || x >= innerRight || y < innerTop || y >= innerBottom)
            {
                yield return source.GetPixel(x, y);
            }
        }
    }

    private static double Luminance(Color color) => 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B;

    private static bool HasMaterialOverlap(PixelRect first, PixelRect second)
    {
        var width = Math.Max(0, Math.Min(first.Right, second.Right) - Math.Max(first.Left, second.Left));
        var height = Math.Max(0, Math.Min(first.Bottom, second.Bottom) - Math.Max(first.Top, second.Top));
        var overlap = width * height;
        var smaller = Math.Min(first.Width * first.Height, second.Width * second.Height);
        return smaller > 0 && overlap / smaller > 0.2;
    }

    public static Color Composite(Color foreground, Color background)
    {
        var alpha = foreground.A / 255d;
        return Color.FromArgb(
            255,
            (int)Math.Round(foreground.R * alpha + background.R * (1 - alpha)),
            (int)Math.Round(foreground.G * alpha + background.G * (1 - alpha)),
            (int)Math.Round(foreground.B * alpha + background.B * (1 - alpha)));
    }

    public static double ContrastRatio(Color first, Color second)
    {
        var lighter = Math.Max(RelativeLuminance(first), RelativeLuminance(second));
        var darker = Math.Min(RelativeLuminance(first), RelativeLuminance(second));
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Linear(byte channel)
        {
            var value = channel / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }
}
