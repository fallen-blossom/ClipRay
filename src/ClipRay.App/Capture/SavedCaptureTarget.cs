namespace ClipRay.App.Capture;

/// <summary>Size and write time of the output presented to the user. Reject a changed file at the old path.</summary>
internal readonly record struct SavedCaptureTarget(string Path, SavedMediaFileStamp Stamp)
{
    internal static SavedCaptureTarget? FromFile(string path) =>
        SavedMediaFile.TryGetStamp(path, out var stamp) ? new(System.IO.Path.GetFullPath(path), stamp) : null;

    internal static SavedCaptureTarget FromRecent(RecentCaptureItem item) =>
        new(item.Path, new(item.Length, item.LastWriteTimeUtc));

    internal bool IsCurrent => SavedMediaFile.TryGetStamp(Path, out var actual) && actual == Stamp;

    internal Task<SavedCaptureLocationResult> LocateAsync(CancellationToken cancellationToken) =>
        SavedCaptureFileLocator.LocateAsync(Path, Stamp, cancellationToken);

    internal TextCopyResult CopyPath(Action<string>? publish = null) =>
        IsCurrent ? TextClipboardPublisher.TryCopy(Path, publish) : TextCopyResult.Failed;
}
