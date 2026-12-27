using System.Drawing;
using ClipRay.App.Ocr;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Translation;

public enum SourceFontWeight
{
    Normal,
    SemiBold,
    Bold,
}

public enum SourceTextAlignment
{
    Left,
    Center,
    Right,
}

public enum SourceFontCategory
{
    SansSerif,
    Serif,
    Monospace,
}

public enum VisualStyleConfidence
{
    Low,
    Medium,
    High,
}

public sealed record SourceVisualStyle(
    Color ForegroundColor,
    double GlyphHeightPixels,
    double LineHeightPixels,
    SourceFontWeight FontWeight,
    SourceFontCategory FontCategory,
    bool IsItalic,
    SourceTextAlignment Alignment,
    double RotationDegrees,
    VisualStyleConfidence Confidence,
    double? EstimatedFontSizePixels = null)
{
    // First source baseline, relative to the owning OCR line/region's top.
    // This is typography evidence, not an absolute screen coordinate.
    public double? BaselineOffsetPixels { get; init; }
}

public static class SourceVisualStyleEstimator
{
    internal static SourceVisualStyle EstimatePhysicalLine(Bitmap source, OcrTextBlock line,
        IReadOnlyList<OcrTextBlock> siblings, Color backing) => EstimateRegion(source,
            new VisualTextRegion("observation", line.Text, [line], line.Bounds,
                VisualTextRole.Body, VisualStructureConfidence.Medium), siblings, backing);
    private const double MinimumInkDistance = 24;

    public static SourceVisualStyle EstimateRegion(
        Bitmap source,
        VisualTextRegion region,
        IReadOnlyList<OcrTextBlock> siblingBlocks,
        Color backing)
    {
        ArgumentNullException.ThrowIfNull(region);
        // A multiline region is already the semantic paragraph boundary. Using
        // unrelated buttons and metadata from the surrounding card here can turn
        // a left-aligned paragraph into a centered one.
        // Alignment belongs to this physical paragraph. Adjacent card labels
        // and metadata must not vote on the paragraph's anchor.
        var alignmentPeers = region.Lines;
        var styles = region.Lines
            // Alignment peers may deliberately exclude neighboring paragraphs;
            // pixel ownership still needs the original OCR lines around us.
            .Select(line => MeasureLine(source, line, alignmentPeers, siblingBlocks, backing))
            .ToArray();
        if (styles.Length == 0)
        {
            throw new ArgumentException("A visual text region must contain at least one OCR line.", nameof(region));
        }

        // Do not invent a blended color between distinct source styles. Color
        // spans already have separate geometry; use their dominant line color.
        var foreground = styles.GroupBy(static style => style.ForegroundColor.ToArgb())
            .OrderByDescending(static group => group.Count()).First().First().ForegroundColor;
        var glyphHeight = Median(styles.Select(static style => style.GlyphHeightPixels));
        var lineHeight = region.Lines.Count > 1
            ? Median(region.Lines.Zip(region.Lines.Skip(1), static (first, second) =>
                second.Bounds.Top - first.Bounds.Top))
            : Median(styles.Select(static style => style.LineHeightPixels));
        var weight = styles.GroupBy(static style => style.FontWeight).OrderByDescending(static group => group.Count()).First().Key;
        var category = styles.GroupBy(static style => style.FontCategory).OrderByDescending(static group => group.Count()).First().Key;
        var alignment = styles.GroupBy(static style => style.Alignment).OrderByDescending(static group => group.Count()).First().Key;
        if(region.Lines.Count == 1 && region.SceneContainer is null)
            alignment=SourceTextAlignment.Left;
        var confidence = styles.All(static style => style.Confidence == VisualStyleConfidence.Low)
            ? VisualStyleConfidence.Low
            : styles.Any(static style => style.Confidence == VisualStyleConfidence.High)
                ? VisualStyleConfidence.High
                : VisualStyleConfidence.Medium;

        // OCR rectangles and anti-aliasing are not reliable evidence for UI italics or
        // rotation. Preserve these only when a future detector has explicit line-level
        // consensus; ordinary screenshot text remains horizontal and non-italic.
        // EstimateCore already returns this exact glyphHeight / measured ink
        // ratio without rounding. Reuse that call-local result; empty-ink styles
        // have no estimate and still take the original measurement path below.
        return new SourceVisualStyle(
            foreground, glyphHeight, Math.Max(glyphHeight, lineHeight), weight, category,
            false, alignment, 0, confidence,
            Median(styles.Select((style,index) => style.EstimatedFontSizePixels
                ?? style.GlyphHeightPixels
                    / TranslationTextLayoutPolicy.MeasureSourceInkRatio(region.Lines[index].Text,style.FontCategory))))
        {
            BaselineOffsetPixels = styles[0].BaselineOffsetPixels is { } baseline
                ? region.Lines[0].Bounds.Top - region.Bounds.Top + baseline : null,
        };
    }

