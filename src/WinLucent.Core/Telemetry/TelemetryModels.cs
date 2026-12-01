namespace WinLucent.Core.Telemetry;

/// <summary>
/// 显式区分可用指标与不可用指标，缺失或无权限读数绝不当作 0。
/// </summary>
public readonly record struct MetricValue<T>(bool IsAvailable, T Value, string? UnavailableReason = null)
{
    public static MetricValue<T> Available(T value) => new(true, value, null);
    public static MetricValue<T> Unavailable(string reason) => new(false, default!, reason);

    public string Format(Func<T, string> formatter) =>
        IsAvailable ? formatter(Value) : "不可用";
}

public enum SamplingMode
{
    Foreground1s,
    Minimized5s,
    DiscontinuityAfterSleep
}

public enum ProcessCategory
{
    ForegroundApp,
    BackgroundProcess,
    SystemOrProtected
}

public sealed record SystemMetricsSnapshot(
    double CpuUsagePercent,
    int LogicalProcessorCount,
    ulong AvailablePhysicalBytes,
    ulong TotalPhysicalBytes,
    ulong CommitTotalBytes,
    ulong CommitLimitBytes,
    MetricValue<double> PagesInputPerSec,
    MetricValue<double> PageReadsPerSec,
    string SystemDriveName,
    ulong SystemDriveFreeBytes,
    ulong SystemDriveTotalBytes,
    MetricValue<double> SystemDriveReadBytesPerSec,
    MetricValue<double> SystemDriveWriteBytesPerSec)
{
    public double AvailablePhysicalPercent =>
        TotalPhysicalBytes == 0 ? 0 : (double)AvailablePhysicalBytes / TotalPhysicalBytes * 100.0;

    public double CommitUsagePercent =>
        CommitLimitBytes == 0 ? 0 : (double)CommitTotalBytes / CommitLimitBytes * 100.0;

    public double SystemDriveFreePercent =>
        SystemDriveTotalBytes == 0 ? 0 : (double)SystemDriveFreeBytes / SystemDriveTotalBytes * 100.0;
}

public sealed record ProcessSample(
    int Pid,
    int ParentPid,
    uint SessionId,
    long CreateTimeTicks,
    string ProcessName,
    string DisplayName,
    string? ExecutablePath,
    bool IsProtected,
    bool IsForeground,
    ProcessCategory Category,
    double CpuPercent,
    ulong PrivateWorkingSetBytes,
    double DiskReadBytesPerSec,
    double DiskWriteBytesPerSec,
    nint MainWindowHandle);

public sealed record AppProcessGroup(
    string GroupKey,
    string DisplayName,
    int ProcessCount,
    ProcessCategory Category,
    double TotalCpuPercent,
    ulong TotalPrivateWorkingSetBytes,
    double TotalDiskReadBytesPerSec,
    double TotalDiskWriteBytesPerSec,
    IReadOnlyList<ProcessSample> Processes);

public sealed record TelemetryFrame(
    long SequenceId,
    DateTimeOffset TimestampUtc,
    long MonotonicTimestamp,
    double ElapsedMs,
    SamplingMode Mode,
    SystemMetricsSnapshot System,
    int ForegroundPid,
    IReadOnlyList<ProcessSample> Processes,
    IReadOnlyList<AppProcessGroup> AppGroups)
{
    public bool IsValid1sForegroundSample =>
        Mode == SamplingMode.Foreground1s && ElapsedMs is >= 750.0 and <= 1250.0;
}

public interface ITelemetryProvider : IDisposable
{
    TelemetryFrame CaptureFrame(SamplingMode mode, double elapsedMs, long sequenceId);
}
