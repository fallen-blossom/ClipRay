using ClipRay.App.Infrastructure;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace ClipRay.App.Recording;

/// <summary>Narrow native seam. Only the production implementation calls Media Foundation.</summary>
public interface IRecordingEncoderBackend
{
    bool BeganWriting { get; }
    RecordingEncoderDiagnostics? EncoderDiagnostics => null;
    ID3D11Device? SharedDevice => null;
    bool AcceptsGpuFrames => false;
    void Start(CancellationToken token);
    void WriteVideo(VideoRecordingSample sample);
    void WriteAudio(AudioRecordingSample sample);
    void FinalizeEncoding();
    void ReleaseWriter();
    void Shutdown();
}

public sealed class MediaFoundationRecorder : IMediaFoundationRecorder
{
    private readonly object _sync = new();
    private readonly AsyncResourceLifetime _lifetime = new();
    private readonly SemaphoreSlim _gate = new(1,1);
    private readonly RecordingOutputPaths _paths;
    private readonly IRecordingEncoderBackend _backend;
    private readonly RecordingFaultSignal _faults;
    private Task? _startTask, _stopTask;
    private bool _hasVideo;
    public MediaFoundationRecorder(RecordingOutputPaths paths, int width, int height, AudioCaptureFormat? audioFormat,
        RecordingVideoOptions? videoOptions = null, bool preferGpuInput = false)
        : this(paths, new NativeRecordingEncoderBackend(paths,width,height,audioFormat,videoOptions,preferGpuInput), new RecordingFaultSignal()) { }
    public MediaFoundationRecorder(RecordingOutputPaths paths, IRecordingEncoderBackend backend, RecordingFaultSignal faults)
    { _paths = paths; _backend = backend; _faults = faults; }
    public RecordingStopReport? Report { get; private set; }
    public RecordingEncoderDiagnostics? EncoderDiagnostics => _backend.EncoderDiagnostics;
    public ID3D11Device? SharedDevice => _backend.SharedDevice;
    public bool AcceptsGpuFrames => _backend.AcceptsGpuFrames;
    public Task StartAsync(CancellationToken token)
    {
        lock (_sync)
        {
            if (_startTask is not null) throw new InvalidOperationException("Encoder cannot restart.");
            var lease = _lifetime.Enter();
            return _startTask = Task.Run(async () =>
            {
                using (lease)
                {
                    await _gate.WaitAsync().ConfigureAwait(false);
                    try { token.ThrowIfCancellationRequested(); _backend.Start(token); token.ThrowIfCancellationRequested(); }
                    finally { _gate.Release(); }
                }
            });
        }
    }
    private ValueTask WriteAsync(Action write, string stage)
    {
        var lease = _lifetime.Enter();
        return new(Task.Run(async () =>
        {
            using (lease)
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try { write(); }
                catch(Exception error) { _faults.TrySet(stage,error); throw; }
                finally { _gate.Release(); }
            }
        }));
    }
    public ValueTask WriteVideoAsync(VideoRecordingSample sample) => WriteAsync(() =>
    {
        _backend.WriteVideo(sample);
        _hasVideo = true;
    }, "video-encode");
    public ValueTask WriteAudioAsync(AudioRecordingSample sample) => WriteAsync(() => _backend.WriteAudio(sample),"audio-encode");
    public Task StopAsync()
    {
        lock (_sync) return _stopTask ??= _lifetime.RetireAsync(StopCoreAsync);
    }
    private Task StopCoreAsync()
    {
        var errors = new List<string>(); var encoded = false; var saved = false;
        var missingVideo = _backend.BeganWriting && !_hasVideo;
        RecordingFault? resultFault = missingVideo
            ? new("video-empty", new InvalidOperationException("recording-has-no-video-samples"))
            : null;
        try
        {
            if (_backend.BeganWriting)
            {
                // A started writer may contain recoverable audio. Give it a chance to finish
                // the partial file, but publish a recording only after a successful video write.
                _backend.FinalizeEncoding();
                encoded = _hasVideo;
            }
        }
        catch (Exception error)
        {
            if (missingVideo) resultFault = new("encoder-finalize", error);
            else _faults.TrySet("encoder-finalize", error);
        }
        void Release(string name, Action release)
        { try { release(); } catch(Exception error) { errors.Add($"{name}:0x{unchecked((uint)error.HResult):X8}"); } }
        Release("writer-release", _backend.ReleaseWriter);
        // The backend refuses MFShutdown while an unreleased writer still owns it.
        Release("mf-release", _backend.Shutdown);
        if (encoded)
        {
            try { new RecordingFileMover().Finalize(_paths); saved = true; }
            catch(Exception error) { _faults.TrySet("file-commit",error); }
        }
        _gate.Dispose();
        Report = new(_paths, encoded, saved, _faults.First ?? resultFault, errors.ToArray());
        return Task.CompletedTask;
    }
    public ValueTask DisposeAsync() => new(StopAsync());
    public static IMFAttributes CreateSinkWriterAttributes() => NativeRecordingEncoderBackend.CreateSinkWriterAttributes();
}