    private static SourceVisualStyle MeasureLine(Bitmap source, OcrTextBlock line,
        IReadOnlyList<OcrTextBlock> alignmentPeers, IReadOnlyList<OcrTextBlock> siblings, Color backing)
    {
        var sample = OwnedWordBounds(line, line, siblings);
        var cache = alignmentPeers.Count == 1 ? SourceMeasurementScope.Current?.SingleLines : null;
        var key = (source, line, sample, backing.ToArgb());
        if (cache is not null && cache.TryGetValue(key, out var cached)) return cached;
        var style = EstimateCore(source, line, alignmentPeers, backing, out _, out _, sample, measureRotation: false);
        cache?.TryAdd(key, style);
        return style;
    }

    public static SourceVisualStyle Estimate(
        Bitmap source,
        OcrTextBlock block,
        IReadOnlyList<OcrTextBlock> siblingBlocks,
        Color backing) => EstimateCore(source, block, siblingBlocks, backing, out _, out _,
            OwnedWordBounds(block, block, siblingBlocks));

    internal static SourceVisualStyle EstimateWordStyle(
        Bitmap source,
        OcrTextBlock block,
        IReadOnlyList<OcrTextBlock> siblingBlocks,
        Color backing,
        OcrTextBlock? parentLine = null,
        WordInkSampler? lineInk = null, SourceTextAlignment? knownAlignment = null)
    {
        var sampleBounds = OwnedWordBounds(block, parentLine, siblingBlocks);
        lineInk ??= new WordInkSampler(source);
        var style = EstimateCore(source, block, siblingBlocks, backing, out var candidates, out var localBacking,
            sampleBounds, parentLine is null ? null : block.Bounds, lineInk, measureRotation: false,
            alignmentOverride: knownAlignment ?? (parentLine is null ? null : EstimateAlignment(parentLine, siblingBlocks)));
        var isItalic = CanCheckWordItalic(block, style, backing)
            && HasConsistentWordItalic(localBacking.ToArgb() == backing.ToArgb()
                ? candidates : lineInk.Select(sampleBounds, block.Bounds, backing), block, style, backing);
        if (!isItalic) return style with { IsItalic = false, RotationDegrees = 0 };
        var upright = TranslationTextLayoutPolicy.MeasureSourceMetrics(block.Text, style.FontCategory, style.FontWeight);
        var italic = TranslationTextLayoutPolicy.MeasureSourceMetrics(block.Text, style.FontCategory, style.FontWeight, true);
        var size = style.GlyphHeightPixels / italic.InkHeightPerEm;
        var inkTop = style.BaselineOffsetPixels is { } baseline
            ? baseline - (upright.BaselinePerEm-upright.InkTopPerEm) * style.EstimatedFontSizePixels!.Value : (double?)null;
        return style with { IsItalic = true, RotationDegrees = 0, EstimatedFontSizePixels = size,
            BaselineOffsetPixels = inkTop + (italic.BaselinePerEm-italic.InkTopPerEm) * size };
    }

    private static ClipRay.Core.Geometry.PixelRect OwnedWordBounds(OcrTextBlock block,
        OcrTextBlock? parentLine, IReadOnlyList<OcrTextBlock> siblings)
    {
        if (parentLine is null) return block.Bounds;
        var parent = parentLine.Bounds;
        var center = parent.Top + parent.Height / 2;
        var top = block.Bounds.Top;
        var bottom = block.Bounds.Bottom;
        foreach (var peer in siblings)
        {
            // Separate columns and text on the same baseline do not bound this
            // line. Adjacent OCR line boxes can overlap vertically by padding.
            var bounds = peer.Bounds;
            if (Math.Min(bounds.Right, parent.Right) <= Math.Max(bounds.Left, parent.Left)) continue;
            var peerCenter = bounds.Top + bounds.Height / 2;
            if (Math.Abs(peerCenter - center) < Math.Min(bounds.Height, parent.Height) / 2) continue;
            var boundary = (center + peerCenter) / 2;
            if (peerCenter < center) top = Math.Max(top, boundary);
            else bottom = Math.Min(bottom, boundary);
        }
        // CTC edges can cut through a terminal glyph. Search the owning line,
        // then retain only ink components connected to pixels inside this word.
        return new(parent.Left, top, parent.Width, Math.Max(0, bottom - top));
    }

    internal sealed class WordInkSampler(Bitmap source)
    {
        private (Rectangle Area, int Backing) _sample;
        private List<InkPixel>? _ink;
        private int[] _indices = [];

