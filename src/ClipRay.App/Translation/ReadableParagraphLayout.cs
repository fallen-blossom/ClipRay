using System.Drawing;
using ClipRay.App.Ocr;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Translation;

/// <summary>Allocates text space; source erasure is deliberately not an input or output.</summary>
internal static class ReadableParagraphLayout
{
    public static PixelRect Allocate(Bitmap source, VisualTextRegion region,
        IReadOnlyList<VisualTextRegion> regions, string text, SourceVisualStyle style,
        IReadOnlyList<TranslatedVisualStyleRun> styleRuns)
    {
        var original = region.Bounds;
        if (original.IsEmpty || Math.Abs(style.RotationDegrees) > .001) return original;

        // A row cell is a physical container, not a paragraph inferred from the
        // translated string's length. Its icon gutter and next column remain
        // protected even when a filename needs more space than its OCR box.
        var available = region.SceneContainer?.TextBounds ?? original;
        if (region.SceneContainer is not null && !available.IsEmpty)
        {
            available = Intersect(available, new(0, 0, source.Width, source.Height));
            foreach (var line in region.Lines)
                if (line.SelectionBounds is { } selected) available = Intersect(available, selected);
            if (available.IsEmpty) return original;
            return CanOccupy(source, original, available) ? available : original;
        }
        if (region.Role is not (VisualTextRole.Body or VisualTextRole.Heading)) return original;

        var size = style.EstimatedFontSizePixels ?? style.GlyphHeightPixels / TranslationTextLayoutPolicy.VisibleGlyphRatio;
        var lineHeight = size * Math.Clamp(style.LineHeightPixels / size, .95, 1.5);
        if (!double.IsFinite(size + lineHeight) || size <= 0) return original;
        var trial = new TranslationTextLayout(true, size, lineHeight, style.FontWeight,
            style.FontCategory, style.IsItalic, style.Alignment, style.RotationDegrees,
            TranslationTextLayoutPolicy.FontFamilyFor(style.FontCategory))
            { SourceFontSizePixels = size, StyleRuns = styleRuns };
        var formatted = TranslationTextLayoutPolicy.Format(text, original.Width, trial, System.Windows.Media.Brushes.Black);
        var required = Math.Ceiling(Math.Max(formatted.Height,
            formatted.BuildGeometry(new System.Windows.Point()).Bounds.Bottom));
        if (required <= original.Height + .5) return original;

        // A one-line heading or independently painted field row can grow into
        // verified empty space on its own row.
        // Growing only downward turns an ordinary acronym/gloss into a tall
        // narrow column even when the card header has enough horizontal room.
        if (region.Lines.Count == 1 && (region.Role == VisualTextRole.Heading
            || region.Lines[0].WhitespaceRepair == OcrNativeWhitespaceRepair.FieldBoundaryEvidence))
        {
            var right = (double)source.Width;
            foreach (var line in region.Lines)
            {
                if (line.SelectionBounds is not { } selected) continue;
                if (original.Left < selected.Left || original.Right > selected.Right
                    || original.Top < selected.Top || original.Bottom > selected.Bottom) return original;
                right = Math.Min(right, selected.Right);
            }
            foreach (var other in regions)
            {
                if (ReferenceEquals(other, region) || other.Bounds.Bottom <= original.Top
                    || other.Bounds.Top >= original.Bottom || other.Bounds.Right <= original.Left) continue;
                if (other.Bounds.Left < original.Right) { right = original.Right; break; }
                right = Math.Min(right, other.Bounds.Left - 2);
            }
            var availableWidth = Math.Floor(right) - original.Left;
            if (availableWidth > original.Width)
            {
                var wide = TranslationTextLayoutPolicy.Format(text, availableWidth, trial, System.Windows.Media.Brushes.Black);
                var ink = wide.BuildGeometry(new System.Windows.Point()).Bounds;
                var headingHeight = Math.Ceiling(Math.Max(wide.Height, ink.Bottom));
                var width = Math.Ceiling(Math.Max(wide.WidthIncludingTrailingWhitespace, ink.Right));
                var horizontal = new PixelRect(original.X, original.Y, width, original.Height);
                if (headingHeight <= original.Height + .5 && width <= availableWidth
                    && CanOccupy(source, original, horizontal)) return horizontal;
            }
        }

        var bottom = Math.Min(source.Height, original.Bottom + Math.Min(256, Math.Max(original.Height * 2, lineHeight * 4)));
        foreach (var line in region.Lines)
        {
            if (line.SelectionBounds is not { } selected) continue;
            if (original.Left < selected.Left || original.Right > selected.Right || original.Top < selected.Top)
                return original;
            bottom = Math.Min(bottom, selected.Bottom);
        }
        foreach (var other in regions)
        {
            if (ReferenceEquals(other, region) || other.Bounds.Left >= original.Right
                || other.Bounds.Right <= original.Left || other.Bounds.Bottom <= original.Top) continue;
            if (other.Bounds.Top >= original.Bottom)
                bottom = Math.Min(bottom, other.Bounds.Top - 2);
            else return original;
        }
        var height = (int)required;
        if (original.Top + height > Math.Floor(bottom) || original.Left < 0 || original.Right > source.Width)
            return original;

        var strip = Rectangle.FromLTRB((int)Math.Floor(original.Left), (int)Math.Ceiling(original.Bottom),
            (int)Math.Ceiling(original.Right), (int)Math.Ceiling(original.Top + height));
        return IsSmoothBlankArea(source, strip)
            ? new(original.X, original.Y, original.Width, height) : original;
    }

