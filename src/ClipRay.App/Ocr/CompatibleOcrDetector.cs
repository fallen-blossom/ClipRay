using System.Runtime.CompilerServices;
using ClipRay.App.Infrastructure;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using RapidOcrNet;
using SkiaSharp;
using DetectionBox = RapidOcrNet.TextBox;

namespace ClipRay.App.Ocr;

// The common route only needs detection. RapidOcr.InitModels also constructs an
// unused orientation model and another copy of the Latin recognizer. The public
// TextDetector owns its session and all box scoring, dilation and ordering.
// Padding and pixel normalization follow RapidOcrNet 3.0.0 (Apache-2.0),
// BobLd/RapidOcrNet commit 590d44b2efc7ecbef446c36bb6359ebbfcffeb50.
internal sealed class CompatibleOcrDetector : IDisposable
{
    private static readonly SKSamplingOptions Sampling = new(SKCubicResampler.Mitchell);
    private static readonly float[] Blue = Lookup(.485f, .229f);
    private static readonly float[] Green = Lookup(.456f, .224f);
    private static readonly float[] Red = Lookup(.406f, .225f);
    private readonly TextDetector _detector;
    private bool _direct;

    internal CompatibleOcrDetector(string modelPath, SessionOptions options, bool direct = true)
    {
        _detector = new TextDetector();
        try
        {
            _detector.InitModel(LocalPathPolicy.RequireLocal(modelPath), options);
            _direct = direct && typeof(TextDetector).Assembly.GetName().Version is { Major: 3, Minor: 0, Build: 0 };
        }
        catch
        {
            // Version 3.0.0 assumes successful model creation in Dispose.
            try { _detector.Dispose(); } catch (NullReferenceException) { }
            throw;
        }
    }

    internal static RapidOcrOptions Settings => RapidOcrOptions.Default with
    {
        Padding = 50, ImgResize = 1024, MinHeight = 30, WidthHeightRatio = -1,
        DoAngle = false, UnClipRatio = 1.0f,
    };

    internal bool UsedDirect { get; private set; }

    internal IReadOnlyList<DetectionBox> Detect(SKBitmap source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var options = Settings;
        // These settings always use legacy max-side scaling and the outer
        // border alone exceeds MinHeight, so vertical letterboxing is inactive.
        var pad = options.Padding;
        using var border = new SKBitmap(source.Info.WithSize(
            checked(source.Width + 2 * pad), checked(source.Height + 2 * pad)));
        using (var canvas = new SKCanvas(border))
        using (var image = SKImage.FromBitmap(source))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawImage(image, pad, pad, Sampling);
        }
        var maxSide = Math.Min(options.ImgResize, Math.Max(source.Width, source.Height));
        var scale = ScaleParam.GetScaleParam(border, maxSide + 2 * pad);
        UsedDirect = false;
        IReadOnlyList<DetectionBox>? boxes = null;
        if (_direct && border.ColorType == SKColorType.Bgra8888)
        {
            try
            {
                boxes = DetectContiguous(border, scale, options, token);
                UsedDirect = boxes is not null;
            }
            catch (MissingMemberException)
            {
                // The pinned adapter must not be the only route after a
                // dependency change. Use the public bitmap API thereafter.
                _direct = false;
            }
            catch (OnnxRuntimeException)
            {
                // Match the package's existing failure contract for this frame.
                // The owner will attempt the configured alternate OCR engine.
                return [];
            }
        }

        token.ThrowIfCancellationRequested();
        boxes ??= _detector.GetTextBoxes(border, scale, options.BoxScoreThresh, options.BoxThresh, options.UnClipRatio) ?? [];
        foreach (var box in boxes)
        {
            var points = box.BoxPoints;
            for (var i = 0; i < points.Length; i++)
                points[i] = new SKPointI(Math.Clamp(points[i].X - pad, 0, source.Width),
                    Math.Clamp(points[i].Y - pad, 0, source.Height));
        }
        return boxes;
    }

    // The package has no public pre-normalized input overload. Keep these
    // version-specific bindings here rather than reimplementing contour logic.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_dbNet")]
    private static extern ref InferenceSession GetSession(TextDetector detector);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetTextBoxes")]
    private static extern IReadOnlyList<DetectionBox> Decode(TextDetector detector,
        DisposableNamedOnnxValue output, int rows, int cols, ScaleParam scale, float score, float threshold, float unclip);

    private IReadOnlyList<DetectionBox>? DetectContiguous(SKBitmap border, ScaleParam scale,
        RapidOcrOptions options, CancellationToken token)
    {
        var session = GetSession(_detector);
        var width = scale.DstWidth;
        var height = scale.DstHeight;
        using var resized = border.Resize(new SKSizeI(width, height), Sampling);
        if (resized is null) return null;
        var tensor = new DenseTensor<float>([1, 3, height, width]);
        var data = tensor.Buffer.Span;
        var pixels = resized.GetPixelSpan();
        var plane = checked(width * height);
        for (var y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var offset = y * resized.RowBytes;
            var row = y * width;
            for (var x = 0; x < width; x++, offset += 4)
            {
                data[row + x] = Blue[pixels[offset]];
                data[plane + row + x] = Green[pixels[offset + 1]];
                data[plane * 2 + row + x] = Red[pixels[offset + 2]];
            }
        }

        token.ThrowIfCancellationRequested();
        using var outputs = session.Run(new[] { NamedOnnxValue.CreateFromTensor(session.InputNames[0], tensor) });
        token.ThrowIfCancellationRequested();
        return Decode(_detector, outputs[0], height, width, scale,
            options.BoxScoreThresh, options.BoxThresh, options.UnClipRatio);
    }

    private static float[] Lookup(float mean, float deviation) =>
        Enumerable.Range(0, 256).Select(i => (i - mean * 255f) * (1f / deviation / 255f)).ToArray();

    public void Dispose() => _detector.Dispose();
}
