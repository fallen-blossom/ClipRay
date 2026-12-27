using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ClipRay.App.Translation;

namespace ClipRay.App.Overlay;

/// <summary>Creates the same translated text element used by the visible selection overlay.</summary>
public static class TranslationOverlayElementFactory
{
    public static FrameworkElement CreatePositioned(
        InPlaceLayoutItem item,
        double pixelScaleX,
        double pixelScaleY) => CreateLayer([item], pixelScaleX, pixelScaleY);

    public static FrameworkElement CreateLayer(IReadOnlyList<InPlaceLayoutItem> items,
        double pixelScaleX, double pixelScaleY)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (!double.IsFinite(pixelScaleX) || pixelScaleX <= 0)
            throw new ArgumentOutOfRangeException(nameof(pixelScaleX));
        if (!double.IsFinite(pixelScaleY) || pixelScaleY <= 0)
            throw new ArgumentOutOfRangeException(nameof(pixelScaleY));

        // Keep one immutable plan for both passes. Per-item UI backgrounds used
        // to paint over text belonging to an earlier item in the same frame.
        var snapshot = items.ToArray();
        var left = snapshot.Length == 0 ? 0 : snapshot.Min(item => item.RenderBounds.Left);
        var top = snapshot.Length == 0 ? 0 : snapshot.Min(item => item.RenderBounds.Top);
        var right = snapshot.Length == 0 ? 0 : snapshot.Max(item => item.RenderBounds.Right);
        var bottom = snapshot.Length == 0 ? 0 : snapshot.Max(item => item.RenderBounds.Bottom);
        var container = new TranslationPlanElement(snapshot, left, top, pixelScaleX, pixelScaleY)
        {
            ClipToBounds = true,
            IsHitTestVisible = false,
            Width = Math.Max(0, (right - left) / pixelScaleX),
            Height = Math.Max(0, (bottom - top) / pixelScaleY),
        };
        Canvas.SetLeft(container, left / pixelScaleX);
        Canvas.SetTop(container, top / pixelScaleY);
        return container;
    }

    // Both the interactive overlay and PNG export draw the exact FormattedText
    // measured by the layout policy. TextBlock has different wrapping/baseline
    // behavior and could clip text that had passed the export layout checks.
    private sealed class TranslationPlanElement(IReadOnlyList<InPlaceLayoutItem> items,
        double left, double top, double scaleX, double scaleY) : FrameworkElement
    {
        protected override void OnRender(DrawingContext drawing)
        {
            drawing.PushTransform(new ScaleTransform(1 / scaleX, 1 / scaleY));
            TranslatedSelectionRenderer.DrawPlan(drawing, items, left, top);
            drawing.Pop();
        }
    }
}
