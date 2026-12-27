using System.Drawing;

namespace ClipRay.App.Capture;

public sealed class CapturedFrame(
    Bitmap bitmap,
    Rectangle screenBounds,
    bool hasSystemCaptureFeedback = false) : IDisposable
{
    public Bitmap Bitmap { get; } = bitmap;

    public Rectangle ScreenBounds { get; } = screenBounds;

    public bool HasSystemCaptureFeedback { get; } = hasSystemCaptureFeedback;

    // A frame backed by a native pixel buffer keeps that storage alive until
    // GDI+ releases the bitmap, even when the native preview closes first.
    internal IDisposable? PixelOwner { private get; init; }

    public void Dispose()
    {
        Bitmap.Dispose();
        PixelOwner?.Dispose();
    }
}
