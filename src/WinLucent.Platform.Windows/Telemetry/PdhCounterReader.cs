using WinLucent.Core.Telemetry;

namespace WinLucent.Platform.Windows.Telemetry;

public sealed record PdhCounterSnapshot(
    MetricValue<double> PagesInputPerSec,
    MetricValue<double> PageReadsPerSec,
    MetricValue<double> SystemDriveReadBytesPerSec,
    MetricValue<double> SystemDriveWriteBytesPerSec,
    MetricValue<double> SystemDriveAvgLatencyMs = default,
    MetricValue<double> SystemDriveQueueLength = default,
    MetricValue<double> SystemDriveActivePercent = default,
    MetricValue<double> TotalDiskAvgLatencyMs = default,
    MetricValue<double> TotalDiskQueueLength = default);

public interface IPdhCounterReader : IDisposable
{
    PdhCounterSnapshot ReadNext();
}

/// <summary>
/// 跨语言 PDH 计数器封装（使用 PdhAddEnglishCounterW），兼容 Win10/Win11 全语言版本，单项损坏或禁用时独立降级为 Unavailable。
/// </summary>
public sealed class PdhCounterReader : IPdhCounterReader
{
    private const uint ErrorSuccess = 0;

    private nint _queryHandle;
    private nint _pagesInputCounter;
    private nint _pageReadsCounter;
    private nint _diskReadCounter;
    private nint _diskWriteCounter;
    private nint _diskAvgSecTransferCounter;
    private nint _diskQueueLengthCounter;
    private nint _diskIdleTimeCounter;
    private nint _totalDiskAvgSecTransferCounter;
    private nint _totalDiskQueueLengthCounter;
    private bool _primed;
    private bool _disposed;

    public PdhCounterReader(string systemDriveLetter)
    {
        var driveInstance = systemDriveLetter.TrimEnd('\\');
        if (NativeTelemetryMethods.PdhOpenQuery(null, 0, out _queryHandle) != ErrorSuccess)
        {
            _queryHandle = 0;
            return;
        }

        _pagesInputCounter = TryAddCounter(@"\Memory\Pages Input/sec");
        _pageReadsCounter = TryAddCounter(@"\Memory\Page Reads/sec");
        _diskReadCounter = TryAddCounter($@"\LogicalDisk({driveInstance})\Disk Read Bytes/sec");
        _diskWriteCounter = TryAddCounter($@"\LogicalDisk({driveInstance})\Disk Write Bytes/sec");
        _diskAvgSecTransferCounter = TryAddCounter($@"\LogicalDisk({driveInstance})\Avg. Disk sec/Transfer");
        _diskQueueLengthCounter = TryAddCounter($@"\LogicalDisk({driveInstance})\Current Disk Queue Length");
        _diskIdleTimeCounter = TryAddCounter($@"\LogicalDisk({driveInstance})\% Idle Time");
        _totalDiskAvgSecTransferCounter = TryAddCounter(@"\LogicalDisk(_Total)\Avg. Disk sec/Transfer");
        _totalDiskQueueLengthCounter = TryAddCounter(@"\LogicalDisk(_Total)\Current Disk Queue Length");

        if (NativeTelemetryMethods.PdhCollectQueryData(_queryHandle) == ErrorSuccess)
        {
            _primed = true;
        }
    }

    private nint TryAddCounter(string path)
    {
        if (_queryHandle == 0)
        {
            return 0;
        }

        return NativeTelemetryMethods.PdhAddEnglishCounter(_queryHandle, path, 0, out var counter) == ErrorSuccess
            ? counter
            : 0;
    }

    public PdhCounterSnapshot ReadNext()
    {
        if (_disposed || _queryHandle == 0)
        {
            return AllUnavailable("PDH 查询未初始化");
        }

        var status = NativeTelemetryMethods.PdhCollectQueryData(_queryHandle);
        if (status != ErrorSuccess)
        {
            return AllUnavailable($"PDH 采集失败 (0x{status:X8})");
        }

        if (!_primed)
        {
            _primed = true;
            return AllUnavailable("PDH 正在建立首次基线");
        }

        var sysLatencySec = ReadCounter(_diskAvgSecTransferCounter);
        var sysLatencyMs = sysLatencySec.IsAvailable
            ? MetricValue<double>.Available(sysLatencySec.Value * 1000.0)
            : sysLatencySec;

        var totalLatencySec = ReadCounter(_totalDiskAvgSecTransferCounter);
        var totalLatencyMs = totalLatencySec.IsAvailable
            ? MetricValue<double>.Available(totalLatencySec.Value * 1000.0)
            : totalLatencySec;

        var idlePct = ReadCounter(_diskIdleTimeCounter);
        var activePct = idlePct.IsAvailable
            ? MetricValue<double>.Available(Math.Clamp(100.0 - idlePct.Value, 0.0, 100.0))
            : idlePct;

        return new PdhCounterSnapshot(
            PagesInputPerSec: ReadCounter(_pagesInputCounter),
            PageReadsPerSec: ReadCounter(_pageReadsCounter),
            SystemDriveReadBytesPerSec: ReadCounter(_diskReadCounter),
            SystemDriveWriteBytesPerSec: ReadCounter(_diskWriteCounter),
            SystemDriveAvgLatencyMs: sysLatencyMs,
            SystemDriveQueueLength: ReadCounter(_diskQueueLengthCounter),
            SystemDriveActivePercent: activePct,
            TotalDiskAvgLatencyMs: totalLatencyMs,
            TotalDiskQueueLength: ReadCounter(_totalDiskQueueLengthCounter));
    }

    private static MetricValue<double> ReadCounter(nint counterHandle)
    {
        if (counterHandle == 0)
        {
            return MetricValue<double>.Unavailable("计数器不可用或已被禁用");
        }

        var status = NativeTelemetryMethods.PdhGetFormattedCounterValue(
            counterHandle,
            NativeTelemetryMethods.PdhFmtDouble,
            out _,
            out var value);

        if (status != ErrorSuccess || value.CStatus > 1)
        {
            return MetricValue<double>.Unavailable($"计数器读数无效 (0x{status:X8})");
        }

        return MetricValue<double>.Available(Math.Max(0.0, value.DoubleValue));
    }

    private static PdhCounterSnapshot AllUnavailable(string reason) =>
        new(
            MetricValue<double>.Unavailable(reason),
            MetricValue<double>.Unavailable(reason),
            MetricValue<double>.Unavailable(reason),
            MetricValue<double>.Unavailable(reason),
            MetricValue<double>.Unavailable(reason),
            MetricValue<double>.Unavailable(reason),
            MetricValue<double>.Unavailable(reason),
            MetricValue<double>.Unavailable(reason),
            MetricValue<double>.Unavailable(reason));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (_queryHandle != 0)
        {
            NativeTelemetryMethods.PdhCloseQuery(_queryHandle);
            _queryHandle = 0;
        }
    }
}
