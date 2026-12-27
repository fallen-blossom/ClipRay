using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Translation;

public sealed record TranslationTextLayout(
    bool ShouldRender,
    double FontSizePixels,
    double LineHeightPixels,
    SourceFontWeight FontWeight,
    SourceFontCategory FontCategory,
    bool IsItalic,
    SourceTextAlignment Alignment,
    double RotationDegrees,
    string FontFamilyName)
{
    public ParagraphRenderPlan? RenderPlan { get; init; }
    public IReadOnlyList<TranslatedVisualStyleRun> StyleRuns { get; init; } = [];
    public double SourceFontSizePixels { get; init; }
    // First baseline relative to the target item Bounds.Top. Null retains the
    // legacy origin when source evidence or target clearance is insufficient.
    public double? BaselineOffsetPixels { get; init; }
}

public static class TranslationTextLayoutPolicy
{
    internal readonly record struct SourceMetrics(double InkHeightPerEm, double InkTopPerEm, double BaselinePerEm);

    internal static SourceMetrics MeasureSourceMetrics(string text, SourceFontCategory category,
        SourceFontWeight weight = SourceFontWeight.Normal, bool italic = false)
    {
        var cache = SourceMeasurementScope.Current;
        var key = (text, category, weight, italic);
        if (cache is not null && cache.Metrics.TryGetValue(key, out var measured)) return measured;
        var started = TranslationPipelineTrace.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        const double em = 100;
        var style = new SourceVisualStyle(System.Drawing.Color.Black, em, em * 1.5,
            weight, category, italic, SourceTextAlignment.Left, 0, VisualStyleConfidence.High);
        var formatted = Format(text, 100_000, em, em * 1.5, style,
            FontFamilyFor(category), System.Windows.Media.Brushes.Black);
        var ink = cache is not null && TryMeasureVerticalInk(formatted, cache, out var vertical)
            ? vertical : formatted.BuildGeometry(new System.Windows.Point()).Bounds;
        var result = new SourceMetrics(Math.Clamp(ink.Height / em, .45, 1.35), ink.Top / em, formatted.Baseline / em);
        cache?.Metrics.TryAdd(key, result);
        if (started != 0) TranslationPipelineTrace.Record("source_metric_measurement", new {
            Text = text, Category = category, Weight = weight, Italic = italic,
            Milliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds });
        return result;
    }

    // Keep WPF shaping, fallback fonts and baseline offsets. We only need the
    // vertical extrema here, so a boolean union of all the glyph paths would
    // throw away most of its work. Nonstandard drawings keep the geometry path.
    private static bool TryMeasureVerticalInk(FormattedText formatted, SourceMeasurementScope cache, out Rect ink)
    {
        var drawing = new DrawingGroup();
        using (var context = drawing.Open()) context.DrawText(formatted, new System.Windows.Point());
        ink = Rect.Empty;
        return Accumulate(drawing, ref ink) && !ink.IsEmpty;

        bool Accumulate(Drawing current, ref Rect bounds)
        {
            if (current is DrawingGroup group)
            {
                if (group.Transform is { Value.IsIdentity: false } || group.ClipGeometry is not null) return false;
                foreach (var child in group.Children)
                    if (!Accumulate(child, ref bounds)) return false;
                return true;
            }
            if (current is not GlyphRunDrawing { GlyphRun: { IsSideways: false } run }) return false;
            var offsets = run.GlyphOffsets;
            for (var i = 0; i < run.GlyphIndices.Count; i++)
            {
                var glyph = run.GlyphIndices[i];
                var em = run.FontRenderingEmSize;
                var key = (run.GlyphTypeface, glyph, em);
                if (!cache.Outlines.TryGetValue(key, out var rect))
                {
                    rect = run.GlyphTypeface.GetGlyphOutline(glyph, em, em).Bounds;
                    cache.Outlines.Add(key, rect);
                }
                if (rect.IsEmpty) continue;
                rect.Offset(0, run.BaselineOrigin.Y - (offsets is null ? 0 : offsets[i].Y));
                bounds.Union(rect);
            }
            return true;
        }
    }

    internal static double MeasureSourceInkRatio(string text, SourceFontCategory category)
        => MeasureSourceMetrics(text, category).InkHeightPerEm;

