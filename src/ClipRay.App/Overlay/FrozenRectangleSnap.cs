using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipRay.Core.Geometry;
using Point = System.Drawing.Point;

namespace ClipRay.App.Overlay;

/// <summary>
/// A conservative fallback for a custom-drawn surface with no useful automation children.
/// Only reads a bounded tile of the already frozen frame. No desktop access, OCR or retained
/// cross-capture cache. Coordinates at the public boundary are physical screen pixels.
/// </summary>
internal sealed class FrozenRectangleSnap(BitmapSource source, int originX, int originY)
{
    private const int TileWidth = 1152, TileHeight = 720;
    private const int MaxEdges = 7;
    private readonly object _gate = new();
    private Int32Rect _tile;
    private int[]? _pixels;

    internal PixelRect? Find(Point point, PixelRect container)
    {
        if (container.Width < 32 || container.Height < 22 || !source.IsFrozen) return null;
        var x = point.X - originX;
        var y = point.Y - originY;
        if ((uint)x >= source.PixelWidth || (uint)y >= source.PixelHeight) return null;
        lock (_gate)
        {
            LoadTile(x, y);
            var localX = x - _tile.X;
            var localY = y - _tile.Y;
            var left = Math.Max(1, (int)Math.Ceiling(container.Left - originX) - _tile.X);
            var top = Math.Max(1, (int)Math.Ceiling(container.Top - originY) - _tile.Y);
            var right = Math.Min(_tile.Width - 1, (int)Math.Floor(container.Right - originX) - _tile.X);
            var bottom = Math.Min(_tile.Height - 1, (int)Math.Floor(container.Bottom - originY) - _tile.Y);
            if (left > localX || top > localY || right <= localX || bottom <= localY) return null;

            Span<int> xs = stackalloc int[MaxEdges * 2];
            Span<int> ys = stackalloc int[MaxEdges * 2];
            var nl = Edges(true, localY, localX, left, -1, xs[..MaxEdges]);
            var nr = Edges(true, localY, localX + 1, right, 1, xs[MaxEdges..]);
            if (nl == 0 || nr == 0) return null;
            var nt = Edges(false, localX, localY, top, -1, ys[..MaxEdges]);
            var nb = Edges(false, localX, localY + 1, bottom, 1, ys[MaxEdges..]);
            var best = int.MaxValue;
            PixelRect? result = null;
            foreach (var l in xs[..nl])
            foreach (var r in xs.Slice(MaxEdges, nr))
            {
                if (r - l < 28) continue;
                foreach (var t in ys[..nt])
                foreach (var b in ys.Slice(MaxEdges, nb))
                {
                    var w = r - l;
                    var h = b - t;
                    var area = w * h;
                    if (h < 18 || area >= best || area > container.Width * container.Height * 0.94) continue;
                    // All four edges must agree along their length. A pair of dividers,
                    // text strokes, random texture or a gradient must not make a box.
                    if (!Straight(true, l, t, b) || !Straight(true, r, t, b) ||
                        !Straight(false, t, l, r) || !Straight(false, b, l, r)) continue;
                    best = area;
                    result = new PixelRect(originX + _tile.X + l, originY + _tile.Y + t, w, h);
                }
            }
            return result;
        }
    }

    private void LoadTile(int x, int y)
    {
        if (_pixels != null && (x >= _tile.X + 220 || _tile.X == 0)
            && (x < _tile.X + _tile.Width - 220 || _tile.X + _tile.Width == source.PixelWidth)
            && (y >= _tile.Y + 140 || _tile.Y == 0)
            && (y < _tile.Y + _tile.Height - 140 || _tile.Y + _tile.Height == source.PixelHeight)) return;
        var w = Math.Min(TileWidth, source.PixelWidth);
        var h = Math.Min(TileHeight, source.PixelHeight);
        var tile = new Int32Rect(Math.Clamp(x - w / 2, 0, source.PixelWidth - w),
            Math.Clamp(y - h / 2, 0, source.PixelHeight - h), w, h);
        var input = source.Format == PixelFormats.Pbgra32 || source.Format == PixelFormats.Bgra32 || source.Format == PixelFormats.Bgr32
            ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        _pixels ??= new int[w * h];
        input.CopyPixels(tile, _pixels, w * 4, 0);
        _tile = tile;
    }

    // Merge the two transitions of a thin border and keep its outside pixel.
    private int Edges(bool vertical, int cross, int start, int end, int step, Span<int> edges)
    {
        var count = 0;
        var limit = vertical ? _tile.Height : _tile.Width;
        for (int p = start; step > 0 ? p <= end : p >= end; p += step)
        {
            var votes = 0;
            for (var offset = -6; offset <= 6; offset += 2)
            {
                var v = cross + offset;
                if ((uint)v < limit && Transition(vertical, p, v, out _) && ++votes >= 4) break;
            }
            if (votes < 4) continue;
            if (count > 0 && Math.Abs(edges[count - 1] - p) <= 2) edges[count - 1] = p;
            else if (count < MaxEdges) edges[count++] = p;
            else break;
        }
        return count;
    }

    private bool Straight(bool vertical, int p, int from, int to)
    {
        // Require consistent edge colours as well as contrast. Otherwise a photo
        // with high-frequency noise could satisfy the contrast test everywhere.
        const int samples = 17;
        var margin = Math.Min(6, (to - from) / 5);
        var matches = 0;
        var reference = 0;
        for (var i = 0; i < samples; i++)
        {
            var v = from + margin + i * (to - from - 1 - 2 * margin) / (samples - 1);
            if (!Transition(vertical, p, v, out var color)) continue;
            if (matches == 0) reference = color;
            if (Distance(reference, color) <= 22) matches++;
        }
        return matches >= 14;
    }

    private bool Transition(bool vertical, int p, int v, out int color)
    {
        var i = vertical ? v * _tile.Width + p : p * _tile.Width + v;
        var prior = _pixels![i - (vertical ? 1 : _tile.Width)];
        color = _pixels[i];
        return Distance(prior, color) >= 18;
    }

    private static int Distance(int a, int b) =>
        Math.Max(Math.Abs((a & 255) - (b & 255)), Math.Max(
            Math.Abs(((a >> 8) & 255) - ((b >> 8) & 255)), Math.Abs(((a >> 16) & 255) - ((b >> 16) & 255))));
}
