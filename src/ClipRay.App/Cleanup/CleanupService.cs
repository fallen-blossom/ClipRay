using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using ClipRay.App.Settings;

namespace ClipRay.App.Cleanup;

public enum CleanupFileKind
{
    CompletedImage,
    CompletedRecording,
}

public sealed record CleanupTarget(string RootDirectory, IReadOnlySet<CleanupFileKind> FileKinds);

public sealed record CleanupPlan(DateTime CutoffUtc, IReadOnlyList<CleanupTarget> Targets)
{
    public static CleanupPlan? FromSettings(AppSettings settings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.CleanupScheduleEnabled) return null;

        settings.Validate();
        var grouped = new Dictionary<string, HashSet<CleanupFileKind>>(StringComparer.OrdinalIgnoreCase);
        AddTarget(grouped, settings.ScreenshotDirectory, CleanupFileKind.CompletedImage);
        AddTarget(grouped, settings.LongCaptureDirectory, CleanupFileKind.CompletedImage);
        AddTarget(grouped, settings.RecordingDirectory, CleanupFileKind.CompletedRecording);
        var targets = grouped
            .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(static pair => new CleanupTarget(pair.Key, pair.Value))
            .ToArray();
        return new CleanupPlan(now.UtcDateTime.AddDays(-settings.CleanupRetentionDays), targets);
    }

    private static void AddTarget(
        IDictionary<string, HashSet<CleanupFileKind>> targets,
        string rootDirectory,
        CleanupFileKind fileKind)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        if (!targets.TryGetValue(fullPath, out var kinds))
        {
            kinds = [];
            targets.Add(fullPath, kinds);
        }
        kinds.Add(fileKind);
    }
}

public sealed record CleanupResult(
    int DeletedFileCount,
    int DeletedDirectoryCount,
    int SkippedPathCount,
    int FailedPathCount)
{
    public int RecycledFileCount => DeletedFileCount;
    public IReadOnlyList<CleanupPathOutcome> Items { get; init; } = [];
}

public sealed record CleanupPathOutcome(string Path, string Status, string Reason);
public static class CleanupPathPolicy
{
    public static bool CanDescend(FileAttributes attributes) =>
        attributes.HasFlag(FileAttributes.Directory)
        && !attributes.HasFlag(FileAttributes.ReparsePoint);
}