    internal static TranslationTextLayout WithBaselineIfFits(string text, PixelRect bounds,
        TranslationTextLayout layout, double? baselineOffsetPixels)
    {
        var cleared = layout with { BaselineOffsetPixels = null };
        if (!layout.ShouldRender || baselineOffsetPixels is not { } baseline || !double.IsFinite(baseline)
            || Math.Abs(layout.RotationDegrees) > .001) return cleared;
        var formatted = Format(text, bounds.Width, layout, System.Windows.Media.Brushes.Black);
        var ink = formatted.BuildGeometry(new System.Windows.Point()).Bounds;
        var origin = baseline - formatted.Baseline;
        return !ink.IsEmpty && origin + ink.Top >= 0 && origin + ink.Bottom <= bounds.Height
            ? layout with { BaselineOffsetPixels = baseline } : cleared;
    }
    public const double VisibleGlyphRatio = 0.72;
    public const double MinimumReadableFontSizePixels = 9;
    private const double MinimumRelativeScale = 0.8;
    private const double CompactMinimumRelativeScale = 0.7;
    private const double FontStepPixels = 0.5;

    public static TranslationTextLayout Fit(string text, PixelRect bounds, SourceVisualStyle style) =>
        FitCore(text, bounds, style, null, MinimumRelativeScale);

    public static TranslationTextLayout FitCompact(string text, PixelRect bounds, SourceVisualStyle style) =>
        FitCore(text, bounds, style, null, CompactMinimumRelativeScale);

