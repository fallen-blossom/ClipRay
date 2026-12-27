using System.Drawing;
using ClipRay.App.Ocr;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Translation;

/// <summary>Separates a confirmed leading graphic from text, without rewriting its OCR evidence.</summary>
internal static class TextSlotGeometry
{
    public static OcrTextBlock Refine(Bitmap source, OcrTextBlock block, IReadOnlyList<OcrTextBlock> peers)
    {
        if (block.WhitespaceRepair == OcrNativeWhitespaceRepair.FieldBoundaryEvidence)
        {
            // A recovered field separator also exposes all of the record ink.
            // Detector padding can include a neighboring row and make its icon
            // look like the text's glyph height. Keep raw primary evidence, but
            // bound this derived row by the independently detected baselines.
            var original = block.Bounds;
            var center = original.Top + original.Height / 2;
            var top = original.Top; var bottom = original.Bottom;
            foreach (var peer in peers)
            {
                var other = peer.Bounds;
                if (Math.Min(other.Right, original.Right) <= Math.Max(other.Left, original.Left)) continue;
                var otherCenter = other.Top + other.Height / 2;
                if (Math.Abs(otherCenter - center) < Math.Min(other.Height, original.Height) / 2) continue;
                var boundary = (center + otherCenter) / 2;
                if (otherCenter < center) top = Math.Max(top, boundary);
                else bottom = Math.Min(bottom, boundary);
            }
            if (bottom > top && (top != original.Top || bottom != original.Bottom))
            {
                var owned = new PixelRect(original.X, top, original.Width, bottom - top);
                var ownedWords = block.Words.Select(word => {
                    var wordTop = Math.Max(word.Bounds.Top, top);
                    var wordBottom = Math.Min(word.Bounds.Bottom, bottom);
                    return word with { Bounds = new(word.Bounds.X, wordTop, word.Bounds.Width, Math.Max(0, wordBottom - wordTop)) };
                }).Where(word => !word.Bounds.IsEmpty).ToArray();
                block = block with { Bounds = owned, Words = ownedWords };
            }
        }
        var area = block.Bounds;
        if (area.IsEmpty || block.Words.Count == 0) return block;
        var ink = Ink(source, area, includeConnectedAntialias:
            block.WhitespaceRepair == OcrNativeWhitespaceRepair.FieldBoundaryEvidence);
        if (ink.Count == 0) return block;
        var inkHeight = ink.Max(p => p.Y) - ink.Min(p => p.Y) + 1;
        var first = ink.Min(p => p.X);
        var last = ink.Max(p => p.X);
        var occupied = ink.Select(p => p.X).ToHashSet();
        var firstWord = block.Words.OrderBy(word => word.Bounds.Left).First();
        int? split = null;
        for (var x = first; x < last; x++)
        {
            if (occupied.Contains(x)) continue;
            var start = x;
            while (x < last && !occupied.Contains(x)) x++;
            var gap = x - start;
            if (gap < Math.Max(7, inkHeight * .25) || start - first < inkHeight * .35
                || start - first > inkHeight * 2.5 || last - x + 1 < inkHeight * 1.3) continue;
            // CTC is a search hint, not proof of a glyph boundary. Require the
            // actual blank gutter and either independently aligned peer labels
            // or a recognized word that starts beyond the entire leading island.
            var recognizedAfterGraphic = firstWord.Bounds.Left >= x - inkHeight * .4
                && firstWord.Bounds.Left - first >= inkHeight * .8;
            if (!recognizedAfterGraphic && AlignedPeers(peers, block, x) < 4) continue;
            split = x;
            break;
        }
        if (split is null) return block;
        var textInk = ink.Where(p => p.X >= split.Value).ToArray();
        var tight = Bounds(textInk);
        // The ink owns horizontal separation, not the line box. Keeping the
        // detector's vertical extent preserves baseline room and peer font size.
        var bounds = new PixelRect(tight.Left, area.Top, tight.Width, area.Height);
        var text = block.Text;
        // A bare punctuation prefix is removed only after the pixels proved a
        // separate graphic. D+, C++, ¡An and ordinary single letters stay literal.
        if (text.Length > 1 && text[0] == '+'
            && !char.IsWhiteSpace(text[1]) && AlignedPeers(peers, block, bounds.Left) >= 4)
            text = text[1..];
        var words = block.Words.Where(word => word.Bounds.Right > bounds.Left).Select(word =>
        {
            var wordText = block.Words.Count == 1 ? text : word.Text;
            var left = Math.Max(bounds.Left, word.Bounds.Left);
            return word with { Text = wordText, Bounds = new(left, bounds.Top,
                Math.Max(0, Math.Min(bounds.Right, word.Bounds.Right) - left), bounds.Height) };
        }).Where(word => !word.Bounds.IsEmpty).ToArray();
        return block with { Text = text, Bounds = bounds, Words = words };
    }

