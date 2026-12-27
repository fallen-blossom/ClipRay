using System.Drawing;
using ClipRay.App.Ocr;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.PdfFonts;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis;

namespace ClipRay.App.Translation;

/// <summary>Adapts real OCR words to PdfPig's spatial paragraph segmentation.
/// Proven display cells and whitespace columns remain hard ownership boundaries.</summary>
internal static class ScreenParagraphSegmenter
{
    public static IReadOnlyList<IReadOnlyList<OcrTextBlock>> Group(IReadOnlyList<OcrTextBlock> lines,
        IReadOnlyDictionary<OcrTextBlock, int> columns, ISet<OcrTextBlock> isolated, Bitmap? source,
        Dictionary<OcrTextBlock, (SourceVisualStyle Style, Color Backing)> appearance)
    {
        var output = lines.Where(isolated.Contains).Select(line => (IReadOnlyList<OcrTextBlock>)new[] { line }).ToList();
        var height = source?.Height ?? lines.Max(line => line.Bounds.Bottom) + 1;
        (SourceVisualStyle Style, Color Backing) Appearance(OcrTextBlock line)
        {
            if (appearance.TryGetValue(line, out var measured)) return measured;
            var backing = Backing(source!, line);
            measured = (SourceVisualStyleEstimator.EstimatePhysicalLine(source!, line, lines, backing), backing);
            appearance.Add(line, measured);
            return measured;
        }
        bool Occupied(OcrTextBlock first, OcrTextBlock next) => lines.Any(obstacle =>
            !ReferenceEquals(obstacle, first) && !ReferenceEquals(obstacle, next)
            && obstacle.Bounds.Top > first.Bounds.Top && obstacle.Bounds.Top < next.Bounds.Top
            && obstacle.Bounds.Right > Math.Max(first.Bounds.Left, next.Bounds.Left)
            && obstacle.Bounds.Left < Math.Min(first.Bounds.Right, next.Bounds.Right));
        var flows = new List<List<OcrTextBlock>>();
        foreach (var column in lines.Where(line => !isolated.Contains(line))
                     .GroupBy(line => columns.GetValueOrDefault(line, -1)))
        {
            List<OcrTextBlock>? flow = null;
            foreach (var line in column.OrderBy(l => l.Bounds.Top).ThenBy(l => l.Bounds.Left))
            {
                if (flow is null || Occupied(flow[^1], line)
                    || line.Bounds.Top <= flow[^1].Bounds.Top
                    || source is null && HasParagraphBreak(flow[^1], line)
                    || source is not null && !ContinuousSurface(source, flow[^1], line, Appearance(flow[^1]), Appearance(line)))
                { flow = []; flows.Add(flow); }
                flow.Add(line);
            }
        }
        foreach (var column in flows)
        {
            // A flow of one physical line has no inter-line spacing or other
            // line to join. Keep the original without running Docstrum.
            if (column.Count == 1)
            {
                output.Add(column);
                continue;
            }
            var owner = new Dictionary<Word, OcrTextBlock>();
            foreach (var line in column)
            {
                var words = line.Words.Count > 0 ? line.Words : [new OcrWord(line.Text, line.Bounds)];
                foreach (var word in words)
                {
                    var b = word.Bounds;
                    if (string.IsNullOrWhiteSpace(word.Text) || b.IsEmpty) continue;
                    var box = new PdfRectangle(b.Left, height - b.Bottom, b.Right, height - b.Top);
                    var letter = new Letter(word.Text, box, box,
                        new PdfPoint(b.Left, height - b.Bottom), new PdfPoint(b.Right, height - b.Bottom),
                        b.Width, b.Height, new FontDetails("OCR-proxy", false, 500, false),
                        TextRenderingMode.Fill, GrayColor.Black, GrayColor.Black, b.Height, 0);
                    owner.Add(new Word([letter]), line);
                }
            }
            var membership = new Dictionary<OcrTextBlock, HashSet<int>>(ReferenceEqualityComparer.Instance);
            // OCR already owns physical lines. Do not ask a PDF word-to-line
            // stage to rediscover them from padded screen word rectangles.
            var physicalLines = column.Select(line => new TextLine(owner.Where(pair =>
                ReferenceEquals(pair.Value, line)).Select(pair => pair.Key).ToArray())).ToArray();
            var options = new DocstrumBoundingBoxes.DocstrumBoundingBoxesOptions();
            DocstrumBoundingBoxes.GetSpacingEstimation(owner.Keys.ToArray(), options.WithinLineBounds,
                options.WithinLineBinSize, options.BetweenLineBounds, options.BetweenLineBinSize, 1,
                out _, out var between);
            var lineHeight = column.Select(line => line.Bounds.Height).Order().ElementAt(column.Count / 2);
            if (!double.IsFinite(between) || between <= 0) between = lineHeight;
            var blocks = DocstrumBoundingBoxes.GetStructuralBlocks(physicalLines,
                Math.Min(between, lineHeight) * options.BetweenLineMultiplier,
                options.AngularDifferenceBounds, options.Epsilon, options.LineSeparator, 1).ToList();
            for (var i = 0; i < blocks.Count; i++)
                foreach (var word in blocks[i].TextLines.SelectMany(line => line.Words))
                {
                    if (!owner.TryGetValue(word, out var line)) continue;
                    if (!membership.TryGetValue(line, out var ids)) membership[line] = ids = [];
                    ids.Add(i);
                }
            // An OCR physical line is never split to obey a proposed block. If
            // the proposal is ambiguous, retain that line as an Unknown flow.
            var groups = new List<List<OcrTextBlock>>();
            foreach (var line in column.OrderBy(l => l.Bounds.Top).ThenBy(l => l.Bounds.Left))
            {
                var group = groups.LastOrDefault(g => membership.TryGetValue(line, out var a) && a.Count == 1
                    && membership.TryGetValue(g[^1], out var b) && b.SetEquals(a)
                    && !Occupied(g[^1], line));
                if (group is null) groups.Add([line]); else group.Add(line);
            }
            output.AddRange(groups);
        }
        return output.OrderBy(g => g.Min(l => l.Bounds.Top)).ThenBy(g => g.Min(l => l.Bounds.Left)).ToArray();
    }