        // Reuse a raster index for all words in a line. Positive entries are
        // one-based ink indices, negative ones have been visited for this word.
        // The output doubles as a breadth-first queue, preserving scan order.
        internal List<InkPixel> Select(PixelRect sampleBounds, PixelRect seedBounds, Color backing)
        {
            var area = ClipToBitmap(source, sampleBounds);
            var sample = (area, backing.ToArgb());
            if (_ink is null || _sample != sample)
            {
                _ink = ReadCandidates(source, area, backing);
                _indices = new int[checked(area.Width * area.Height)];
                for (var i = 0; i < _ink.Count; i++)
                {
                    var pixel = _ink[i];
                    _indices[(pixel.Y - area.Top) * area.Width + pixel.X - area.Left] = i + 1;
                }
                _sample = sample;
            }

            var output = new List<InkPixel>();
            void Visit(int x, int y)
            {
                ref var index = ref _indices[(y - area.Top) * area.Width + x - area.Left];
                if (index <= 0) return;
                output.Add(_ink[index - 1]);
                index = -index;
            }

            var left = (int)Math.Ceiling(Math.Max(seedBounds.Left, area.Left));
            var top = (int)Math.Ceiling(Math.Max(seedBounds.Top, area.Top));
            var right = (int)Math.Ceiling(Math.Min(seedBounds.Right, area.Right));
            var bottom = (int)Math.Ceiling(Math.Min(seedBounds.Bottom, area.Bottom));
            var head = 0;
            for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
            {
                Visit(x, y);
                while (head < output.Count)
                {
                    var pixel = output[head++];
                    for (var row = Math.Max(area.Top, pixel.Y - 1); row <= Math.Min(area.Bottom - 1, pixel.Y + 1); row++)
                    for (var col = Math.Max(area.Left, pixel.X - 1); col <= Math.Min(area.Right - 1, pixel.X + 1); col++)
                        Visit(col, row);
                }
            }
            foreach (var pixel in output)
            {
                ref var index = ref _indices[(pixel.Y - area.Top) * area.Width + pixel.X - area.Left];
                index = -index;
            }
            return output;
        }
    }

    private static SourceVisualStyle EstimateCore(
        Bitmap source,
        OcrTextBlock block,
        IReadOnlyList<OcrTextBlock> siblingBlocks,
        Color backing,
        out List<InkPixel> candidates,
        out Color sampledBacking,
        ClipRay.Core.Geometry.PixelRect? sampleBounds = null,
        ClipRay.Core.Geometry.PixelRect? recognizedWordBounds = null,
        WordInkSampler? wordInk = null,
        bool measureRotation = true, SourceTextAlignment? alignmentOverride = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(siblingBlocks);

        var matureBacking = MortSourceColorAdapter.FindBackground(source, block);
        // Tight OCR boxes can put a dense stem on every sampled inner edge.
        // Do not let that reverse foreground/background against the independently
        // sampled backing outside the text rectangle.
        // A rounded button's outside ring can be the page color. Require the
        // independently certified replacement substrate to agree before accepting
        // a different local background; otherwise its fill becomes giant glyph ink.
        var localBacking = backing;
        var certifiedDifferentBacking = false;
        if (matureBacking is { } background)
        {
            if (ColorDistance(background, backing) <= 24) localBacking = background;
            else if (ColorDistance(background, TextReplacementMask.SampleBacking(source, block.Bounds)) <= 24)
            {
                localBacking = background;
                certifiedDifferentBacking = true;
            }
        }
        sampledBacking = localBacking;
        var area = sampleBounds ?? block.Bounds;
        candidates = wordInk is not null && recognizedWordBounds is { } seedBounds
            ? wordInk.Select(area, seedBounds, localBacking) : ReadCandidates(source, area, localBacking);
        candidates = SelectTextLineBand(candidates, block);
        var alignment = alignmentOverride ?? EstimateAlignment(block, siblingBlocks);
        var fontCategory = EstimateFontCategory(block);
        if (candidates.Count == 0)
        {
            return new SourceVisualStyle(
                ChooseContrastForeground(backing),
                Math.Max(1, block.Bounds.Height * 0.72),
                Math.Max(1, block.Bounds.Height),
                SourceFontWeight.Normal,
                fontCategory,
                false,
                alignment,
                0,
                VisualStyleConfidence.Low);
        }

        var foreground = SelectDominantForeground(candidates, localBacking, out var ambiguousForeground, out var subpixel);
        // A ClearType stroke has complementary color fringes on its two sides.
        // Those pixels still belong to the same glyph, including its endpoints.
        var stable = subpixel ? candidates.ToArray() : candidates.Where(pixel => !IsMateriallyDifferentHue(
            foreground, pixel.Color, localBacking)).ToArray();
        if (stable.Length < 4) stable = candidates.OrderByDescending(pixel => pixel.Distance).Take(4).ToArray();

        var minX = stable.Min(static pixel => pixel.X);
        var maxX = stable.Max(static pixel => pixel.X);
        var minY = stable.Min(static pixel => pixel.Y);
        var maxY = stable.Max(static pixel => pixel.Y);
        var glyphWidth = Math.Max(1, maxX - minX + 1);
        var geometryHeight = Math.Max(1, maxY - minY + 1);
        // A colored control surface is independent backing evidence. Symmetric
        // substantial gutters around its actual ink certify a centered label;
        // a tight ordinary OCR rectangle has no such gutters.
        var leftGutter = minX - block.Bounds.Left;
        var rightGutter = block.Bounds.Right - maxX - 1;
        if (certifiedDifferentBacking
            && Math.Max(localBacking.R, Math.Max(localBacking.G, localBacking.B))
                - Math.Min(localBacking.R, Math.Min(localBacking.G, localBacking.B)) >= 48
            && Math.Min(leftGutter, rightGutter) >= geometryHeight / 2d
            && Math.Abs(leftGutter - rightGutter) <= 2)
            alignment = SourceTextAlignment.Center;
        // A tight OCR rectangle is normal for a line without word boxes too.
        // Missing optional word metadata is not evidence of an adjacent badge.
        var glyphHeight = geometryHeight;
        var blockArea = Math.Max(1, block.Bounds.Width * block.Bounds.Height);
        var foregroundDistance=Math.Max(1,ColorDistance(foreground,localBacking));
        var inkCoverage = stable.Sum(pixel=>Math.Min(1,pixel.Distance/foregroundDistance)) / blockArea;
        var sourceSize=glyphHeight / TranslationTextLayoutPolicy.MeasureSourceInkRatio(block.Text, fontCategory);
        var weight = inkCoverage >= 0.32 ? SourceFontWeight.Bold
            : inkCoverage >= 0.18 ? SourceFontWeight.SemiBold : SourceFontWeight.Normal;
        if(block.Words.Count>0 && block.Text.Any(char.IsLetterOrDigit))
        {
            // Area / OCR-box area confuses dense glyphs (a, an, I) with bold.
            // Compare coverage with the SAME normal glyphs at the measured scale
            // instead. Antialiased coverage counts fractionally, not as solid ink.
            var mode = !subpixel ? ReferenceRasterMode.Grayscale
                : foreground.G > localBacking.G ? ReferenceRasterMode.LightOnDark : ReferenceRasterMode.DarkOnLight;
            var expectedArea = NormalGlyphArea(block.Text, fontCategory, sourceSize, glyphHeight, mode);
            if(expectedArea>0)
            {
                var density=inkCoverage*blockArea/expectedArea;
                weight=density>=1.45 ? SourceFontWeight.Bold
                    : density>=1.18 ? SourceFontWeight.SemiBold : SourceFontWeight.Normal;
            }
        }
        var confidence = ambiguousForeground
            ? VisualStyleConfidence.Low
            : stable.Length >= 6 && geometryHeight >= 3
                ? VisualStyleConfidence.High
                : VisualStyleConfidence.Medium;
        var rotation = measureRotation ? EstimateRotation(stable, glyphWidth, geometryHeight) : 0;
        // A silhouette/shear guess is not word-consensus evidence. Measuring an
        // italic face here and later clearing IsItalic changes the em/ink ratio
        // beneath the final source size and baseline. Word style owns italics.
        var isItalic = false;

        var metrics = TranslationTextLayoutPolicy.MeasureSourceMetrics(block.Text,
            fontCategory, weight, isItalic);
        sourceSize = glyphHeight / metrics.InkHeightPerEm;

        return new SourceVisualStyle(
            foreground,
            glyphHeight,
            Math.Max(glyphHeight, block.Bounds.Height),
            weight,
            fontCategory,
            isItalic,
            alignment,
            rotation,
            confidence,
            sourceSize)
        {
            BaselineOffsetPixels = minY - block.Bounds.Top
                + (metrics.BaselinePerEm - metrics.InkTopPerEm) * sourceSize,
        };
    }