    // Two independent concentric closed contours are graphical evidence, unlike
    // a short OCR string or its recognition score. This catches settings/target
    // icons without excluding single letters, Korean text, or filenames.
    public static bool IsConcentricGraphic(Bitmap source, OcrTextBlock block)
    {
        if (block.Text.EnumerateRunes().Count() != 1) return false;
        var area = block.Bounds;
        var left = Math.Clamp((int)Math.Floor(area.Left), 0, source.Width);
        var right = Math.Clamp((int)Math.Ceiling(area.Right), left, source.Width);
        var top = Math.Clamp((int)Math.Floor(area.Top), 0, source.Height);
        var bottom = Math.Clamp((int)Math.Ceiling(area.Bottom), top, source.Height);
        if (right - left < 8 || bottom - top < 8) return false;
        var ink = new HashSet<(int X, int Y)>();
        for (var y = top; y < bottom; y++)
        {
            // Media control strips often have a vertical gradient. Compare to
            // the same row's two margins rather than a flat page background.
            var a = source.GetPixel(left, y);
            var b = source.GetPixel(right - 1, y);
            if (Distance(a, b) > 12) return false;
            for (var x = left + 1; x < right - 1; x++)
                if (Distance(source.GetPixel(x, y), a) >= 30) ink.Add((x, y));
        }
        var components = new List<List<(int X, int Y)>>();
        while (ink.Count > 0)
        {
            var seed = ink.First();
            ink.Remove(seed);
            var queue = new Queue<(int X, int Y)>();
            queue.Enqueue(seed);
            var component = new List<(int X, int Y)>();
            while (queue.TryDequeue(out var point))
            {
                component.Add(point);
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                    if (ink.Remove((point.X + dx, point.Y + dy))) queue.Enqueue((point.X + dx, point.Y + dy));
            }
            if (component.Count >= 4) components.Add(component);
        }
        if (components.Count != 2) return false;
        var ordered = components.OrderByDescending(c => c.Count).ToArray();
        var outer = Bounds(ordered[0]);
        var inner = Bounds(ordered[1]);
        if (outer.Width / outer.Height is < .75 or > 1.33
            || inner.Width < outer.Width * .2 || inner.Width > outer.Width * .6
            || inner.Height < outer.Height * .2 || inner.Height > outer.Height * .6
            || Math.Abs(inner.Left + inner.Width / 2 - outer.Left - outer.Width / 2) > outer.Width * .12
            || Math.Abs(inner.Top + inner.Height / 2 - outer.Top - outer.Height / 2) > outer.Height * .12)
            return false;
        return HasCircularEnvelope(ordered[0], outer)
            && EnclosesCenter(ordered[0], outer) && EnclosesCenter(ordered[1], inner);
    }

    private static bool HasCircularEnvelope(IReadOnlyList<(int X, int Y)> pixels, PixelRect bounds)
    {
        // A square outline can have the same width/height and concentric hole
        // as a gear (for example the real character 回). Its diagonal radii,
        // however, extend toward the corners; a round icon's radii do not.
        var cx = bounds.Left + (bounds.Width - 1) / 2;
        var cy = bounds.Top + (bounds.Height - 1) / 2;
        var radii = new double[8];
        foreach (var pixel in pixels)
        {
            var dx = pixel.X - cx;
            var dy = pixel.Y - cy;
            var angle = Math.Atan2(dy, dx);
            var direction = (int)Math.Round(angle / (Math.PI / 4));
            if (Math.Abs(Math.IEEERemainder(angle - direction * Math.PI / 4, 2 * Math.PI)) > Math.PI / 16)
                continue;
            var index = (direction + 8) % 8;
            radii[index] = Math.Max(radii[index], Math.Sqrt(dx * dx + dy * dy));
        }
        if (radii.Any(radius => radius == 0)) return false;
        var cardinal = (radii[0] + radii[2] + radii[4] + radii[6]) / 4;
        return new[] { 1, 3, 5, 7 }.All(index => radii[index] >= cardinal * .85
            && radii[index] <= cardinal * 1.15);
    }

