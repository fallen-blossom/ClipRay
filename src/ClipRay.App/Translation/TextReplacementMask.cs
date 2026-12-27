using System.Drawing;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Translation;

public enum VisualSafetyConfidence
{
    Low,
    Medium,
    High,
}
public sealed class TextMaskResult : IDisposable
{
    private Bitmap? _mask;
    private readonly MaskPixels? _pixels;
    private readonly Size _sourceSize;
    private bool _disposed;

    public TextMaskResult(Bitmap mask, PixelRect bounds, VisualSafetyConfidence confidence)
    {
        _mask = mask;
        Bounds = bounds;
        Confidence = confidence;
    }

    internal TextMaskResult(Size sourceSize, MaskPixels pixels, PixelRect bounds, VisualSafetyConfidence confidence)
    {
        _sourceSize = sourceSize;
        _pixels = pixels;
        Bounds = bounds;
        Confidence = confidence;
    }

    public Bitmap Mask
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_mask is not null) return _mask;
            var bitmap = new Bitmap(_sourceSize.Width, _sourceSize.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                _pixels!.CopyTo(bitmap);
                return _mask = bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }
    }

    internal bool Covers(int x, int y) => _mask is { } bitmap
        ? bitmap.GetPixel(x, y).A != 0
        : _pixels!.Contains(x, y);

    public PixelRect Bounds { get; }
    public VisualSafetyConfidence Confidence { get; }

    public void Dispose()
    {
        _disposed = true;
        _mask?.Dispose();
    }
}

// Repair needs only local marks. Keep the original image-sized bitmap
// available to consumers that read or edit TextMaskResult.Mask.
internal sealed class MaskPixels(Rectangle area)
{
    private readonly int[] _argb = new int[checked(area.Width * area.Height)];

    private int Index(int x, int y) => (y - area.Top) * area.Width + x - area.Left;
    internal bool Contains(int x, int y) => area.Contains(x, y) && _argb[Index(x, y)] != 0;
    internal void Mark(int x, int y) => _argb[Index(x, y)] = -1;
    internal void CopyTo(Bitmap destination) => BitmapPixelRegion.WriteArgb(destination, area, _argb);
}

public static class TextReplacementMask
{
    private const double MinimumInkDistance = 30;

    public static TextMaskResult Build(Bitmap source, VisualTextRegion region,
        IReadOnlyList<PixelRect>? protectedNeighborBounds = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(region);
        // CTC word intervals locate style spans; blank/time-step boundaries can
        // cut through real glyphs. Follow connected ink into the detected parent
        // line, while leaving isolated, unrecognized icons in word gaps alone.
        var replacementLines = ReplacementLines(region).ToArray();
        var words = replacementLines.SelectMany(ReplacementWords).ToArray();
        var regionBounds = Clamp(region.Bounds, source);
        MaskPixels CreateMask(IEnumerable<PixelRect> areas)
        {
            var combined = Rectangle.Empty;
            foreach (var area in areas)
            {
                var clamped = Clamp(area, source);
                if (clamped.IsEmpty) continue;
                var crop = new Rectangle((int)clamped.X, (int)clamped.Y, (int)clamped.Width, (int)clamped.Height);
                combined = combined.IsEmpty ? crop : Rectangle.Union(combined, crop);
            }
            return new MaskPixels(combined);
        }

        if (words.Length == 0)
        {
            var controlMask = CreateMask([regionBounds]);
            if (region.Role == VisualTextRole.Control && !regionBounds.IsEmpty)
            {
                for (var y = (int)regionBounds.Top; y < (int)regionBounds.Bottom; y++)
                for (var x = (int)regionBounds.Left; x < (int)regionBounds.Right; x++)
                {
                    if (IsProtected(x, y, protectedNeighborBounds)) continue;
                    controlMask.Mark(x, y);
                }
                return new TextMaskResult(source.Size, controlMask, regionBounds, VisualSafetyConfidence.High);
            }
            return new TextMaskResult(source.Size, controlMask, regionBounds, VisualSafetyConfidence.Low);
        }

        var mask = CreateMask(words.Select(static word => word.Bounds));
        var marked = 0;
        foreach (var word in words)
        {
            var bounds = Clamp(word.Bounds, source);
            if (bounds.IsEmpty) continue;
            var backing = SampleBacking(source, bounds);
            var left = (int)bounds.Left;
            var top = (int)bounds.Top;
            var right = (int)bounds.Right;
            var bottom = (int)bounds.Bottom;
            var width = right - left;
            var pixels = BitmapPixelRegion.ReadArgb(source, new Rectangle(left, top, width, bottom - top));
            var ink = new List<(int X, int Y)>();
            for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
            {
                if (ColorDistance(Color.FromArgb(pixels[(y - top) * width + x - left]), backing) >= MinimumInkDistance)
                {
                    ink.Add((x, y));
                }
            }

            if (word.IsDetectedLine && word.RecognitionWords.Count > 0)
                ink = ConnectedRecognizedInk(ink, bounds, word.RecognitionWords, protectedNeighborBounds);

            foreach (var pixel in ink)
            {
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    var x = pixel.X + dx;
                    var y = pixel.Y + dy;
                    if (x < left || x >= right || y < top || y >= bottom) continue;
                    if (mask.Contains(x, y) || IsProtected(x, y, protectedNeighborBounds)) continue;
                    mask.Mark(x, y);
                    marked++;
                }
            }
        }

