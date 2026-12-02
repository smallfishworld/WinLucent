namespace WinLucent.Core.Cleanup;

public enum CleanupCategoryKind
{
    UserTemp,
    CrashDumps,
    WerReports,
    ThumbnailCache,
    RecycleBin
}

public enum CleanupSkipReason
{
    QuietPeriodNotMet,
    ReparsePointSkipped,
    MultipleHardLinks,
    InUseOrLocked,
    IdentityMismatch,
    AccessDenied,
    OtherError
}

public readonly record struct FileIdentity128(ulong VolumeSerialNumber, ulong FileIdLow, ulong FileIdHigh);

public sealed record CleanupFileCandidate(
    CleanupCategoryKind Category,
    string FullPath,
    ulong SizeBytes,
    DateTimeOffset LastWriteTimeUtc,
    FileIdentity128 Identity,
    bool IsReadOnly);

public sealed record CleanupDirectoryCandidate(
    CleanupCategoryKind Category,
    string FullPath,
    int Depth,
    DateTimeOffset LastWriteTimeUtc);

public sealed record CleanupCategoryScanSummary(
    CleanupCategoryKind Kind,
    string DisplayName,
    string Description,
    bool DefaultSelected,
    bool IsPermanentDelete,
    long CandidateFileCount,
    ulong CandidateTotalBytes,
    IReadOnlyList<CleanupFileCandidate> LargestFiles,
    IReadOnlyDictionary<CleanupSkipReason, int> SkippedByReason);

public sealed record CleanupScanReport(
    DateTimeOffset ScannedAtUtc,
    IReadOnlyList<CleanupCategoryScanSummary> Categories,
    IReadOnlyList<CleanupFileCandidate> FileCandidates,
    IReadOnlyList<CleanupDirectoryCandidate> EmptyDirectoryCandidates);

public sealed record CleanupExecutionReport(
    DateTimeOffset CompletedAtUtc,
    int DeletedFileCount,
    ulong DeletedLogicalBytes,
    int RemovedEmptyDirectoryCount,
    bool RecycleBinEmptied,
    long ObservedVolumeFreeDeltaBytes,
    IReadOnlyDictionary<CleanupSkipReason, int> SkippedByReason);

public interface ICleanupService
{
    Task<CleanupScanReport> ScanAsync(CancellationToken cancellationToken = default);
    Task<CleanupExecutionReport> ExecuteAsync(
        CleanupScanReport scanReport,
        IReadOnlySet<CleanupCategoryKind> selectedCategories,
        nint ownerWindowHandle,
        CancellationToken cancellationToken = default);
}
