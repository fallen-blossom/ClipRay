using System.Drawing;
using System.Text.RegularExpressions;
using ClipRay.App.Translation.Upstream.Mort;
using ClipRay.Core.Geometry;
using RapidOcrNet;
using SkiaSharp;

namespace ClipRay.App.Ocr;

// Restore a separator between independently painted label/record fields. CTC
// centers only nominate the boundary. A glyph-high background band and two
// independently supported ink colors must prove it in the original line crop.
// This is deliberately not a general word-spacing or identifier rewrite.
internal static class OcrNativeFieldWhitespace
{
    private static readonly Regex Field = new(@"\A(?<label>[A-Za-z]+)(?<record>[0-9]+-[0-9]+)\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static OcrNativeWhitespaceRepair? TryCreate(SKBitmap crop, PixelRect bounds,
        string primary, TextLine line, OcrWordEvidence evidence)
    {
        var match = Field.Match(primary);
        if (!match.Success || line.Chars is not { Length: > 1 } chars || line.CharCols is not { } columns
            || line.CharScores is not { } scores || chars.Length != primary.Length
            || chars.Any(c => c is null || c.Length != 1) || string.Concat(chars) != primary) return null;
        OcrNativeWhitespaceRepair? Decline(string reason, object? details = null)
        {
            ClipRay.App.Translation.TranslationPipelineTrace.Record("ocr_ctc_whitespace_declined", new {
                Text = primary, Reason = reason, Details = details });
            return null;
        }
        var native = NativeOcrWordGeometry.FromCtcLine(line, bounds, primary, evidence);
        if (native.Count == 0 || columns.Length != chars.Length || scores.Length != chars.Length) return null;
        var total = NativeOcrWordGeometry.ColumnSpan(line);
        if (total <= 0 || crop.Width != (int)bounds.Width || crop.Height != (int)bounds.Height) return null;
        var centers = columns.Select(col => (col + .5) * crop.Width / total).ToArray();
        var split = match.Groups["label"].Length;
        var left = Math.Max(0, (int)Math.Floor(native.Min(w => w.Bounds.Left) - bounds.Left));
        var right = Math.Min(crop.Width, (int)Math.Ceiling(native.Max(w => w.Bounds.Right) - bounds.Left));
        var bytes = new byte[checked(crop.Width * crop.Height * 4)];
        for (var y = 0; y < crop.Height; y++)
        for (var x = 0; x < crop.Width; x++)
        {
            var pixel = crop.GetPixel(x, y);
            if (pixel.Alpha != 255) return null;
            var offset = (y * crop.Width + x) * 4;
            bytes[offset] = pixel.Blue; bytes[offset + 1] = pixel.Green;
            bytes[offset + 2] = pixel.Red; bytes[offset + 3] = pixel.Alpha;
        }
        var sourceRect = Rectangle.FromLTRB(left, 0, right, crop.Height);
        var colors = OverlayColorAnalyzer.Analyze(bytes, 4, crop.Width, crop.Height, sourceRect, [sourceRect]);
        if (!colors.Success) return Decline("source-backing-unavailable", colors);
        var background = colors.Background;
        bool Blank(int x)
        {
            for (var y = 0; y < crop.Height; y++)
            {
                var offset = (y * crop.Width + x) * 4;
                if (bytes[offset] != background.B || bytes[offset + 1] != background.G
                    || bytes[offset + 2] != background.R) return false;
            }
            return true;
        }
        (int Left, int Right) Gap(int index)
        {
            var best = (Left: 0, Right: 0);
            var start = -1;
            for (var x = Math.Max(left, (int)Math.Floor(centers[index - 1]));
                 x < Math.Min(right, (int)Math.Ceiling(centers[index])); x++)
            {
                if (!Blank(x)) { start = -1; continue; }
                if (start < 0) start = x;
                if (x + 1 - start > best.Right - best.Left) best = (start, x + 1);
            }
            return best;
        }
        var gap = Gap(split);
        if (gap.Right <= gap.Left) return Decline("no-clear-background-band");
        var internalGap = Enumerable.Range(1, chars.Length - 1).Where(i => i != split)
            .Select(i => { var other = Gap(i); return other.Right - other.Left; }).DefaultIfEmpty().Max();
        if (gap.Right - gap.Left <= internalGap) return Decline("not-a-distinct-field-gap", new { Gap = gap.Right - gap.Left, Internal = internalGap });
        Rectangle InkBounds(int first, int last)
        {
            // Detector padding can include the last ink row of the preceding
            // label. Select the supported baseline band, not the union of two
            // rows. Record digits have continuous vertical support; word boxes
            // below still retain the complete original line height.
            var bands = new List<(int Top, int Bottom, int Count)>();
            var bandTop = -1; var bandCount = 0;
            bool Ink(int x, int y)
            {
                var offset = (y * crop.Width + x) * 4;
                return Math.Sqrt(Math.Pow(bytes[offset + 2] - background.R, 2)
                    + Math.Pow(bytes[offset + 1] - background.G, 2) + Math.Pow(bytes[offset] - background.B, 2))
                    >= OcrStyleGeometryRefiner.MinimumInkContrast;
            }
            for (var y = 0; y <= crop.Height; y++)
            {
                var count = y == crop.Height ? 0 : Enumerable.Range(first, last - first).Count(x => Ink(x, y));
                if (count > 0) { if (bandTop < 0) bandTop = y; bandCount += count; }
                else if (bandTop >= 0) { bands.Add((bandTop, y, bandCount)); bandTop = -1; bandCount = 0; }
            }
            if (bands.Count == 0) return Rectangle.Empty;
            var band = bands.OrderByDescending(b => b.Count)
                .ThenBy(b => Math.Abs((b.Top + b.Bottom) / 2d - crop.Height / 2d)).First();
            var x0 = last; var y0 = crop.Height; var x1 = first; var y1 = 0;
            for (var y = band.Top; y < band.Bottom; y++)
            for (var x = first; x < last; x++)
            {
                if (!Ink(x, y)) continue;
                x0 = Math.Min(x0, x); y0 = Math.Min(y0, y);
                x1 = Math.Max(x1, x + 1); y1 = Math.Max(y1, y + 1);
            }
            return x1 <= x0 || y1 <= y0 ? Rectangle.Empty : Rectangle.FromLTRB(x0, y0, x1, y1);
        }
        var labelInk = InkBounds(left, gap.Left);
        var recordInk = InkBounds(gap.Right, right);
        if (labelInk.IsEmpty || recordInk.IsEmpty || gap.Right - gap.Left < recordInk.Height)
            return Decline("not-a-glyph-high-field-gap", new { Gap = gap.Right - gap.Left, Label = labelInk, Record = recordInk });
        // MORT expects detector/word rectangles with their backing margins.
        // Tight ink boxes can invert foreground/background on a dense letter.
        var labelArea = Rectangle.FromLTRB(left, 0, gap.Left, crop.Height);
        var recordArea = Rectangle.FromLTRB(gap.Right, 0, right, crop.Height);
        var labelColors = OverlayColorAnalyzer.Analyze(bytes, 4, crop.Width, crop.Height, labelArea, [labelArea]);
        var recordColors = OverlayColorAnalyzer.Analyze(bytes, 4, crop.Width, crop.Height, recordArea, [recordArea]);
        if (!labelColors.Success || !recordColors.Success || labelColors.UsedFontFallback || recordColors.UsedFontFallback
            || labelColors.Background.ToArgb() != recordColors.Background.ToArgb())
            return Decline("independent-field-colors-unavailable", new { Label = labelColors, Record = recordColors });
        var colorDistance = Math.Sqrt(Math.Pow(labelColors.Font.R - recordColors.Font.R, 2)
            + Math.Pow(labelColors.Font.G - recordColors.Font.G, 2) + Math.Pow(labelColors.Font.B - recordColors.Font.B, 2));
        if (colorDistance < OcrStyleGeometryRefiner.MaterialInkColorDistance)
            return Decline("no-material-style-boundary", new { Distance = colorDistance });
        OcrWord Word(string text, Rectangle ink, int start, int length) => new(text,
            new(bounds.Left + ink.Left, bounds.Top + ink.Top, ink.Width, ink.Height), evidence with {
                RawScore = scores.Skip(start).Take(length).All(float.IsFinite)
                    ? scores.Skip(start).Take(length).Average(v => (double)v) : null });
        var repaired = match.Groups["label"].Value + " " + match.Groups["record"].Value;
        if (repaired.Replace(" ", "", StringComparison.Ordinal) != primary) return null;
        return new(repaired, Array.AsReadOnly(new[] {
            Word(match.Groups["label"].Value, labelArea, 0, split),
            Word(match.Groups["record"].Value, recordArea, split, chars.Length - split)
        }), OcrNativeWhitespaceRepair.FieldBoundaryEvidence);
    }
}
