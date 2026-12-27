using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Media.Imaging;

namespace ClipRay.App.Capture;

public static class BitmapSourceFactory
{
    // Normal capture uses premultiplied BGRA. The native region picker uses opaque
    // BGRX. WPF copies both during Create, before the bitmap is unlocked.
    internal static BitmapSource CreateFrozenFrame(Bitmap bitmap)
    {
        var format = bitmap.PixelFormat;
        if (format is not (PixelFormat.Format32bppPArgb or PixelFormat.Format32bppRgb)) return Create(bitmap);
        var bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var pixels = bitmap.LockBits(bounds, ImageLockMode.ReadOnly, format);
        try
        {
            if (pixels.Stride > 0)
            {
                var source = BitmapSource.Create(bounds.Width, bounds.Height, 96, 96,
                    format == PixelFormat.Format32bppRgb ? System.Windows.Media.PixelFormats.Bgr32
                        : System.Windows.Media.PixelFormats.Pbgra32, null, pixels.Scan0,
                    checked(pixels.Stride * bounds.Height), pixels.Stride);
                source.Freeze();
                return source;
            }
        }
        finally { bitmap.UnlockBits(pixels); }

        // Bottom-up external bitmaps cannot be passed to WPF with a negative stride.
        return Create(bitmap);
    }

    public static BitmapSource Create(Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        stream.Position = 0;

        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var source = decoder.Frames[0];
        source.Freeze();
        return source;
    }
}
