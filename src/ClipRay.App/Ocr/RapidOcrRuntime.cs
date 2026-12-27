using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using ClipRay.App.Infrastructure;
using ClipRay.Core.Geometry;
using RapidOcrNet;
using SkiaSharp;

namespace ClipRay.App.Ocr;

public sealed record RapidOcrModelPaths(string Detector, string Recognizer, string Dictionary)
{
    public static RapidOcrModelPaths Resolve(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var directory = Path.Combine(workspaceRoot, "artifacts", "models", "rapidocr");
        return new RapidOcrModelPaths(
            RequireFile(directory, "PP-OCRv6_det_small.onnx"),
            RequireFile(directory, "PP-OCRv6_rec_small.onnx"),
            RequireFile(directory, "ppocrv6_small_dict.txt"));
    }

    internal static RapidOcrModelPaths ResolveForRuntime()
    {
        var packagedDirectory = Path.Combine(AppContext.BaseDirectory, "models", "v6");
        if (HasModelSet(packagedDirectory))
        {
            return new RapidOcrModelPaths(
                Path.Combine(packagedDirectory, "PP-OCRv6_det_small.onnx"),
                Path.Combine(packagedDirectory, "PP-OCRv6_rec_small.onnx"),
                Path.Combine(packagedDirectory, "ppocrv6_small_dict.txt"));
        }

        return Resolve(WorkspaceLocator.Find(AppContext.BaseDirectory));
    }

    private static bool HasModelSet(string directory) =>
        ClipRay.App.Infrastructure.LocalPathPolicy.FileExists(Path.Combine(directory, "PP-OCRv6_det_small.onnx"))
        && ClipRay.App.Infrastructure.LocalPathPolicy.FileExists(Path.Combine(directory, "PP-OCRv6_rec_small.onnx"))
        && ClipRay.App.Infrastructure.LocalPathPolicy.FileExists(Path.Combine(directory, "ppocrv6_small_dict.txt"));

    private static string RequireFile(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        return ClipRay.App.Infrastructure.LocalPathPolicy.FileExists(path)
            ? path
            : throw new OcrUnavailableException("The locked local PP-OCRv6 model set is incomplete.");
    }
}

public sealed record KoreanRapidOcrModelPaths(string Recognizer, string Dictionary)
{
    public static KoreanRapidOcrModelPaths Resolve(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var directory = Path.Combine(workspaceRoot, "artifacts", "models", "rapidocr");
        return new KoreanRapidOcrModelPaths(
            RequireFile(directory, "korean_PP-OCRv5_rec_mobile.onnx"),
            RequireFile(directory, "ppocrv5_korean_dict.txt"));
    }

    internal static KoreanRapidOcrModelPaths ResolveForRuntime()
    {
        var packagedDirectory = Path.Combine(AppContext.BaseDirectory, "models", "v5");
        if (HasModelSet(packagedDirectory))
        {
            return new KoreanRapidOcrModelPaths(
                Path.Combine(packagedDirectory, "korean_PP-OCRv5_rec_mobile.onnx"),
                Path.Combine(packagedDirectory, "ppocrv5_korean_dict.txt"));
        }

        return Resolve(WorkspaceLocator.Find(AppContext.BaseDirectory));
    }

    private static bool HasModelSet(string directory) =>
        ClipRay.App.Infrastructure.LocalPathPolicy.FileExists(Path.Combine(directory, "korean_PP-OCRv5_rec_mobile.onnx"))
        && ClipRay.App.Infrastructure.LocalPathPolicy.FileExists(Path.Combine(directory, "ppocrv5_korean_dict.txt"));

    private static string RequireFile(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        return ClipRay.App.Infrastructure.LocalPathPolicy.FileExists(path)
            ? path
            : throw new OcrUnavailableException("The Korean PP-OCRv5 supplemental model set is incomplete.");
    }
}

public static class RapidOcrThreadPolicy
{
    public static int Select(int processorCount)
    {
        if (processorCount <= 0) throw new ArgumentOutOfRangeException(nameof(processorCount));
        return Math.Clamp(processorCount / 2, 1, 12);
    }
}