    internal static bool HasConsistentWordItalic(Bitmap source,OcrTextBlock block,
        SourceVisualStyle style,Color backing)
    {
        if (!CanCheckWordItalic(block, style, backing)) return false;
        return HasConsistentWordItalic(ReadCandidates(source, block.Bounds, backing), block, style, backing);
    }

    private static bool CanCheckWordItalic(OcrTextBlock block, SourceVisualStyle style, Color backing) =>
        style.Confidence == VisualStyleConfidence.High && block.Text.Any(char.IsLetter)
        && style.GlyphHeightPixels >= 6 && ColorDistance(style.ForegroundColor, backing) >= MinimumInkDistance;

    private static bool HasConsistentWordItalic(IReadOnlyList<InkPixel> candidates, OcrTextBlock block,
        SourceVisualStyle style, Color backing)
    {
        var contrast=ColorDistance(style.ForegroundColor,backing);
        var ink=candidates
            .Where(pixel=>pixel.Distance>=contrast*.55
                && !IsMateriallyDifferentHue(style.ForegroundColor,pixel.Color,backing))
            .Select(pixel=>(pixel.X,pixel.Y)).ToHashSet();
        var components=new List<(double Shear,int Bottom)>();
        while(ink.Count>0)
        {
            var first=ink.First();
            var pending=new Queue<(int X,int Y)>();
            var glyph=new List<(int X,int Y)>();
            pending.Enqueue(first);ink.Remove(first);
            while(pending.TryDequeue(out var pixel))
            {
                glyph.Add(pixel);
                for(var dy=-1;dy<=1;dy++) for(var dx=-1;dx<=1;dx++)
                {
                    var neighbor=(pixel.X+dx,pixel.Y+dy);
                    if(ink.Remove(neighbor)) pending.Enqueue(neighbor);
                }
            }
            var height=glyph.Max(pixel=>pixel.Y)-glyph.Min(pixel=>pixel.Y)+1;
            var width=glyph.Max(pixel=>pixel.X)-glyph.Min(pixel=>pixel.X)+1;
            // Dots and punctuation are not independent full glyph evidence.
            if(height<style.GlyphHeightPixels*.4 || height<6 || width<2) continue;
            var rows=glyph.GroupBy(pixel=>pixel.Y).OrderBy(row=>row.Key)
                .Select(row=>(Left:row.Min(pixel=>pixel.X),Right:row.Max(pixel=>pixel.X))).ToArray();
            var band=Math.Max(2,rows.Length/3);
            var left=rows.Take(band).Average(row=>row.Left)-rows.TakeLast(band).Average(row=>row.Left);
            var right=rows.Take(band).Average(row=>row.Right)-rows.TakeLast(band).Average(row=>row.Right);
            // A/P/a silhouettes change one edge. Italic stems shift BOTH edges
            // consistently, beyond a pixel of rasterization uncertainty.
            var shear=left>1 && right>1 ? (left+right)/(2*height) : 0;
            components.Add((shear,glyph.Max(pixel=>pixel.Y)));
        }
        if(components.Count<3 || components.Max(item=>item.Bottom)-components.Min(item=>item.Bottom)>1)
            return false;
        var votes=components.Where(item=>item.Shear is >=.10 and <=.45).ToArray();
        return votes.Length>=3 && votes.Length>=components.Count*.75
            && votes.Max(item=>item.Shear)-votes.Min(item=>item.Shear)<=.12;
    }

