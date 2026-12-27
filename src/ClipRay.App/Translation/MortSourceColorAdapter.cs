using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ClipRay.App.Ocr;
using ClipRay.App.Translation.Upstream.Mort;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Translation;

internal static class MortSourceColorAdapter
{
    internal static Color? FindBackground(Bitmap source, OcrTextBlock block)
    {
        var analysis = Analyze(source, block, includeForeground: false);
        return analysis.Success ? analysis.Background : null;
    }

    internal static OverlayColorAnalysis Analyze(Bitmap source, OcrTextBlock block, bool includeForeground = true)
    {
        var image = new Rectangle(0, 0, source.Width, source.Height);
        var region = Rectangle.Intersect(ToRectangle(block.Bounds), image);
        if (region.IsEmpty) return default;
        var cropBounds = Rectangle.Intersect(Rectangle.Inflate(region, 4, 4), image);
        var bytes = ReadCrop(source, cropBounds);
        Rectangle Relative(PixelRect bounds)
        {
            var rect = Rectangle.Intersect(ToRectangle(bounds), image);
            rect.Offset(-cropBounds.Left, -cropBounds.Top);
            return rect;
        }
        return OverlayColorAnalyzer.Analyze(bytes, 4, cropBounds.Width, cropBounds.Height,
            Relative(block.Bounds), block.Words.Select(word => Relative(word.Bounds)).ToArray(), includeForeground);
    }

    private static byte[] ReadCrop(Bitmap source, Rectangle cropBounds)
    {
        // The captured desktop is opaque. Avoid a GDI bitmap and graphics
        // context for every word. Preserve source-over conversion for alpha.
        if (source.PixelFormat == PixelFormat.Format32bppArgb)
        {
            var raw = new byte[checked(cropBounds.Width * cropBounds.Height * 4)];
            var locked = source.LockBits(cropBounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0, row = cropBounds.Width * 4; y < cropBounds.Height; y++)
                    Marshal.Copy(IntPtr.Add(locked.Scan0, y * locked.Stride), raw, y * row, row);
            }
            finally { source.UnlockBits(locked); }
            var opaque = true;
            for (var i = 3; i < raw.Length; i += 4)
                if (raw[i] != 255) { opaque = false; break; }
            if (opaque) return raw;
        }
        using var crop = new Bitmap(cropBounds.Width, cropBounds.Height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(crop))
            graphics.DrawImage(source, new Rectangle(0, 0, crop.Width, crop.Height), cropBounds, GraphicsUnit.Pixel);
        var bytes = new byte[checked(crop.Width * crop.Height * 4)];
        var data = crop.LockBits(new(0, 0, crop.Width, crop.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < crop.Height; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), bytes, y * crop.Width * 4, crop.Width * 4);
        }
        finally { crop.UnlockBits(data); }
        return bytes;
    }

    private static Rectangle ToRectangle(PixelRect bounds) => Rectangle.FromLTRB(
        (int)Math.Floor(bounds.Left), (int)Math.Floor(bounds.Top),
        (int)Math.Ceiling(bounds.Right), (int)Math.Ceiling(bounds.Bottom));
}
