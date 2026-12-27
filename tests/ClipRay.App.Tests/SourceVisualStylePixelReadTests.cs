using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ClipRay.App.Translation;

public static class SourceVisualStylePixelReadTests
{
    public static void Run()
    {
        foreach (var format in new[] { PixelFormat.Format32bppArgb, PixelFormat.Format32bppRgb,
            PixelFormat.Format24bppRgb, PixelFormat.Format32bppPArgb })
        {
            using var bitmap = new Bitmap(7, 5, format);
            Paint(bitmap);
            Compare(bitmap, new(0, 0, 7, 5));
            Compare(bitmap, new(1, 1, 5, 3));
            Compare(bitmap, new(6, 4, 1, 1));
            var old = BitmapPixelRegion.ReadArgb(bitmap, new(2, 2, 1, 1));
            bitmap.SetPixel(2, 2, Color.FromArgb(255, 27, 81, 143));
            var current = BitmapPixelRegion.ReadArgb(bitmap, new(2, 2, 1, 1));
            if (current.Single() != bitmap.GetPixel(2, 2).ToArgb() || old.Single() == current.Single())
                throw new Exception("A style pixel read reused stale frame data.");
        }

        const int stride = 7 * 4;
        var memory = Marshal.AllocHGlobal(stride * 5);
        try
        {
            Marshal.Copy(new byte[stride * 5], 0, memory, stride * 5);
            using var bitmap = new Bitmap(7, 5, -stride, PixelFormat.Format32bppArgb,
                IntPtr.Add(memory, stride * 4));
            Paint(bitmap);
            Compare(bitmap, new(0, 0, 7, 5));
            Compare(bitmap, new(1, 1, 5, 3));
        }
        finally { Marshal.FreeHGlobal(memory); }
        Console.WriteLine("SOURCE_VISUAL_STYLE_PIXEL_READ_TESTS_PASSED");
    }

    private static void Paint(Bitmap bitmap)
    {
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
            bitmap.SetPixel(x, y, Color.FromArgb((x * 47 + y * 83) % 256,
                (x * 31 + y * 13) % 256, (x * 7 + y * 67) % 256, (x * 89 + y * 5) % 256));
    }

    private static void Compare(Bitmap bitmap, Rectangle bounds)
    {
        var actual = BitmapPixelRegion.ReadArgb(bitmap, bounds);
        for (var y = 0; y < bounds.Height; y++)
        for (var x = 0; x < bounds.Width; x++)
            if (actual[y * bounds.Width + x] != bitmap.GetPixel(bounds.Left + x, bounds.Top + y).ToArgb())
                throw new Exception($"Pixel-buffer/GetPixel mismatch: format={bitmap.PixelFormat}, bounds={bounds}, x={x}, y={y}.");
    }
}
