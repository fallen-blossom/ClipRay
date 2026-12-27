using ClipRay.App.Ocr;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Translation;

// Reuse measurements across synchronous phases of one immutable capture. No bitmap,
// OCR result or private text is retained after that request ends. Never leave a
// thread-local scope installed across await. Only one phase owns the cache at a time.
internal sealed class SourceMeasurementScope : IDisposable
{
    [ThreadStatic] private static SourceMeasurementScope? _current;
    private readonly SourceMeasurementScope? _previous;

    internal static SourceMeasurementScope? Current => _current;
    internal Dictionary<(string Text, SourceFontCategory Category, SourceFontWeight Weight, bool Italic),
        TranslationTextLayoutPolicy.SourceMetrics> Metrics { get; }
    internal Dictionary<(string Text, string Family, double Size, ReferenceRasterMode Mode), (double Area, double Height)> Rasters { get; }

    // Never reuse an appearance for a different source, clipped sample or
    // surrounding color. Multi-line alignment is resolved in its own context.
    internal Dictionary<(System.Drawing.Bitmap Source, OcrTextBlock Line, PixelRect Sample, int Backing),
        SourceVisualStyle> SingleLines { get; }

    // WPF font and glyph objects stay on the shaping thread.
    internal Dictionary<(System.Windows.Media.GlyphTypeface Typeface, ushort Glyph, double Em),
        System.Windows.Rect> Outlines { get; } = new();

    internal SourceMeasurementScope(SourceMeasurementScope? reuse = null)
    {
        _previous = _current;
        Metrics = reuse?.Metrics ?? _previous?.Metrics ?? new();
        Rasters = reuse?.Rasters ?? _previous?.Rasters ?? new();
        SingleLines = reuse?.SingleLines ?? _previous?.SingleLines ?? new();
        _current = this;
    }

    private ReferenceRaster? _raster;
    internal ReferenceRaster Raster => _raster ??= new();

    public void Dispose()
    {
        _current = _previous;
        _raster?.Dispose();
    }
}

internal enum ReferenceRasterMode { Grayscale, DarkOnLight, LightOnDark }

// Scratch GDI objects belong only to a synchronous measurement pass. Keep
// native fonts bounded and never share them across worker threads.
internal sealed class ReferenceRaster : IDisposable
{
    private readonly System.Drawing.Bitmap _measuring = new(1, 1);
    private readonly System.Drawing.Graphics _measure;
    private readonly Dictionary<(string Family, float Em), System.Drawing.Font> _fonts = new();
    private readonly System.Drawing.StringFormat _format = System.Drawing.StringFormat.GenericTypographic;
    private System.Drawing.Bitmap? _buffer;

    internal ReferenceRaster() => _measure = System.Drawing.Graphics.FromImage(_measuring);

    internal (int[] Pixels, int Width, int Height) Draw(string text, string family, double size, ReferenceRasterMode mode)
    {
        var em = (float)Math.Clamp(size, 1, 256);
        if (!_fonts.TryGetValue((family, em), out var font))
        {
            if (_fonts.Count >= 64) ReleaseFonts();
            font = new(family, em, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel);
            _fonts.Add((family, em), font);
        }
        var extent = _measure.MeasureString(text, font, int.MaxValue, _format);
        var width = Math.Clamp((int)Math.Ceiling(extent.Width) + 8, 1, 16384);
        var height = Math.Clamp((int)Math.Ceiling(extent.Height) + 8, 1, 1024);
        // Avoid growing the buffer to the Cartesian product of unrelated
        // tall and wide labels. Small glyph probes reuse a modest canvas.
        if (_buffer is null || _buffer.Width < width || _buffer.Height < height)
        {
            _buffer?.Dispose();
            _buffer = new System.Drawing.Bitmap(Math.Max(256, width), Math.Max(64, height));
        }
        var bounds = new System.Drawing.Rectangle(0, 0, width, height);
        using (var graphics = System.Drawing.Graphics.FromImage(_buffer))
        {
            graphics.SetClip(bounds);
            var light = mode == ReferenceRasterMode.LightOnDark;
            graphics.FillRectangle(light ? System.Drawing.Brushes.Black : System.Drawing.Brushes.White, bounds);
            graphics.TextRenderingHint = mode == ReferenceRasterMode.Grayscale
                ? System.Drawing.Text.TextRenderingHint.AntiAliasGridFit
                : System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            graphics.DrawString(text, font, light ? System.Drawing.Brushes.White : System.Drawing.Brushes.Black, 4, 4, _format);
        }
        return (BitmapPixelRegion.ReadArgb(_buffer, bounds), width, height);
    }

    private void ReleaseFonts()
    {
        foreach (var font in _fonts.Values) font.Dispose();
        _fonts.Clear();
    }

    public void Dispose()
    {
        ReleaseFonts();
        _buffer?.Dispose();
        _format.Dispose();
        _measure.Dispose();
        _measuring.Dispose();
    }
}
