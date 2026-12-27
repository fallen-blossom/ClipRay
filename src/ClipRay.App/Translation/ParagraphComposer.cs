using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using ClipRay.Core.Geometry;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace ClipRay.App.Translation;

// A token describes the FINAL target typography. Source observations are never
// overwritten with peer estimates. A member cannot subsequently shrink itself.
public sealed record ParagraphTypography(string Id, double FontSize, double Leading,
    SourceFontWeight Weight, SourceFontCategory Category);

public sealed record ParagraphRenderPlan(PixelRect SourceAnchor, PixelRect AvailableRegion,
    double OriginX, double OriginY, double Baseline, ParagraphTypography Typography)
{
    [JsonIgnore] public DrawingGroup Drawing { get; init; } = null!;
}

/// <summary>Single authority for measuring and committing translated paragraphs.</summary>
internal static class ParagraphComposer
{
    internal static IReadOnlyList<InPlaceLayoutItem> InheritTypography(
        IReadOnlyList<InPlaceLayoutItem> incoming, IReadOnlyList<InPlaceLayoutItem> committed)
    {
        return incoming.Select(item =>
        {
            if (item.SourceRegion is not { } region || item.SourceStyle is not { } observed
                || item.TextLayout?.RenderPlan is null || !HasMeasuredScale(observed)) return item;
            var seeds = committed.Where(old => old.SourceRegion is { } previous
                && old.SourceStyle is { } evidence && old.TextLayout?.RenderPlan is not null
                && HasMeasuredScale(evidence)
                && evidence.FontCategory == observed.FontCategory && evidence.FontWeight == observed.FontWeight
                && evidence.Alignment == observed.Alignment && evidence.IsItalic == observed.IsItalic
                && evidence.RotationDegrees == observed.RotationDegrees
                && Math.Abs(SourceEm(evidence) - SourceEm(observed)) <= Math.Max(
                    SourceEm(evidence) / Math.Max(1, evidence.GlyphHeightPixels),
                    SourceEm(observed) / Math.Max(1, observed.GlyphHeightPixels))
                && (Math.Abs(previous.Bounds.Left - region.Bounds.Left) <= 2
                        && Math.Abs(previous.Bounds.Top - region.Bounds.Top) <= 2
                    || SameLabelSeries(previous, region, evidence, observed))).ToArray();
            // Ambiguous cohorts do not authorize borrowing a font from another
            // object. A real source zoom or hierarchy change creates a new token.
            var tokens = seeds.Select(old => old.TextLayout!.RenderPlan!.Typography).Distinct().ToArray();
            if (tokens.Length != 1) return item;
            return item with { TextLayout = Compose(item.Text, region.Bounds, item.Bounds,
                observed, tokens[0], item.TextLayout.StyleRuns) };
        }).ToArray();
    }

    private static bool HasMeasuredScale(SourceVisualStyle style) =>
        style.Confidence != VisualStyleConfidence.Low
        && style.EstimatedFontSizePixels is > 0 and < double.PositiveInfinity
        && style.GlyphHeightPixels is > 0 and < double.PositiveInfinity;

    internal static IReadOnlyList<ParagraphTypography> CreateTypography(
        IReadOnlyList<VisualTextRegion> regions, IReadOnlyList<SourceVisualStyle> observations)
    {
        var tokens = new ParagraphTypography[regions.Count];
        for (var i = 0; i < regions.Count; i++)
        {
            if (tokens[i] is not null) continue;
            var peers = Enumerable.Range(i, regions.Count - i).Where(j => tokens[j] is null
                && (j == i || SameLabelSeries(regions[i], regions[j], observations[i], observations[j]))).ToArray();
            var em = Median(peers.Select(j => SourceEm(observations[j])));
            var leading = Median(peers.Select(j => observations[j].LineHeightPixels / SourceEm(observations[j])));
            var token = new ParagraphTypography($"type-{regions[i].Id}", em,
                Math.Max(em * .95, em * Math.Clamp(leading, .95, 1.5)),
                observations[i].FontWeight, observations[i].FontCategory);
            foreach (var j in peers) tokens[j] = token;
        }
        return tokens;
    }

    private static bool SameLabelSeries(VisualTextRegion a, VisualTextRegion b,
        SourceVisualStyle sa, SourceVisualStyle sb)
    {
        // Only proven physical cells share a label token. A matching left edge
        // in another card is not a typography group.
        if (a.SceneContainer is not { } ca || b.SceneContainer is not { } cb
            || ca.ColumnIndex != cb.ColumnIndex || ca.Kind != cb.Kind
            || a.Lines.Count != 1 || b.Lines.Count != 1
            || sa.FontCategory != sb.FontCategory || sa.FontWeight != sb.FontWeight) return false;
        var resolution = Math.Max(SourceEm(sa) / Math.Max(1, sa.GlyphHeightPixels),
            SourceEm(sb) / Math.Max(1, sb.GlyphHeightPixels));
        return Math.Abs(a.Bounds.Left - b.Bounds.Left) <= 2 * resolution
            && Math.Abs(SourceEm(sa) - SourceEm(sb)) <= 2 * resolution
            && Math.Abs(a.Bounds.Top - b.Bounds.Top) <= Math.Max(a.Bounds.Height, b.Bounds.Height) * 5;
    }