    // Validate a retained placement without regrouping or reflowing it. Newly
    // occupied space belongs to the source, so it requires a fresh plan.
    internal static bool CanOccupy(Bitmap source, PixelRect original, PixelRect target)
    {
        if (target.Left < 0 || target.Top < 0 || target.Right > source.Width || target.Bottom > source.Height)
            return false;
        var strips = new[]
        {
            new PixelRect(target.Left, target.Top, target.Width, Math.Max(0, Math.Min(target.Bottom, original.Top) - target.Top)),
            new PixelRect(target.Left, Math.Max(target.Top, original.Bottom), target.Width,
                Math.Max(0, target.Bottom - Math.Max(target.Top, original.Bottom))),
            new PixelRect(target.Left, Math.Max(target.Top, original.Top),
                Math.Max(0, Math.Min(target.Right, original.Left) - target.Left),
                Math.Max(0, Math.Min(target.Bottom, original.Bottom) - Math.Max(target.Top, original.Top))),
            new PixelRect(Math.Max(target.Left, original.Right), Math.Max(target.Top, original.Top),
                Math.Max(0, target.Right - Math.Max(target.Left, original.Right)),
                Math.Max(0, Math.Min(target.Bottom, original.Bottom) - Math.Max(target.Top, original.Top))),
        };
        return strips.Where(strip => !strip.IsEmpty).All(strip => IsSmoothBlankArea(source,
            Rectangle.FromLTRB((int)Math.Ceiling(strip.Left), (int)Math.Ceiling(strip.Top),
                (int)Math.Floor(strip.Right), (int)Math.Floor(strip.Bottom))));
    }

    private static bool IsSmoothBlankArea(Bitmap source, Rectangle strip)
    {
        // Include rows below the strip so a faint divider at its bottom edge
        // cannot be mistaken for a smooth gradient. Rows inside the OCR box
        // may contain descenders and are intentionally not sampled here.
        if (strip.Width <= 0 || strip.Height <= 0) return true;
        var bottom = Math.Min(source.Height - 1, strip.Bottom + 1);
        var lastX = Math.Min(source.Width - 1, strip.Right - 1);
        var width = lastX - strip.Left + 1;
        var argb = BitmapPixelRegion.ReadArgb(source, new(strip.Left, strip.Top, width, bottom - strip.Top + 1));
        var upperLeft = Color.FromArgb(argb[0]);
        var upperRight = Color.FromArgb(argb[width - 1]);
        var lowerLeft = Color.FromArgb(argb[argb.Length - width]);
        var lowerRight = Color.FromArgb(argb[^1]);
        var index = 0;
        for (var y = strip.Top; y <= bottom; y++)
        {
            var fy = bottom == strip.Top ? 0 : (y - strip.Top) / (double)(bottom - strip.Top);
            for (var x = strip.Left; x <= lastX; x++)
            {
                var pixel = Color.FromArgb(argb[index++]);
                if (pixel.A != 255) return false;
                var fx = width == 1 ? 0 : (x - strip.Left) / (double)(width - 1);
                if (!Smooth(pixel.R, upperLeft.R, upperRight.R, lowerLeft.R, lowerRight.R, fx, fy)
                    || !Smooth(pixel.G, upperLeft.G, upperRight.G, lowerLeft.G, lowerRight.G, fx, fy)
                    || !Smooth(pixel.B, upperLeft.B, upperRight.B, lowerLeft.B, lowerRight.B, fx, fy)) return false;
            }
        }
        return true;
    }

    private static bool Smooth(byte value, byte a, byte b, byte c, byte d, double x, double y) =>
        Math.Abs(value - ((a * (1 - x) + b * x) * (1 - y) + (c * (1 - x) + d * x) * y)) <= 1.25;

    private static PixelRect Intersect(PixelRect first, PixelRect second)
    {
        var left = Math.Max(first.Left, second.Left);
        var top = Math.Max(first.Top, second.Top);
        return new(left, top, Math.Max(0, Math.Min(first.Right, second.Right) - left),
            Math.Max(0, Math.Min(first.Bottom, second.Bottom) - top));
    }
}