    private static double NormalGlyphArea(string text, SourceFontCategory category, double size, double glyphHeight, ReferenceRasterMode mode)
    {
        // Compare raster coverage with raster coverage. Vector outline area
        // misses hinting/grid fitting and systematically calls small regular UI
        // text semibold. Both common sans families are plausible source evidence;
        // a denser regular face must not become evidence of a heavier weight.
        var families = category switch {
            SourceFontCategory.Monospace => new[] { "Consolas" },
            SourceFontCategory.Serif => new[] { "Georgia" },
            _ => new[] { "Segoe UI", "Arial" }};
        return families.Max(family =>
        {
            var first = NormalRasterArea(text, family, size, mode);
            if (first.Height <= 0) return 0;
            // WPF outline metrics infer an em size; the screenshot is hinted
            // raster ink. At small sizes even one row of difference materially
            // changes a short word's density. Match the reference ink height
            // before treating its coverage as weight evidence.
            var matched = NormalRasterArea(text, family, size * glyphHeight / first.Height, mode);
            return matched.Height <= 0 ? 0 : matched.Area * Math.Pow(glyphHeight / matched.Height, 2);
        });
    }

    private static (double Area, double Height) NormalRasterArea(string text, string family, double size, ReferenceRasterMode mode)
    {
        var cache = SourceMeasurementScope.Current;
        var key = (text, family, size, mode);
        if (cache is not null && cache.Rasters.TryGetValue(key, out var measured)) return measured;
        var started = TranslationPipelineTrace.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        using var ownedRaster = cache is null ? new ReferenceRaster() : null;
        var (pixels, width, height) = (cache?.Raster ?? ownedRaster!).Draw(text, family, size, mode);
        var area = 0d;
        var top = height;
        var bottom = -1;
        for (var index = 0; index < pixels.Length; index++)
        {
            var rgb = mode == ReferenceRasterMode.LightOnDark ? pixels[index] : ~pixels[index];
            var red = (rgb >> 16) & 255;
            var coverage = red / 255d;
            if (mode != ReferenceRasterMode.Grayscale)
            {
                // Use the same normalized RGB distance as the observed strokes.
                var green = (rgb >> 8) & 255;
                var blue = rgb & 255;
                coverage = Math.Sqrt((red * red + green * green + blue * blue) / 3d) / 255d;
            }
            area += coverage;
            // Source ReadCandidates uses the same minimum contrast cutoff.
            if (coverage * 255 < MinimumInkDistance) continue;
            top = Math.Min(top, index / width);
            bottom = Math.Max(bottom, index / width);
        }
        var result = (area, bottom < top ? 0 : bottom - top + 1);
        cache?.Rasters.TryAdd(key, result);
        if (started != 0) TranslationPipelineTrace.Record("source_raster_measurement", new {
            Text = text, Family = family, Size = size,
            Milliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds });
        return result;
    }