    public static TranslationTextLayout FitAtSize(string text, PixelRect bounds,
        SourceVisualStyle style, double fontSizePixels, double lineHeightPixels)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentNullException.ThrowIfNull(style);
        if (!double.IsFinite(fontSizePixels) || fontSizePixels <= 0)
            throw new ArgumentOutOfRangeException(nameof(fontSizePixels));
        if (!double.IsFinite(lineHeightPixels) || lineHeightPixels <= 0)
            throw new ArgumentOutOfRangeException(nameof(lineHeightPixels));
        var family = FontFamilyFor(style.FontCategory);
        var render = false;
        if (style.Confidence != VisualStyleConfidence.Low && bounds.Width > 0 && bounds.Height > 0)
        {
            // The production renderer uses this same wrapped FormattedText.
            // An unwrapped-width estimate can invent extra lines and reject a
            // paragraph that already fits at the established session font.
            var measured = Measure(text, bounds.Width, fontSizePixels, lineHeightPixels, style, family);
            var height = Math.Max(measured.Height, lineHeightPixels);
            var angle = Math.Abs(style.RotationDegrees) * Math.PI / 180;
            var width = Math.Abs(measured.Width * Math.Cos(angle)) + Math.Abs(height * Math.Sin(angle));
            var rotatedHeight = Math.Abs(measured.Width * Math.Sin(angle)) + Math.Abs(height * Math.Cos(angle));
            render = width <= bounds.Width + .5 && rotatedHeight <= bounds.Height + .5;
        }
        return new(render,fontSizePixels,lineHeightPixels,style.FontWeight,style.FontCategory,
            style.IsItalic,style.Alignment,style.RotationDegrees,family);
    }

    public static TranslationTextLayout FitAtMost(
        string text,
        PixelRect bounds,
        SourceVisualStyle style,
        double maximumFontSizePixels)
    {
        if (maximumFontSizePixels <= 0) throw new ArgumentOutOfRangeException(nameof(maximumFontSizePixels));
        return FitCore(text, bounds, style, maximumFontSizePixels, MinimumRelativeScale);
    }

    private static TranslationTextLayout FitCore(
        string text,
        PixelRect bounds,
        SourceVisualStyle style,
        double? maximumFontSizePixels,
        double minimumRelativeScale)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentNullException.ThrowIfNull(style);
        // Keep the source font size for ordinary Chinese text. Matching only its
        // taller visible glyphs made Chinese unnecessarily smaller than English.
        // Narrow metadata retains the conservative compact fallback.
        var visibleGlyphRatio = ContainsCjk(text) && minimumRelativeScale == CompactMinimumRelativeScale
            ? 0.9 : VisibleGlyphRatio;
        var initialFontSize = Math.Max(1, style.EstimatedFontSizePixels ?? style.GlyphHeightPixels / visibleGlyphRatio);
        var startingFontSize = Math.Min(initialFontSize, maximumFontSizePixels ?? initialFontSize);
        var fontFamily = FontFamilyFor(style.FontCategory);
        if (style.Confidence == VisualStyleConfidence.Low || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return Create(false, startingFontSize, style, fontFamily);
        }

        var minimum = Math.Max(MinimumReadableFontSizePixels, initialFontSize * minimumRelativeScale);
        for (var size = startingFontSize; size + 0.001 >= minimum; size -= FontStepPixels)
        {
            var lineHeight = CalculateLineHeight(size, initialFontSize, style.LineHeightPixels);
            var measured = Measure(text, bounds.Width, size, lineHeight, style, fontFamily);
            // Use the same wrapping geometry as the renderer. Measuring an entire
            // multiline paragraph as one unwrapped line double-counts explicit
            // line breaks and rejects or shrinks text that physically fits.
            var measuredHeight = Math.Max(measured.Height, lineHeight);
            var angle = Math.Abs(style.RotationDegrees) * Math.PI / 180;
            var rotatedWidth = Math.Abs(measured.Width * Math.Cos(angle)) + Math.Abs(measuredHeight * Math.Sin(angle));
            var rotatedHeight = Math.Abs(measured.Width * Math.Sin(angle)) + Math.Abs(measuredHeight * Math.Cos(angle));
            if (rotatedWidth <= bounds.Width + 0.5 && rotatedHeight <= bounds.Height + 0.5)
            {
                return new TranslationTextLayout(
                    true,
                    size,
                    lineHeight,
                    style.FontWeight,
                    style.FontCategory,
                    style.IsItalic,
                    style.Alignment,
                    style.RotationDegrees,
                    fontFamily);
            }
        }

        return Create(false, initialFontSize, style, fontFamily);
    }

    public static TranslationTextLayout CreatePreview(double boundsHeight)
    {
        var glyphHeight = Math.Max(1, boundsHeight * VisibleGlyphRatio);
        var style = new SourceVisualStyle(
            System.Drawing.Color.White,
            glyphHeight,
            boundsHeight,
            SourceFontWeight.SemiBold,
            SourceFontCategory.SansSerif,
            false,
            SourceTextAlignment.Left,
            0,
            VisualStyleConfidence.Medium);
        return Create(true, glyphHeight / VisibleGlyphRatio, style, FontFamilyFor(style.FontCategory));
    }

    private static TranslationTextLayout Create(
        bool shouldRender,
        double fontSize,
        SourceVisualStyle style,
        string fontFamily) => new(
            shouldRender,
            fontSize,
            CalculateLineHeight(fontSize, fontSize, style.LineHeightPixels),
            style.FontWeight,
            style.FontCategory,
            style.IsItalic,
            style.Alignment,
            style.RotationDegrees,
            fontFamily);

    private static (double Width, double Height) Measure(
        string text,
        double width,
        double fontSize,
        double lineHeight,
        SourceVisualStyle style,
        string fontFamily)
    {
        var formatted = Format(text, width, fontSize, lineHeight, style, fontFamily, System.Windows.Media.Brushes.Black);
        return (formatted.WidthIncludingTrailingWhitespace, formatted.Height);
    }

    internal static FormattedText Format(string text, double width, TranslationTextLayout layout, System.Windows.Media.Brush foreground)
    {
        var formatted = Format(text, width, layout.FontSizePixels, layout.LineHeightPixels,
            new SourceVisualStyle(System.Drawing.Color.White, layout.FontSizePixels, layout.LineHeightPixels,
                layout.FontWeight, layout.FontCategory, layout.IsItalic, layout.Alignment,
                layout.RotationDegrees, VisualStyleConfidence.High), layout.FontFamilyName, foreground);
        foreach (var run in layout.StyleRuns)
        {
            if (!TranslationStyleResolver.ValidRange(run.Start, run.Length, text.Length)) continue;
            var color = run.Style.ForegroundColor;
            formatted.SetForegroundBrush(new SolidColorBrush(System.Windows.Media.Color.FromArgb(color.A,color.R,color.G,color.B)), run.Start,run.Length);
            formatted.SetFontWeight(ToWpfWeight(run.Style.FontWeight),run.Start,run.Length);
            formatted.SetFontStyle(run.Style.IsItalic ? FontStyles.Italic : FontStyles.Normal,run.Start,run.Length);
            if (layout.SourceFontSizePixels > 0 && run.Style.EstimatedFontSizePixels is > 0)
                formatted.SetFontSize(Math.Max(MinimumReadableFontSizePixels,
                    run.Style.EstimatedFontSizePixels.Value * layout.FontSizePixels / layout.SourceFontSizePixels),run.Start,run.Length);
        }
        return formatted;
    }

    public static TranslationTextLayout WithStyleRuns(string text, PixelRect bounds, SourceVisualStyle source,
        TranslationTextLayout layout, IReadOnlyList<TranslatedVisualStyleRun> runs)
    {
        if (runs.Count == 0 || !layout.ShouldRender) return layout;
        var baseSize = source.EstimatedFontSizePixels ?? source.GlyphHeightPixels / VisibleGlyphRatio;
        var minimum = Math.Min(layout.FontSizePixels,Math.Max(MinimumReadableFontSizePixels,baseSize*MinimumRelativeScale));
        for (var size = layout.FontSizePixels; size + .001 >= minimum; size -= FontStepPixels)
        {
            var lineHeight = layout.LineHeightPixels * size / layout.FontSizePixels;
            foreach (var run in runs)
            {
                if (!TranslationStyleResolver.ValidRange(run.Start, run.Length, text.Length)
                    || run.Style.EstimatedFontSizePixels is not > 0) continue;
                var runSize = Math.Max(MinimumReadableFontSizePixels,
                    run.Style.EstimatedFontSizePixels.Value * size / baseSize);
                var runLeading = Math.Clamp(run.Style.LineHeightPixels / run.Style.EstimatedFontSizePixels.Value, .95, 1.5);
                lineHeight = Math.Max(lineHeight, runSize * runLeading);
            }
            var candidate = layout with { FontSizePixels = size,
                LineHeightPixels = lineHeight,
                SourceFontSizePixels = baseSize, StyleRuns = runs };
            var measured = Format(text,bounds.Width,candidate,System.Windows.Media.Brushes.Black);
            var ink = measured.BuildGeometry(new System.Windows.Point()).Bounds;
            if (measured.WidthIncludingTrailingWhitespace <= bounds.Width+.5 && measured.Height <= bounds.Height+.5
                && ink.Top >= -.5 && ink.Bottom <= bounds.Height + .5)
                return candidate;
        }
        // Optional style restoration must never hide a translation that already
        // fits. The caller records unresolved styles and keeps the readable base.
        return layout;
    }

    private static FormattedText Format(string text, double width, double fontSize, double lineHeight,
        SourceVisualStyle style, string fontFamily, System.Windows.Media.Brush foreground)
    {
        var typeface = new Typeface(
            new System.Windows.Media.FontFamily(fontFamily),
            style.IsItalic ? FontStyles.Italic : FontStyles.Normal,
            ToWpfWeight(style.FontWeight),
            FontStretches.Normal);
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            typeface,
            fontSize,
            foreground,
            1)
        {
            MaxTextWidth = Math.Max(1, width),
            LineHeight = lineHeight,
            TextAlignment = style.Alignment switch
            {
                SourceTextAlignment.Center => TextAlignment.Center,
                SourceTextAlignment.Right => TextAlignment.Right,
                _ => TextAlignment.Left,
            },
        };
        return formatted;
    }

    private static double CalculateLineHeight(double fontSize, double sourceFontSize, double sourceLineHeight)
    {
        var ratio = sourceFontSize <= 0 ? 1.2 : Math.Clamp(sourceLineHeight / sourceFontSize, 0.95, 1.5);
        return fontSize * ratio;
    }

    private static FontWeight ToWpfWeight(SourceFontWeight weight) => weight switch
    {
        SourceFontWeight.Bold => FontWeights.Bold,
        SourceFontWeight.SemiBold => FontWeights.SemiBold,
        _ => FontWeights.Normal,
    };

    internal static string FontFamilyFor(SourceFontCategory category) => category switch
    {
        SourceFontCategory.Monospace => "Cascadia Mono, Consolas, Microsoft YaHei UI",
        SourceFontCategory.Serif => "Georgia, Times New Roman, Microsoft YaHei UI",
        _ => "Segoe UI, Microsoft YaHei UI",
    };

    private static bool ContainsCjk(string text) => text.Any(static value =>
        value is >= '\u3400' and <= '\u9FFF'
        or >= '\uF900' and <= '\uFAFF');
}
