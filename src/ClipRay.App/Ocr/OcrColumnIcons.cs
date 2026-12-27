using System.Drawing;
using System.Drawing.Text;
using System.Numerics;
using System.Text;
using System.Runtime.InteropServices;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Ocr;

// A detector can read an icon as a perfectly plausible short word. Keep the
// observation for layout, but require evidence from the image before skipping
// a second read. Never infer a graphic from the recognized string alone.
internal static class OcrColumnIcons
{
    private const int Side = 24;
    private sealed record Shape(int Width, int Height, int Count, uint[] Rows);
    private readonly record struct Candidate(int Index, PixelRect Box, double LabelLeft, bool Number);
    private static readonly Lazy<Shape[]> Templates = new(CreateTemplates);

    internal static bool OwnsRegion(VisualTextRegion region)
    {
        if (region.Lines.Count != 1 || region.OriginalOcrWords is not [{ IsColumnIcon: true } word]
            || region.SourceText.Trim().Length > 3 || region.SourceText.Trim() != word.Text.Trim())
            return false;
        var box = region.Bounds;
        var original = word.Bounds;
        return CenterX(box) >= original.Left && CenterX(box) < original.Right
            && CenterY(box) >= original.Top && CenterY(box) < original.Bottom
            && box.Width <= original.Width * 1.25 && box.Height <= original.Height * 1.25;
    }