    // OCR rectangles include padding and can overlap the preceding account row
    // or the following paragraph. A union of all same-colored pixels measures
    // two baselines as one large glyph. Find the row supported across the text,
    // then keep its continuous ink band, including its weaker ascenders/dots.
    private static List<InkPixel> SelectTextLineBand(List<InkPixel> pixels, OcrTextBlock block)
    {
        if (pixels.Count < 8) return pixels;
        var rows = pixels.GroupBy(pixel => pixel.Y).OrderBy(row => row.Key)
            .Select(row => (Y: row.Key, Count: row.Count())).ToArray();
        var peak = rows.Max(row => row.Count);
        var bands = new List<(int Top, int Bottom, int Support)>();
        var top = rows[0].Y;
        var bottom = top;
        var support = 0;
        foreach (var row in rows)
        {
            if (row.Y - bottom > 3)
            {
                bands.Add((top, bottom, support));
                top = row.Y;
                support = 0;
            }
            bottom = row.Y;
            // Population chooses a baseline, but must never define its ink
            // boundary: a regular line's ascenders and descenders can have
            // fewer than 15% of the pixels in its x-height rows.
            if (row.Count >= Math.Max(2, peak * .15)) support += row.Count;
        }
        bands.Add((top, bottom, support));
        if (bands.Count == 1) return pixels;
        var winner = bands.OrderByDescending(band => band.Support)
            .ThenBy(band => Math.Abs((band.Top + band.Bottom) / 2d
                - (block.Bounds.Top + block.Bounds.Height / 2))).First();
        // Dots and accents are disconnected from their stems. A fixed empty-row
        // cutoff splits an ordinary "is" at larger UI scales and then mistakes
        // its remaining x-height for the whole font. Reattach a small upper mark
        // only when its columns belong to ink in the winning band. A neighboring
        // text baseline has full-height letters rather than this mark/stem shape.
        var winnerHeight = winner.Bottom - winner.Top + 1;
        var stemColumns = pixels.Where(pixel => pixel.Y >= winner.Top && pixel.Y <= winner.Bottom)
            .Select(pixel => pixel.X).ToHashSet();
        var ownedTop = winner.Top;
        foreach (var band in bands.Where(band => band.Bottom < winner.Top))
        {
            var markHeight = band.Bottom - band.Top + 1;
            var gap = winner.Top - band.Bottom - 1;
            if (markHeight > winnerHeight / 2d || gap > winnerHeight / 2d) continue;
            var marks = pixels.Where(pixel => pixel.Y >= band.Top && pixel.Y <= band.Bottom).ToArray();
            // A dot/accent has a stem below it, allowing a one-pixel raster edge.
            var supported = marks.Count(pixel => stemColumns.Contains(pixel.X)
                || stemColumns.Contains(pixel.X - 1) || stemColumns.Contains(pixel.X + 1));
            if (supported < marks.Length * .75) continue;
            ownedTop = Math.Min(ownedTop, band.Top);
        }
        return pixels.Where(pixel => pixel.Y >= ownedTop - 1 && pixel.Y <= winner.Bottom + 1).ToList();
    }

    private static Rectangle ClipToBitmap(Bitmap source, PixelRect bounds)
    {
        var left = Math.Clamp((int)Math.Floor(bounds.Left), 0, source.Width);
        var top = Math.Clamp((int)Math.Floor(bounds.Top), 0, source.Height);
        var right = Math.Clamp((int)Math.Ceiling(bounds.Right), left, source.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom), top, source.Height);
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    private static List<InkPixel> ReadCandidates(Bitmap source, PixelRect bounds, Color backing) =>
        ReadCandidates(source, ClipToBitmap(source, bounds), backing);

    private static List<InkPixel> ReadCandidates(Bitmap source, Rectangle area, Color backing)
    {
        var pixels = new List<InkPixel>();
        var colors = BitmapPixelRegion.ReadArgb(source, area);
        var offset = 0;
        var minimumSquaredDistance = MinimumInkDistance * MinimumInkDistance;
        for (var y = area.Top; y < area.Bottom; y++)
        for (var x = area.Left; x < area.Right; x++)
        {
            var argb = colors[offset++];
            var red = ((argb >> 16) & 255) - backing.R;
            var green = ((argb >> 8) & 255) - backing.G;
            var blue = (argb & 255) - backing.B;
            var squaredDistance = red * red + green * green + blue * blue;
            if (squaredDistance >= minimumSquaredDistance)
                pixels.Add(new InkPixel(x, y, Color.FromArgb(argb), Math.Sqrt(squaredDistance)));
        }
        return pixels;
    }

    private struct PaintBucket
    {
        internal int Count, Code;
        internal double TotalDistance;
        internal long Red, Green, Blue;
        internal readonly double Mean => TotalDistance / Count;
        internal readonly Color Seed => Color.FromArgb((int)Math.Round(Red / (double)Count),
            (int)Math.Round(Green / (double)Count), (int)Math.Round(Blue / (double)Count));
    }

