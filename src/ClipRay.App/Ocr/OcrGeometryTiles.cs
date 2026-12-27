using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ClipRay.App.Ocr;

// Pack only sparse captures. Keep one padded, unscaled copy of every eligible
// line and map evidence back to that line alone, even for duplicate labels.
internal static class OcrGeometryTiles
{
    private sealed record Tile(int Index, Rectangle Source, Rectangle Target);

    internal static async Task<IReadOnlyList<OcrTextBlock>?> TryRefineAsync(
        Bitmap source, IReadOnlyList<OcrTextBlock> primary, Rectangle bounds,
        Func<Bitmap, CancellationToken, Task<IReadOnlyList<OcrWord>>> recognize, CancellationToken token)
    {
        var area = (long)bounds.Width * bounds.Height;
        if (area < 800_000) return null;
        var lines = new List<(int Index, Rectangle Source)>();
        long occupied = 0;
        const int gap = 12;
        for (var i = 0; i < primary.Count; i++)
        {
            if (primary[i].Words.Count > 1) continue;
            var box = primary[i].Bounds;
            var pad = Math.Max(6, (int)Math.Ceiling(box.Height * .40));
            var crop = Rectangle.FromLTRB((int)Math.Floor(box.Left) - pad, (int)Math.Floor(box.Top) - pad,
                (int)Math.Ceiling(box.Right) + pad, (int)Math.Ceiling(box.Bottom) + pad);
            crop.Intersect(bounds);
            if (crop.Width <= 0 || crop.Height <= 0) return null;
            lines.Add((i, crop));
            occupied += (long)(crop.Width + gap) * (crop.Height + gap);
        }
        if (lines.Count < 6 || occupied > area * .55) return null;

        var width = Math.Max(lines.Max(item => item.Source.Width), (int)Math.Ceiling(Math.Sqrt(occupied)));
        var tiles = new List<Tile>(lines.Count);
        var x = 0;
        var y = 0;
        var bottom = 0;
        foreach (var (index, rect) in lines.OrderByDescending(item => item.Source.Height))
        {
            if (x + rect.Width > width)
            {
                x = 0;
                y = bottom + gap;
            }
            var target = new Rectangle(x, y, rect.Width, rect.Height);
            bottom = Math.Max(bottom, target.Bottom);
            tiles.Add(new(index, rect, target));
            x = target.Right + gap;
        }
        if ((long)width * bottom > area * .55) return null;

        using var packed = new Bitmap(width, bottom, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(packed))
        {
            graphics.Clear(Color.White);
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.CompositingMode = CompositingMode.SourceCopy;
            foreach (var tile in tiles)
            {
                token.ThrowIfCancellationRequested();
                graphics.DrawImage(source, tile.Target, tile.Source, GraphicsUnit.Pixel);
            }
        }

        var evidence = await recognize(packed, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var result = primary.ToArray();
        foreach (var tile in tiles)
        {
            token.ThrowIfCancellationRequested();
            var dest = tile.Target;
            var words = evidence.Where(word =>
                word.Bounds.Left >= dest.Left && word.Bounds.Right <= dest.Right
                && word.Bounds.Top >= dest.Top && word.Bounds.Bottom <= dest.Bottom)
                .Select(word => OcrStyleGeometryRefiner.Restore(word,
                    tile.Source.X - dest.X, tile.Source.Y - dest.Y)).ToArray();
            if (words.Length >= 2)
                result[tile.Index] = OcrStyleGeometryRefiner.Refine([primary[tile.Index]], words)[0];
        }
        return result;
    }
}
