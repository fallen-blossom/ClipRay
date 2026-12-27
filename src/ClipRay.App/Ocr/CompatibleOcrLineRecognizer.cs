using System.IO;
using Microsoft.ML.OnnxRuntime;
using RapidOcrNet;
using SkiaSharp;

namespace ClipRay.App.Ocr;

// Matches the RapidOcrNet 3.0.0 PP-OCR line recognizer. Keep its Mitchell sampling,
// session options and TextLine contract. Read contiguous ONNX storage so
// normalization and CTC do not allocate a multidimensional index per value.
// RapidOcrNet is distributed under Apache-2.0 (see THIRD_PARTY_NOTICES.md).
internal sealed class CompatibleOcrLineRecognizer : IDisposable
{
    private const int LineHeight = 48;
    private static readonly SKSamplingOptions NetworkSampling = new(SKCubicResampler.Mitchell);
    private static readonly float[] Intensity = Enumerable.Range(0, 256)
        .Select(value => (value - 127.5f) * (1f / 127.5f)).ToArray();

    private readonly Lazy<TextRecognizer> _reference;
    private readonly InferenceSession? _session;
    private readonly string[] _inputNames = [];
    private readonly string[] _outputNames = [];
    private readonly string[] _keys;

    internal CompatibleOcrLineRecognizer(string modelPath, string dictionaryPath, SessionOptions options)
    {
        _keys = ["#", .. File.ReadLines(dictionaryPath), " "];
        _reference = new(() => OpenReference(modelPath, dictionaryPath));
        var session = new InferenceSession(modelPath, options);
        var acceptsInput = session.InputMetadata.Count == 1 && session.InputMetadata.Values.Single() is
            { IsTensor: true, ElementType: var inputType, Dimensions.Length: 4 } && inputType == typeof(float);
        var producesScores = session.OutputMetadata.Values.FirstOrDefault() is
            { IsTensor: true, ElementType: var outputType, Dimensions.Length: 3 } && outputType == typeof(float);
        if (acceptsInput && producesScores)
        {
            _inputNames = [session.InputNames[0]];
            _outputNames = [session.OutputNames[0]];
            _session = session;
        }
        else
        {
            session.Dispose();
            _ = _reference.Value;
        }
    }

    private static TextRecognizer OpenReference(string model, string dictionary)
    {
        var recognizer = new TextRecognizer();
        try
        {
            using var options = OcrExecutionPolicy.CreateSessionOptions();
            recognizer.InitModel(model, dictionary, options);
            return recognizer;
        }
        catch { recognizer.Dispose(); throw; }
    }

    internal TextLine GetTextLine(SKBitmap image) => TryReadDirect(image) ?? _reference.Value.GetTextLine(image);

    internal TextLine? TryReadDirect(SKBitmap image)
    {
        if (_session is null || image.Width <= 0 || image.Height <= 0
            || image.ColorType is not (SKColorType.Bgra8888 or SKColorType.Gray8)) return null;
        var width = (int)(image.Width * ((float)LineHeight / image.Height));
        if (width <= 0) return null;

        using var resized = image.Resize(new SKSizeI(width, LineHeight), NetworkSampling);
        if (resized is null) return null;
        var tensor = CreateInput(resized);
        try
        {
            using var input = OrtValue.CreateTensorValueFromMemory(tensor, [1, 3, LineHeight, width]);
            using var options = new RunOptions();
            using var results = _session.Run(options, _inputNames, [input], _outputNames);
            var output = results.First();
            var shape = output.GetTensorTypeAndShape().Shape;
            if (shape.Length != 3 || shape[0] != 1 || shape[1] is < 0 or > int.MaxValue || shape[2] is <= 0 or > int.MaxValue)
                return null;
            return Decode(output.GetTensorDataAsSpan<float>(), (int)shape[1], (int)shape[2], _keys);
        }
        // Keep the established recognizer for a tensor contract or crop the
        // fast path cannot process, including very narrow model inputs.
        catch (OnnxRuntimeException) { return null; }
    }

    private static float[] CreateInput(SKBitmap bitmap)
    {
        var width = bitmap.Width;
        var pixels = bitmap.GetPixelSpan();
        var plane = checked(width * bitmap.Height);
        var input = new float[checked(plane * 3)];
        var grayscale = bitmap.ColorType == SKColorType.Gray8;
        for (var y = 0; y < bitmap.Height; y++)
        {
            var row = pixels.Slice(y * bitmap.RowBytes, width * bitmap.BytesPerPixel);
            for (var x = 0; x < width; x++)
            {
                var i = y * width + x;
                if (grayscale)
                {
                    input[i] = input[plane + i] = input[2 * plane + i] = Intensity[row[x]];
                }
                else
                {
                    var bgr = x * 4;
                    input[i] = Intensity[row[bgr]];
                    input[plane + i] = Intensity[row[bgr + 1]];
                    input[2 * plane + i] = Intensity[row[bgr + 2]];
                }
            }
        }
        return input;
    }

    private static TextLine Decode(ReadOnlySpan<float> scores, int columns, int classes, string[] keys)
    {
        var chars = new List<string>();
        var charScores = new List<float>();
        var charCols = new List<int>();
        var previous = 0;
        for (var column = 0; column < columns; column++)
        {
            var row = scores.Slice(column * classes, classes);
            var bestClass = 0;
            var bestScore = -1000f;
            for (var candidate = 0; candidate < row.Length; candidate++)
            {
                if (!(row[candidate] > bestScore)) continue;
                bestClass = candidate;
                bestScore = row[candidate];
            }
            if (bestClass > 0 && bestClass < keys.Length && bestClass != previous)
            {
                chars.Add(keys[bestClass]);
                charScores.Add(bestScore);
                charCols.Add(column);
            }
            previous = bestClass;
        }
        return new TextLine
        {
            Chars = chars.ToArray(),
            CharScores = charScores.ToArray(),
            CharCols = charCols.ToArray(),
            ColCount = columns,
        };
    }

    public void Dispose()
    {
        try { _session?.Dispose(); }
        finally { if (_reference.IsValueCreated) _reference.Value.Dispose(); }
    }
}