        if (marked == 0 && region.Role == VisualTextRole.Control)
        {
            // A failed parent-line seed cannot authorize clearing its gaps.
            var fallbackWords = replacementLines.SelectMany(static line =>
                ReplacementWords(line with { PrimaryRecognitionWords = [] })).ToArray();
            mask = CreateMask(fallbackWords.Select(static word => word.Bounds));
            foreach (var word in fallbackWords)
            {
                var bounds = Clamp(word.Bounds, source);
                for (var y = (int)bounds.Top; y < (int)bounds.Bottom; y++)
                for (var x = (int)bounds.Left; x < (int)bounds.Right; x++)
                {
                    if (IsProtected(x, y, protectedNeighborBounds)) continue;
                    mask.Mark(x, y);
                    marked++;
                }
            }
        }

        var confidence = marked == 0
            ? VisualSafetyConfidence.Low
            : region.Confidence == VisualStructureConfidence.Low
                ? VisualSafetyConfidence.Medium
                : VisualSafetyConfidence.High;
        return new TextMaskResult(source.Size, mask, regionBounds, confidence);
    }

    private struct RingCluster
    {
        internal int Count, First;
        internal long Red, Green, Blue;
    }

    internal static Color SampleBacking(Bitmap source, PixelRect bounds)
    {
        var innerLeft = Math.Clamp((int)Math.Floor(bounds.Left), 0, source.Width);
        var innerTop = Math.Clamp((int)Math.Floor(bounds.Top), 0, source.Height);
        var innerRight = Math.Clamp((int)Math.Ceiling(bounds.Right), innerLeft, source.Width);
        var innerBottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom), innerTop, source.Height);
        var left = Math.Max(0, innerLeft - 2);
        var top = Math.Max(0, innerTop - 2);
        var right = Math.Min(source.Width, innerRight + 2);
        var bottom = Math.Min(source.Height, innerBottom + 2);
        if (right <= left || bottom <= top) return Color.Black;
        var area = Rectangle.FromLTRB(left, top, right, bottom);
        var pixels = BitmapPixelRegion.ReadArgb(source, area);
        Color At(int x, int y) => Color.FromArgb(pixels[(y - top) * area.Width + x - left]);

        // Same 16-level channel bins, first-seen tie break and rounded mean as
        // the original grouping. Keep sums instead of every Color and group.
        const int channels = 0x00f0f0f0;
        var ringBins = new Dictionary<int, RingCluster>();
        var best = new RingCluster();
        var votes = 0;
        var majority = 0;
        var offset = 0;
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++, offset++)
        {
            var argb = pixels[offset];
            var key = argb & channels;
            if (x >= innerLeft && x < innerRight && y >= innerTop && y < innerBottom)
            {
                // The interior must reach 65%. Any eligible fill is therefore
                // the unique majority. Verify its actual count in a second pass.
                if (votes == 0) majority = key;
                votes += key == majority ? 1 : -1;
                continue;
            }

            ref var bin = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(ringBins, key, out var seen);
            if (!seen) bin.First = offset;
            bin.Count++;
            bin.Red += (argb >> 16) & 255;
            bin.Green += (argb >> 8) & 255;
            bin.Blue += argb & 255;
            if (bin.Count > best.Count || (bin.Count == best.Count && bin.First <= best.First)) best = bin;
        }
        if (best.Count == 0) return Color.Black;
        var ring = Color.FromArgb(255,
            (int)Math.Round((double)best.Red / best.Count),
            (int)Math.Round((double)best.Green / best.Count),
            (int)Math.Round((double)best.Blue / best.Count));

        // The page outside a rounded button can differ from its solid fill.
        // Use the first pixel in the winning bin, including its original alpha.
        if (votes == 0) return ring;
        var count = 0;
        var candidate = Color.Empty;
        for (var y = innerTop; y < innerBottom; y++)
        for (var x = innerLeft; x < innerRight; x++)
        {
            var pixel = pixels[(y - top) * area.Width + x - left];
            if ((pixel & channels) != majority) continue;
            if (++count > 1) continue;
            candidate = Color.FromArgb(pixel);
            if (Math.Max(candidate.R, Math.Max(candidate.G, candidate.B))
                - Math.Min(candidate.R, Math.Min(candidate.G, candidate.B)) < 48
                || ColorDistance(candidate, ring) < MinimumInkDistance) return ring;
        }
        if (count < (innerRight - innerLeft) * (innerBottom - innerTop) * .65) return ring;
        var centerX = (innerLeft + innerRight - 1) / 2;
        var centerY = (innerTop + innerBottom - 1) / 2;
        var matches = 0;
        if (ColorDistance(At(centerX, innerTop), candidate) < 24) matches++;
        if (ColorDistance(At(centerX, innerBottom - 1), candidate) < 24) matches++;
        if (ColorDistance(At(innerLeft, centerY), candidate) < 24) matches++;
        if (ColorDistance(At(innerRight - 1, centerY), candidate) < 24) matches++;
        return matches >= 3 ? candidate : ring;
    }

    private static string Compact(string text) => string.Concat(text.Where(static value => !char.IsWhiteSpace(value)));

    private static IEnumerable<ClipRay.App.Ocr.OcrTextBlock> ReplacementLines(VisualTextRegion region)
    {
        if (region.SceneContainer is null || region.SourceSlots.Count == 0) return region.Lines;
        // Cell normalization can split detector fragments or remove an icon.
        // Use original detector/CTC evidence for pixel ownership, bounded by
        // the physical text slot. Display normalization is not new OCR truth.
        return region.SourceSlots.Where(slot => !slot.IsDecoration).Select(slot =>
        {
            var line = slot.SourceBlock;
            var limit = line.SelectionBounds ?? region.Bounds;
            var left = Math.Max(region.Bounds.Left, limit.Left);
            var top = Math.Max(region.Bounds.Top, limit.Top);
            var right = Math.Min(region.Bounds.Right, limit.Right);
            var bottom = Math.Min(region.Bounds.Bottom, limit.Bottom);
            return line with { SelectionBounds = new(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top)) };
        });
    }

    private static IEnumerable<ClipRay.App.Ocr.OcrWord> ReplacementWords(ClipRay.App.Ocr.OcrTextBlock line)
    {
        var parents = line.PrimaryRecognitionWords;
        var parentText = Compact(string.Concat(parents.Select(static word => word.Text)));
        var text = Compact(line.Text);
        var matches = string.Equals(parentText, text, StringComparison.Ordinal)
            || line.SelectionBounds.HasValue && text.Length > 0
                && string.Equals(Compact(string.Concat(line.Words.Select(static word => word.Text))), text, StringComparison.Ordinal)
                && parentText.Contains(text, StringComparison.Ordinal);
        var useParents = matches && parents.Count > 0
            && parents.All(static word => word.IsDetectedLine && word.RecognitionWords.Count > 0);
        foreach (var word in useParents ? parents : line.Words)
        {
            if (line.SelectionBounds is not { } clip) { yield return word; continue; }
            clip = new PixelRect(Math.Max(clip.Left, line.Bounds.Left), Math.Max(clip.Top, line.Bounds.Top),
                Math.Max(0, Math.Min(clip.Right, line.Bounds.Right) - Math.Max(clip.Left, line.Bounds.Left)),
                Math.Max(0, Math.Min(clip.Bottom, line.Bounds.Bottom) - Math.Max(clip.Top, line.Bounds.Top)));
            var left = Math.Max(word.Bounds.Left, clip.Left);
            var top = Math.Max(word.Bounds.Top, clip.Top);
            var right = Math.Min(word.Bounds.Right, clip.Right);
            var bottom = Math.Min(word.Bounds.Bottom, clip.Bottom);
            if (right <= left || bottom <= top) continue;
            yield return word with
            {
                Bounds = new(left, top, right - left, bottom - top),
                // Seed only the selected glyph boxes, never an excluded sibling.
                RecognitionWords = useParents ? line.Words : word.RecognitionWords,
            };
        }
    }

    private static List<(int X,int Y)> ConnectedRecognizedInk(List<(int X,int Y)> ink, PixelRect bounds,
        IReadOnlyList<ClipRay.App.Ocr.OcrWord> recognized, IReadOnlyList<PixelRect>? protectedBounds)
    {
        var left=(int)bounds.Left; var top=(int)bounds.Top;
        var width=(int)bounds.Width; var height=(int)bounds.Height;
        var states=new byte[checked(width*height)];
        foreach(var pixel in ink)
            if(!IsProtected(pixel.X,pixel.Y,protectedBounds)) states[(pixel.Y-top)*width+pixel.X-left]=1;
        var output=new List<(int X,int Y)>();
        foreach(var pixel in ink)
        {
            var initial=(pixel.Y-top)*width+pixel.X-left;
            if(states[initial]!=1) continue;
            var component=new List<(int X,int Y)> {pixel};
            states[initial]=2;
            var hasRecognizedInk=false;
            for(var index=0;index<component.Count;index++)
            {
                var current=component[index];
                for (var i = 0; !hasRecognizedInk && i < recognized.Count; i++)
                {
                    var box = recognized[i].Bounds;
                    hasRecognizedInk = current.X >= box.Left && current.X < box.Right
                        && current.Y >= box.Top && current.Y < box.Bottom;
                }
                for(var dy=-1;dy<=1;dy++)
                for(var dx=-1;dx<=1;dx++)
                {
                    var x=current.X+dx-left; var y=current.Y+dy-top;
                    if(x<0||x>=width||y<0||y>=height||states[y*width+x]!=1) continue;
                    states[y*width+x]=2;
                    component.Add((x+left,y+top));
                }
            }
            if(hasRecognizedInk) output.AddRange(component);
        }
        return output;
    }

    private static bool IsProtected(int x, int y, IReadOnlyList<PixelRect>? protectedBounds)
    {
        if (protectedBounds is null) return false;
        foreach (var bounds in protectedBounds)
        {
            if (x >= bounds.Left && x < bounds.Right && y >= bounds.Top && y < bounds.Bottom)
                return true;
        }
        return false;
    }

    private static PixelRect Clamp(PixelRect bounds, Bitmap source)
    {
        var left = Math.Clamp((int)Math.Floor(bounds.Left), 0, source.Width);
        var top = Math.Clamp((int)Math.Floor(bounds.Top), 0, source.Height);
        var right = Math.Clamp((int)Math.Ceiling(bounds.Right), left, source.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom), top, source.Height);
        return new PixelRect(left, top, right - left, bottom - top);
    }

    private static double ColorDistance(Color first, Color second)
    {
        var red = first.R - second.R;
        var green = first.G - second.G;
        var blue = first.B - second.B;
        return Math.Sqrt(red * red + green * green + blue * blue);
    }
}
