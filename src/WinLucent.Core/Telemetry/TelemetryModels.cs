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

public sealed record ExplorerHealthSnapshot(
    bool IsRunning,
    int OpenExplorerWindowCount,
    bool IsAnyWindowHung,
    double MaxResponseLatencyMs);

public sealed record FileSystemProbeResult(
    bool Succeeded,
    double SyncWriteLatencyMs,
    double DirectoryEnumLatencyMs,
    string? ErrorMessage = null);

public interface IFileSystemProbe
{
    FileSystemProbeResult RunOnce();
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
    MetricValue<double> SystemDriveWriteBytesPerSec,
    MetricValue<double> SystemDriveAvgLatencyMs = default,
    MetricValue<double> SystemDriveQueueLength = default,
    MetricValue<double> SystemDriveActivePercent = default,
    MetricValue<double> TotalDiskAvgLatencyMs = default,
    MetricValue<double> TotalDiskQueueLength = default,
    ExplorerHealthSnapshot? ExplorerHealth = null)
{
    public double AvailablePhysicalPercent =>
        TotalPhysicalBytes == 0 ? 0 : (double)AvailablePhysicalBytes / TotalPhysicalBytes * 100.0;

    public double CommitUsagePercent =>
        CommitLimitBytes == 0 ? 0 : (double)CommitTotalBytes / CommitLimitBytes * 100.0;

    public double SystemDriveFreePercent =>
        SystemDriveTotalBytes == 0 ? 0 : (double)SystemDriveFreeBytes / SystemDriveTotalBytes * 100.0;

    /// <summary>
    /// 取系统盘与全盘中较高的 I/O 延迟（捕获 D 盘 / 移动硬盘拖慢文件管理器的场景）。
    /// </summary>
    public MetricValue<double> EffectiveDiskLatencyMs
    {
        get
        {
            if (SystemDriveAvgLatencyMs.IsAvailable && TotalDiskAvgLatencyMs.IsAvailable)
            {
                return MetricValue<double>.Available(Math.Max(SystemDriveAvgLatencyMs.Value, TotalDiskAvgLatencyMs.Value));
            }
            if (SystemDriveAvgLatencyMs.IsAvailable) return SystemDriveAvgLatencyMs;
            if (TotalDiskAvgLatencyMs.IsAvailable) return TotalDiskAvgLatencyMs;
            return MetricValue<double>.Unavailable("磁盘延迟计数器不可用");
        }
    }

    public MetricValue<double> EffectiveDiskQueueLength
    {
        get
        {
            if (SystemDriveQueueLength.IsAvailable && TotalDiskQueueLength.IsAvailable)
            {
                return MetricValue<double>.Available(Math.Max(SystemDriveQueueLength.Value, TotalDiskQueueLength.Value));
            }
            if (SystemDriveQueueLength.IsAvailable) return SystemDriveQueueLength;
            if (TotalDiskQueueLength.IsAvailable) return TotalDiskQueueLength;
            return MetricValue<double>.Unavailable("磁盘队列计数器不可用");
        }
    }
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
    nint MainWindowHandle,
    double IoOpsPerSec = 0);

public sealed record AppProcessGroup(
    string GroupKey,
    string DisplayName,
    int ProcessCount,
    ProcessCategory Category,
    double TotalCpuPercent,
    ulong TotalPrivateWorkingSetBytes,
    double TotalDiskReadBytesPerSec,
    double TotalDiskWriteBytesPerSec,
    IReadOnlyList<ProcessSample> Processes,
    double TotalIoOpsPerSec = 0);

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
