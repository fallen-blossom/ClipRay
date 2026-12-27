using ClipRay.App.Ocr;
using ClipRay.App.Overlay;
using ClipRay.Core.Geometry;
using RapidOcrNet;
using SkiaSharp;

internal static class UniformTextRowsTests
{
    internal static void Run()
    {
        using var image = new SKBitmap(340, 168, SKColorType.Bgra8888, SKAlphaType.Premul);
        image.Erase(SKColors.White);
        using var canvas = new SKCanvas(image);
        using var brush = new SKPaint { Color = SKColors.Black };
        void DrawRow(int start, int y)
        {
            // Several independent stems with a short horizontal bar and
            // blank word spacing. No dependence on installed fonts.
            for (var i = 0; i < 8; i++)
            {
                var x = start + i * 12;
                canvas.DrawRect(x, y, 3, 17, brush);
                canvas.DrawRect(x, y, 8, 3, brush);
                canvas.DrawRect(x, y + 7, 7, 2, brush);
            }
        }

        Check(UniformTextRows.Find(image, default) is null, "A blank frame became a text row.");
        DrawRow(18, 16);
        DrawRow(18, 51);
        var rows = UniformTextRows.Find(image, default);
        Check(rows is { Count: 2 } && rows[0].Crop.Bottom < rows[1].Crop.Top && rows[0].Crop.Left < 18
            && rows[1].Crop.Right > 110 && rows[1].Crop.Top < 51 && rows[1].Crop.Bottom > 68,
            "Uniform row geometry clipped a stem or crossed into the next line.");
        var row = rows![0];
        var scale = new OcrPreprocessingPlan(4);
        var word = new OcrWord("Label", scale.Restore(new PixelRect(row.Crop.Left, row.Crop.Top,
            row.Crop.Width, row.Crop.Height)), new("shared", "latin", "latin", .99) { RelativeInkBand = row.RelativeInk });
        var block = new OcrTextBlock(word.Text, word.Bounds, [word]);
        var capture = new PixelRect(100, 200, 85, 42);
        var tight = new PixelRect(100, 200 + row.Ink.Top / 4d, 85, row.Ink.Height / 4d);
        Check(SelectionCapturePolicy.ConstrainToSelection([block], tight, capture).Single().Text == "Label",
            "A complete glyph row was removed because recognition padding was outside the selection.");
        Check(SelectionCapturePolicy.ConstrainToSelection([block],
            new(100, tight.Top, 85, tight.Height * .55), capture).Count == 0,
            "The 60 percent boundary was relaxed instead of excluding recognition margins.");
        DrawRow(204, 51);
        Check(UniformTextRows.Find(image, default) is null, "Two columns bypassed the detector.");

        image.Erase(SKColors.White);
        DrawRow(0, 16);
        Check(UniformTextRows.Find(image, default) is null, "Clipped edge text bypassed the detector.");
        image.Erase(SKColors.White);
        DrawRow(18, 16);
        DrawRow(18, 38);
        Check(UniformTextRows.Find(image, default) is null, "Overlapping line margins bypassed the detector.");
        image.Erase(SKColors.White);
        DrawRow(18, 16);
        canvas.DrawRect(0, 62, 340, 70, brush);
        Check(UniformTextRows.Find(image, default) is null, "A filled panel became a text row.");
        try
        {
            UniformTextRows.Find(image, new CancellationToken(true));
            throw new InvalidOperationException("Cancelled scan started.");
        }
        catch (OperationCanceledException) { }

        var primary = new ScriptOcrCandidate("Save", .975, "latin");
        var evidence = new Dictionary<string, TextLine>
        {
            ["latin"] = new TextLine { Chars = ["S", "a", "v", "e"], CharCols = [1, 3, 4, 6], ColCount = 9 },
        };
        Check(UniformTextRows.IsSupported(primary, evidence, [primary]),
            "A well-supported line was unnecessarily detected twice.");
        Check(!UniformTextRows.IsSupported(primary, evidence,
            [primary, new("Safe", .99, "cjk"), new("Safe", .98, "korean")]),
            "Two readers disputed the spelling but their disagreement went unexamined.");
        Check(!UniformTextRows.IsSupported(primary with { Confidence = .70 }, evidence, [primary])
            && !UniformTextRows.IsSupported(null, evidence, [primary]),
            "Unknown or weak uniform readings escaped into cache.");
        evidence["latin"] = new TextLine { Chars = ["S", "a", "v", "e"], CharCols = [5, 7, 9, 11], ColCount = 13 };
        Check(!UniformTextRows.IsSupported(primary, evidence, [primary]), "An omitted prefix was accepted.");
    }

    private static void Check(bool value, string failure)
    {
        if (!value) throw new InvalidOperationException(failure);
    }
}