internal sealed class RapidOcrRuntime(bool useKoreanSupplement = false, bool useLatinModel = false, int? threadCountOverride = null, bool disableSpinning = true, Action<OcrResult>? observeResult = null,
    Action<OcrRuntimeStageTrace>? observeStage = null, Action<SKBitmap, RapidOcrOptions>? observeDetectorInput = null,
    OcrStageMeter? reviewMeter = null) : IOcrRuntime, IOcrWarmup, IDisposable, IAsyncDisposable
{
    // Only cache the native observation. Script supplements, Windows recovery,
    // ownership and placement are evaluated anew on each screenshot.
    private readonly ExactOcrCropCache<IReadOnlyList<OcrWord>>? _reviewCache =
        reviewMeter is not null && !useKoreanSupplement && !useLatinModel ? new(48, 2 * 1024 * 1024) : null;
    private const string ClassifierName = "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx";
    private const string V5DetectorName = "ch_PP-OCRv5_mobile_det.onnx";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private RapidOcr? _ocr;
    private string _recognizerModelId = string.Empty;
    private string? _recognizerModelSha256;
    private bool _disposed;
    private readonly AsyncResourceLifetime _lifetime = new();

    // A view of this very same session. The normal reader owns all native
    // resources, its gate, lifetime, and retirement also cover compact reads.
    internal sealed class CompactRegionReader(RapidOcrRuntime owner) : IOcrRuntime
    {
        public Task<IReadOnlyList<OcrWord>> RecognizeAsync(Bitmap bitmap, CancellationToken token) =>
            owner.ReadAsync(bitmap, token, compactRegion: true);
    }

    public Task<IReadOnlyList<OcrWord>> RecognizeAsync(Bitmap bitmap, CancellationToken cancellationToken) =>
        ReadAsync(bitmap, cancellationToken, compactRegion: false);

    private async Task<IReadOnlyList<OcrWord>> ReadAsync(Bitmap bitmap, CancellationToken cancellationToken, bool compactRegion)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        using var admission = _lifetime.Enter();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        cancellationToken = linked.Token;
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var phase = Stopwatch.StartNew();
        using var prepared = OcrPolarityPlan.CreatePreparedBitmap(bitmap);
        using var skBitmap = OcrBitmapPixels.Copy(prepared, cancellationToken);
        observeStage?.Invoke(new("polarity-pixel-copy", phase.Elapsed.TotalMilliseconds));
        phase.Restart();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            observeStage?.Invoke(new("runtime-wait", phase.Elapsed.TotalMilliseconds));
            OcrLineRecognitionCache.Pixels? key = null;
            if (!compactRegion && _reviewCache is not null && skBitmap.Width <= OcrRegionalReview.CompactSide
                && skBitmap.Height <= OcrRegionalReview.CompactSide)
            {
                key = OcrLineRecognitionCache.Snapshot(skBitmap, cancellationToken);
                if (_reviewCache.Find(key) is { } cached)
                {
                    reviewMeter!.RecordRegionHit();
                    return cached;
                }
            }
            var result = await Task.Run(
                () =>
                {
                    phase.Restart();
                    var ocr = EnsureInitialized();
                    observeStage?.Invoke(new("initialize", phase.Elapsed.TotalMilliseconds));
                    cancellationToken.ThrowIfCancellationRequested();
                    var options = (useKoreanSupplement || useLatinModel ? RapidOcrOptions.Default : RapidOcrOptions.PPOCRv6)
                        with { DoAngle = false, ReturnWordBox = true, ReturnSingleCharBox = false };
                    if (compactRegion && !useKoreanSupplement && !useLatinModel)
                        options = options with { LimitSideLen = OcrRegionalReview.CompactSide };
                    observeDetectorInput?.Invoke(skBitmap, options);
                    phase.Restart();
                    var output = ocr.Detect(skBitmap, options);
                    observeStage?.Invoke(new("native-detect-recognize", phase.Elapsed.TotalMilliseconds, output.TextBlocks.Length));
                    return output;
                },
                cancellationToken).ConfigureAwait(false);
            observeResult?.Invoke(result);
            var words = ConvertResult(result, _recognizerModelId,
                useLatinModel ? "latin" : useKoreanSupplement ? "korean" : "multilingual", _recognizerModelSha256);
            if (key is not null && words.Count != 0 && !cancellationToken.IsCancellationRequested)
                _reviewCache!.Store(key, words);
            return words;
        }
        finally { _gate.Release(); }
    }

    internal static IReadOnlyList<OcrWord> ConvertResult(OcrResult result, string modelId, string script, string? modelHash=null) => result.TextBlocks
                .Where(static block => !string.IsNullOrWhiteSpace(block.Text))
                .Select(block =>
                {
                    var left = block.BoxPoints.Min(static point => point.X);
                    var top = block.BoxPoints.Min(static point => point.Y);
                    var right = block.BoxPoints.Max(static point => point.X);
                    var bottom = block.BoxPoints.Max(static point => point.Y);
                    var bounds = new PixelRect(left, top, right - left, bottom - top);
                    var evidence = new OcrWordEvidence("rapidocr", modelId, script,
                        OcrQualityPolicy.RawConfidence(block.CharScores), modelHash);
                    return new OcrWord(block.Text, bounds, evidence)
                    {
                        IsDetectedLine = true,
                        RecognitionWords = NativeOcrWordGeometry.FromNativeWords(block.WordResults, block.Text, bounds, evidence,
                            block.Chars, block.CharScores)
                    };
                })
                .ToArray();

    public async Task WarmupAsync(CancellationToken cancellationToken)
    {
        using var admission = _lifetime.Enter();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        cancellationToken = linked.Token;
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_disposed) await Task.Run(EnsureInitialized, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { /* foreground recognition will use the Windows OCR fallback */ }
    }

    private RapidOcr EnsureInitialized()
    {
        if (_ocr is not null) return _ocr;
        NativeRuntimePrivacy.Initialize();
        var classifier = Path.Combine(AppContext.BaseDirectory, "models", "v5", ClassifierName);
        if (!ClipRay.App.Infrastructure.LocalPathPolicy.FileExists(classifier))
            throw new OcrUnavailableException("The packaged PP-OCR orientation classifier is unavailable.");

        var modelSet = useLatinModel ? CreateLatinModelSet(classifier) : useKoreanSupplement
            ? CreateKoreanModelSet(classifier)
            : CreateMultilingualModelSet(classifier);
        var ocr = new RapidOcr();
        try
        {
            using var sessionOptions = RapidOcr.GetDefaultSessionOptions(
                threadCountOverride is { } threads ? Math.Clamp(threads,1,4) : OcrExecutionPolicy.SelectThreads(Environment.ProcessorCount));
            if (disableSpinning)
            {
                sessionOptions.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
                sessionOptions.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
            }
            modelSet = modelSet with
            {
                DetModelPath = LocalPathPolicy.RequireLocal(modelSet.DetModelPath),
                ClsModelPath = LocalPathPolicy.RequireLocal(modelSet.ClsModelPath),
                RecModelPath = LocalPathPolicy.RequireLocal(modelSet.RecModelPath),
                KeysPath = LocalPathPolicy.RequireLocal(modelSet.KeysPath),
            };
            ocr.InitModels(modelSet, sessionOptions);
            _recognizerModelId = Path.GetFileName(modelSet.RecModelPath);
            try
            {
                using var model = File.OpenRead(modelSet.RecModelPath);
                _recognizerModelSha256 = Convert.ToHexString(SHA256.HashData(model)).ToLowerInvariant();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _recognizerModelSha256 = null;
            }
            _ocr = ocr;
            return ocr;
        }
        catch
        {
            ocr.Dispose();
            throw;
        }
    }

    private static RapidOcrModelSet CreateMultilingualModelSet(string classifier)
    {
        var paths = RapidOcrModelPaths.ResolveForRuntime();
        return RapidOcrModelSet.PPOCRv6Small with
        {
            DetModelPath = paths.Detector,
            ClsModelPath = classifier,
            RecModelPath = paths.Recognizer,
            KeysPath = paths.Dictionary,
        };
    }

    private static RapidOcrModelSet CreateLatinModelSet(string classifier)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "models", "v5");
        var detector = Path.Combine(directory, V5DetectorName);
        var recognizer = Path.Combine(directory, "latin_PP-OCRv5_rec_mobile_infer.onnx");
        var dictionary = Path.Combine(directory, "ppocrv5_latin_dict.txt");
        if (!ClipRay.App.Infrastructure.LocalPathPolicy.FileExists(detector) || !ClipRay.App.Infrastructure.LocalPathPolicy.FileExists(recognizer) || !ClipRay.App.Infrastructure.LocalPathPolicy.FileExists(dictionary))
            throw new OcrUnavailableException("The packaged local Latin OCR model set is incomplete.");
        return RapidOcrModelSet.PPOCRv5Latin with
        {
            DetModelPath = detector, ClsModelPath = classifier,
            RecModelPath = recognizer, KeysPath = dictionary,
        };
    }

    private static RapidOcrModelSet CreateKoreanModelSet(string classifier)
    {
        var paths = KoreanRapidOcrModelPaths.ResolveForRuntime();
        var detector = Path.Combine(AppContext.BaseDirectory, "models", "v5", V5DetectorName);
        if (!ClipRay.App.Infrastructure.LocalPathPolicy.FileExists(detector))
            throw new OcrUnavailableException("The packaged PP-OCRv5 detector is unavailable.");
        return RapidOcrModelSet.PPOCRv5Latin with
        {
            DetModelPath = detector,
            ClsModelPath = classifier,
            RecModelPath = paths.Recognizer,
            KeysPath = paths.Dictionary,
        };
    }

    public void Dispose()
    {
        _ = DisposeAsync();
    }
    public ValueTask DisposeAsync() => new(_lifetime.RetireAsync(() => Task.Run(() =>
    { _disposed = true; _reviewCache?.Clear(); _ocr?.Dispose(); _ocr = null; })));
}