    internal static IReadOnlyList<OcrWord> Mark(Bitmap bitmap, IReadOnlyList<OcrWord> words, CancellationToken token)
    {
        // A repeated gutter needs three separate rows, each with its own label.
        if (words.Count < 6) return words;
        try
        {
            var candidates = new List<Candidate>();
            for (var i = 0; i < words.Count; i++)
            {
                var word = words[i];
                var box = word.Bounds;
                if (!word.IsDetectedLine || word.Text.Trim().Length is 0 or > 3
                    || box.Height is < 14 or > 72 || box.Width / box.Height is < .6 or > 1.5) continue;
                token.ThrowIfCancellationRequested();
                OcrWord? label = null;
                foreach (var other in words)
                {
                    if (other.Bounds.Left <= box.Right || other.Bounds.Left - box.Right > 6 * box.Height
                        || Math.Abs(CenterY(other.Bounds) - CenterY(box)) > .65 * box.Height) continue;
                    if (label is null || other.Bounds.Left < label.Bounds.Left) label = other;
                }
                if (label is null || label.Bounds.Left - box.Right < .65 * box.Height
                    || label.Bounds.Width < box.Width * 1.5 || label.Text.Count(char.IsLetter) < 3) continue;
                candidates.Add(new(i, box, label.Bounds.Left, word.Text.Trim().All(char.IsDigit)));
            }

            if (candidates.Count < 3) return words;
            OcrWord[]? marked = null;
            foreach (var item in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!InIconColumn(candidates, item)) continue;
                var b = item.Box;
                var rect = Rectangle.FromLTRB((int)Math.Floor(b.Left), (int)Math.Floor(b.Top),
                    (int)Math.Ceiling(b.Right), (int)Math.Ceiling(b.Bottom));
                if (rect.Left < 0 || rect.Top < 0 || rect.Right > bitmap.Width || rect.Bottom > bitmap.Height) continue;
                var dots = words[item.Index].Text.Trim() is "..." or "…" or "···";
                var sample = ReadShape(bitmap, rect, dots);
                if (sample is null)
                {
                    // A tight detector box can touch the last ink pixel. Require a
                    // real surrounding margin and the same shape test on the retry.
                    rect.Inflate(2, 2);
                    if (rect.Left < 0 || rect.Top < 0 || rect.Right > bitmap.Width || rect.Bottom > bitmap.Height) continue;
                    sample = ReadShape(bitmap, rect, dots);
                }
                if (sample is null || !(dots && IsMenuEllipsis(sample) || IsSolidDot(sample)
                    || Templates.Value.Any(template => Matches(sample, template)))) continue;
                marked ??= words.ToArray();
                marked[item.Index] = words[item.Index] with { IsColumnIcon = true };
            }
            return marked ?? words;
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or InvalidOperationException)
        {
            // Font and rasterization support are optional. Retain the full OCR path.
            return words;
        }
    }

    private static double CenterX(PixelRect box) => box.Left + box.Width / 2;
    private static double CenterY(PixelRect box) => box.Top + box.Height / 2;

    private static bool InIconColumn(List<Candidate> candidates, Candidate item)
    {
        var b = item.Box;
        int count = 0, numbers = 0;
        double? firstPeer = null;
        bool separate = false;
        foreach (var peer in candidates)
        {
            if (Math.Abs(CenterX(peer.Box) - CenterX(b)) > b.Height * .5
                || Math.Abs(peer.LabelLeft - item.LabelLeft) > b.Height * .5) continue;
            count++;
            if (peer.Number) numbers++;
            var y = CenterY(peer.Box);
            if (Math.Abs(y - CenterY(b)) < b.Height) continue;
            firstPeer ??= y;
            if (Math.Abs(firstPeer.Value - y) >= b.Height) separate = true;
        }
        return separate && numbers * 2 < count;
    }

    private static Shape[] CreateTemplates()
    {
        // No simple rings, solid circles (easily confused with numbered
        // badges), letters or digits. Only local system font glyphs are used.
        const string glyphs = "☀☁☂☃★☆☎☏☑☒☕☘☙☚☛☞☜☼☾☽♔♕♖♗♘♙♠♣♥♦♪♫⚐⚑⚒⚓⚙⚠⚡⛭✂✉✎✏✓✔✦✧✩✪✱✸✿❄❖➜➤⏯⏮⏭⌘ⓘ◈◉◎◐◑◒◔◕▷▶▸↗↘↙↖⇄⇅⇆⇐⇒⇑⇓▨▧✈✚❯🔍🔎🔔🔕🎵🎶⭐🔥📄📁📂📷📌📎📝📅💬🔗🔒🔓🔊🔇";
        using var image = new Bitmap(54, 54);
        var results = new List<Shape>();
        foreach (var light in new[] { false, true })
        foreach (var size in new[] { 14, 16, 17, 18, 19, 20, 22, 24, 26, 28, 32 })
        {
            using var font = new Font("Segoe UI Symbol", size, GraphicsUnit.Pixel);
            if (!font.Name.Equals("Segoe UI Symbol", StringComparison.OrdinalIgnoreCase)) return [];
            // Supplementary-plane glyphs are single symbols, not two UTF-16 templates.
            using var g = Graphics.FromImage(image);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            foreach (var symbol in glyphs.EnumerateRunes())
            {
                g.Clear(light ? Color.Black : Color.White);
                g.DrawString(symbol.ToString(), font, light ? Brushes.White : Brushes.Black, 3, 3);
                if (ReadShape(image, new Rectangle(Point.Empty, image.Size)) is { } shape) results.Add(shape);
            }
        }
        return results.ToArray();
    }

    private static bool IsMenuEllipsis(Shape shape)
    {
        if (shape.Height is < 2 or > 7 || shape.Width < shape.Height * 3) return false;
        uint occupied = 0;
        foreach (var row in shape.Rows) occupied |= row;
        var groups = 0;
        var first = -1;
        for (int x = 0; x <= Side; x++)
        {
            if ((occupied & (1u << x)) != 0)
            {
                if (first < 0) first = x;
                continue;
            }
            if (first < 0) continue;
            if (x - first is < 2 or > 7 || groups >= 3 || Math.Abs((x + first - 1) / 2d - (2 + groups * 9.5)) > 2)
                return false;
            groups++;
            first = -1;
        }
        return groups == 3;
    }

    private static Shape? ReadShape(Bitmap image, Rectangle rect, bool allowShortDots = false)
    {
        var pixels = BitmapPixelRegion.ReadArgb(image, rect);
        static int Light(int p) => ((p >> 16) & 255) + 2 * ((p >> 8) & 255) + (p & 255);
        var background = Light(pixels[0]);
        int contrast = 0;
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = Math.Abs(Light(pixels[i]) - background);
            contrast = Math.Max(contrast, pixels[i]);
        }
        if (contrast < 180) return null;
        int left = rect.Width, top = rect.Height, right = -1, bottom = -1;
        for (int y = 0; y < rect.Height; y++)
        for (int x = 0; x < rect.Width; x++)
        {
            if (pixels[y * rect.Width + x] * 2 < contrast) continue;
            left = Math.Min(x, left);
            right = Math.Max(x, right);
            top = Math.Min(y, top);
            bottom = Math.Max(y, bottom);
        }
        int width = right - left + 1, height = bottom - top + 1;
        if (width < 8 || height < (allowShortDots ? 2 : 8) || left < 1 || top < 1 || right >= rect.Width - 1 || bottom >= rect.Height - 1)
            return null;
        var rows = new uint[Side];
        int count = 0;
        for (int y = 0; y < Side; y++)
        for (int x = 0; x < Side; x++)
        {
            int sx = left + ((2 * x + 1) * width) / (2 * Side);
            int sy = top + ((2 * y + 1) * height) / (2 * Side);
            if (pixels[sy * rect.Width + sx] * 2 < contrast) continue;
            rows[y] |= 1u << x;
            count++;
        }
        return count > 0 ? new(width, height, count, rows) : null;
    }

    private static bool IsSolidDot(Shape shape)
    {
        // A filled dot can be a near-perfect template match for a small numbered
        // badge. Require every interior pixel and no ink outside the rim.
        if (Math.Abs(shape.Width - shape.Height) > 1) return false;
        for (int y = 0; y < Side; y++)
        for (int x = 0; x < Side; x++)
        {
            int dx = x * 2 + 1 - Side, dy = y * 2 + 1 - Side;
            int r2 = dx * dx + dy * dy;
            bool ink = (shape.Rows[y] & (1u << x)) != 0;
            if (r2 < 20 * 20 && !ink || r2 > 27 * 27 && ink) return false;
        }
        return true;
    }

    private static bool Matches(Shape a, Shape b)
    {
        if (Math.Abs(a.Width - b.Width) > 1 || Math.Abs(a.Height - b.Height) > 1) return false;
        int intersection = 0;
        for (int i = 0; i < Side; i++) intersection += BitOperations.PopCount(a.Rows[i] & b.Rows[i]);
        return intersection >= .86 * (a.Count + b.Count - intersection);
    }
}
