using System.Runtime.InteropServices;
using System.Security.Cryptography;
using RapidOcrNet;
using SkiaSharp;

namespace ClipRay.App.Ocr;

// Owned by one gated runtime/model set. Only exact, complete detected crops
// reuse recognition; detection and output geometry are always recomputed.
// A normal desktop viewport can exceed 100 detected lines. Keep its working
// set instead of repeatedly recognizing the tail; the pixel budget stays 8 MiB.
internal sealed class OcrLineRecognitionCache(int maximumEntries = 256, int maximumPixelBytes = 8 * 1024 * 1024)
{
    internal sealed record Pixels(int Width, int Height, byte[] Bytes, string Digest);
    internal sealed record Recognition(IReadOnlyList<ScriptOcrCandidate> Candidates, IReadOnlyDictionary<string, TextLine> Lines);
    private readonly ExactOcrCropCache<Recognition> _cache = new(maximumEntries, maximumPixelBytes);

    internal static Pixels Snapshot(SKBitmap crop, CancellationToken token)
    {
        // Runtime crops inherit the canonical BGRA format. Exclude stride padding
        // while preserving every pixel, including alpha, and both dimensions.
        if (crop.ColorType != SKColorType.Bgra8888 || crop.AlphaType != SKAlphaType.Premul)
            throw new InvalidOperationException("OCR crop must use canonical premultiplied BGRA pixels.");
        var rowLength = checked(crop.Width * 4);
        var bytes = new byte[checked(rowLength * crop.Height)];
        for (var y = 0; y < crop.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            Marshal.Copy(IntPtr.Add(crop.GetPixels(), checked(y * crop.RowBytes)), bytes, y * rowLength, rowLength);
        }
        return new(crop.Width, crop.Height, bytes, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    internal Recognition? Find(Pixels pixels) => _cache.Find(pixels);
    internal void Store(Pixels pixels, Recognition recognition) => _cache.Store(pixels, recognition);
    internal void Clear() => _cache.Clear();

    internal static int[] ExactRepresentatives(IReadOnlyList<Pixels> pixels)
    {
        var buckets = new Dictionary<(int Width, int Height, string Digest), List<int>>();
        var representatives = new int[pixels.Count];
        for (var index = 0; index < pixels.Count; index++)
        {
            var crop = pixels[index];
            var key = (crop.Width, crop.Height, crop.Digest);
            if (!buckets.TryGetValue(key, out var candidates))
                buckets.Add(key, candidates = []);
            var representative = candidates.FirstOrDefault(candidate => ExactlyMatches(pixels[candidate], crop), -1);
            if (representative < 0)
            {
                representative = index;
                candidates.Add(index);
            }
            representatives[index] = representative;
        }
        return representatives;
    }

    internal static bool ExactlyMatches(Pixels first, Pixels second) =>
        first.Width == second.Width && first.Height == second.Height && first.Digest == second.Digest
        && first.Bytes.AsSpan().SequenceEqual(second.Bytes);
}

// The line reader and v6 review own separate caches. Both compare dimensions
// and bytes as well as the digest and clear their entries at model retirement.
internal sealed class ExactOcrCropCache<T>(int maximumEntries, int maximumPixelBytes) where T : class
{
    private sealed record Entry(OcrLineRecognitionCache.Pixels Pixels, T Recognition);
    private readonly LinkedList<Entry> _recent = new();
    private int _pixelBytes;

    internal T? Find(OcrLineRecognitionCache.Pixels pixels)
    {
        for (var node = _recent.First; node is not null; node = node.Next)
        {
            var stored = node.Value.Pixels;
            if (!OcrLineRecognitionCache.ExactlyMatches(stored, pixels)) continue;
            _recent.Remove(node);
            _recent.AddFirst(node);
            return node.Value.Recognition;
        }
        return null;
    }

    internal void Store(OcrLineRecognitionCache.Pixels pixels, T recognition)
    {
        if (maximumEntries <= 0 || pixels.Bytes.Length > maximumPixelBytes || Find(pixels) is not null) return;
        while (_recent.Count >= maximumEntries || _pixelBytes + pixels.Bytes.Length > maximumPixelBytes)
        {
            _pixelBytes -= _recent.Last!.Value.Pixels.Bytes.Length;
            _recent.RemoveLast();
        }
        _recent.AddFirst(new Entry(pixels, recognition));
        _pixelBytes += pixels.Bytes.Length;
    }

    internal void Clear() { _recent.Clear(); _pixelBytes = 0; }
}