    private static Color SelectDominantForeground(List<InkPixel> candidates, Color backing,
        out bool ambiguous, out bool subpixel)
    {
        subpixel = SubpixelInk.TryMeasure(candidates, static pixel => pixel.Color, backing,
            out var paint, out var strongestDistance);
        if (subpixel)
        {
            ambiguous = false;
            return paint;
        }
        var minimumDistance = Math.Max(40, strongestDistance * .35);
        var bins = new Dictionary<int, PaintBucket>();
        static int Bin(Color c) => (c.R / 24 * 11 + c.G / 24) * 11 + c.B / 24;
        var eligible = 0;
        foreach (var pixel in candidates)
        {
            if (pixel.Distance < minimumDistance) continue;
            var color = pixel.Color;
            var code = Bin(color);
            ref var bin = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(bins, code, out _);
            bin.Code = code;
            bin.Red += color.R; bin.Green += color.G; bin.Blue += color.B;
            bin.Count++;
            bin.TotalDistance += pixel.Distance;
            eligible++;
        }

        if (eligible < 4)
        {
            var small = candidates.OrderByDescending(static pixel => pixel.Distance)
                .Take(Math.Clamp(candidates.Count / 4, 4, 64)).ToArray();
            var ink = MostFrequent(small);
            ambiguous = small.Average(pixel => ColorDistance(pixel.Color, ink)) > 48;
            return ink;
        }

        // Rank bins by population and contrast, then look for supported cores
        // in decreasing contrast order. Avoid allocating one array per shade.
        var shades = bins.Values.Select(bin => (bin.Code, bin.Seed, Score: bin.Count * Math.Sqrt(bin.Mean), bin.Mean))
            .OrderByDescending(static shade => shade.Score).ThenByDescending(static shade => shade.Mean)
            .ToArray();
        var dominant = shades[0];
        ambiguous = shades.Skip(1).Any(shade => shade.Score >= dominant.Score * .55
            && IsMateriallyDifferentHue(dominant.Seed, shade.Seed, backing));
        var winner = dominant.Code;
        var minimumSupport = (int)Math.Ceiling(Math.Max(4, eligible * .02));
        foreach (var shade in shades.OrderByDescending(shade => ColorDistanceSquared(shade.Seed, backing)))
        {
            if (IsMateriallyDifferentHue(dominant.Seed, shade.Seed, backing)
                || !HasCoreSupport(candidates, shade.Seed, minimumSupport, minimumDistance)) continue;
            winner = shade.Code;
            break;
        }
        // Neighbor shades certify support only. Choose the modal exact color
        // inside the winning bin, never an average between paint and backing.
        var foreground = MostFrequent(candidates.Where(pixel => pixel.Distance >= minimumDistance && Bin(pixel.Color) == winner));
        return foreground;
    }

    private static Color MostFrequent(IEnumerable<InkPixel> pixels)
    {
        var colors = new Dictionary<int, (int Count, double Total)>();
        foreach (var pixel in pixels)
        {
            ref var entry = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(
                colors, pixel.Color.ToArgb(), out _);
            entry.Count++;
            entry.Total += pixel.Distance;
        }
        var paint = Color.Empty;
        var bestCount = 0;
        var bestTotal = 0d;
        foreach (var (argb, entry) in colors)
        {
            // Equal counts have equal denominators when comparing means.
            if (entry.Count < bestCount || (entry.Count == bestCount && entry.Total <= bestTotal)) continue;
            bestCount = entry.Count;
            bestTotal = entry.Total;
            paint = Color.FromArgb(argb);
        }
        return paint;
    }

    private static bool HasCoreSupport(List<InkPixel> pixels, Color seed, int minimumSupport, double minimumDistance)
    {
        var count = 0;
        var firstX = 0;
        var firstY = 0;
        var spansColumns = false;
        var spansRows = false;
        foreach (var pixel in pixels)
        {
            if (pixel.Distance < minimumDistance || ColorDistanceSquared(pixel.Color, seed) > 36 * 36) continue;
            if (count == 0)
            {
                firstX = pixel.X;
                firstY = pixel.Y;
            }
            count++;
            spansColumns |= pixel.X != firstX;
            spansRows |= pixel.Y != firstY;
            if (count >= minimumSupport && spansColumns && spansRows) return true;
        }
        return false;
    }

    private static bool IsMateriallyDifferentHue(Color first, Color second, Color backing)
    {
        if (ColorDistanceSquared(first, second) < 72 * 72) return false;
        var firstRed = first.R - backing.R;
        var firstGreen = first.G - backing.G;
        var firstBlue = first.B - backing.B;
        var secondRed = second.R - backing.R;
        var secondGreen = second.G - backing.G;
        var secondBlue = second.B - backing.B;
        var firstLength = Math.Sqrt(firstRed * firstRed + firstGreen * firstGreen + firstBlue * firstBlue);
        var secondLength = Math.Sqrt(secondRed * secondRed + secondGreen * secondGreen + secondBlue * secondBlue);
        if (firstLength < 1 || secondLength < 1) return false;
        var cosine = (firstRed * secondRed + firstGreen * secondGreen + firstBlue * secondBlue)
            / (firstLength * secondLength);
        return cosine < 0.96;
    }