    private static bool EnclosesCenter(IReadOnlyList<(int X, int Y)> pixels, PixelRect bounds)
    {
        var cx = bounds.Left + (bounds.Width - 1) / 2;
        var cy = bounds.Top + (bounds.Height - 1) / 2;
        var radius = Math.Min(bounds.Width, bounds.Height) * .18;
        if (pixels.Any(p => Math.Abs(p.X - cx) < radius && Math.Abs(p.Y - cy) < radius)) return false;
        // Each cardinal direction must contain the enclosing contour.
        return pixels.Any(p => p.X < cx - radius && Math.Abs(p.Y - cy) <= 1)
            && pixels.Any(p => p.X > cx + radius && Math.Abs(p.Y - cy) <= 1)
            && pixels.Any(p => p.Y < cy - radius && Math.Abs(p.X - cx) <= 1)
            && pixels.Any(p => p.Y > cy + radius && Math.Abs(p.X - cx) <= 1);
    }

    public static bool TryRepeatedLabelContainer(Bitmap source, PixelRect original, OcrTextBlock block,
        IReadOnlyList<OcrTextBlock> peers, out TextSceneContainer container)
    {
        container = null!;
        if (!IsLabel(block) || block.Words.Count == 0 || !HasLeadingGraphic(source, original, block.Bounds)) return false;
        var ink = Ink(source, block.Bounds);
        if (ink.Count == 0) return false;
        var tight = Bounds(ink);
        if (AlignedPeers(peers, block, tight.Left) < 4) return false;
        // Only consume smooth, same-color space on the label's right. A card
        // border, another column, graphic, or image terminates the container.
        var y = Math.Clamp((int)tight.Top, 0, source.Height - 1);
        var bottom = Math.Clamp((int)Math.Ceiling(tight.Bottom), y + 1, source.Height);
        var right = (int)Math.Ceiling(block.Bounds.Right);
        var background = source.GetPixel(Math.Clamp(right, 0, source.Width - 1), y);
        var limit = Math.Min(source.Width, (int)Math.Ceiling(tight.Left + Math.Max(tight.Width, tight.Height * 12)));
        for (; right < limit; right++)
        {
            var blank = true;
            for (var row = y; row < bottom; row++)
                if (Distance(source.GetPixel(right, row), background) > 4) { blank = false; break; }
            if (!blank) break;
        }
        if (right <= block.Bounds.Right + 4) return false;
        var textBounds = new PixelRect(tight.Left, block.Bounds.Top, right - tight.Left, block.Bounds.Height);
        container = new($"label-{block.Bounds.X}-{block.Bounds.Y}", TextSceneContainerKind.RepeatedRow,
            textBounds, textBounds, 0, 0, []);
        return true;
    }

    private static bool HasLeadingGraphic(Bitmap source, PixelRect original, PixelRect text)
    {
        var left = Math.Max(0, Math.Min(original.Left, text.Left - text.Height * 3));
        var gutter = new PixelRect(left, text.Top, Math.Max(0, text.Left - left - text.Height * .25), text.Height);
        var pixels = Ink(source, gutter);
        if (pixels.Count == 0) return false;
        var ink = Bounds(pixels);
        return ink.Width >= text.Height * .3 && ink.Height >= text.Height * .3
            && ink.Width <= ink.Height * 2.5 && ink.Right < text.Left - text.Height * .25;
    }

    private static bool IsLabel(OcrTextBlock block) => block.Text.Length is >= 3 and <= 24
        && block.Text.Count(char.IsWhiteSpace) <= 2 && !block.Text.Any(char.IsDigit)
        && !block.Text.Contains('@') && !block.Text.Any(c => c is '.' or '?' or '!' or ':' or ';');