    // Without a bitmap, Docstrum can learn the paragraph gap itself as
    // normal line spacing. Guard blank rows and a new indent after a sentence.
    // Variable line lengths and a right-aligned margin alone prove neither.
    private static bool HasParagraphBreak(OcrTextBlock first, OcrTextBlock next)
    {
        var a = first.Bounds;
        var b = next.Bounds;
        var height = Math.Max(a.Height, b.Height);
        if (b.Top - a.Bottom > height * .65) return true;
        return Math.Abs(b.Left - a.Left) > height && Math.Abs(b.Right - a.Right) > height * .5
            && first.Text.TrimEnd().LastOrDefault() is '.' or '?' or '!' or '。' or '？' or '！';
    }

    private static bool ContinuousSurface(Bitmap source, OcrTextBlock first, OcrTextBlock next,
        (SourceVisualStyle Style, Color Backing) firstAppearance,
        (SourceVisualStyle Style, Color Backing) nextAppearance)
    {
        // PdfPig supplies spacing and direction decisions. Host guards protect
        // real UI surfaces and typography changes absent from PDF geometry.
        var (a, firstBacking) = firstAppearance;
        var (b, nextBacking) = nextAppearance;
        var color = Math.Abs(a.ForegroundColor.R - b.ForegroundColor.R)
            + Math.Abs(a.ForegroundColor.G - b.ForegroundColor.G) + Math.Abs(a.ForegroundColor.B - b.ForegroundColor.B);
        var resolution = Math.Max(ParagraphComposer.SourceEm(a) / Math.Max(1, a.GlyphHeightPixels),
            ParagraphComposer.SourceEm(b) / Math.Max(1, b.GlyphHeightPixels));
        var baselineStep = next.Bounds.Top + (b.BaselineOffsetPixels ?? 0)
            - first.Bounds.Top - (a.BaselineOffsetPixels ?? 0);
        return color < 90 && a.FontCategory == b.FontCategory
            && Math.Abs((int)a.FontWeight - (int)b.FontWeight) <= 1 && a.IsItalic == b.IsItalic
            && (Math.Abs(first.Bounds.Left - next.Bounds.Left) <= Math.Max(a.GlyphHeightPixels, b.GlyphHeightPixels) / 2
                || a.Alignment == SourceTextAlignment.Right && b.Alignment == SourceTextAlignment.Right)
            && baselineStep <= Math.Max(a.LineHeightPixels, b.LineHeightPixels) + 2 * resolution
            && Math.Abs(ParagraphComposer.SourceEm(a) - ParagraphComposer.SourceEm(b)) <= 2 * resolution
            && !HasSurfaceBoundary(source, first, next, firstBacking, nextBacking);
    }

    private static bool HasSurfaceBoundary(Bitmap source, OcrTextBlock first, OcrTextBlock next, Color a, Color b)
    {
        static int Distance(Color x, Color y) => Math.Abs(x.R-y.R)+Math.Abs(x.G-y.G)+Math.Abs(x.B-y.B);
        if (Distance(a, b) > 72) return true;
        var left = Math.Clamp((int)Math.Ceiling(Math.Max(first.Bounds.Left, next.Bounds.Left)), 0, source.Width);
        var right = Math.Clamp((int)Math.Floor(Math.Min(first.Bounds.Right, next.Bounds.Right)), left, source.Width);
        if (right <= left) return true;
        for (var y = Math.Max(0, (int)Math.Ceiling(first.Bounds.Bottom));
             y < Math.Min(source.Height, (int)Math.Floor(next.Bounds.Top)); y++)
        {
            var across = 0;
            for (var x = left; x < right; x++) if (Distance(source.GetPixel(x, y), a) > 24) across++;
            if (across >= (right - left) * .8) return true;
        }
        return false;
    }

    private static Color Backing(Bitmap source, OcrTextBlock line) => TextReplacementMask.SampleBacking(source, line.Bounds);
}
