using System.Drawing;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Translation;

// Positive pixel evidence for a fullscreen control: two separate, opposite
// corner arrows. OCR spelling and confidence are deliberately not inputs.
internal static class PairedCornerArrowGraphic
{
    public static bool IsGraphic(Bitmap source, PixelRect area)
    {
        var left = Math.Clamp((int)Math.Floor(area.Left), 0, source.Width);
        var right = Math.Clamp((int)Math.Ceiling(area.Right), left, source.Width);
        var top = Math.Clamp((int)Math.Floor(area.Top), 0, source.Height);
        var bottom = Math.Clamp((int)Math.Ceiling(area.Bottom), top, source.Height);
        if (right - left < 8 || bottom - top < 8
            || right - left > (bottom - top) * 2 || bottom - top > (right - left) * 2) return false;

        var ink = new HashSet<(int X, int Y)>();
        for (var y = top; y < bottom; y++)
        {
            // Use the established control-graphic contrast checks, including
            // agreement of both margins on each row of a gradient strip.
            var backing = source.GetPixel(left, y);
            if (Distance(backing, source.GetPixel(right - 1, y)) > 12) return false;
            for (var x = left + 1; x < right - 1; x++)
                if (Distance(backing, source.GetPixel(x, y)) >= 30) ink.Add((x, y));
        }
        var parts = new List<HashSet<(int X, int Y)>>();
        while (ink.Count > 0)
        {
            var seed = ink.First();
            ink.Remove(seed);
            var queue = new Queue<(int X, int Y)>();
            queue.Enqueue(seed);
            var part = new HashSet<(int X, int Y)>();
            while (queue.TryDequeue(out var point))
            {
                part.Add(point);
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                    if (ink.Remove((point.X + dx, point.Y + dy))) queue.Enqueue((point.X + dx, point.Y + dy));
            }
            if (part.Count >= 4) parts.Add(part);
            if (parts.Count > 2) return false;
        }
        if (parts.Count != 2) return false;
        var arrows = parts.Select(part => new Arrow(part)).OrderBy(arrow => arrow.Left).ToArray();
        var lower = arrows[0]; var upper = arrows[1];
        // Real text such as K7, L7 and 77 shares a baseline. The two arrow
        // islands instead occupy disjoint x AND y intervals across a gap.
        if (lower.Right > upper.Left || upper.Bottom > lower.Top) return false;
        if (!HasCornerAndShaft(upper, rotate: false, out var upperStroke)
            || !HasCornerAndShaft(lower, rotate: true, out var lowerStroke)) return false;
        var tolerance = Math.Max(1, (Math.Max(upperStroke, lowerStroke) + 1) / 2);
        var gapX = upper.Left - lower.Right;
        var gapY = lower.Top - upper.Bottom;
        if (Math.Abs(lower.Width - upper.Width) > tolerance
            || Math.Abs(lower.Height - upper.Height) > tolerance
            || Math.Abs(lowerStroke - upperStroke) > tolerance
            || Math.Abs(gapX - gapY) > tolerance
            || gapX > Math.Min(lower.Width, upper.Width)
            || gapY > Math.Min(lower.Height, upper.Height)) return false;
        return RotatesOnto(lower, upper, tolerance) && RotatesOnto(upper, lower, tolerance);
    }

    private static bool HasCornerAndShaft(Arrow arrow, bool rotate, out int stroke)
    {
        var width = arrow.Width; var height = arrow.Height;
        var pixels = arrow.Pixels.Select(point => rotate
            ? (X: width - 1 - (point.X - arrow.Left), Y: height - 1 - (point.Y - arrow.Top))
            : (X: point.X - arrow.Left, Y: point.Y - arrow.Top)).ToHashSet();
        // Measure the two outer arms away from their junction. Raster tolerance
        // then follows the observed stroke, not the OCR box or a text cutoff.
        var runs = new List<int>();
        for (var y = height / 2; y < height; y++)
        {
            var run = 0;
            for (var x = width - 1; x >= 0 && pixels.Contains((x, y)); x--) run++;
            runs.Add(run);
        }
        for (var x = 0; x < width / 2; x++)
        {
            var run = 0;
            for (var y = 0; y < height && pixels.Contains((x, y)); y++) run++;
            runs.Add(run);
        }
        runs.Sort();
        stroke = runs[runs.Count / 2];
        if (stroke == 0 || Math.Min(width, height) < stroke * 4
            || Math.Abs(width - height) > stroke) return false;
        for (var x = stroke; x < width; x++)
            if (!Enumerable.Range(0, stroke).Any(y => pixels.Contains((x, y)))) return false;
        for (var y = 0; y < height - stroke; y++)
            if (!Enumerable.Range(width - stroke, stroke).Any(x => pixels.Contains((x, y)))) return false;

        var radius = stroke / 2;
        var steps = Math.Max(width, height) - 1;
        for (var step = stroke; step <= steps - stroke; step++)
        {
            var x = (int)Math.Round((double)step * (width - 1) / steps);
            var y = (int)Math.Round((double)(steps - step) * (height - 1) / steps);
            if (!Nearby(pixels, x, y, radius)) return false;
        }
        // All ink must belong to those three arms, and both spaces beside the
        // diagonal must remain open. This rejects bare corners/filled shapes.
        foreach (var point in pixels)
            if (point.Y >= stroke && point.X < width - stroke
                && Math.Abs((double)point.X / (width - 1) + (double)point.Y / (height - 1) - 1)
                    * Math.Min(width - 1, height - 1) > stroke) return false;
        var cx = (width - 1) / 2d; var cy = (height - 1) / 2d;
        return !pixels.Contains(((int)Math.Floor(cx - stroke), (int)Math.Floor(cy - stroke)))
            && !pixels.Contains(((int)Math.Ceiling(cx + stroke), (int)Math.Ceiling(cy + stroke)));
    }

    private static bool RotatesOnto(Arrow from, Arrow to, int tolerance)
    {
        var target = to.Pixels.Select(p => (X: p.X - to.Left, Y: p.Y - to.Top)).ToHashSet();
        return from.Pixels.All(p => Nearby(target,
            (int)Math.Round((double)(from.Right - 1 - p.X) * (to.Width - 1) / (from.Width - 1)),
            (int)Math.Round((double)(from.Bottom - 1 - p.Y) * (to.Height - 1) / (from.Height - 1)), tolerance));
    }

    private static bool Nearby(HashSet<(int X, int Y)> pixels, int x, int y, int radius)
    {
        for (var dy = -radius; dy <= radius; dy++)
        for (var dx = -radius; dx <= radius; dx++)
            if (pixels.Contains((x + dx, y + dy))) return true;
        return false;
    }

    private static double Distance(Color a, Color b) => Math.Sqrt(
        Math.Pow(a.R - b.R, 2) + Math.Pow(a.G - b.G, 2) + Math.Pow(a.B - b.B, 2));

    private sealed class Arrow(HashSet<(int X, int Y)> pixels)
    {
        public HashSet<(int X, int Y)> Pixels { get; } = pixels;
        public int Left { get; } = pixels.Min(p => p.X);
        public int Right { get; } = pixels.Max(p => p.X) + 1;
        public int Top { get; } = pixels.Min(p => p.Y);
        public int Bottom { get; } = pixels.Max(p => p.Y) + 1;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }
}