    private static int AlignedPeers(IReadOnlyList<OcrTextBlock> peers, OcrTextBlock block, double left)
        => peers.Count(peer => !ReferenceEquals(peer, block) && IsLabel(peer) && peer.Words.Count > 0
            && Math.Abs(peer.Bounds.Top - block.Bounds.Top) > Math.Min(peer.Bounds.Height, block.Bounds.Height)
            && Math.Max(peer.Bounds.Height, block.Bounds.Height) <= Math.Min(peer.Bounds.Height, block.Bounds.Height) * 1.7
            && Math.Abs(peer.Words.Min(word => word.Bounds.Left) - left) <= Math.Max(8, Math.Min(peer.Bounds.Height, block.Bounds.Height) * .25));

    private static List<(int X, int Y)> Ink(Bitmap source, PixelRect area, bool includeConnectedAntialias = false)
    {
        var left = Math.Clamp((int)Math.Floor(area.Left), 0, source.Width);
        var right = Math.Clamp((int)Math.Ceiling(area.Right), left, source.Width);
        var top = Math.Clamp((int)Math.Floor(area.Top), 0, source.Height);
        var bottom = Math.Clamp((int)Math.Ceiling(area.Bottom), top, source.Height);
        if (left == right || top == bottom) return [];
        var width = right - left;
        var pixels = BitmapPixelRegion.ReadArgb(source, new(left, top, width, bottom - top));
        Color PixelAt(int x, int y) => Color.FromArgb(pixels[(y - top) * width + x - left]);
        var samples = new List<Color>();
        for (var x = left; x < right; x++)
        { samples.Add(PixelAt(x, top)); samples.Add(PixelAt(x, bottom - 1)); }
        for (var y = top; y < bottom; y++)
        { samples.Add(PixelAt(left, y)); samples.Add(PixelAt(right - 1, y)); }
        var backing = samples.GroupBy(c => (c.R / 16, c.G / 16, c.B / 16))
            .OrderByDescending(group => group.Count()).First().First();
        var ink = new List<(int X, int Y)>();
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
            if (Distance(PixelAt(x, y), backing) >= 30) ink.Add((x, y));
        if (includeConnectedAntialias)
        {
            // The replacement mask already owns a one-pixel dilation around
            // confirmed glyph ink. Keep its weaker compositing edge inside the
            // derived source box too; it is not blank target space. Do not grow
            // through detached faint graphics or beyond the detected row.
            var marked = ink.ToHashSet();
            foreach (var core in ink.ToArray())
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                var point = (X: core.X + dx, Y: core.Y + dy);
                if (point.X < left || point.X >= right || point.Y < top || point.Y >= bottom
                    || marked.Contains(point)) continue;
                var pixel = PixelAt(point.X, point.Y);
                var distance = Distance(pixel, backing);
                if (distance <= 0 || distance >= 30 || !CompositedEdge(pixel, backing, PixelAt(core.X, core.Y))) continue;
                marked.Add(point); ink.Add(point);
            }
        }
        return ink;
    }

    private static bool CompositedEdge(Color edge, Color backing, Color ink)
    {
        if (edge.A != 255 || backing.A != 255 || ink.A != 255) return false;
        var r = ink.R - backing.R; var g = ink.G - backing.G; var b = ink.B - backing.B;
        var length = r * r + g * g + b * b;
        if (length == 0) return false;
        var alpha = ((edge.R - backing.R) * r + (edge.G - backing.G) * g + (edge.B - backing.B) * b) / (double)length;
        // One channel value accounts for 8-bit rounding of the compositing ramp.
        return alpha is > 0 and < 1 && Math.Abs(edge.R - (backing.R + alpha * r)) <= 1
            && Math.Abs(edge.G - (backing.G + alpha * g)) <= 1
            && Math.Abs(edge.B - (backing.B + alpha * b)) <= 1;
    }

    private static PixelRect Bounds(IReadOnlyList<(int X, int Y)> ink)
    {
        var left = ink.Min(p => p.X); var top = ink.Min(p => p.Y);
        return new(left, top, ink.Max(p => p.X) - left + 1, ink.Max(p => p.Y) - top + 1);
    }

    private static double Distance(Color a, Color b) => Math.Sqrt(
        Math.Pow(a.R - b.R, 2) + Math.Pow(a.G - b.G, 2) + Math.Pow(a.B - b.B, 2));
}
