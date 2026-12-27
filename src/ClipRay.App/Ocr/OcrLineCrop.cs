using SkiaSharp;

namespace ClipRay.App.Ocr;

// Blank vertical padding can reduce a small label to a handful of CTC columns.
// Preserve every nonuniform row, the entire width and the original detector
// geometry. Only the recognizer sees this view, never masking or selection.
internal static class OcrLineCrop
{
    internal static SKBitmap? Focus(SKBitmap crop, OcrLineRecognitionCache.Pixels pixels, bool screenCapture = false)
    {
        var height = pixels.Height;
        // At a fixed network height the horizontal decoding steps also
        // depend on vertical padding. Keep short controls at training scale.
        var compact = pixels.Width < height * 3;
        if (height < 18 || compact && (!screenCapture || pixels.Width < height * 1.6)) return null;
        var rowBytes = checked(pixels.Width * 4);
        var data = pixels.Bytes;
        bool Blank(int row)
        {
            var start = row * rowBytes;
            // A highlighted row can have a slightly different solid backdrop
            // at the edge. It must still be flat across its entire width.
            if (compact && (Math.Abs(data[start] - data[0]) > 12 || Math.Abs(data[start + 1] - data[1]) > 12
                || Math.Abs(data[start + 2] - data[2]) > 12)) return false;
            var reference = compact ? start : 0;
            for (var index = start; index < start + rowBytes; index += 4)
                if (data[index + 3] != 255 || Math.Abs(data[index] - data[reference]) > 6
                    || Math.Abs(data[index + 1] - data[reference + 1]) > 6 || Math.Abs(data[index + 2] - data[reference + 2]) > 6)
                    return false;
            return true;
        }

        var first = 0;
        var last = height - 1;
        while (first <= last && Blank(first)) first++;
        while (last >= first && Blank(last)) last--;
        var inkHeight = last - first + 1;
        if (inkHeight < 7) return null;
        var padding = Math.Max(3, (int)Math.Round(inkHeight * .2));
        var top = first - padding;
        var bottom = last + 1 + padding;
        if (compact)
        {
            var cut = Math.Min((int)Math.Round(height * .18), Math.Min(first, height - 1 - last) - 3);
            if (inkHeight * 2 > height || cut < 2 || !HasSeparatedGlyphs(pixels, first, last)) return null;
            top = cut;
            bottom = height - cut;
        }
        else if (inkHeight * 2 > height)
        {
            if (!screenCapture || pixels.Width < height * 4) return null;
            // An adjacent line can just touch one edge of a wide detector
            // box. Preserve that edge and remove only the opposite blank rows.
            if (pixels.Width >= height * 6 && (first == 0 && height - 1 - last >= 8
                || last == height - 1 && first >= 8))
            {
                top = Math.Max(0, first - 5);
                bottom = Math.Min(height, last + 6);
            }
            else if (inkHeight > height * .65) return null;
        }
        if (top < 0 || bottom > height || (bottom - top) * 2 < height || bottom - top >= height) return null;
        var focused = new SKBitmap();
        if (crop.ExtractSubset(focused, new SKRectI(0, top, pixels.Width, bottom))) return focused;
        focused.Dispose();
        return null;
    }

    private static bool HasSeparatedGlyphs(OcrLineRecognitionCache.Pixels pixels, int first, int last)
    {
        // Require at least four ink islands. A detached icon and a label
        // can fit the same aspect ratio, but leave a much wider gutter.
        var height = last - first + 1;
        var data = pixels.Bytes;
        int left = -1, right = -1, gaps = 0;
        for (var x = 0; x < pixels.Width; x++)
        for (var y = first; y <= last; y++)
        {
            var index = (y * pixels.Width + x) * 4;
            if (data[index + 3] != 255) return false;
            if (Math.Abs(data[index] - data[0]) < 60 && Math.Abs(data[index + 1] - data[1]) < 60
                && Math.Abs(data[index + 2] - data[2]) < 60) continue;
            if (left < 0) left = x;
            else if (x - right > 1)
            {
                if ((x - right - 1) * 2 >= height) return false;
                gaps++;
            }
            right = x;
            break;
        }
        return gaps >= 3 && right - left + 1 >= height * 3;
    }
}
