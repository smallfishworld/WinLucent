namespace WinLucent.Core.Diagnostics;

public enum DiagnosticPhase
{
    InstantReplay,
    LiveVerification
}

public enum DiagnosticSeverity
{
    Info,
    Warning,
    Critical,
    InsufficientData
}

public enum DiagnosticRuleId
{
    SustainedSystemCpu,
    BackgroundSingleCoreSpin,
    MemorySwapPressure,
    MemoryHealthyCache,
    CommitLimitCritical,
    DiskIoStutter,
    HighIopsBackgroundStorm,
    ExplorerUiBlocked,
    DisconnectedNetworkDrive,
    FileSystemProbeSlow,
    SystemDriveSpaceLow,
    InsufficientSamples,
    NoAnomaly
}

public enum DiagnosticSuggestedAction
{
    None,
    OpenCleanupPreview,
    GracefulCloseProcess,
    RestartExplorer
}

public sealed record DisconnectedDriveInfo(
    string DriveLetter,
    string RemotePath,
    string Reason);

public sealed record DiagnosticProcessEvidence(
    int Pid,
    string DisplayName,
    string ProcessName,
    string? ExecutablePath,
    double AverageCpuPercent,
    double EquivalentLogicalCores,
    ulong PrivateWorkingSetBytes,
    nint MainWindowHandle,
    bool CanGracefulClose,
    string? CloseBlockReason,
    double AverageDiskBytesPerSec = 0,
    double AverageIoOpsPerSec = 0,
    long CreateTimeTicks = 0,
    bool CanLowerIoPriority = false,
    string? IoPriorityBlockReason = null);

public sealed record DiagnosticFinding(
    DiagnosticRuleId RuleId,
    DiagnosticSeverity Severity,
    string Title,
    string EvidenceSummary,
    string SamplingWindowDescription,
    string ThresholdBasis,
    string Recommendation,
    DiagnosticSuggestedAction SuggestedAction,
    IReadOnlyList<DiagnosticProcessEvidence> Culprits);

public sealed record DiagnosticReport(
    DiagnosticPhase Phase,
    DateTimeOffset GeneratedAtUtc,
    int Valid1sSampleCount,
    bool NeedsLiveVerification,
    string? HistoricalSpikeNote,
    IReadOnlyList<DiagnosticFinding> Findings,
    Telemetry.FileSystemProbeResult? FileSystemProbe = null,
    IReadOnlyList<DisconnectedDriveInfo>? DisconnectedDrives = null);

public sealed record GracefulCloseResult(
    bool RequestSent,
    bool ProcessExitedWithinTimeout,
    string Message);

public sealed record IoPriorityChangeResult(
    bool Succeeded,
    int PreviousPriority,
    int AppliedPriority,
    string Message);

public sealed record ExplorerRestartResult(
    bool Succeeded,
    string Message);

public interface INetworkDriveProbe
{
    IReadOnlyList<DisconnectedDriveInfo> DetectDisconnectedDrives();
}

public interface IProcessActionService
{
    Task<GracefulCloseResult> RequestGracefulCloseAsync(int pid, nint mainWindowHandle, CancellationToken cancellationToken = default);
    IoPriorityChangeResult SetProcessIoPriority(int pid, long expectedCreateTimeTicks, int targetIoPriority);
    Task<ExplorerRestartResult> RestartExplorerAsync(CancellationToken cancellationToken = default);
    bool OpenFileLocation(string executablePath);
    bool OpenSystemTool(string target, string? arguments = null);
}