    internal static TranslationTextLayout Compose(string text, PixelRect anchor, PixelRect space,
        SourceVisualStyle observation, ParagraphTypography token,
        IReadOnlyList<TranslatedVisualStyleRun> emphasis, bool allowStandaloneAdaptation = false)
    {
        var result = ComposeExact(text, anchor, space, observation, token, emphasis);
        // A standalone paragraph may negotiate a bounded readable scale here,
        // in the sole composer. Shared/committed tokens never adapt per member.
        if (result.ShouldRender || !allowStandaloneAdaptation) return result;
        var minimum = Math.Max(TranslationTextLayoutPolicy.MinimumReadableFontSizePixels, token.FontSize * .8);
        for (var size = token.FontSize - .5; size >= minimum; size -= .5)
        {
            var smaller = token with { FontSize = size, Leading = token.Leading * size / token.FontSize };
            result = ComposeExact(text, anchor, space, observation, smaller, emphasis);
            if (result.ShouldRender) return result;
        }
        return result;
    }

    private static TranslationTextLayout ComposeExact(string text, PixelRect anchor, PixelRect space,
        SourceVisualStyle observation, ParagraphTypography token, IReadOnlyList<TranslatedVisualStyleRun> emphasis)
    {
        // WPF performs multilingual shaping, font fallback and wrapping once.
        // Foreground and emphasis are already resolved before measurement.
        var layout = new TranslationTextLayout(true, token.FontSize, token.Leading,
            token.Weight, token.Category, observation.IsItalic, observation.Alignment,
            observation.RotationDegrees, TranslationTextLayoutPolicy.FontFamilyFor(token.Category))
        {
            SourceFontSizePixels = SourceEm(observation), StyleRuns = emphasis,
        };
        var formatted = TranslationTextLayoutPolicy.Format(text, space.Width, layout,
            new SolidColorBrush(Color.FromArgb(observation.ForegroundColor.A, observation.ForegroundColor.R,
                observation.ForegroundColor.G, observation.ForegroundColor.B)));
        var ink = formatted.BuildGeometry(new Point()).Bounds;
        var x = observation.Alignment switch
        {
            SourceTextAlignment.Center => anchor.Left + anchor.Width / 2 - space.Left - space.Width / 2,
            SourceTextAlignment.Right => anchor.Right - space.Right,
            _ => Math.Max(anchor.Left, space.Left) - space.Left,
        };
        var y = observation.BaselineOffsetPixels is { } baseline
            ? anchor.Top - space.Top + baseline - formatted.Baseline : anchor.Top - space.Top;
        // CJK and Latin ascenders differ: retain the source baseline when it
        // fits, otherwise move only inside this anchor's available clearance.
        if (!ink.IsEmpty && ink.Height <= space.Height)
            y = Math.Clamp(y, -ink.Top, space.Height - ink.Bottom);
        var inkBounds = new Rect(x + ink.X, y + ink.Y, ink.Width, ink.Height);
        var rotation = new RotateTransform(layout.RotationDegrees, space.Width / 2, space.Height / 2);
        if (Math.Abs(layout.RotationDegrees) > .001) inkBounds = rotation.TransformBounds(inkBounds);
        var fits = !ink.IsEmpty && double.IsFinite(x + y + ink.Width + ink.Height)
            && token.FontSize >= TranslationTextLayoutPolicy.MinimumReadableFontSizePixels
            && inkBounds.Left >= -.5 && inkBounds.Right <= space.Width + .5
            && inkBounds.Top >= -.5 && inkBounds.Bottom <= space.Height + .5;
        if (!fits) return layout with { ShouldRender = false };
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open()) dc.DrawText(formatted, new Point(x, y));
        if (Math.Abs(layout.RotationDegrees) > .001) drawing.Transform = rotation;
        drawing.Freeze();
        return layout with
        {
            BaselineOffsetPixels = y + formatted.Baseline,
            RenderPlan = new(anchor, space, x, y, y + formatted.Baseline, token) { Drawing = drawing },
        };
    }

    internal static double SourceEm(SourceVisualStyle style) =>
        Math.Max(1, style.EstimatedFontSizePixels ?? style.GlyphHeightPixels / TranslationTextLayoutPolicy.VisibleGlyphRatio);
    private static double Median(IEnumerable<double> values)
    {
        var a = values.Order().ToArray();
        return (a[(a.Length - 1) / 2] + a[a.Length / 2]) / 2;
    }
}
