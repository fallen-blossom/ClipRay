using System.Drawing;

namespace ClipRay.App.Translation;

// ClearType produces opposite RGB fringes on the leading and trailing edges of
// a stroke. A cluster of red pixels and a cluster of blue pixels alone do not
// imply that the author emphasized two different words.
internal static class SubpixelInk
{
    internal static bool TryMeasure<T>(List<T> pixels, Func<T, Color> read, Color backing,
        out Color paint, out double strongestDistance)
    {
        paint = default;
        var maxSquared = 0;
        var chromatic = false;
        foreach (var sample in pixels)
        {
            var color = read(sample);
            var r = color.R - backing.R;
            var g = color.G - backing.G;
            var b = color.B - backing.B;
            chromatic |= Math.Abs(r - b) >= 24;
            var distance = r * r + g * g + b * b;
            if (distance <= maxSquared) continue;
            maxSquared = distance;
            paint = color;
        }
        strongestDistance = Math.Sqrt(maxSquared);
        if (!chromatic || pixels.Count < 16) return false;

        var red = paint.R - backing.R;
        var green = paint.G - backing.G;
        var blue = paint.B - backing.B;
        if (Math.Min(Math.Abs(red), Math.Min(Math.Abs(green), Math.Abs(blue))) < 40) return false;
        var leading = 0;
        var trailing = 0;
        var solid = 0;
        var outside = 0;
        foreach (var sample in pixels)
        {
            var color = read(sample);
            var r = (color.R - backing.R) / (double)red;
            var g = (color.G - backing.G) / (double)green;
            var b = (color.B - backing.B) / (double)blue;
            // One paint must explain the channels. A separate run or an
            // unsupported outlier cannot be used as the line's anchor color.
            if (Math.Min(r, Math.Min(g, b)) < -.08 || Math.Max(r, Math.Max(g, b)) > 1.08
                || Math.Abs(g - (r + b) * .5) > .36)
            {
                if (++outside > pixels.Count * .02) return false;
            }
            else if (Math.Min(r, Math.Min(g, b)) > .88) solid++;
            else if (r < g - .1 && g < b - .1) leading++;
            else if (b < g - .1 && g < r - .1) trailing++;
        }
        return solid >= Math.Max(4, pixels.Count * .04)
            && Math.Min(leading, trailing) >= Math.Max(4, pixels.Count * .10)
            && Math.Max(leading, trailing) <= Math.Min(leading, trailing) * 2;
    }
}
