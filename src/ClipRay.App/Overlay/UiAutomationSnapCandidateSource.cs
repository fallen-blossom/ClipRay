using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Overlay;

public sealed class UiAutomationSnapCandidateSource : IUiElementCandidateSource
{
    public IReadOnlyList<PixelRect> GetHierarchy(Point point, IntPtr rootWindow)
    {
        if (rootWindow == IntPtr.Zero) return [];
        try
        {
            var cache = new CacheRequest();
            cache.Add(AutomationElement.IsOffscreenProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            using var activeCache = cache.Activate();
            var current = AutomationElement.FromHandle(rootWindow);
            var walker = TreeWalker.ControlViewWalker;
            return CollectHierarchy(current, point,
                element => walker.GetFirstChild(element, cache),
                element => walker.GetNextSibling(element, cache),
                element => TryGetVisibleBounds(element, out var bounds) ? bounds : null);
        }
        catch (Exception exception) when (exception is ElementNotAvailableException
            or InvalidOperationException
            or COMException)
        {
            return [];
        }
    }

    internal static IReadOnlyList<PixelRect> CollectHierarchy<T>(T root,Point point,Func<T,T?> firstChild,Func<T,T?> nextSibling,
        Func<T,PixelRect?> visibleBounds,int nodeBudget=128,int depthBudget=32) where T:class
    {
        var path = new List<PixelRect>();
        var best = new List<PixelRect>();
        var remaining = nodeBudget;
        if (TryRead(() => visibleBounds(root)) is { } rootBounds && Contains(rootBounds, point))
        {
            path.Add(rootBounds);
            ConsiderPath();
        }

        Visit(root, 0);
        best.Reverse();
        return best;

        void ConsiderPath()
        {
            var area = Area(path[^1]);
            if (best.Count == 0 || area < Area(best[^1]) || (area == Area(best[^1]) && path.Count > best.Count))
            {
                best = new List<PixelRect>(path);
            }
        }

        void Visit(T parent, int depth)
        {
            if (depth >= depthBudget || remaining <= 0) return;

            var parentArea = path.Count > 0 ? Area(path[^1]) : double.PositiveInfinity;
            for (var child = TryRead(() => firstChild(parent)); child is not null && remaining > 0;
                child = remaining > 0 ? TryRead(() => nextSibling(child)) : null)
            {
                remaining--;
                if (TryRead(() => visibleBounds(child)) is not { } bounds || !Contains(bounds, point)) continue;
                path.Add(bounds);
                ConsiderPath();
                Visit(child, depth + 1);
                path.RemoveAt(path.Count - 1);

                // Preserve the provider's order once a genuine refinement is found. A pane
                // spanning its parent can mask later siblings when its branch has no refinement.
                if (best.Count > 0 && Area(best[^1]) < parentArea) return;
            }
        }
    }

    private static double Area(PixelRect bounds) => bounds.Width * bounds.Height;

    private static bool Contains(PixelRect bounds, Point point) =>
        !bounds.IsEmpty && double.IsFinite(bounds.X) && double.IsFinite(bounds.Y)
        && double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height)
        && point.X >= bounds.Left && point.X < bounds.Right && point.Y >= bounds.Top && point.Y < bounds.Bottom;

    private static TResult TryRead<TResult>(Func<TResult> read)
    {
        try { return read(); }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            return default!;
        }
    }

    private static bool TryGetVisibleBounds(AutomationElement element, out PixelRect bounds)
    {
        bounds = default;
        var properties = element.Cached;
        if (properties.IsOffscreen) return false;
        var rect = properties.BoundingRectangle;
        if (rect.IsEmpty
            || !double.IsFinite(rect.X)
            || !double.IsFinite(rect.Y)
            || !double.IsFinite(rect.Width)
            || !double.IsFinite(rect.Height))
        {
            return false;
        }

        bounds = new PixelRect(rect.X, rect.Y, rect.Width, rect.Height);
        return !bounds.IsEmpty;
    }
}
