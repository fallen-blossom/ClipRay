using System.Drawing;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Ocr;

// An isolated 'O' can be real text. Repeated round controls in a separate
// gutter need both pixel evidence and several independently detected labels.
internal static class RepeatedRowMarkers
{
    private static bool IsRoundToken(string text) =>
        text.Trim() is "O" or "o" or "0" or "°" or "ㅇ" or "○" or "〇" or "◯";

    internal static IReadOnlyList<OcrTextBlock> ForTranslation(Bitmap source, IReadOnlyList<OcrTextBlock> blocks)
    {
        var lines = blocks.Select(block => (block.Text, block.Bounds)).ToList();
        var prefixes = new Dictionary<int, (PixelRect Box, OcrTextBlock Label)>();
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.Words.Count < 2) continue;
            var first = block.Words[0];
            var next = block.Words[1].Bounds;
            if (!IsRoundToken(first.Text) || !block.Text.StartsWith(first.Text, StringComparison.Ordinal)
                || block.Text.Length <= first.Text.Length || !char.IsWhiteSpace(block.Text[first.Text.Length])
                || next.Left - first.Bounds.Right < block.Bounds.Height * .25) continue;

            // CTC sometimes emits a separate O word *inside* the detected label.
            // Require its center inside a real ring, followed by a blank gap and
            // visible label ink. Never trim a prefix on text similarity alone.
            var area = block.Bounds;
            var center = first.Bounds.Left + first.Bounds.Width / 2;
            // A CTC label can start several pixels inside its first glyph.
            // Stop the ring probe before that glyph, including its edge ink.
            var right = Math.Min(next.Left - 2, center + area.Height * .45);
            if (right <= area.Left || next.Left >= area.Right) continue;
            var box = new PixelRect(area.Left, area.Top, right - area.Left, area.Height);
            if (!TryRing(source, box, out var ink) || center < ink.Left || center > ink.Right
                || next.Left < ink.Right + ink.Height * .4 || !HasBlankGap(source, ink)) continue;
            var left = ink.Right + Math.Ceiling(ink.Height * .4);
            var text = block.Text[first.Text.Length..].TrimStart();
            if (text.Count(char.IsLetter) < 2 || !HasLabelInk(source, ink, left)) continue;
            var label = block with
            {
                Text = text,
                Bounds = new(left, area.Top, area.Right - left, area.Height),
                Words = block.Words.Skip(1).ToArray(),
                PrimaryRecognitionText = block.PrimaryRecognitionText ?? block.Text,
                PrimaryRecognitionWords = block.PrimaryRecognitionWords.Count > 0 ? block.PrimaryRecognitionWords : block.Words,
            };
            prefixes.Add(i, (box, label));
            lines.Add((first.Text, box));
            lines.Add((label.Text, label.Bounds));
        }
        var markers = Find(source, lines);
        if (markers.Count == 0) return blocks;
        return blocks.Select((block, i) => prefixes.TryGetValue(i, out var prefix)
                && markers.Contains(prefix.Box) ? prefix.Label : block)
            .Where(block => !markers.Contains(block.Bounds)).ToArray();
    }

    internal static HashSet<PixelRect> Find(Bitmap source, IReadOnlyList<(string Text, PixelRect Bounds)> lines)
    {
        var markers = new HashSet<PixelRect>();
        if (lines.Count < 4) return markers;
        var candidates = new List<(PixelRect Box, PixelRect Ink, double LabelX)>();
        foreach (var (text, box) in lines)
        {
            if (!IsRoundToken(text)
                || box.IsEmpty || box.Width / box.Height is < .6 or > 1.6
                || !TryRing(source, box, out var ink)) continue;
            var labelX = lines.Where(other => other.Bounds.Left >= ink.Right - ink.Height * .2
                    && other.Bounds.Left <= ink.Right + ink.Height * 2.5
                    && Math.Abs(CenterY(other.Bounds) - CenterY(ink)) <= ink.Height * .5
                    && other.Text.Count(char.IsLetter) >= 2)
                .Select(other => (double?)other.Bounds.Left).Min();
            if (labelX is { } x && HasBlankGap(source, ink)) candidates.Add((box, ink, x));
        }
        foreach (var item in candidates)
        {
            var rows = new List<double>();
            foreach (var other in candidates)
            {
                if (Math.Abs(other.Ink.Left - item.Ink.Left) > 2
                    || Math.Abs(other.Ink.Width - item.Ink.Width) > 2
                    || Math.Abs(other.Ink.Height - item.Ink.Height) > 2
                    || Math.Abs(other.LabelX - item.LabelX) > item.Ink.Width * .6
                    || rows.Any(y => Math.Abs(y - CenterY(other.Ink)) < item.Ink.Height)) continue;
                rows.Add(CenterY(other.Ink));
            }
            // Detectors often split only one of several identical controls
            // from its label. Verify the other rings in the same gutter using
            // pixels, never by assuming that aligned text starts with an icon.
            if (rows.Count < 3)
            {
                var ring = item.Ink;
                foreach (var (text, box) in lines)
                {
                    if (box.Left > ring.Left || box.Right < item.LabelX + ring.Width
                        || box.Left < ring.Left - ring.Width * 1.5
                        || box.Height < ring.Height || box.Height > ring.Height * 4
                        || text.Count(char.IsLetter) < 2
                        || rows.Any(y => Math.Abs(y - CenterY(box)) < ring.Height)) continue;
                    var strip = new PixelRect(ring.Left - 3, box.Top, ring.Width + 6, box.Height);
                    if (!TryRing(source, strip, out var peer) || Math.Abs(peer.Left - ring.Left) > 2
                        || Math.Abs(peer.Width - ring.Width) > 2 || Math.Abs(peer.Height - ring.Height) > 2
                        || Math.Abs(CenterY(peer) - CenterY(box)) > ring.Height * .5
                        || !HasBlankGap(source, peer) || !HasLabelInk(source, peer, item.LabelX)
                        || rows.Any(y => Math.Abs(y - CenterY(peer)) < ring.Height)) continue;
                    rows.Add(CenterY(peer));
                    if (rows.Count >= 3) break;
                }
            }
            if (rows.Count >= 3) markers.Add(item.Box);
        }
        return markers;
    }

    private static bool HasLabelInk(Bitmap source, PixelRect ring, double labelX)
    {
        var left = (int)Math.Max(ring.Right + Math.Ceiling(ring.Height * .4), Math.Floor(labelX));
        var right = (int)Math.Min(source.Width, Math.Ceiling(labelX + ring.Width * 1.5));
        if (right <= left) return false;
        var pixels = BitmapPixelRegion.ReadArgb(source,
            Rectangle.FromLTRB(left, (int)ring.Top, right, (int)ring.Bottom));
        var background = source.GetPixel((int)ring.Right, (int)ring.Top);
        var support = 0;
        foreach (var packed in pixels)
        {
            var pixel = Color.FromArgb(packed);
            if (Math.Abs(pixel.R - background.R) + Math.Abs(pixel.G - background.G)
                + Math.Abs(pixel.B - background.B) >= 90 && ++support >= ring.Height) return true;
        }
        return false;
    }

    private static double CenterY(PixelRect box) => box.Top + box.Height * .5;

    // The padded detector rectangles can touch. Measure the actual space
    // between the ring and the label instead of requiring an OCR-box gap.
    private static bool HasBlankGap(Bitmap source, PixelRect ink)
    {
        var gap = new Rectangle((int)ink.Right, (int)ink.Top, (int)Math.Ceiling(ink.Height * .4), (int)ink.Height);
        if (gap.Right > source.Width) return false;
        var pixels = BitmapPixelRegion.ReadArgb(source, gap);
        var backing = Color.FromArgb(pixels[0]);
        foreach (var packed in pixels)
        {
            var pixel = Color.FromArgb(packed);
            if (Math.Abs(pixel.R - backing.R) + Math.Abs(pixel.G - backing.G) + Math.Abs(pixel.B - backing.B) > 36)
                return false;
        }
        return true;
    }

    private static bool TryRing(Bitmap source, PixelRect box, out PixelRect ink)
    {
        ink = default;
        var area = Rectangle.FromLTRB(Math.Max(0, (int)Math.Floor(box.Left)), Math.Max(0, (int)Math.Floor(box.Top)),
            Math.Min(source.Width, (int)Math.Ceiling(box.Right)), Math.Min(source.Height, (int)Math.Ceiling(box.Bottom)));
        if (area.Width is < 8 or > 192 || area.Height is < 8 or > 192) return false;
        var pixels = BitmapPixelRegion.ReadArgb(source, area);
        var backing = Color.FromArgb(pixels[0]);
        var points = new List<(int X, int Y)>();
        var left = area.Width;
        var right = 0;
        var top = area.Height;
        var bottom = 0;
        for (var y = 0; y < area.Height; y++)
        for (var x = 0; x < area.Width; x++)
        {
            var pixel = Color.FromArgb(pixels[y * area.Width + x]);
            var r = backing.R - pixel.R; var g = backing.G - pixel.G; var b = backing.B - pixel.B;
            if (r * r + g * g + b * b < 30 * 30) continue;
            left = Math.Min(x, left); right = Math.Max(x, right);
            top = Math.Min(y, top); bottom = Math.Max(y, bottom);
            points.Add((x, y));
        }
        var width = right - left + 1;
        var height = bottom - top + 1;
        if (Math.Min(width, height) < 8 || Math.Abs(width - height) > 1
            || points.Count > width * height * .55) return false;

        // A compact empty center and a continuous band in every direction
        // exclude strokes, solid digits, open arcs and box-shaped characters.
        var sectors = 0;
        foreach (var (x, y) in points)
        {
            var dx = (x - (left + right) * .5) / width;
            var dy = (y - (top + bottom) * .5) / height;
            if (dx * dx + dy * dy is < .0576 or > .325) return false;
            var sector = (int)((Math.Atan2(dy, dx) / Math.Tau + 1) * 16) % 16;
            sectors |= 1 << sector;
        }
        ink = new(area.X + left, area.Y + top, width, height);
        return sectors == 0xffff;
    }
}
