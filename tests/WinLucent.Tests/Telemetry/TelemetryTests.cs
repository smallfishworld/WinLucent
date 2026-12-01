using WinLucent.Core.Telemetry;
using WinLucent.Platform.Windows.Telemetry;
using Xunit;

namespace WinLucent.Tests.Telemetry;

public sealed class TelemetryTests
{
    [Fact]
    public void RingBuffer_IsolatesContiguous1sWindowAcrossMinimizedDiscontinuity()
    {
        var buffer = new TelemetryRingBuffer(120);
        var start = DateTimeOffset.UtcNow.AddSeconds(-80);

        // 先写入 10 个有效 1s 帧
        for (var i = 0; i < 10; i++)
        {
            buffer.Add(CreateFrame(i + 1, start.AddSeconds(i), 1000, SamplingMode.Foreground1s));
        }

        // 插入 1 个最小化 5s 降频帧
        buffer.Add(CreateFrame(11, start.AddSeconds(15), 5000, SamplingMode.Minimized5s));

        // 恢复前台后仅采集了 4 个有效 1s 帧
        for (var i = 0; i < 4; i++)
        {
            buffer.Add(CreateFrame(12 + i, start.AddSeconds(16 + i), 980, SamplingMode.Foreground1s));
        }

        var trailing = buffer.GetTrailingContiguous1sFrames(10);
        Assert.Equal(4, trailing.Count);
        Assert.Equal(12, trailing[0].SequenceId);
        Assert.Equal(15, trailing[^1].SequenceId);
    }

    [Fact]
    public void RingBuffer_CapsAtFixedCapacityAndReturnsLast60Seconds()
    {
        var buffer = new TelemetryRingBuffer(120);
        var t0 = DateTimeOffset.UtcNow.AddSeconds(-150);

        for (var i = 0; i < 140; i++)
        {
            buffer.Add(CreateFrame(i + 1, t0.AddSeconds(i), 1000, SamplingMode.Foreground1s));
        }

        Assert.Equal(120, buffer.Count);
        var last60 = buffer.GetRecentWindow(TimeSpan.FromSeconds(60));
        Assert.InRange(last60.Count, 60, 61);
        Assert.Equal(140, last60[^1].SequenceId);
    }

    [Fact]
    public void ProcessAggregator_SumsSubProcessesAndPreservesProtectedMetadata()
    {
        var procs = new List<ProcessSample>
        {
            new(100, 1, 1, 1, "msedge.exe", "Microsoft Edge", @"C:\Program Files\Edge\msedge.exe", false, true, ProcessCategory.ForegroundApp, 12.5, 200_000_000, 1024, 512, 10),
            new(101, 100, 1, 2, "msedge.exe", "Microsoft Edge", @"C:\Program Files\Edge\msedge.exe", false, false, ProcessCategory.BackgroundProcess, 8.5, 350_000_000, 2048, 256, 0),
            new(4, 0, 0, 0, "System", "System", null, true, false, ProcessCategory.SystemOrProtected, 1.0, 10_000_000, 0, 0, 0)
        };

        var groups = ProcessAggregator.GroupByApplication(procs);

        Assert.Equal(2, groups.Count);
        var edge = groups[0];
        Assert.Equal("Microsoft Edge", edge.DisplayName);
        Assert.Equal(2, edge.ProcessCount);
        Assert.Equal(ProcessCategory.ForegroundApp, edge.Category);
        Assert.Equal(21.0, edge.TotalCpuPercent, precision: 2);
        Assert.Equal(550_000_000UL, edge.TotalPrivateWorkingSetBytes);
        Assert.Equal(3072.0, edge.TotalDiskReadBytesPerSec, precision: 1);

        var sys = groups[1];
        Assert.Equal(ProcessCategory.SystemOrProtected, sys.Category);
        Assert.Null(sys.Processes[0].ExecutablePath);
    }

    [Fact]
    public void MetricValue_UnavailableNeverReportsAsZero()
    {
        var unavailable = MetricValue<double>.Unavailable("PerfLib disabled");
        Assert.False(unavailable.IsAvailable);
        Assert.Equal("不可用", unavailable.Format(v => $"{v:F1}/s"));
    }

    [Fact]
    public void WindowsTelemetryProvider_WithFailingPdh_DegradesOnlyPdhMetrics()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var provider = new WindowsTelemetryProvider(new BrokenPdhReader());
        _ = provider.CaptureFrame(SamplingMode.Foreground1s, 0, 1);
        var frame = provider.CaptureFrame(SamplingMode.Foreground1s, 1000, 2);

        Assert.True(frame.System.TotalPhysicalBytes > 0);
        Assert.True(frame.System.LogicalProcessorCount >= 1);
        Assert.NotEmpty(frame.Processes);
        Assert.False(frame.System.PagesInputPerSec.IsAvailable);
        Assert.False(frame.System.SystemDriveReadBytesPerSec.IsAvailable);
    }

    private static TelemetryFrame CreateFrame(long seq, DateTimeOffset ts, double elapsedMs, SamplingMode mode) =>
        new(
            SequenceId: seq,
            TimestampUtc: ts,
            MonotonicTimestamp: seq * 1000,
            ElapsedMs: elapsedMs,
            Mode: mode,
            System: new SystemMetricsSnapshot(
                CpuUsagePercent: 15,
                LogicalProcessorCount: 8,
                AvailablePhysicalBytes: 4UL * 1024 * 1024 * 1024,
                TotalPhysicalBytes: 16UL * 1024 * 1024 * 1024,
                CommitTotalBytes: 8UL * 1024 * 1024 * 1024,
                CommitLimitBytes: 24UL * 1024 * 1024 * 1024,
                PagesInputPerSec: MetricValue<double>.Available(2),
                PageReadsPerSec: MetricValue<double>.Available(1),
                SystemDriveName: @"C:\",
                SystemDriveFreeBytes: 80UL * 1024 * 1024 * 1024,
                SystemDriveTotalBytes: 256UL * 1024 * 1024 * 1024,
                SystemDriveReadBytesPerSec: MetricValue<double>.Available(1024),
                SystemDriveWriteBytesPerSec: MetricValue<double>.Available(512)),
            ForegroundPid: 100,
            Processes: Array.Empty<ProcessSample>(),
            AppGroups: Array.Empty<AppProcessGroup>());

    private sealed class BrokenPdhReader : IPdhCounterReader
    {
        public PdhCounterSnapshot ReadNext() =>
            new(
                MetricValue<double>.Unavailable("Disabled"),
                MetricValue<double>.Unavailable("Disabled"),
                MetricValue<double>.Unavailable("Disabled"),
                MetricValue<double>.Unavailable("Disabled"));

        public void Dispose() { }
    }
}
