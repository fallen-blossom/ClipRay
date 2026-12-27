using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ClipRay.App.Translation;

// A call-local copy in GetPixel's ARGB order. No bitmap or frame is cached.
internal static class BitmapPixelRegion
{
    internal static int[] ReadArgb(Bitmap source, Rectangle bounds)
    {
        var pixels = new int[checked(bounds.Width * bounds.Height)];
        if (pixels.Length == 0) return pixels;
        var format = source.PixelFormat;
        var channels = format switch
        {
            PixelFormat.Format32bppArgb or PixelFormat.Format32bppRgb or PixelFormat.Format32bppPArgb => 4,
            PixelFormat.Format24bppRgb => 3,
            _ => 0,
        };
        if (channels == 0)
        {
            // Indexed/high-depth formats retain GetPixel's conversion and palette semantics.
            for (var y = 0; y < bounds.Height; y++)
            for (var x = 0; x < bounds.Width; x++)
                pixels[y * bounds.Width + x] = source.GetPixel(bounds.Left + x, bounds.Top + y).ToArgb();
            return pixels;
        }

        var data = source.LockBits(bounds, ImageLockMode.ReadOnly, format);
        try
        {
            if (channels == 4)
            {
                for (var y = 0; y < bounds.Height; y++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * bounds.Width, bounds.Width);
            }
            else
            {
                var row = new byte[checked(bounds.Width * channels)];
                for (var y = 0; y < bounds.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                    for (var x = 0; x < bounds.Width; x++)
                    {
                        var offset = x * channels;
                        pixels[y * bounds.Width + x] = unchecked((int)0xff000000)
                            | row[offset + 2] << 16 | row[offset + 1] << 8 | row[offset];
                    }
                }
            }
        }
        finally { source.UnlockBits(data); }

        if (format == PixelFormat.Format32bppRgb)
        {
            for (var index = 0; index < pixels.Length; index++) pixels[index] |= unchecked((int)0xff000000);
        }
        else if (format == PixelFormat.Format32bppPArgb)
        {
            // Desktop pixels are opaque. Let GDI+ unpremultiply translucent
            // pixels so callers still see exactly the same colors as GetPixel.
            for (var index = 0; index < pixels.Length; index++)
                if ((uint)pixels[index] >> 24 != 255)
                    pixels[index] = source.GetPixel(bounds.Left + index % bounds.Width,
                        bounds.Top + index / bounds.Width).ToArgb();
        }
        return pixels;
    }

    internal static void WriteArgb(Bitmap destination, Rectangle bounds, int[] pixels)
    {
        if (bounds.Width == 0 || bounds.Height == 0) return;
        var data = destination.LockBits(bounds, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < bounds.Height; y++)
                Marshal.Copy(pixels, y * bounds.Width, IntPtr.Add(data.Scan0, y * data.Stride), bounds.Width);
        }
        finally { destination.UnlockBits(data); }
    }
}
