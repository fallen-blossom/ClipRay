using RapidOcrNet;
using SkiaSharp;

namespace ClipRay.App.Ocr;

// Candidate geometry for flat, single-column screenshots. No recognition or
// language decision is made here. Complex backgrounds, adjacent columns, tight
// rows, edge-clipped text and weak readings keep the original PP detector.
internal static class UniformTextRows
{
    private const int Border = 3;

    internal readonly record struct Row(SKRectI Crop, SKRectI Ink)
    {
        internal (double Top, double Height) RelativeInk =>
            ((double)(Ink.Top - Crop.Top) / Crop.Height, (double)Ink.Height / Crop.Height);
    }

    internal static IReadOnlyList<Row>? Find(SKBitmap image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var width = image.Width;
        var height = image.Height;
        if (width < 24 || height < 18 || image.ColorType != SKColorType.Bgra8888) return null;
        var pixels = image.GetPixelSpan();
        var backing = pixels[..4];
        if (backing[3] != 255) return null;

        var bands = new List<SKRectI>();
        var start = -1;
        var last = -1;
        var left = width;
        var right = 0;
        var ink = 0;
        var strong = 0;
        for (var y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = pixels.Slice(y * image.RowBytes, width * 4);
            var rowLeft = width;
            var rowRight = -1;
            for (var x = 0; x < width; x++)
            {
                var offset = 4 * x;
                if (row[offset + 3] != 255) return null;
                var difference = Difference(row, offset, backing);
                if (difference < 4) continue;
                if (x < Border || x >= width - Border || y < Border || y >= height - Border) return null;
                if (difference >= 64) strong++;
                ink++;
                rowLeft = Math.Min(rowLeft, x);
                rowRight = x;
            }
            if (rowRight < 0)
            {
                // Allow the empty rows between a dot and its stem.
                if (last >= 0 && y - last > 2 && !FinishBand()) return null;
                continue;
            }
            left = Math.Min(left, rowLeft);
            right = Math.Max(right, rowRight);
            if (start < 0) start = y;
            last = y;
            if (last - start > 110) return null;
        }
        if ((last >= 0 && !FinishBand()) || bands.Count == 0) return null;

        var typical = bands.Select(band => band.Height).Order().ElementAt(bands.Count / 2);
        if (bands.Max(band => band.Height) > 1.9 * bands.Min(band => band.Height)
            || (bands.Max(band => band.Left) - bands.Min(band => band.Left) > typical * .6
                && bands.Max(band => band.MidX) - bands.Min(band => band.MidX) > typical * .6))
            return null;

        var proposals = new List<Row>(bands.Count);
        for (var i = 0; i < bands.Count; i++)
        {
            var band = bands[i];
            token.ThrowIfCancellationRequested();
            var occupied = 0;
            var gap = 0;
            var longGaps = 0;
            var longestGap = 0;
            var stems = 0;
            for (var x = band.Left; x < band.Right; x++)
            {
                var support = 0;
                for (var y = band.Top; y < band.Bottom; y++)
                    if (Difference(pixels, image.RowBytes * y + x * 4, backing) >= 24) support++;
                if (support > 0)
                {
                    if (gap >= band.Height * .55) longGaps++;
                    longestGap = Math.Max(longestGap, gap);
                    occupied++;
                    gap = 0;
                }
                else if (++gap > Math.Max(7, band.Height * 1.25)) return null;
                if (support >= band.Height * .35) stems++;
            }
            // A monospace word space can approach the x-height. Require
            // repetition before treating that gap as ordinary word spacing.
            if (occupied < band.Width * .39 || stems < 2
                || (longestGap > Math.Max(7, band.Height * .86) && longGaps < 2)) return null;

            // Leave a quiet border to the line model, without sharing pixels
            // between neighboring lines or losing horizontal CTC provenance.
            var px = (int)Math.Round(band.Height * .26);
            var py = (int)Math.Round(band.Height * .18);
            var top = Math.Max(0, band.Top - py - 2);
            var bottom = Math.Min(height, band.Bottom + py + 3);
            if (i > 0)
            {
                var previous = bands[i - 1];
                var separation = band.Top - previous.Bottom;
                if (separation < Math.Max(6, Math.Min(previous.Height, band.Height) * .35)) return null;
                top = Math.Max(top, previous.Bottom + separation / 2);
            }
            if (i + 1 < bands.Count)
                bottom = Math.Min(bottom, band.Bottom + (bands[i + 1].Top - band.Bottom) / 2);
            proposals.Add(new(new SKRectI(Math.Max(0, band.Left - px - 2), top,
                Math.Min(width, band.Right + px + 3), bottom), band));
        }
        return proposals;

        bool FinishBand()
        {
            var band = new SKRectI(left, start, right + 1, last + 1);
            if (band.Height < 8 || band.Width < band.Height * 1.25 || band.Width > band.Height * 80
                || strong < Math.Max(8, band.Height) || ink > band.Width * band.Height * .72) return false;
            bands.Add(band);
            start = last = -1;
            left = width;
            right = ink = strong = 0;
            return true;
        }
    }

    private static int Difference(ReadOnlySpan<byte> row, int offset, ReadOnlySpan<byte> backing) =>
        Math.Max(Math.Abs(row[offset] - backing[0]), Math.Max(Math.Abs(row[offset + 1] - backing[1]),
            Math.Abs(row[offset + 2] - backing[2])));

    // If any line is incomplete or disputed, rescan the full frame. No tentative
    // text or geometry escapes into the result, request, trace or line cache.
    internal static bool IsSupported(ScriptOcrCandidate? candidate,
        IReadOnlyDictionary<string, TextLine> lines, IReadOnlyList<ScriptOcrCandidate> readings)
    {
        if (candidate is not { HasRawConfidence: true } || !double.IsFinite(candidate.Confidence)
            || candidate.Confidence < .82 || !candidate.Text.Any(char.IsLetterOrDigit)
            || !lines.TryGetValue(candidate.Script, out var line) || line.CharCols is not { Length: > 0 } cols
            || line.ColCount <= 0 || cols[0] >= 5 || line.ColCount - cols[^1] > 5) return false;
        for (var i = 1; i < cols.Length; i++)
            if (cols[i] - cols[i - 1] >= 8) return false;
        if (candidate.Script != "latin" || readings.Count == 1) return true;

        // Supplemental readers see exactly the same pixels. A missing letter
        // in an identifier can still receive a high whole-line confidence.
        var other = readings.Where(r => r.Script != "latin" && r.HasRawConfidence
            && !string.IsNullOrWhiteSpace(r.Text)).ToArray();
        if (other.Any(r => r.Text == candidate.Text && r.Confidence >= .8)) return true;
        if (candidate.Confidence < .92) return false;
        return !other.Where(r => r.Confidence >= .9).GroupBy(r => r.Text, StringComparer.Ordinal)
            .Any(group => group.Count() >= 2);
    }
}
