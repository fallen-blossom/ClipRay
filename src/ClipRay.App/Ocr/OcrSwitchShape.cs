using System.Runtime.InteropServices;
using SkiaSharp;

namespace ClipRay.App.Ocr;

// A detector sometimes sees just a switch thumb as a low-confidence glyph.
// Require a complete, flat, two-tone switch surrounded by blank margins.
// A letter, checkbox, label or ambiguous silhouette keeps normal review.
internal static class OcrSwitchShape
{
    internal static bool IsSwitch(SKBitmap image, SKRectI box, IReadOnlyList<ScriptOcrCandidate> reads)
    {
        if (reads.Count < 2 || reads.Any(r => r.Text.Trim().Length > 1
                || r.Text.Length > 0 && (!r.HasRawConfidence || !double.IsFinite(r.Confidence) || r.Confidence >= .8))
            || image.ColorType != SKColorType.Bgra8888 || box.Width is < 8 or > 200 || box.Height is < 8 or > 120)
            return false;

        var x0 = Math.Max(0, box.Left - box.Height);
        var x1 = Math.Min(image.Width, box.Right + box.Height);
        var pixels = MemoryMarshal.Cast<byte, uint>(image.GetPixelSpan());
        var stride = image.RowBytes / 4;
        var background = pixels[box.Top * stride + x0];
        if (background >> 24 != 255) return false;
        int left = x1, top = box.Bottom, right = -1, bottom = -1;
        for (var y = box.Top; y < box.Bottom; y++)
        for (var x = x0; x < x1; x++)
        {
            if (pixels[y * stride + x] == background) continue;
            left = Math.Min(left, x); right = Math.Max(right, x);
            top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }
        int width = right - left + 1, height = bottom - top + 1;
        if (left <= x0 || top <= box.Top || right >= x1 - 1 || bottom >= box.Bottom - 1
            || height < 10 || width < height * 1.7 || width > height * 3.2
            || box.MidX < left || box.MidX > right || box.MidY < top || box.MidY > bottom) return false;

        // Fractional DPI can blend the outer pixel of both rectangles.
        // The track and thumb interiors must still be perfectly solid.
        var track = pixels[(top + 1) * stride + left + 1];
        if (track == background || track >> 24 != 255) return false;
        int l = right, r = left, t = bottom, b = top, count = 0;
        for (var y = top + 1; y < bottom; y++)
        for (var x = left + 1; x < right; x++)
        {
            var pixel = pixels[y * stride + x];
            if (pixel == track) continue;
            if (pixel >> 24 != 255) return false;
            l = Math.Min(l, x); r = Math.Max(r, x);
            t = Math.Min(t, y); b = Math.Max(b, y);
            count++;
        }
        var side = b - t + 1;
        if (side < 5 || r - l < 4) return false;
        var thumb = pixels[(t + 1) * stride + l + 1];
        for (var y = t + 1; y < b; y++)
        for (var x = l + 1; x < r; x++)
            if (pixels[y * stride + x] != thumb) return false;
        var inset = Math.Min(l - left, right - r);
        return side >= height * .45 && side <= height * .87
            && Math.Abs(r - l + 1 - side) <= 2 && count == (r - l + 1) * side
            && inset > 0 && t > top && b < bottom
            && Math.Abs((t - top) - (bottom - b)) <= 2
            && Math.Abs(inset - (t - top)) <= 2;
    }
}
