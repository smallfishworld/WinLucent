using WinLucent.Core.Telemetry;

namespace WinLucent.Platform.Windows.Telemetry;

public sealed record PdhCounterSnapshot(
    MetricValue<double> PagesInputPerSec,
    MetricValue<double> PageReadsPerSec,
    MetricValue<double> SystemDriveReadBytesPerSec,
    MetricValue<double> SystemDriveWriteBytesPerSec);

public interface IPdhCounterReader : IDisposable
{
    PdhCounterSnapshot ReadNext();
}

/// <summary>
/// 跨语言 PDH 计数器封装（使用 PdhAddEnglishCounterW），单项损坏或禁用时独立降级为 Unavailable。
/// </summary>
public sealed class PdhCounterReader : IPdhCounterReader
{
    private const uint ErrorSuccess = 0;

    private nint _queryHandle;
    private nint _pagesInputCounter;
    private nint _pageReadsCounter;
    private nint _diskReadCounter;
    private nint _diskWriteCounter;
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

        return new PdhCounterSnapshot(
            ReadCounter(_pagesInputCounter),
            ReadCounter(_pageReadsCounter),
            ReadCounter(_diskReadCounter),
            ReadCounter(_diskWriteCounter));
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