    private static SourceTextAlignment EstimateAlignment(OcrTextBlock block, IReadOnlyList<OcrTextBlock> siblings)
    {
        var nearby = siblings.Where(candidate =>
        {
            var verticalDistance = Math.Abs(
                candidate.Bounds.Top + candidate.Bounds.Height / 2
                - (block.Bounds.Top + block.Bounds.Height / 2));
            return verticalDistance <= Math.Max(candidate.Bounds.Height, block.Bounds.Height) * 8;
        }).ToArray();
        // Partial horizontal overlap can mix a search field or the right half
        // of another line into this column. Compare local edge/center anchors
        // separately, then prefer the anchor supported by the most peers.
        var tolerance = Math.Max(8, block.Bounds.Height * 1.5);
        var leftPeers = nearby.Where(candidate =>
            Math.Abs(candidate.Bounds.Left - block.Bounds.Left) <= tolerance).ToArray();
        var rightPeers = nearby.Where(candidate =>
            Math.Abs(candidate.Bounds.Right - block.Bounds.Right) <= tolerance).ToArray();
        var center = block.Bounds.Left + block.Bounds.Width / 2;
        var centerTolerance = Math.Max(8, block.Bounds.Height * 0.75);
        var centerPeers = nearby.Where(candidate =>
            Math.Abs(candidate.Bounds.Left + candidate.Bounds.Width / 2 - center) <= centerTolerance).ToArray();
        var count = Math.Max(leftPeers.Length, Math.Max(rightPeers.Length, centerPeers.Length));
        if (count < 2) return SourceTextAlignment.Left;

        var leftSpread = leftPeers.Length >= 2
            ? Spread(leftPeers.Select(static item => item.Bounds.Left)) : double.PositiveInfinity;
        var rightSpread = rightPeers.Length >= 2
            ? Spread(rightPeers.Select(static item => item.Bounds.Right)) : double.PositiveInfinity;
        var centerSpread = centerPeers.Length >= 2
            ? Spread(centerPeers.Select(static item => item.Bounds.Left + item.Bounds.Width / 2))
            : double.PositiveInfinity;
        // One extra account row can accidentally match a heading's center while
        // several labels share its exact left edge. Prefer that tight local edge
        // over a larger but loosely scattered center/right peer set.
        if (leftPeers.Length >= 3 && leftPeers.Length >= count - 1
            && leftSpread + Math.Max(4, block.Bounds.Height * .2)
                < Math.Min(rightSpread, centerSpread))
            return SourceTextAlignment.Left;
        if (leftPeers.Length != count) leftSpread = double.PositiveInfinity;
        if (rightPeers.Length != count) rightSpread = double.PositiveInfinity;
        if (centerPeers.Length != count) centerSpread = double.PositiveInfinity;
        if (centerSpread + 1 < leftSpread && centerSpread + 1 < rightSpread)
            return SourceTextAlignment.Center;
        if (rightSpread + 1 < leftSpread && rightSpread + 1 <= centerSpread)
            return SourceTextAlignment.Right;
        return double.IsFinite(leftSpread) ? SourceTextAlignment.Left
            : double.IsFinite(centerSpread) ? SourceTextAlignment.Center
            : SourceTextAlignment.Right;
    }

    private static SourceFontCategory EstimateFontCategory(OcrTextBlock block)
    {
        // CTC/word boxes locate recognized text; some engines distribute their
        // widths proportionally to character count. That is not typeface
        // evidence. A false monospace inference changes CJK glyphs and even the
        // estimated source size. Use the ordinary UI family until an actual
        // typeface observation exists; explicit SourceVisualStyle categories
        // remain supported by the renderer.
        return SourceFontCategory.SansSerif;
    }

    private static double EstimateRotation(IReadOnlyList<InkPixel> pixels, int glyphWidth, int glyphHeight)
    {
        if (pixels.Count < 12 || glyphWidth < glyphHeight * 2) return 0;
        var meanX = pixels.Average(static pixel => (double)pixel.X);
        var meanY = pixels.Average(static pixel => (double)pixel.Y);
        var varianceX = pixels.Average(pixel => Math.Pow(pixel.X - meanX, 2));
        var varianceY = pixels.Average(pixel => Math.Pow(pixel.Y - meanY, 2));
        var covariance = pixels.Average(pixel => (pixel.X - meanX) * (pixel.Y - meanY));
        if (varianceX <= varianceY) return 0;
        var angle = 0.5 * Math.Atan2(2 * covariance, varianceX - varianceY) * 180 / Math.PI;
        return Math.Abs(angle) is >= 2 and <= 30 ? angle : 0;
    }

    private static bool EstimateItalicShear(IReadOnlyList<InkPixel> pixels, int minY, int maxY)
    {
        var height = maxY - minY + 1;
        if (height < 6) return false;
        var rows = pixels.GroupBy(static pixel => pixel.Y)
            .Select(static row => (Y: row.Key, Left: row.Min(static pixel => pixel.X)))
            .OrderBy(static row => row.Y)
            .ToArray();
        if (rows.Length < 6) return false;
        var third = Math.Max(2, rows.Length / 3);
        var topLeft = rows.Take(third).Average(static row => row.Left);
        var bottomLeft = rows.TakeLast(third).Average(static row => row.Left);
        var shear = (topLeft - bottomLeft) / height;
        return Math.Abs(shear) is >= 0.12 and <= 0.6;
    }

    private static double Spread(IEnumerable<double> values)
    {
        var array = values.ToArray();
        return array.Length == 0 ? double.PositiveInfinity : array.Max() - array.Min();
    }

    private static double Median(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        if (ordered.Length == 0) return 0;
        var middle = ordered.Length / 2;
        return ordered.Length % 2 == 0
            ? (ordered[middle - 1] + ordered[middle]) / 2
            : ordered[middle];
    }

    private static Color ChooseContrastForeground(Color backing) =>
        0.2126 * backing.R + 0.7152 * backing.G + 0.0722 * backing.B < 140 ? Color.White : Color.Black;

    private static double ColorDistance(Color first, Color second) => Math.Sqrt(ColorDistanceSquared(first, second));

    private static int ColorDistanceSquared(Color first, Color second)
    {
        var red = first.R - second.R;
        var green = first.G - second.G;
        var blue = first.B - second.B;
        return red * red + green * green + blue * blue;
    }

    internal sealed record InkPixel(int X, int Y, Color Color, double Distance);
}