public sealed class CleanupService
{
    private readonly CompletedOutputStore _completed;
    private readonly ICleanupRecycleBackend _recycle;
    public CleanupService(CompletedOutputStore? completed = null, ICleanupRecycleBackend? recycle = null)
    {
        _completed = completed ?? new();
        _recycle = recycle ?? new WindowsCleanupRecycleBackend();
    }
    private static readonly Regex CompletedImageName = new(
        @"^(?:ClipRay_\d{6}_\d{3}(?:_\d+)?|ClipRay-(?:Screenshot|LongCapture)_\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}-\d{3}(?:_\d+)?)\.png$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex CompletedRecordingName = new(
        @"^(?:ClipRay-\d{8}-\d{6}-\d{3}-[0-9a-f]{32}|ClipRay-Recording_\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}-\d{3}(?:_\d+)?)\.mp4$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public CleanupResult Execute(CleanupPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var outcomes = new List<CleanupPathOutcome>();
        var recycledFiles = 0;
        var roots = plan.Targets.Select(t => Path.TrimEndingDirectorySeparator(Path.GetFullPath(t.RootDirectory)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var target in plan.Targets)
        {
            if (!IsSafeDirectory(target.RootDirectory))
            { outcomes.Add(new(target.RootDirectory, "skipped", "root-unavailable-or-reparse")); continue; }
            try
            {
                if (Directory.EnumerateFiles(target.RootDirectory).Any())
                    outcomes.Add(new(target.RootDirectory, "skipped", "loose-outputs-retained"));
                foreach (var directory in Directory.EnumerateDirectories(target.RootDirectory))
                {
                    if (!IsDateDirectory(Path.GetFileName(directory))) continue;
                    var (outcome, fileCount) = RecycleDay(directory, target, plan.CutoffUtc, roots);
                    outcomes.Add(outcome);
                    recycledFiles += fileCount;
                }
            }
            catch { outcomes.Add(new(target.RootDirectory, "failed", "scan-unavailable")); }
        }
        return new(recycledFiles, outcomes.Count(x => x.Status == "recycled"),
            outcomes.Count(x => x.Status == "skipped"), outcomes.Count(x => x.Status == "failed")) { Items = outcomes };
    }

    private (CleanupPathOutcome Outcome, int FileCount) RecycleDay(string directory, CleanupTarget target,
        DateTime cutoff, IReadOnlySet<string> roots)
    {
        (CleanupPathOutcome, int) Skip(string reason) => (new(directory, "skipped", reason), 0);
        try
        {
            using var lease = CompletedOutputStore.EnterDirectory(directory);
            if (!IsSafeDirectory(directory)) return Skip("directory-unavailable-or-reparse");
            var prefix = directory + Path.DirectorySeparatorChar;
            if (roots.Any(root => string.Equals(root, directory, StringComparison.OrdinalIgnoreCase)
                || root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) return Skip("contains-output-root");

            var entries = Directory.GetFileSystemEntries(directory);
            var allFiles = new Dictionary<string, (long Size, DateTime WrittenUtc)>(StringComparer.OrdinalIgnoreCase);
            var outputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var proofDirectory = Path.Combine(directory, CompletedOutputStore.ReceiptDirectoryName);
            var hasProofDirectory = false;
            foreach (var path in entries)
            {
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) return Skip("output-or-receipt-unsafe");
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    if (!string.Equals(path, proofDirectory, StringComparison.OrdinalIgnoreCase))
                        return Skip("outside-completed-output-contract");
                    hasProofDirectory = true;
                    continue;
                }
                if (GetOwnedKind(Path.GetFileName(path), target.FileKinds) is null)
                    return Skip("outside-completed-output-contract");
                outputs.Add(path);
                allFiles.Add(path, Stamp(path));
            }

            if (!hasProofDirectory) return Skip(outputs.Count > 0 ? "completion-receipt-missing" : "folder-ownership-unknown");
            var proofs = Directory.GetFileSystemEntries(proofDirectory);
            if (proofs.Length == 0) return Skip(outputs.Count > 0 ? "completion-receipt-missing" : "folder-ownership-unknown");
            var proofOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var proof in proofs)
            {
                if ((File.GetAttributes(proof) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    return Skip("output-or-receipt-unsafe");
                var name = Path.GetFileName(proof);
                if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    || GetOwnedKind(name[..^5], target.FileKinds) is not { } kind)
                    return Skip("outside-completed-output-contract");
                var path = Path.Combine(directory, name[..^5]);
                allFiles.Add(proof, Stamp(proof));
                proofOutputs.Add(path);
                if (outputs.Contains(path))
                {
                    if (!_completed.TryGetEligible(path, kind, cutoff, out _, out var reason)) return Skip(reason);
                }
                else
                {
                    // Older ClipRay versions moved the output alone. The saved
                    // receipt still establishes ownership of this sidecar.
                    if (!CompletedOutputStore.TryReadReceipt(path, kind, out var record, out var reason)) return Skip(reason);
                    if (record!.WrittenUtc >= cutoff) return Skip("within-retention");
                }
            }
            if (!outputs.IsSubsetOf(proofOutputs)) return Skip("completion-receipt-missing");
            if (!IsSafeDirectory(directory) || !IsSafeDirectory(proofDirectory)
                || !SameEntries(directory, entries) || !SameEntries(proofDirectory, proofs)
                || allFiles.Any(pair => !CompletedOutputStore.IsOrdinaryPath(pair.Key) || Stamp(pair.Key) != pair.Value))
                return Skip("candidate-changed-before-execution");

            try { _recycle.RecycleDirectory(directory); }
            catch { return (new(directory, "failed", "recycle-unavailable"), 0); }
            return (new(directory, "recycled", "completed-expired"), outputs.Count);
        }
        catch (TimeoutException) { return Skip("directory-busy"); }
        catch { return (new(directory, "failed", "scan-unavailable"), 0); }
    }

    private static bool SameEntries(string directory, IEnumerable<string> previous) =>
        new HashSet<string>(previous, StringComparer.OrdinalIgnoreCase).SetEquals(Directory.EnumerateFileSystemEntries(directory));

    private static (long, DateTime) Stamp(string path)
    {
        var info = new FileInfo(path);
        return (info.Length, info.LastWriteTimeUtc);
    }

    private static CleanupFileKind? GetOwnedKind(string fileName, IReadOnlySet<CleanupFileKind> kinds) =>
        kinds.Contains(CleanupFileKind.CompletedImage) && CompletedImageName.IsMatch(fileName)
            ? CleanupFileKind.CompletedImage
            : kinds.Contains(CleanupFileKind.CompletedRecording) && CompletedRecordingName.IsMatch(fileName)
                ? CleanupFileKind.CompletedRecording : null;

    private static bool IsSafeDirectory(string path) => Directory.Exists(path) && CompletedOutputStore.IsOrdinaryPath(path);

    private static bool IsDateDirectory(string name) => DateOnly.TryParseExact(
        name,
        "yyyy-MM-dd",
        CultureInfo.InvariantCulture,
        DateTimeStyles.None,
        out _);
}
